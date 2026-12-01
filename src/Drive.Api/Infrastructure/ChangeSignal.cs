using System.Collections.Concurrent;

namespace Drive.Api.Infrastructure;

/// <summary>
/// Wakes feed requests held on this replica when a change commits. It is only an accelerator: a held
/// request also re-checks the database on a timer, which is what keeps it correct across replicas.
/// </summary>
public sealed class ChangeSignal
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _waiters = new();

    /// <summary>Take this before querying, so a change committed between the query and the wait is not missed.</summary>
    public Task Subscribe(Guid mountId) =>
        _waiters.GetOrAdd(mountId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    public void Notify(Guid mountId)
    {
        if (_waiters.TryRemove(mountId, out var source))
        {
            source.TrySetResult();
        }
    }
}
