using System.Buffers.Binary;
using Drive.Contracts;
using Drive.Contracts.Errors;

namespace Drive.Sync.Tests;

public sealed class ChunkPackTests
{
    private static byte[] Bytes(int length, byte seed)
    {
        var data = new byte[length];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = unchecked((byte)(seed + i));
        }

        return data;
    }

    private static async Task<List<ChunkPackEntry>> ReadAll(byte[] pack)
    {
        var entries = new List<ChunkPackEntry>();
        await using var stream = new MemoryStream(pack);
        await foreach (var entry in ChunkPackReader.ReadAsync(stream))
        {
            entries.Add(entry);
        }

        return entries;
    }

    [Fact]
    public async Task Round_trips_several_chunks()
    {
        var first = Bytes(10, 1);
        var second = Bytes(300_000, 2);
        var writer = new ChunkPackWriter();
        Assert.True(writer.TryAdd(ContentHash.Compute(first), first));
        Assert.True(writer.TryAdd(ContentHash.Compute(second), second));

        var pack = await writer.ToArrayAsync();
        Assert.Equal(writer.EncodedLength, pack.Length);

        var entries = await ReadAll(pack);
        Assert.Equal(2, entries.Count);
        Assert.Equal(ContentHash.Compute(first), entries[0].Hash);
        Assert.True(entries[1].Payload.Span.SequenceEqual(second));
    }

    [Fact]
    public async Task Header_layout_is_magic_version_then_big_endian_count()
    {
        var writer = new ChunkPackWriter();
        var data = Bytes(5, 9);
        writer.TryAdd(ContentHash.Compute(data), data);

        var pack = await writer.ToArrayAsync();

        Assert.True(pack.AsSpan(0, 4).SequenceEqual("DRVP"u8));
        Assert.Equal(1, pack[4]);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(pack.AsSpan(5)));
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32BigEndian(pack.AsSpan(ChunkPack.HeaderSize + ContentHash.ByteLength)));
    }

    [Fact]
    public void Writer_refuses_a_chunk_that_would_pass_the_request_cap()
    {
        var writer = new ChunkPackWriter();
        var big = Bytes(DriveLimits.ChunkMaxBytes, 3);
        var other = Bytes(DriveLimits.ChunkMaxBytes, 4);

        Assert.True(writer.TryAdd(ContentHash.Compute(big), big));
        Assert.False(writer.TryAdd(ContentHash.Compute(other), other));
        Assert.Equal(1, writer.Count);
        Assert.True(writer.EncodedLength <= DriveLimits.RequestMaxBytes);
    }

    [Fact]
    public void Writer_skips_a_duplicate_hash()
    {
        var writer = new ChunkPackWriter();
        var data = Bytes(20, 5);
        Assert.True(writer.TryAdd(ContentHash.Compute(data), data));
        Assert.False(writer.TryAdd(ContentHash.Compute(data), data));
    }

    [Fact]
    public async Task Reader_rejects_a_payload_that_does_not_match_its_hash()
    {
        var data = Bytes(50, 6);
        var writer = new ChunkPackWriter();
        writer.TryAdd(ContentHash.Compute(data), data);
        var pack = await writer.ToArrayAsync();
        pack[^1] ^= 0xFF;

        var error = await Assert.ThrowsAsync<ChunkPackException>(() => ReadAll(pack));
        Assert.Equal(ErrorCodes.ChunkHashMismatch, error.ErrorCode);
    }

    [Fact]
    public async Task Reader_rejects_a_truncated_pack()
    {
        var data = Bytes(50, 7);
        var writer = new ChunkPackWriter();
        writer.TryAdd(ContentHash.Compute(data), data);
        var pack = await writer.ToArrayAsync();

        var error = await Assert.ThrowsAsync<ChunkPackException>(() => ReadAll(pack[..^3]));
        Assert.Equal(ErrorCodes.InvalidRequest, error.ErrorCode);
    }

    [Fact]
    public async Task Reader_rejects_trailing_bytes()
    {
        var data = Bytes(50, 8);
        var writer = new ChunkPackWriter();
        writer.TryAdd(ContentHash.Compute(data), data);
        var pack = (await writer.ToArrayAsync()).Concat(new byte[] { 0 }).ToArray();

        var error = await Assert.ThrowsAsync<ChunkPackException>(() => ReadAll(pack));
        Assert.Equal(ErrorCodes.InvalidRequest, error.ErrorCode);
    }

    [Fact]
    public async Task Reader_rejects_a_bad_magic()
    {
        var data = Bytes(50, 10);
        var writer = new ChunkPackWriter();
        writer.TryAdd(ContentHash.Compute(data), data);
        var pack = await writer.ToArrayAsync();
        pack[0] = (byte)'X';

        var error = await Assert.ThrowsAsync<ChunkPackException>(() => ReadAll(pack));
        Assert.Equal(ErrorCodes.InvalidRequest, error.ErrorCode);
    }

    [Fact]
    public async Task Reader_rejects_a_chunk_over_the_chunk_limit_before_reading_it()
    {
        using var buffer = new MemoryStream();
        buffer.Write("DRVP"u8);
        buffer.WriteByte(1);
        buffer.Write(new byte[] { 0, 0, 0, 1 });
        buffer.Write(new byte[ContentHash.ByteLength]);
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, DriveLimits.ChunkMaxBytes + 1);
        buffer.Write(length);

        var error = await Assert.ThrowsAsync<ChunkPackException>(() => ReadAll(buffer.ToArray()));
        Assert.Equal(ErrorCodes.LimitExceeded, error.ErrorCode);
    }

    [Fact]
    public async Task Reader_rejects_an_empty_pack()
    {
        var pack = new byte[] { (byte)'D', (byte)'R', (byte)'V', (byte)'P', 1, 0, 0, 0, 0 };

        var error = await Assert.ThrowsAsync<ChunkPackException>(() => ReadAll(pack));
        Assert.Equal(ErrorCodes.InvalidRequest, error.ErrorCode);
    }
}
