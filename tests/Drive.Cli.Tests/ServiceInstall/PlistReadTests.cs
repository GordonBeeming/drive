using System.Net;
using System.Xml.Linq;
using Drive.Cli.Tests.Support;
using Drive.Client.Storage;

namespace Drive.Cli.Tests.ServiceInstall;

/// <summary>Reading the installed plist back never touches the network and never expands an entity.</summary>
public sealed class PlistReadTests
{
    private sealed class NoRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The plist read must not run a process.");
    }

    private static MacOsServiceInstaller Installer(TempDirectory home, out MacOsServiceOptions options)
    {
        var paths = new DrivePaths(HostPlatform.MacOs, home.Root, name => name == "DRIVE_STATE_DIR" ? home.Combine("state") : null);
        options = new MacOsServiceOptions("dev.drivesync.test", home.Root, paths, 501);
        Directory.CreateDirectory(Path.GetDirectoryName(options.PlistPath)!);
        return new MacOsServiceInstaller(options, new NoRunner());
    }

    private static string Plist(string doctype, string binary) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        {doctype}
        <plist version="1.0"><dict>
          <key>Label</key><string>dev.drivesync.test</string>
          <key>ProgramArguments</key><array><string>{binary}</string><string>service</string><string>run</string></array>
        </dict></plist>
        """;

    /// <summary>A loopback server standing in for the address in the DOCTYPE; it counts every request.</summary>
    private sealed class DtdServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private int _requests;

        public DtdServer()
        {
            for (var attempt = 0; ; attempt++)
            {
                Port = Random.Shared.Next(20000, 60000);
                _listener.Prefixes.Clear();
                _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
                try
                {
                    _listener.Start();
                    break;
                }
                catch (HttpListenerException) when (attempt < 20)
                {
                    // That port is taken; try another.
                }
            }

            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    try
                    {
                        var context = await _listener.GetContextAsync();
                        Interlocked.Increment(ref _requests);
                        context.Response.StatusCode = 404;
                        context.Response.Close();
                    }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                    {
                        return;
                    }
                }
            });
        }

        public int Port { get; }

        public int Requests => Volatile.Read(ref _requests);

        public string Doctype => $"<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://127.0.0.1:{Port}/PropertyList-1.0.dtd\">";

        public void Dispose() => _listener.Close();
    }

    [Fact]
    public void A_plist_with_the_apple_doctype_is_read_without_any_request_for_the_dtd()
    {
        using var home = new TempDirectory();
        using var server = new DtdServer();
        var installer = Installer(home, out var options);
        File.WriteAllText(options.PlistPath, Plist(server.Doctype, "/opt/drive/drive"));

        Assert.Equal("/opt/drive/drive", installer.InstalledBinary());
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public void A_plist_without_a_doctype_is_read_the_same_way()
    {
        using var home = new TempDirectory();
        var installer = Installer(home, out var options);
        File.WriteAllText(options.PlistPath, Plist(string.Empty, "/opt/drive/drive"));

        Assert.Equal("/opt/drive/drive", installer.InstalledBinary());
    }

    [Fact]
    public void An_internal_entity_in_the_doctype_is_not_expanded()
    {
        using var home = new TempDirectory();
        var installer = Installer(home, out var options);
        File.WriteAllText(options.PlistPath, Plist("<!DOCTYPE plist [<!ENTITY evil \"/tmp/expanded\">]>", "&evil;"));

        // The reference has nothing to resolve to, so the file is unreadable and the answer is the "no hint" one.
        Assert.Null(installer.InstalledBinary());
    }

    [Fact]
    public void The_default_loader_does_not_fetch_the_dtd_either_on_this_runtime()
    {
        // Pins down the answer to "does XDocument.Load go to the network for Apple's DTD": it does not, because the
        // reader it creates has no resolver. The code above no longer depends on that default.
        using var home = new TempDirectory();
        using var server = new DtdServer();
        var path = home.Combine("old.plist");
        File.WriteAllText(path, Plist(server.Doctype, "/opt/drive/drive"));

        _ = XDocument.Load(path);

        Assert.Equal(0, server.Requests);
    }
}
