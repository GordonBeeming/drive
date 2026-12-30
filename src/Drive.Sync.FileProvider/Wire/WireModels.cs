using System.Text.Json.Serialization;

namespace Drive.Sync.FileProvider.Wire;

/// <summary>The operations the extension can ask of the daemon.</summary>
public static class WireOps
{
    public const string Hello = "hello";
    public const string Stat = "stat";
    public const string List = "list";
    public const string Fetch = "fetch";
    public const string Create = "create";
    public const string Modify = "modify";
    public const string Delete = "delete";
    public const string Changes = "changes";
}

/// <summary>Error codes carried in a reply; the extension maps each to an <c>NSFileProviderError</c>.</summary>
public static class WireErrorCodes
{
    public const string NotFound = "not_found";
    public const string Exists = "exists";
    public const string Invalid = "invalid";
    public const string Unavailable = "unavailable";
    public const string PendingUpload = "pending_upload";
    public const string VersionConflict = "version_conflict";
    public const string NotEmpty = "not_empty";
    public const string Internal = "internal";
}

/// <summary>Field names listed in a modify request.</summary>
public static class WireFields
{
    public const string Contents = "contents";
    public const string Name = "name";
    public const string Parent = "parent";
    public const string Mtime = "mtime";
    public const string LastUsed = "lastUsed";
}

/// <summary>The identifier the extension uses for the domain's root folder.</summary>
public static class WireIds
{
    public const string Root = "root";

    /// <summary>The parent a list request names to ask for the working set: every item, paged by identifier.</summary>
    public const string WorkingSet = "working-set";
}

/// <summary>A request header. Raw payload bytes, when <see cref="Payload"/> is not zero, follow it.</summary>
public sealed class WireRequest
{
    public int V { get; set; } = WireProtocol.Version;

    public ulong Id { get; set; }

    public string Op { get; set; } = string.Empty;

    /// <summary>The File Provider domain the request is for; one daemon serves every attached mount.</summary>
    public string? Domain { get; set; }

    public string? Item { get; set; }

    public string? Parent { get; set; }

    public string? Name { get; set; }

    public string? Kind { get; set; }

    public string? Cursor { get; set; }

    public int? Limit { get; set; }

    public string? Since { get; set; }

    /// <summary>On changes: set by the working-set enumerator, whose reply is what the system ingests. Absent means it is not.</summary>
    public bool? WorkingSet { get; set; }

    public string? BaseContentVersion { get; set; }

    public string? BaseMetaVersion { get; set; }

    public double? Mtime { get; set; }

    /// <summary>On a modify: the modification time of the content being delivered, so an older delivery can be told from a newer save.</summary>
    public double? ContentMtime { get; set; }

    public bool? MayExist { get; set; }

    /// <summary>On delete: the system's recursive option; a folder with children is refused without it.</summary>
    public bool? Recursive { get; set; }

    /// <summary>On create of a file: whether the system handed over content (false for a dataless re-import).</summary>
    public bool? HasContents { get; set; }

    /// <summary>On modify with <c>lastUsed</c>: when the user last used the item, seconds since the Unix epoch.</summary>
    public double? LastUsed { get; set; }

    public List<string>? Fields { get; set; }

    public ulong Payload { get; set; }
}

/// <summary>An item as the extension sees it.</summary>
public sealed class WireItem
{
    public string Id { get; set; } = string.Empty;

    public string Parent { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>"file" or "dir".</summary>
    public string Kind { get; set; } = WireKinds.File;

    public ulong Size { get; set; }

    public double Mtime { get; set; }

    public string ContentVersion { get; set; } = string.Empty;

    public string MetaVersion { get; set; } = string.Empty;

    /// <summary>
    /// Set to false while this device still holds content of the item that the server does not have. The system
    /// never evicts an item that is not uploaded, so a save is not turned back into a placeholder before it is sent.
    /// Absent means uploaded.
    /// </summary>
    public bool? Uploaded { get; set; }

    /// <summary>True when the system should retain local content until Drive releases it.</summary>
    public bool? KeepDownloaded { get; set; }
}

/// <summary>The two item kinds on the wire.</summary>
public static class WireKinds
{
    public const string File = "file";
    public const string Dir = "dir";
}

/// <summary>An error in a reply.</summary>
public sealed class WireError
{
    public string Code { get; set; } = WireErrorCodes.Internal;

    public string Message { get; set; } = string.Empty;
}

/// <summary>A reply header. Raw payload bytes, when <see cref="Payload"/> is not zero, follow it.</summary>
public sealed class WireReply
{
    public int V { get; set; } = WireProtocol.Version;

    public ulong Id { get; set; }

    public bool Ok { get; set; } = true;

    public WireError? Error { get; set; }

    public WireItem? Item { get; set; }

    public List<WireItem>? Items { get; set; }

    public string? Cursor { get; set; }

    public List<string>? Deleted { get; set; }

    public string? Anchor { get; set; }

    /// <summary>On a changes reply: more changes follow the ones in this page.</summary>
    public bool? More { get; set; }

    public ulong Payload { get; set; }

    /// <summary>Builds a failure reply.</summary>
    public static WireReply Failure(ulong id, string code, string message) =>
        new() { Id = id, Ok = false, Error = new WireError { Code = code, Message = message } };
}

/// <summary>Protocol constants shared by both sockets.</summary>
public static class WireProtocol
{
    /// <summary>The protocol version.</summary>
    public const int Version = 2;

    /// <summary>Largest header either side accepts.</summary>
    public const int MaxHeaderBytes = 1 << 20;

    /// <summary>Content crosses the socket in pieces of this size.</summary>
    public const int ChunkBytes = 1 << 20;
}

/// <summary>Source-generated JSON for the extension protocol.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(WireRequest))]
[JsonSerializable(typeof(WireReply))]
internal sealed partial class WireJsonContext : JsonSerializerContext
{
}
