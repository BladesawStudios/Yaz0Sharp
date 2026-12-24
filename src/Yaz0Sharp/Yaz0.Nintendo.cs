using System.Buffers.Binary;

namespace Yaz0Sharp;

/// <summary>Which of the two compressors seen in Breath of the Wild's files to reproduce.</summary>
public enum NintendoEncoder
{
    /// <summary>
    /// zlib's lazy matcher over a 4 KiB window (two-window buffer and slide, lazy threshold 32, unlimited chain,
    /// matches up to 273). Most files.
    /// </summary>
    Lazy,

    /// <summary>
    /// A search of the whole window that keeps the farthest of the longest matches. Map units (.smubin) and
    /// tree lists (.sblwp).
    /// </summary>
    Exhaustive,
}

public static partial class Yaz0
{
    /// <summary>
    /// Compresses the way the compressors behind Breath of the Wild's files do, so that a shipped file that is
    /// decompressed and compressed again comes out as the same bytes. See <see cref="NintendoEncoder"/>.
    /// </summary>
    public static byte[] CompressNintendo(ReadOnlySpan<byte> data, uint alignment = 0, NintendoEncoder encoder = NintendoEncoder.Lazy)
    {
        // One spare byte for the empty group the exhaustive encoder can end with.
        byte[] output = new byte[HeaderSize + data.Length + (data.Length + 7) / 8 + 1];
        "Yaz0"u8.CopyTo(output);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(0x04), (uint)data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(0x08), alignment);

        Span<byte> body = output.AsSpan(HeaderSize);
        int length = HeaderSize + (encoder == NintendoEncoder.Lazy ? new LazyMatcher(data).Encode(body) : EncodeExhaustive(data, body));
        return output.AsSpan(0, length).ToArray();
    }

    // Delays a match once, and only when the next position beats it by two bytes or more.
    private static int EncodeExhaustive(ReadOnlySpan<byte> data, Span<byte> dst)
    {
        TokenWriter writer = new(dst);
        int s = 0;

        while (s < data.Length)
        {
            (int length, int distance) = OldestLongest(data, s);

            if (distance != 0 && s + 1 < data.Length)
            {
                (int nextLength, int nextDistance) = OldestLongest(data, s + 1);
                if (nextDistance != 0 && nextLength >= length + 2)
                {
                    writer.Literal(data[s++]);
                    (length, distance) = (nextLength, nextDistance);
                }
            }

            if (distance == 0)
            {
                writer.Literal(data[s++]);
            }
            else
            {
                writer.Match(length, distance);
                s += length;
            }
        }

        writer.EndWithEmptyGroupIfFull();
        return writer.Length;
    }

    // The longest match in the window, taking the farthest back of equals. Distance 0 when there is none.
    private static (int Length, int Distance) OldestLongest(ReadOnlySpan<byte> data, int pos)
    {
        int limit = Math.Min(MaxMatch, data.Length - pos);
        int best = MinMatch - 1, distance = 0;
        int from = Math.Max(0, pos - WindowSize);

        while (best < limit && from < pos)
        {
            // Only a candidate longer than the best so far replaces it, so search for one byte more than that.
            int found = data[from..(pos + best)].IndexOf(data.Slice(pos, best + 1));
            if (found < 0) break;

            int candidate = from + found;
            best = data[candidate..].CommonPrefixLength(data.Slice(pos, limit));
            distance = pos - candidate;
            from = candidate + 1;
        }

        return distance != 0 ? (best, distance) : default;
    }

    private ref struct TokenWriter(Span<byte> dst)
    {
        private readonly Span<byte> _dst = dst;
        private int _length, _group, _bit;

        public readonly int Length => _length;

        public void Literal(byte value)
        {
            Begin();
            _dst[_group] |= (byte)_bit;
            _dst[_length++] = value;
            _bit >>= 1;
        }

        public void Match(int length, int distance)
        {
            Begin();
            int back = distance - 1;
            if (length >= 0x12)
            {
                _dst[_length++] = (byte)(back >> 8);
                _dst[_length++] = (byte)back;
                _dst[_length++] = (byte)(length - 0x12);
            }
            else
            {
                _dst[_length++] = (byte)((length - 2) << 4 | back >> 8);
                _dst[_length++] = (byte)back;
            }
            _bit >>= 1;
        }

        public void EndWithEmptyGroupIfFull()
        {
            if (_bit == 0 && _length > 0) _dst[_length++] = 0;
        }

        private void Begin()
        {
            if (_bit != 0) return;
            _group = _length++;
            _dst[_group] = 0;
            _bit = 0x80;
        }
    }

    private ref struct LazyMatcher(ReadOnlySpan<byte> data)
    {
        private const int MaxLazy = 32;
        private const int Buffered = 2 * WindowSize;
        private const int MinLookahead = MaxMatch + MinMatch + 1;
        private const int SlideAt = Buffered - MinLookahead;
        private const int ChainHashBits = 15;

        private readonly ReadOnlySpan<byte> _data = data;
        private readonly int[] _head = NewHead();
        private readonly int[] _prev = new int[WindowSize];
        private int _inserted;

        // Start of the buffered window. Positions at or before it have been forgotten, which includes position 0:
        // zlib uses a zero chain link to mean "no entry".
        private int _base;

        private static int[] NewHead()
        {
            int[] head = new int[1 << ChainHashBits];
            Array.Fill(head, -1);
            return head;
        }

        public int Encode(Span<byte> dst)
        {
            TokenWriter writer = new(dst);
            int s = 0;

            while (s < _data.Length)
            {
                (int length, int distance) = Find(s, MinMatch - 1);

                // Put the match off while the next position has a longer one.
                while (length >= MinMatch && length < MaxLazy && s + 1 < _data.Length)
                {
                    (int nextLength, int nextDistance) = Find(s + 1, length);
                    if (nextDistance == 0) break;

                    writer.Literal(_data[s++]);
                    (length, distance) = (nextLength, nextDistance);
                }

                if (length < MinMatch)
                {
                    writer.Literal(_data[s++]);
                }
                else
                {
                    writer.Match(length, distance);
                    s += length;
                }
            }

            return writer.Length;
        }

        // The longest match at pos that is longer than `beat`, nearest first. Distance 0 when there is none.
        private (int Length, int Distance) Find(int pos, int beat)
        {
            while (pos - _base >= SlideAt && Math.Min(_data.Length, _base + Buffered) - pos < MinLookahead)
                _base += WindowSize;

            InsertUpTo(pos);

            int limit = Math.Min(MaxMatch, _data.Length - pos);
            if (limit < MinMatch || beat >= limit) return default;

            ReadOnlySpan<byte> target = _data.Slice(pos, limit);
            int best = beat, bestDistance = 0;
            int candidate = _head[Hash(pos)];

            // The newest entry may be a whole window back; entries further down the chain must be nearer than that.
            int reach = WindowSize;

            while (candidate > _base && pos - candidate <= reach)
            {
                if (_data[candidate + best] == target[best])
                {
                    int length = _data[candidate..].CommonPrefixLength(target);
                    if (length > best)
                    {
                        best = length;
                        bestDistance = pos - candidate;
                        if (best == limit) break;
                    }
                }

                int next = _prev[candidate & (WindowSize - 1)];
                if (next >= candidate) break;
                candidate = next;
                reach = WindowSize - 1;
            }

            return bestDistance != 0 ? (best, bestDistance) : default;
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
            => (_data[pos] << 10 ^ _data[pos + 1] << 5 ^ _data[pos + 2]) & ((1 << ChainHashBits) - 1);
    }
}
