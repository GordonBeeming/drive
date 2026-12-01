using System.Text.Json;

namespace Drive.Client.Storage;

/// <summary>Reads and writes <see cref="DriveConfig"/> as a JSON file in the config directory.</summary>
public sealed class ConfigStore(string path)
{
    public string FilePath { get; } = path;

    /// <summary>The saved config, or an empty one when nothing has been saved.</summary>
    public DriveConfig Load()
    {
        if (!File.Exists(FilePath))
        {
            return new DriveConfig();
        }

        try
        {
            var bytes = File.ReadAllBytes(FilePath);
            return JsonSerializer.Deserialize(bytes, ClientJsonContext.Default.DriveConfig) ?? new DriveConfig();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The config file '{FilePath}' is not valid JSON. Fix or delete it.", ex);
        }
    }

    public void Save(DriveConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(config, ClientJsonContext.Default.DriveConfig);
        AtomicFile.WritePrivate(FilePath, bytes);
    }
}
