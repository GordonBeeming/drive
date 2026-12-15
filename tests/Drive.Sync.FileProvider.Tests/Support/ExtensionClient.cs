using System.Net.Sockets;
using Drive.Sync.FileProvider.Wire;

namespace Drive.Sync.FileProvider.Tests.Support;

/// <summary>Plays the part of the Swift extension: one request per connection, as the real one does.</summary>
internal sealed class ExtensionClient(string socketPath, string domain)
{
    private ulong _nextId;

    public async Task<(WireReply Reply, byte[] Payload)> SendAsync(WireRequest request, byte[]? upload = null)
    {
        request.Id = ++_nextId;
        request.Domain = domain;
        request.Payload = (ulong)(upload?.Length ?? 0);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath));
        await using var stream = new NetworkStream(socket);
        await WireFraming.WriteHeaderAsync(stream, request, WireJsonContext.Default.WireRequest, CancellationToken.None);
        if (upload is { Length: > 0 })
        {
            await stream.WriteAsync(upload);
        }

        await stream.FlushAsync();
        var reply = await WireFraming.ReadHeaderAsync(stream, WireJsonContext.Default.WireReply, CancellationToken.None)
            ?? throw new InvalidDataException("The daemon closed the connection without answering.");
        var payload = new byte[reply.Payload];
        await stream.ReadExactlyAsync(payload);
        Assert.Equal(request.Id, reply.Id);
        return (reply, payload);
    }

    public async Task<WireReply> OkAsync(WireRequest request, byte[]? upload = null)
    {
        var (reply, _) = await SendAsync(request, upload);
        Assert.True(reply.Ok, reply.Error?.Message);
        return reply;
    }

    public Task<WireReply> StatAsync(string item) => OkAsync(new WireRequest { Op = WireOps.Stat, Item = item });

    public async Task<IReadOnlyList<WireItem>> ListAsync(string parent)
    {
        var reply = await OkAsync(new WireRequest { Op = WireOps.List, Parent = parent });
        return reply.Items ?? [];
    }

    public async Task<string> AnchorAsync() =>
        (await OkAsync(new WireRequest { Op = WireOps.Changes })).Anchor ?? throw new InvalidDataException("No anchor.");

    /// <summary>Asks for changes; <paramref name="workingSet"/> is what the working-set enumerator sets and a container enumerator does not.</summary>
    public Task<WireReply> ChangesAsync(string since, bool workingSet = false) =>
        OkAsync(new WireRequest { Op = WireOps.Changes, Since = since, WorkingSet = workingSet ? true : null });

    public async Task<WireItem> CreateAsync(string parent, string name, byte[]? content, bool mayExist = false)
    {
        var reply = await OkAsync(
            new WireRequest
            {
                Op = WireOps.Create, Parent = parent, Name = name, Kind = content is null ? WireKinds.Dir : WireKinds.File, MayExist = mayExist,
            },
            content);
        return reply.Item ?? throw new InvalidDataException("No item.");
    }

    public async Task<WireItem> ModifyContentsAsync(string item, byte[] content, string? baseVersion = null, double? contentMtime = null)
    {
        var reply = await OkAsync(
            new WireRequest
            {
                Op = WireOps.Modify, Item = item, Fields = [WireFields.Contents], BaseContentVersion = baseVersion, ContentMtime = contentMtime,
            },
            content);
        return reply.Item ?? throw new InvalidDataException("No item.");
    }

    public Task<WireReply> DeleteAsync(string item) => OkAsync(new WireRequest { Op = WireOps.Delete, Item = item });
}
