using Drive.Sync.State;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Engine;

internal sealed partial class MountEngine
{
    private const string DiskFullMessage = "The local disk is full. Free disk space and sync will resume automatically.";
    private readonly Dictionary<object, int> _diskPressure = new();
    private readonly record struct BlockedTransfer(long Id, bool Replay);

    public void ReportDiskPressure(string operation, Exception? failure)
    {
        var key = ("adapter", operation);
        if (failure is null)
        {
            ClearDiskPressure(key);
        }
        else
        {
            NoteDiskPressure(key, failure);
        }
    }

    private Task WaitForDiskAsync(object operation, Exception exception, CancellationToken ct)
    {
        var attempt = NoteDiskPressure(operation, exception);
        return Task.Delay(Backoff.Delay(attempt, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap), _ctx.Options.TimeProvider, ct);
    }

    private int NoteDiskPressure(object operation, Exception exception)
    {
        bool first;
        int attempt;
        lock (_diskPressure)
        {
            first = _diskPressure.Count == 0;
            attempt = _diskPressure.GetValueOrDefault(operation);
            _diskPressure[operation] = Math.Min(attempt + 1, 30);
        }

        if (first)
        {
            _log.LogWarning(exception, "{Error}", DiskFullMessage);
        }

        return attempt;
    }

    private void ClearDiskPressure(object operation)
    {
        lock (_diskPressure)
        {
            _diskPressure.Remove(operation);
        }
    }

    private void ClearTransferPressure(long id)
    {
        ClearDiskPressure(new BlockedTransfer(id, Replay: true));
        ClearDiskPressure(new BlockedTransfer(id, Replay: false));
    }

    private bool HasDiskPressure()
    {
        long[] transfers;
        lock (_diskPressure)
        {
            transfers = _diskPressure.Keys.OfType<BlockedTransfer>().Select(key => key.Id).Distinct().ToArray();
            if (transfers.Length == 0)
            {
                return _diskPressure.Count > 0;
            }
        }

        foreach (var id in Store.MissingTransfers(transfers))
        {
            ClearTransferPressure(id);
        }

        lock (_diskPressure)
        {
            return _diskPressure.Count > 0;
        }
    }

    private async Task RetryDiskAsync(object operation, Func<Task> work, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await work().ConfigureAwait(false);
                ClearDiskPressure(operation);
                return;
            }
            catch (Exception ex) when (DiskPressure.IsFull(ex))
            {
                await WaitForDiskAsync(operation, ex, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task RecoverTransferAsync(TransferRow transfer, Exception exception, bool replay, CancellationToken ct)
    {
        // Releasing a claim can fit even when writing its retry details cannot. Keep the backoff
        // until the worker actually settles the transfer or completes the interrupted operation.
        var operation = new BlockedTransfer(transfer.Id, replay);
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            if (DiskPressure.IsFull(exception))
            {
                await WaitForDiskAsync(operation, exception, ct).ConfigureAwait(false);
            }
            else
            {
                var delay = Backoff.Delay(attempt++, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap);
                _log.LogWarning(exception, "Could not return transfer {Id} to the queue; retrying.", transfer.Id);
                await Task.Delay(delay, _ctx.Options.TimeProvider, ct).ConfigureAwait(false);
            }

            try
            {
                await RequeueClaimAsync(transfer, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                exception = ex;
            }
        }
    }

    private async Task RequeueClaimAsync(TransferRow transfer, CancellationToken ct)
    {
        if (transfer.Kind != TransferKind.Download || !_hydrationGates.TryGetValue(transfer.NodeId, out var gate))
        {
            Store.RequeueRunning(transfer.Id);
            return;
        }

        // Hydration can fail while trying to restore the placeholder state. Wait for any direct pull to finish
        // before resetting the abandoned state, so the queued download can start again.
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Store.InTransaction(() =>
            {
                if (Store.GetNode(MountId, transfer.NodeId) is { State: NodeState.Hydrating })
                {
                    Store.SetState(MountId, transfer.NodeId, NodeState.Placeholder);
                }

                Store.RequeueRunning(transfer.Id);
            });
            _hydratingVersion.TryRemove(transfer.NodeId, out _);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task SettleTransferAsync(TransferRow transfer, Func<Task> settle, CancellationToken ct)
    {
        try
        {
            await settle().ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await RecoverTransferAsync(transfer, ex, replay: false, ct).ConfigureAwait(false);
        }
    }
}
