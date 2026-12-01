namespace Drive.Sync;

/// <summary>
/// Placeholder so the project builds before the sync engine lands. Holds the one fact every adapter
/// shares: the on-disk name of the daemon's state database.
/// </summary>
public static class SyncEngineInfo
{
    public const string StateDatabaseFileName = "state.db";
}
