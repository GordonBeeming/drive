using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Drive.Api.Data;
using Drive.Api.Infrastructure;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Drive.Api.Tests;

/// <summary>Regressions for the second round of review: lease generations, the staged name-key migration, batch validation, and configuration.</summary>
public sealed class ReviewThreeTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Up(NodeId Node, UploadSessionId Session, byte[] Content, List<(ChunkRef Ref, byte[] Bytes)> Parts)
    {
        public BatchIntentItem Create(NodeId parent, string name, long baseVersion = 0) =>
            new(Session, Node, new NewFile(parent, name), baseVersion, ContentHash.Compute(Content), Content.Length, Parts.Select(p => p.Ref).ToList());

        public BatchIntentItem Existing(long baseVersion = 0) =>
            new(Session, Node, null, baseVersion, ContentHash.Compute(Content), Content.Length, Parts.Select(p => p.Ref).ToList());
    }

    private static Up NewUp(byte[]? content = null, int chunk = 1000, NodeId? node = null)
    {
        content ??= TestUser.RandomBytes(2500);
        return new Up(node ?? NodeId.New(), UploadSessionId.New(), content, TestUser.Split(content, chunk));
    }

    private async Task<(TestUser Owner, MountInfo Mount)> StartAsync()
    {
        var owner = await TestUser.CreateAsync(factory);
        return (owner, await owner.CreateMountAsync());
    }

    private static Task<BatchDeclareIntentsResponse> Declare(TestUser who, MountInfo mount, params BatchIntentItem[] items) =>
        who.Client.PostAsync<BatchDeclareIntentsResponse>(Routes.MountIntentsBatch(mount.Id), new BatchDeclareIntentsRequest(items));

    private static async Task<HttpResponseMessage> PutMountPack(TestUser who, MountInfo mount, params (ChunkRef Ref, byte[] Bytes)[] chunks)
    {
        var writer = new ChunkPackWriter();
        foreach (var (r, bytes) in chunks)
        {
            writer.TryAdd(r.Hash, bytes);
        }

        var content = new ByteArrayContent(await writer.ToArrayAsync());
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(DriveMediaTypes.ChunkPack);
        return await who.Client.SendAsync(HttpMethod.Put, Routes.MountChunks(mount.Id), content: content);
    }

    private static async Task SendPack(TestUser who, MountInfo mount, params (ChunkRef Ref, byte[] Bytes)[] chunks)
    {
        using var response = await PutMountPack(who, mount, chunks);
        await ApiClient.EnsureAsync(response, HttpStatusCode.OK);
    }

    // ---- 1: the takeover signal and the lease generation ----

    [Fact]
    public async Task The_batch_declare_and_its_replay_report_who_held_the_lease_and_its_generation()
    {
        var (a, mount) = await StartAsync();
        var b = await TestUser.CreateAsync(factory);
        await a.ShareAsync(mount, b, MountRole.Writer);
        var file = await a.CreateFileAsync(mount, mount.RootNodeId, "f");

        // The first upload's grant was the file's first generation.
        var first = await a.LeaseAsync(file.Id);
        Assert.Equal(2, first.Generation);
        Assert.Null(first.PreviousHolder);

        // b takes the file while a is away; a then declares an edit without having heard of it.
        var taken = await b.LeaseAsync(file.Id);
        Assert.Equal(3, taken.Generation);
        Assert.Equal(a.DeviceId, taken.PreviousHolder);
        Assert.Equal(3, (await b.LeaseAsync(file.Id)).Generation);

        var upload = NewUp(node: file.Id);
        var declared = await Declare(a, mount, upload.Existing(baseVersion: 1));
        var lease = declared.Items[0].Lease!;
        Assert.Equal(b.DeviceId, lease.PreviousHolder);
        Assert.Equal(4, lease.Generation);
        Assert.Equal(LeaseState.Declared, lease.State);

        var replay = (await Declare(a, mount, upload.Existing(baseVersion: 1))).Items[0].Lease!;
        Assert.Equal(b.DeviceId, replay.PreviousHolder);
        Assert.Equal(4, replay.Generation);

        // The generation never goes down, even across a released lease.
        await a.Client.NoContentAsync(HttpMethod.Delete, Routes.NodeLease(file.Id));
        Assert.Equal(5, (await b.LeaseAsync(file.Id)).Generation);

        // A declaration by the holder that nobody took the file from has no previous holder.
        var other = await a.CreateNodeAsync(mount, mount.RootNodeId, "g");
        var held = await a.LeaseAsync(other.Id);
        var own = NewUp(node: other.Id);
        var ownLease = (await Declare(a, mount, own.Existing())).Items[0].Lease!;
        Assert.Null(ownLease.PreviousHolder);
        Assert.Equal(held.Generation, ownLease.Generation);
    }

    // ---- 7: the staged name-key migration ----

    private sealed record Seed(Guid MountId, Guid RootId);

    [Fact]
    public async Task The_name_key_change_expands_first_backfills_and_only_then_makes_the_key_unique()
    {
        var containers = await Containers.GetAsync();
        var database = "mig_" + Guid.NewGuid().ToString("N");
        await ApiFactory.CreateDatabaseAsync(containers.Sql.GetConnectionString(), database);
        var connection = new SqlConnectionStringBuilder(containers.Sql.GetConnectionString()) { InitialCatalog = database }.ConnectionString;
        await using var db = new DriveDbContext(new DbContextOptionsBuilder<DriveDbContext>().UseSqlServer(connection).Options);

        var ids = db.Database.GetMigrations().ToList();
        var expand = ids.Single(i => i.EndsWith("_ExpandNameKeyAndLeases", StringComparison.Ordinal));
        Assert.True(ids.IndexOf(expand) < ids.IndexOf(ids.Single(i => i.EndsWith("_NodeNameKeyCutover", StringComparison.Ordinal))));
        await db.GetService<IMigrator>().MigrateAsync(expand);

        var now = DateTimeOffset.UtcNow;
        var userId = Guid.NewGuid();
        var mountId = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        db.Users.Add(new AppUser { Id = userId, UserName = "u@test.local", NormalizedUserName = "U@TEST.LOCAL", Email = "u@test.local", CreatedAt = now });
        db.Mounts.Add(new Mount { Id = mountId, Name = "m", RootNodeId = rootId, CreatedByUserId = userId, CreatedAt = now });
        await db.SaveChangesAsync();

        // Written as SQL: the current model has columns that later migrations add, which this schema does not have yet.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Nodes (Id, MountId, ParentId, Name, NameKey, Kind, CurrentVersionNumber, CreatedAt, UpdatedAt)
            VALUES ({rootId}, {mountId}, NULL, N'/', N'/', 1, 0, {now}, {now})
            """);

        // What an API revision that knows nothing of NameKey does: it names no such column. It must still be able to write.
        foreach (var name in new[] { "Dup.txt", "dup.txt", "Other.txt" })
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO Nodes (Id, MountId, ParentId, Name, Kind, CurrentVersionNumber, CreatedAt, UpdatedAt)
                VALUES ({Guid.NewGuid()}, {mountId}, {rootId}, {name}, 0, 0, {now}, {now})
                """);
        }

        Assert.Equal(3, await db.Nodes.CountAsync(n => n.NameKey == ""));

        // The cutover refuses while a live node lacks a key.
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => db.Database.MigrateAsync());
        Assert.Contains("not backfilled", refused.ToString(), StringComparison.Ordinal);

        // The backfill is in batches and can be repeated.
        Assert.Equal(3, await NameKeyBackfill.RunAsync(db, 2, CancellationToken.None));
        Assert.Equal(0, await NameKeyBackfill.RunAsync(db, 2, CancellationToken.None));

        await db.Database.MigrateAsync();

        Assert.Equal(4, await db.Nodes.CountAsync());
        var keys = await db.Nodes.Where(n => n.ParentId == rootId).Select(n => n.NameKey).ToListAsync();
        Assert.Equal(3, keys.Distinct().Count());
        Assert.Single(keys, k => k.StartsWith("dup.txt", StringComparison.Ordinal) && !k.Contains('/'));
        Assert.Single(keys, k => k.StartsWith("dup.txt" + NodeNames.KeyEnd + "/", StringComparison.Ordinal));

        var duplicate = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlAsync($"""
            INSERT INTO Nodes (Id, MountId, ParentId, Name, NameKey, Kind, CurrentVersionNumber, CreatedAt, UpdatedAt)
            VALUES ({Guid.NewGuid()}, {mountId}, {rootId}, N'OTHER.TXT', {NodeNames.Key("other.txt")}, 0, 0, {now}, {now})
            """));
        Assert.Contains(duplicate.Number, new[] { 2601, 2627 });
    }

    // ---- 10: batch validation ----

    [Fact]
    public async Task An_empty_upload_can_be_declared_again()
    {
        var (user, mount) = await StartAsync();
        var empty = NewUp([], 1000);
        var item = empty.Create(mount.RootNodeId, "empty");

        Assert.Null((await Declare(user, mount, item)).Items[0].ErrorCode);
        var again = await Declare(user, mount, item);
        Assert.Null(again.Items[0].ErrorCode);
        Assert.NotNull(again.Items[0].Lease);
    }

    [Fact]
    public async Task One_items_wrong_length_for_a_shared_chunk_does_not_reject_another_item_with_the_right_one()
    {
        var (user, mount) = await StartAsync();
        var shared = TestUser.RandomBytes(1000);
        var first = NewUp(shared);
        await Declare(user, mount, first.Create(mount.RootNodeId, "first"));
        await SendPack(user, mount, first.Parts[0]);

        var hash = ContentHash.Compute(shared);
        var wrong = new BatchIntentItem(UploadSessionId.New(), NodeId.New(), new NewFile(mount.RootNodeId, "wrong"), 0, hash, 999, [new ChunkRef(hash, 999)]);
        var right = NewUp(shared).Create(mount.RootNodeId, "right");

        var response = await Declare(user, mount, wrong, right);

        Assert.Equal([ErrorCodes.InvalidRequest, null], response.Items.Select(i => i.ErrorCode));
    }

    [Fact]
    public async Task A_null_chunk_entry_refuses_that_item_only_and_never_fails_the_request()
    {
        var (user, mount) = await StartAsync();
        var empty = ContentHash.Compute([]).Hex;
        var bad = Guid.NewGuid();
        var good = Guid.NewGuid();
        var body = $$"""
            {"items":[
            {"uploadSessionId":"{{bad}}","nodeId":"{{Guid.NewGuid()}}","create":{"parentId":"{{mount.RootNodeId}}","name":"n"},
            "baseVersion":0,"hash":"{{new string('a', 64)}}","size":1,"chunks":[null]},
            {"uploadSessionId":"{{good}}","nodeId":"{{Guid.NewGuid()}}","create":{"parentId":"{{mount.RootNodeId}}","name":"empty"},
            "baseVersion":0,"hash":"{{empty}}","size":0,"chunks":[]}]}
            """;

        using var response = await user.Client.SendAsync(
            HttpMethod.Post, Routes.MountIntentsBatch(mount.Id), content: new StringContent(body, Encoding.UTF8, DriveMediaTypes.Json));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await ApiClient.ReadAsync<BatchDeclareIntentsResponse>(response);
        Assert.Equal([ErrorCodes.InvalidRequest, null], result.Items.Select(i => i.ErrorCode));
    }

    // ---- 12: progress is atomic and monotonic ----

    private static string At(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", System.Globalization.CultureInfo.InvariantCulture) + "+00:00";

    [Fact]
    public async Task Upload_progress_never_moves_an_expiry_back_on_either_route()
    {
        var (user, mount) = await StartAsync();

        // Mount-level route.
        var batch = NewUp(TestUser.RandomBytes(3000));
        await Declare(user, mount, batch.Create(mount.RootNodeId, "batch"));
        var far = factory.Clock.GetUtcNow().AddHours(40);
        await factory.ExecuteAsync($"UPDATE UploadSessions SET ExpiresAt = '{At(far)}' WHERE Id = '{batch.Session}'; UPDATE Leases SET ExpiresAt = '{At(far)}' WHERE NodeId = '{batch.Node}'");
        await SendPack(user, mount, batch.Parts[0]);
        var (session, lease) = factory.WithDb(db => (db.UploadSessions.Single(s => s.Id == batch.Session.Value).ExpiresAt, db.Leases.Single(l => l.NodeId == batch.Node.Value).ExpiresAt));
        Assert.True(Math.Abs((session - far).TotalSeconds) < 1, $"{session:O} was moved from {far:O}");
        Assert.Equal(session, lease);

        // Single-session route.
        var node = await user.CreateNodeAsync(mount, mount.RootNodeId, "single");
        await user.LeaseAsync(node.Id);
        var single = NewUp(TestUser.RandomBytes(3000), node: node.Id);
        await user.Client.PostAsync<DeclareIntentResponse>(
            Routes.NodeIntent(node.Id),
            new DeclareIntentRequest(single.Session, 0, ContentHash.Compute(single.Content), single.Content.Length, single.Parts.Select(p => p.Ref).ToList()));
        await factory.ExecuteAsync($"UPDATE UploadSessions SET ExpiresAt = '{At(far)}' WHERE Id = '{single.Session}'; UPDATE Leases SET ExpiresAt = '{At(far)}' WHERE NodeId = '{single.Node}'");
        var writer = new ChunkPackWriter();
        writer.TryAdd(single.Parts[0].Ref.Hash, single.Parts[0].Bytes);
        await user.PutPackAsync(single.Session, writer);
        var after = factory.WithDb(db => db.UploadSessions.Single(s => s.Id == single.Session.Value).ExpiresAt);
        Assert.True(Math.Abs((after - far).TotalSeconds) < 1);
    }

    // ---- performance bounds ----

    [Fact]
    public async Task A_commit_batch_touches_a_bounded_number_of_stored_chunk_references()
    {
        var (user, mount) = await StartAsync();
        var one = NewUp(TestUser.RandomBytes(300));
        var two = NewUp(TestUser.RandomBytes(300));
        await Declare(user, mount, one.Create(mount.RootNodeId, "one"), two.Create(mount.RootNodeId, "two"));
        await SendPack(user, mount, one.Parts[0], two.Parts[0]);
        await factory.ExecuteAsync($"UPDATE UploadSessions SET ChunkCount = {DriveLimits.BatchChunkRefsMax} WHERE Id IN ('{one.Session}', '{two.Session}')");

        var commit = await user.Client.PostAsync<BatchCommitResponse>(
            Routes.MountCommitBatch(mount.Id), new BatchCommitRequest([one.Session, two.Session]));

        Assert.Null(commit.Items[0].ErrorCode);
        Assert.Equal(ErrorCodes.LimitExceeded, commit.Items[1].ErrorCode);
        Assert.Null((await user.Client.PostAsync<BatchCommitResponse>(Routes.MountCommitBatch(mount.Id), new BatchCommitRequest([two.Session]))).Items[0].ErrorCode);
    }

    private sealed class Capture<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add($"{logLevel}: {formatter(state, exception)}");
    }

    [Fact]
    public async Task A_mount_write_logs_its_lock_wait_hold_time_and_command_count()
    {
        var (user, mount) = await StartAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DriveDbContext>();
        var log = new Capture<MountWork>();
        var work = new MountWork(db, TimeProvider.System, new ChangeSignal(), log, Microsoft.Extensions.Options.Options.Create(new DriveOptions()));

        await work.RunAsync(mount.Id.Value, new Caller(user.UserId.Value, user.DeviceId.Value, false), MountRole.Owner, _ => Task.FromResult(1), CancellationToken.None);

        var line = Assert.Single(log.Lines);
        Assert.StartsWith("Debug:", line, StringComparison.Ordinal);
        Assert.Contains("waited", line, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"[1-9]\d* SQL command\(s\)"), line);
    }

    // ---- configuration ----

    [Fact]
    public void Startup_names_every_missing_required_setting_with_its_environment_variable()
    {
        var empty = new ConfigurationBuilder().Build();
        var failure = Assert.Throws<InvalidOperationException>(() => StartupChecks.Validate(empty));
        foreach (var (_, environment) in StartupChecks.Required)
        {
            Assert.Contains(environment, failure.Message, StringComparison.Ordinal);
        }

        var complete = new ConfigurationBuilder()
            .AddInMemoryCollection(StartupChecks.Required.ToDictionary(r => r.Key, r => (string?)"x"))
            .Build();
        StartupChecks.Validate(complete);
    }

    [Fact]
    public void The_keys_the_api_reads_are_the_ones_the_options_bind_and_the_bicep_sets()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Drive:Auth:SigningKey"] = "current",
                ["Drive:Auth:PreviousSigningKey"] = "previous",
                ["Drive:RateLimit:TrustedProxies:0"] = "10.0.0.0/24",
            })
            .Build();
        var options = config.GetSection(DriveOptions.SectionName).Get<DriveOptions>()!;
        Assert.Equal("current", options.Auth.SigningKey);
        Assert.Equal("previous", options.Auth.PreviousSigningKey);
        Assert.Equal(["10.0.0.0/24"], options.RateLimit.TrustedProxies);

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Drive.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var bicep = File.ReadAllText(Path.Combine(directory.FullName, "infra", "modules", "api-app.bicep"));
        // The trusted proxy settings are written once per range with the index interpolated by Bicep; that text stands for any index.
        var set = Regex.Matches(bicep, @"(?:setting|name):\s*'([A-Za-z_]+(?:__\$\{\w+\})?)'")
            .Select(m => Regex.Replace(m.Groups[1].Value, @"__\$\{\w+\}$", "__0"))
            .ToHashSet();
        foreach (var environment in StartupChecks.Required.Select(r => r.Environment)
            .Concat(StartupChecks.Recommended.Take(1).Select(r => r.Environment))
            .Append("Drive__Auth__RefreshDerivationKey")
            .Append("Drive__Auth__PreviousRefreshDerivationKey")
            .Append("Drive__RateLimit__TrustedProxies__0"))
        {
            Assert.True(set.Contains(environment), $"infra/modules/api-app.bicep does not set {environment}");
        }

        Assert.DoesNotContain(set, name => name.StartsWith("Jwt__", StringComparison.Ordinal));
    }

    [Fact]
    public void Production_refuses_to_start_without_trusted_proxies_and_development_does_not_need_them()
    {
        var settings = StartupChecks.Required.ToDictionary(r => r.Key, r => (string?)"x");
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var production = new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Production" };
        var failure = Assert.Throws<InvalidOperationException>(() => StartupChecks.Validate(config, production));
        Assert.Contains("Drive__RateLimit__TrustedProxies__0", failure.Message, StringComparison.Ordinal);

        StartupChecks.Validate(config, new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Development" });

        settings["Drive:RateLimit:TrustedProxies:0"] = "10.0.0.0/24";
        StartupChecks.Validate(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), production);
    }

    // ---- a write that cannot get the mount lock says so ----

    [Fact]
    public async Task A_write_that_cannot_get_the_mount_lock_in_time_is_a_retryable_503_not_a_timeout()
    {
        await using var quick = new ApiFactory(new Dictionary<string, string?> { ["Drive:MountLockWaitSeconds"] = "1" });
        await ((IAsyncLifetime)quick).InitializeAsync();
        var user = await TestUser.CreateAsync(quick);
        var mount = await user.CreateMountAsync();

        await using var holder = new SqlConnection(quick.ConnectionString);
        await holder.OpenAsync();
        await using var tx = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var hold = holder.CreateCommand())
        {
            hold.Transaction = tx;
            hold.CommandText = $"SELECT HeadSeq FROM Mounts WITH (UPDLOCK, ROWLOCK) WHERE Id = '{mount.Id}'";
            await hold.ExecuteScalarAsync();
        }

        var started = System.Diagnostics.Stopwatch.StartNew();
        var problem = await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.MountNodes(mount.Id), 503, ErrorCodes.ConcurrentUpdate,
            new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "late", NodeKind.File));

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), $"answered after {started.Elapsed}");
        Assert.Equal(2, problem.RetryAfterSeconds);
        await tx.RollbackAsync();

        // Nothing was applied, and the same request goes through once the lock is free.
        await user.CreateNodeAsync(mount, mount.RootNodeId, "late");
    }

    // ---- a revocation says which grant it revokes ----

    [Fact]
    public async Task Every_lease_revocation_carries_the_generation_of_the_lease_it_revokes()
    {
        var (owner, mount) = await StartAsync();
        var writer = await TestUser.CreateAsync(factory);
        var other = await TestUser.CreateAsync(factory);
        await owner.ShareAsync(mount, writer, MountRole.Writer);
        await owner.ShareAsync(mount, other, MountRole.Writer);

        static Change Revocation(ChangePage page, NodeId node) =>
            page.Changes.Single(c => c.Kind == ChangeKind.LeaseRevoked && c.NodeId == node);

        // A takeover revokes the previous holder's generation, not the new one.
        var taken = await owner.CreateFileAsync(mount, mount.RootNodeId, "taken");
        var first = await owner.LeaseAsync(taken.Id);
        var head = (await owner.ChangesAsync(mount.Id, 0, 200)).HeadSeq;
        var second = await writer.LeaseAsync(taken.Id);
        Assert.Equal(first.Generation + 1, second.Generation);
        Assert.Equal(first.Generation, Revocation(await owner.ChangesAsync(mount.Id, head), taken.Id).LeaseGeneration);

        // An owner's unlock revokes the generation that was held.
        head = (await owner.ChangesAsync(mount.Id, 0, 200)).HeadSeq;
        await owner.Client.NoContentAsync(HttpMethod.Post, Routes.NodeUnlock(taken.Id));
        Assert.Equal(second.Generation, Revocation(await owner.ChangesAsync(mount.Id, head), taken.Id).LeaseGeneration);

        // Demotion, then removal, of a member who holds leases.
        var demoted = await owner.CreateFileAsync(mount, mount.RootNodeId, "demoted");
        var demotedLease = await writer.LeaseAsync(demoted.Id);
        head = (await owner.ChangesAsync(mount.Id, 0, 200)).HeadSeq;
        await owner.ShareAsync(mount, writer, MountRole.Reader);
        Assert.Equal(demotedLease.Generation, Revocation(await owner.ChangesAsync(mount.Id, head), demoted.Id).LeaseGeneration);

        var removed = await owner.CreateFileAsync(mount, mount.RootNodeId, "removed");
        var removedLease = await other.LeaseAsync(removed.Id);
        head = (await owner.ChangesAsync(mount.Id, 0, 200)).HeadSeq;
        await owner.Client.NoContentAsync(HttpMethod.Delete, Routes.MountMember(mount.Id, other.UserId));
        Assert.Equal(removedLease.Generation, Revocation(await owner.ChangesAsync(mount.Id, head), removed.Id).LeaseGeneration);

        // The sweep's expiry of a lapsed lease does too.
        var lapsing = await owner.CreateFileAsync(mount, mount.RootNodeId, "lapsing");
        var lapsingLease = await owner.LeaseAsync(lapsing.Id);
        head = (await owner.ChangesAsync(mount.Id, 0, 200)).HeadSeq;
        await factory.AdvanceAsync(TimeSpan.FromHours(25), owner);
        await factory.SweepAsync();
        Assert.Equal(lapsingLease.Generation, Revocation(await owner.ChangesAsync(mount.Id, head), lapsing.Id).LeaseGeneration);

        // And no other kind of change has one.
        var all = await owner.ChangesAsync(mount.Id, 0, 200);
        Assert.All(all.Changes.Where(c => c.Kind != ChangeKind.LeaseRevoked), c => Assert.Null(c.LeaseGeneration));
    }
}
