namespace Drive.Sync.State;

/// <summary>Lets callers outside the sync engine prove the state database can be opened without exposing the store.</summary>
public static class StateStoreProbe
{
    /// <summary>Creates a state database at <paramref name="path"/>, applies the migrations and closes it again.</summary>
    public static void OpenAndClose(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        StateStore.Open(path).Dispose();
    }
}
