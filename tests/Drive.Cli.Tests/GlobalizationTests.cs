using System.Text.Json;
using Drive.Sync.Platform;

namespace Drive.Cli.Tests;

/// <summary>The shipped binary must be able to normalise Unicode file names, as the API does.</summary>
public sealed class GlobalizationTests
{
    [Fact]
    public void The_drive_binary_is_not_built_with_invariant_globalisation()
    {
        // The runtime configuration the drive binary is built with, as copied beside the tests: the same settings the
        // published binary is compiled with.
        var path = Path.Combine(AppContext.BaseDirectory, "drive.runtimeconfig.json");
        using var config = JsonDocument.Parse(File.ReadAllText(path));
        var properties = config.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties");

        Assert.False(
            properties.TryGetProperty("System.Globalization.Invariant", out var invariant) && invariant.GetBoolean(),
            "drive is built with invariant globalisation: Unicode name normalisation would do nothing.");
    }

    [Fact]
    public void Names_that_differ_only_in_how_an_accent_is_written_get_one_key_here_and_on_the_server()
    {
        Assert.True(UnicodeNames.NormalizationWorks);
        var composed = "caf\u00E9.txt";
        var decomposed = "cafe\u0301.txt";

        // The engine's default key (what the File Provider adapter uses) and the API's key, as written in NodeNames.Key.
        static string ClientKey(string name) => name.Normalize(System.Text.NormalizationForm.FormC).ToUpperInvariant();
        static string ServerKey(string name) =>
            name.Normalize(System.Text.NormalizationForm.FormC).ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormC);

        Assert.Equal(ClientKey(composed), ClientKey(decomposed));
        Assert.Equal(ServerKey(composed), ServerKey(decomposed));
        Assert.Equal(ClientKey("CAF\u00C9.TXT"), ClientKey(decomposed));
        Assert.Equal(ServerKey("CAF\u00C9.TXT"), ServerKey(decomposed));
    }
}
