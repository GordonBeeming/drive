using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Api.Tests.Infrastructure;

/// <summary>What one upload sent, so tests can assert how much content crossed the wire.</summary>
public sealed record UploadResult(
    DeclareIntentResponse Intent,
    CommitUploadResponse Commit,
    UploadSessionId SessionId,
    IReadOnlyList<ChunkRef> Chunks,
    int ChunksSent);

/// <summary>A signed-in user on one registered device.</summary>
public sealed class TestUser
{
    public const string Password = "UserPass1234!";

    private readonly ApiFactory _factory;

    private TestUser(ApiFactory factory, ApiClient client, string email, UserId userId, DeviceId deviceId, TokenResponse tokens)
    {
        _factory = factory;
        Client = client;
        Email = email;
        UserId = userId;
        DeviceId = deviceId;
        Tokens = tokens;
    }

    public ApiClient Client { get; }

    public string Email { get; }

    public UserId UserId { get; }

    public DeviceId DeviceId { get; }

    public TokenResponse Tokens { get; private set; }

    public static async Task<ApiClient> AdminAsync(ApiFactory factory)
    {
        var client = new ApiClient(factory.CreateClient());
        var tokens = await client.PostAsync<TokenResponse>(Routes.Login, new LoginRequest(ApiFactory.AdminEmail, ApiFactory.AdminPassword));
        client.AccessToken = tokens.AccessToken;
        return client;
    }

    /// <summary>Creates a user through the admin route, signs in and registers a device.</summary>
    public static async Task<TestUser> CreateAsync(ApiFactory factory, string? prefix = null, bool admin = false)
    {
        var adminClient = await AdminAsync(factory);
        var email = $"{prefix ?? "user"}-{Guid.NewGuid():N}@test.local";
        await adminClient.PostAsync<UserInfo>(Routes.AdminUsers, new CreateUserRequest(email, Password, admin), HttpStatusCode.Created);
        return await SignInAsync(factory, email, Password);
    }

    public static async Task<TestUser> SignInAsync(ApiFactory factory, string email, string password, DeviceId? device = null)
    {
        var client = new ApiClient(factory.CreateClient());
        var userScoped = await client.PostAsync<TokenResponse>(Routes.Login, new LoginRequest(email, password));
        client.AccessToken = userScoped.AccessToken;

        var deviceId = device ?? DeviceId.New();
        var registered = await client.PostAsync<RegisterDeviceResponse>(
            Routes.Devices,
            new RegisterDeviceRequest(deviceId, "test-device", "test"),
            HttpStatusCode.Created);
        client.AccessToken = registered.Tokens.AccessToken;
        return new TestUser(factory, client, email, userScoped.UserId, deviceId, registered.Tokens);
    }

    /// <summary>Trades the refresh token for a fresh access token, as a daemon does when the old one lapses.</summary>
    public async Task RenewAsync()
    {
        var anonymous = new ApiClient(_factory.CreateClient());
        Tokens = await anonymous.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(Tokens.RefreshToken));
        Client.AccessToken = Tokens.AccessToken;
    }

    /// <summary>The same user on another machine.</summary>
    public Task<TestUser> AddDeviceAsync() => SignInAsync(_factory, Email, Password);

    public async Task<MountInfo> CreateMountAsync(string? name = null) =>
        await Client.PostAsync<MountInfo>(Routes.Mounts, new CreateMountRequest(MountId.New(), name ?? "mount"), HttpStatusCode.Created);

    public async Task<NodeInfo> CreateNodeAsync(MountInfo mount, NodeId parent, string name, NodeKind kind = NodeKind.File) =>
        await Client.PostAsync<NodeInfo>(
            Routes.MountNodes(mount.Id),
            new CreateNodeRequest(NodeId.New(), parent, name, kind),
            HttpStatusCode.Created);

    /// <summary>
    /// A file with a committed first version and no lease on it, as a file that is simply there looks. Only its maker can
    /// lease a file that has no version yet, so tests that pass a file between devices start from this.
    /// </summary>
    public async Task<NodeInfo> CreateFileAsync(MountInfo mount, NodeId parent, string name)
    {
        var node = await CreateNodeAsync(mount, parent, name);
        await UploadAsync(node, RandomBytes(64));
        await Client.NoContentAsync(HttpMethod.Delete, Routes.NodeLease(node.Id));
        return await Client.GetAsync<NodeInfo>(Routes.Node(node.Id));
    }

    public async Task ShareAsync(MountInfo mount, TestUser with, MountRole role) =>
        await Client.PostAsync<MemberInfo>(Routes.MountMembers(mount.Id), new ShareMountRequest(with.Email, role));

    public Task<LeaseInfo> LeaseAsync(NodeId node) => Client.PutAsync<LeaseInfo>(Routes.NodeLease(node));

    public Task<ChangePage> ChangesAsync(MountId mount, long since, int? limit = null) =>
        Client.GetAsync<ChangePage>(Routes.MountChanges(mount, since, limit));

    /// <summary>Splits content into fixed-size chunks; the server only cares that sizes and hashes line up.</summary>
    public static List<(ChunkRef Ref, byte[] Bytes)> Split(byte[] content, int chunkSize)
    {
        var chunks = new List<(ChunkRef, byte[])>();
        for (var offset = 0; offset < content.Length; offset += chunkSize)
        {
            var bytes = content.AsSpan(offset, Math.Min(chunkSize, content.Length - offset)).ToArray();
            chunks.Add((new ChunkRef(ContentHash.Compute(bytes), bytes.Length), bytes));
        }

        return chunks;
    }

    /// <summary>Lease, intent, upload what is missing, commit. Returns what was sent.</summary>
    public async Task<UploadResult> UploadAsync(NodeInfo node, byte[] content, int chunkSize = 64 * 1024, bool lease = true)
    {
        if (lease)
        {
            await LeaseAsync(node.Id);
        }

        var current = await Client.GetAsync<NodeInfo>(Routes.Node(node.Id));
        var parts = Split(content, chunkSize);
        var sessionId = UploadSessionId.New();
        var intent = await Client.PostAsync<DeclareIntentResponse>(
            Routes.NodeIntent(node.Id),
            new DeclareIntentRequest(
                sessionId,
                current.Version?.Number ?? 0,
                ContentHash.Compute(content),
                content.Length,
                parts.Select(p => p.Ref).ToList()));

        var sent = await SendMissingAsync(sessionId, intent.MissingChunks, parts);
        var commit = await Client.SendAsync<CommitUploadResponse>(HttpMethod.Post, Routes.UploadCommit(sessionId));
        return new UploadResult(intent, commit, sessionId, parts.Select(p => p.Ref).ToList(), sent);
    }

    public async Task<int> SendMissingAsync(UploadSessionId sessionId, IReadOnlyList<ContentHash> missing, List<(ChunkRef Ref, byte[] Bytes)> parts)
    {
        var byHash = parts.GroupBy(p => p.Ref.Hash).ToDictionary(g => g.Key, g => g.First().Bytes);
        var writer = new ChunkPackWriter();
        var sent = 0;
        foreach (var hash in missing)
        {
            if (!writer.TryAdd(hash, byHash[hash]))
            {
                await PutPackAsync(sessionId, writer);
                writer = new ChunkPackWriter();
                Assert.True(writer.TryAdd(hash, byHash[hash]));
            }

            sent++;
        }

        if (writer.Count > 0)
        {
            await PutPackAsync(sessionId, writer);
        }

        return sent;
    }

    public async Task<ChunkUploadResponse> PutPackAsync(UploadSessionId sessionId, ChunkPackWriter writer)
    {
        using var response = await PutPackRawAsync(sessionId, await writer.ToArrayAsync());
        await ApiClient.EnsureAsync(response, HttpStatusCode.OK);
        return await ApiClient.ReadAsync<ChunkUploadResponse>(response);
    }

    public Task<HttpResponseMessage> PutPackRawAsync(UploadSessionId sessionId, byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(DriveMediaTypes.ChunkPack);
        return Client.SendAsync(HttpMethod.Put, Routes.UploadChunks(sessionId), content: content);
    }

    public static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        RandomNumberGenerator.Fill(bytes);
        return bytes;
    }
}
