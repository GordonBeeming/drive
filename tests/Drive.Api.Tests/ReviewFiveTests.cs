using System.Net;
using Drive.Api.Infrastructure;
using Drive.Api.Migrator;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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

    // ---- a replay inside the refresh grace is counted, logged, capped and tied to its address ----

    private sealed class CaptureProvider(List<string> lines) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Sink(categoryName, lines);

        public void Dispose()
        {
        }

        private sealed class Sink(string category, List<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (category.EndsWith("TokenService", StringComparison.Ordinal))
                {
                    lock (lines)
                    {
                        lines.Add($"{logLevel}: {formatter(state, exception)}");
                    }
                }
            }
        }
    }

    private static ApiClient FromAddress(HttpClient http, string address)
    {
        var client = new ApiClient(http);
        client.Http.DefaultRequestHeaders.Add(ClientAddress.TunnelHeader, address);
        return client;
    }

    private static Dictionary<string, string?> TrustEveryone() => new()
    {
        ["Drive:RateLimit:TrustedProxies:0"] = "0.0.0.0/0",
        ["Drive:RateLimit:PermitPerMinute"] = "100000",
        ["Drive:RateLimit:AnonymousPermitPerMinute"] = "100000",
    };

    [Fact]
    public async Task A_replay_inside_the_grace_is_counted_logged_and_the_third_one_revokes_the_family()
    {
        await using var f = new ApiFactory(TrustEveryone());
        await ((IAsyncLifetime)f).InitializeAsync();
        var lines = new List<string>();
        using var logged = f.WithWebHostBuilder(host => host.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(new CaptureProvider(lines))));
        var user = await TestUser.CreateAsync(f);
        var client = FromAddress(logged.CreateClient(), "198.51.100.1");
        var first = user.Tokens.RefreshToken;
        var second = await client.PostAsync<Drive.Contracts.Auth.TokenResponse>(Routes.Refresh, new Drive.Contracts.Auth.RefreshRequest(first));

        var again = await client.PostAsync<Drive.Contracts.Auth.TokenResponse>(Routes.Refresh, new Drive.Contracts.Auth.RefreshRequest(first));
        Assert.Equal(second.RefreshToken, again.RefreshToken);
        var row = f.WithDb(db => db.RefreshTokens.Single(t => t.UserId == user.UserId.Value && t.UsedAt != null && t.SuccessorId != null && t.ReplayCount > 0));
        Assert.Equal(1, row.ReplayCount);
        Assert.NotNull(row.LastReplayAt);
        var line = Assert.Single(lines, l => l.Contains("shown again", StringComparison.Ordinal));
        Assert.StartsWith("Warning:", line, StringComparison.Ordinal);
        Assert.Contains(user.DeviceId.Value.ToString("D"), line, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("198.51.100.1", line, StringComparison.Ordinal);

        // A second replay is still what a lost response and one retry can explain.
        await client.PostAsync<Drive.Contracts.Auth.TokenResponse>(Routes.Refresh, new Drive.Contracts.Auth.RefreshRequest(first));

        // The third is a second holder of the token: refused, and the whole family is revoked.
        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new Drive.Contracts.Auth.RefreshRequest(first));
        Assert.Equal(0, f.WithDb(db => db.RefreshTokens.Count(t => t.UserId == user.UserId.Value && t.DeviceId == user.DeviceId.Value && t.RevokedAt == null)));
        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new Drive.Contracts.Auth.RefreshRequest(second.RefreshToken));
        Assert.Contains(lines, l => l.Contains("family revoked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_replay_from_another_address_than_the_rotation_revokes_the_family_at_once()
    {
        await using var f = new ApiFactory(TrustEveryone());
        await ((IAsyncLifetime)f).InitializeAsync();
        var user = await TestUser.CreateAsync(f);
        var owner = FromAddress(f.CreateClient(), "198.51.100.1");
        var thief = FromAddress(f.CreateClient(), "203.0.113.77");
        var first = user.Tokens.RefreshToken;
        var second = await owner.PostAsync<Drive.Contracts.Auth.TokenResponse>(Routes.Refresh, new Drive.Contracts.Auth.RefreshRequest(first));

        await thief.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new Drive.Contracts.Auth.RefreshRequest(first));

        Assert.Equal(0, f.WithDb(db => db.RefreshTokens.Count(t => t.UserId == user.UserId.Value && t.DeviceId == user.DeviceId.Value && t.RevokedAt == null)));
        await owner.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new Drive.Contracts.Auth.RefreshRequest(second.RefreshToken));
    }

    // ---- a key of their own for refresh tokens ----

    [Fact]
    public async Task With_a_derivation_key_of_its_own_a_replay_survives_a_new_signing_key_and_a_new_derivation_key_kept_as_previous()
    {
        const string DerivationOne = "refresh-derivation-key-one-0123456789abcdef0123";
        const string DerivationTwo = "refresh-derivation-key-two-0123456789abcdef0123";
        const string SigningTwo = "another-signing-key-for-tests-0123456789abcdef01";
        await using var f = new ApiFactory(new() { ["Drive:Auth:RefreshDerivationKey"] = DerivationOne });
        await ((IAsyncLifetime)f).InitializeAsync();
        var user = await TestUser.CreateAsync(f);
        var first = user.Tokens.RefreshToken;
        var before = new ApiClient(f.CreateClient());
        var second = await before.PostAsync<Drive.Contracts.Auth.TokenResponse>(Routes.Refresh, new Drive.Contracts.Auth.RefreshRequest(first));

        // The signing keys change completely: the derivation key is separate, so the replay still finds the same successor.
        using var newSigning = f.WithWebHostBuilder(host => host
            .UseSetting("Drive:Auth:SigningKey", SigningTwo)
            .UseSetting("Drive:Auth:PreviousSigningKey", string.Empty));
        var retry = await new ApiClient(newSigning.CreateClient()).PostAsync<Drive.Contracts.Auth.TokenResponse>(Routes.Refresh, new Drive.Contracts.Auth.RefreshRequest(first));
        Assert.Equal(second.RefreshToken, retry.RefreshToken);

        // Rotating the derivation key itself, with the old one kept as previous, keeps working too.
        using var newDerivation = f.WithWebHostBuilder(host => host
            .UseSetting("Drive:Auth:RefreshDerivationKey", DerivationTwo)
            .UseSetting("Drive:Auth:PreviousRefreshDerivationKey", DerivationOne));
        var again = await new ApiClient(newDerivation.CreateClient()).PostAsync<Drive.Contracts.Auth.TokenResponse>(Routes.Refresh, new Drive.Contracts.Auth.RefreshRequest(first));
        Assert.Equal(second.RefreshToken, again.RefreshToken);
        Assert.Equal(1, f.WithDb(db => db.RefreshTokens.Count(t => t.UserId == user.UserId.Value && t.DeviceId == user.DeviceId.Value && t.UsedAt == null && t.RevokedAt == null)));
    }

    // ---- held change-feed requests are capped ----

    private static async Task<HttpResponseMessage> PollAsync(TestUser who, MountInfo mount, long since) =>
        await who.Client.SendAsync(HttpMethod.Get, Routes.MountChanges(mount.Id, since));

    [Fact]
    public async Task A_device_may_hold_only_so_many_feed_requests_per_mount_and_a_refused_one_says_when_to_come_back()
    {
        await using var f = await StartAsync(new() { ["Drive:RateLimit:LongPollsPerDeviceAndMount"] = "1" });
        var user = await TestUser.CreateAsync(f);
        var mount = await user.CreateMountAsync();
        var second = await user.CreateMountAsync("second");
        var head = (await user.ChangesAsync(mount.Id, 0)).HeadSeq;

        var held = PollAsync(user, mount, head);
        await Task.Delay(500);
        Assert.False(held.IsCompleted, "the first poll should be waiting for a change");

        using var refused = await PollAsync(user, mount, head);
        Assert.Equal((HttpStatusCode)429, refused.StatusCode);
        var problem = await ApiClient.ReadAsync<ApiProblem>(refused);
        Assert.Equal(ErrorCodes.RateLimited, problem.Code);
        Assert.Equal(5, problem.RetryAfterSeconds);

        // The same device on another mount is its own count.
        var secondHead = (await user.ChangesAsync(second.Id, 0)).HeadSeq;
        var other = PollAsync(user, second, secondHead);
        await Task.Delay(300);
        Assert.False(other.IsCompleted);

        // A change ends the held request, which gives its place back.
        await user.CreateNodeAsync(mount, mount.RootNodeId, "wake");
        using var woken = await held;
        Assert.Equal(HttpStatusCode.OK, woken.StatusCode);
        using var again = await PollAsync(user, mount, head + 1);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        using var endOther = await other;
    }

    [Fact]
    public async Task The_process_holds_only_so_many_feed_requests_in_all_whoever_asks()
    {
        await using var f = await StartAsync(new() { ["Drive:RateLimit:LongPollsInFlight"] = "1" });
        var one = await TestUser.CreateAsync(f);
        var two = await one.AddDeviceAsync();
        var mount = await one.CreateMountAsync();
        var head = (await one.ChangesAsync(mount.Id, 0)).HeadSeq;

        var held = PollAsync(one, mount, head);
        await Task.Delay(500);
        Assert.False(held.IsCompleted);

        using var refused = await PollAsync(two, mount, head);
        Assert.Equal((HttpStatusCode)429, refused.StatusCode);

        await one.CreateNodeAsync(mount, mount.RootNodeId, "wake");
        using var woken = await held;
        using var admitted = await PollAsync(two, mount, head + 1);
        Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
    }

    [Fact]
    public void The_gate_counts_per_device_and_mount_and_in_total_and_gives_places_back_once()
    {
        var gate = new LongPollGate(Microsoft.Extensions.Options.Options.Create(new DriveOptions { RateLimit = { LongPollsPerDeviceAndMount = 2, LongPollsInFlight = 3 } }));
        var device = Guid.NewGuid();
        var mount = Guid.NewGuid();

        var first = gate.TryEnter(device, mount);
        var second = gate.TryEnter(device, mount);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(gate.TryEnter(device, mount));

        var elsewhere = gate.TryEnter(device, Guid.NewGuid());
        Assert.NotNull(elsewhere);
        Assert.Null(gate.TryEnter(Guid.NewGuid(), Guid.NewGuid()));

        first!.Dispose();
        first.Dispose();
        Assert.NotNull(gate.TryEnter(device, mount));
        Assert.Null(gate.TryEnter(device, mount));
    }
}
