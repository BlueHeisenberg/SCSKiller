using System.Runtime.InteropServices;
using SCSKiller.Core.Games;
using SCSKiller.Core.Planning;
using SCSKiller.Core.Vendors;
using SCSKiller.Core.Warming;

namespace SCSKiller.Core.App;

public sealed partial class ScsKiller
{
    public static partial ScsKiller CreateDefault(Func<Game, bool>? only)
    {
        var vendor = DetectGpu();
        var steam = SteamSource.Root();
        var k = new ScsKiller([new SteamSource(), new EpicSource(), new XboxSource(), new GogSource(), new UbisoftSource(), new BattleNetSource(), new PurpleSource(), new HoYoPlaySource(), new GryphlineSource(), new WeGameSource(), new EaSource(), new GaijinSource(), new RiotSource(),
                new ManualSource(new AppStore(AppStore.DefaultDir))],
            vendor, DefaultReaders(), new Planner(Path.Combine(AppStore.DefaultDir, "packs"), SharedPackDir(AppStore.DefaultDir, vendor.Vendor)), new Warmer(vendor),
            AppStore.DefaultDir, NativeTools.Find("d3d12.dll"), only) { Adapters = GpuBackends.Adapters, AgsDll = NativeTools.Find("scskiller_ags.dll"), SteamRoot = steam };
        k.RedetectGpu();   // DriverId from DXGI before anything compares it
        return k;
    }

    // Another warm can exit and remove its staged exe during OurCopy. Check the list again without opening the process.
    partial void ExitedNow(int pid, bool mayBeStaged, ref bool exited)
    {
        if (!mayBeStaged) return;
        try
        {
            var now = Processes(true);
            exited = now.Count > 0 && !now.Any(p => p.Pid == pid);
        }
        catch (System.ComponentModel.Win32Exception) { }   // can't confirm exit: still count it
    }

    private static partial string LedgerText(string ledgerDir) => Path.GetFullPath(ledgerDir);

    internal static partial void WriteKey(string temp, string text) => File.WriteAllText(temp, text);

    internal static partial byte[] ReadKey(string file) => File.ReadAllBytes(file);

    private static partial string RootIni(string here, string install) => Path.GetRelativePath(here, install);

    private static partial string RootFolder(string here, string root) => Path.GetFullPath(Path.Combine(here, root));

    private static partial bool RootNames(string here, string root, string install) => true;

    // a drive letter names the drive of all three
    private static partial bool OnFixedDrive(string root, string apps, string exeDir) =>
        Path.GetPathRoot(root) is { Length: 3 } drive && new DriveInfo(drive) is { DriveType: DriveType.Fixed, IsReady: true };

    private static partial bool BackgroundBegin() => SetThreadPriority(GetCurrentThread(), 0x00010000);   // THREAD_MODE_BACKGROUND_BEGIN; fails when already in it

    private static partial void BackgroundEnd() => SetThreadPriority(GetCurrentThread(), 0x00020000);

    [DllImport("kernel32.dll")] static extern bool SetThreadPriority(nint thread, int priority);
    [DllImport("kernel32.dll")] static extern nint GetCurrentThread();

    private static partial bool Linked(string path) => new FileInfo(path).LinkTarget != null;

    private static partial Microsoft.Win32.SafeHandles.SafeFileHandle? OpenToDelete(string path, string dir)
    {
        const uint Delete = 0x00010000, Read = 0x80000000, OpenExisting = 3;
        var h = CreateFileW(path, Delete | Read, 0, 0, OpenExisting, 0, 0);
        if (!h.IsInvalid) return h;
        var (error, hr) = (Marshal.GetLastWin32Error(), Marshal.GetHRForLastWin32Error());
        h.Dispose();
        if (error is 2 or 3) return null;   // not there
        throw new IOException($"couldn't open the {LedgerStamp} in {dir}", hr);
    }

    private static partial HeldInbox? HoldInbox(string dir, string final)
    {
        if (Vendors.Wine.Running) return Directory.Exists(dir) ? new(dir, final, dir, null) : null;   // Wine's sharing holds only within its server
        // no delete sharing, with an access that takes part in it: while it's held nothing renames or replaces it, nor one above it
        var h = CreateFileW(dir, 0x00010000 /* DELETE */ | 0x81 /* FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES */, 3 /* FILE_SHARE_READ | WRITE */, 0, 3 /* OPEN_EXISTING */,
            0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */ | 0x00200000 /* FILE_FLAG_OPEN_REPARSE_POINT */, 0);
        if (h.IsInvalid)
        {
            var (error, hr) = (Marshal.GetLastWin32Error(), Marshal.GetHRForLastWin32Error());
            h.Dispose();
            if (error is 2 or 3) return null;   // not there
            throw new IOException($"couldn't open {dir}", hr);
        }
        var tag = new byte[8];
        if (!GetFileInformationByHandleEx(h, 9 /* FileAttributeTagInfo */, tag, tag.Length) || (BitConverter.ToUInt32(tag, 0) & 0x400) != 0
            || GameFiles.FinalPath(h) is not { } at || !at.Equals(final, StringComparison.Ordinal))
        {
            h.Dispose();
            throw new IOException($"{dir} is a link or isn't {final}");
        }
        return new(dir, final, at, h);
    }

    private static partial void DeleteHeld(HeldInbox inbox)
    {
        if (inbox.Handle is not { } h)
        {
            foreach (var f in Directory.EnumerateFiles(inbox.Path)) File.Delete(f);
            Directory.Delete(inbox.Path, false);
            return;
        }
        foreach (var f in Directory.EnumerateFiles(inbox.Path)) DeleteIfOurs(f, (_, _) => true);   // the held folder's final path: nothing on it can change
        byte delete = 1;   // gone when the held handle closes; refused while anything is left in it
        if (!SetFileInformationByHandle(h, 4 /* FileDispositionInfo */, ref delete, 1))
            throw new IOException($"couldn't delete {inbox.Dir}", Marshal.GetHRForLastWin32Error());
    }

    private static partial void DeleteOpen(Microsoft.Win32.SafeHandles.SafeFileHandle h, string path, string dir)
    {
        byte delete = 1;
        if (!SetFileInformationByHandle(h, 4 /* FileDispositionInfo */, ref delete, 1))
            throw new IOException($"couldn't delete the {LedgerStamp} in {dir}", Marshal.GetHRForLastWin32Error());
    }

    private static partial bool DeleteIfOurs(string path, Func<Microsoft.Win32.SafeHandles.SafeFileHandle, long, bool> ours)
    {
        // DELETE | GENERIC_READ, no sharing, FILE_FLAG_OPEN_REPARSE_POINT: the link itself, never its target
        using var h = CreateFileW(path, 0x00010000 | 0x80000000, 0, 0, 3 /* OPEN_EXISTING */, 0x00200000, 0);
        if (h.IsInvalid)
        {
            var (error, hr) = (Marshal.GetLastWin32Error(), Marshal.GetHRForLastWin32Error());
            if (error is 2 or 3) return false;   // not there
            throw new IOException($"couldn't open {path}", hr);
        }
        var (tag, standard) = (new byte[8], new byte[24]);
        if (!GetFileInformationByHandleEx(h, 9 /* FileAttributeTagInfo */, tag, tag.Length) || !GetFileInformationByHandleEx(h, 1 /* FileStandardInfo */, standard, standard.Length))
            throw new IOException($"couldn't read {path}'s attributes", Marshal.GetHRForLastWin32Error());
        if ((BitConverter.ToUInt32(tag, 0) & 0x400) != 0 || BitConverter.ToUInt32(standard, 16) != 1)   // a reparse point, or a hard link's other name
            throw new IOException(path + LinkRefused);
        if (!ours(h, RandomAccess.GetLength(h))) return false;
        byte delete = 1;
        if (!SetFileInformationByHandle(h, 4 /* FileDispositionInfo */, ref delete, 1))
            throw new IOException($"couldn't delete {path}", Marshal.GetHRForLastWin32Error());
        return true;
    }

    private static partial (Microsoft.Win32.SafeHandles.SafeFileHandle Pin, string Final)? PinFolder(string dir)
    {
        if (Vendors.Wine.Running) return null;   // Wine's sharing holds only within its server, and it unlinks by path
        // no delete sharing, with an access that takes part in it (listing): while it's held nothing renames or replaces the
        // folder, nor one above it
        var h = Open(dir, 0x81 /* FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES */, 3 /* FILE_SHARE_READ | WRITE */, 0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */);
        if (h == null) return null;
        if (GameFiles.FinalPath(h) is not { } final)
        {
            h.Dispose();
            throw new IOException($"{dir} can't be resolved");
        }
        return (h, final);
    }

    // FILE_ID_INFO: the volume serial and the 128-bit file id
    private static partial string? PinnedId(Microsoft.Win32.SafeHandles.SafeFileHandle pin)
    {
        var id = new byte[24];
        return GetFileInformationByHandleEx(pin, 0x12 /* FileIdInfo */, id, id.Length) ? Convert.ToHexString(id) : null;
    }

    private static partial byte[]? ReadPinned((Microsoft.Win32.SafeHandles.SafeFileHandle Pin, string Final) folder, string path, int max)
    {
        using var h = Open(path, 0x80000000 /* GENERIC_READ */, 1 /* FILE_SHARE_READ */, 0);
        if (h == null || !string.Equals(Path.GetDirectoryName(GameFiles.FinalPath(h)), folder.Final, StringComparison.Ordinal)) return null;
        return ReadAll(h, max);
    }

    static byte[]? ReadAll(Microsoft.Win32.SafeHandles.SafeFileHandle h, int max)
    {
        var length = RandomAccess.GetLength(h);
        if (length > max) return null;
        var bytes = new byte[length];
        for (int n, at = 0; at < bytes.Length; at += n)
            if ((n = RandomAccess.Read(h, bytes.AsSpan(at), at)) == 0) return null;
        return bytes;
    }

    private static partial void ReplacePinned((Microsoft.Win32.SafeHandles.SafeFileHandle Pin, string Final) folder, string name, byte[] was, byte[] text)
    {
        var path = Path.Combine(folder.Final, name);
        // shared for delete alone: nothing writes it meanwhile, and the POSIX rename below may replace it while it's open
        var old = Open(path, 0x00010000 /* DELETE */ | 0x80000000 /* GENERIC_READ */, 4 /* FILE_SHARE_DELETE */, 0) ?? throw new IOException($"{path} is gone");
        using var temp = CreateFileW($"{path}.{Guid.NewGuid():N}", 0x40000000 /* GENERIC_WRITE */ | 0x00010000 /* DELETE */, 0, 0, 1 /* CREATE_NEW */, 0x00200000 /* FILE_FLAG_OPEN_REPARSE_POINT */, 0);
        try
        {
            if (temp.IsInvalid) throw new IOException($"couldn't write beside {path}", Marshal.GetHRForLastWin32Error());
            try
            {
                if (!string.Equals(Path.GetDirectoryName(GameFiles.FinalPath(old)), folder.Final, StringComparison.Ordinal) || ReadAll(old, 1 << 16) is not { } now || !now.AsSpan().SequenceEqual(was))
                    throw new IOException($"{path} changed meanwhile: left as it is");
                if (!string.Equals(Path.GetDirectoryName(GameFiles.FinalPath(temp)), folder.Final, StringComparison.Ordinal)) throw new IOException($"{path}'s temp file isn't in {folder.Final}");
                RandomAccess.Write(temp, text, 0);
                if (RenameOver(temp, path, 0x1 | 0x2 /* FILE_RENAME_FLAG_REPLACE_IF_EXISTS | POSIX_SEMANTICS */, ex: true)) return;
                // a file system without POSIX renames (FAT32, exFAT) replaces only a file no handle holds
                old.Dispose();
                if (!RenameOver(temp, path, 1, ex: false)) throw new IOException($"couldn't replace {path}", Marshal.GetHRForLastWin32Error());
            }
            catch
            {
                byte delete = 1;
                if (!temp.IsInvalid) SetFileInformationByHandle(temp, 4 /* FileDispositionInfo */, ref delete, 1);
                throw;
            }
        }
        finally { old.Dispose(); }
    }

    // FILE_RENAME_INFO: ReplaceIfExists (FileRenameInfo) or Flags (FileRenameInfoEx), no RootDirectory, the name's length in bytes, the name
    static bool RenameOver(Microsoft.Win32.SafeHandles.SafeFileHandle h, string target, uint flags, bool ex)
    {
        target = target.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + target[2..] : @"\\?\" + target;
        var info = new byte[2 * IntPtr.Size + 4 + (target.Length + 1) * 2];
        BitConverter.TryWriteBytes(info.AsSpan(0, 4), flags);
        BitConverter.TryWriteBytes(info.AsSpan(2 * IntPtr.Size), target.Length * 2);
        System.Text.Encoding.Unicode.GetBytes(target, info.AsSpan(2 * IntPtr.Size + 4));
        return SetFileInformationByHandle(h, ex ? 22 /* FileRenameInfoEx */ : 3 /* FileRenameInfo */, ref info[0], info.Length);
    }

    // a file or folder that is no reparse point and has one name; null when it isn't there
    static Microsoft.Win32.SafeHandles.SafeFileHandle? Open(string path, uint access, uint share, uint flags)
    {
        var h = CreateFileW(path, access, share, 0, 3 /* OPEN_EXISTING */, flags | 0x00200000 /* FILE_FLAG_OPEN_REPARSE_POINT */, 0);
        if (h.IsInvalid)
        {
            var (error, hr) = (Marshal.GetLastWin32Error(), Marshal.GetHRForLastWin32Error());
            h.Dispose();
            if (error is 2 or 3) return null;   // not there
            throw new IOException($"couldn't open {path}", hr);
        }
        var (tag, standard) = (new byte[8], new byte[24]);
        if (!GetFileInformationByHandleEx(h, 9 /* FileAttributeTagInfo */, tag, tag.Length) || !GetFileInformationByHandleEx(h, 1 /* FileStandardInfo */, standard, standard.Length)
            || (BitConverter.ToUInt32(tag, 0) & 0x400) != 0   // any reparse point: a link's target may be outside the folder
            || (flags & 0x02000000) == 0 && BitConverter.ToUInt32(standard, 16) != 1)   // a file's NumberOfLinks: a hard link's other name
        {
            h.Dispose();
            throw new IOException($"{path} is a link: left as it is");
        }
        return h;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(Microsoft.Win32.SafeHandles.SafeFileHandle file, int infoClass, byte[] info, int size);

    private static partial bool Alive(OfflineSession s)
    {
        if (s.Pid == 0) return false;
        using var h = OpenProcess(Synchronize | QueryLimitedInformation, false, s.Pid);
        return !h.IsInvalid && GetProcessTimes(h, out var created, out _, out _, out _) && created == s.Started && WaitForSingleObject(h, 0) == WaitTimeout;
    }

    /// <summary>The logon entry's value name and command: "!" defers Windows' deletion of it until the command has run.</summary>
    internal static (string Name, string Command) RunOnceEntry(string gameId, string exe) =>
        ($"!SCSKiller offline cleanup {gameId}", $"\"{exe}\" {CleanupArg} \"{gameId}\"");

    private static partial void RunOnce(string gameId, string? exe)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\RunOnce");
            var (name, command) = RunOnceEntry(gameId, exe ?? "");
            if (exe != null) key.SetValue(name, command);
            else if (key.GetValue(name) != null) key.DeleteValue(name, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, int infoClass, ref byte info, int size);

    private static partial string? CpuModel()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        return CpuName(key?.GetValue("ProcessorNameString") as string);
    }

    // https://learn.microsoft.com/windows/apps/develop/smart-app-control/test-your-app-with-smart-app-control
    private static partial int? SmartAppControlState()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\CI\Policy");
            return key?.GetValue("VerifiedAndReputablePolicyState") as int?;
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static partial TimeSpan UserIdleTime()
    {
        var info = new LastInputInfo { Size = 8 };
        // No input info (not an interactive session): don't hold background work back forever; games still pause it.
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time)) : TimeSpan.MaxValue;
    }

    struct LastInputInfo { public uint Size, Time; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInputInfo info);

    private static partial string? ThisAppProgram() => Environment.ProcessPath;

    public static partial string? StartApp(params string[] args)
    {
        if (ScheduledTask.AppExe() is not { } app) return null;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(app, args) { UseShellExecute = false })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { return null; }
        return app;
    }
}
