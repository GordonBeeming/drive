using Microsoft.Extensions.Options;

namespace Drive.Api.Infrastructure;

/// <summary>
/// Counts the change-feed requests this process is holding open, in total and per device and mount, so that one device
/// cannot occupy the process with waiting requests (the rate limiter counts requests per minute, not requests that are
/// still open). Counts live in memory: each replica applies the limits to itself.
/// </summary>
public sealed class LongPollGate(IOptions<DriveOptions> options)
{
    private readonly object _gate = new();
    private readonly Dictionary<(Guid Device, Guid Mount), int> _perDevice = [];
    private int _total;

    /// <summary>Takes a place, or returns null when the process or this device and mount is full. Dispose the result to give the place back.</summary>
    public IDisposable? TryEnter(Guid device, Guid mount)
    {
        var limits = options.Value.RateLimit;
        lock (_gate)
        {
            var key = (device, mount);
            _perDevice.TryGetValue(key, out var held);
            if (_total >= limits.LongPollsInFlight || held >= limits.LongPollsPerDeviceAndMount)
            {
                return null;
            }

            _total++;
            _perDevice[key] = held + 1;
        }

        return new Place(this, device, mount);
    }

    private void Leave(Guid device, Guid mount)
    {
        lock (_gate)
        {
            _total--;
            var key = (device, mount);
            if (_perDevice[key] <= 1)
            {
                _perDevice.Remove(key);
            }
            else
            {
                _perDevice[key]--;
            }
        }
    }

    private sealed class Place(LongPollGate owner, Guid device, Guid mount) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
            {
                owner.Leave(device, mount);
            }
        }
    }
}
