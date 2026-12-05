using Drive.Cli.Tests.Support;
using Drive.Client.Storage;

namespace Drive.Cli.Tests.Client;

public sealed class TokenStoreTests
{
    private static readonly StoredTokens Sample = new("access-secret", "refresh-secret", Samples.Now, Samples.ApiUrl);

    [Fact]
    public void File_store_round_trips_and_clears()
    {
        using var dir = new TempDirectory();
        var store = new FileTokenStore(dir.Combine("state", "tokens.json"));

        Assert.Null(store.Load());
        store.Save(Sample);
        Assert.Equal(Sample, store.Load());

        store.Clear();
        Assert.Null(store.Load());
        store.Clear();
    }

    [UnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void File_store_writes_the_file_0600_inside_a_0700_directory()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("state", "tokens.json");
        new FileTokenStore(path).Save(Sample);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(dir.Combine("state")));
    }

    [UnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void File_store_keeps_0600_when_it_replaces_an_existing_file()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("tokens.json");
        var store = new FileTokenStore(path);
        store.Save(Sample);
        store.Save(Sample with { AccessToken = "newer" });

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal("newer", store.Load()?.AccessToken);
        Assert.Single(Directory.GetFiles(dir.Root));
    }

    [UnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void File_store_refuses_a_file_other_users_can_read()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("tokens.json");
        var store = new FileTokenStore(path);
        store.Save(Sample);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

        var ex = Assert.Throws<TokenStoreException>(store.Load);

        Assert.Contains("chmod 600", ex.Message);
        Assert.DoesNotContain("access-secret", ex.Message);
    }

    [Fact]
    public void File_store_reports_a_corrupt_file_without_echoing_its_content()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("tokens.json");
        File.WriteAllText(path, "{ not json access-secret");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var ex = Assert.Throws<TokenStoreException>(() => new FileTokenStore(path).Load());

        Assert.DoesNotContain("access-secret", ex.Message);
    }

    [Fact]
    public void Tokens_never_appear_in_their_text_form()
    {
        Assert.DoesNotContain("access-secret", Sample.ToString());
        Assert.DoesNotContain("refresh-secret", Sample.ToString());
    }

    [KeychainFact]
    public void Keychain_store_round_trips_and_cleans_up_after_itself()
    {
        var service = $"dev.drivesync.test.{Guid.NewGuid():N}";
        var store = new KeychainTokenStore(service, Path.Combine(Path.GetTempPath(), service + ".lock"));
        try
        {
            Assert.Null(KeychainCall.Run(store.Load));

            KeychainCall.Run(() => store.Save(Sample));
            Assert.Equal(Sample, KeychainCall.Run(store.Load));

            var replacement = Sample with { AccessToken = "rotated", RefreshToken = "rotated-refresh" };
            KeychainCall.Run(() => store.Save(replacement));
            Assert.Equal(replacement, KeychainCall.Run(store.Load));

            KeychainCall.Run(store.Clear);
            Assert.Null(KeychainCall.Run(store.Load));
        }
        finally
        {
            KeychainCall.Run(store.Clear);
        }
    }

    [Fact]
    public void Factory_picks_the_keychain_on_a_normal_mac_install_and_a_file_otherwise()
    {
        using var dir = new TempDirectory();

        var mac = new DrivePaths(HostPlatform.MacOs, dir.Root, _ => null);
        var macDev = new DrivePaths(HostPlatform.MacOs, dir.Root, name => name == "DRIVE_STATE_DIR" ? dir.Combine("dev") : null);
        var linux = new DrivePaths(HostPlatform.Linux, dir.Root, _ => null);

        // The decision, on every host.
        Assert.True(TokenStoreFactory.UsesKeychain(mac));
        Assert.False(TokenStoreFactory.UsesKeychain(macDev));
        Assert.False(TokenStoreFactory.UsesKeychain(linux));

        // What is built from it: stores that need no Keychain anywhere, and the Keychain store where one exists.
        Assert.IsType<FileTokenStore>(TokenStoreFactory.Create(macDev));
        Assert.IsType<FileTokenStore>(TokenStoreFactory.Create(linux));
        Assert.Equal(dir.Combine("dev", "tokens.json"), ((FileTokenStore)TokenStoreFactory.Create(macDev)).FilePath);
        if (OperatingSystem.IsMacOS())
        {
            Assert.IsType<KeychainTokenStore>(TokenStoreFactory.Create(mac));
        }
        else
        {
            Assert.Throws<PlatformNotSupportedException>(() => TokenStoreFactory.Create(mac));
        }
    }

    [Fact]
    public void Config_store_round_trips_and_returns_an_empty_config_when_missing()
    {
        using var dir = new TempDirectory();
        var store = new ConfigStore(dir.Combine("cfg", "config.json"));
        Assert.Equal(new DriveConfig(), store.Load());

        var device = Drive.Contracts.DeviceId.New();
        store.Save(new DriveConfig("https://drive.example.com", device, "laptop"));

        Assert.Equal(new DriveConfig("https://drive.example.com", device, "laptop"), store.Load());
    }

    [Fact]
    public void Paths_follow_each_platforms_conventions_and_the_state_dir_override()
    {
        Assert.Equal(
            "/Users/u/Library/Application Support/drive",
            new DrivePaths(HostPlatform.MacOs, "/Users/u", _ => null).ConfigDirectory);

        var linux = new DrivePaths(HostPlatform.Linux, "/home/u", _ => null);
        Assert.Equal("/home/u/.config/drive", linux.ConfigDirectory);
        Assert.Equal("/home/u/.local/state/drive", linux.StateDirectory);

        var xdg = new DrivePaths(HostPlatform.Linux, "/home/u", name => name switch
        {
            "XDG_CONFIG_HOME" => "/cfg",
            "XDG_STATE_HOME" => "relative/ignored",
            _ => null,
        });
        Assert.Equal("/cfg/drive", xdg.ConfigDirectory);
        Assert.Equal("/home/u/.local/state/drive", xdg.StateDirectory);

        var overridden = new DrivePaths(HostPlatform.MacOs, "/Users/u", name => name == "DRIVE_STATE_DIR" ? "/tmp/dev1" : null);
        Assert.True(overridden.StateDirectoryOverridden);
        Assert.Equal("/tmp/dev1", overridden.ConfigDirectory);
        Assert.Equal("/tmp/dev1/tokens.json", overridden.TokenFile);
        Assert.Equal("/tmp/dev1/logs/service.log", overridden.ServiceLogFile);
    }

    [Theory]
    [InlineData(-25308, "locked")]
    [InlineData(-25293, "refused")]
    [InlineData(-25291, "No login keychain")]
    public void Keychain_errors_say_what_to_do_and_never_contain_the_secret(int status, string hint)
    {
        var message = new KeychainException("read", status).Message;

        Assert.Contains($"OSStatus {status}", message);
        Assert.Contains(hint, message);
    }

    [KeychainFact]
    public async Task Concurrent_keychain_writes_from_several_processes_worth_of_threads_never_fail_or_mix_values()
    {
        var service = $"dev.drivesync.test.{Guid.NewGuid():N}";
        var store = new KeychainTokenStore(service, Path.Combine(Path.GetTempPath(), service + ".lock"));
        try
        {
            // Saves, reads and clears from many threads: the Security framework can deadlock inside itself when a process
            // enters it from several threads at once, which showed up as a stall with no prompt on screen.
            await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() =>
            {
                for (var round = 0; round < 3; round++)
                {
                    KeychainCall.Run(() => store.Save(Sample with { AccessToken = $"token-{i}" }));
                    KeychainCall.Run(store.Load);
                    if (i % 4 == 0)
                    {
                        KeychainCall.Run(store.Clear);
                    }
                }

                KeychainCall.Run(() => store.Save(Sample with { AccessToken = $"token-{i}" }));
            })));

            var stored = KeychainCall.Run(store.Load);
            Assert.NotNull(stored);
            Assert.StartsWith("token-", stored.AccessToken, StringComparison.Ordinal);
            Assert.Equal(Sample.RefreshToken, stored.RefreshToken);
        }
        finally
        {
            KeychainCall.Run(store.Clear);
        }
    }
}
