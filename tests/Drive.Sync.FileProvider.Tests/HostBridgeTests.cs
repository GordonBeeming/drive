using System.Net.Sockets;
using Drive.Sync.FileProvider.Host;
using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;

namespace Drive.Sync.FileProvider.Tests;

public sealed class HostBridgeTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hb" + Guid.NewGuid().ToString("N")[..8]);
    private HostHelperBridge _bridge = null!;
    private string SocketPath => Path.Combine(_dir, "h.sock");

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _bridge = new HostHelperBridge(new HostHelperOptions
        {
            SocketPath = SocketPath, ConnectTimeout = TimeSpan.FromSeconds(Wait.Seconds), RequestTimeout = TimeSpan.FromSeconds(Wait.Seconds), MaxBatch = 500,
        });
        _bridge.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _bridge.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    /// <summary>A stand-in for the Swift helper: says hello, then answers each request with what the test scripted.</summary>
    private async Task<FakeHelper> ConnectHelperAsync(Func<HelperRequest, HelperReply?> answer)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath));
        var stream = new NetworkStream(socket, ownsSocket: true);
        await WireFraming.WriteHeaderAsync(stream, new HelperRequest { Id = 0, Op = HelperOps.Hello }, HelperJsonContext.Default.HelperRequest, CancellationToken.None);
        var greeting = await WireFraming.ReadHeaderAsync(stream, HelperJsonContext.Default.HelperReply, CancellationToken.None);
        Assert.True(greeting?.Ok);
        var helper = new FakeHelper(stream, answer);
        helper.Start();
        return helper;
    }

    private sealed class FakeHelper(NetworkStream stream, Func<HelperRequest, HelperReply?> answer) : IAsyncDisposable
    {
        private readonly List<HelperRequest> _seen = [];
        private Task? _loop;

        public IReadOnlyList<HelperRequest> Seen
        {
            get
            {
                lock (_seen)
                {
                    return [.. _seen];
                }
            }
        }

        public void Start() => _loop = Task.Run(async () =>
        {
            try
            {
                while (await WireFraming.ReadHeaderAsync(stream, HelperJsonContext.Default.HelperRequest, CancellationToken.None) is { } request)
                {
                    lock (_seen)
                    {
                        _seen.Add(request);
                    }

                    var reply = answer(request);
                    if (reply is null)
                    {
                        continue;
                    }

                    reply.Id = request.Id;
                    await WireFraming.WriteHeaderAsync(stream, reply, HelperJsonContext.Default.HelperReply, CancellationToken.None);
                    await stream.FlushAsync();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The test closed the connection.
            }
        });

        public async ValueTask DisposeAsync()
        {
            await stream.DisposeAsync();
            if (_loop is not null)
            {
                await _loop;
            }
        }
    }

    [Fact]
    public async Task A_process_the_daemon_did_not_start_is_not_taken_for_the_helper()
    {
        // The daemon starts "sleep" as its helper (which exits at once); this test process is the stranger on the socket.
        var supervised = Path.Combine(_dir, "s.sock");
        await using var bridge = new HostHelperBridge(new HostHelperOptions
        {
            SocketPath = supervised, HostExecutable = "/bin/sleep", ConnectTimeout = TimeSpan.FromSeconds(2), RestartDelay = TimeSpan.FromMinutes(1), RestartDelayCap = TimeSpan.FromMinutes(1),
        });
        bridge.Start();
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await Wait.UntilAsync(() => File.Exists(supervised), "the helper socket");
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(supervised));
        var stream = new NetworkStream(socket, ownsSocket: false);
        HelperReply? greeting = null;
        try
        {
            await WireFraming.WriteHeaderAsync(stream, new HelperRequest { Id = 0, Op = HelperOps.Hello }, HelperJsonContext.Default.HelperRequest, CancellationToken.None);
            greeting = await WireFraming.ReadHeaderAsync(stream, HelperJsonContext.Default.HelperReply, CancellationToken.None);
        }
        catch (IOException)
        {
            // The daemon closed the connection before saying anything, which is the refusal. It can close before the hello
            // is even written, and the write then fails the same way the read would.
        }

        Assert.Null(greeting);
    }

    [Fact]
    public async Task Adding_a_domain_asks_the_helper_and_returns_the_folder_it_made()
    {
        await using var helper = await ConnectHelperAsync(r => new HelperReply { Path = $"/cloud/Drive-{r.DisplayName}" });

        var path = await _bridge.AddDomainAsync("m", "Mount", CancellationToken.None);

        Assert.Equal("/cloud/Drive-Mount", path);
        var request = Assert.Single(helper.Seen);
        Assert.Equal(HelperOps.AddDomain, request.Op);
        Assert.Equal("m", request.Domain);
    }

    [Fact]
    public async Task A_thousand_items_travel_in_batches_and_failures_come_back_with_their_item()
    {
        await using var helper = await ConnectHelperAsync(r => new HelperReply
        {
            Failed = r.Items!.Contains("i7") ? [new HelperFailure { Item = "i7", Message = "no" }] : null,
        });
        var ids = Enumerable.Range(0, 1200).Select(i => "i" + i).ToList();

        var failures = await _bridge.RequestDownloadAsync("m", ids, CancellationToken.None);

        Assert.Equal([500, 500, 200], helper.Seen.Select(r => r.Items!.Count));
        Assert.All(helper.Seen, r => Assert.Equal(HelperOps.Download, r.Op));
        var failure = Assert.Single(failures);
        Assert.Equal("i7", failure.ItemId);
        Assert.Equal("no", failure.Message);
    }

    [Fact]
    public async Task Requests_in_flight_together_are_matched_to_their_own_replies()
    {
        await using var helper = await ConnectHelperAsync(r => new HelperReply { Path = "/p/" + r.Domain });

        var paths = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => _bridge.AddDomainAsync("d" + i, "n", CancellationToken.None)));

        Assert.Equal(Enumerable.Range(0, 20).Select(i => "/p/d" + i), paths);
    }

    [Fact]
    public async Task The_helper_refusing_an_operation_surfaces_as_an_error()
    {
        await using var helper = await ConnectHelperAsync(_ => new HelperReply { Ok = false, Error = "no domain x" });

        var error = await Assert.ThrowsAsync<HostUnavailableException>(() => _bridge.RemoveDomainAsync("x", CancellationToken.None));

        Assert.Contains("no domain x", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_domain_folder_that_has_not_appeared_is_returned_as_a_safe_retryable_failure()
    {
        await using var helper = await ConnectHelperAsync(_ => new HelperReply
        {
            Ok = false,
            Error = "the folder of domain m did not appear: not created",
        });

        var error = await Assert.ThrowsAsync<HostDomainFolderUnavailableException>(() =>
            _bridge.AddDomainAsync("m", "Mount", CancellationToken.None));

        Assert.DoesNotContain("not created", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unclassified_domain_add_failure_does_not_forward_helper_text()
    {
        await using var helper = await ConnectHelperAsync(_ => new HelperReply { Ok = false, Error = "private helper detail" });

        var error = await Assert.ThrowsAsync<HostUnavailableException>(() =>
            _bridge.AddDomainAsync("m", "Mount", CancellationToken.None));

        Assert.DoesNotContain("private helper detail", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_no_helper_connected_a_request_fails_after_the_connect_timeout()
    {
        await using var impatient = new HostHelperBridge(new HostHelperOptions
        {
            SocketPath = Path.Combine(_dir, "impatient.sock"), ConnectTimeout = TimeSpan.FromMilliseconds(200),
        });
        impatient.Start();

        await Assert.ThrowsAsync<HostTransportException>(() => impatient.SignalWorkingSetAsync("m", CancellationToken.None));
    }

    [Fact]
    public async Task A_request_made_before_the_helper_connects_is_sent_once_it_does()
    {
        var pending = _bridge.AddDomainAsync("late", "Late", CancellationToken.None);

        await using var helper = await ConnectHelperAsync(_ => new HelperReply { Path = "/late" });

        Assert.Equal("/late", await pending);
    }

    [Fact]
    public async Task A_helper_that_disconnects_fails_the_request_it_was_holding_and_a_new_one_takes_over()
    {
        var first = await ConnectHelperAsync(_ => null);
        var held = _bridge.RemoveDomainAsync("m", CancellationToken.None);
        await Wait.UntilAsync(() => first.Seen.Count == 1, "the helper to have the request");

        await first.DisposeAsync();

        await Assert.ThrowsAsync<HostTransportException>(() => held);
        await using var second = await ConnectHelperAsync(_ => new HelperReply { Path = "/again" });
        Assert.Equal("/again", await _bridge.AddDomainAsync("m", "M", CancellationToken.None));
    }
}
