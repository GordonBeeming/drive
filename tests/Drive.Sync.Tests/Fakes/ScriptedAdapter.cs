using Drive.Contracts;
using Drive.Sync.Platform;

namespace Drive.Sync.Tests.Fakes;

/// <summary>
/// Wraps a real adapter and lets a test run something just before a chosen call: block it to stand in for the process
/// being killed at that step, or change the disk at exactly that moment.
/// </summary>
public sealed class ScriptedAdapter(IPlatformAdapter inner) : IPlatformAdapter
{
    /// <summary>Runs before every call with the method name and the path it is about.</summary>
    public Func<string, string, CancellationToken, Task>? Before { get; set; }

    public IPlatformAdapter Inner => inner;

    /// <summary>Called with every state the adapter reports, after the call.</summary>
    public Action<string, LocalState>? OnState { get; set; }

    /// <summary>Called with every root check's answer.</summary>
    public Action<LocalRootState>? OnRootCheck { get; set; }

    private Task BeforeAsync(string method, string path, CancellationToken ct) =>
        Before is { } before ? before(method, path, ct) : Task.CompletedTask;

    /// <summary>The engine's side of the seam, once started: a test can report events the way a watcher would.</summary>
    public ILocalEventSink? Sink { get; private set; }

    public Task StartAsync(ILocalEventSink sink, CancellationToken cancellationToken)
    {
        Sink = sink;
        return inner.StartAsync(sink, cancellationToken);
    }

    public async Task<LocalRootState> CheckRootAsync(CancellationToken cancellationToken)
    {
        var root = await inner.CheckRootAsync(cancellationToken);
        OnRootCheck?.Invoke(root);
        return root;
    }

    public Task EstablishRootAsync(CancellationToken cancellationToken) => inner.EstablishRootAsync(cancellationToken);

    public string NameKey(string name) => inner.NameKey(name);

    /// <summary>Replaces what the wrapped adapter declares about reporting access, for tests of an adapter that cannot.</summary>
    public bool? ReportsAccessOverride { get; set; }

    public bool ReportsAccess => ReportsAccessOverride ?? inner.ReportsAccess;

    public Task UpdatePlaceholderAsync(PlaceholderSpec spec, CancellationToken cancellationToken) =>
        inner.UpdatePlaceholderAsync(spec, cancellationToken);

    public async Task MaterializePlaceholderAsync(PlaceholderSpec spec, CancellationToken cancellationToken)
    {
        await BeforeAsync(nameof(MaterializePlaceholderAsync), spec.Path, cancellationToken);
        await inner.MaterializePlaceholderAsync(spec, cancellationToken);
    }

    public async Task HydrateAsync(string path, Stream content, long version, CancellationToken cancellationToken)
    {
        await BeforeAsync(nameof(HydrateAsync), path, cancellationToken);
        await inner.HydrateAsync(path, content, version, cancellationToken);
    }

    public async Task EvictAsync(PlaceholderSpec placeholder, CancellationToken cancellationToken)
    {
        await BeforeAsync(nameof(EvictAsync), placeholder.Path, cancellationToken);
        await inner.EvictAsync(placeholder, cancellationToken);
    }

    public async Task<bool> RemoveAsync(string path, CancellationToken cancellationToken)
    {
        await BeforeAsync(nameof(RemoveAsync), path, cancellationToken);
        return await inner.RemoveAsync(path, cancellationToken);
    }

    public async Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken)
    {
        await BeforeAsync(nameof(MoveAsync), fromPath, cancellationToken);
        await inner.MoveAsync(fromPath, toPath, cancellationToken);
    }

    public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken) => inner.OpenReadAsync(path, cancellationToken);

    public async Task<LocalState> GetStateAsync(string path, CancellationToken cancellationToken)
    {
        var state = await inner.GetStateAsync(path, cancellationToken);
        OnState?.Invoke(path, state);
        return state;
    }

    public IAsyncEnumerable<LocalEntry> EnumerateAsync(string folderPath, CancellationToken cancellationToken) =>
        inner.EnumerateAsync(folderPath, cancellationToken);

    public async Task MarkCleanAsync(string path, CancellationToken cancellationToken)
    {
        await BeforeAsync(nameof(MarkCleanAsync), path, cancellationToken);
        await inner.MarkCleanAsync(path, cancellationToken);
    }

    public async Task<bool> MarkCleanAsync(string path, ContentHash committedHash, string? observedGeneration, CancellationToken cancellationToken)
    {
        await BeforeAsync(nameof(MarkCleanAsync), path, cancellationToken);
        return await inner.MarkCleanAsync(path, committedHash, observedGeneration, cancellationToken);
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

/// <summary>Builds folder adapters wrapped in <see cref="ScriptedAdapter"/>, keeping the latest one for the test.</summary>
public sealed class ScriptedAdapterFactory(IPlatformAdapterFactory inner) : IPlatformAdapterFactory
{
    public Func<string, string, CancellationToken, Task>? Before { get; set; }

    public ScriptedAdapter? Latest { get; private set; }

    public IPlatformAdapter Create(PlatformAdapterContext context)
    {
        var adapter = new ScriptedAdapter(inner.Create(context)) { Before = (m, p, ct) => Before is { } b ? b(m, p, ct) : Task.CompletedTask };
        Latest = adapter;
        return adapter;
    }
}
