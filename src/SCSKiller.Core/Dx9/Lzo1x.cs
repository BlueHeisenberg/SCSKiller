namespace SCSKiller.Core.Dx9;

/// <summary>LZO1X decompression (lzo1x_decompress_safe's algorithm, from its format alone): Unreal Engine 3 compresses
/// package chunks with it (COMPRESS_LZO) on PC as on consoles. Every read and copy is bounds-checked: bad input throws
/// InvalidDataException, never reads or writes outside the spans.</summary>
public static class Lzo1x
{
    /// <summary>Decompresses <paramref name="src"/> into <paramref name="dst"/>; returns the bytes written. The input must
    /// end with the stream's end marker.</summary>
    public static int Decompress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        var z = new Lz(src, dst);
        int t = z.In();
        int state;   // 0: a literal run's token in t, 1: a match token in t, 2: t trailing literals, 3: the 3-byte match after a literal run, 4: a match done
        if (t > 17)
        {
            t -= 17;
            if (t < 4) state = 2;
            else { z.Literals(t); t = z.In(); state = t >= 16 ? 1 : 3; }
        }
        else state = 0;

        while (true)
        {
            if (state == 0)
            {
                // a literal run: 3 more than the token says
                if (t >= 16) { state = 1; continue; }
                z.Literals(z.Run(t, 15) + 3);
                t = z.In();
                state = t >= 16 ? 1 : 3;
                continue;
            }
            if (state == 3)
            {
                // after a literal run, a token under 16 is a 3-byte match within 2 KB + 1
                var back = 1 + 0x0800 + (t >> 2) + (z.In() << 2);
                z.Match(back, 3);
                state = 4;
                continue;
            }
            if (state == 1)
            {
                if (t >= 64)
                {
                    var back = 1 + ((t >> 2) & 7) + (z.In() << 3);
                    z.Match(back, (t >> 5) + 1);
                }
                else if (t >= 32)
                {
                    var len = z.Run(t & 31, 31) + 2;
                    int b0 = z.In(), b1 = z.In();
                    z.Match(1 + (b0 >> 2) + (b1 << 6), len);
                }
                else if (t >= 16)
                {
                    var high = (t & 8) << 11;
                    var len = z.Run(t & 7, 7) + 2;
                    int b0 = z.In(), b1 = z.In();
                    var back = high + (b0 >> 2) + (b1 << 6);
                    if (back == 0) return z.Op;   // the end marker; padding after it is the container's
                    z.Match(back + 0x4000, len);
                }
                else
                {
                    var back = 1 + (t >> 2) + (z.In() << 2);
                    z.Match(back, 2);
                }
                state = 4;
                continue;
            }
            if (state == 4)
            {
                // the low two bits of the match's token (M1, M2) or first offset byte (M3, M4): literals before the next token
                t = z.Back2() & 3;
                if (t == 0) { t = z.In(); state = 0; continue; }
                state = 2;
                continue;
            }
            // state 2: t trailing literals (1-3), then a match token
            z.Literals(t);
            t = z.In();
            state = 1;
        }
    }

    ref struct Lz(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        readonly ReadOnlySpan<byte> src = src;
        readonly Span<byte> dst = dst;
        int ip;
        public int Op { get; private set; }

        public byte In() => ip < src.Length ? src[ip++] : throw Bad("input overrun");

        public readonly int Back2() => ip >= 2 ? src[ip - 2] : throw Bad("input overrun");

        public void Literals(int n)
        {
            if (n < 0 || ip + n > src.Length || Op + n > dst.Length) throw Bad("literal run overrun");
            src.Slice(ip, n).CopyTo(dst[Op..]);
            ip += n;
            Op += n;
        }

        public void Match(int back, int n)
        {
            var from = Op - back;
            if (from < 0 || back <= 0) throw Bad("match before the start");
            if (Op + n > dst.Length) throw Bad("output overrun");
            for (var i = 0; i < n; i++) dst[Op + i] = dst[from + i];   // overlapping copies repeat, byte by byte
            Op += n;
        }

        /// <summary>A length continued by zero bytes, each adding 255, when its token bits are 0.</summary>
        public int Run(int t0, int bias)
        {
            if (t0 != 0) return t0;
            var n = 0;
            while (true)
            {
                var b = In();
                if (b != 0) return n + bias + b;
                n += 255;
                if (n > dst.Length) throw Bad("length overrun");
            }
        }
    }

    static InvalidDataException Bad(string why) => new($"bad LZO1X stream: {why}");
}
