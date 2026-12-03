using System.Net;
using Drive.Api.Infrastructure;
using Drive.Api.Migrator;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Drive.Api.Tests;

/// <summary>Who a request really came from, the one-time address log line, and the ops console's failure marker.</summary>
public sealed class ReviewFiveTests
{
    private static readonly string[] Subnet = ["10.0.0.0/24"];

    private static AddressDecision Decide(string? peer, string? forwarded, string? tunnel, params string[] trusted) =>
        ClientAddress.Decide(peer is null ? null : IPAddress.Parse(peer), forwarded, tunnel, trusted);

    // ---- who is believed ----

    [Fact]
    public void An_ipv4_proxy_range_matches_a_peer_that_arrives_as_an_ipv4_mapped_ipv6_address()
    {
        var decision = Decide("::ffff:10.0.0.5", null, "198.51.100.7", Subnet);

        Assert.True(decision.Trusted);
        Assert.Equal("198.51.100.7", decision.Bucket);
        Assert.Equal(IPAddress.Parse("10.0.0.5"), decision.Peer);
    }

    [Fact]
    public void A_trusted_rightmost_forwarded_entry_is_believed_whatever_is_to_its_left()
    {
        var decision = Decide("172.16.0.1", "203.0.113.9, 10.0.0.5", "198.51.100.7", Subnet);

        Assert.True(decision.Trusted);
        Assert.Equal(IPAddress.Parse("10.0.0.5"), decision.Forwarded);
        Assert.Equal("198.51.100.7", decision.Bucket);
    }

    [Fact]
    public void A_trusted_entry_to_the_left_of_an_untrusted_one_is_not_believed()
    {
        // The caller wrote the left part; only the rightmost entry came from the platform.
        var decision = Decide("10.0.0.5", "10.0.0.9, 203.0.113.9", "198.51.100.7", Subnet);

        Assert.False(decision.Trusted);
        Assert.NotEqual("198.51.100.7", decision.Bucket);
    }

    [Fact]
    public void A_tunnel_header_from_an_untrusted_sender_is_ignored_and_the_peer_is_the_bucket()
    {
        var decision = Decide("172.16.0.1", "203.0.113.9", "198.51.100.7", Subnet);

        Assert.False(decision.Trusted);
        Assert.Equal("172.16.0.1", decision.Bucket);
        Assert.True(decision.TunnelHeaderPresent);
    }

    [Fact]
    public void With_no_forwarded_header_the_peer_decides_with_the_same_mapping_and_range_test()
    {
        Assert.True(Decide("10.0.0.5", null, "198.51.100.7", Subnet).Trusted);
        Assert.False(Decide("172.16.0.1", null, "198.51.100.7", Subnet).Trusted);
        Assert.Equal("198.51.100.7", Decide("10.0.0.5", null, "198.51.100.7", Subnet).Bucket);
        Assert.Equal("172.16.0.1", Decide("172.16.0.1", null, "198.51.100.7", Subnet).Bucket);
    }

    [Fact]
    public void A_forwarded_header_that_cannot_be_read_trusts_nobody_even_from_a_trusted_peer()
    {
        var decision = Decide("10.0.0.5", "not-an-address", "198.51.100.7", Subnet);

        Assert.False(decision.Trusted);
        Assert.Equal("10.0.0.5", decision.Bucket);
    }

    [Fact]
    public void A_mapped_forwarded_entry_and_a_single_address_entry_are_read_as_ipv4()
    {
        Assert.True(Decide("172.16.0.1", "::ffff:10.0.0.5", "198.51.100.7", Subnet).Trusted);
        Assert.True(Decide("172.16.0.1", "10.0.0.5", "198.51.100.7", "10.0.0.5").Trusted);
        Assert.False(Decide("172.16.0.1", "10.0.0.6", "198.51.100.7", "10.0.0.5").Trusted);
    }

    [Fact]
    public void An_empty_list_trusts_nobody()
    {
        Assert.False(Decide("10.0.0.5", "10.0.0.5", "198.51.100.7").Trusted);
    }

    // ---- through the real pipeline ----

    private static async Task<ApiFactory> StartAsync(Dictionary<string, string?> settings)
    {
        var f = new ApiFactory(settings);
        await ((IAsyncLifetime)f).InitializeAsync();
        return f;
    }

    private static ApiClient Client(ApiFactory f, string? forwarded, string? tunnel)
    {
        var client = new ApiClient(f.CreateClient());
        if (forwarded is not null)
        {
            client.Http.DefaultRequestHeaders.Add(ClientAddress.ForwardedHeader, forwarded);
        }

        if (tunnel is not null)
        {
            client.Http.DefaultRequestHeaders.Add(ClientAddress.TunnelHeader, tunnel);
        }

        return client;
    }

    private static Task<ApiProblem> BadLoginAsync(ApiClient client) =>
        client.ExpectAsync(HttpMethod.Post, Routes.Login, 401, ErrorCodes.InvalidCredentials, new Drive.Contracts.Auth.LoginRequest("nobody@test.local", "x"));

    [Fact]
    public async Task Behind_a_trusted_forwarder_each_tunnel_address_has_its_own_bucket_and_an_untrusted_one_shares_the_senders()
    {
        await using var f = await StartAsync(new()
        {
            ["Drive:RateLimit:AnonymousPermitPerMinute"] = "3",
            ["Drive:RateLimit:TrustedProxies:0"] = "10.0.0.0/24",
        });

        var one = Client(f, "203.0.113.50, 10.0.0.5", "198.51.100.1");
        var two = Client(f, "203.0.113.50, 10.0.0.5", "198.51.100.2");
        for (var i = 0; i < 3; i++)
        {
            await BadLoginAsync(one);
        }

        await one.ExpectAsync(HttpMethod.Post, Routes.Login, 429, ErrorCodes.RateLimited, new Drive.Contracts.Auth.LoginRequest("a@test.local", "x"));
        await BadLoginAsync(two);

        // From a sender outside the range every tunnel header is ignored, so naming a new address buys nothing.
        for (var i = 0; i < 3; i++)
        {
            await BadLoginAsync(Client(f, "172.16.0.9", $"198.51.100.{20 + i}"));
        }

        await Client(f, "172.16.0.9", "198.51.100.99").ExpectAsync(
            HttpMethod.Post, Routes.Login, 429, ErrorCodes.RateLimited, new Drive.Contracts.Auth.LoginRequest("a@test.local", "x"));
    }

    // ---- the start-up check ----

    [Fact]
    public void Start_up_refuses_a_proxy_entry_that_is_neither_an_address_nor_a_range()
    {
        var settings = StartupChecks.Required.ToDictionary(r => r.Key, r => (string?)"x");
        settings["Drive:RateLimit:TrustedProxies:0"] = "10.0.0.0/24";
        settings["Drive:RateLimit:TrustedProxies:1"] = "ten.zero.zero.zero/24";
        var failure = Assert.Throws<InvalidOperationException>(() => StartupChecks.Validate(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
        Assert.Contains("ten.zero.zero.zero/24", failure.Message, StringComparison.Ordinal);

        settings["Drive:RateLimit:TrustedProxies:1"] = "2001:db8::/32";
        settings["Drive:RateLimit:TrustedProxies:2"] = "192.0.2.7";
        StartupChecks.Validate(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    // ---- the one-time log line ----

    private sealed class Capture : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add($"{logLevel}: {formatter(state, exception)}");
    }

    [Fact]
    public void The_address_the_api_saw_is_logged_once_at_information_level_without_the_tunnel_value()
    {
        var once = new AddressObservation();
        var log = new Capture();

        once.Observe(log, Decide("::ffff:10.0.0.5", "203.0.113.9, 10.0.0.5", "198.51.100.7", Subnet));
        once.Observe(log, Decide("172.16.0.1", null, null, Subnet));

        var line = Assert.Single(log.Lines);
        Assert.StartsWith("Information:", line, StringComparison.Ordinal);
        Assert.Contains("peer 10.0.0.5", line, StringComparison.Ordinal);
        Assert.Contains("rightmost forwarded entry 10.0.0.5", line, StringComparison.Ordinal);
        Assert.Contains("trusted range True", line, StringComparison.Ordinal);
        Assert.Contains("tunnel header present True", line, StringComparison.Ordinal);
        Assert.DoesNotContain("198.51.100.7", line, StringComparison.Ordinal);
        Assert.Contains("peer", ClientAddress.ObservedTemplate, StringComparison.Ordinal);
    }

    // ---- the failure marker ----

    private static async Task<(int Code, string Error)> RunVerbAsync(ApiFactory? factory, string connection, params string[] args)
    {
        _ = factory;
        var error = new StringWriter();
        var code = await OpsRunner.RunAsync(
            args,
            error,
            CancellationToken.None,
            builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:drivedb"] = connection }));
        return (code, error.ToString());
    }

    [Fact]
    public async Task Every_verb_prints_the_failure_marker_when_it_fails_against_a_database_that_is_not_there()
    {
        // A database that does not exist: migrate and sweep throw on their first query; cutover finds nothing applied and refuses.
        var containers = await Containers.GetAsync();
        var missing = new SqlConnectionStringBuilder(containers.Sql.GetConnectionString()) { InitialCatalog = "no_such_" + Guid.NewGuid().ToString("N"), ConnectTimeout = 5 }.ConnectionString;
        foreach (var verb in new[] { OpsHost.MigrateVerb, OpsHost.CutoverVerb, OpsHost.SweepVerb })
        {
            var (code, error) = await RunVerbAsync(null, missing, verb);
            Assert.NotEqual(0, code);
            Assert.StartsWith($"{OpsConsole.FailureMarker}: {verb} ", error, StringComparison.Ordinal);
        }

        var (usageCode, usage) = await RunVerbAsync(null, missing, "bogus");
        Assert.Equal(2, usageCode);
        Assert.StartsWith(OpsConsole.FailureMarker, usage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cutover_refused_for_an_active_old_writer_prints_the_failure_marker_and_a_good_run_prints_none()
    {
        var containers = await Containers.GetAsync();
        var name = "ops_" + Guid.NewGuid().ToString("N");
        await ApiFactory.CreateDatabaseAsync(containers.Sql.GetConnectionString(), name);
        var connection = new SqlConnectionStringBuilder(containers.Sql.GetConnectionString()) { InitialCatalog = name }.ConnectionString;

        var (migrated, migrateError) = await RunVerbAsync(null, connection, OpsHost.MigrateVerb);
        Assert.Equal(0, migrated);
        Assert.DoesNotContain(OpsConsole.FailureMarker, migrateError, StringComparison.Ordinal);

        // An old writer's node: created just now, no key.
        await using (var db = new Microsoft.Data.SqlClient.SqlConnection(connection))
        {
            await db.OpenAsync();
            await using var insert = db.CreateCommand();
            insert.CommandText = """
                DECLARE @u uniqueidentifier = NEWID(), @m uniqueidentifier = NEWID(), @r uniqueidentifier = NEWID();
                INSERT INTO Users (Id, IsAdmin, CreatedAt, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount)
                VALUES (@u, 0, SYSDATETIMEOFFSET(), N'o@test.local', N'O@TEST.LOCAL', N'o@test.local', N'O@TEST.LOCAL', 1, N's', N'c', 0, 0, 0, 0);
                INSERT INTO Mounts (Id, Name, RootNodeId, CreatedByUserId, CreatedAt, HeadSeq, PrunedThroughSeq) VALUES (@m, N'm', @r, @u, SYSDATETIMEOFFSET(), 0, 0);
                INSERT INTO Nodes (Id, MountId, ParentId, Name, Kind, CurrentVersionNumber, CreatedAt, UpdatedAt) VALUES (@r, @m, NULL, N'/', 1, 0, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());
                """;
            await insert.ExecuteNonQueryAsync();
        }

        var (refused, refusedError) = await RunVerbAsync(null, connection, OpsHost.CutoverVerb);
        Assert.Equal(1, refused);
        Assert.StartsWith($"{OpsConsole.FailureMarker}: {OpsHost.CutoverVerb} exited with code 1", refusedError, StringComparison.Ordinal);
    }
}
