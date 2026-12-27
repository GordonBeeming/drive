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

    public bool AccessProbeUnavailable { get; set; }

    public bool? MaintenanceAccessTimes => AccessProbeUnavailable ? null : ReportsAccessOverride ?? inner.MaintenanceAccessTimes;

    public Action<string>? OnMaintenanceInspection { get; set; }

    public bool? CanInspectMaintenanceEntry(string fullPath)
    {
        OnMaintenanceInspection?.Invoke(fullPath);
        return inner.CanInspectMaintenanceEntry(fullPath);
    }

    public Task<LocalState> GetMaintenanceFileStateAsync(string path, CancellationToken cancellationToken) =>
        inner.GetMaintenanceFileStateAsync(path, cancellationToken);

    /// <inheritdoc />
    public string? IgnoredCleanupRoot => inner.IgnoredCleanupRoot;

    public async Task UpdatePlaceholderAsync(PlaceholderSpec spec, CancellationToken cancellationToken)
    {
        await BeforeAsync(nameof(UpdatePlaceholderAsync), spec.Path, cancellationToken);
        await inner.UpdatePlaceholderAsync(spec, cancellationToken);
    }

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

    public async Task EvictForMaintenanceAsync(PlaceholderSpec placeholder, (string Path, long Device, long Inode)? rootIdentity, CancellationToken ct)
    {
        await BeforeAsync(nameof(EvictAsync), placeholder.Path, ct);
        await inner.EvictForMaintenanceAsync(placeholder, rootIdentity, ct);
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

    /// <summary>Called with the path when a stream the engine opened for reading is closed: the moment it has read the file.</summary>
    public Action<string>? AfterRead { get; set; }

    public async Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken)
    {
        await BeforeAsync(nameof(OpenReadAsync), path, cancellationToken);
        var stream = await inner.OpenReadAsync(path, cancellationToken);
        return AfterRead is { } after ? new NotifyingStream(stream, () => after(path)) : stream;
    }

    /// <summary>A read-only pass-through that reports when it is closed.</summary>
    private sealed class NotifyingStream(Stream inner, Action closed) : Stream
    {
        private int _done;

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                if (Interlocked.Exchange(ref _done, 1) == 0)
                {
                    closed();
                }
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                closed();
            }

            await base.DisposeAsync();
        }
    }

    public async Task<LocalState> GetStateAsync(string path, CancellationToken cancellationToken)
    {
        await BeforeAsync(nameof(GetStateAsync), path, cancellationToken);
        var state = await inner.GetStateAsync(path, cancellationToken);
        OnState?.Invoke(path, state);
        return state;
    }

    public Func<NodeId, string?>? PathForNode { get; set; }

    public string? GetPathForNode(NodeId nodeId) => PathForNode?.Invoke(nodeId) ?? inner.GetPathForNode(nodeId);

    public void RecordNodeId(string path, NodeId nodeId) => inner.RecordNodeId(path, nodeId);

    public async IAsyncEnumerable<LocalEntry> EnumerateAsync(
        string folderPath, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await BeforeAsync(nameof(EnumerateAsync), folderPath, cancellationToken);
        await foreach (var entry in inner.EnumerateAsync(folderPath, cancellationToken))
        {
            yield return entry;
        }
    }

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
