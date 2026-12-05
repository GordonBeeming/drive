namespace Drive.Contracts;

/// <summary>
/// Hard limits shared by the API, the daemon and the CLI. The API enforces every one and answers a
/// breach with <c>400 limit_exceeded</c>; clients use them to size what they send.
/// </summary>
public static class DriveLimits
{
    private const int Kib = 1024;
    private const int Mib = 1024 * Kib;

    /// <summary>Items per page for listings and the change feed.</summary>
    public const int PageSize = 500;

    /// <summary>Smallest chunk the content-defined chunker emits, except for the last chunk of a file. 256 KiB.</summary>
    public const int ChunkMinBytes = 256 * Kib;

    /// <summary>Target average chunk size. 1 MiB.</summary>
    public const int ChunkAverageBytes = 1 * Mib;

    /// <summary>Largest chunk. 4 MiB.</summary>
    public const int ChunkMaxBytes = 4 * Mib;

    /// <summary>Largest request body the API accepts on any route, and the size of a full chunk pack. 8 MiB.</summary>
    public const int RequestMaxBytes = 8 * Mib;

    /// <summary>
    /// Most chunks in one version. A declared manifest is about 100 bytes of JSON per chunk, so this keeps it near
    /// 5 MB, inside <see cref="RequestMaxBytes"/> with room to spare. That is about 50 GB at the average chunk
    /// size and 200 GB at the largest.
    /// </summary>
    public const int ChunkListMax = 50_000;

    /// <summary>Most nodes in one batch lease request.</summary>
    public const int LeaseBatchMax = 1_000;

    /// <summary>Most items in one batch node create.</summary>
    public const int BatchNodesMax = 500;

    /// <summary>Most uploads declared in one batch.</summary>
    public const int BatchIntentsMax = 500;

    /// <summary>Most chunk entries across all items of one batch of declared uploads.</summary>
    public const int BatchChunkRefsMax = 50_000;

    /// <summary>Most sessions committed in one batch.</summary>
    public const int BatchCommitMax = 500;

    /// <summary>Longest the API holds a change feed request open before answering with an empty page.</summary>
    public const int LongPollSeconds = 25;

    /// <summary>How long an intent lives without upload progress before the API discards it.</summary>
    public const int IntentExpiryHours = 24;

    /// <summary>Longest node name, in UTF-16 code units.</summary>
    public const int NodeNameMaxLength = 255;

    /// <summary>Longest mount name, in UTF-16 code units.</summary>
    public const int MountNameMaxLength = 100;

    /// <summary>Longest device name, in UTF-16 code units.</summary>
    public const int DeviceNameMaxLength = 100;
}
