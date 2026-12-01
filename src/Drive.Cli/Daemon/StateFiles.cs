using System.Text.Json;
using System.Text.Json.Serialization;
using Drive.Client;
using Drive.Contracts;

namespace Drive.Cli;

/// <summary>Which platform adapter a mount's attachment uses.</summary>
public enum AdapterKind
{
    Folder,
    FileProvider,
}

/// <summary>
/// The adapter each mount was attached with, kept beside the daemon's state. The control API has no field
/// for it, so <c>drive mount attach</c> records the choice here before asking the daemon to attach, and the
/// daemon reads it when it builds the mount's adapter, including after a restart.
/// </summary>
internal sealed class AdapterChoices(string path)
{
    public AdapterKind? Get(MountId mount)
    {
        var all = Read();
        return all.TryGetValue(mount.ToString(), out var value) && Enum.TryParse<AdapterKind>(value, ignoreCase: true, out var kind)
            ? kind
            : null;
    }

    public void Set(MountId mount, AdapterKind kind)
    {
        var all = Read();
        all[mount.ToString()] = kind.ToString();
        Write(all);
    }

    public void Remove(MountId mount)
    {
        var all = Read();
        if (all.Remove(mount.ToString()))
        {
            Write(all);
        }
    }

    private Dictionary<string, string> Read()
    {
        if (!File.Exists(path))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(path), StateJsonContext.Default.DictionaryStringString)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The adapter file '{path}' is not valid JSON. Delete it and attach the mount again.", ex);
        }
    }

    private void Write(Dictionary<string, string> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(all, StateJsonContext.Default.DictionaryStringString));
    }
}

/// <summary>What the daemon last learned about its own sign-in, for <c>drive status</c> to show.</summary>
/// <param name="State">signed_out, expired or active.</param>
/// <param name="Message">Why, when the state is not active.</param>
/// <param name="UpdatedAt">When the state changed, UTC.</param>
internal sealed record SessionStatus(string State, string? Message, DateTimeOffset UpdatedAt)
{
    public const string SignedOut = "signed_out";
    public const string Expired = "expired";
    public const string Active = "active";

    public static string NameOf(SessionState state) => state switch
    {
        SessionState.SignedOut => SignedOut,
        SessionState.Expired => Expired,
        _ => Active,
    };
}

internal sealed class SessionStatusFile(string path)
{
    public SessionStatus? Read()
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(path), StateJsonContext.Default.SessionStatus);
        }
        catch (JsonException)
        {
            // The file is only a hint for status; a torn or corrupt one means "unknown", not a failure.
            return null;
        }
    }

    public void Write(SessionStatus status)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(status, StateJsonContext.Default.SessionStatus));
        File.Move(temp, path, overwrite: true);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(SessionStatus))]
internal sealed partial class StateJsonContext : JsonSerializerContext
{
}
