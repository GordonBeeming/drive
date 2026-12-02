using Drive.Sync.Engine;
using Drive.Sync.Tests.Fakes;

namespace Drive.Client
{
    /// <summary>Stands in for the API client's exception, which the engine recognises by its full name.</summary>
    public sealed class DriveConnectionException(string message) : Exception(message);
}

namespace Drive.Sync.Tests
{
    public sealed class WriteGateTests
    {
        [Fact]
        public async Task The_gate_lets_one_through_at_a_time_and_urgent_waiters_go_before_queued_ones()
        {
            var gate = new WriteGate();
            await gate.WaitAsync(false, CancellationToken.None);
            var order = new List<string>();
            var normal1 = Task.Run(async () =>
            {
                await gate.WaitAsync(false, CancellationToken.None);
                lock (order)
                {
                    order.Add("normal1");
                }

                gate.Release();
            });
            await Task.Delay(100);
            var normal2 = Task.Run(async () =>
            {
                await gate.WaitAsync(false, CancellationToken.None);
                lock (order)
                {
                    order.Add("normal2");
                }

                gate.Release();
            });
            await Task.Delay(100);
            var urgent = Task.Run(async () =>
            {
                await gate.WaitAsync(true, CancellationToken.None);
                lock (order)
                {
                    order.Add("urgent");
                }

                gate.Release();
            });
            await Task.Delay(100);

            gate.Release();
            await Task.WhenAll(normal1, normal2, urgent);

            Assert.Equal(["urgent", "normal1", "normal2"], order);
        }

        [Fact]
        public async Task A_waiter_that_is_cancelled_leaves_the_queue_and_the_gate_still_works()
        {
            var gate = new WriteGate();
            await gate.WaitAsync(false, CancellationToken.None);
            using var cts = new CancellationTokenSource();
            var waiting = gate.WaitAsync(false, cts.Token);
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

            gate.Release();

            await gate.WaitAsync(false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            gate.Release();
        }

        [Fact]
        public void A_connection_failure_from_the_api_client_is_waited_out_not_counted_against_the_transfer()
        {
            var ex = new Drive.Client.DriveConnectionException("No answer within 30 seconds.");

            Assert.True(Failure.IsOffline(ex));
            Assert.False(Failure.IsPermanent(ex));
        }

        [Fact]
        public async Task Six_hundred_files_go_up_with_one_write_to_the_mount_in_flight_at_a_time()
        {
            var server = new FakeDriveServer();
            var mount = server.CreateMount("gate");
            await using var device = await TestDevice.StartAsync(
                server, "a", tweak: o =>
                {
                    o.TransferConcurrency = 16;
                    o.QuietPeriod = TimeSpan.FromMilliseconds(400);
                });
            for (var i = 0; i < 600; i++)
            {
                device.Write($"d{i % 12}/f{i}.txt", TestDevice.Random(300, seed: i));
            }

            await device.AttachAsync(mount);

            await TestDevice.EventuallyAsync(() => server.Commits == 600, "all 600 files to commit", seconds: 120);
            Assert.Equal(1, server.MaxConcurrentWrites);
        }
    }
}
