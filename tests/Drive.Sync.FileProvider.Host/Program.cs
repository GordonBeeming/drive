using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Sync;
using Drive.Sync.FileProvider;
using Drive.Sync.Folder;
using Drive.Sync.Tests.Fakes;

// usage: Drive.Sync.FileProvider.Host --work <dir> --link <path> [--host-app <Drive.app>] [--mount <name>]
// Prints "READY" once both devices are attached, then answers one-line commands on <work>/ctl.sock.

var arguments = ParseArguments(args);
var work = Path.GetFullPath(arguments["work"]);
var link = Path.GetFullPath(arguments["link"]);
var mountName = arguments.GetValueOrDefault("mount", "smoke");
Directory.CreateDirectory(work);

var server = new FakeDriveServer();
var mount = server.CreateMount(mountName);
var otherDevice = DeviceId.New();
var ourDevice = DeviceId.New();
var loggerFactory = FileLoggerFactory.FromEnvironment();

var providerOptions = FileProviderOptions.FromEnvironment();
if (arguments.TryGetValue("host-app", out var hostApp))
{
    providerOptions.HostApp = hostApp;
}

if (arguments.ContainsKey("no-watch"))
{
    providerOptions.WatchDomainFolder = false;
}

if (arguments.ContainsKey("no-poll"))
{
    providerOptions.PollInterval = TimeSpan.FromHours(1);
    providerOptions.CreateSettle = TimeSpan.FromHours(1);
}

if (arguments.ContainsKey("no-request-modification"))
{
    providerOptions.RequestModificationAfterWatch = false;
}

await using var adapters = new FileProviderAdapterFactory(providerOptions, loggerFactory);
await using var ours = new SyncDaemon(
    server.CreateClient(ourDevice),
    adapters,
    new DriveSyncOptions { StateDirectory = Path.Combine(work, "a"), DeviceName = "mac", DeviceId = ourDevice },
    loggerFactory);
await using var other = new SyncDaemon(
    server.CreateClient(otherDevice),
    new FolderAdapterFactory(new FolderAdapterOptions { ScanInterval = TimeSpan.FromMilliseconds(250) }),
    new DriveSyncOptions
    {
        StateDirectory = Path.Combine(work, "b"),
        DeviceName = "other",
        DeviceId = otherDevice,
        QuietPeriod = TimeSpan.FromMilliseconds(150),
    },
    loggerFactory);
var otherRoot = Path.Combine(work, "b-files");
Directory.CreateDirectory(otherRoot);

await ours.StartAsync(CancellationToken.None);
await other.StartAsync(CancellationToken.None);
await other.AttachAsync(mount.Id.ToString(), otherRoot, null, CancellationToken.None);
await ours.AttachAsync(mount.Id.ToString(), link, null, CancellationToken.None);

using var cts = new CancellationTokenSource();
var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var blocking = false;
server.Hook = async (device, call, ct) =>
{
    if (blocking && device == otherDevice && call == "UploadMountChunksAsync")
    {
        await gate.Task.WaitAsync(ct);
    }
};

var watcher = Task.Run(() => WatchServerAsync(cts.Token));
var socketPath = Path.Combine(work, "ctl.sock");
File.Delete(socketPath);
using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
listener.Bind(new UnixDomainSocketEndPoint(socketPath));
listener.Listen(4);
Console.WriteLine("READY");

while (!cts.IsCancellationRequested)
{
    using var client = await listener.AcceptAsync(cts.Token);
    await using var stream = new NetworkStream(client);
    using var reader = new StreamReader(stream, Encoding.UTF8);
    var line = await reader.ReadLineAsync(cts.Token);
    if (line is null)
    {
        continue;
    }

    string answer;
    try
    {
        answer = await RunAsync(line);
    }
    catch (Exception ex)
    {
        answer = $"ERROR {ex.GetType().Name}: {ex.Message}";
    }

    await stream.WriteAsync(Encoding.UTF8.GetBytes(answer + "\n"));
    if (line.StartsWith("quit", StringComparison.Ordinal))
    {
        break;
    }
}

await cts.CancelAsync();
await watcher.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
return 0;

async Task<string> RunAsync(string line)
{
    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    switch (parts[0])
    {
        case "seed":
            {
                var content = Content(int.Parse(parts[2]), parts.Length > 3 ? int.Parse(parts[3]) : 1);
                await server.SeedFileAsync(mount.Id, parts[1], content, otherDevice);
                return $"OK seeded {parts[1]} bytes={content.Length} sha={Sha(content)}";
            }

        case "b-pull":
            await other.PullAsync(null, Path.Combine(otherRoot, parts[1]), true, CancellationToken.None);
            return $"OK b-pulled {parts[1]}";

        case "b-write":
            {
                var full = Path.Combine(otherRoot, parts[1]);
                Directory.CreateDirectory(Path.GetDirectoryName(full) ?? string.Empty);
                var content = Content(int.Parse(parts[2]), parts.Length > 3 ? int.Parse(parts[3]) : 1);
                await File.WriteAllBytesAsync(full, content);
                return $"OK b-wrote {parts[1]} bytes={content.Length} sha={Sha(content)}";
            }

        case "block-b-uploads":
            blocking = true;
            return "OK b-uploads blocked";

        case "release-b-uploads":
            blocking = false;
            gate.TrySetResult();
            return "OK b-uploads released";

        case "server-file":
            {
                var serverPath = line["server-file ".Length..];
                var node = server.Find(mount.Id, serverPath);
                var bytes = server.ReadFile(mount.Id, serverPath);
                return node?.Version is { } version
                    ? $"OK server-file {serverPath} version={version.Number} size={version.Size} sha={(bytes is null ? "?" : Sha(bytes))} holder={server.LeaseHolder(mount.Id, serverPath)}"
                    : $"OK server-file {serverPath} absent";
            }

        case "server-paths":
            return "OK " + string.Join('|', server.AllPaths(mount.Id));

        case "a-status":
            {
                var status = ours.GetStatus(null, Path.Combine(link, parts[1])).Path;
                return $"OK a-status {parts[1]} state={status?.State} size={status?.Size}";
            }

        case "a-pull":
            await ours.PullAsync(null, Path.Combine(link, parts[1]), true, CancellationToken.None);
            return $"OK a-pulled {parts[1]}";

        case "a-evict":
            {
                var result = await ours.EvictAsync(null, Path.Combine(link, parts[1]), CancellationToken.None);
                return $"OK a-evicted {parts[1]} {result}";
            }

        case "a-detach":
            await ours.DetachAsync(mountName, CancellationToken.None, force: parts.Length > 1 && parts[1] == "force");
            return "OK a-detached";

        case "a-attach":
            await ours.AttachAsync(mount.Id.ToString(), link, null, CancellationToken.None);
            return "OK a-attached";

        case "quit":
            return "OK bye";

        default:
            return $"ERROR unknown command {parts[0]}";
    }
}

async Task WatchServerAsync(CancellationToken ct)
{
    var seen = new Dictionary<string, (long Version, long Size)>();
    while (!ct.IsCancellationRequested)
    {
        foreach (var path in server.AllPaths(mount.Id))
        {
            var version = server.Find(mount.Id, path)?.Version;
            if (version is null)
            {
                continue;
            }

            if (!seen.TryGetValue(path, out var known) || known.Version != version.Number)
            {
                seen[path] = (version.Number, version.Size);
                var bytes = server.ReadFile(mount.Id, path);
                Console.WriteLine($"SERVER {Now()} {path} version={version.Number} size={version.Size} sha={(bytes is null ? "?" : Sha(bytes))}");
            }
        }

        try
        {
            await Task.Delay(20, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
    }
}

static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes))[..16];

static byte[] Content(int length, int seed)
{
    var data = new byte[length];
    new Random(seed).NextBytes(data);
    return data;
}

static Dictionary<string, string> ParseArguments(string[] args)
{
    var result = new Dictionary<string, string>();
    for (var i = 0; i + 1 < args.Length; i += 2)
    {
        result[args[i].TrimStart('-')] = args[i + 1];
    }

    return result;
}
