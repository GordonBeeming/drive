namespace Drive.Cli.Tests.Support;

public sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        // Resolve symlinks (/var -> /private/var on macOS) so paths compare equal to what the code reports.
        var temp = Path.GetTempPath().TrimEnd('/');
        var root = Directory.ResolveLinkTarget(temp, returnFinalTarget: true)?.FullName ?? temp;
        Root = Path.Combine(root, "drive-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string Combine(params string[] parts) => Path.Combine([Root, .. parts]);

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
