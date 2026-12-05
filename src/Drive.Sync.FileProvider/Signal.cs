namespace Drive.Sync.FileProvider;

/// <summary>A wake-up call for a loop that sleeps until there is work.</summary>
internal sealed class Signal
{
    private readonly SemaphoreSlim _gate = new(0, 1);

    public void Set()
    {
        try
        {
            _gate.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled; the waiter will see the work.
        }
    }

    /// <summary>Waits for <see cref="Set"/>. Cancellation throws.</summary>
    public Task WaitAsync(CancellationToken cancellationToken) => _gate.WaitAsync(cancellationToken);
}
