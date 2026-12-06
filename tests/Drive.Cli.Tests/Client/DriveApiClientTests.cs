using System.Net;
using Drive.Cli.Tests.Support;
using Drive.Client;
using Drive.Client.Storage;
using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Cli.Tests.Client;

public sealed class DriveApiClientTests
{
    private static readonly Uri BaseAddress = new("http://localhost:5000");

    private static (DriveApiClient Client, InMemoryTokenStore Tokens) Create(
        StubHttpHandler handler,
        StoredTokens? initial = null,
        Action<DriveClientOptions>? configure = null,
        ManualClock? clock = null)
    {
        var options = new DriveClientOptions
        {
            ClientVersion = "9.8.7",
            RetryBaseDelay = TimeSpan.Zero,
            RetryMaxDelay = TimeSpan.Zero,
            RequestTimeout = TimeSpan.FromSeconds(5),
        };
        configure?.Invoke(options);

        var tokens = new InMemoryTokenStore(initial ?? new StoredTokens("access-1", "refresh-1", Samples.Now.AddMinutes(10), Samples.ApiUrl));
        var http = new HttpClient(handler) { BaseAddress = BaseAddress, Timeout = Timeout.InfiniteTimeSpan };
        return (new DriveApiClient(http, tokens, options, clock ?? new ManualClock(Samples.Now)), tokens);
    }

    private static Task<HttpResponseMessage> MountList(params MountInfo[] mounts) =>
        StubHttpHandler.Json(HttpStatusCode.OK, new MountList(mounts), DriveJsonContext.Default.MountList);

    [Fact]
    public async Task Sends_bearer_token_and_client_version_header()
    {
        var handler = new StubHttpHandler((_, _, _) => MountList());
        var (client, _) = Create(handler);

        await client.ListMountsAsync(CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("Bearer access-1", request.Authorization);
        Assert.Equal("9.8.7", request.ClientVersion);
        Assert.Equal("/v1/mounts", request.PathAndQuery);
    }

    [Fact]
    public async Task Tokens_issued_by_another_deployment_are_never_sent_here()
    {
        var handler = new StubHttpHandler((_, _, _) => MountList());
        var (client, _) = Create(handler, new StoredTokens("access-1", "refresh-1", Samples.Now.AddMinutes(10), "https://old.example"));

        var refused = await Assert.ThrowsAsync<DriveApiException>(() => client.ListMountsAsync(CancellationToken.None));

        Assert.Equal(ErrorCodes.Unauthorized, refused.Problem.Code);
        Assert.Contains("https://old.example", refused.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Tokens_with_no_binding_are_never_sent_either_and_the_message_says_to_sign_in_again()
    {
        var handler = new StubHttpHandler((_, _, _) => MountList());
        var (client, _) = Create(handler, new StoredTokens("access-1", "refresh-1", Samples.Now.AddMinutes(10), null));

        var refused = await Assert.ThrowsAsync<DriveApiException>(() => client.ListMountsAsync(CancellationToken.None));

        Assert.Equal(ErrorCodes.Unauthorized, refused.Problem.Code);
        Assert.Contains("again", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("belongs to", refused.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Tokens_bound_to_this_deployment_are_sent_and_the_binding_survives_a_refresh()
    {
        var handler = new StubHttpHandler((request, _, _) => request.PathAndQuery == "/v1/auth/refresh"
            ? StubHttpHandler.Json(HttpStatusCode.OK, Samples.Tokens("access-2", "refresh-2"), DriveJsonContext.Default.TokenResponse)
            : MountList());
        var (client, tokens) = Create(handler, new StoredTokens("access-1", "refresh-1", Samples.Now.AddSeconds(5), "HTTP://LOCALHOST:5000"));

        await client.ListMountsAsync(CancellationToken.None);

        Assert.Equal("access-2", tokens.Load()?.AccessToken);
        Assert.Equal(Samples.ApiUrl, tokens.Load()?.ApiUrl);
    }

    [Fact]
    public async Task Login_is_anonymous_but_still_sends_the_version()
    {
        var handler = new StubHttpHandler((_, _, _) =>
            StubHttpHandler.Json(HttpStatusCode.OK, Samples.Tokens("a", "r"), DriveJsonContext.Default.TokenResponse));
        var tokens = new InMemoryTokenStore();
        var http = new HttpClient(handler) { BaseAddress = BaseAddress };
        var client = new DriveApiClient(http, tokens);

        await client.LoginAsync(new LoginRequest("a@b.c", "pw"), CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Null(request.Authorization);
        Assert.Equal(DriveVersion.Current, request.ClientVersion);
        Assert.Equal("application/json", request.ContentType);
    }

    [Fact]
    public async Task Refreshes_once_on_401_stores_the_new_pair_and_retries_the_call()
    {
        var fresh = Samples.Tokens("access-2", "refresh-2", Samples.Now.AddMinutes(15));
        var handler = new StubHttpHandler((request, _, _) =>
        {
            if (request.PathAndQuery == "/v1/auth/refresh")
            {
                return StubHttpHandler.Json(HttpStatusCode.OK, fresh, DriveJsonContext.Default.TokenResponse);
            }

            return request.Authorization == "Bearer access-2"
                ? MountList()
                : StubHttpHandler.Problem(ErrorCodes.Unauthorized);
        });
        var (client, tokens) = Create(handler);

        await client.ListMountsAsync(CancellationToken.None);

        Assert.Equal(["/v1/mounts", "/v1/auth/refresh", "/v1/mounts"], handler.Requests.Select(r => r.PathAndQuery));
        Assert.Contains("refresh-1", System.Text.Encoding.UTF8.GetString(handler.Requests[1].Body));
        Assert.Equal("access-2", tokens.Load()?.AccessToken);
        Assert.Equal("refresh-2", tokens.Load()?.RefreshToken);
    }

    [Fact]
    public async Task Parallel_calls_that_all_get_401_share_one_refresh()
    {
        var refreshes = 0;
        var fresh = Samples.Tokens("access-2", "refresh-2");
        var handler = new StubHttpHandler(async (request, _, ct) =>
        {
            if (request.PathAndQuery == "/v1/auth/refresh")
            {
                Interlocked.Increment(ref refreshes);

                // Hold the refresh open so every other call has failed and is queued behind it.
                await Task.Delay(150, ct);
                return await StubHttpHandler.Json(HttpStatusCode.OK, fresh, DriveJsonContext.Default.TokenResponse);
            }

            return request.Authorization == "Bearer access-2"
                ? await MountList()
                : await StubHttpHandler.Problem(ErrorCodes.Unauthorized);
        });
        var (client, tokens) = Create(handler);

        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => client.ListMountsAsync(CancellationToken.None)));

        Assert.Equal(1, refreshes);
        Assert.Equal(12, handler.Requests.Count(r => r.PathAndQuery == "/v1/mounts" && r.Authorization == "Bearer access-2"));
        Assert.Equal("refresh-2", tokens.Load()?.RefreshToken);
    }

    [Fact]
    public async Task Refreshes_before_the_call_when_the_token_is_about_to_expire()
    {
        var fresh = Samples.Tokens("access-2", "refresh-2");
        var handler = new StubHttpHandler((request, _, _) => request.PathAndQuery == "/v1/auth/refresh"
            ? StubHttpHandler.Json(HttpStatusCode.OK, fresh, DriveJsonContext.Default.TokenResponse)
            : MountList());
        var (client, _) = Create(handler, new StoredTokens("access-1", "refresh-1", Samples.Now.AddSeconds(5), Samples.ApiUrl));

        await client.ListMountsAsync(CancellationToken.None);

        Assert.Equal(["/v1/auth/refresh", "/v1/mounts"], handler.Requests.Select(r => r.PathAndQuery));
        Assert.Equal("Bearer access-2", handler.Requests[1].Authorization);
    }

    [Fact]
    public async Task A_refresh_the_server_rejects_surfaces_as_unauthorized_and_does_not_loop()
    {
        var handler = new StubHttpHandler((_, _, _) => StubHttpHandler.Problem(ErrorCodes.Unauthorized));
        var (client, tokens) = Create(handler);

        var ex = await Assert.ThrowsAsync<DriveApiException>(() => client.ListMountsAsync(CancellationToken.None));

        Assert.Equal(ErrorCodes.Unauthorized, ex.Code);
        Assert.Equal(2, handler.Count);
        Assert.Equal("access-1", tokens.Load()?.AccessToken);
    }

    [Fact]
    public async Task Without_stored_tokens_an_authenticated_call_fails_before_touching_the_network()
    {
        var handler = new StubHttpHandler((_, _, _) => MountList());
        var http = new HttpClient(handler) { BaseAddress = BaseAddress };
        var client = new DriveApiClient(http, new InMemoryTokenStore());

        var ex = await Assert.ThrowsAsync<DriveApiException>(() => client.ListMountsAsync(CancellationToken.None));

        Assert.Equal(ErrorCodes.Unauthorized, ex.Code);
        Assert.Equal(0, handler.Count);
    }

    [Fact]
    public async Task Maps_a_problem_response_to_an_exception_with_its_code_and_detail()
    {
        var handler = new StubHttpHandler((_, _, _) => StubHttpHandler.Problem(ErrorCodes.PendingUpload, "Another device is uploading."));
        var (client, _) = Create(handler);

        var ex = await Assert.ThrowsAsync<DriveApiException>(() => client.RequestLeaseAsync(NodeId.New(), CancellationToken.None));

        Assert.Equal(ErrorCodes.PendingUpload, ex.Code);
        Assert.Equal(409, ex.Status);
        Assert.Equal("Another device is uploading.", ex.Problem.Detail);
    }

    [Theory]
    [InlineData(409)]
    [InlineData(403)]
    public async Task An_insufficient_role_is_identified_by_its_code_not_its_status(int status)
    {
        var handler = new StubHttpHandler((_, _, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = System.Net.Http.Json.JsonContent.Create(
                ApiProblem.For(ErrorCodes.InsufficientRole, "Not allowed.") with { Status = status },
                DriveJsonContext.Default.ApiProblem,
                new System.Net.Http.Headers.MediaTypeHeaderValue(DriveMediaTypes.ProblemJson)),
        }));
        var (client, _) = Create(handler);

        var ex = await Assert.ThrowsAsync<DriveApiException>(
            () => client.ShareMountAsync(MountId.New(), new ShareMountRequest("a@b.c", MountRole.Reader), CancellationToken.None));

        Assert.Equal(ErrorCodes.InsufficientRole, ex.Code);
        Assert.Equal(status, ex.Status);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task A_non_problem_error_page_becomes_a_synthesised_problem()
    {
        var handler = new StubHttpHandler((_, _, _) => StubHttpHandler.Status(HttpStatusCode.NotFound, "<html>nope</html>"));
        var (client, _) = Create(handler);

        var ex = await Assert.ThrowsAsync<DriveApiException>(() => client.GetMountAsync(MountId.New(), CancellationToken.None));

        Assert.Equal(ErrorCodes.NotFound, ex.Code);
        Assert.Equal(404, ex.Status);
        Assert.Contains("404", ex.Problem.Detail);
    }

    [Fact]
    public async Task Retries_an_idempotent_call_on_a_transient_status_then_succeeds()
    {
        var handler = new StubHttpHandler((_, number, _) => number < 3
            ? StubHttpHandler.Problem(ErrorCodes.StorageUnavailable)
            : MountList());
        var (client, _) = Create(handler);

        await client.ListMountsAsync(CancellationToken.None);

        Assert.Equal(3, handler.Count);
    }

    [Fact]
    public async Task Gives_up_after_the_configured_attempts_and_reports_the_last_problem()
    {
        var handler = new StubHttpHandler((_, _, _) => StubHttpHandler.Status(HttpStatusCode.BadGateway));
        var (client, _) = Create(handler, configure: o => o.MaxAttempts = 4);

        var ex = await Assert.ThrowsAsync<DriveApiException>(() => client.ListMountsAsync(CancellationToken.None));

        Assert.Equal(ErrorCodes.StorageUnavailable, ex.Code);
        Assert.Equal(4, handler.Count);
    }

    [Fact]
    public async Task Honours_retry_after_from_a_rate_limit_problem()
    {
        var handler = new StubHttpHandler((_, number, _) => number == 1
            ? StubHttpHandler.Problem(ErrorCodes.RateLimited, retryAfterSeconds: 0)
            : MountList());
        var (client, _) = Create(handler);

        await client.ListMountsAsync(CancellationToken.None);

        Assert.Equal(2, handler.Count);
    }

    [Fact]
    public async Task Does_not_retry_a_server_error_that_is_not_transient()
    {
        var handler = new StubHttpHandler((_, _, _) => StubHttpHandler.Problem(ErrorCodes.InternalError));
        var (client, _) = Create(handler);

        await Assert.ThrowsAsync<DriveApiException>(() => client.ListMountsAsync(CancellationToken.None));

        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData("login")]
    [InlineData("refresh")]
    [InlineData("createUser")]
    public async Task Never_retries_calls_that_are_not_idempotent(string call)
    {
        var handler = new StubHttpHandler((_, _, _) => StubHttpHandler.Problem(ErrorCodes.StorageUnavailable));
        var (client, _) = Create(handler);

        Task Act() => call switch
        {
            "login" => client.LoginAsync(new LoginRequest("a@b.c", "pw"), CancellationToken.None),
            "refresh" => client.RefreshAsync(new RefreshRequest("r"), CancellationToken.None),
            _ => client.CreateUserAsync(new CreateUserRequest("a@b.c", "pw"), CancellationToken.None),
        };

        await Assert.ThrowsAsync<DriveApiException>(Act);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Retries_transport_failures_for_idempotent_calls_and_then_reports_a_connection_error()
    {
        var handler = new StubHttpHandler((_, _, _) => throw new HttpRequestException("connection refused"));
        var (client, _) = Create(handler);

        var ex = await Assert.ThrowsAsync<DriveConnectionException>(() => client.ListMountsAsync(CancellationToken.None));

        Assert.Equal(3, handler.Count);
        Assert.False(ex.IsTimeout);
        Assert.Contains("connection refused", ex.Message);
    }

    [Fact]
    public async Task A_transport_failure_on_a_non_idempotent_call_is_not_retried()
    {
        var handler = new StubHttpHandler((_, _, _) => throw new HttpRequestException("reset"));
        var (client, _) = Create(handler);

        await Assert.ThrowsAsync<DriveConnectionException>(
            () => client.CreateUserAsync(new CreateUserRequest("a@b.c", "pw"), CancellationToken.None));

        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task An_ordinary_call_times_out_with_a_connection_error()
    {
        var handler = new StubHttpHandler(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        });
        var (client, _) = Create(handler, configure: o =>
        {
            o.RequestTimeout = TimeSpan.FromMilliseconds(80);
            o.MaxAttempts = 2;
        });

        var ex = await Assert.ThrowsAsync<DriveConnectionException>(() => client.ListMountsAsync(CancellationToken.None));

        Assert.True(ex.IsTimeout);
        Assert.Equal(2, handler.Count);
    }

    [Fact]
    public async Task A_batch_call_may_take_longer_than_an_ordinary_one()
    {
        var handler = new StubHttpHandler(async (_, _, ct) =>
        {
            await Task.Delay(400, ct);
            return await StubHttpHandler.Json(HttpStatusCode.OK, new BatchLeaseResponse([]), DriveJsonContext.Default.BatchLeaseResponse);
        });
        var (client, _) = Create(handler, configure: o =>
        {
            o.RequestTimeout = TimeSpan.FromMilliseconds(100);
            o.BatchTimeout = TimeSpan.FromSeconds(5);
        });

        await client.RequestLeasesAsync(MountId.New(), new BatchLeaseRequest([]), CancellationToken.None);

        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Timeouts_and_unreachable_servers_carry_the_connection_failure_marker_and_answers_do_not()
    {
        var silent = new StubHttpHandler(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        });
        var (timingOut, _) = Create(silent, configure: o => { o.RequestTimeout = TimeSpan.FromMilliseconds(80); o.MaxAttempts = 1; });
        var unreachable = new StubHttpHandler((_, _, _) => throw new HttpRequestException("connection refused"));
        var (down, _) = Create(unreachable, configure: o => o.MaxAttempts = 1);
        var refused = new StubHttpHandler((_, _, _) => StubHttpHandler.Problem(ErrorCodes.NotFound));
        var (answering, _) = Create(refused);

        var timeout = await Assert.ThrowsAsync<DriveConnectionException>(() => timingOut.ListMountsAsync(CancellationToken.None));
        var drop = await Assert.ThrowsAsync<DriveConnectionException>(() => down.ListMountsAsync(CancellationToken.None));
        var answer = await Assert.ThrowsAsync<DriveApiException>(() => answering.ListMountsAsync(CancellationToken.None));

        Assert.IsAssignableFrom<IConnectionFailure>(timeout);
        Assert.Equal(timeout.Message, ((IConnectionFailure)timeout).Reason);
        Assert.Contains("connection refused", ((IConnectionFailure)drop).Reason);
        Assert.True(((IConnectionFailure)timeout).IsTimeout);
        Assert.False(((IConnectionFailure)drop).IsTimeout);
        Assert.IsNotAssignableFrom<IConnectionFailure>(answer);
    }

    private static Task BatchCall(DriveApiClient client) =>
        client.RequestLeasesAsync(MountId.New(), new BatchLeaseRequest([]), CancellationToken.None);

    private static Task<HttpResponseMessage> EmptyLeases() =>
        StubHttpHandler.Json(HttpStatusCode.OK, new BatchLeaseResponse([]), DriveJsonContext.Default.BatchLeaseResponse);

    [Fact]
    public async Task A_batch_answered_503_with_retry_after_is_retried_and_the_hint_is_honoured()
    {
        var handler = new StubHttpHandler((_, number, _) => number < 3
            ? StubHttpHandler.Problem(ErrorCodes.StorageUnavailable, retryAfterSeconds: 2)
            : EmptyLeases());
        var (client, _) = Create(handler);

        await BatchCall(client);

        Assert.Equal(3, handler.Count);
    }

    [Fact]
    public async Task A_batch_answered_503_without_retry_after_is_surfaced_at_once()
    {
        var handler = new StubHttpHandler((_, _, _) => StubHttpHandler.Status(HttpStatusCode.ServiceUnavailable));
        var (client, _) = Create(handler);

        await Assert.ThrowsAsync<DriveApiException>(() => BatchCall(client));

        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task A_batch_answered_with_an_ambiguous_status_is_not_retried(HttpStatusCode status)
    {
        var handler = new StubHttpHandler((_, _, _) => StubHttpHandler.Status(status));
        var (client, _) = Create(handler);

        await Assert.ThrowsAsync<DriveApiException>(() => BatchCall(client));

        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task A_batch_still_running_after_the_client_gave_up_is_never_resent()
    {
        var handler = new StubHttpHandler(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        });
        var (client, _) = Create(handler, configure: o => o.BatchTimeout = TimeSpan.FromMilliseconds(100));

        var ex = await Assert.ThrowsAsync<DriveConnectionException>(() => BatchCall(client));

        Assert.True(ex.IsTimeout);
        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData(HttpRequestError.ResponseEnded)]
    [InlineData(HttpRequestError.Unknown)]
    [InlineData(HttpRequestError.ConnectionError)]
    public async Task A_batch_whose_connection_drops_after_it_may_have_been_sent_is_not_resent(HttpRequestError error)
    {
        // ConnectionError here has no refused-connection cause, so it may have happened after bytes were sent.
        var handler = new StubHttpHandler((_, _, _) => throw new HttpRequestException(error, "connection reset", new IOException("reset")));
        var (client, _) = Create(handler);

        var ex = await Assert.ThrowsAsync<DriveConnectionException>(() => BatchCall(client));

        Assert.False(ex.IsTimeout);
        Assert.Equal(1, handler.Count);
    }

    public static TheoryData<HttpRequestException> NeverSentFailures => new()
    {
        new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"),
        new HttpRequestException(HttpRequestError.SecureConnectionError, "tls handshake failed"),
        new HttpRequestException(
            HttpRequestError.ConnectionError,
            "refused",
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused)),
    };

    [Theory]
    [MemberData(nameof(NeverSentFailures))]
    public async Task A_batch_that_provably_never_reached_the_server_is_retried(HttpRequestException failure)
    {
        var handler = new StubHttpHandler((_, number, _) => number < 3 ? throw failure : EmptyLeases());
        var (client, _) = Create(handler);

        await BatchCall(client);

        Assert.Equal(3, handler.Count);
    }

    [Fact]
    public async Task The_mount_chunk_upload_follows_the_same_rules()
    {
        var payload = new byte[2000];
        var timeouts = new StubHttpHandler(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        });
        var (slow, _) = Create(timeouts, configure: o => o.TransferTimeout = TimeSpan.FromMilliseconds(100));
        using var pack = new MemoryStream(payload);

        var ex = await Assert.ThrowsAsync<DriveConnectionException>(() => slow.UploadMountChunksAsync(MountId.New(), pack, CancellationToken.None));
        Assert.True(ex.IsTimeout);
        Assert.Equal(1, timeouts.Count);

        var refused = new StubHttpHandler((_, number, _) => number < 2
            ? throw new HttpRequestException(HttpRequestError.NameResolutionError, "no host")
            : StubHttpHandler.Json(HttpStatusCode.OK, new MountChunkUploadResponse([], []), DriveJsonContext.Default.MountChunkUploadResponse));
        var (retrying, _) = Create(refused);
        using var again = new MemoryStream(payload);

        await retrying.UploadMountChunksAsync(MountId.New(), again, CancellationToken.None);

        Assert.Equal(2, refused.Count);
        Assert.All(refused.Requests, r => Assert.Equal(payload, r.Body));
    }

    [Fact]
    public async Task The_long_poll_outlives_the_ordinary_timeout()
    {
        var handler = new StubHttpHandler(async (_, _, ct) =>
        {
            await Task.Delay(400, ct);
            return await StubHttpHandler.Json(HttpStatusCode.OK, new ChangePage([], 5, 5, false), DriveJsonContext.Default.ChangePage);
        });
        // The answer comes at least four times the ordinary timeout after the call (a delay never ends early), which is
        // what is checked. The long poll's own budget is far beyond that, so a slow machine waking the handler late is
        // not mistaken for the long poll giving up; that limit has its own test below.
        var (client, _) = Create(handler, configure: o =>
        {
            o.RequestTimeout = TimeSpan.FromMilliseconds(100);
            o.LongPollHold = TimeSpan.FromSeconds(30);
            o.LongPollGrace = TimeSpan.FromMilliseconds(300);
        });

        var page = await client.GetChangesAsync(MountId.New(), 5, null, CancellationToken.None);

        Assert.Empty(page.Changes);
    }

    [Fact]
    public async Task The_long_poll_gives_up_after_the_hold_plus_grace_and_is_not_retried()
    {
        var handler = new StubHttpHandler(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        });
        var (client, _) = Create(handler, configure: o =>
        {
            o.LongPollHold = TimeSpan.FromMilliseconds(100);
            o.LongPollGrace = TimeSpan.FromMilliseconds(100);
        });

        var ex = await Assert.ThrowsAsync<DriveConnectionException>(() => client.GetChangesAsync(MountId.New(), 0, 10, CancellationToken.None));

        Assert.True(ex.IsTimeout);
        Assert.Equal(1, handler.Count);
        Assert.Equal("/v1/mounts/" + handler.Requests[0].PathAndQuery.Split('/')[3] + "/changes?since=0&limit=10", handler.Requests[0].PathAndQuery);
    }

    [Fact]
    public async Task Cancelling_the_caller_token_is_not_reported_as_a_timeout_or_retried()
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHttpHandler(async (_, _, ct) =>
        {
            await cts.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        });
        var (client, _) = Create(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ListMountsAsync(cts.Token));

        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Uploads_a_chunk_pack_as_a_stream_with_a_known_length_and_leaves_the_stream_open()
    {
        var payload = new byte[300_000];
        Random.Shared.NextBytes(payload);
        var pack = new TrackingStream(payload);
        var handler = new StubHttpHandler((_, _, _) => StubHttpHandler.Json(
            HttpStatusCode.OK,
            new ChunkUploadResponse([], [], []),
            DriveJsonContext.Default.ChunkUploadResponse));
        var (client, _) = Create(handler);

        await client.UploadChunksAsync(UploadSessionId.New(), pack, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal(DriveMediaTypes.ChunkPack, request.ContentType);
        Assert.Equal(payload.Length, request.ContentLength);
        Assert.Equal(payload, request.Body);
        Assert.False(pack.Disposed);
    }

    [Fact]
    public async Task A_seekable_pack_is_rewound_for_each_retry()
    {
        var payload = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray();
        var handler = new StubHttpHandler((_, number, _) => number < 3
            ? StubHttpHandler.Status(HttpStatusCode.ServiceUnavailable)
            : StubHttpHandler.Json(HttpStatusCode.OK, new ChunkUploadResponse([], [], []), DriveJsonContext.Default.ChunkUploadResponse));
        var (client, _) = Create(handler);
        using var pack = new MemoryStream(payload);

        await client.UploadChunksAsync(UploadSessionId.New(), pack, CancellationToken.None);

        Assert.Equal(3, handler.Count);
        Assert.All(handler.Requests, r => Assert.Equal(payload, r.Body));
    }

    [Fact]
    public async Task A_pack_that_cannot_be_rewound_is_sent_once()
    {
        var handler = new StubHttpHandler((_, _, _) => StubHttpHandler.Status(HttpStatusCode.ServiceUnavailable));
        var (client, _) = Create(handler);
        using var pack = new ForwardOnlyStream([1, 2, 3]);

        await Assert.ThrowsAsync<DriveApiException>(() => client.UploadChunksAsync(UploadSessionId.New(), pack, CancellationToken.None));

        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Downloads_a_chunk_as_a_stream_that_disposes_the_response()
    {
        var bytes = Enumerable.Range(0, 2048).Select(i => (byte)(i * 7)).ToArray();
        var content = new DisposeSpyContent(bytes);
        var handler = new StubHttpHandler((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        var (client, _) = Create(handler);
        var hash = ContentHash.Compute(bytes);

        await using (var stream = await client.OpenChunkAsync(MountId.New(), hash, CancellationToken.None))
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            Assert.Equal(bytes, copy.ToArray());
            Assert.False(content.Disposed);
        }

        Assert.True(content.Disposed);
        Assert.EndsWith(hash.Hex, handler.Requests[0].PathAndQuery);
    }

    [Fact]
    public async Task A_download_that_stalls_fails_with_a_timeout()
    {
        var stalled = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) };
        var handler = new StubHttpHandler((_, _, _) => Task.FromResult(stalled));
        var (client, _) = Create(handler, configure: o => o.TransferTimeout = TimeSpan.FromMilliseconds(120));

        await using var stream = await client.OpenChunkAsync(MountId.New(), ContentHash.Compute(new byte[1]), CancellationToken.None);
        var ex = await Assert.ThrowsAsync<DriveConnectionException>(async () => await stream.ReadAtLeastAsync(new byte[16], 1, throwOnEndOfStream: false));

        Assert.True(ex.IsTimeout);
    }

    [Fact]
    public async Task A_failed_chunk_download_is_a_problem_exception_and_not_a_stream()
    {
        var handler = new StubHttpHandler((_, _, _) => StubHttpHandler.Problem(ErrorCodes.NotFound));
        var (client, _) = Create(handler);

        var ex = await Assert.ThrowsAsync<DriveApiException>(
            () => client.OpenChunkAsync(MountId.New(), ContentHash.Compute(new byte[1]), CancellationToken.None));

        Assert.Equal(ErrorCodes.NotFound, ex.Code);
    }

    [Fact]
    public async Task Delete_succeeds_on_204_without_reading_a_body()
    {
        var handler = new StubHttpHandler((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));
        var (client, _) = Create(handler);

        await client.DeleteNodeAsync(NodeId.New(), new DeleteNodeRequest(false, ExpectedVersion: 3), CancellationToken.None);

        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.EndsWith("/delete", handler.Requests[0].PathAndQuery, StringComparison.Ordinal);
    }

    private sealed class TrackingStream(byte[] data) : MemoryStream(data)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class ForwardOnlyStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class DisposeSpyContent(byte[] bytes) : HttpContent
    {
        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
