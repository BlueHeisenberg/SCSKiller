using System;
using System.IO;
using System.Runtime.InteropServices;

/// <summary>Loads DXVK's d3d9.dll from the game's folder before XNA starts. XNA is in a folder of Windows' own and asks for
/// "d3d9.dll" by name: Windows looks beside XNA and in its own folders, never beside the game, but gives the one already
/// loaded, if any. The game's .exe.config names this class as its AppDomainManager, so .NET runs it before the game's first
/// line (SCSKiller.Core's Dx9Games).</summary>
public sealed class SCSKillerXna : AppDomainManager
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr LoadLibraryW(string path);

    public override void InitializeNewDomain(AppDomainSetup info)
    {
        try
        {
            var dll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "d3d9.dll");
            if (AppDomain.CurrentDomain.IsDefaultAppDomain() && File.Exists(dll)) LoadLibraryW(dll);
        }
        catch (Exception) { }   // without it the game runs on DirectX 9, as always
    }
}
