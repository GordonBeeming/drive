using System.CommandLine;
using System.Globalization;
using Drive.Cli.Output;
using Drive.Cli.Paths;
using Drive.Contracts;
using Drive.Contracts.Client;
using Drive.Contracts.Errors;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.Sync.Chunking;
using Drive.Sync.Engine;

namespace Drive.Cli.Commands;

/// <summary>What <c>drive put</c> did.</summary>
/// <param name="Path">Where the file went, as <c>mount:/path</c>.</param>
/// <param name="Size">The file's size in bytes.</param>
/// <param name="BytesSent">Chunk bytes that actually crossed the wire; 0 when the server already had them all.</param>
/// <param name="Version">The version number the file has now.</param>
/// <param name="ChunksSent">Chunks uploaded.</param>
/// <param name="ChunksTotal">Chunks in the file.</param>
internal sealed record PutResult(string Path, long Size, long BytesSent, long Version, int ChunksSent, int ChunksTotal);

/// <summary><c>put</c> and <c>cat</c>: move one file's bytes to or from the API without a local mount.</summary>
internal static class TransferCommands
{
    public static IEnumerable<Command> Create(CliContext context)
    {
        yield return CreatePut(context);
        yield return CreateCat(context);
    }

    private static Command CreatePut(CliContext context)
    {
        var local = new Argument<string>("local-file") { Description = "The file on this machine." };
        var target = new Argument<string>("target") { Description = "<mount>:/path to write. Replaces the file when it exists." };
        var json = CommandHelpers.JsonOption();
        var put = new Command("put", "Upload a file. Only the chunks the server does not already have are sent.") { local, target, json };
        put.SetHandler(context, (parse, ct) => PutAsync(context, parse.GetRequiredValue(local), parse.GetRequiredValue(target), parse.GetValue(json), ct));
        return put;
    }

    private static Command CreateCat(CliContext context)
    {
        var source = new Argument<string>("path") { Description = "<mount>:/path of the file to read." };
        var output = new Option<string?>("-o", "--output") { Description = "Write to this file instead of standard output." };
        var cat = new Command("cat", "Download a file and write it to standard output, or to a file with -o. Every chunk and the whole file are verified.") { source, output };
        cat.SetHandler(context, (parse, ct) => CatAsync(context, parse.GetRequiredValue(source), parse.GetValue(output), ct));
        return cat;
    }

    private const int CatParallelism = 4;

    internal static async Task<int> CatAsync(CliContext context, string sourceText, string? output, CancellationToken cancellationToken)
    {
        var source = MountPath.Parse(sourceText, requirePath: true);
        using var session = ApiSession.Open(context);
        var api = session.Api;
        var mount = await MountResolver.ResolveAsync(api, source.Mount, cancellationToken).ConfigureAwait(false);
        var node = await new PathResolver(api).ResolveAsync(mount, source, cancellationToken).ConfigureAwait(false);
        if (node.Kind == NodeKind.Folder)
        {
            throw new CommandFailedException($"{source} is a folder.");
        }

        var version = node.Version ?? throw new CommandFailedException($"{source} has no content yet.");
        var list = await api.GetVersionChunksAsync(version.Id, cancellationToken).ConfigureAwait(false);

        // Assemble next to the destination so the final move is a rename, or in a private directory for stdout.
        var directory = output is null ? PrivateTempDirectory(context) : Path.GetDirectoryName(Path.GetFullPath(output))!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".drive-cat-{Guid.NewGuid():N}.tmp");
        try
        {
            try
            {
                await new ChunkDownloader(api, CatParallelism).DownloadAsync(mount.Id, list, temp, null, cancellationToken).ConfigureAwait(false);
            }
            catch (ContentVerificationException ex)
            {
                throw new CommandFailedException($"The downloaded content of {source} failed verification: {ex.Message}", ex);
            }

            if (output is not null)
            {
                File.Move(temp, Path.GetFullPath(output), overwrite: true);
                context.Console.Error.WriteLine($"Wrote {Formatting.Size(list.Size)} to {output}.");
            }
            else
            {
                await using var read = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var stdout = context.Console.OpenStandardOutput();
                await read.CopyToAsync(stdout, cancellationToken).ConfigureAwait(false);
                await stdout.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            File.Delete(temp);
        }

        return ExitCodes.Success;
    }

    private static string PrivateTempDirectory(CliContext context)
    {
        var directory = Path.Combine(context.Paths.StateDirectory, "tmp");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return directory;
    }

    internal static async Task<int> PutAsync(CliContext context, string localFile, string targetText, bool json, CancellationToken cancellationToken)
    {
        var target = MountPath.Parse(targetText, requirePath: true);
        var fullLocal = Path.GetFullPath(localFile);
        if (!File.Exists(fullLocal))
        {
            throw new CommandFailedException($"'{localFile}' is not a file.");
        }

        using var session = ApiSession.Open(context);
        var api = session.Api;
        var mount = await MountResolver.ResolveAsync(api, target.Mount, cancellationToken).ConfigureAwait(false);
        var resolver = new PathResolver(api);

        FileChunks file;
        using (var read = new FileStream(fullLocal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            try
            {
                file = await new FastCdcChunker().ChunkAsync(read, cancellationToken).ConfigureAwait(false);
            }
            catch (FileTooLargeException ex)
            {
                throw new CommandFailedException(ex.Message, ex);
            }
        }

        var existing = await resolver.TryResolveAsync(mount, target, cancellationToken).ConfigureAwait(false);
        if (existing is { Kind: NodeKind.Folder })
        {
            throw new CommandFailedException($"{target} is a folder.");
        }

        if (existing?.Version is { } current && current.Hash == file.Hash)
        {
            Report(context, json, new PutResult(target.ToString(), file.Size, 0, current.Number, 0, file.Chunks.Count), unchanged: true);
            return ExitCodes.Success;
        }

        var node = existing;
        if (node is null)
        {
            var (parent, name) = await resolver.ResolveParentAsync(mount, target, cancellationToken).ConfigureAwait(false);
            node = await api.CreateNodeAsync(mount.Id, new CreateNodeRequest(NodeId.New(), parent.Id, name, NodeKind.File), cancellationToken)
                .ConfigureAwait(false);
        }

        var result = await UploadAsync(api, node.Id, fullLocal, file, target.ToString(), cancellationToken).ConfigureAwait(false);
        Report(context, json, result, unchanged: false);
        return ExitCodes.Success;
    }

    /// <summary>
    /// Take the lease, declare the intent, send the chunks the server lacks and commit. The lease is released
    /// whatever happens, and an upload that fails after the intent is aborted so the file is not left pending.
    /// </summary>
    private static async Task<PutResult> UploadAsync(
        IDriveApi api,
        NodeId node,
        string localFile,
        FileChunks file,
        string display,
        CancellationToken cancellationToken)
    {
        var lease = await api.RequestLeaseAsync(node, cancellationToken).ConfigureAwait(false);
        UploadSessionId? session = null;
        try
        {
            var refs = file.Chunks.Select(c => new ChunkRef(c.Hash, c.Length)).ToList();
            var intent = await api.DeclareIntentAsync(
                node,
                new DeclareIntentRequest(UploadSessionId.New(), lease.Version?.Number ?? 0, file.Hash, file.Size, refs),
                cancellationToken).ConfigureAwait(false);
            session = intent.UploadSessionId;

            var (sentBytes, sentChunks) = await SendMissingAsync(api, session.Value, localFile, file, intent.MissingChunks, cancellationToken)
                .ConfigureAwait(false);
            var commit = await api.CommitUploadAsync(session.Value, cancellationToken).ConfigureAwait(false);
            session = null;
            return new PutResult(display, file.Size, sentBytes, commit.Version.Number, sentChunks, file.Chunks.Count);
        }
        catch
        {
            if (session is { } open)
            {
                await TryAbortAsync(api, open).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            await TryReleaseAsync(api, node).ConfigureAwait(false);
        }
    }

    private static async Task<(long Bytes, int Chunks)> SendMissingAsync(
        IDriveApi api,
        UploadSessionId session,
        string localFile,
        FileChunks file,
        IReadOnlyList<ContentHash> missing,
        CancellationToken cancellationToken)
    {
        if (missing.Count == 0)
        {
            return (0, 0);
        }

        var wanted = new HashSet<ContentHash>(missing);
        using var handle = File.OpenHandle(localFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);

        var writer = new ChunkPackWriter();
        long bytes = 0;
        var chunks = 0;

        async Task FlushAsync()
        {
            if (writer.Count == 0)
            {
                return;
            }

            await using var pack = new MemoryStream(await writer.ToArrayAsync(cancellationToken).ConfigureAwait(false));
            await api.UploadChunksAsync(session, pack, cancellationToken).ConfigureAwait(false);
            writer = new ChunkPackWriter();
        }

        foreach (var chunk in file.Chunks)
        {
            // Sending a chunk twice in one file is pointless: the first copy covers every later position.
            if (!wanted.Remove(chunk.Hash))
            {
                continue;
            }

            var payload = new byte[chunk.Length];
            var read = await RandomAccess.ReadAsync(handle, payload, chunk.Offset, cancellationToken).ConfigureAwait(false);
            if (read != payload.Length || ContentHash.Compute(payload) != chunk.Hash)
            {
                throw new CommandFailedException($"'{localFile}' changed while it was being uploaded. Run the command again.");
            }

            if (!writer.TryAdd(chunk.Hash, payload))
            {
                await FlushAsync().ConfigureAwait(false);
                writer.TryAdd(chunk.Hash, payload);
            }

            bytes += payload.Length;
            chunks++;
        }

        await FlushAsync().ConfigureAwait(false);
        return (bytes, chunks);
    }

    private static async Task TryAbortAsync(IDriveApi api, UploadSessionId session)
    {
        try
        {
            await api.AbortUploadAsync(session, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DriveApiException or Drive.Client.DriveConnectionException)
        {
            // The intent expires on its own after a day; the upload's own error is the one to report.
        }
    }

    private static async Task TryReleaseAsync(IDriveApi api, NodeId node)
    {
        try
        {
            await api.ReleaseLeaseAsync(node, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DriveApiException or Drive.Client.DriveConnectionException)
        {
            // The lease lapses on its own, and the upload's outcome matters more than its cleanup.
        }
    }

    private static void Report(CliContext context, bool json, PutResult result, bool unchanged)
    {
        if (json)
        {
            CommandHelpers.WriteJson(context, result, CliJsonContext.Default.PutResult);
            return;
        }

        if (unchanged)
        {
            context.Console.Out.WriteLine($"{result.Path} already has this content (version {result.Version}); nothing sent.");
            return;
        }

        var percent = result.Size == 0 ? 0 : result.BytesSent * 100.0 / result.Size;
        context.Console.Out.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Uploaded {result.Path} (version {result.Version}): sent {Formatting.Size(result.BytesSent)} of {Formatting.Size(result.Size)} ({percent:0.#}%), {result.ChunksSent} of {result.ChunksTotal} chunks."));
    }
}
