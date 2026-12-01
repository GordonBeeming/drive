using System.Text;
using Drive.Contracts.Mounts;
using Drive.Sync.Control;
using Drive.Sync.Folder;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class ControlSocketPathTests : IDisposable
{
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "sp" + Guid.NewGuid().ToString("N")[..6]);

    public ControlSocketPathTests() => Directory.CreateDirectory(_scratch);

    public void Dispose() => Directory.Delete(_scratch, recursive: true);

    private static string LongStateDirectory(string root) => Path.Combine(root, new string('d', 150), "state");

    [Fact]
    public void A_short_state_directory_keeps_the_socket_inside_it()
    {
        var path = ControlSocketPath.For("/tmp/x/state");

        Assert.Equal("/tmp/x/state/control.sock", path);
    }

    [Fact]
    public void A_long_state_directory_gets_a_short_socket_path_that_both_sides_compute_alike()
    {
        var state = LongStateDirectory("/Users/someone/Developer/worktrees");

        var path = ControlSocketPath.For(state);

        Assert.InRange(Encoding.UTF8.GetByteCount(path), 1, 100);
        Assert.Equal(path, ControlSocketPath.For(state));
        Assert.Equal(path, DaemonControlClient.SocketPathFor(state));
        Assert.EndsWith(".sock", path, StringComparison.Ordinal);
        Assert.NotEqual(path, ControlSocketPath.For(state + "2"));
        Assert.DoesNotContain(new string('d', 20), path, StringComparison.Ordinal);
    }

    [Fact]
    public void When_even_the_fallback_cannot_fit_the_error_is_typed_and_says_what_to_change()
    {
        var hugeTemp = Path.Combine(_scratch, new string('t', 120));

        var error = Assert.Throws<ControlSocketPathException>(
            () => ControlSocketPath.Resolve(LongStateDirectory("/Users/someone"), hugeTemp));

        Assert.Equal(ControlErrors.SocketPathInvalid, error.Code);
        Assert.Contains("TMPDIR", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_fallback_folder_that_other_users_could_write_to_is_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var state = LongStateDirectory("/Users/someone");
        var folder = Path.GetDirectoryName(ControlSocketPath.Resolve(state, _scratch).Path) ?? throw new InvalidOperationException();
        Directory.CreateDirectory(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);

        Assert.Throws<ControlSocketPathException>(() => ControlSocketPath.PrepareForServer(state, _scratch));
        Assert.Throws<ControlSocketPathException>(() => ControlSocketPath.VerifyForClient(state, _scratch));
    }

    [Fact]
    public void A_fallback_folder_that_is_a_link_is_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var state = LongStateDirectory("/Users/someone");
        var folder = Path.GetDirectoryName(ControlSocketPath.Resolve(state, _scratch).Path) ?? throw new InvalidOperationException();
        var elsewhere = Path.Combine(_scratch, "elsewhere");
        Directory.CreateDirectory(elsewhere, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateSymbolicLink(folder, elsewhere);

        Assert.Throws<ControlSocketPathException>(() => ControlSocketPath.PrepareForServer(state, _scratch));
    }

    [Fact]
    public void A_new_fallback_folder_is_private_to_its_owner()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var state = LongStateDirectory("/Users/someone");

        var path = ControlSocketPath.PrepareForServer(state, _scratch);

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.GetDirectoryName(path) ?? throw new InvalidOperationException()));
    }

    [Fact]
    public async Task The_client_reports_a_missing_daemon_and_an_unusable_path_as_control_errors()
    {
        var missing = await Assert.ThrowsAnyAsync<ControlException>(
            () => DaemonControlClient.ConnectAsync(Path.Combine(_scratch, "nobody.sock"), CancellationToken.None));
        Assert.Equal(ControlErrors.Unreachable, missing.Code);

        var tooLong = await Assert.ThrowsAnyAsync<ControlException>(
            () => DaemonControlClient.ConnectAsync(Path.Combine(_scratch, new string('x', 200) + ".sock"), CancellationToken.None));
        Assert.Equal(ControlErrors.SocketPathInvalid, tooLong.Code);
    }

    [Fact]
    public async Task A_daemon_whose_socket_path_cannot_fit_refuses_to_start_and_releases_its_state_directory()
    {
        var state = LongStateDirectory(_scratch);
        var daemon = new SyncDaemon(
            new FakeDriveServer().CreateClient(Drive.Contracts.DeviceId.New()),
            new FolderAdapterFactory(),
            new DriveSyncOptions
            {
                StateDirectory = state,
                DeviceName = "x",
                SocketFallbackRoot = Path.Combine(_scratch, new string('t', 120)),
            });

        var error = await Assert.ThrowsAsync<ControlSocketPathException>(() => daemon.StartAsync(CancellationToken.None));

        Assert.Equal(ControlErrors.SocketPathInvalid, error.Code);
        Assert.False(File.Exists(Path.Combine(state, "state.db")));
        await using var again = new SyncDaemon(
            new FakeDriveServer().CreateClient(Drive.Contracts.DeviceId.New()),
            new FolderAdapterFactory(),
            new DriveSyncOptions { StateDirectory = state, DeviceName = "x", EnableControlServer = false });
        await again.StartAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_state_directory_with_a_150_character_path_works_end_to_end_over_the_socket()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("long");
        var content = TestDevice.Random(40_000);
        await server.SeedFileAsync(mount.Id, "a.txt", content);
        var home = Path.Combine(TestDevice.NewHome(), new string('h', 140));
        await using var device = await TestDevice.StartAsync(server, "long", home);
        Assert.True(device.StateDirectory.Length > 150);

        Assert.Equal(device.Daemon.ControlSocketPath, DaemonControlClient.SocketPathFor(device.StateDirectory));
        Assert.NotEqual(Path.Combine(device.StateDirectory, "control.sock"), device.Daemon.ControlSocketPath);
        await using var client = await DaemonControlClient.ConnectToStateDirectoryAsync(device.StateDirectory, CancellationToken.None);
        await client.AttachAsync(mount.Id.ToString(), device.Root, null, CancellationToken.None);
        var pull = await client.PullAsync(device.PathOf("a.txt"), null, wait: true, CancellationToken.None);

        Assert.True(pull.Hydrated);
        Assert.Equal(content, device.Read("a.txt"));
        Assert.Equal("long", (await client.StatusAsync(null, null, CancellationToken.None)).DeviceName);
        if (!OperatingSystem.IsWindows())
        {
            var socket = device.Daemon.ControlSocketPath;
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(socket));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(socket) ?? throw new InvalidOperationException()));
        }
    }
}
