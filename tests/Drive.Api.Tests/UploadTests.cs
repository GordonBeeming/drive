using System.Net;
using System.Net.Http.Headers;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Api.Tests;

public sealed class UploadTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private const int Chunk = 64 * 1024;

    private async Task<(TestUser User, MountInfo Mount, NodeInfo File)> StartAsync()
    {
        var user = await TestUser.CreateAsync(factory);
        var mount = await user.CreateMountAsync();
        return (user, mount, await user.CreateNodeAsync(mount, mount.RootNodeId, "file.bin"));
    }

    private static DeclareIntentRequest Intent(UploadSessionId id, long baseVersion, byte[] content, int chunkSize = Chunk) =>
        new(id, baseVersion, ContentHash.Compute(content), content.Length, TestUser.Split(content, chunkSize).Select(p => p.Ref).ToList());

    [Fact]
    public async Task A_file_goes_up_in_chunks_and_comes_back_byte_for_byte()
    {
        var (user, mount, file) = await StartAsync();
        var content = TestUser.RandomBytes(Chunk * 3 + 1234);

        var result = await user.UploadAsync(file, content);

        Assert.Equal(4, result.Chunks.Count);
        Assert.Equal(4, result.Intent.MissingChunks.Count);
        Assert.Equal(1, result.Commit.Version.Number);
        Assert.Equal(content.Length, result.Commit.Version.Size);
        Assert.Equal(ContentHash.Compute(content), result.Commit.Version.Hash);
        Assert.Equal(user.DeviceId, result.Commit.Version.DeviceId);
        Assert.Equal(result.Commit.Version.Id, result.Commit.Node.Version!.Id);

        var list = await user.Client.GetAsync<VersionChunkList>(Routes.VersionChunks(result.Commit.Version.Id));
        Assert.Equal(result.Chunks, list.Chunks);
        Assert.Equal(mount.Id, list.MountId);
        Assert.Equal(file.Id, list.NodeId);

        var assembled = new List<byte>();
        foreach (var chunk in list.Chunks)
        {
            using var response = await user.Client.SendAsync(HttpMethod.Get, Routes.MountChunk(mount.Id, chunk.Hash));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(DriveMediaTypes.OctetStream, response.Content.Headers.ContentType?.MediaType);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal(chunk.Size, bytes.Length);
            Assert.Equal(chunk.Hash, ContentHash.Compute(bytes));
            assembled.AddRange(bytes);
        }

        Assert.Equal(content, assembled.ToArray());
        Assert.True(await factory.BlobExistsAsync(mount.Id, list.Chunks[0].Hash));

        var feed = await user.ChangesAsync(mount.Id, 0);
        var committed = feed.Changes.Single(c => c.Kind == ChangeKind.VersionCommitted);
        Assert.Equal(result.Commit.Version.Id, committed.Version!.Id);
        Assert.Equal(file.Id, committed.NodeId);
    }

    [Fact]
    public async Task A_second_version_that_shares_chunks_reports_only_the_new_ones_missing()
    {
        var (user, mount, file) = await StartAsync();
        var v1 = TestUser.RandomBytes(Chunk * 5);
        await user.UploadAsync(file, v1);

        var v2 = (byte[])v1.Clone();
        v2[Chunk * 2 + 5] ^= 0xFF;
        var second = await user.UploadAsync(file, v2);

        Assert.Equal(2, second.Commit.Version.Number);
        Assert.Single(second.Intent.MissingChunks);
        Assert.Equal(1, second.ChunksSent);
        Assert.Equal(second.Chunks[2].Hash, second.Intent.MissingChunks[0]);

        // An identical file uploads nothing at all.
        var third = await user.UploadAsync(file, v2);
        Assert.Empty(third.Intent.MissingChunks);
        Assert.Equal(3, third.Commit.Version.Number);

        var otherFile = await user.CreateNodeAsync(mount, mount.RootNodeId, "copy.bin");
        var copy = await user.UploadAsync(otherFile, v2);
        Assert.Empty(copy.Intent.MissingChunks);
    }

    [Fact]
    public async Task Repeated_content_inside_one_file_is_listed_once_and_uploaded_once()
    {
        var (user, _, file) = await StartAsync();
        var block = TestUser.RandomBytes(Chunk);
        var content = block.Concat(block).Concat(block).ToArray();

        var result = await user.UploadAsync(file, content);

        Assert.Equal(3, result.Chunks.Count);
        Assert.Single(result.Intent.MissingChunks);
        var list = await user.Client.GetAsync<VersionChunkList>(Routes.VersionChunks(result.Commit.Version.Id));
        Assert.Equal(3, list.Chunks.Count);
    }

    [Fact]
    public async Task An_empty_file_commits_with_no_chunks()
    {
        var (user, _, file) = await StartAsync();
        var result = await user.UploadAsync(file, []);

        Assert.Equal(0, result.Commit.Version.Size);
        Assert.Empty(result.Intent.MissingChunks);
        Assert.Empty((await user.Client.GetAsync<VersionChunkList>(Routes.VersionChunks(result.Commit.Version.Id))).Chunks);

        await user.LeaseAsync(file.Id);
        await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeIntent(file.Id), 400, ErrorCodes.InvalidRequest,
            new DeclareIntentRequest(UploadSessionId.New(), 1, ContentHash.Compute([9]), 0, []));
    }

    [Fact]
    public async Task Intent_chunk_upload_and_commit_are_each_safe_to_repeat()
    {
        var (user, mount, file) = await StartAsync();
        var content = TestUser.RandomBytes(Chunk * 2);
        var parts = TestUser.Split(content, Chunk);
        await user.LeaseAsync(file.Id);
        var session = UploadSessionId.New();
        var request = Intent(session, 0, content);

        var first = await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), request);
        var second = await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), request);
        Assert.Equal(first.MissingChunks, second.MissingChunks);
        Assert.Equal(first.ExpiresAt, second.ExpiresAt);

        var writer = new ChunkPackWriter();
        Assert.True(writer.TryAdd(parts[0].Ref.Hash, parts[0].Bytes));
        var sent = await user.PutPackAsync(session, writer);
        Assert.Equal([parts[0].Ref.Hash], sent.Stored);
        Assert.Equal([parts[1].Ref.Hash], sent.MissingChunks);

        var resent = await user.PutPackAsync(session, writer);
        Assert.Empty(resent.Stored);
        Assert.Equal([parts[0].Ref.Hash], resent.AlreadyPresent);

        await user.SendMissingAsync(session, sent.MissingChunks, parts);
        var commit = await user.Client.SendAsync<CommitUploadResponse>(HttpMethod.Post, Routes.UploadCommit(session));
        var again = await user.Client.SendAsync<CommitUploadResponse>(HttpMethod.Post, Routes.UploadCommit(session));
        Assert.Equal(commit.Version, again.Version);
        Assert.Equal(commit.Node, again.Node);

        // After the commit, repeating the intent still answers and nothing is missing.
        var late = await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), request);
        Assert.Empty(late.MissingChunks);

        var feed = await user.ChangesAsync(mount.Id, 0);
        Assert.Single(feed.Changes, c => c.Kind == ChangeKind.VersionCommitted);
        Assert.Equal(1, factory.WithDb(db => db.FileVersions.Count(v => v.NodeId == file.Id.Value)));
    }

    [Fact]
    public async Task The_same_session_id_with_different_content_is_a_conflict()
    {
        var (user, _, file) = await StartAsync();
        await user.LeaseAsync(file.Id);
        var session = UploadSessionId.New();
        await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), Intent(session, 0, TestUser.RandomBytes(100)));

        await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeIntent(file.Id), 409, ErrorCodes.AlreadyExists,
            Intent(session, 0, TestUser.RandomBytes(100)));
    }

    [Fact]
    public async Task A_stale_base_version_is_refused_at_intent_and_at_commit()
    {
        var (user, _, file) = await StartAsync();
        await user.UploadAsync(file, TestUser.RandomBytes(500));

        await user.LeaseAsync(file.Id);
        await user.Client.ExpectAsync(HttpMethod.Post, Routes.NodeIntent(file.Id), 409, ErrorCodes.VersionConflict, Intent(UploadSessionId.New(), 0, TestUser.RandomBytes(100)));

        // Two devices of one user: the second declares against version 1 while the first commits version 2 meanwhile.
        var first = await user.AddDeviceAsync();
        await first.Client.PutAsync<LeaseInfo>(Routes.NodeLease(file.Id));
        var content = TestUser.RandomBytes(300);
        var session = UploadSessionId.New();
        await first.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), Intent(session, 1, content));
        var parts = TestUser.Split(content, Chunk);
        await first.SendMissingAsync(session, [parts[0].Ref.Hash], parts);

        // The server's current version is changed under the open session, as an admin-level repair would.
        await factory.ExecuteAsync($"UPDATE Nodes SET CurrentVersionNumber = 7 WHERE Id = '{file.Id}'");
        await first.Client.ExpectAsync(HttpMethod.Post, Routes.UploadCommit(session), 409, ErrorCodes.VersionConflict);
    }

    [Fact]
    public async Task An_intent_needs_the_lease()
    {
        var (user, mount, file) = await StartAsync();
        var request = Intent(UploadSessionId.New(), 0, TestUser.RandomBytes(100));
        await user.Client.ExpectAsync(HttpMethod.Post, Routes.NodeIntent(file.Id), 409, ErrorCodes.LeaseNotHeld, request);

        var other = await TestUser.CreateAsync(factory);
        await user.ShareAsync(mount, other, MountRole.Writer);
        await user.LeaseAsync(file.Id);
        await other.Client.ExpectAsync(HttpMethod.Post, Routes.NodeIntent(file.Id), 409, ErrorCodes.LeaseNotHeld, request);
    }

    [Fact]
    public async Task Commit_refuses_while_chunks_are_missing_and_names_them()
    {
        var (user, _, file) = await StartAsync();
        var content = TestUser.RandomBytes(Chunk * 3);
        var parts = TestUser.Split(content, Chunk);
        await user.LeaseAsync(file.Id);
        var session = UploadSessionId.New();
        await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), Intent(session, 0, content));
        await user.SendMissingAsync(session, [parts[1].Ref.Hash], parts);

        var problem = await user.Client.ExpectAsync(HttpMethod.Post, Routes.UploadCommit(session), 409, ErrorCodes.ChunksMissing);
        Assert.Equal([parts[0].Ref.Hash, parts[2].Ref.Hash], problem.MissingChunks);
        var status = await user.Client.GetAsync<UploadStatus>(Routes.Upload(session));
        Assert.Equal(problem.MissingChunks, status.MissingChunks);
    }

    [Fact]
    public async Task A_chunk_whose_bytes_do_not_match_its_hash_is_rejected_and_nothing_in_the_pack_is_kept()
    {
        var (user, _, file) = await StartAsync();
        var content = TestUser.RandomBytes(Chunk * 2);
        var parts = TestUser.Split(content, Chunk);
        await user.LeaseAsync(file.Id);
        var session = UploadSessionId.New();
        await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), Intent(session, 0, content));

        var writer = new ChunkPackWriter();
        Assert.True(writer.TryAdd(parts[0].Ref.Hash, parts[0].Bytes));
        Assert.True(writer.TryAdd(parts[1].Ref.Hash, TestUser.RandomBytes(Chunk)));
        using var response = await user.PutPackRawAsync(session, await writer.ToArrayAsync());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ErrorCodes.ChunkHashMismatch, (await ApiClient.ReadAsync<ApiProblem>(response)).Code);
        Assert.Equal(2, (await user.Client.GetAsync<UploadStatus>(Routes.Upload(session))).MissingChunks.Count);
    }

    [Fact]
    public async Task A_pack_may_only_carry_chunks_the_intent_listed_at_the_listed_size()
    {
        var (user, _, file) = await StartAsync();
        var content = TestUser.RandomBytes(Chunk);
        var parts = TestUser.Split(content, Chunk);
        await user.LeaseAsync(file.Id);
        var session = UploadSessionId.New();
        await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), Intent(session, 0, content));

        var stranger = TestUser.RandomBytes(100);
        var unlisted = new ChunkPackWriter();
        unlisted.TryAdd(ContentHash.Compute(stranger), stranger);
        using var a = await user.PutPackRawAsync(session, await unlisted.ToArrayAsync());
        Assert.Equal(ErrorCodes.InvalidRequest, (await ApiClient.ReadAsync<ApiProblem>(a)).Code);

        // A real hash of other bytes than the listed ones cannot be passed off at a different size either.
        var truncated = parts[0].Bytes[..100];
        var wrongSize = new ChunkPackWriter();
        wrongSize.TryAdd(ContentHash.Compute(truncated), truncated);
        using var b = await user.PutPackRawAsync(session, await wrongSize.ToArrayAsync());
        Assert.Equal(HttpStatusCode.BadRequest, b.StatusCode);
    }

    [Fact]
    public async Task Malformed_packs_and_wrong_media_types_are_invalid_requests()
    {
        var (user, _, file) = await StartAsync();
        var content = TestUser.RandomBytes(100);
        await user.LeaseAsync(file.Id);
        var session = UploadSessionId.New();
        await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), Intent(session, 0, content));

        using var garbage = await user.PutPackRawAsync(session, [1, 2, 3]);
        Assert.Equal(ErrorCodes.InvalidRequest, (await ApiClient.ReadAsync<ApiProblem>(garbage)).Code);

        var json = new StringContent("{}", System.Text.Encoding.UTF8, DriveMediaTypes.Json);
        await user.Client.ExpectAsync(HttpMethod.Put, Routes.UploadChunks(session), 400, ErrorCodes.InvalidRequest, content: json);
    }

    [Fact]
    public async Task Limits_answer_limit_exceeded()
    {
        var (user, _, file) = await StartAsync();
        await user.LeaseAsync(file.Id);

        // A chunk bigger than 4 MiB.
        var big = new ChunkRef(ContentHash.Compute([1]), DriveLimits.ChunkMaxBytes + 1);
        var oversize = await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeIntent(file.Id), 400, ErrorCodes.LimitExceeded,
            new DeclareIntentRequest(UploadSessionId.New(), 0, ContentHash.Compute([1]), big.Size, [big]));
        Assert.Equal(DriveLimits.ChunkMaxBytes, oversize.Limit);

        // More than 100,000 chunks.
        var one = new ChunkRef(ContentHash.Compute([1]), 1);
        var tooMany = Enumerable.Repeat(one, DriveLimits.ChunkListMax + 1).ToList();
        var listed = await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeIntent(file.Id), 400, ErrorCodes.LimitExceeded,
            new DeclareIntentRequest(UploadSessionId.New(), 0, ContentHash.Compute([1]), tooMany.Count, tooMany));
        Assert.Equal(DriveLimits.ChunkListMax, listed.Limit);

        // Sizes that do not add up are a plain invalid request.
        await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeIntent(file.Id), 400, ErrorCodes.InvalidRequest,
            new DeclareIntentRequest(UploadSessionId.New(), 0, ContentHash.Compute([1]), 5, [one]));
    }

    [Fact]
    public async Task A_request_body_over_the_cap_and_a_pack_declaring_an_oversize_chunk_are_refused()
    {
        var (user, _, file) = await StartAsync();
        var content = TestUser.RandomBytes(100);
        await user.LeaseAsync(file.Id);
        var session = UploadSessionId.New();
        await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), Intent(session, 0, content));

        using var huge = await user.PutPackRawAsync(session, new byte[DriveLimits.RequestMaxBytes + 1]);
        var problem = await ApiClient.ReadAsync<ApiProblem>(huge);
        Assert.Equal(HttpStatusCode.BadRequest, huge.StatusCode);
        Assert.Equal(ErrorCodes.LimitExceeded, problem.Code);

        // Header says one chunk of 5 MiB; the reader refuses it before reading any payload.
        var header = new byte[ChunkPack.HeaderSize + ChunkPack.EntryOverhead];
        ChunkPack.Magic.CopyTo(header);
        header[4] = ChunkPack.FormatVersion;
        header[8] = 1;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(ChunkPack.HeaderSize + ContentHash.ByteLength), 5 * 1024 * 1024);
        using var oversize = await user.PutPackRawAsync(session, header);
        Assert.Equal(ErrorCodes.LimitExceeded, (await ApiClient.ReadAsync<ApiProblem>(oversize)).Code);
    }

    [Fact]
    public async Task A_full_size_pack_is_accepted()
    {
        var (user, _, file) = await StartAsync();
        var content = TestUser.RandomBytes(DriveLimits.ChunkMaxBytes * 2 - 100);
        var result = await user.UploadAsync(file, content, DriveLimits.ChunkMaxBytes);
        Assert.Equal(2, result.Chunks.Count);
    }

    [Fact]
    public async Task Status_follows_the_upload_and_abort_releases_the_intent_but_not_the_lease()
    {
        var (user, mount, file) = await StartAsync();
        var content = TestUser.RandomBytes(Chunk * 2);
        await user.LeaseAsync(file.Id);
        var session = UploadSessionId.New();
        await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), Intent(session, 0, content));

        var open = await user.Client.GetAsync<UploadStatus>(Routes.Upload(session));
        Assert.Equal(UploadState.Open, open.State);
        Assert.Equal(2, open.MissingChunks.Count);
        Assert.Null(open.CommittedVersion);

        await user.Client.NoContentAsync(HttpMethod.Delete, Routes.Upload(session));
        await user.Client.NoContentAsync(HttpMethod.Delete, Routes.Upload(session));
        Assert.Equal(UploadState.Aborted, (await user.Client.GetAsync<UploadStatus>(Routes.Upload(session))).State);

        var lease = await user.LeaseAsync(file.Id);
        Assert.Equal(LeaseState.Held, lease.State);
        Assert.Null(lease.PreviousHolder);

        var parts = TestUser.Split(content, Chunk);
        var writer = new ChunkPackWriter();
        writer.TryAdd(parts[0].Ref.Hash, parts[0].Bytes);
        using var response = await user.PutPackRawAsync(session, await writer.ToArrayAsync());
        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        await user.Client.ExpectAsync(HttpMethod.Post, Routes.UploadCommit(session), 410, ErrorCodes.UploadExpired);

        // Aborting a committed upload changes nothing.
        var done = await user.UploadAsync(file, content);
        await user.Client.NoContentAsync(HttpMethod.Delete, Routes.Upload(done.SessionId));
        var status = await user.Client.GetAsync<UploadStatus>(Routes.Upload(done.SessionId));
        Assert.Equal(UploadState.Committed, status.State);
        Assert.Equal(done.Commit.Version, status.CommittedVersion);
        Assert.Equal(mount.Id, done.Commit.Node.MountId);
    }

    [Fact]
    public async Task Progress_extends_the_intent_and_silence_expires_it()
    {
        var (user, _, file) = await StartAsync();
        var content = TestUser.RandomBytes(Chunk * 3);
        var parts = TestUser.Split(content, Chunk);
        await user.LeaseAsync(file.Id);
        var session = UploadSessionId.New();
        await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), Intent(session, 0, content));

        await factory.AdvanceAsync(TimeSpan.FromHours(20), user);
        await user.SendMissingAsync(session, [parts[0].Ref.Hash], parts);
        await factory.AdvanceAsync(TimeSpan.FromHours(20), user);
        Assert.Equal(UploadState.Open, (await user.Client.GetAsync<UploadStatus>(Routes.Upload(session))).State);

        await factory.AdvanceAsync(TimeSpan.FromHours(5), user);
        Assert.Equal(UploadState.Expired, (await user.Client.GetAsync<UploadStatus>(Routes.Upload(session))).State);
        var writer = new ChunkPackWriter();
        writer.TryAdd(parts[1].Ref.Hash, parts[1].Bytes);
        using var response = await user.PutPackRawAsync(session, await writer.ToArrayAsync());
        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
    }

    [Fact]
    public async Task Only_the_device_that_declared_an_upload_can_see_it()
    {
        var (user, _, file) = await StartAsync();
        var content = TestUser.RandomBytes(100);
        await user.LeaseAsync(file.Id);
        var session = UploadSessionId.New();
        await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), Intent(session, 0, content));

        var otherDevice = await user.AddDeviceAsync();
        await otherDevice.Client.ExpectAsync(HttpMethod.Get, Routes.Upload(session), 404, ErrorCodes.NotFound);
        await otherDevice.Client.ExpectAsync(HttpMethod.Post, Routes.UploadCommit(session), 404, ErrorCodes.NotFound);
        await otherDevice.Client.ExpectAsync(HttpMethod.Delete, Routes.Upload(session), 404, ErrorCodes.NotFound);
    }

    [Fact]
    public async Task Downloads_need_a_chunk_the_mount_has()
    {
        var (user, mount, file) = await StartAsync();
        var upload = await user.UploadAsync(file, TestUser.RandomBytes(500));

        await user.Client.ExpectAsync(HttpMethod.Get, Routes.MountChunk(mount.Id, ContentHash.Compute([1, 2, 3])), 404, ErrorCodes.NotFound);

        // The same bytes in another mount are a different chunk there: chunks are per mount.
        var other = await user.CreateMountAsync();
        await user.Client.ExpectAsync(HttpMethod.Get, Routes.MountChunk(other.Id, upload.Chunks[0].Hash), 404, ErrorCodes.NotFound);
        await user.Client.ExpectAsync(HttpMethod.Get, Routes.VersionChunks(VersionId.New()), 404, ErrorCodes.NotFound);
    }

    [Fact]
    public async Task A_storage_outage_is_a_503_and_leaves_the_upload_resumable()
    {
        var unreachable = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;"
            + "AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;"
            + "BlobEndpoint=http://127.0.0.1:1/devstoreaccount1;";
        await using var broken = new ApiFactory(new Dictionary<string, string?>
        {
            ["ConnectionStrings:blobs"] = unreachable,
            ["Drive:Storage:MaxRetries"] = "0",
            ["Drive:Storage:NetworkTimeoutSeconds"] = "2",
        });
        await ((IAsyncLifetime)broken).InitializeAsync();
        var user = await TestUser.CreateAsync(broken);
        var mount = await user.CreateMountAsync();
        var file = await user.CreateNodeAsync(mount, mount.RootNodeId, "f");

        var content = TestUser.RandomBytes(100);
        await user.LeaseAsync(file.Id);
        var session = UploadSessionId.New();
        var parts = TestUser.Split(content, Chunk);
        await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), Intent(session, 0, content));

        var writer = new ChunkPackWriter();
        writer.TryAdd(parts[0].Ref.Hash, parts[0].Bytes);
        using var response = await user.PutPackRawAsync(session, await writer.ToArrayAsync());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await ApiClient.ReadAsync<ApiProblem>(response);
        Assert.Equal(ErrorCodes.StorageUnavailable, problem.Code);
        Assert.NotNull(problem.RetryAfterSeconds);
        Assert.Single((await user.Client.GetAsync<UploadStatus>(Routes.Upload(session))).MissingChunks);
    }
}
