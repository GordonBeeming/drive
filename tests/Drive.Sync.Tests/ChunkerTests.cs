using System.Security.Cryptography;
using Drive.Contracts;
using Drive.Sync.Chunking;

namespace Drive.Sync.Tests;

public sealed class ChunkerTests
{
    private static readonly FastCdcChunker Chunker = new();

    private static Task<FileChunks> ChunkAsync(byte[] data) => Chunker.ChunkAsync(new MemoryStream(data), CancellationToken.None);

    private static byte[] Seeded(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>Hands out a few bytes per read, the way a pipe or a slow disk would.</summary>
    private sealed class TrickleStream(byte[] data, int step) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, step), data.Length - _position);
            Array.Copy(data, _position, buffer, offset, n);
            _position += n;
            return n;
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_same_bytes_always_give_the_same_chunks()
    {
        var data = Seeded(12 * 1024 * 1024, 7);

        var first = await ChunkAsync(data);
        var second = await ChunkAsync(data);
        var trickled = await Chunker.ChunkAsync(new TrickleStream(data, 777), CancellationToken.None);

        Assert.Equal(first.Chunks, second.Chunks);
        Assert.Equal(first.Chunks, trickled.Chunks);
        Assert.Equal(first.Hash, trickled.Hash);
    }

    [Fact]
    public async Task Chunk_boundaries_are_fixed_by_the_committed_gear_table()
    {
        // A change to the table or the cut rule moves every boundary; this pins the format across platforms.
        var chunks = await ChunkAsync(Seeded(8 * 1024 * 1024, 42));

        Assert.Equal(
            "1112545,1067925,1182724,1061815,1245088,1203483,462171,1052857",
            string.Join(',', chunks.Chunks.Select(c => c.Length)));
        Assert.Equal("04fe8f67992075574f063f93c71eddbd16a5546e54cd068ea424d83136e38719", chunks.Hash.Hex);
    }

    [Fact]
    public async Task Chunks_respect_the_limits_and_cover_the_file()
    {
        var data = Seeded(30 * 1024 * 1024 + 123, 1);

        var result = await ChunkAsync(data);

        Assert.Equal(data.Length, result.Size);
        Assert.Equal(data.Length, result.Chunks.Sum(c => (long)c.Length));
        Assert.Equal(ContentHash.Compute(data), result.Hash);
        foreach (var chunk in result.Chunks.SkipLast(1))
        {
            Assert.InRange(chunk.Length, DriveLimits.ChunkMinBytes, DriveLimits.ChunkMaxBytes);
        }

        Assert.InRange(result.Chunks[^1].Length, 1, DriveLimits.ChunkMaxBytes);
        var offset = 0L;
        foreach (var chunk in result.Chunks)
        {
            Assert.Equal(offset, chunk.Offset);
            Assert.Equal(ContentHash.Compute(data.AsSpan((int)chunk.Offset, chunk.Length)), chunk.Hash);
            offset += chunk.Length;
        }

        Assert.InRange(result.Chunks.Count, 15, 60);
    }

    [Fact]
    public async Task Inserting_bytes_near_the_start_changes_only_a_few_chunks()
    {
        var original = Seeded(20 * 1024 * 1024, 99);
        var edited = new byte[original.Length + 100];
        Array.Copy(original, 0, edited, 0, 5000);
        RandomNumberGenerator.Fill(edited.AsSpan(5000, 100));
        Array.Copy(original, 5000, edited, 5100, original.Length - 5000);

        var before = await ChunkAsync(original);
        var after = await ChunkAsync(edited);

        var known = before.Chunks.Select(c => c.Hash).ToHashSet();
        var changed = after.Chunks.Count(c => !known.Contains(c.Hash));
        Assert.True(before.Chunks.Count >= 15, $"expected about 20 chunks, got {before.Chunks.Count}");
        Assert.InRange(changed, 1, 4);
    }

    [Fact]
    public async Task Changing_bytes_in_the_middle_changes_one_or_two_chunks()
    {
        var original = Seeded(20 * 1024 * 1024, 5);
        var edited = (byte[])original.Clone();
        edited[10 * 1024 * 1024] ^= 0xFF;

        var before = await ChunkAsync(original);
        var after = await ChunkAsync(edited);

        var known = before.Chunks.Select(c => c.Hash).ToHashSet();
        Assert.InRange(after.Chunks.Count(c => !known.Contains(c.Hash)), 1, 2);
        Assert.Equal(before.Chunks.Count, after.Chunks.Count);
    }

    [Fact]
    public async Task An_empty_file_has_no_chunks_and_the_empty_hash()
    {
        var result = await ChunkAsync([]);

        Assert.Empty(result.Chunks);
        Assert.Equal(0, result.Size);
        Assert.Equal(ContentHash.Compute([]), result.Hash);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100_000)]
    [InlineData(DriveLimits.ChunkMinBytes)]
    public async Task A_file_up_to_the_minimum_is_one_chunk(int length)
    {
        var data = Seeded(length, 3);

        var result = await ChunkAsync(data);

        var chunk = Assert.Single(result.Chunks);
        Assert.Equal(length, chunk.Length);
        Assert.Equal(result.Hash, chunk.Hash);
    }

    [Fact]
    public async Task A_file_one_byte_over_the_minimum_can_still_be_cut_but_never_below_the_minimum()
    {
        var result = await ChunkAsync(Seeded(DriveLimits.ChunkMinBytes + 1, 3));

        Assert.All(result.Chunks.SkipLast(1), c => Assert.True(c.Length >= DriveLimits.ChunkMinBytes));
    }
}
