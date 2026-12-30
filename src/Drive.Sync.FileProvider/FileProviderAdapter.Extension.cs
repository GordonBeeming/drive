using System.Net.Sockets;
using Drive.Contracts;
using Drive.Sync.Engine;
using Drive.Sync.FileProvider.Catalog;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Platform;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.FileProvider;

/// <summary>An edit based on a version of the file that is no longer the file's.</summary>
internal sealed class StaleEditException(string path, string based, string current)
    : Exception($"'{path}' changed to {current} while an edit based on {based} was on its way.");

// The extension side: requests the Swift shim sends, answered from the catalog and turned into engine events.
public sealed partial class FileProviderAdapter
{
    private const int ReopenAttempts = 5;
    private const int OpenRetries = 40;
    private static readonly TimeSpan OpenRetryDelay = TimeSpan.FromMilliseconds(250);
    private const int DefaultListLimit = 500;
    private const int MaxListLimit = 1000;

    /// <inheritdoc />
    Task<ExtensionReply> IDomainRequestHandler.HandleAsync(WireRequest request, PayloadStream payload, CancellationToken cancellationToken) =>
        HandleAsync(request, payload, cancellationToken);

    internal async Task<ExtensionReply> HandleAsync(WireRequest request, Stream payload, CancellationToken ct)
    {
        if (!TryEnter())
        {
            return Fail(request, WireErrorCodes.Unavailable, "The mount is stopping.");
        }

        try
        {
            var reply = await HandleCoreAsync(request, payload, ct).ConfigureAwait(false);

            // The request is over when its reply has been written (streaming a file reads the staged copy until then) and the
            // server is done with it, not when the handler returns.
            return new ExtensionReply
            {
                Header = reply.Header,
                WritePayload = reply.WritePayload,
                Delivered = reply.Delivered,
                Finished = () =>
                {
                    try
                    {
                        reply.Finished?.Invoke();
                    }
                    finally
                    {
                        Exit();
                    }
                },
            };
        }
        catch
        {
            Exit();
            throw;
        }
    }

    private async Task<ExtensionReply> HandleCoreAsync(WireRequest request, Stream payload, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);

        // The system hands names out decomposed; every name is folded to the composed form here, where it enters, so the
        // catalog, the engine and the server see one spelling (create, rename, recreate-from-edit all read this field).
        if (request.Name is { } incoming)
        {
            request.Name = NameForms.Composed(incoming);
        }

        var tracksWrite = request.Op is WireOps.Create or WireOps.Modify;
        var key = new ExtensionWriteKey(request.Op, request.Item, request.Parent, request.Name,
            request.Fields?.Contains(WireFields.Contents, StringComparer.Ordinal) == true);
        var failure = tracksWrite ? GetExtensionDiskFailure(key) : null;
        try
        {
            var reply = request.Op switch
            {
                WireOps.Hello => ExtensionReply.Of(new WireReply { Id = request.Id, Anchor = CurrentAnchor() }),
                WireOps.Stat => Stat(request),
                WireOps.List => List(request),
                WireOps.Fetch => await FetchAsync(request, linked.Token).ConfigureAwait(false),
                WireOps.Create => await CreateAsync(request, payload, linked.Token).ConfigureAwait(false),
                WireOps.Modify => await ModifyAsync(request, payload, linked.Token).ConfigureAwait(false),
                WireOps.Delete => await DeleteAsync(request, linked.Token).ConfigureAwait(false),
                WireOps.Changes => Changes(request),
                _ => Fail(request, WireErrorCodes.Invalid, $"Unknown operation '{request.Op}'."),
            };
            if (failure is not null && reply.Header.Error?.Code != WireErrorCodes.Unavailable)
            {
                FinishExtensionDiskFailure(key, failure);
            }

            return reply;
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            return Fail(request, WireErrorCodes.Unavailable, "The mount is stopping.");
        }
        catch (Exception ex) when (tracksWrite && DiskPressure.IsFull(ex))
        {
            // macOS owns the request and its payload. Wake it once the catalog can write again.
            return new ExtensionReply
            {
                Header = WireReply.Failure(request.Id, WireErrorCodes.Unavailable, "The local disk is full."),
                Finished = () => NoteExtensionDiskFailure(key, ex),
            };
        }
        catch (StaleEditException ex)
        {
            if (failure is not null)
            {
                FinishExtensionDiskFailure(key, failure);
            }

            return Fail(request, WireErrorCodes.VersionConflict, ex.Message);
        }
    }

    private static ExtensionReply Fail(WireRequest request, string code, string message) =>
        ExtensionReply.Of(WireReply.Failure(request.Id, code, message));

    private static string ItemId(string? wire) => string.IsNullOrEmpty(wire) || wire == WireIds.Root ? ItemCatalog.RootId : wire;

    private WireItem ToWire(ItemRow row) => new()
    {
        Id = row.Id,
        Parent = row.Parent,
        Name = row.Name,
        Kind = row.IsDirectory ? WireKinds.Dir : WireKinds.File,
        Size = row.IsDirectory ? 0 : (ulong)Math.Max(0, row.Size),
        Mtime = row.Mtime,
        ContentVersion = row.ContentVersion,
        MetaVersion = MetadataVersion(row) + (row.KeepDownloaded ? ".keep" : string.Empty),
        KeepDownloaded = !row.IsDirectory && row.KeepDownloaded ? true : null,
        Uploaded = IsUploaded(row) ? null : false,
    };

    /// <summary>
    /// A file is not uploaded while it holds a save the engine has not committed, or while the system made it here and the
    /// engine does not know it yet. Folders hold nothing of their own.
    /// </summary>
    private static bool IsUploaded(ItemRow row) =>
        row.IsDirectory
        || (row.StagedKind != StagedKind.Pending
            && !IsUnconfirmed(row)
            && (row.CurrentHash is null || string.Equals(row.CurrentHash, row.CleanHash, StringComparison.Ordinal)));

    // ---- anchors ----

    private string CurrentAnchor() => _catalog.Epoch + "." + _catalog.CurrentSeq.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private bool TryParseAnchor(string anchor, out long seq)
    {
        seq = 0;
        var dot = anchor.IndexOf('.', StringComparison.Ordinal);
        return dot > 0
            && string.Equals(anchor[..dot], _catalog.Epoch, StringComparison.Ordinal)
            && long.TryParse(anchor[(dot + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out seq);
    }

    // ---- reads ----

    private ExtensionReply Stat(WireRequest request)
    {
        var row = _catalog.Get(ItemId(request.Item));
        return row is null
            ? Fail(request, WireErrorCodes.NotFound, "No such item.")
            : ExtensionReply.Of(new WireReply { Id = request.Id, Item = ToWire(row) });
    }

    private ExtensionReply List(WireRequest request)
    {
        if (request.Parent == WireIds.WorkingSet)
        {
            // The working set must hold every item the system keeps track of, and the system keeps track of any item it
            // has been told about, so it is all of them. Paged by identifier.
            var limitAll = Math.Clamp(request.Limit ?? DefaultListLimit, 1, MaxListLimit);
            var everything = _catalog.AllItems(request.Cursor, limitAll + 1);
            var moreAll = everything.Count > limitAll;
            var pageAll = moreAll ? everything.Take(limitAll).ToList() : [.. everything];
            return ExtensionReply.Of(new WireReply
            {
                Id = request.Id,
                Items = [.. pageAll.Select(ToWire)],
                Cursor = moreAll ? pageAll[^1].Id : null,
            });
        }

        var parent = _catalog.Get(ItemId(request.Parent));
        if (parent is not { IsDirectory: true })
        {
            return Fail(request, WireErrorCodes.NotFound, "No such folder.");
        }

        var limit = Math.Clamp(request.Limit ?? DefaultListLimit, 1, MaxListLimit);
        var rows = _catalog.Children(parent.Id, request.Cursor, limit + 1);
        var more = rows.Count > limit;
        var page = more ? rows.Take(limit).ToList() : [.. rows];
        return ExtensionReply.Of(new WireReply
        {
            Id = request.Id,
            Items = [.. page.Select(ToWire)],
            Cursor = more ? page[^1].Name : null,
        });
    }

    private ExtensionReply Changes(WireRequest request)
    {
        if (string.IsNullOrEmpty(request.Since))
        {
            return ExtensionReply.Of(new WireReply { Id = request.Id, Anchor = CurrentAnchor() });
        }

        if (!TryParseAnchor(request.Since, out var since) || since < _catalog.Floor || since > _catalog.CurrentSeq)
        {
            return Fail(request, WireErrorCodes.Invalid, "The anchor is not known.");
        }

        var batch = _catalog.ChangesSince(since, _options.ChangesPageSize, request.WorkingSet == true);
        if (request.WorkingSet == true && !_policyReplies.IsEmpty)
        {
            foreach (var item in batch.Updated)
            {
                if (!item.KeepDownloaded && _policyReplies.TryGetValue(item.ChangeSeq, out var served))
                {
                    served.TrySetResult();
                }
            }
        }

        return ExtensionReply.Of(new WireReply
        {
            Id = request.Id,
            Items = [.. batch.Updated.Select(ToWire)],
            Deleted = [.. batch.Deleted],
            Anchor = _catalog.Epoch + "." + batch.LastSeq.ToString(System.Globalization.CultureInfo.InvariantCulture),
            More = batch.More,
        });
    }

    // ---- fetch ----

    private async Task<ExtensionReply> FetchAsync(WireRequest request, CancellationToken ct)
    {
        var id = ItemId(request.Item);
        var row = _catalog.Get(id);
        if (row is not { IsDirectory: false })
        {
            return Fail(request, WireErrorCodes.NotFound, "No such file.");
        }

        var path = _catalog.PathOf(id);
        if (path is null)
        {
            return Fail(request, WireErrorCodes.NotFound, "No such file.");
        }

        lock (_fetching)
        {
            _fetching[id] = _fetching.GetValueOrDefault(id) + 1;
        }

        try
        {
            var sink = await _sinkReady.Task.WaitAsync(ct).ConfigureAwait(false);
            FileStream? pinned = null;

            // The engine drops a download that lost a race with a newer version or a lease change, and answers the open
            // without content; the node is a placeholder again, so asking again downloads it properly.
            for (var attempt = 0; attempt <= ReopenAttempts; attempt++)
            {
                await ReportOpenAsync(sink, path, ct).ConfigureAwait(false);
                row = _catalog.Get(id);
                if (row is not { IsDirectory: false })
                {
                    return Fail(request, WireErrorCodes.NotFound, "The file was removed while it downloaded.");
                }

                // The staged file is opened here and held until the reply is written, so nothing that happens to the row in
                // the meantime (a sweep, a newer generation) takes the bytes from under it.
                pinned = OpenPinned(row);
                if (pinned is not null)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)), _time, ct).ConfigureAwait(false);
            }

            if (pinned is null || row is null)
            {
                _log.LogDebug("No content to serve for {Path} after the engine was asked {Attempts} times.", path, ReopenAttempts + 1);
                return Fail(request, WireErrorCodes.Unavailable, "The file's content is not available on this device.");
            }

            var reply = new WireReply { Id = request.Id, Item = ToWire(row), Payload = (ulong)pinned.Length };
            var held = pinned;
            return new ExtensionReply
            {
                Header = reply,
                WritePayload = (stream, token) => WireFraming.CopyPayloadAsync(held, stream, reply.Payload, token),
                Delivered = () => MarkDelivered(id),
                Finished = held.Dispose,
            };
        }
        catch (PendingUploadException ex)
        {
            return Fail(request, WireErrorCodes.PendingUpload, ex.Message);
        }
        catch (Engine.SyncRequestException ex) when (ex.Code == Control.ControlErrors.NotLocal)
        {
            return Fail(request, WireErrorCodes.Unavailable, "The file could not be downloaded right now.");
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or TimeoutException or IOException)
        {
            _log.LogWarning(ex, "Could not get the content of {Path}.", path);
            return Fail(request, WireErrorCodes.Unavailable, "The file could not be downloaded right now.");
        }
        finally
        {
            lock (_fetching)
            {
                var left = _fetching.GetValueOrDefault(id) - 1;
                if (left <= 0)
                {
                    _fetching.Remove(id);
                }
                else
                {
                    _fetching[id] = left;
                }
            }
        }
    }

    /// <summary>
    /// Tells the engine a placeholder was opened. The engine shows a placeholder to this adapter a moment before it stores
    /// the node, so for a short time an open can name a file the engine does not know yet; that is waited out instead of
    /// being answered with an error the system would hold against the item.
    /// </summary>
    private async Task ReportOpenAsync(ILocalEventSink sink, string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await sink.ReportAsync(new LocalEvent(LocalEventKind.OpenedCold, path), ct).ConfigureAwait(false);
                return;
            }
            catch (Engine.SyncRequestException ex) when (ex.Code == Control.ControlErrors.PathNotFound && attempt < OpenRetries)
            {
                await Task.Delay(OpenRetryDelay, _time, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Opens the staged content of a file for reading, or null when there is none (it may have just been removed).</summary>
    private FileStream? OpenPinned(ItemRow row)
    {
        if (StagedSourceOf(row) is not { } source)
        {
            return null;
        }

        try
        {
            return new FileStream(source.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The staged bytes of a file, whichever way they got staged. Null when there are none.</summary>
    private Source? StagedSourceOf(ItemRow row)
    {
        if (row.StagedPath is not { } staged || !StagedIsLive(row))
        {
            return null;
        }

        var file = new FileInfo(staged);
        return file.Exists ? new Source(staged, file.Length, (file.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks) : null;
    }

    /// <summary>
    /// The system has the bytes. A hydrated copy stays for a short grace period (the system may retry a transfer it
    /// did not finish placing) and is then swept; a pending copy stays until the engine has uploaded it.
    /// </summary>
    private void MarkDelivered(string id)
    {
        _catalog.Update(id, r => r.StagedKind == StagedKind.Hydrated
            ? r with { StagedUntilMs = Math.Min(r.StagedUntilMs, NowMs + (long)_options.DeliveredGrace.TotalMilliseconds) }
            : r);
        if (_catalog.PathOf(id) is { } path)
        {
            TrackSoon(path);
        }
    }

    // ---- writes ----

    private async Task<ExtensionReply> CreateAsync(WireRequest request, Stream payload, CancellationToken ct)
    {
        var parent = _catalog.Get(ItemId(request.Parent));
        if (parent is not { IsDirectory: true } || string.IsNullOrEmpty(request.Name))
        {
            return Fail(request, WireErrorCodes.NotFound, "No such parent folder.");
        }

        var isDirectory = request.Kind == WireKinds.Dir;
        var existing = _catalog.FindChild(parent.Id, request.Name);
        if (existing is not null && IsUnconfirmed(existing) && existing.IsDirectory == isDirectory)
        {
            return await AdoptAsync(request, existing, payload, ct).ConfigureAwait(false);
        }

        if (existing is not null)
        {
            // The system replays creates after an interrupted upload or a domain reset. The item is already here, and
            // its content is not overwritten: the system compares versions and follows up with a modify if it differs.
            return request.MayExist == true && existing.IsDirectory == isDirectory
                ? ExtensionReply.Of(new WireReply { Id = request.Id, Item = ToWire(existing) })
                : Fail(request, WireErrorCodes.Exists, "An item with that name already exists.");
        }

        var parentPath = _catalog.PathOf(parent.Id) ?? string.Empty;
        var path = parentPath.Length == 0 ? request.Name : parentPath + "/" + request.Name;
        var id = NewProvisionalId();
        var mtime = request.Mtime ?? NowMs / 1000.0;
        ItemRow row;
        string? staged = null;
        var saved = false;
        try
        {
            if (isDirectory)
            {
                var seq = _catalog.NextSeq();
                row = new ItemRow
                {
                    Id = id, Parent = parent.Id, Name = request.Name, IsDirectory = true, ContentVersion = "s0",
                    MetaVersion = seq, Mtime = mtime, ChangeSeq = seq,
                };
            }
            else
            {
                if (request.HasContents == false)
                {
                    // The system had no content for a file this daemon does not know; making one from nothing would upload an
                    // empty file in place of the user's.
                    return Fail(request, WireErrorCodes.Invalid, "A new file was created without content.");
                }

                staged = Path.Combine(_stagingDirectory, id + ".p");
                var (hash, length) = await StageAsync(payload, staged, ct).ConfigureAwait(false);
                var info = new FileInfo(staged);
                var seq = _catalog.NextSeq();
                row = new ItemRow
                {
                    Id = id,
                    Parent = parent.Id,
                    Name = request.Name,
                    IsDirectory = false,
                    Size = length,
                    ContentVersion = ContentVersionOfHash(hash),
                    MetaVersion = seq,
                    Mtime = mtime,
                    CurrentHash = hash,
                    HashedSize = length,
                    HashedTicks = (info.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks,
                    StagedPath = staged,
                    KeepDownloaded = true,
                    StagedKind = StagedKind.Pending,
                    ChangeSeq = seq,
                };
            }

            try
            {
                _catalog.Save(row);
                saved = true;
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (ItemCatalog.IsDuplicateName(ex))
            {
                // The poll may have claimed this name while the extension was staging its bytes.
                var occupant = _catalog.FindChild(parent.Id, request.Name);
                if (occupant is not null && IsUnconfirmed(occupant) && occupant.IsDirectory == isDirectory)
                {
                    if (staged is null)
                    {
                        return await AdoptAsync(request, occupant, Stream.Null, ct).ConfigureAwait(false);
                    }

                    await using var again = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous);
                    return await AdoptAsync(request, occupant, again, ct).ConfigureAwait(false);
                }

                return Fail(request, WireErrorCodes.Exists, "An item with that name already exists.");
            }
        }
        finally
        {
            if (!saved && staged is not null)
            {
                TryDelete(staged);
            }
        }

        if (!isDirectory)
        {
            TrackSoon(path);
        }

        await ReportAsync(new LocalEvent(LocalEventKind.Created, path), ct).ConfigureAwait(false);
        return ExtensionReply.Of(new WireReply { Id = request.Id, Item = ToWire(row) });
    }

    /// <summary>
    /// The system reports an item the daemon found in the folder first. It is the same item: it keeps its identifier,
    /// the system's copy of the content replaces the daemon's when they differ, and nothing is created twice.
    /// </summary>
    private async Task<ExtensionReply> AdoptAsync(WireRequest request, ItemRow found, Stream payload, CancellationToken ct)
    {
        var path = _catalog.PathOf(found.Id) ?? string.Empty;
        var row = _catalog.Update(found.Id, r => r with { ChangeSeq = 1 }) ?? found;

        // A report without content keeps what the daemon found: replacing it with the empty payload would install zero
        // bytes as the newest save while the real ones sit in the folder.
        if (!row.IsDirectory && request.HasContents != false)
        {
            row = await ReplaceContentsAsync(row, path, payload, request.Mtime, null, ct).ConfigureAwait(false);
        }

        _log.LogDebug("The system reported {Path}, which the daemon had already found.", path);
        return ExtensionReply.Of(new WireReply { Id = request.Id, Item = ToWire(row) });
    }

    private async Task<ExtensionReply> ModifyAsync(WireRequest request, Stream payload, CancellationToken ct)
    {
        var id = ItemId(request.Item);
        var row = _catalog.Get(id);
        if (row is null && id != ItemCatalog.RootId && request.Fields?.Contains(WireFields.Contents, StringComparer.Ordinal) == true
            && !string.IsNullOrEmpty(request.Name) && IsSafeItemId(id))
        {
            return await RecreateFromEditAsync(request, id, payload, ct).ConfigureAwait(false);
        }

        if (row is null || id == ItemCatalog.RootId)
        {
            return Fail(request, WireErrorCodes.NotFound, "No such item.");
        }

        var fields = request.Fields ?? [];
        var oldPath = _catalog.PathOf(id) ?? string.Empty;

        // A request that changes the content and the name is checked as a whole before any of it is applied: a stale
        // content delivery refuses the request, and a refused rename leaves the content where it was.
        PreparedContents? prepared = null;
        if (fields.Contains(WireFields.Contents, StringComparer.Ordinal) && !row.IsDirectory)
        {
            prepared = await PrepareContentsAsync(row, oldPath, payload, request.ContentMtime, request.BaseContentVersion, ct).ConfigureAwait(false);
        }

        try
        {
            if (fields.Contains(WireFields.Name, StringComparer.Ordinal) || fields.Contains(WireFields.Parent, StringComparer.Ordinal))
            {
                var newParentId = fields.Contains(WireFields.Parent, StringComparer.Ordinal) ? ItemId(request.Parent) : row.Parent;
                var newName = fields.Contains(WireFields.Name, StringComparer.Ordinal) ? request.Name ?? row.Name : row.Name;
                var moved = Rename(row, newParentId, newName, out var failure);
                if (failure is not null)
                {
                    DiscardPrepared(prepared);
                    return Fail(request, failure.Value.Code, failure.Value.Message);
                }

                row = moved;
                var newPath = _catalog.PathOf(id) ?? string.Empty;
                if (!string.Equals(oldPath, newPath, StringComparison.Ordinal))
                {
                    await ReportAsync(new LocalEvent(LocalEventKind.Renamed, newPath, oldPath), ct).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            DiscardPrepared(prepared);
            throw;
        }

        var path = _catalog.PathOf(id) ?? oldPath;
        if (prepared is not null)
        {
            row = await InstallContentsAsync(row, path, prepared, ct).ConfigureAwait(false);
            TrackSoon(path);
        }

        if (fields.Contains(WireFields.Mtime, StringComparer.Ordinal) && request.Mtime is { } mtime)
        {
            row = _catalog.Update(id, r => r with { Mtime = mtime }) ?? row;
        }

        if (fields.Contains(WireFields.LastUsed, StringComparer.Ordinal) && !row.IsDirectory)
        {
            // The system saying the user used the file (not a read by a program, which it does not report): a file in use
            // is not one to evict as cold.
            await ReportAsync(new LocalEvent(LocalEventKind.Accessed, path), ct).ConfigureAwait(false);
        }

        return ExtensionReply.Of(new WireReply { Id = request.Id, Item = ToWire(row) });
    }

    /// <summary>
    /// The system delivers a save for an item this device no longer has (another device deleted the file). Answering "no
    /// such item" makes the system delete its copy, and the bytes in this request are not among the changes it protects.
    /// The item comes back under the same identifier as a new file made from the delivered content, which is uploaded as
    /// one: the edit is kept and the deletion is not undone for the rest of the file's history.
    /// </summary>
    private async Task<ExtensionReply> RecreateFromEditAsync(WireRequest request, string id, Stream payload, CancellationToken ct)
    {
        var parent = _catalog.Get(ItemId(request.Parent)) is { IsDirectory: true } named ? named : _catalog.Get(ItemCatalog.RootId);
        if (parent is null)
        {
            return Fail(request, WireErrorCodes.Unavailable, "The catalog has no root.");
        }

        var name = request.Name ?? string.Empty;
        for (var attempt = 1; _catalog.FindChild(parent.Id, name) is not null; attempt++)
        {
            name = RecoveredName(request.Name ?? string.Empty, attempt);
        }

        // Retried deliveries reuse the item ID. Their staged files need separate ownership for failure cleanup.
        var staged = Path.Combine(_stagingDirectory, $"{id}.{Guid.NewGuid():N}.p");
        ItemRow row;
        var saved = false;
        try
        {
            var (hash, length) = await StageAsync(payload, staged, ct).ConfigureAwait(false);
            var seq = _catalog.NextSeq();
            row = new ItemRow
            {
                Id = id,
                Parent = parent.Id,
                Name = name,
                IsDirectory = false,
                Size = length,
                ContentVersion = ContentVersionOfHash(hash),
                MetaVersion = seq,
                Mtime = request.ContentMtime ?? request.Mtime ?? NowMs / 1000.0,
                CurrentHash = hash,
                HashedSize = length,
                HashedTicks = (new FileInfo(staged).LastWriteTimeUtc - DateTime.UnixEpoch).Ticks,
                StagedPath = staged,
                KeepDownloaded = true,
                StagedKind = StagedKind.Pending,
                ChangeSeq = seq,
            };

            _catalog.Save(row);
            saved = true;
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ItemCatalog.IsDuplicateName(ex))
        {
            // Something took the name in the meantime; the system asks again.
            return Fail(request, WireErrorCodes.Unavailable, "The name was taken while the edit was being kept.");
        }
        finally
        {
            if (!saved)
            {
                TryDelete(staged);
            }
        }

        var path = _catalog.PathOf(id) ?? name;
        _log.LogWarning("The system delivered an edit of {Path}, which this device no longer had; it is kept as a new file.", path);
        TrackSoon(path);
        await ReportAsync(new LocalEvent(LocalEventKind.Created, path), ct).ConfigureAwait(false);
        return ExtensionReply.Of(new WireReply { Id = request.Id, Item = ToWire(row) });
    }

    private static string RecoveredName(string name, int attempt)
    {
        var dot = name.LastIndexOf('.');
        var suffix = attempt == 1 ? " (kept edit)" : $" (kept edit {attempt})";
        return dot > 0 ? name[..dot] + suffix + name[dot..] : name + suffix;
    }

    /// <summary>Identifiers are made by this daemon or the engine; one that is not a plain token is not made into a file name.</summary>
    private static bool IsSafeItemId(string id) => id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private void DiscardPrepared(PreparedContents? prepared)
    {
        if (prepared is { Kind: PreparedKind.Install, TempPath: { } temp })
        {
            TryDelete(temp);
        }
    }

    private ItemRow Rename(ItemRow row, string newParentId, string newName, out (string Code, string Message)? failure)
    {
        failure = null;
        var parent = _catalog.Get(newParentId);
        if (parent is not { IsDirectory: true } || string.IsNullOrEmpty(newName))
        {
            failure = (WireErrorCodes.NotFound, "No such destination folder.");
            return row;
        }

        if (row.IsDirectory && IsInside(parent.Id, row.Id))
        {
            failure = (WireErrorCodes.Invalid, "A folder cannot be moved into itself.");
            return row;
        }

        // Every row the destination name is stored under, in any spelling, apart from the renamed item itself. Looking
        // the name up as one row would return the item itself when it owns one spelling and a stray row holds another,
        // and the stray row would then still be there when the item takes its spelling.
        var occupants = _catalog.FindSpellings(parent.Id, newName).Where(o => o.Id != row.Id).ToList();
        if (occupants.Any(o => !IsUnconfirmed(o)))
        {
            failure = (WireErrorCodes.Exists, "An item with that name already exists.");
            return row;
        }

        // The daemon found the file at its new name in the folder before the system reported the rename, and took
        // it for a new file. The system's rename is the truth: that item is the renamed one, and the system never
        // heard of the daemon's.
        foreach (var occupant in occupants)
        {
            foreach (var removed in _catalog.RemoveSubtree(occupant.Id, tombstone: false))
            {
                DeleteStaged(removed);
            }
        }

        // A name that is the same up to composition is not a rename: the stored spelling stays as it was.
        if (row.Parent == parent.Id && NameForms.SameName(row.Name, newName))
        {
            return row;
        }

        var seq = _catalog.NextSeq();
        return _catalog.Update(row.Id, r => r with { Parent = parent.Id, Name = newName, MetaVersion = seq, ChangeSeq = seq }) ?? row;
    }

    private bool IsInside(string candidate, string ancestor)
    {
        var current = _catalog.Get(candidate);
        for (var depth = 0; current is not null && depth < 1024; depth++)
        {
            if (current.Id == ancestor)
            {
                return true;
            }

            if (current.Id == ItemCatalog.RootId)
            {
                return false;
            }

            current = _catalog.Get(current.Parent);
        }

        return false;
    }

    /// <summary>
    /// Takes the new content of a file. Content the engine already has (the watcher saw the edit first, or the
    /// system replays a modify) changes nothing, so the engine is not asked to upload it twice.
    /// </summary>
    /// <summary>What a delivery of content amounts to once it has been checked against the item as it is now.</summary>
    private sealed record PreparedContents(PreparedKind Kind, string? TempPath, string Hash, long Length, double? ContentMtime);

    private enum PreparedKind
    {
        /// <summary>The bytes are what the daemon already has.</summary>
        Same,

        /// <summary>A replay or an older save: the item keeps what it has.</summary>
        Ignore,

        /// <summary>New content, staged in a temporary file.</summary>
        Install,
    }

    private async Task<ItemRow> ReplaceContentsAsync(
        ItemRow row, string path, Stream payload, double? contentMtime, string? baseContentVersion, CancellationToken ct)
    {
        var prepared = await PrepareContentsAsync(row, path, payload, contentMtime, baseContentVersion, ct).ConfigureAwait(false);
        return await InstallContentsAsync(row, path, prepared, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes the delivered bytes and decides what they are, changing nothing about the item. A delivery that turns out to
    /// be stale throws <see cref="StaleEditException"/> here, so a request that also renames the item can refuse before
    /// either part has been applied.
    /// </summary>
    private async Task<PreparedContents> PrepareContentsAsync(
        ItemRow row, string path, Stream payload, double? contentMtime, string? baseContentVersion, CancellationToken ct)
    {
        var temp = Path.Combine(_stagingDirectory, Guid.NewGuid().ToString("N") + ".part");
        string hash;
        long length;
        try
        {
            (hash, length) = await StageAsync(payload, temp, ct).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }

        try
        {
            // Read the row again: the poll or the engine may have moved on while the bytes were arriving.
            row = _catalog.Get(row.Id) ?? row;
            var known = row.CurrentHash;
            if (string.Equals(hash, known, StringComparison.Ordinal) || (known is null && string.Equals(hash, row.CleanHash, StringComparison.Ordinal)))
            {
                TryDelete(temp);
                return new PreparedContents(PreparedKind.Same, null, hash, length, contentMtime);
            }

            // A delivery that started from an older version than the one this daemon last gave the system is based on
            // content that is no longer the file's. While newer content of this device's own is waiting for upload it is a
            // replay of an earlier save and the newer save stays. Otherwise the file moved on under the edit (a remote
            // version arrived), and uploading the edit as the next version would silently replace that version, so the
            // system is told the versions conflict and keeps the edit itself.
            if (!string.IsNullOrEmpty(baseContentVersion)
                && !string.Equals(baseContentVersion, row.ContentVersion, StringComparison.Ordinal))
            {
                TryDelete(temp);
                if (row.StagedKind == StagedKind.Pending)
                {
                    _log.LogDebug("Ignoring a replayed save of {Path}: it started from {Base}, the file is at {Current}.", path, baseContentVersion, row.ContentVersion);
                    return new PreparedContents(PreparedKind.Ignore, null, hash, length, contentMtime);
                }

                throw new StaleEditException(path, baseContentVersion, row.ContentVersion);
            }

            // The folder is also read by the poll. Bytes there that differ from this delivery and were saved after the
            // delivered content was are a newer save; the delivery is the older one.
            if (_domainPath is not null && contentMtime is { } delivered
                && _fs.Stat(LocalFile(_domainPath, path)) is { IsDirectory: false, IsDataless: false } onDisk
                && (onDisk.ModifiedTicks / (double)TimeSpan.TicksPerSecond) > delivered + 0.002
                && !string.Equals(await HashFileAsync(LocalFile(_domainPath, path), ct).ConfigureAwait(false), hash, StringComparison.Ordinal))
            {
                _log.LogDebug("Ignoring a save of {Path} that the folder has since replaced with a newer one.", path);
                TryDelete(temp);
                return new PreparedContents(PreparedKind.Ignore, null, hash, length, contentMtime);
            }

            return new PreparedContents(PreparedKind.Install, temp, hash, length, contentMtime);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>Applies what <see cref="PrepareContentsAsync"/> decided.</summary>
    private async Task<ItemRow> InstallContentsAsync(ItemRow row, string path, PreparedContents prepared, CancellationToken ct)
    {
        switch (prepared.Kind)
        {
            case PreparedKind.Same:
                return _catalog.Update(row.Id, r => r with { ContentVersion = ContentVersionOfHash(prepared.Hash), CurrentHash = prepared.Hash }) ?? row;

            case PreparedKind.Ignore:
                return _catalog.Get(row.Id) ?? row;
        }

        var temp = prepared.TempPath ?? throw new InvalidOperationException("Content to install has no staged file.");
        var hash = prepared.Hash;

        // Each delivery is its own immutable file, so an upload reading the previous one is never overwritten.
        var final = Path.Combine(_stagingDirectory, $"{row.Id}.{hash[..16]}.p");
        File.Move(temp, final, overwrite: true);
        var ticks = (new FileInfo(final).LastWriteTimeUtc - DateTime.UnixEpoch).Ticks;
        string? previous = null;
        var updated = _catalog.Update(row.Id, r =>
        {
            previous = r.StagedPath is { } p && !string.Equals(p, final, StringComparison.Ordinal) && r.StagedKind != StagedKind.None ? p : null;
            return r with
            {
                Size = prepared.Length,
                ContentVersion = ContentVersionOfHash(hash),
                CurrentHash = hash,
                HashedSize = prepared.Length,
                HashedTicks = ticks,

                // A delivery that says when its content was taken is held to that. One that does not is taken to be as
                // new as its arrival, so a folder copy that was already there does not look like a newer save.
                Mtime = prepared.ContentMtime ?? NowMs / 1000.0,
                StagedPath = final,
                KeepDownloaded = true,
                StagedKind = StagedKind.Pending,
            };
        });
        if (updated is null)
        {
            TryDelete(final);
            return row;
        }

        if (previous is not null)
        {
            TryDelete(previous);
        }

        await ReportAsync(new LocalEvent(LocalEventKind.Modified, path), ct).ConfigureAwait(false);
        return updated;
    }

    private async Task<ExtensionReply> DeleteAsync(WireRequest request, CancellationToken ct)
    {
        var id = ItemId(request.Item);
        var row = _catalog.Get(id);
        if (row is null || id == ItemCatalog.RootId)
        {
            return Fail(request, WireErrorCodes.NotFound, "No such item.");
        }

        // Both refusals are decided inside the removal's own transaction: a save or a child that arrives after a check made
        // here would otherwise be deleted by an answer given before it existed.
        ExtensionReply? refusal = null;
        string? path = null;
        var removedRows = _catalog.RemoveSubtreeIf(id, tombstone: false, current =>
        {
            // A delete is for the item as the system last saw it. When this device holds content of that file the system has
            // not seen (a newer save waiting for upload, or content of another version), the delete is for something
            // else, and carrying it out would destroy that content and queue the removal of the file on the server.
            if (StaleBase(request, current))
            {
                refusal = Fail(request, WireErrorCodes.VersionConflict, $"'{current.Name}' changed since the delete was made; it is not deleted.");
                return false;
            }

            // The system deletes a folder it believes is empty without the recursive option. A child that arrived and has not
            // been listed to it yet is something it has never seen, and is not deleted with its parent.
            if (current.IsDirectory && request.Recursive != true && _catalog.Children(id, null, 1).Count > 0)
            {
                refusal = Fail(request, WireErrorCodes.NotEmpty, $"'{current.Name}' has items the system has not seen; it is not deleted.");
                return false;
            }

            path = _catalog.PathOf(id);
            return true;
        }, BeforeDeleteRemoval);

        if (removedRows is null)
        {
            return refusal ?? Fail(request, WireErrorCodes.NotFound, "No such item.");
        }

        foreach (var removed in removedRows)
        {
            DeleteStaged(removed);
        }

        if (path is not null)
        {
            await ReportAsync(new LocalEvent(LocalEventKind.Deleted, path), ct).ConfigureAwait(false);
        }

        return ExtensionReply.Of(new WireReply { Id = request.Id });
    }

    // Advertise a policy change to macOS without invalidating a delete based on the same name and parent.
    private static string MetadataVersion(ItemRow row) => "m" + row.MetaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static bool StaleBase(WireRequest request, ItemRow row) =>
        (!string.IsNullOrEmpty(request.BaseContentVersion) && !string.Equals(request.BaseContentVersion, row.ContentVersion, StringComparison.Ordinal))
        || (!string.IsNullOrEmpty(request.BaseMetaVersion)
            && !string.Equals(request.BaseMetaVersion, MetadataVersion(row), StringComparison.Ordinal)
            && !string.Equals(request.BaseMetaVersion, MetadataVersion(row) + ".keep", StringComparison.Ordinal));

    private async Task ReportAsync(LocalEvent localEvent, CancellationToken ct)
    {
        var sink = await _sinkReady.Task.WaitAsync(ct).ConfigureAwait(false);
        await sink.ReportAsync(localEvent, ct).ConfigureAwait(false);
    }

    private async Task<(string Hash, long Length)> StageAsync(Stream payload, string destination, CancellationToken ct)
    {
        await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        return await ContentHash.CopyAsync(payload, output, ct).ConfigureAwait(false);
    }
}
