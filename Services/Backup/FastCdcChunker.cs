using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;

namespace Kil0bitSystemMonitor.Services.Backup;

/// <summary>
/// Deterministic Content-Defined Chunker using normalized FastCDC (Xia et al., USENIX ATC 2016).
/// Splits streams on content-derived Gear rolling-hash boundaries so inserting or deleting bytes
/// mid-file affects only the surrounding chunk while all later chunks stay identical.
/// </summary>
public delegate void ChunkConsumer(ReadOnlySpan<byte> chunk);

public sealed class FastCdcChunker
{
    public const int DefaultMinSize = 64 * 1024;
    public const int DefaultAvgSize = 256 * 1024;
    public const int DefaultMaxSize = 1024 * 1024;

    private static readonly ulong[] GearTable = BuildGearTable();

    private readonly int _minSize;
    private readonly int _avgSize;
    private readonly int _maxSize;
    private readonly ulong _maskSmall;
    private readonly ulong _maskLarge;

    public FastCdcChunker(
        int minSize = DefaultMinSize,
        int avgSize = DefaultAvgSize,
        int maxSize = DefaultMaxSize)
    {
        if (minSize < 256) throw new ArgumentOutOfRangeException(nameof(minSize), "Minimum chunk size must be at least 256 bytes.");
        if (avgSize < minSize * 2) throw new ArgumentOutOfRangeException(nameof(avgSize), "Average chunk size must be at least 2x minSize.");
        if (maxSize < avgSize * 2) throw new ArgumentOutOfRangeException(nameof(maxSize), "Maximum chunk size must be at least 2x avgSize.");

        _minSize = minSize;
        _avgSize = avgSize;
        _maxSize = maxSize;

        int bits = Math.Clamp(BitOperations.Log2((uint)avgSize), 6, 30);
        // FastCDC two-level normalization: stricter mask before AvgSize, looser mask after AvgSize.
        _maskSmall = TopMask(bits + 1);
        _maskLarge = TopMask(bits - 1);
    }

    public int MinSize => _minSize;
    public int AvgSize => _avgSize;
    public int MaxSize => _maxSize;

    /// <summary>
    /// Streams <paramref name="source"/> into variable-length chunks and invokes <paramref name="onChunk"/>
    /// for each slice without per-chunk heap allocations. Empty streams emit zero chunks.
    /// </summary>
    public void Split(Stream source, ChunkConsumer onChunk)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(onChunk);

        byte[] rented = ArrayPool<byte>.Shared.Rent(_maxSize);
        try
        {
            int filled = 0;
            bool eof = false;

            while (true)
            {
                while (!eof && filled < _maxSize)
                {
                    int read = source.Read(rented, filled, _maxSize - filled);
                    if (read == 0)
                    {
                        eof = true;
                        break;
                    }
                    filled += read;
                }

                if (filled == 0) break;

                int cut = FindCutPoint(rented.AsSpan(0, filled));
                onChunk(rented.AsSpan(0, cut));

                int remaining = filled - cut;
                if (remaining > 0)
                {
                    Buffer.BlockCopy(rented, cut, rented, 0, remaining);
                }
                filled = remaining;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Convenience helper returning chunk lengths for in-memory buffers (used in tests and small buffers).</summary>
    public List<(int Offset, int Length)> SplitOffsets(ReadOnlySpan<byte> data)
    {
        var list = new List<(int Offset, int Length)>();
        int pos = 0;
        while (pos < data.Length)
        {
            int window = Math.Min(_maxSize, data.Length - pos);
            int cut = FindCutPoint(data.Slice(pos, window));
            list.Add((pos, cut));
            pos += cut;
        }
        return list;
    }

    public int FindCutPoint(ReadOnlySpan<byte> buffer)
    {
        int n = buffer.Length;
        if (n <= _minSize) return n;

        int center = Math.Min(_avgSize, n);
        ulong hash = 0;
        ulong[] table = GearTable;

        for (int i = _minSize; i < center; i++)
        {
            hash = (hash << 1) + table[buffer[i]];
            if ((hash & _maskSmall) == 0) return i + 1;
        }

        for (int i = center; i < n; i++)
        {
            hash = (hash << 1) + table[buffer[i]];
            if ((hash & _maskLarge) == 0) return i + 1;
        }

        return n;
    }

    private static ulong TopMask(int oneBits)
    {
        int clamped = Math.Clamp(oneBits, 1, 62);
        ulong ones = (1UL << clamped) - 1UL;
        return ones << (64 - clamped);
    }

    private static ulong[] BuildGearTable()
    {
        var table = new ulong[256];
        Span<byte> seed = stackalloc byte[22];
        "MicaStats.FastCDC.v1:"u8.CopyTo(seed);
        Span<byte> digest = stackalloc byte[32];

        for (int i = 0; i < 256; i++)
        {
            seed[21] = (byte)i;
            SHA256.HashData(seed, digest);
            table[i] = BinaryPrimitives.ReadUInt64LittleEndian(digest);
        }
        return table;
    }
}
