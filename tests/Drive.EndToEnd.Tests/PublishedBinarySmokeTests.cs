using System.Diagnostics;
using Drive.Api.Tests.Infrastructure;
using Drive.EndToEnd.Tests.Harness;

namespace Drive.EndToEnd.Tests;

/// <summary>
/// Runs a published `drive` binary (Native AOT) as the sync service against the real API, attached to an ordinary folder,
/// and drives the folder adapter's file layer through it: upload, local delete, a placeholder from another device,
/// pull and evict. Opt-in, because it needs a published binary: set DRIVE_E2E_BINARY to its path.
/// </summary>
[Collection(E2ECollection.Name)]
public sealed class PublishedBinarySmokeTests(E2EHost host)
{
    [Fact]
    public async Task The_published_binary_syncs_an_ordinary_folder_both_ways()
    {
        if (Environment.GetEnvironmentVariable("DRIVE_E2E_BINARY") is not { Length: > 0 } binary)
        {
            return;
        }

        var user = await TestUser.CreateAsync(host.Api, "smoke");
        var home = Path.Combine(Path.GetTempPath(), "ds" + Guid.NewGuid().ToString("N")[..6]);
        var folder = Path.Combine(home, "f");
        var state = Path.Combine(home, "s");
        Directory.CreateDirectory(folder);
        var env = new Dictionary<string, string>
        {
            ["DRIVE_API_URL"] = host.BaseAddress.ToString(),
            ["DRIVE_STATE_DIR"] = state,
            ["DRIVE_SYNC_FOLDER"] = folder,
            ["DRIVE_DEVICE_NAME"] = "smoke",
            ["DRIVE_DEV_USER_EMAIL"] = user.Email,
            ["DRIVE_DEV_USER_PASSWORD"] = TestUser.Password,
        };
        using var service = Start(binary, ["service", "run"], env, Path.Combine(home, "service.log"));
        await using var observer = new Machine(host, user, "observer");
        try
        {
            await observer.StartAsync();
            Drive.Contracts.Mounts.MountInfo? dev = null;
            await Waiting.UntilAsync(
                async () => (dev = (await observer.Client.ListMountsAsync(CancellationToken.None)).Items.FirstOrDefault(m => m.Name == "dev")) is not null,
                "the service to sign in and make its mount", context: () => Log(home));
            await observer.AttachAsync(dev!);
            await observer.Daemon.WaitUntilReadyAsync(CancellationToken.None);

            // Up: a small file and a multi-chunk one in a folder.
            var small = Machine.Random(700);
            var large = Machine.Random(3 * 1024 * 1024);
            await File.WriteAllBytesAsync(Path.Combine(folder, "a.txt"), small);
            Directory.CreateDirectory(Path.Combine(folder, "dir"));
            await File.WriteAllBytesAsync(Path.Combine(folder, "dir", "b.bin"), large);
            await Waiting.UntilAsync(
                () => Committed(observer, "a.txt") && Committed(observer, "dir/b.bin"),
                "both files committed on the server", 120, () => Log(home));
            await observer.PullAsync("dir/b.bin");
            Assert.Equal(large, observer.Read("dir/b.bin"));

            // A local delete reaches the server.
            File.Delete(Path.Combine(folder, "a.txt"));
            await Waiting.UntilAsync(() => !observer.Exists("a.txt"), "the delete on the server", 120, () => Log(home));

            // Down: another device's file arrives as a placeholder, is pulled through the binary, then evicted again.
            var theirs = Machine.Random(5000);
            observer.Write("from-observer.txt", theirs);
            var there = Path.Combine(folder, "from-observer.txt");
            await Waiting.UntilAsync(() => File.Exists(there) && new FileInfo(there).Length == 0, "the placeholder in the folder", 120, () => Log(home));
            Assert.Equal(0, await RunAsync(binary, ["pull", there], env, home));
            Assert.Equal(theirs, await File.ReadAllBytesAsync(there));
            Assert.Equal(0, await RunAsync(binary, ["evict", there], env, home));
            Assert.Equal(0, new FileInfo(there).Length);
            Assert.False(service.HasExited, Log(home));
        }
        finally
        {
            if (!service.HasExited)
            {
                service.Kill(entireProcessTree: true);
                await service.WaitForExitAsync();
            }
        }
    }

    private static bool Committed(Machine machine, string rel)
    {
        try
        {
            return machine.Daemon.GetStatus(null, machine.PathOf(rel)).Path?.Version >= 1;
        }
        catch (Drive.Sync.Engine.SyncRequestException)
        {
            return false;
        }
    }

    private static Process Start(string binary, string[] args, Dictionary<string, string> env, string log)
    {
        var info = new ProcessStartInfo(binary) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        foreach (var (key, value) in env)
        {
            info.Environment[key] = value;
        }

        var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {binary}.");
        var writer = new StreamWriter(log) { AutoFlush = true };
        process.OutputDataReceived += (_, e) => { lock (writer) { writer.WriteLine(e.Data); } };
        process.ErrorDataReceived += (_, e) => { lock (writer) { writer.WriteLine(e.Data); } };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task<int> RunAsync(string binary, string[] args, Dictionary<string, string> env, string home)
    {
        using var process = Start(binary, args, env, Path.Combine(home, $"cli-{Guid.NewGuid():N}.log"));
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(120));
        return process.ExitCode;
    }

    private static string Log(string home)
    {
        var path = Path.Combine(home, "service.log");
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();
            return text.Length > 6000 ? text[^6000..] : text;
        }
        catch (IOException ex)
        {
            return $"(no service log: {ex.Message})";
        }
    }
}
