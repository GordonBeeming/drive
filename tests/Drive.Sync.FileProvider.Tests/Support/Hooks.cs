namespace Drive.Sync.FileProvider.Tests.Support;

internal static class Hooks
{
    /// <summary>
    /// True for the calls that carry upload content. The engine sends chunks through the batch route, and the older
    /// per-session route is still served; a hook that waits on one only would hold nothing back.
    /// </summary>
    public static bool IsChunkUpload(string call) => call is "UploadChunksAsync" or "UploadMountChunksAsync";
}
