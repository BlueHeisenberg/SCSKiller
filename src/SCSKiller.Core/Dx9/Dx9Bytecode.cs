using System.Buffers.Binary;

namespace SCSKiller.Core.Dx9;

/// <summary>Direct3D 9 shader bytecode: the token stream CreateVertexShader / CreatePixelShader take (vs_1_1 to vs_3_0,
/// ps_1_1 to ps_3_0), with no container around it. A version token (0xFFFE0000 | major &lt;&lt; 8 | minor for a VS,
/// 0xFFFF.... for a PS), instructions, and the end token 0x0000FFFF. An instruction token has its opcode in bits 0-15 and bit 31
/// clear; from shader model 2 its bits 24-27 count the tokens that follow it, before that the opcode alone says (the table
/// below, as the runtime's validator and Wine's sm1 reader count them). Parameter tokens have bit 31 set; a parameter with
/// relative addressing (bit 13) is followed by an address token from shader model 2. DEF, DEFI and DEFB carry raw values.
/// Comment tokens (0xFFFE, length in bits 16-30) hold the constant table (CTAB) and other data and are skipped.
/// <see cref="Parse"/> is strict, so carving it out of arbitrary bytes (<see cref="Dx9Carver"/>) has no false matches in
/// practice: a version token, only known opcodes for the stage and model, every parameter token marked as one, the exact
/// token count of each instruction, and the end token.</summary>
public static class Dx9Bytecode
{
    public const uint EndToken = 0x0000FFFF;
    const int Comment = 0xFFFE, Phase = 0xFFFD, Dcl = 31, Def = 81, DefI = 48, DefB = 47, Tex = 66, TexCoord = 64, SinCos = 37, Sgn = 34;

    /// <summary>The longest program read (4 MB): fxc's own limit for SM 3 is far below.</summary>
    public const int MaxBytes = 4 << 20;

    /// <summary>D3DDECLUSAGE by value: the semantic a DCL names.</summary>
    public static readonly string[] Usages = ["POSITION", "BLENDWEIGHT", "BLENDINDICES", "NORMAL", "PSIZE", "TEXCOORD", "TANGENT",
        "BINORMAL", "TESSFACTOR", "POSITIONT", "COLOR", "FOG", "DEPTH", "SAMPLE"];

    /// <summary>D3DSHADER_PARAM_REGISTER_TYPE values the parser looks at.</summary>
    public const int RegTemp = 0, RegInput = 1, RegConst = 2, RegTexture = 3, RegOutput = 6, RegConstInt = 7, RegSampler = 10, RegConstBool = 14,
        RegMisc = 17, MaxRegType = 19;

    /// <summary>One DCL: the usage and index of an input or output register (shader model 3's outputs too), or a sampler's
    /// texture type (D3DSAMPLER_TEXTURE_TYPE: 2 2D, 3 cube, 4 volume).</summary>
    public sealed record Decl(int Usage, int UsageIndex, int RegType, int Register, int Mask, int TextureType);

    /// <summary>A program read by <see cref="Parse"/>: <paramref name="Length"/> bytes from its version token through its end token,
    /// <paramref name="Instructions"/> the instructions it runs (no DCL, DEF, NOP or comment; never 0).</summary>
    public sealed record Program(Stage Stage, int Major, int Minor, int Length, IReadOnlyList<Decl> Decls, int Instructions)
    {
        /// <summary>"vs_3_0", "ps_2_x" (minor 1: the 2_a, 2_b and 2_x profiles all write 2.1), "ps_1_4".</summary>
        public string Model => $"{(Stage == Stage.Vertex ? "vs" : "ps")}_{Major}_{(Major == 2 && Minor == 1 ? "x" : Minor.ToString())}";

        public IEnumerable<Decl> Inputs => Decls.Where(d => d.RegType == RegInput || Stage == Stage.Pixel && Major < 3 && d.RegType == RegTexture);
        public IEnumerable<Decl> Outputs => Decls.Where(d => d.RegType == RegOutput);
        public IEnumerable<Decl> Samplers => Decls.Where(d => d.RegType == RegSampler);
    }

    /// <summary>The stage and model of a version token; false when it is none of vs_1_0-vs_3_0, ps_1_0-ps_3_0.</summary>
    public static bool IsVersion(uint token, out Stage stage, out int major, out int minor)
    {
        major = (int)(token >> 8) & 0xFF;
        minor = (int)token & 0xFF;
        stage = (token >> 16) switch { 0xFFFE => Stage.Vertex, 0xFFFF => Stage.Pixel, _ => 0 };
        if (stage == 0) return false;
        return stage == Stage.Vertex
            ? major == 1 && minor <= 1 || major == 2 && minor <= 1 || major == 3 && minor == 0
            : major == 1 && minor <= 4 || major == 2 && minor <= 1 || major == 3 && minor == 0;
    }

    // Parameter tokens of each opcode (destination + sources) as shader model 1 encodes them, -1: no such opcode.
    // Shader model 2 and 3 differ only where noted in Counts.
    static readonly sbyte[] Params =
    [
        /*  0 */ 0, 2, 3, 3, 4, 3, 2, 2, 3, 3,   // nop mov add sub mad mul rcp rsq dp3 dp4
        /* 10 */ 3, 3, 3, 3, 2, 2, 2, 3, 4, 2,   // min max slt sge exp log lit dst lrp frc
        /* 20 */ 3, 3, 3, 3, 3, 1, 2, 2, 0, 0,   // m4x4 m4x3 m3x4 m3x3 m3x2 call callnz loop ret endloop
        /* 30 */ 1, 2, 3, 3, 4, 2, 2, 4, 1, 0,   // label dcl pow crs sgn abs nrm sincos rep endrep
        /* 40 */ 1, 2, 0, 0, 0, 2, 2, 2, 5, -1,  // if ifc else endif break breakc mova defb defi
        /* 50 */ -1, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        /* 60 */ -1, -1, -1, -1, 1, 1, 1, 2, 2, 2,   // texcoord texkill tex texbem texbeml texreg2ar
        /* 70 */ 2, 2, 2, 2, 2, -1, 3, 2, 2, 2,  // texreg2gb texm3x2pad texm3x2tex texm3x3pad texm3x3tex - texm3x3spec texm3x3vspec expp logp
        /* 80 */ 4, 5, 2, 2, 2, 2, 2, 1, 4, 3,   // cnd def texreg2rgb texdp3tex texm3x2depth texdp3 texm3x3 texdepth cmp bem
        /* 90 */ 4, 2, 2, 5, 3, 3, 1,            // dp2add dsx dsy texldd setp texldl breakp
    ];

    // vs_1_1's instruction set, and ps_1_x's (texcrd and texld are texcoord and tex in ps_1_4)
    static readonly HashSet<int> Vs1 = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 19, 20, 21, 22, 23, 24, Dcl, 78, 79, Def];
    static readonly HashSet<int> Ps1 = [0, 1, 2, 3, 4, 5, 8, 9, 18, 80, Def, 88, 89, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 76, 77, 82, 83, 84, 85, 86, 87, Phase];
    // the tex* instructions only shader model 1 has
    static readonly HashSet<int> Ps1Only = [64, 67, 68, 69, 70, 71, 72, 73, 74, 76, 77, 82, 83, 84, 85, 86, 87, 89, Phase];
    // pixel-shader-only instructions of shader model 2 and 3
    static readonly HashSet<int> PsOnly = [65, Tex, 80, 88, 90, 91, 92, 93];

    /// <summary>The parameter counts an instruction may have: sgn and sincos took two scratch registers before shader model 3.</summary>
    static bool Counts(int op, Stage stage, int major, int minor, int n)
    {
        if (major == 1)
        {
            if (stage == Stage.Pixel && minor == 4 && op is TexCoord or Tex) return n == 2;
            return op < Params.Length ? n == Params[op] : op == Phase && n == 0;
        }
        return op switch
        {
            Tex => n == 3,   // texld dst, coord, sampler
            SinCos => n == (major == 2 ? 4 : 2) || n == 2 || n == 4,
            Sgn => n == 4 || n == 2,
            _ => op < Params.Length && n == Params[op],
        };
    }

    static bool Known(int op, Stage stage, int major)
    {
        if (major == 1) return (stage == Stage.Vertex ? Vs1 : Ps1).Contains(op);
        if (op >= Params.Length || Params[op] < 0 || Ps1Only.Contains(op)) return false;
        return stage == Stage.Pixel || !PsOnly.Contains(op) && op != TexCoord;
    }

    static uint U(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);

    static int RegType(uint t) => (int)((t >> 28) & 7 | (t >> 8) & 0x18);

    /// <summary>The program that starts at the first byte of <paramref name="b"/>, null when the bytes there aren't one.</summary>
    public static Program? Parse(ReadOnlySpan<byte> b)
    {
        if (b.Length < 12 || !IsVersion(U(b, 0), out var stage, out var major, out var minor)) return null;
        var decls = new List<Decl>();
        int at = 4, instructions = 0, limit = Math.Min(b.Length, MaxBytes) & ~3;
        while (at + 4 <= limit)
        {
            var t = U(b, at);
            at += 4;
            if (t == EndToken)
                return instructions == 0 ? null : new Program(stage, major, minor, at, decls, instructions);
            if ((t & 0x80000000) != 0 || (t & 0x20000000) != 0) return null;   // a parameter token, or the reserved bit
            var op = (int)(t & 0xFFFF);
            if (op == Comment)
            {
                var n = (int)((t >> 16) & 0x7FFF);
                if (at + 4L * n > limit) return null;
                at += 4 * n;
                continue;
            }
            if (!Known(op, stage, major)) return null;
            var predicated = major >= 2 && (t & 0x10000000) != 0;
            if (major >= 2 ? (t & 0x40000000) != 0 : (t & 0x10000000) != 0) return null;   // co-issue is shader model 1's, predication 2's and 3's
            if (op is Def or DefI or DefB)
            {
                var n = op == DefB ? 2 : 5;
                if (major >= 2 && ((t >> 24) & 0xF) != n || at + 4 * n > limit) return null;
                var dst = U(b, at);
                if ((dst & 0x80000000) == 0 || RegType(dst) != (op == Def ? RegConst : op == DefI ? RegConstInt : RegConstBool)) return null;
                at += 4 * n;
                continue;
            }
            if (op == Dcl)
            {
                if (major >= 2 && ((t >> 24) & 0xF) != 2 || at + 8 > limit) return null;
                uint usage = U(b, at), reg = U(b, at + 4);
                if ((usage & 0x80000000) == 0 || (reg & 0x80000000) == 0 || RegType(reg) > MaxRegType) return null;
                var type = RegType(reg);
                decls.Add(new Decl((int)(usage & 0x1F), (int)(usage >> 16) & 0xF, type, (int)(reg & 0x7FF), (int)(reg >> 16) & 0xF,
                    type == RegSampler ? (int)(usage >> 27) & 0xF : 0));
                at += 8;
                continue;
            }
            if (op is not (0 or Phase)) instructions++;   // a program of nops alone is a few stray bytes (12 of them, in practice), not a shader
            if (major == 1)
            {
                // no length field before shader model 2 (an assembler that sets it must agree): the opcode's own count,
                // relative addressing implicit (a0.x)
                var n = stage == Stage.Pixel && minor == 4 && op is TexCoord or Tex ? 2 : op == Phase ? 0 : Params[op];
                if ((t >> 24 & 0xF) is var stated && stated != 0 && stated != n || at + 4 * n > limit) return null;
                for (var i = 0; i < n; i++)
                    if ((U(b, at + 4 * i) & 0x80000000) == 0 || RegType(U(b, at + 4 * i)) > MaxRegType) return null;
                at += 4 * n;
                continue;
            }
            var length = (int)(t >> 24) & 0xF;
            if (at + 4 * length > limit) return null;
            int primary = 0, end = at + 4 * length;
            for (var p = at; p < end; p += 4)
            {
                var param = U(b, p);
                if ((param & 0x80000000) == 0 || RegType(param) > MaxRegType) return null;
                primary++;
                if ((param & 0x2000) == 0) continue;
                // relative addressing: the address register token follows
                p += 4;
                if (p >= end || (U(b, p) & 0x80000000) == 0) return null;
            }
            if (!Counts(op, stage, major, minor, primary - (predicated ? 1 : 0))) return null;
            at = end;
        }
        return null;
    }

    /// <summary>The token stream as the index knows it: its stage, model, size, inputs (shader model 3 outputs too) and samplers.
    /// <paramref name="sha1"/>: lowercase hex SHA-1 of the program's bytes.</summary>
    public static ShaderInfo Info(Program p, string sha1)
    {
        // before shader model 3 a pixel shader's inputs are fixed registers: t# texture coordinates, v# colours
        SigElement Sig(Decl d) => p.Stage == Stage.Pixel && p.Major < 3
            ? new(d.RegType == RegTexture ? "TEXCOORD" : "COLOR", d.Register, d.Register, (byte)d.Mask, 0, 3)
            : new(d.Usage < Usages.Length ? Usages[d.Usage] : $"USAGE{d.Usage}", d.UsageIndex, d.Register, (byte)d.Mask, 0, 3);
        var samplers = p.Samplers.Select(s => new Binding("sampler", 0, s.Register, 1)).ToList();
        return new ShaderInfo(sha1, p.Stage, p.Model, p.Length, new ResourceCounts(0, 0, 0, samplers.Count), samplers,
            p.Inputs.Select(Sig).ToList(), p.Outputs.Select(Sig).ToList());
    }
}
