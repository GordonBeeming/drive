using System.Net;
using System.Text.Json;
using Drive.Api.Data;
using Drive.Api.Storage;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Drive.Api.Tests;

/// <summary>Regressions for the findings of the first independent review of the API.</summary>
public sealed class ReviewTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Upload(NodeId Node, UploadSessionId Session, byte[] Content, List<(ChunkRef Ref, byte[] Bytes)> Parts)
    {
        public DeclareIntentRequest Intent(long baseVersion = 0) =>
            new(Session, baseVersion, ContentHash.Compute(Content), Content.Length, Parts.Select(p => p.Ref).ToList());

        public BatchIntentItem Item(NodeId? parent = null, string? name = null, long baseVersion = 0) =>
            new(Session, Node, parent is { } p ? new NewFile(p, name!) : null, baseVersion, ContentHash.Compute(Content), Content.Length, Parts.Select(x => x.Ref).ToList());
    }

    private static Upload NewUpload(int length = 2500, int chunk = 1000, NodeId? node = null)
    {
        var content = TestUser.RandomBytes(length);
        return new Upload(node ?? NodeId.New(), UploadSessionId.New(), content, TestUser.Split(content, chunk));
    }

    private async Task<(TestUser Owner, MountInfo Mount)> StartAsync()
    {
        var owner = await TestUser.CreateAsync(factory);
        return (owner, await owner.CreateMountAsync());
    }

    private static async Task SendAsync(TestUser who, MountInfo mount, params (ChunkRef Ref, byte[] Bytes)[] chunks)
    {
        var writer = new ChunkPackWriter();
        foreach (var (r, bytes) in chunks)
        {
            writer.TryAdd(r.Hash, bytes);
        }

        var content = new ByteArrayContent(await writer.ToArrayAsync());
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(DriveMediaTypes.ChunkPack);
        using var response = await who.Client.SendAsync(HttpMethod.Put, Routes.MountChunks(mount.Id), content: content);
        await ApiClient.EnsureAsync(response, HttpStatusCode.OK);
    }

    // ---- 6: refresh rotation against family revocation ----

    [Fact]
    public async Task A_refresh_waiting_for_the_family_lock_cannot_mint_a_token_after_a_logout_revoked_the_family()
    {
        var user = await TestUser.CreateAsync(factory);
        var anonymous = new ApiClient(factory.CreateClient());
        var token = user.Tokens.RefreshToken;
        var family = factory.WithDb(db => db.RefreshTokens.Single(t => t.UserId == user.UserId.Value && t.DeviceId == user.DeviceId.Value && t.RevokedAt == null).FamilyId);

        // Stands in for a logout that took the family lock first: this transaction holds it, and revokes the family before releasing it.
        await using var holder = new SqlConnection(factory.ConnectionString);
        await holder.OpenAsync();
        await using var tx = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var take = holder.CreateCommand())
        {
            take.Transaction = tx;
            take.CommandText = "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @name, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000; SELECT @r;";
            take.Parameters.AddWithValue("@name", $"refresh-family:{family:N}");
            Assert.True(Convert.ToInt32(await take.ExecuteScalarAsync()) >= 0);
        }

        var refresh = anonymous.SendAsync(HttpMethod.Post, Routes.Refresh, new RefreshRequest(token));
        await Task.Delay(500);
        Assert.False(refresh.IsCompleted, "the refresh should be waiting for the family lock");

        await using (var revoke = holder.CreateCommand())
        {
            revoke.Transaction = tx;
            revoke.CommandText = "UPDATE RefreshTokens SET RevokedAt = SYSDATETIMEOFFSET() WHERE FamilyId = @family AND RevokedAt IS NULL";
            revoke.Parameters.AddWithValue("@family", family);
            await revoke.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
        using var response = await refresh;

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, factory.WithDb(db => db.RefreshTokens.Count(t => t.FamilyId == family && t.RevokedAt == null)));
        Assert.Equal(1, factory.WithDb(db => db.RefreshTokens.Count(t => t.FamilyId == family)));
    }

    [Fact]
    public async Task A_logout_arriving_after_a_refresh_revokes_the_token_the_refresh_issued()
    {
        var user = await TestUser.CreateAsync(factory);
        var client = new ApiClient(factory.CreateClient());
        var successor = await client.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(user.Tokens.RefreshToken));

        await client.NoContentAsync(HttpMethod.Post, Routes.Logout, new LogoutRequest(user.Tokens.RefreshToken));

        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new RefreshRequest(successor.RefreshToken));
        Assert.Equal(0, factory.WithDb(db => db.RefreshTokens.Count(t => t.UserId == user.UserId.Value && t.DeviceId == user.DeviceId.Value && t.RevokedAt == null)));
    }

    // ---- 7: authorisation inside the lock ----

    /// <summary>Holds the mount's lock from outside, so a request queues at it, then lets the test change the world first.</summary>
    private async Task<HttpResponseMessage> QueuedBehindAsync(MountInfo mount, Func<Task<HttpResponseMessage>> request, string whileLocked)
    {
        await using var holder = new SqlConnection(factory.ConnectionString);
        await holder.OpenAsync();
        await using var tx = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var lockRow = holder.CreateCommand())
        {
            lockRow.Transaction = tx;
            lockRow.CommandText = $"SELECT HeadSeq FROM Mounts WITH (UPDLOCK, ROWLOCK) WHERE Id = '{mount.Id}'";
            await lockRow.ExecuteScalarAsync();
        }

        var pending = request();
        await Task.Delay(700);
        Assert.False(pending.IsCompleted, "the request should be waiting for the mount lock");
        await using (var change = holder.CreateCommand())
        {
            change.Transaction = tx;
            change.CommandText = whileLocked;
            await change.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
        return await pending;
    }

    [Fact]
    public async Task An_owner_removed_while_a_share_waits_for_the_lock_cannot_grant_access()
    {
        var (owner, mount) = await StartAsync();
        var second = await TestUser.CreateAsync(factory);
        var guest = await TestUser.CreateAsync(factory);
        await owner.ShareAsync(mount, second, MountRole.Owner);

        using var response = await QueuedBehindAsync(
            mount,
            () => second.Client.SendAsync(HttpMethod.Post, Routes.MountMembers(mount.Id), new ShareMountRequest(guest.Email, MountRole.Owner)),
            $"DELETE FROM MountMembers WHERE MountId = '{mount.Id}' AND UserId = '{second.UserId}'");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await guest.Client.ExpectAsync(HttpMethod.Get, Routes.Mount(mount.Id), 404, ErrorCodes.NotFound);
    }

    [Fact]
    public async Task A_writer_demoted_while_a_write_waits_for_the_lock_is_refused()
    {
        var (owner, mount) = await StartAsync();
        var writer = await TestUser.CreateAsync(factory);
        await owner.ShareAsync(mount, writer, MountRole.Writer);

        using var response = await QueuedBehindAsync(
            mount,
            () => writer.Client.SendAsync(HttpMethod.Post, Routes.MountNodes(mount.Id), new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "late", NodeKind.File)),
            $"UPDATE MountMembers SET Role = 0 WHERE MountId = '{mount.Id}' AND UserId = '{writer.UserId}'");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null((await owner.Client.GetAsync<NodePage>(Routes.NodeChildren(mount.RootNodeId))).Items.FirstOrDefault(n => n.Name == "late"));
    }

    [Fact]
    public async Task A_batch_waiting_for_the_lock_is_refused_if_the_caller_was_removed()
    {
        var (owner, mount) = await StartAsync();
        var writer = await TestUser.CreateAsync(factory);
        await owner.ShareAsync(mount, writer, MountRole.Writer);
        var upload = NewUpload();

        using var response = await QueuedBehindAsync(
            mount,
            () => writer.Client.SendAsync(HttpMethod.Post, Routes.MountIntentsBatch(mount.Id), new BatchDeclareIntentsRequest([upload.Item(mount.RootNodeId, "late")])),
            $"DELETE FROM MountMembers WHERE MountId = '{mount.Id}' AND UserId = '{writer.UserId}'");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---- 9: a refused item changes nothing ----

    [Fact]
    public async Task A_batch_item_with_a_stale_base_version_leaves_the_lease_and_the_feed_alone()
    {
        var (owner, mount) = await StartAsync();
        var other = await TestUser.CreateAsync(factory);
        await owner.ShareAsync(mount, other, MountRole.Writer);
        var file = await owner.CreateNodeAsync(mount, mount.RootNodeId, "f");
        await owner.UploadAsync(file, TestUser.RandomBytes(500));
        var held = await other.LeaseAsync(file.Id);
        var head = (await owner.ChangesAsync(mount.Id, 0, 200)).HeadSeq;

        var stale = NewUpload(300, node: file.Id);
        var batch = await owner.Client.PostAsync<BatchDeclareIntentsResponse>(
            Routes.MountIntentsBatch(mount.Id), new BatchDeclareIntentsRequest([stale.Item(baseVersion: 0)]));

        Assert.Equal(ErrorCodes.VersionConflict, batch.Items[0].ErrorCode);
        Assert.Equal(other.DeviceId.Value, factory.WithDb(db => db.Leases.Single(l => l.NodeId == file.Id.Value).DeviceId));
        Assert.Equal(held.ExpiresAt, factory.WithDb(db => db.Leases.Single(l => l.NodeId == file.Id.Value).ExpiresAt));
        Assert.Equal(head, (await owner.ChangesAsync(mount.Id, 0, 200)).HeadSeq);

        // The single route cannot reach the version check without the lease, and changes nothing either.
        await owner.Client.ExpectAsync(HttpMethod.Post, Routes.NodeIntent(file.Id), 409, ErrorCodes.LeaseNotHeld, stale.Intent(0));
        Assert.Equal(other.DeviceId.Value, factory.WithDb(db => db.Leases.Single(l => l.NodeId == file.Id.Value).DeviceId));
        Assert.Equal(head, (await owner.ChangesAsync(mount.Id, 0, 200)).HeadSeq);
    }

    // ---- 10: lapsed leases reach their holder ----

    [Fact]
    public async Task The_sweep_announces_a_lapsed_lease_to_its_holder_before_removing_it()
    {
        var (a, mount) = await StartAsync();
        var b = await TestUser.CreateAsync(factory);
        await a.ShareAsync(mount, b, MountRole.Writer);
        var file = await a.CreateFileAsync(mount, mount.RootNodeId, "f");
        await a.LeaseAsync(file.Id);
        var head = (await a.ChangesAsync(mount.Id, 0)).HeadSeq;

        await factory.AdvanceAsync(TimeSpan.FromHours(25), a, b);
        var report = await factory.SweepAsync();

        Assert.True(report.LeasesRemoved >= 1);
        var feed = await a.ChangesAsync(mount.Id, head);
        var revoked = Assert.Single(feed.Changes, c => c.NodeId == file.Id);
        Assert.Equal(ChangeKind.LeaseRevoked, revoked.Kind);
        Assert.Equal(a.DeviceId, revoked.TargetDeviceId);
        Assert.Equal(head + 1, revoked.Seq);
        Assert.Equal(0, factory.WithDb(db => db.Leases.Count(l => l.NodeId == file.Id.Value)));

        // The next grant has nobody left to tell, and a second sweep writes nothing more.
        Assert.Null((await b.LeaseAsync(file.Id)).PreviousHolder);
        var after = (await a.ChangesAsync(mount.Id, 0, 200)).HeadSeq;
        await factory.SweepAsync();
        Assert.Equal(after, (await a.ChangesAsync(mount.Id, 0, 200)).HeadSeq);
    }

    // ---- 11: what a version may be ----

    [Fact]
    public async Task A_manifest_that_disagrees_with_a_stored_chunk_is_refused_at_declare_and_at_commit()
    {
        var (user, mount) = await StartAsync();
        var first = NewUpload(1000, 1000);
        await user.Client.PostAsync<BatchDeclareIntentsResponse>(Routes.MountIntentsBatch(mount.Id), new BatchDeclareIntentsRequest([first.Item(mount.RootNodeId, "one")]));
        await SendAsync(user, mount, first.Parts[0]);

        // The same chunk listed at one byte less.
        var lie = new ChunkRef(first.Parts[0].Ref.Hash, 999);
        var node = await user.CreateNodeAsync(mount, mount.RootNodeId, "two");
        await user.LeaseAsync(node.Id);
        await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeIntent(node.Id), 400, ErrorCodes.InvalidRequest,
            new DeclareIntentRequest(UploadSessionId.New(), 0, lie.Hash, 999, [lie]));
        var batch = await user.Client.PostAsync<BatchDeclareIntentsResponse>(
            Routes.MountIntentsBatch(mount.Id),
            new BatchDeclareIntentsRequest([new BatchIntentItem(UploadSessionId.New(), NodeId.New(), new NewFile(mount.RootNodeId, "three"), 0, lie.Hash, 999, [lie])]));
        Assert.Equal(ErrorCodes.InvalidRequest, batch.Items[0].ErrorCode);

        // A session whose manifest was altered after the chunk arrived cannot commit, one at a time or in a batch.
        var ok = NewUpload(1000, 1000);
        var okNode = await user.CreateNodeAsync(mount, mount.RootNodeId, "four");
        await user.LeaseAsync(okNode.Id);
        var session = ok with { Node = okNode.Id };
        await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(okNode.Id), session.Intent());
        await SendAsync(user, mount, ok.Parts[0]);
        await factory.ExecuteAsync($"UPDATE UploadSessionChunks SET Size = 999 WHERE SessionId = '{session.Session}'");
        await user.Client.ExpectAsync(HttpMethod.Post, Routes.UploadCommit(session.Session), 400, ErrorCodes.InvalidRequest);
        var commit = await user.Client.PostAsync<BatchCommitResponse>(Routes.MountCommitBatch(mount.Id), new BatchCommitRequest([session.Session]));
        Assert.Equal(ErrorCodes.InvalidRequest, commit.Items[0].ErrorCode);
        Assert.Equal(0, await VersionCountAsync(okNode.Id));
    }

    private Task<int> VersionCountAsync(NodeId node) => Task.FromResult(factory.WithDb(db => db.FileVersions.Count(v => v.NodeId == node.Value)));

    [Fact]
    public async Task The_hash_of_a_single_chunk_file_must_be_its_chunks_hash()
    {
        var (user, mount) = await StartAsync();
        var node = await user.CreateNodeAsync(mount, mount.RootNodeId, "f");
        await user.LeaseAsync(node.Id);
        var chunk = new ChunkRef(ContentHash.Compute([1, 2, 3]), 3);

        await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeIntent(node.Id), 400, ErrorCodes.InvalidRequest,
            new DeclareIntentRequest(UploadSessionId.New(), 0, ContentHash.Compute([9, 9, 9]), 3, [chunk]));
        var batch = await user.Client.PostAsync<BatchDeclareIntentsResponse>(
            Routes.MountIntentsBatch(mount.Id),
            new BatchDeclareIntentsRequest([new BatchIntentItem(UploadSessionId.New(), NodeId.New(), new NewFile(mount.RootNodeId, "g"), 0, ContentHash.Compute([9, 9, 9]), 3, [chunk])]));
        Assert.Equal(ErrorCodes.InvalidRequest, batch.Items[0].ErrorCode);
    }

    // ---- 12: the feed never skips a pruned prefix ----

    [Fact]
    public async Task A_feed_page_always_starts_at_the_next_number_or_is_refused_while_the_sweep_prunes()
    {
        var (user, mount) = await StartAsync();
        for (var i = 0; i < 20; i++)
        {
            await user.CreateNodeAsync(mount, mount.RootNodeId, $"old{i}");
        }

        // The first twenty become older than the retention; the last ten are new.
        await factory.AdvanceAsync(TimeSpan.FromDays(2), user);
        for (var i = 0; i < 10; i++)
        {
            await user.CreateNodeAsync(mount, mount.RootNodeId, $"new{i}");
        }

        async Task<(HttpStatusCode Status, long? FirstSeq)> PageAsync(long since)
        {
            using var response = await user.Client.SendAsync(HttpMethod.Get, Routes.MountChanges(mount.Id, since, 5));
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return (response.StatusCode, null);
            }

            var page = await ApiClient.ReadAsync<ChangePage>(response);
            return (response.StatusCode, page.Changes.Count > 0 ? page.Changes[0].Seq : null);
        }

        // Read before the sweep starts, so at least one page is certain to come back with changes.
        var warm = await PageAsync(24);
        Assert.Equal(25, warm.FirstSeq);

        // Batches of two, so the prefix goes away in many small steps while pages are being read. Readers stay at 10
        // or later, which keeps the device cursor from holding the prune back below that.
        var pruner = Task.Run(() => factory.SweepAsync(o =>
        {
            o.ChangeRetentionDays = 1;
            o.BatchSize = 2;
        }));
        var random = new Random(7);
        var pages = 1;
        do
        {
            var since = random.Next(10, 25);
            var (status, first) = await PageAsync(since);
            if (status == HttpStatusCode.OK)
            {
                Assert.True(first is null || first == since + 1, $"a page after {since} began at {first}");
                pages += first is null ? 0 : 1;
            }
            else
            {
                Assert.Equal(HttpStatusCode.Gone, status);
            }
        }
        while (!pruner.IsCompleted);

        var report = await pruner;
        var prunedThrough = factory.WithDb(db => db.Mounts.Single(m => m.Id == mount.Id.Value).PrunedThroughSeq);

        // The sweep is system-wide and this fixture's database is shared, so only this mount's own watermark is read.
        Assert.True(report.ChangesPruned >= 10 && prunedThrough >= 10, $"pruned through {prunedThrough}, so the test did not exercise pruning");
        Assert.True(pages >= 1);

        // Settled: a cursor inside the pruned prefix is refused, the first kept change is reachable.
        Assert.Equal(HttpStatusCode.Gone, (await PageAsync(prunedThrough - 1)).Status);
        Assert.Equal(prunedThrough + 1, (await PageAsync(prunedThrough)).FirstSeq);
    }

    // ---- 13: write access and expiry ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Taking_write_access_away_revokes_the_leases_and_open_uploads_of_that_member(bool remove)
    {
        var (owner, mount) = await StartAsync();
        var writer = await TestUser.CreateAsync(factory);
        await owner.ShareAsync(mount, writer, MountRole.Writer);
        var file = await owner.CreateFileAsync(mount, mount.RootNodeId, "f");
        await writer.LeaseAsync(file.Id);
        var upload = NewUpload(node: file.Id);
        await writer.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), upload.Intent(baseVersion: 1));
        var head = (await owner.ChangesAsync(mount.Id, 0, 200)).HeadSeq;

        if (remove)
        {
            await owner.Client.NoContentAsync(HttpMethod.Delete, Routes.MountMember(mount.Id, writer.UserId));
        }
        else
        {
            await owner.ShareAsync(mount, writer, MountRole.Reader);
        }

        Assert.Equal(0, factory.WithDb(db => db.Leases.Count(l => l.NodeId == file.Id.Value)));
        Assert.Equal(UploadState.Aborted, factory.WithDb(db => db.UploadSessions.Single(s => s.Id == upload.Session.Value).State));
        var feed = await owner.ChangesAsync(mount.Id, head);
        Assert.Contains(feed.Changes, c => c.Kind == ChangeKind.LeaseRevoked && c.TargetDeviceId == writer.DeviceId && c.NodeId == file.Id);
        Assert.Null((await owner.LeaseAsync(file.Id)).PreviousHolder);
    }

    [Fact]
    public async Task Mount_level_chunk_progress_moves_the_session_and_its_lease_together()
    {
        var (user, mount) = await StartAsync();
        var upload = NewUpload(3000, 1000);
        await user.Client.PostAsync<BatchDeclareIntentsResponse>(Routes.MountIntentsBatch(mount.Id), new BatchDeclareIntentsRequest([upload.Item(mount.RootNodeId, "f")]));
        await factory.AdvanceAsync(TimeSpan.FromHours(10), user);

        await SendAsync(user, mount, upload.Parts[0]);

        var (session, lease) = factory.WithDb(db => (
            db.UploadSessions.Single(s => s.Id == upload.Session.Value).ExpiresAt,
            db.Leases.Single(l => l.NodeId == upload.Node.Value).ExpiresAt));
        Assert.Equal(session, lease);
        Assert.True(session > factory.Clock.GetUtcNow().AddHours(23));
    }

    // ---- 14 and 15: ids that are taken, and what a replay must match ----

    [Fact]
    public async Task A_taken_id_gets_the_same_answer_whether_it_is_in_the_callers_mount_or_another()
    {
        var (owner, mount) = await StartAsync();
        var stranger = await TestUser.CreateAsync(factory);
        var own = await stranger.CreateMountAsync();
        var ownerFile = await owner.CreateNodeAsync(mount, mount.RootNodeId, "secret");
        var strangersFile = await stranger.CreateNodeAsync(own, own.RootNodeId, "mine");

        // A node id in another mount and one in the caller's own mount, each asked for with different values.
        var elsewhere = await stranger.Client.ExpectAsync(
            HttpMethod.Post, Routes.MountNodes(own.Id), 409, ErrorCodes.AlreadyExists,
            new CreateNodeRequest(ownerFile.Id, own.RootNodeId, "probe", NodeKind.File));
        var here = await stranger.Client.ExpectAsync(
            HttpMethod.Post, Routes.MountNodes(own.Id), 409, ErrorCodes.AlreadyExists,
            new CreateNodeRequest(strangersFile.Id, own.RootNodeId, "probe", NodeKind.File));
        Assert.Equal(here.Detail, elsewhere.Detail);
        Assert.Equal(here.Title, elsewhere.Title);

        var theirs = NewUpload();
        await owner.Client.PostAsync<BatchDeclareIntentsResponse>(Routes.MountIntentsBatch(mount.Id), new BatchDeclareIntentsRequest([theirs.Item(mount.RootNodeId, "t")]));
        var mine = NewUpload();
        await stranger.Client.PostAsync<BatchDeclareIntentsResponse>(Routes.MountIntentsBatch(own.Id), new BatchDeclareIntentsRequest([mine.Item(own.RootNodeId, "m")]));
        var mineFile = await stranger.CreateNodeAsync(own, own.RootNodeId, "m2");
        await stranger.LeaseAsync(mineFile.Id);

        var probeElsewhere = await stranger.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeIntent(mineFile.Id), 409, ErrorCodes.AlreadyExists,
            new DeclareIntentRequest(theirs.Session, 0, ContentHash.Compute(theirs.Content), theirs.Content.Length, theirs.Parts.Select(p => p.Ref).ToList()));
        var probeHere = await stranger.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeIntent(mineFile.Id), 409, ErrorCodes.AlreadyExists,
            new DeclareIntentRequest(mine.Session, 0, ContentHash.Compute(theirs.Content), theirs.Content.Length, theirs.Parts.Select(p => p.Ref).ToList()));
        Assert.Equal(probeHere.Detail, probeElsewhere.Detail);
    }

    [Fact]
    public async Task An_intent_replay_must_be_the_same_request_on_both_routes()
    {
        var (user, mount) = await StartAsync();
        var file = await user.CreateNodeAsync(mount, mount.RootNodeId, "f");
        var other = await user.CreateNodeAsync(mount, mount.RootNodeId, "g");
        await user.LeaseAsync(file.Id);
        await user.LeaseAsync(other.Id);
        var upload = NewUpload(3000, 1000, file.Id);
        await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), upload.Intent());

        // The same session id aimed at another node.
        await user.Client.ExpectAsync(HttpMethod.Post, Routes.NodeIntent(other.Id), 409, ErrorCodes.AlreadyExists, upload.Intent());

        // The same chunks in another order; the count and the set are unchanged.
        var swapped = upload.Intent() with { Chunks = [upload.Parts[1].Ref, upload.Parts[0].Ref, upload.Parts[2].Ref] };
        await user.Client.ExpectAsync(HttpMethod.Post, Routes.NodeIntent(file.Id), 409, ErrorCodes.AlreadyExists, swapped);

        // The same hashes at other sizes (same total).
        var resized = upload.Intent() with { Chunks = [new ChunkRef(upload.Parts[0].Ref.Hash, 900), new ChunkRef(upload.Parts[1].Ref.Hash, 1100), upload.Parts[2].Ref] };
        await user.Client.ExpectAsync(HttpMethod.Post, Routes.NodeIntent(file.Id), 409, ErrorCodes.AlreadyExists, resized);

        // And the identical request still replays.
        _ = await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), upload.Intent());

        // The batch route compares the same things.
        var batchUpload = NewUpload(3000, 1000);
        var item = batchUpload.Item(mount.RootNodeId, "b");
        await user.Client.PostAsync<BatchDeclareIntentsResponse>(Routes.MountIntentsBatch(mount.Id), new BatchDeclareIntentsRequest([item]));
        var reordered = item with { Chunks = [item.Chunks[1], item.Chunks[0], item.Chunks[2]] };
        var elsewhere = item with { NodeId = NodeId.New() };
        var repeat = await user.Client.PostAsync<BatchDeclareIntentsResponse>(
            Routes.MountIntentsBatch(mount.Id), new BatchDeclareIntentsRequest([item, reordered, elsewhere]));
        Assert.Equal([null, ErrorCodes.AlreadyExists, ErrorCodes.AlreadyExists], repeat.Items.Select(i => i.ErrorCode));
    }

    // ---- 16: batch edge cases ----

    [Fact]
    public async Task Repeating_a_batch_of_a_parent_and_its_child_answers_both_and_a_duplicated_session_id_only_fails_its_own_item()
    {
        var (user, mount) = await StartAsync();
        var parent = NodeId.New();
        var child = NodeId.New();
        var request = new BatchCreateNodesRequest(
        [
            new CreateNodeRequest(parent, mount.RootNodeId, "dir", NodeKind.Folder),
            new CreateNodeRequest(child, parent, "kid.txt", NodeKind.File),
        ]);
        await user.Client.PostAsync<BatchCreateNodesResponse>(Routes.MountNodesBatch(mount.Id), request);

        var repeat = await user.Client.PostAsync<BatchCreateNodesResponse>(Routes.MountNodesBatch(mount.Id), request);
        Assert.All(repeat.Items, i => Assert.Null(i.ErrorCode));

        var a = NewUpload();
        var b = NewUpload();
        var clash = b with { Session = a.Session };
        var response = await user.Client.PostAsync<BatchDeclareIntentsResponse>(
            Routes.MountIntentsBatch(mount.Id),
            new BatchDeclareIntentsRequest([a.Item(mount.RootNodeId, "a"), clash.Item(mount.RootNodeId, "b")]));
        Assert.Equal([null, ErrorCodes.InvalidRequest], response.Items.Select(i => i.ErrorCode));
        Assert.Equal("a", (await user.Client.GetAsync<NodeInfo>(Routes.Node(a.Node))).Name);
    }

    // ---- 17: the largest manifest fits ----

    [Fact]
    public async Task The_largest_manifest_serialises_well_inside_the_request_cap_and_is_accepted()
    {
        var (user, mount) = await StartAsync();
        var node = await user.CreateNodeAsync(mount, mount.RootNodeId, "huge");
        await user.LeaseAsync(node.Id);
        var chunks = Enumerable.Range(0, DriveLimits.ChunkListMax)
            .Select(i => new ChunkRef(ContentHash.Compute(BitConverter.GetBytes(i)), DriveLimits.ChunkMaxBytes - (i % 1000)))
            .ToList();
        var request = new DeclareIntentRequest(UploadSessionId.New(), 0, ContentHash.Compute([0]), chunks.Sum(c => (long)c.Size), chunks);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, DriveJsonContext.Default.DeclareIntentRequest).Length;
        Assert.True(bytes < DriveLimits.RequestMaxBytes * 0.7, $"{bytes:N0} bytes for {chunks.Count} chunks");

        var response = await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(node.Id), request);
        Assert.Equal(DriveLimits.ChunkListMax, response.MissingChunks.Count);
    }

    // ---- 19: blob deletes survive a failure ----

    private sealed class FailingStore(IChunkStore inner) : IChunkStore
    {
        public Task PutAsync(Guid mountId, ContentHash hash, ReadOnlyMemory<byte> content, CancellationToken ct) => inner.PutAsync(mountId, hash, content, ct);

        public Task<ChunkDownload> OpenAsync(Guid mountId, ContentHash hash, CancellationToken ct) => inner.OpenAsync(mountId, hash, ct);

        public Task<bool> DeleteIfOlderThanAsync(Guid mountId, ContentHash hash, DateTimeOffset unmodifiedSince, CancellationToken ct) =>
            throw new ChunkStoreUnavailableException(new HttpRequestException("storage is down"));

        public IAsyncEnumerable<StoredChunkBlob> ListOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct) => inner.ListOlderThanAsync(cutoff, ct);
    }

    [Fact]
    public async Task A_blob_delete_that_fails_after_its_row_is_gone_is_finished_by_the_next_sweep()
    {
        var (user, mount) = await StartAsync();
        var upload = NewUpload(2000, 1000);
        await user.Client.PostAsync<BatchDeclareIntentsResponse>(Routes.MountIntentsBatch(mount.Id), new BatchDeclareIntentsRequest([upload.Item(mount.RootNodeId, "f")]));
        await SendAsync(user, mount, upload.Parts.ToArray());
        await user.Client.NoContentAsync(HttpMethod.Delete, Routes.Upload(upload.Session));
        await factory.AdvanceAsync(TimeSpan.FromHours(50), user);

        var broken = factory.BuildOps();
        broken.Services.AddSingleton<IChunkStore>(sp => new FailingStore(new BlobChunkStore(BlobChunkStore.CreateContainer(factory.BlobConnectionString, new Drive.Api.Infrastructure.StorageOptions { Container = factory.ContainerName }))));
        using (var host = broken.Build())
        {
            await Assert.ThrowsAsync<ChunkStoreUnavailableException>(
                () => host.Services.GetRequiredService<Drive.Api.Migrator.SweepCommand>().RunReportAsync(CancellationToken.None));
        }

        Assert.Equal(0, factory.WithDb(db => db.Chunks.Count(c => c.MountId == mount.Id.Value)));
        Assert.Equal(2, factory.WithDb(db => db.PendingBlobDeletes.Count(p => p.MountId == mount.Id.Value)));
        Assert.True(await factory.BlobExistsAsync(mount.Id, upload.Parts[0].Ref.Hash));

        var report = await factory.SweepAsync();

        Assert.Equal(2, report.BlobsRemoved);
        Assert.False(await factory.BlobExistsAsync(mount.Id, upload.Parts[0].Ref.Hash));
        Assert.False(await factory.BlobExistsAsync(mount.Id, upload.Parts[1].Ref.Hash));
        Assert.Equal(0, factory.WithDb(db => db.PendingBlobDeletes.Count()));
    }
}
