using System.Buffers.Binary;

namespace Yaz0Sharp;

public static partial class Yaz0
{
    public const int DefaultLevel = 7;

    private const int HeaderSize = 0x10;
    private const int WindowSize = 0x1000;
    private const int MinMatch = 3;
    private const int MaxMatch = 0xFF + 0x12;
    private const int HashBits = 15;

    private static readonly int[] ChainLimits = [1, 4, 8, 16, 32, 64, 128, 512, 2048, WindowSize];

    public static bool IsCompressed(ReadOnlySpan<byte> data)
        => data.Length >= HeaderSize && data[..4].SequenceEqual("Yaz0"u8);

    public static int GetDecompressedSize(ReadOnlySpan<byte> data)
    {
        CheckHeader(data);
        return checked((int)BinaryPrimitives.ReadUInt32BigEndian(data[0x04..]));
    }

    public static uint GetAlignment(ReadOnlySpan<byte> data)
    {
        CheckHeader(data);
        return BinaryPrimitives.ReadUInt32BigEndian(data[0x08..]);
    }

    // ---- decompression ----------------------------------------------------

    public static byte[] DecompressFile(string path) => Decompress(File.ReadAllBytes(path));

    public static byte[] DecompressIfNeeded(byte[] data) => IsCompressed(data) ? Decompress(data) : data;

    public static byte[] Decompress(ReadOnlySpan<byte> data)
    {
        byte[] output = new byte[GetDecompressedSize(data)];
        Decompress(data, output);
        return output;
    }

    public static void Decompress(ReadOnlySpan<byte> data, Span<byte> output)
    {
        int size = GetDecompressedSize(data);
        if (output.Length < size)
            throw new ArgumentException($"Output buffer holds {output.Length} bytes but Yaz0 data expands to {size}.", nameof(output));

        ReadOnlySpan<byte> src = data[HeaderSize..];
        Span<byte> dst = output[..size];
        int s = 0, d = 0;

        try
        {
            while (d < size)
            {
                int header = src[s++];
                for (int bit = 0x80; bit != 0 && d < size; bit >>= 1)
                {
                    if ((header & bit) != 0)
                    {
                        dst[d++] = src[s++];
                        continue;
                    }

                    int b1 = src[s++], b2 = src[s++];
                    int from = d - ((b1 & 0x0F) << 8 | b2) - 1;
                    int length = b1 >> 4 == 0 ? src[s++] + 0x12 : (b1 >> 4) + 2;

                    if (from < 0 || d + length > size)
                        throw new InvalidDataException($"Yaz0 back-reference at 0x{d:X} runs outside the output.");

                    if (d - from >= length)
                    {
                        dst.Slice(from, length).CopyTo(dst[d..]);
                        d += length;
                    }
                    else
                    {
                        for (int end = d + length; d < end;) dst[d++] = dst[from++];
                    }
                }
            }
        }
        catch (IndexOutOfRangeException)
        {
            throw new InvalidDataException("Yaz0 stream ends before its declared size.");
        }
    }

    // ---- compression ------------------------------------------------------

    public static void CompressFile(string path, ReadOnlySpan<byte> data, uint alignment = 0, int level = DefaultLevel)
        => File.WriteAllBytes(path, Compress(data, alignment, level));

    public static byte[] Compress(ReadOnlySpan<byte> data, uint alignment = 0, int level = DefaultLevel)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(level, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, 9);

        byte[] output = new byte[HeaderSize + data.Length + (data.Length + 7) / 8];
        "Yaz0"u8.CopyTo(output);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(0x04), (uint)data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(0x08), alignment);

        int length = HeaderSize + (level == 0 ? Store(data, output.AsSpan(HeaderSize)) : new Matcher(data, ChainLimits[level]).Encode(output.AsSpan(HeaderSize)));
        return output.AsSpan(0, length).ToArray();
    }

    private static int Store(ReadOnlySpan<byte> data, Span<byte> dst)
    {
        int s = 0, d = 0;
        while (s < data.Length)
        {
            int count = Math.Min(8, data.Length - s);
            dst[d++] = 0xFF;
            data.Slice(s, count).CopyTo(dst[d..]);
            s += count;
            d += count;
        }
        return d;
    }

    private ref struct Matcher(ReadOnlySpan<byte> data, int chainLimit)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private readonly int[] _head = CreateHead();
        private readonly int[] _prev = new int[WindowSize];
        private int _inserted;

        private static int[] CreateHead()
        {
            int[] head = new int[1 << HashBits];
            Array.Fill(head, -1);
            return head;
        }

        public int Encode(Span<byte> dst)
        {
            int s = 0, d = 0, groupAt = 0, bit = 0;
            (int Length, int Distance) pending = default;
            bool havePending = false;

            while (s < _data.Length)
            {
                if (bit == 0)
                {
                    groupAt = d++;
                    dst[groupAt] = 0;
                    bit = 0x80;
                }

                (int Length, int Distance) match = havePending ? pending : Find(s);
                havePending = false;

                if (match.Length >= MinMatch && match.Length < MaxMatch && s + 1 < _data.Length)
                {
                    (int Length, int Distance) next = Find(s + 1);
                    if (next.Length > match.Length + 1)
                    {
                        pending = next;
                        havePending = true;
                        match = default;
                    }
                }

                if (match.Length < MinMatch)
                {
                    dst[groupAt] |= (byte)bit;
                    dst[d++] = _data[s++];
                }
                else
                {
                    int dist = match.Distance - 1;
                    if (match.Length >= 0x12)
                    {
                        dst[d++] = (byte)(dist >> 8);
                        dst[d++] = (byte)dist;
                        dst[d++] = (byte)(match.Length - 0x12);
                    }
                    else
                    {
                        dst[d++] = (byte)((match.Length - 2) << 4 | dist >> 8);
                        dst[d++] = (byte)dist;
                    }
                    s += match.Length;
                }

                bit >>= 1;
            }

            return d;
        }

        private (int Length, int Distance) Find(int pos)
        {
            InsertUpTo(pos);

            int limit = Math.Min(MaxMatch, _data.Length - pos);
            if (limit < MinMatch) return default;

            ReadOnlySpan<byte> target = _data.Slice(pos, limit);
            int best = 0, bestDist = 0;
            int candidate = _head[Hash(pos)];

            for (int chain = chainLimit; candidate >= 0 && pos - candidate <= WindowSize && chain > 0; chain--)
            {
                if (_data[candidate + best] == target[best] && _data[candidate] == target[0])
                {
                    int length = _data[candidate..].CommonPrefixLength(target);
                    if (length > best)
                    {
                        best = length;
                        bestDist = pos - candidate;
                        if (best == limit) break;
                    }
                }

                int next = _prev[candidate & (WindowSize - 1)];
                if (next >= candidate) break;
                candidate = next;
            }

            return best >= MinMatch ? (best, bestDist) : default;
        }

        private void InsertUpTo(int pos)
        {
            for (; _inserted < pos && _inserted + MinMatch <= _data.Length; _inserted++)
            {
                int h = Hash(_inserted);
                _prev[_inserted & (WindowSize - 1)] = _head[h];
                _head[h] = _inserted;
            }
        }

        private readonly int Hash(int pos)
            => (int)((uint)(_data[pos] << 16 | _data[pos + 1] << 8 | _data[pos + 2]) * 2654435761u >> (32 - HashBits));
    }

    private static void CheckHeader(ReadOnlySpan<byte> data)
    {
        if (!IsCompressed(data))
            throw new InvalidDataException("Not Yaz0 compressed data.");
    }
}
