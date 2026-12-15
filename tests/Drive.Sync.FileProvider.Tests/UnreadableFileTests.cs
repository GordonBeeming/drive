using System.Runtime.Versioning;
using Drive.Sync.Platform;

namespace Drive.Sync.FileProvider.Tests;

[UnsupportedOSPlatform("windows")]
public sealed class UnreadableFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "uf" + Guid.NewGuid().ToString("N")[..8]);

    public UnreadableFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var file in Directory.GetFiles(_dir))
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task A_file_the_platform_refuses_to_read_is_reported_as_unreadable_not_as_changed_and_hashes_once_it_can_be_read()
    {
        if (Environment.UserName == "root")
        {
            // Root reads every file whatever its mode; the file cannot be made unreadable to test it.
            return;
        }

        var path = Path.Combine(_dir, "refused.bin");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var expected = await ContentHash.OfFileAsync(path, CancellationToken.None);

        File.SetUnixFileMode(path, UnixFileMode.None);
        await Assert.ThrowsAsync<LocalContentUnreadableException>(() => ContentHash.OfFileAsync(path, CancellationToken.None));

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal(expected, await ContentHash.OfFileAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task A_missing_file_is_still_a_missing_file()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => ContentHash.OfFileAsync(Path.Combine(_dir, "none.bin"), CancellationToken.None));
    }
}
