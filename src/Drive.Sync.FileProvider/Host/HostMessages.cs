using System.Text.Json.Serialization;

namespace Drive.Sync.FileProvider.Host;

/// <summary>Operations the daemon asks the host app helper to perform.</summary>
public static class HelperOps
{
    /// <summary>Sent once by the helper when it connects.</summary>
    public const string Hello = "hello";

    public const string AddDomain = "add-domain";
    public const string RemoveDomain = "remove-domain";
    public const string DomainPath = "domain-path";
    public const string Download = "download";
    public const string Evict = "evict";
    public const string Signal = "signal";
    public const string RequestModification = "request-modification";
    public const string ResolveErrors = "resolve-errors";
}

/// <summary>Targets of a <see cref="HelperOps.Signal"/> request besides an item identifier.</summary>
public static class HelperSignalTargets
{
    public const string WorkingSet = "working-set";
    public const string Root = "root";
}

/// <summary>A request on the helper socket: the helper's hello, or a command from the daemon.</summary>
public sealed class HelperRequest
{
    public int V { get; set; } = HelperProtocol.Version;

    public ulong Id { get; set; }

    public string Op { get; set; } = string.Empty;

    public string? Domain { get; set; }

    public string? DisplayName { get; set; }

    /// <summary>Item identifiers for download, evict and request-modification.</summary>
    public List<string>? Items { get; set; }

    /// <summary>For <see cref="HelperOps.Signal"/>: "working-set", "root" or an item identifier.</summary>
    public string? Target { get; set; }
}

/// <summary>One item a batch could not process.</summary>
public sealed class HelperFailure
{
    public string Item { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;
}

/// <summary>The reply to a <see cref="HelperRequest"/>.</summary>
public sealed class HelperReply
{
    public int V { get; set; } = HelperProtocol.Version;

    public ulong Id { get; set; }

    public bool Ok { get; set; } = true;

    public string? Error { get; set; }

    /// <summary>The domain's user-visible folder, for add-domain and domain-path.</summary>
    public string? Path { get; set; }

    /// <summary>Items a batch request could not process; the rest succeeded.</summary>
    public List<HelperFailure>? Failed { get; set; }
}

/// <summary>Constants for the helper socket.</summary>
public static class HelperProtocol
{
    /// <summary>The helper protocol version.</summary>
    public const int Version = 1;
}

/// <summary>Source-generated JSON for the helper protocol.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(HelperRequest))]
[JsonSerializable(typeof(HelperReply))]
internal sealed partial class HelperJsonContext : JsonSerializerContext
{
}
