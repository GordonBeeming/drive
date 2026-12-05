using Drive.Contracts.Errors;
using Drive.EndToEnd.Tests.Harness;

namespace Drive.EndToEnd.Tests;

[Collection(E2ECollection.Name)]
public sealed class RecoveryTests(E2EHost host)
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task An_upload_interrupted_by_a_restart_resumes_and_commits_exactly_once()
    {
        await using var s = await Scenario.StartAsync(host);
        var content = Machine.Random(40 * 1024 * 1024);

        var uploads = 0;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.A.Handler.BeforeSend = async (request, ct) =>
        {
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/chunks", StringComparison.Ordinal)
                && Interlocked.Increment(ref uploads) == 3)
            {
                held.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
        };

        s.A.Write("big.bin", content);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(120));
        var sentBefore = s.A.Handler.Bytes(r => r.IsChunkUpload);
        Assert.Equal(0, await s.VersionOfAsync("big.bin"));

        await s.A.StopAsync();
        s.A.Handler.BeforeSend = null;
        await s.A.StartAsync();
        await s.A.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        await Waiting.UntilAsync(async () => await s.VersionOfAsync("big.bin") == 1, "the upload to commit after the restart", 180, s.A.Context);
        var node = (await s.FindAsync("big.bin"))!;

        // Chunks stored before the stop were not sent again, and the commit happened once.
        var sentAfter = s.A.Handler.Bytes(r => r.IsChunkUpload) - sentBefore;
        Assert.True(sentAfter < content.Length, $"resent {sentAfter:N0} of {content.Length:N0} bytes after the restart");
        Assert.Equal(1, s.VersionRows(node.Id.ToString()));
        Assert.Equal(content, await s.ServerContentAsync("big.bin"));
        await Waiting.UntilAsync(() => s.A.Status().QueueDepth == 0, "the queue to drain", context: s.A.Context);
        Assert.Equal(1, await s.VersionOfAsync("big.bin"));
        Assert.Equal(1, s.VersionRows(node.Id.ToString()));
    }

    [Fact]
    public async Task A_device_whose_cursor_was_pruned_re_lists_and_converges()
    {
        await using var s = await Scenario.StartAsync(host);
        for (var i = 0; i < 3; i++)
        {
            s.A.Write($"before/f{i}.txt", Machine.Random(300));
        }

        await Waiting.UntilAsync(async () => (await s.FilesUnderAsync()).Count == 3, "three files on the server", context: s.A.Context);
        await Waiting.UntilAsync(() => s.B.Status().FileStates.GetValueOrDefault("placeholder") == 3, "three placeholders on b", context: s.B.Context);

        await s.B.StopAsync();
        for (var i = 0; i < 3; i++)
        {
            s.A.Write($"while-away/g{i}.txt", Machine.Random(300));
        }

        await Waiting.UntilAsync(async () => (await s.FilesUnderAsync()).Count == 6, "six files on the server", context: s.A.Context);

        // Retention of zero days prunes everything already written, past b's cursor.
        var report = await host.Api.SweepAsync(o => o.ChangeRetentionDays = 0);
        Assert.True(report.ChangesPruned >= 6, $"pruned {report.ChangesPruned}");
        var mount = s.Mount.Id.Value;
        var pruned = host.Api.WithDb(db => db.Mounts.Single(m => m.Id == mount).PrunedThroughSeq);

        await s.B.StartAsync();
        await s.B.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        await Waiting.UntilAsync(
            () => s.B.Status().FileStates.GetValueOrDefault("placeholder") == 6,
            "b to converge on six placeholders",
            context: () => s.B.Context() + " " + string.Join(", ", s.B.Status().FileStates));
        Assert.True(s.B.Handler.Count(r => r.IsFeed && r.Status == 410) >= 1, "b was never told its cursor was too old");
        Assert.True(s.B.Status().Cursor >= pruned);
        Assert.True(s.B.Exists("while-away/g2.txt"));
        Assert.Equal(ErrorCodes.CursorTooOld, "cursor_too_old");
    }
}
