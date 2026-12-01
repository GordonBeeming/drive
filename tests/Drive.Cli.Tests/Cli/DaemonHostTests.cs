using Drive.Cli.Tests.Support;
using Drive.Client.Storage;
using Drive.Contracts;
using Drive.Sync.Control;
using Drive.Sync.Platform;
using Microsoft.Extensions.Logging.Abstractions;

namespace Drive.Cli.Tests.Cli;

public sealed class AdapterSelectionTests
{
    [Theory]
    [InlineData(null, null, HostPlatform.MacOs, AdapterKind.FileProvider)]
    [InlineData(null, "/dev/sync", HostPlatform.MacOs, AdapterKind.Folder)]
    [InlineData(null, null, HostPlatform.Linux, AdapterKind.Folder)]
    [InlineData(AdapterKind.Folder, null, HostPlatform.MacOs, AdapterKind.Folder)]
    [InlineData(AdapterKind.FileProvider, "/dev/sync", HostPlatform.Linux, AdapterKind.FileProvider)]
    public void Decides_by_choice_then_sync_folder_then_platform(AdapterKind? chosen, string? syncFolder, HostPlatform platform, AdapterKind expected) =>
        Assert.Equal(expected, AdapterSelection.Decide(chosen, syncFolder, platform));

    [Fact]
    public async Task A_file_provider_mount_gets_the_adapter_on_macos_and_the_not_available_message_elsewhere()
    {
        using var dir = new TempDirectory();
        var choices = new AdapterChoices(dir.Combine("adapters.json"));
        var mount = MountId.New();
        choices.Set(mount, AdapterKind.FileProvider);
        var selection = new AdapterSelection(choices, null, HostPlatform.MacOs);
        var context = new PlatformAdapterContext(mount, "work", dir.Combine("x"), dir.Combine("s"));

        if (OperatingSystem.IsMacOS())
        {
            // Building it starts nothing: the sockets and the helper come up when the mount starts.
            await using var adapter = selection.Create(context);
            Assert.IsType<Drive.Sync.FileProvider.FileProviderAdapter>(adapter);
            return;
        }

        var ex = Assert.Throws<AdapterUnavailableException>(() => selection.Create(context));
        Assert.Contains("File Provider adapter not available in this build", ex.Message);
    }

    [Fact]
    public async Task Disposing_a_selection_that_never_made_a_file_provider_adapter_is_harmless_and_repeatable()
    {
        using var dir = new TempDirectory();
        var selection = new AdapterSelection(new AdapterChoices(dir.Combine("adapters.json")), "/dev/sync", HostPlatform.Linux);

        await selection.DisposeAsync();
        await selection.DisposeAsync();
    }

    [Fact]
    public async Task A_folder_mount_gets_a_folder_adapter()
    {
        using var dir = new TempDirectory();
        var choices = new AdapterChoices(dir.Combine("adapters.json"));
        var selection = new AdapterSelection(choices, "/dev/sync", HostPlatform.Linux);

        await using var adapter = selection.Create(new PlatformAdapterContext(MountId.New(), "work", dir.Combine("sync"), dir.Combine("s")));

        Assert.Equal("FolderAdapter", adapter.GetType().Name);
    }

    [Fact]
    public void Choices_survive_a_round_trip_and_removal()
    {
        using var dir = new TempDirectory();
        var choices = new AdapterChoices(dir.Combine("sub", "adapters.json"));
        var a = MountId.New();
        var b = MountId.New();

        choices.Set(a, AdapterKind.Folder);
        choices.Set(b, AdapterKind.FileProvider);
        choices.Remove(a);

        Assert.Null(choices.Get(a));
        Assert.Equal(AdapterKind.FileProvider, choices.Get(b));
    }
}

public sealed class DevDeviceTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] values)
    {
        var map = values.ToDictionary(v => v.Name, v => v.Value);
        return name => map.GetValueOrDefault(name);
    }

    [Fact]
    public void Nothing_is_dev_without_the_dev_variables()
    {
        Assert.Null(DevDeviceSettings.Read(Env(("DRIVE_SYNC_FOLDER", "/x")), "https://drive.example.com", "mac"));
    }

    [Fact]
    public void Reads_a_complete_loopback_configuration()
    {
        var settings = DevDeviceSettings.Read(
            Env(("DRIVE_DEV_USER_EMAIL", "a@b.c"), ("DRIVE_DEV_USER_PASSWORD", "pw"), ("DRIVE_SYNC_FOLDER", "/dev/sync"),
                ("DRIVE_API_URL", "http://localhost:5290"), ("DRIVE_DEVICE_NAME", "device-a")),
            null,
            "mac");

        Assert.NotNull(settings);
        Assert.Equal("device-a", settings.DeviceName);
        Assert.Equal("/dev/sync", settings.SyncFolder);
        Assert.True(settings.Api.IsLoopback);
    }

    [Theory]
    [InlineData("https://drive.example.com")]
    [InlineData("https://203.0.113.9")]
    public void Refuses_the_dev_login_against_anything_but_this_machine(string api)
    {
        var ex = Assert.Throws<UsageException>(() => DevDeviceSettings.Read(
            Env(("DRIVE_DEV_USER_EMAIL", "a@b.c"), ("DRIVE_DEV_USER_PASSWORD", "pw"), ("DRIVE_SYNC_FOLDER", "/dev/sync"), ("DRIVE_API_URL", api)),
            null,
            "mac"));

        Assert.Contains("local development API only", ex.Message);
        Assert.DoesNotContain("pw", ex.Message.Replace("password", string.Empty, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Refuses_when_the_only_api_address_is_a_configured_remote_one()
    {
        Assert.Throws<UsageException>(() => DevDeviceSettings.Read(
            Env(("DRIVE_DEV_USER_EMAIL", "a@b.c"), ("DRIVE_DEV_USER_PASSWORD", "pw"), ("DRIVE_SYNC_FOLDER", "/dev/sync")),
            "https://drive.example.com",
            "mac"));
    }

    [Theory]
    [InlineData("DRIVE_DEV_USER_EMAIL")]
    [InlineData("DRIVE_DEV_USER_PASSWORD")]
    public void A_half_set_pair_is_an_error_not_a_silent_skip(string only)
    {
        Assert.Throws<UsageException>(() => DevDeviceSettings.Read(Env((only, "x"), ("DRIVE_SYNC_FOLDER", "/f"), ("DRIVE_API_URL", "http://localhost:1")), null, "mac"));
    }

    [Fact]
    public void Dev_credentials_without_a_sync_folder_or_api_are_errors()
    {
        Assert.Throws<UsageException>(() => DevDeviceSettings.Read(
            Env(("DRIVE_DEV_USER_EMAIL", "a@b.c"), ("DRIVE_DEV_USER_PASSWORD", "pw"), ("DRIVE_API_URL", "http://localhost:1")), null, "mac"));
        Assert.Throws<UsageException>(() => DevDeviceSettings.Read(
            Env(("DRIVE_DEV_USER_EMAIL", "a@b.c"), ("DRIVE_DEV_USER_PASSWORD", "pw"), ("DRIVE_SYNC_FOLDER", "/f")), null, "mac"));
    }

    [Fact]
    public async Task Bootstrap_creates_the_dev_mount_with_the_shared_id_when_it_is_missing_and_attaches_with_the_folder_adapter()
    {
        using var dir = new TempDirectory();
        var api = new FakeDriveApi();
        var daemon = new FakeDaemonClient();
        var choices = new AdapterChoices(dir.Combine("adapters.json"));
        var settings = new DevDeviceSettings("a@b.c", "pw", dir.Combine("sync"), "device-a", new Uri("http://localhost:5290"));

        Assert.True(await DevDeviceBootstrap.AttachAsync(settings, api, choices, daemon, CancellationToken.None));

        var mount = Assert.Single(api.Mounts);
        Assert.Equal("dev", mount.Name);
        Assert.Equal(DevDeviceBootstrap.MountIdForDevelopment, mount.Id);
        Assert.Equal(AdapterKind.Folder, choices.Get(mount.Id));
        Assert.Contains($"attach:{mount.Id}:{dir.Combine("sync")}", daemon.Calls);
        Assert.True(Directory.Exists(dir.Combine("sync")));
    }

    [Fact]
    public async Task Bootstrap_finds_an_existing_dev_mount_and_skips_attaching_when_it_is_already_attached()
    {
        using var dir = new TempDirectory();
        var api = new FakeDriveApi();
        var existing = api.AddMount("dev");
        var daemon = new FakeDaemonClient
        {
            Status = new DaemonStatus("d", null, [new MountStatus(existing.Id, "dev", "/x", "ready", null, 0, 0, new Dictionary<string, long>(), [])], null),
        };
        var settings = new DevDeviceSettings("a@b.c", "pw", dir.Combine("sync"), "device-b", new Uri("http://localhost:5290"));

        Assert.False(await DevDeviceBootstrap.AttachAsync(settings, api, new AdapterChoices(dir.Combine("a.json")), daemon, CancellationToken.None));

        Assert.Single(api.Mounts);
        Assert.DoesNotContain(daemon.Calls, c => c.StartsWith("attach", StringComparison.Ordinal));
    }

    [Fact]
    public void The_shared_dev_mount_id_is_stable()
    {
        Assert.Equal(DevDeviceBootstrap.MountIdForDevelopment, DevDeviceBootstrap.MountIdForDevelopment);
        Assert.NotEqual(default, DevDeviceBootstrap.MountIdForDevelopment);
    }
}

/// <summary>The host with the real sync daemon, a real control socket and a fake API.</summary>
public sealed class DaemonHostTests : IDisposable
{
    // Unix socket paths are limited to about 100 bytes, which the usual temp directory on macOS can exceed.
    private readonly string _root = Path.Combine("/tmp", "dh-" + Guid.NewGuid().ToString("N")[..8]);

    public DaemonHostTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private CliHarnessForHost NewHarness(bool signedIn)
    {
        var harness = new CliHarnessForHost(_root, signedIn);
        return harness;
    }

    [Fact]
    public async Task Not_signed_in_the_service_serves_the_socket_and_records_the_session_as_signed_out()
    {
        using var harness = NewHarness(signedIn: false);
        await using var host = harness.Start();

        await harness.WaitForAsync(() => host.Mode == "signed-out");

        await using var control = await DaemonControlClient.ConnectAsync(DaemonControlClient.SocketPathFor(harness.StateDirectory), CancellationToken.None);
        var status = await control.StatusAsync(null, null, CancellationToken.None);
        Assert.Empty(status.Mounts);
        Assert.Equal("signed_out", harness.ReadSession()?.State);
    }

    [Fact]
    public async Task Credentials_that_appear_later_restart_the_daemon_without_restarting_the_service()
    {
        using var harness = NewHarness(signedIn: false);
        await using var host = harness.Start();
        await harness.WaitForAsync(() => host.Mode == "signed-out");

        harness.SignIn();
        await harness.WaitForAsync(() => host.Mode == "signed-in");

        await using var control = await DaemonControlClient.ConnectAsync(DaemonControlClient.SocketPathFor(harness.StateDirectory), CancellationToken.None);
        var status = await control.StatusAsync(null, null, CancellationToken.None);
        Assert.Equal(harness.DeviceId, status.DeviceId);
    }

    [Fact]
    public async Task Logging_out_returns_the_service_to_the_idle_state()
    {
        using var harness = NewHarness(signedIn: true);
        await using var host = harness.Start();
        await harness.WaitForAsync(() => host.Mode == "signed-in");

        harness.Tokens.Clear();

        await harness.WaitForAsync(() => host.Mode == "signed-out");
    }

    [Fact]
    public async Task A_signed_out_service_never_sends_a_request_with_its_placeholder_device()
    {
        using var harness = NewHarness(signedIn: false);
        var requests = new StubHttpHandler((_, _, _) => throw new InvalidOperationException("The signed-out service made an HTTP request."));
        Drive.Client.DriveApiClient? client = null;
        harness.UseRealClient(requests, created => client = created);
        await using var host = harness.Start();
        await harness.WaitForAsync(() => host.Mode == "signed-out");

        Assert.NotNull(client);
        var ex = await Assert.ThrowsAsync<Drive.Contracts.Errors.DriveApiException>(() => client.WhoAmIAsync(CancellationToken.None));
        await Assert.ThrowsAsync<Drive.Contracts.Errors.DriveApiException>(() => client.ListMountsAsync(CancellationToken.None));

        Assert.Equal(Drive.Contracts.Errors.ErrorCodes.Unauthorized, ex.Code);
        Assert.Equal(0, requests.Count);
    }

    [Fact]
    public async Task The_signed_out_client_is_given_a_store_that_cannot_hold_credentials_from_elsewhere()
    {
        using var harness = NewHarness(signedIn: false);
        ITokenStore? given = null;
        harness.OnCreateApi = (_, store) => given = store;
        await using var host = harness.Start();
        await harness.WaitForAsync(() => host.Mode == "signed-out");

        Assert.IsType<InMemoryTokenStore>(given);
        Assert.NotSame(harness.Tokens, given);
    }
}
