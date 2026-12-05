using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Drive.Client.Storage;
using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Client;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Drive.Client;

/// <summary>
/// <see cref="IDriveApi"/> over <see cref="HttpClient"/>. It attaches the bearer token and the client
/// version, refreshes an expired access token once (shared by every call in flight), turns problem
/// responses into <see cref="DriveApiException"/>, and retries idempotent calls on transient failures.
/// </summary>
public sealed class DriveApiClient : IDriveApi, IDisposable
{
    private static readonly HttpMethod Patch = new("PATCH");

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly ITokenStore _tokens;
    private readonly DriveClientOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    /// <summary>Scheme, host and port of the API this client talks to; the only address stored tokens may be bound to.</summary>
    private readonly string _origin;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private int _sessionState = -1;

    public DriveApiClient(
        HttpClient http,
        ITokenStore tokens,
        DriveClientOptions? options = null,
        TimeProvider? timeProvider = null,
        ILogger? logger = null,
        bool ownsHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(tokens);
        if (http.BaseAddress is null)
        {
            throw new ArgumentException("The HttpClient needs a BaseAddress.", nameof(http));
        }

        _options = options ?? new DriveClientOptions();
        _options.Validate();
        _origin = http.BaseAddress.GetLeftPart(UriPartial.Authority);
        _http = http;
        _tokens = tokens;
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        _ownsHttpClient = ownsHttpClient;
    }

    /// <summary>Builds a client that owns its own connection pool, for the CLI and for DI.</summary>
    public static DriveApiClient Create(
        Uri baseAddress,
        ITokenStore tokens,
        DriveClientOptions? options = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);

        var handler = new SocketsHttpHandler
        {
            // Recycle connections so a long-running daemon notices DNS and tunnel changes.
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };

        // Each call applies its own timeout, so the HttpClient-wide one stays off.
        var http = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = baseAddress,
            Timeout = Timeout.InfiniteTimeSpan,
        };

        return new DriveApiClient(http, tokens, options, logger: logger, ownsHttpClient: true);
    }

    public void Dispose()
    {
        _refreshGate.Dispose();
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }

    // Auth

    public Task<TokenResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.Login,
            Body(request, DriveJsonContext.Default.LoginRequest),
            DriveJsonContext.Default.TokenResponse,
            Calls.Once(RequestTimeout),
            authenticated: false,
            cancellationToken);

    public Task<TokenResponse> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.Refresh,
            Body(request, DriveJsonContext.Default.RefreshRequest),
            DriveJsonContext.Default.TokenResponse,
            Calls.Once(RequestTimeout),
            authenticated: false,
            cancellationToken);

    public Task LogoutAsync(LogoutRequest request, CancellationToken cancellationToken) =>
        EmptyAsync(HttpMethod.Post, Routes.Logout, Body(request, DriveJsonContext.Default.LogoutRequest), Idempotent(RequestTimeout), cancellationToken);

    public Task<WhoAmIResponse> WhoAmIAsync(CancellationToken cancellationToken) =>
        JsonAsync(HttpMethod.Get, Routes.WhoAmI, null, DriveJsonContext.Default.WhoAmIResponse, Idempotent(RequestTimeout), true, cancellationToken);

    public Task<UserInfo> CreateUserAsync(CreateUserRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.AdminUsers,
            Body(request, DriveJsonContext.Default.CreateUserRequest),
            DriveJsonContext.Default.UserInfo,
            Calls.Once(RequestTimeout),
            true,
            cancellationToken);

    // Devices

    public Task<RegisterDeviceResponse> RegisterDeviceAsync(RegisterDeviceRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.Devices,
            Body(request, DriveJsonContext.Default.RegisterDeviceRequest),
            DriveJsonContext.Default.RegisterDeviceResponse,
            Idempotent(RequestTimeout),
            true,
            cancellationToken);

    public Task<DeviceList> ListDevicesAsync(CancellationToken cancellationToken) =>
        JsonAsync(HttpMethod.Get, Routes.Devices, null, DriveJsonContext.Default.DeviceList, Idempotent(RequestTimeout), true, cancellationToken);

    // Mounts

    public Task<MountInfo> CreateMountAsync(CreateMountRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.Mounts,
            Body(request, DriveJsonContext.Default.CreateMountRequest),
            DriveJsonContext.Default.MountInfo,
            Idempotent(RequestTimeout),
            true,
            cancellationToken);

    public Task<MountList> ListMountsAsync(CancellationToken cancellationToken) =>
        JsonAsync(HttpMethod.Get, Routes.Mounts, null, DriveJsonContext.Default.MountList, Idempotent(RequestTimeout), true, cancellationToken);

    public Task<MountInfo> GetMountAsync(MountId mountId, CancellationToken cancellationToken) =>
        JsonAsync(HttpMethod.Get, Routes.Mount(mountId), null, DriveJsonContext.Default.MountInfo, Idempotent(RequestTimeout), true, cancellationToken);

    public Task<MemberList> ListMembersAsync(MountId mountId, CancellationToken cancellationToken) =>
        JsonAsync(HttpMethod.Get, Routes.MountMembers(mountId), null, DriveJsonContext.Default.MemberList, Idempotent(RequestTimeout), true, cancellationToken);

    public Task<MemberInfo> ShareMountAsync(MountId mountId, ShareMountRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.MountMembers(mountId),
            Body(request, DriveJsonContext.Default.ShareMountRequest),
            DriveJsonContext.Default.MemberInfo,
            Idempotent(RequestTimeout),
            true,
            cancellationToken);

    public Task RemoveMemberAsync(MountId mountId, UserId userId, CancellationToken cancellationToken) =>
        EmptyAsync(HttpMethod.Delete, Routes.MountMember(mountId, userId), null, Idempotent(RequestTimeout), cancellationToken);

    // Nodes

    public Task<NodeInfo> CreateNodeAsync(MountId mountId, CreateNodeRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.MountNodes(mountId),
            Body(request, DriveJsonContext.Default.CreateNodeRequest),
            DriveJsonContext.Default.NodeInfo,
            Idempotent(RequestTimeout),
            true,
            cancellationToken);

    public Task<NodeInfo> GetNodeAsync(NodeId nodeId, CancellationToken cancellationToken) =>
        JsonAsync(HttpMethod.Get, Routes.Node(nodeId), null, DriveJsonContext.Default.NodeInfo, Idempotent(RequestTimeout), true, cancellationToken);

    public Task<NodePage> ListChildrenAsync(NodeId nodeId, string? cursor, int? limit, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Get,
            Routes.NodeChildren(nodeId, cursor, limit),
            null,
            DriveJsonContext.Default.NodePage,
            Idempotent(RequestTimeout),
            true,
            cancellationToken);

    public Task<NodeInfo> UpdateNodeAsync(NodeId nodeId, UpdateNodeRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            Patch,
            Routes.Node(nodeId),
            Body(request, DriveJsonContext.Default.UpdateNodeRequest),
            DriveJsonContext.Default.NodeInfo,
            Idempotent(RequestTimeout),
            true,
            cancellationToken);

    public Task DeleteNodeAsync(NodeId nodeId, DeleteNodeRequest request, CancellationToken cancellationToken) =>
        EmptyAsync(
            HttpMethod.Post,
            Routes.NodeDelete(nodeId),
            Body(request, DriveJsonContext.Default.DeleteNodeRequest),
            Idempotent(RequestTimeout),
            cancellationToken);

    // Change feed

    public Task<ChangePage> GetChangesAsync(MountId mountId, long since, int? limit, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Get,
            Routes.MountChanges(mountId, since, limit),
            null,
            DriveJsonContext.Default.ChangePage,

            // The daemon loops on this call and owns the reconnect backoff, so a failed hold is not retried here.
            Calls.Once(_options.LongPollHold + _options.LongPollGrace),
            true,
            cancellationToken);

    // Leases

    public Task<LeaseInfo> RequestLeaseAsync(NodeId nodeId, CancellationToken cancellationToken) =>
        JsonAsync(HttpMethod.Put, Routes.NodeLease(nodeId), null, DriveJsonContext.Default.LeaseInfo, Idempotent(RequestTimeout), true, cancellationToken);

    public Task<BatchLeaseResponse> RequestLeasesAsync(MountId mountId, BatchLeaseRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.MountLeasesBatch(mountId),
            Body(request, DriveJsonContext.Default.BatchLeaseRequest),
            DriveJsonContext.Default.BatchLeaseResponse,
            BatchPolicy,
            true,
            cancellationToken);

    public Task<RenewLeaseItem> RenewLeaseAsync(NodeId nodeId, RenewLeaseRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.NodeLeaseRenew(nodeId),
            Body(request, DriveJsonContext.Default.RenewLeaseRequest),
            DriveJsonContext.Default.RenewLeaseItem,
            Idempotent(RequestTimeout),
            true,
            cancellationToken);

    public Task<BatchRenewResponse> RenewLeasesAsync(MountId mountId, BatchRenewRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.MountLeasesRenew(mountId),
            Body(request, DriveJsonContext.Default.BatchRenewRequest),
            DriveJsonContext.Default.BatchRenewResponse,
            BatchPolicy,
            true,
            cancellationToken);

    public Task ReleaseLeaseAsync(NodeId nodeId, CancellationToken cancellationToken) =>
        EmptyAsync(HttpMethod.Delete, Routes.NodeLease(nodeId), null, Idempotent(RequestTimeout), cancellationToken);

    public Task UnlockAsync(NodeId nodeId, CancellationToken cancellationToken) =>
        EmptyAsync(HttpMethod.Post, Routes.NodeUnlock(nodeId), null, Idempotent(RequestTimeout), cancellationToken);

    // Upload

    public Task<DeclareIntentResponse> DeclareIntentAsync(NodeId nodeId, DeclareIntentRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.NodeIntent(nodeId),
            Body(request, DriveJsonContext.Default.DeclareIntentRequest),
            DriveJsonContext.Default.DeclareIntentResponse,
            Idempotent(RequestTimeout),
            true,
            cancellationToken);

    // Batches

    public Task<BatchCreateNodesResponse> CreateNodesAsync(MountId mountId, BatchCreateNodesRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.MountNodesBatch(mountId),
            Body(request, DriveJsonContext.Default.BatchCreateNodesRequest),
            DriveJsonContext.Default.BatchCreateNodesResponse,
            BatchPolicy,
            true,
            cancellationToken);

    public Task<BatchDeclareIntentsResponse> DeclareIntentsAsync(MountId mountId, BatchDeclareIntentsRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.MountIntentsBatch(mountId),
            Body(request, DriveJsonContext.Default.BatchDeclareIntentsRequest),
            DriveJsonContext.Default.BatchDeclareIntentsResponse,
            BatchPolicy,
            true,
            cancellationToken);

    public Task<MountChunkUploadResponse> UploadMountChunksAsync(MountId mountId, Stream pack, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pack);

        // Re-sending a chunk is a no-op, so a retry is safe when the pack can be read again from where it started.
        var policy = pack.CanSeek
            ? new CallPolicy(_options.TransferTimeout, _options.MaxAttempts, Cautious: true)
            : Calls.Once(_options.TransferTimeout);
        var start = pack.CanSeek ? pack.Position : 0;

        return JsonAsync(
            HttpMethod.Put,
            Routes.MountChunks(mountId),
            () =>
            {
                if (pack.CanSeek)
                {
                    pack.Position = start;
                }

                return new PackContent(pack, DriveMediaTypes.ChunkPack);
            },
            DriveJsonContext.Default.MountChunkUploadResponse,
            policy,
            true,
            cancellationToken);
    }

    public Task<BatchCommitResponse> CommitUploadsAsync(MountId mountId, BatchCommitRequest request, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.MountCommitBatch(mountId),
            Body(request, DriveJsonContext.Default.BatchCommitRequest),
            DriveJsonContext.Default.BatchCommitResponse,
            BatchPolicy,
            true,
            cancellationToken);

    public Task<UploadStatus> GetUploadAsync(UploadSessionId uploadSessionId, CancellationToken cancellationToken) =>
        JsonAsync(HttpMethod.Get, Routes.Upload(uploadSessionId), null, DriveJsonContext.Default.UploadStatus, Idempotent(RequestTimeout), true, cancellationToken);

    public Task<ChunkUploadResponse> UploadChunksAsync(UploadSessionId uploadSessionId, Stream pack, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pack);

        // Re-sending a chunk is a no-op on the server, so a retry is safe, but only when the pack can be
        // read again from where this call started.
        var policy = pack.CanSeek
            ? new CallPolicy(_options.TransferTimeout, _options.MaxAttempts)
            : Calls.Once(_options.TransferTimeout);
        var start = pack.CanSeek ? pack.Position : 0;

        return JsonAsync(
            HttpMethod.Put,
            Routes.UploadChunks(uploadSessionId),
            () =>
            {
                if (pack.CanSeek)
                {
                    pack.Position = start;
                }

                return new PackContent(pack, DriveMediaTypes.ChunkPack);
            },
            DriveJsonContext.Default.ChunkUploadResponse,
            policy,
            true,
            cancellationToken);
    }

    public Task<CommitUploadResponse> CommitUploadAsync(UploadSessionId uploadSessionId, CancellationToken cancellationToken) =>
        JsonAsync(
            HttpMethod.Post,
            Routes.UploadCommit(uploadSessionId),
            null,
            DriveJsonContext.Default.CommitUploadResponse,
            Idempotent(RequestTimeout),
            true,
            cancellationToken);

    public Task AbortUploadAsync(UploadSessionId uploadSessionId, CancellationToken cancellationToken) =>
        EmptyAsync(HttpMethod.Delete, Routes.Upload(uploadSessionId), null, Idempotent(RequestTimeout), cancellationToken);

    // Download

    public Task<VersionChunkList> GetVersionChunksAsync(VersionId versionId, CancellationToken cancellationToken) =>
        JsonAsync(HttpMethod.Get, Routes.VersionChunks(versionId), null, DriveJsonContext.Default.VersionChunkList, Idempotent(RequestTimeout), true, cancellationToken);

    public async Task<Stream> OpenChunkAsync(MountId mountId, ContentHash hash, CancellationToken cancellationToken)
    {
        var policy = new CallPolicy(_options.TransferTimeout, _options.MaxAttempts);
        var response = await SendAsync(HttpMethod.Get, Routes.MountChunk(mountId, hash), null, policy, true, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new StallTimeoutStream(body, response, _options.TransferTimeout);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private CallPolicy BatchPolicy => new(_options.BatchTimeout, _options.MaxAttempts, Cautious: true);

    private TimeSpan RequestTimeout => _options.RequestTimeout;

    /// <summary>
    /// A refresh whose answer was lost is safe to repeat shortly afterwards: within its grace the server hands a
    /// repeated refresh token a fresh successor. The shorter timeout keeps every attempt inside that window.
    /// </summary>
    private CallPolicy RefreshPolicy =>
        new(_options.RequestTimeout < RefreshAttemptTimeout ? _options.RequestTimeout : RefreshAttemptTimeout, _options.MaxAttempts);

    private static readonly TimeSpan RefreshAttemptTimeout = TimeSpan.FromSeconds(15);

    private CallPolicy Idempotent(TimeSpan timeout) => new(timeout, _options.MaxAttempts);

    private static Func<HttpContent> Body<T>(T value, JsonTypeInfo<T> typeInfo) => () => JsonContent.Create(value, typeInfo);

    private async Task<T> JsonAsync<T>(
        HttpMethod method,
        string path,
        Func<HttpContent>? content,
        JsonTypeInfo<T> responseType,
        CallPolicy policy,
        bool authenticated,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(method, path, content, policy, authenticated, cancellationToken).ConfigureAwait(false);
        using var bodyTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bodyTimeout.CancelAfter(policy.Timeout);
        try
        {
            return await response.Content.ReadFromJsonAsync(responseType, bodyTimeout.Token).ConfigureAwait(false)
                ?? throw new DriveApiException(Synthesize(response.StatusCode, "The API returned an empty response.", path));
        }
        catch (JsonException)
        {
            throw new DriveApiException(Synthesize(response.StatusCode, "The API returned a response this client cannot read.", path));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DriveConnectionException("The API stopped answering while its response was being read.") { IsTimeout = true };
        }
    }

    private async Task EmptyAsync(
        HttpMethod method,
        string path,
        Func<HttpContent>? content,
        CallPolicy policy,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(method, path, content, policy, true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends one logical call and returns its successful response, headers read and body unread. A failed
    /// response is turned into an exception. A 401 refreshes the tokens once and repeats the call without
    /// using up a retry; the retries are for transport failures and 429 or 5xx answers, and only when
    /// the policy allows more than one attempt.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        Func<HttpContent>? content,
        CallPolicy policy,
        bool authenticated,
        CancellationToken cancellationToken)
    {
        var refreshed = false;
        var attempt = 1;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var accessToken = authenticated ? await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false) : null;

            HttpResponseMessage? response = null;
            Exception? transportFailure = null;
            var timedOut = false;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(policy.Timeout);
            try
            {
                using var request = BuildRequest(method, path, content, accessToken);
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
                transportFailure = new TimeoutException($"No answer within {policy.Timeout.TotalSeconds:0} seconds.");
            }
            catch (HttpRequestException ex)
            {
                transportFailure = ex;
            }

            if (response is null)
            {
                var failure = transportFailure ?? new HttpRequestException("The request produced no response.");
                if (attempt < policy.MaxAttempts && (!policy.Cautious || (!timedOut && NeverSent(failure))))
                {
                    await BackOffAsync(method, path, attempt, null, failure.Message, cancellationToken).ConfigureAwait(false);
                    attempt++;
                    continue;
                }

                throw new DriveConnectionException(
                    timedOut ? failure.Message : $"Cannot reach the API: {failure.Message}",
                    failure) { IsTimeout = timedOut };
            }

            if (response.IsSuccessStatusCode)
            {
                if (accessToken is not null)
                {
                    ReportSession(SessionState.Active, null);
                }

                return response;
            }

            try
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized && accessToken is not null && !refreshed)
                {
                    refreshed = true;
                    if (await RefreshAsync(accessToken, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }
                }

                var problem = await ReadProblemAsync(response, path, policy.Timeout, cancellationToken).ConfigureAwait(false);
                var retryAfter = RetryAfter(response, problem);
                if (IsTransient(response.StatusCode) && attempt < policy.MaxAttempts
                    && (!policy.Cautious || (response.StatusCode == HttpStatusCode.ServiceUnavailable && retryAfter is not null)))
                {
                    await BackOffAsync(method, path, attempt, retryAfter, $"HTTP {(int)response.StatusCode}", cancellationToken)
                        .ConfigureAwait(false);
                    attempt++;
                    continue;
                }

                throw new DriveApiException(problem);
            }
            finally
            {
                response.Dispose();
            }
        }
    }

    private HttpRequestMessage BuildRequest(HttpMethod method, string path, Func<HttpContent>? content, string? accessToken)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.TryAddWithoutValidation(DriveHeaders.ClientVersion, _options.ClientVersion);
        if (accessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        if (content is not null)
        {
            request.Content = content();
        }

        return request;
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        var tokens = _tokens.Load() ?? throw NotSignedIn();
        RequireBoundHere(tokens);

        if (tokens.AccessTokenExpiresAt - _time.GetUtcNow() > _options.RefreshSkew)
        {
            return tokens.AccessToken;
        }

        try
        {
            await RefreshAsync(tokens.AccessToken, cancellationToken).ConfigureAwait(false);
        }
        catch (DriveConnectionException) when (tokens.AccessTokenExpiresAt > _time.GetUtcNow())
        {
            // Offline just before expiry: the current token still works, so try it rather than fail early.
            return tokens.AccessToken;
        }

        return (_tokens.Load() ?? throw NotSignedIn()).AccessToken;
    }

    /// <summary>
    /// Exchanges the refresh token for a new pair, once for however many calls are failing at the same
    /// time: the first caller refreshes, and the rest find the stored token already changed. Returns false
    /// when there is no stored session to refresh.
    /// </summary>
    private async Task<bool> RefreshAsync(string staleAccessToken, CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The in-process gate stops this process's own calls refreshing twice; the store's lock stops the
            // other process, which shares the same session, from refreshing at the same moment.
            IAsyncDisposable crossProcess;
            try
            {
                crossProcess = await _tokens.LockRefreshAsync(_options.RefreshLockTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The holder may have finished just now; its tokens are as good as a refresh of our own.
                var landed = _tokens.Load();
                if (landed is not null && !string.Equals(landed.AccessToken, staleAccessToken, StringComparison.Ordinal))
                {
                    return true;
                }

                throw new DriveConnectionException("Another drive process is refreshing the session and did not finish in time. Try again.")
                {
                    IsTimeout = true,
                };
            }

            await using (crossProcess.ConfigureAwait(false))
            {
                return await RefreshLockedAsync(staleAccessToken, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<bool> RefreshLockedAsync(string staleAccessToken, CancellationToken cancellationToken)
    {
        // Read after taking the locks: if the other process refreshed while this one waited, use its tokens.
        var current = _tokens.Load();
        if (current is null)
        {
            return false;
        }

        RequireBoundHere(current);

        if (!string.Equals(current.AccessToken, staleAccessToken, StringComparison.Ordinal))
        {
            return true;
        }

        try
        {
            var fresh = await JsonAsync(
                HttpMethod.Post,
                Routes.Refresh,
                Body(new RefreshRequest(current.RefreshToken), DriveJsonContext.Default.RefreshRequest),
                DriveJsonContext.Default.TokenResponse,
                RefreshPolicy,
                authenticated: false,
                cancellationToken).ConfigureAwait(false);

            // The response took a while. If someone signed out or in meanwhile, these tokens belong to a
            // session that no longer exists here, and storing them would undo that.
            var now = _tokens.Load();
            if (now is null)
            {
                return false;
            }

            if (!string.Equals(now.AccessToken, current.AccessToken, StringComparison.Ordinal)
                || !string.Equals(now.RefreshToken, current.RefreshToken, StringComparison.Ordinal))
            {
                return true;
            }

            _tokens.Save(new StoredTokens(fresh.AccessToken, fresh.RefreshToken, fresh.AccessTokenExpiresAt, _origin));
            return true;
        }
        catch (DriveApiException ex) when (ex.Code == ErrorCodes.Unauthorized)
        {
            // A store with no cross-process lock can still lose a race: the other process refreshed first and
            // this one presented the spent token. If the store now holds different tokens, they are the
            // winner's and the session is fine; only an unchanged store means it is really over.
            var latest = _tokens.Load();
            if (latest is not null && !string.Equals(latest.AccessToken, staleAccessToken, StringComparison.Ordinal))
            {
                return true;
            }

            ReportSession(SessionState.Expired, "The server has revoked this device's session.");
            throw;
        }
    }

    private async Task BackOffAsync(
        HttpMethod method,
        string path,
        int attempt,
        TimeSpan? requested,
        string reason,
        CancellationToken cancellationToken)
    {
        var exponential = TimeSpan.FromTicks(_options.RetryBaseDelay.Ticks << Math.Min(attempt - 1, 20));
        var jitter = TimeSpan.FromTicks((long)(exponential.Ticks * Random.Shared.NextDouble() * 0.25));
        var delay = requested ?? (exponential + jitter);
        if (delay > _options.RetryMaxDelay)
        {
            delay = _options.RetryMaxDelay;
        }

        _logger.LogWarning("{Method} {Path} failed ({Reason}); retrying in {Delay:0.0}s (attempt {Attempt}).", method, path, reason, delay.TotalSeconds, attempt + 1);
        await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// True only when the request cannot have reached the server: the name did not resolve, the TLS handshake
    /// failed, or the connection was refused or unroutable. Anything after the connection is up may have been
    /// processed, so it does not count.
    /// </summary>
    internal static bool NeverSent(Exception failure) => failure is HttpRequestException http
        && (http.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError
            || (http.HttpRequestError == HttpRequestError.ConnectionError
                && http.InnerException is System.Net.Sockets.SocketException
                {
                    SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused
                        or System.Net.Sockets.SocketError.HostNotFound
                        or System.Net.Sockets.SocketError.HostUnreachable
                        or System.Net.Sockets.SocketError.NetworkUnreachable,
                }));

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private static TimeSpan? RetryAfter(HttpResponseMessage response, ApiProblem problem)
    {
        if (problem.RetryAfterSeconds is { } seconds)
        {
            return TimeSpan.FromSeconds(Math.Max(0, seconds));
        }

        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        return null;
    }

    private static async Task<ApiProblem> ReadProblemAsync(
        HttpResponseMessage response,
        string path,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var bodyTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bodyTimeout.CancelAfter(timeout);
        try
        {
            var problem = await response.Content.ReadFromJsonAsync(DriveJsonContext.Default.ApiProblem, bodyTimeout.Token).ConfigureAwait(false);
            if (problem is not null && !string.IsNullOrEmpty(problem.Code))
            {
                return problem;
            }
        }
        catch (JsonException)
        {
            // A proxy or gateway error page is not a problem body; the status line below still says what happened.
        }
        catch (NotSupportedException)
        {
            // ReadFromJsonAsync refuses a non-JSON content type, which is the same case.
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The body never finished; the status alone is enough to report.
        }

        return Synthesize(response.StatusCode, $"The API answered {(int)response.StatusCode} {response.ReasonPhrase}.".TrimEnd(), path);
    }

    private static ApiProblem Synthesize(HttpStatusCode status, string detail, string path)
    {
        var code = status switch
        {
            HttpStatusCode.BadRequest => ErrorCodes.InvalidRequest,
            HttpStatusCode.Unauthorized => ErrorCodes.Unauthorized,
            HttpStatusCode.Forbidden => ErrorCodes.Forbidden,
            HttpStatusCode.NotFound => ErrorCodes.NotFound,
            HttpStatusCode.UpgradeRequired => ErrorCodes.ClientTooOld,
            HttpStatusCode.TooManyRequests => ErrorCodes.RateLimited,
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout => ErrorCodes.StorageUnavailable,
            _ => ErrorCodes.InternalError,
        };

        ErrorCatalog.TryGet(code, out _, out var title);
        return new ApiProblem(ErrorCatalog.TypeUri(code), title, (int)status, detail, path, code);
    }

    /// <summary>
    /// Stored tokens that were issued by another deployment are never sent here. This is what keeps a sign-in that stored the
    /// new tokens but failed to store the new address from sending them to the old one.
    /// </summary>
    private void RequireBoundHere(StoredTokens tokens)
    {
        if (tokens.ApiUrl is null)
        {
            ReportSession(SessionState.SignedOut, null);
            throw new DriveApiException(ApiProblem.For(
                ErrorCodes.Unauthorized,
                $"The stored session is not tied to an API address. Run 'drive login --api {_origin}' again."));
        }

        if (!string.Equals(tokens.ApiUrl, _origin, StringComparison.OrdinalIgnoreCase))
        {
            ReportSession(SessionState.SignedOut, null);
            throw new DriveApiException(ApiProblem.For(
                ErrorCodes.Unauthorized,
                $"The stored session belongs to {tokens.ApiUrl}, not {_origin}. Run 'drive login --api {_origin}'."));
        }
    }

    private DriveApiException NotSignedIn()
    {
        ReportSession(SessionState.SignedOut, null);
        return new DriveApiException(ApiProblem.For(ErrorCodes.Unauthorized, "Not signed in. Run 'drive login'."));
    }

    private void ReportSession(SessionState state, string? detail)
    {
        if (Interlocked.Exchange(ref _sessionState, (int)state) != (int)state)
        {
            _options.SessionObserver?.Invoke(state, detail);
        }
    }

    private static class Calls
    {
        public static CallPolicy Once(TimeSpan timeout) => new(timeout, 1);
    }

    /// <param name="Timeout">Limit for one attempt.</param>
    /// <param name="MaxAttempts">Tries, counting the first.</param>
    /// <param name="Cautious">
    /// For calls that may still be running on the server when the client gives up (batches take the mount's write
    /// lock and can be mid-transaction). Retrying them there would queue the same work behind itself, so only a
    /// failure that provably never reached the server, or a 503 that says when to come back, is retried.
    /// </param>
    private readonly record struct CallPolicy(TimeSpan Timeout, int MaxAttempts, bool Cautious = false);
}
