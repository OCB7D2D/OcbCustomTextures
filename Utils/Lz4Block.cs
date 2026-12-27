using System;
using System.IO;

/// <summary>
/// Minimal encoder and decoder for the LZ4 block format, as the game ships no
/// LZ4 library. Only depends on the framework.
/// </summary>
public sealed class Lz4Block
{
    public const int MinMatch = 4;
    public const int MaxOffset = 65535;
    // The format wants the last bytes as literals, and no match starting close to the end
    public const int LastLiterals = 5;
    public const int MatchLimit = 12;
    public const int HashBits = 16;

    // Position + 1 of the last occurrence of a 4 byte sequence, 0 if none
    public readonly int[] table = new int[1 << HashBits];

    // Size of the output buffer needed for any input of this length
    public static int Bound(int length) => length + length / 255 + 16;

    // Returns the number of bytes written to `target`
    public int Encode(byte[] source, int length, byte[] target)
    {
        Array.Clear(table, 0, table.Length);
        int anchor = 0, position = 0, written = 0, misses = 0;
        while (position <= length - MatchLimit)
        {
            uint sequence = Read(source, position);
            int hash = (int)(sequence * 2654435761u >> (32 - HashBits));
            int match = table[hash] - 1;
            table[hash] = position + 1;
            if (match < 0 || position - match > MaxOffset || Read(source, match) != sequence)
            {
                // Skip faster through data that does not compress
                position += 1 + (misses++ >> 6);
                continue;
            }
            misses = 0;
            int count = MinMatch;
            while (position + count < length - LastLiterals && source[match + count] == source[position + count]) count++;
            WriteSequence(source, anchor, position - anchor, position - match, count, target, ref written);
            position += count;
            anchor = position;
        }
        WriteSequence(source, anchor, length - anchor, 0, 0, target, ref written);
        return written;
    }

    // `offset` 0 writes the closing sequence, which has literals only
    public static void WriteSequence(byte[] source, int literals, int literalCount,
        int offset, int matchCount, byte[] target, ref int written)
    {
        int extra = offset == 0 ? 0 : matchCount - MinMatch;
        target[written++] = (byte)(Math.Min(literalCount, 15) << 4 | Math.Min(extra, 15));
        WriteLength(literalCount, target, ref written);
        Buffer.BlockCopy(source, literals, target, written, literalCount);
        written += literalCount;
        if (offset == 0) return;
        target[written++] = (byte)offset;
        target[written++] = (byte)(offset >> 8);
        WriteLength(extra, target, ref written);
    }

    public static void WriteLength(int length, byte[] target, ref int written)
    {
        if (length < 15) return;
        for (length -= 15; length >= 255; length -= 255) target[written++] = 255;
        target[written++] = (byte)length;
    }

    public static uint Read(byte[] data, int at)
        => (uint)(data[at] | data[at + 1] << 8 | data[at + 2] << 16 | data[at + 3] << 24);

    // Fills exactly `length` bytes of `target`, or throws for damaged input
    public static void Decode(byte[] source, int sourceLength, byte[] target, int length)
    {
        int read = 0, written = 0;
        while (read < sourceLength)
        {
            int token = source[read++];
            int literals = ReadLength(token >> 4, source, sourceLength, ref read);
            if (literals > sourceLength - read || literals > length - written) throw Damaged();
            Buffer.BlockCopy(source, read, target, written, literals);
            read += literals;
            written += literals;
            if (read == sourceLength) break;
            if (sourceLength - read < 2) throw Damaged();
            int offset = source[read] | source[read + 1] << 8;
            read += 2;
            int count = ReadLength(token & 15, source, sourceLength, ref read) + MinMatch;
            if (offset == 0 || offset > written || count > length - written) throw Damaged();
            // A match may overlap its own output and then repeats it, so copy
            // what exists already, which doubles with every step
            int from = written - offset;
            while (count > 0)
            {
                int step = Math.Min(count, written - from);
                Buffer.BlockCopy(target, from, target, written, step);
                written += step;
                count -= step;
            }
        }
        if (written != length) throw Damaged();
    }

    public static int ReadLength(int length, byte[] source, int sourceLength, ref int read)
    {
        if (length != 15) return length;
        byte next;
        do
        {
            if (read >= sourceLength || length > int.MaxValue - 255) throw Damaged();
            next = source[read++];
            length += next;
        } while (next == 255);
        return length;
    }

    public static InvalidDataException Damaged()
        => new InvalidDataException("Damaged LZ4 block.");
}
