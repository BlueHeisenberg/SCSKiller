namespace SCSKiller.Core.Dx9;

/// <summary>Finds the Direct3D 9 programs stored raw anywhere in some bytes: compiled effects (fx_2_0 .fxo, XNA's
/// uncompressed .xnb) keep their shaders as plain token streams, as do shader packages (Gamebryo's .sdp, Unreal Engine 3's
/// shader caches), GameMaker's data.win and exes and DLLs that link fxc's headers. A program starts with its version token
/// (bytes: minor, major, 0xFE or 0xFF, 0xFF) and is taken only when <see cref="Dx9Bytecode.Parse"/> reads it through its
/// end token.</summary>
public static class Dx9Carver
{
    public delegate void Found(int offset, Dx9Bytecode.Program program);

    /// <summary>Calls <paramref name="found"/> for each program in <paramref name="b"/>, in order, never for one inside another
    /// (a program's bytes are skipped once read). Returns how many were found.</summary>
    public static int Carve(ReadOnlySpan<byte> b, Found found)
    {
        var count = 0;
        for (var k = 3; k < b.Length;)
        {
            var i = b[k..].IndexOf((byte)0xFF);   // a version token's last byte
            if (i < 0) break;
            k += i;
            if (k >= 3 && b[k - 1] is 0xFE or 0xFF && b[k - 2] is >= 1 and <= 3 && b[k - 3] <= 4
                && Dx9Bytecode.Parse(b[(k - 3)..]) is { } p)
            {
                found(k - 3, p);
                count++;
                k += p.Length;   // past the program: k - 3 + length is its end, the next version token ends 3 bytes later at least
                continue;
            }
            k++;
        }
        return count;
    }
}
