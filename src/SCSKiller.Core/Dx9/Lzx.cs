namespace SCSKiller.Core.Dx9;

/// <summary>LZX as XNA packs its .xnb content (a 64 KB window kept across frames of 32 KB; verbatim and aligned blocks).
/// InvalidDataException on data that isn't.</summary>
sealed class Lzx
{
    const int Main = 256 + 8 * 32, Lengths = 249;

    /// <summary>Canonical codes, the shortest first.</summary>
    sealed class Tree
    {
        readonly int[] count = new int[17];
        readonly ushort[] symbol = new ushort[Main];

        public void Make(ReadOnlySpan<byte> lengths)
        {
            Array.Clear(count);
            foreach (var l in lengths) count[l]++;
            count[0] = 0;
            Span<int> at = stackalloc int[18];
            for (var i = 1; i < 17; i++) at[i + 1] = at[i] + count[i];
            for (var i = 0; i < lengths.Length; i++) if (lengths[i] != 0) symbol[at[lengths[i]]++] = (ushort)i;
        }

        public int Next(Lzx z)
        {
            int code = 0, first = 0, index = 0;
            for (var l = 1; l < 17; l++)
            {
                code |= z.Bit();
                if (code - count[l] < first) return symbol[index + code - first];
                index += count[l];
                first = (first + count[l]) << 1;
                code <<= 1;
            }
            throw new InvalidDataException("LZX: bad code");
        }
    }

    readonly byte[] mainLengths = new byte[Main], lengthLengths = new byte[Lengths];
    readonly Tree main = new(), length = new(), aligned = new(), pre = new();
    int r0 = 1, r1 = 1, r2 = 1, left, type, held, have, p, end;
    bool started;
    byte[] src = [];

    int Bit()
    {
        if (have == 0)
        {
            if (p >= end + 8) throw new InvalidDataException("LZX: cut");
            held = p + 1 < end ? src[p] | src[p + 1] << 8 : 0;
            p += 2;
            have = 16;
        }
        return held >> --have & 1;
    }

    int Bits(int n) { var v = 0; while (n-- > 0) v = v << 1 | Bit(); return v; }

    void ReadLengths(byte[] l, int from, int to)
    {
        Span<byte> pl = stackalloc byte[20];
        for (var i = 0; i < 20; i++) pl[i] = (byte)Bits(4);
        pre.Make(pl);
        while (from < to)
        {
            int s = pre.Next(this), n = 1, v = 0;
            if (s == 17) n = Bits(4) + 4;
            else if (s == 18) n = Bits(5) + 20;
            else if (s == 19) { n = Bits(1) + 4; v = (l[from] + 17 - pre.Next(this)) % 17; }
            else v = (l[from] + 17 - s) % 17;
            for (; n > 0 && from < to; n--) l[from++] = (byte)v;
        }
    }

    /// <summary>One frame of <paramref name="packed"/> bytes at <paramref name="at"/>, decoded to <paramref name="size"/> bytes at
    /// <paramref name="o"/> of <paramref name="output"/>, which holds every earlier frame.</summary>
    public void Frame(byte[] data, int at, int packed, byte[] output, int o, int size)
    {
        (src, p, end, have) = (data, at, at + packed, 0);
        if (!started)
        {
            if (Bit() != 0) Bits(32);   // the x86 call translation's size: XNA's encoder doesn't use it
            started = true;
        }
        var stop = o + size;
        while (o < stop)
        {
            if (left == 0)
            {
                type = Bits(3);
                left = Bits(24);
                if (type is not (1 or 2) || left == 0) throw new InvalidDataException("LZX: bad block");
                if (type == 2)
                {
                    Span<byte> al = stackalloc byte[8];
                    for (var i = 0; i < 8; i++) al[i] = (byte)Bits(3);
                    aligned.Make(al);
                }
                ReadLengths(mainLengths, 0, 256);
                ReadLengths(mainLengths, 256, Main);
                main.Make(mainLengths);
                ReadLengths(lengthLengths, 0, Lengths);
                length.Make(lengthLengths);
            }
            var s = main.Next(this);
            if (s < 256) { output[o++] = (byte)s; left--; continue; }
            s -= 256;
            int l = s & 7, slot = s >> 3, d;
            if (l == 7) l += length.Next(this);
            l += 2;
            if (slot > 2)
            {
                int extra = slot < 4 ? 0 : (slot - 2) / 2, from = slot < 4 ? slot : 2 + (slot & 1) << slot / 2 - 1;
                d = type == 2 && extra >= 3 ? (Bits(extra - 3) << 3) + aligned.Next(this) : Bits(extra);
                d += from - 2;
                (r2, r1, r0) = (r1, r0, d);
            }
            else if (slot == 0) d = r0;
            else if (slot == 1) (d, r1, r0) = (r1, r0, r1);
            else (d, r2, r0) = (r2, r0, r2);
            if (d <= 0 || d > o || l > left || l > stop - o) throw new InvalidDataException("LZX: bad copy");
            for (var k = 0; k < l; k++, o++) output[o] = output[o - d];
            left -= l;
        }
    }
}
