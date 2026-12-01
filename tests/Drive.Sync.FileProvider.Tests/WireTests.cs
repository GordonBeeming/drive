using System.Buffers.Binary;
using Drive.Sync.FileProvider.Host;
using Drive.Sync.FileProvider.Wire;

namespace Drive.Sync.FileProvider.Tests;

public sealed class WireTests
{
    [Fact]
    public async Task A_request_survives_the_round_trip_with_its_payload_after_it()
    {
        var request = new WireRequest
        {
            Id = 7, Op = WireOps.Modify, Domain = "d", Item = "i", Fields = [WireFields.Contents, WireFields.Name], Name = "n", Payload = 3,
        };
        using var buffer = new MemoryStream();
        await WireFraming.WriteHeaderAsync(buffer, request, WireJsonContext.Default.WireRequest, CancellationToken.None);
        buffer.Write([1, 2, 3]);
        buffer.Position = 0;

        var read = await WireFraming.ReadHeaderAsync(buffer, WireJsonContext.Default.WireRequest, CancellationToken.None);

        Assert.NotNull(read);
        Assert.Equal(7UL, read.Id);
        Assert.Equal(WireOps.Modify, read.Op);
        Assert.Equal("d", read.Domain);
        Assert.Equal([WireFields.Contents, WireFields.Name], read.Fields);
        Assert.Equal(3UL, read.Payload);
        var payload = new byte[3];
        await buffer.ReadExactlyAsync(payload);
        Assert.Equal([1, 2, 3], payload);
    }

    [Fact]
    public async Task The_header_is_camel_case_json_the_swift_side_can_decode()
    {
        using var buffer = new MemoryStream();
        var reply = new WireReply
        {
            Id = 9, Item = new WireItem { Id = "x", Parent = "root", Name = "a.txt", Size = 12, ContentVersion = "s1", MetaVersion = "m3" }, More = true,
        };

        await WireFraming.WriteHeaderAsync(buffer, reply, WireJsonContext.Default.WireReply, CancellationToken.None);

        var json = System.Text.Encoding.UTF8.GetString(buffer.ToArray()[4..]);
        Assert.Contains("\"contentVersion\":\"s1\"", json, StringComparison.Ordinal);
        Assert.Contains("\"metaVersion\":\"m3\"", json, StringComparison.Ordinal);
        Assert.Contains("\"more\":true", json, StringComparison.Ordinal);
        Assert.Contains("\"ok\":true", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"error\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_clean_end_of_stream_between_frames_reads_as_null()
    {
        using var empty = new MemoryStream();

        Assert.Null(await WireFraming.ReadHeaderAsync(empty, WireJsonContext.Default.WireRequest, CancellationToken.None));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(WireProtocol.MaxHeaderBytes + 1u)]
    public async Task A_header_length_outside_the_allowed_range_is_refused(uint length)
    {
        var frame = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(frame, length);
        using var buffer = new MemoryStream(frame);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => WireFraming.ReadHeaderAsync(buffer, WireJsonContext.Default.WireRequest, CancellationToken.None));
    }

    [Fact]
    public async Task A_header_that_is_not_json_is_refused()
    {
        var body = "not json"u8.ToArray();
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);
        using var buffer = new MemoryStream(frame);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => WireFraming.ReadHeaderAsync(buffer, WireJsonContext.Default.WireRequest, CancellationToken.None));
    }

    [Fact]
    public async Task Unread_payload_is_drained_so_the_next_frame_starts_in_the_right_place()
    {
        using var buffer = new MemoryStream([1, 2, 3, 4, 5, 9]);
        var payload = new PayloadStream(buffer, 5);
        Assert.Equal(1, payload.ReadByte());

        await payload.DrainAsync(CancellationToken.None);

        Assert.Equal(0UL, payload.Remaining);
        Assert.Equal(9, buffer.ReadByte());
    }

    [Fact]
    public async Task A_payload_that_ends_early_is_an_error_not_a_short_read()
    {
        using var buffer = new MemoryStream([1, 2]);
        var payload = new PayloadStream(buffer, 5);

        await Assert.ThrowsAsync<EndOfStreamException>(() => payload.CopyToAsync(Stream.Null));
    }

    [Fact]
    public async Task Helper_requests_round_trip()
    {
        var request = new HelperRequest { Id = 3, Op = HelperOps.Download, Domain = "d", Items = ["a", "b"] };
        using var buffer = new MemoryStream();
        await WireFraming.WriteHeaderAsync(buffer, request, HelperJsonContext.Default.HelperRequest, CancellationToken.None);
        buffer.Position = 0;

        var read = await WireFraming.ReadHeaderAsync(buffer, HelperJsonContext.Default.HelperRequest, CancellationToken.None);

        Assert.Equal(HelperOps.Download, read?.Op);
        Assert.Equal(["a", "b"], read?.Items);
    }
}
