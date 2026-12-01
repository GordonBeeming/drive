using System.Net;
using System.Text.Json;
using Drive.Cli.Tests.Support;
using Drive.Client;
using Drive.Client.Storage;
using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;

namespace Drive.Cli.Tests.Client;

/// <summary>
/// The CLI and the service are separate processes sharing one token store. These tests stand two clients over
/// one store in for them, against a server that rotates refresh tokens and revokes the whole family when a used
/// one is presented again, as the real API does.
/// </summary>
public sealed class CrossProcessRefreshTests
{
    private sealed class RotatingServer
    {
        private readonly Lock _gate = new();
        private readonly HashSet<string> _validRefresh = ["r1"];
        private int _generation = 1;
        private bool _familyRevoked;
        private string _validAccess = "a-expired-on-the-server";

        public int Refreshes { get; private set; }

        public bool FamilyRevoked => _familyRevoked;

        public TimeSpan RefreshLatency { get; init; } = TimeSpan.FromMilliseconds(250);

        public StubHttpHandler Handler() => new(async (request, _, ct) =>
        {
            if (request.PathAndQuery == "/v1/auth/refresh")
            {
                return await RefreshAsync(request, ct);
            }

            string access;
            lock (_gate)
            {
                access = _validAccess;
            }

            return request.Authorization == $"Bearer {access}"
                ? await StubHttpHandler.Json(HttpStatusCode.OK, new MountList([]), DriveJsonContext.Default.MountList)
                : await StubHttpHandler.Problem(ErrorCodes.Unauthorized);
        });

        private async Task<HttpResponseMessage> RefreshAsync(RecordedRequest request, CancellationToken ct)
        {
            var presented = JsonSerializer.Deserialize(request.Body, DriveJsonContext.Default.RefreshRequest)!.RefreshToken;
            TokenResponse? issued = null;
            lock (_gate)
            {
                if (_familyRevoked || !_validRefresh.Remove(presented))
                {
                    // Reuse detection: a spent token means a stolen copy, so every token in the family dies.
                    _familyRevoked = true;
                    _validRefresh.Clear();
                    _validAccess = "revoked";
                }
                else
                {
                    Refreshes++;
                    _generation++;
                    _validRefresh.Add($"r{_generation}");
                    _validAccess = $"a{_generation}";
                    issued = Samples.Tokens(_validAccess, $"r{_generation}", Samples.Now.AddMinutes(10));
                }
            }

            // The response is slow, so the other process reads the store before this one has saved the new pair.
            await Task.Delay(RefreshLatency, ct);
            return issued is null
                ? await StubHttpHandler.Problem(ErrorCodes.Unauthorized, "The refresh token was already used.")
                : await StubHttpHandler.Json(HttpStatusCode.OK, issued, DriveJsonContext.Default.TokenResponse);
        }
    }

    private static DriveApiClient NewClient(StubHttpHandler handler, ITokenStore store, ManualClock clock, Action<SessionState, string?>? observer = null, TimeSpan? refreshLockTimeout = null) =>
        new(
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") },
            store,
            new DriveClientOptions { RetryBaseDelay = TimeSpan.Zero, RetryMaxDelay = TimeSpan.Zero, SessionObserver = observer, RefreshLockTimeout = refreshLockTimeout ?? TimeSpan.FromSeconds(20) },
            clock);

    private static StoredTokens Stale => new("a1", "r1", Samples.Now.AddMinutes(10));

    [Fact]
    public async Task Two_processes_refreshing_at_once_share_one_refresh_and_both_stay_signed_in()
    {
        using var dir = new TempDirectory();
        var server = new RotatingServer();
        var handler = server.Handler();
        var clock = new ManualClock(Samples.Now);
        var path = dir.Combine("tokens.json");
        new FileTokenStore(path).Save(Stale);

        // Separate store and client instances, as separate processes would have.
        var cli = NewClient(handler, new FileTokenStore(path), clock);
        var daemon = NewClient(handler, new FileTokenStore(path), clock);

        await Task.WhenAll(cli.ListMountsAsync(CancellationToken.None), daemon.ListMountsAsync(CancellationToken.None));

        Assert.False(server.FamilyRevoked);
        Assert.Equal(1, server.Refreshes);
        Assert.Equal("r2", new FileTokenStore(path).Load()?.RefreshToken);
    }

    [Fact]
    public async Task The_process_that_loses_the_race_never_presents_the_spent_refresh_token_or_reports_signed_out()
    {
        using var dir = new TempDirectory();
        var server = new RotatingServer();
        var handler = server.Handler();
        var clock = new ManualClock(Samples.Now);
        var path = dir.Combine("tokens.json");
        new FileTokenStore(path).Save(Stale);
        var states = new List<SessionState>();
        var observer = (SessionState state, string? _) =>
        {
            lock (states)
            {
                states.Add(state);
            }
        };

        var first = NewClient(handler, new FileTokenStore(path), clock, observer);
        var second = NewClient(handler, new FileTokenStore(path), clock, observer);
        await Task.WhenAll(first.WhoAmIAsync(CancellationToken.None).ContinueWith(_ => 0), second.ListMountsAsync(CancellationToken.None).ContinueWith(_ => 0));

        Assert.DoesNotContain(SessionState.Expired, states);
        Assert.DoesNotContain(SessionState.SignedOut, states);
    }

    [Fact]
    public async Task A_refresh_the_server_calls_already_used_is_forgiven_when_another_process_just_stored_new_tokens()
    {
        // No cross-process lock here (an in-memory store has none), so the loser really does present the spent
        // token. The server answers unauthorized, and the other process's saved tokens must be picked up.
        var store = new InMemoryTokenStore(Stale);
        var winnerSaved = new TaskCompletionSource();
        var fresh = Samples.Tokens("a2", "r2", Samples.Now.AddMinutes(10));
        var handler = new StubHttpHandler(async (request, _, _) =>
        {
            if (request.PathAndQuery == "/v1/auth/refresh")
            {
                // Another process wins the race while this answer is on the wire.
                store.Save(new StoredTokens("a2", "r2", Samples.Now.AddMinutes(10)));
                winnerSaved.SetResult();
                return await StubHttpHandler.Problem(ErrorCodes.Unauthorized, "The refresh token was already used.");
            }

            return request.Authorization == "Bearer a2"
                ? await StubHttpHandler.Json(HttpStatusCode.OK, new MountList([]), DriveJsonContext.Default.MountList)
                : await StubHttpHandler.Problem(ErrorCodes.Unauthorized);
        });
        var states = new List<SessionState>();
        var client = NewClient(handler, store, new ManualClock(Samples.Now), (s, _) => states.Add(s));

        await client.ListMountsAsync(CancellationToken.None);

        Assert.True(winnerSaved.Task.IsCompleted);
        Assert.DoesNotContain(SessionState.Expired, states);
        Assert.Equal("a2", store.Load()?.AccessToken);
        _ = fresh;
    }

    [Fact]
    public async Task A_genuinely_revoked_session_is_still_reported_as_expired()
    {
        var handler = new StubHttpHandler((_, _, _) => StubHttpHandler.Problem(ErrorCodes.Unauthorized, "The refresh token was revoked."));
        var states = new List<(SessionState State, string? Detail)>();
        var client = NewClient(handler, new InMemoryTokenStore(Stale), new ManualClock(Samples.Now), (s, d) => states.Add((s, d)));

        var ex = await Assert.ThrowsAsync<DriveApiException>(() => client.ListMountsAsync(CancellationToken.None));

        Assert.Equal(ErrorCodes.Unauthorized, ex.Code);
        Assert.Contains(states, s => s.State == SessionState.Expired && s.Detail == "The refresh token was revoked.");
    }

    [Fact]
    public async Task A_lock_held_by_a_stuck_process_ends_in_a_clear_connection_error_not_a_second_refresh()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("tokens.json");
        var store = new FileTokenStore(path);
        store.Save(Stale);
        var handler = new StubHttpHandler((_, _, _) => StubHttpHandler.Problem(ErrorCodes.Unauthorized));
        var client = NewClient(handler, store, new ManualClock(Samples.Now), refreshLockTimeout: TimeSpan.FromMilliseconds(200));

        await using var held = await new FileTokenStore(path).LockRefreshAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        var ex = await Assert.ThrowsAsync<DriveConnectionException>(() => client.ListMountsAsync(CancellationToken.None));

        Assert.Contains("Another drive process", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery == "/v1/auth/refresh");
    }

    [Fact]
    public async Task A_lock_left_behind_by_a_dead_process_does_not_block_anyone()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("tokens.json");
        var store = new FileTokenStore(path);
        await using (await store.LockRefreshAsync(TimeSpan.FromSeconds(1), CancellationToken.None))
        {
        }

        Assert.True(File.Exists(path + ".lock"));
        await using var again = await new FileTokenStore(path).LockRefreshAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
    }

    [MacOsFact]
    public async Task The_keychain_store_serialises_refreshes_through_its_own_lock_file()
    {
        using var dir = new TempDirectory();
        var service = $"dev.drivesync.test.{Guid.NewGuid():N}";
        var lockPath = dir.Combine("refresh.lock");
        var first = new KeychainTokenStore(service, lockPath);
        var second = new KeychainTokenStore(service, lockPath);
        try
        {
            await using (await first.LockRefreshAsync(TimeSpan.FromSeconds(1), CancellationToken.None))
            {
                await Assert.ThrowsAsync<TimeoutException>(async () => await second.LockRefreshAsync(TimeSpan.FromMilliseconds(150), CancellationToken.None));
            }

            await using var afterRelease = await second.LockRefreshAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        }
        finally
        {
            first.Clear();
        }
    }
}
