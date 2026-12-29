using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentMonitor.Core;

public static class ProcessSnapshot
{
    public static void Populate(ProcessTracker tracker)
    {
        using var snapshot = Native.CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var entry = new Native.ProcessEntry { Size = (uint)Marshal.SizeOf<Native.ProcessEntry>() };
        if (!Native.Process32FirstW(snapshot, ref entry)) return;
        do
        {
            var info = Get((int)entry.Pid);
            // An inaccessible start time must not be fabricated as an older lifetime.
            if (info.StartUtc is { } start) tracker.Add((int)entry.Pid, (int)entry.ParentPid, start, info.Image);
        } while (Native.Process32NextW(snapshot, ref entry));
    }

    public static (string Image, long? StartUtc) Get(int pid)
    {
        using var handle = Native.OpenProcess(0x1000, false, pid);
        if (handle.IsInvalid) return ("", null);
        var text = new StringBuilder(32768);
        var length = text.Capacity;
        var image = Native.QueryFullProcessImageNameW(handle, 0, text, ref length) ? text.ToString() : "";
        long? start = Native.GetProcessTimes(handle, out var creation, out _, out _, out _)
            ? new DateTimeOffset(DateTime.FromFileTimeUtc(creation)).ToUnixTimeMilliseconds() : null;
        return (image, start);
    }
}

public sealed class VolumeResolver
{
    private readonly string cDevice;
    private readonly List<(string Device, string Drive)> drives = [];
    private readonly Dictionary<string, (FileSnapshot Snapshot, long Cached)> cache = new(StringComparer.OrdinalIgnoreCase);

    public VolumeResolver()
    {
        for (var letter = 'A'; letter <= 'Z'; letter++)
        {
            var text = new StringBuilder(1024);
            if (Native.QueryDosDeviceW($"{letter}:", text, text.Capacity) != 0) drives.Add((text.ToString(), $"{letter}:"));
        }
        cDevice = drives.FirstOrDefault(d => d.Drive == "C:").Device
            ?? throw new InvalidOperationException("无法确定 C 盘的实际卷。");
        drives.Sort((a, b) => b.Device.Length.CompareTo(a.Device.Length));
    }

    public FileSnapshot Inspect(string inputPath, bool useShortCache = false)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var path = ToDos(inputPath);
        if (useShortCache && cache.TryGetValue(path, out var cached) && now - cached.Cached < 250) return cached.Snapshot;
        var snapshot = Read(path, now);
        if (cache.Count > 50_000) cache.Clear();
        cache[path] = (snapshot, now);
        return snapshot;
    }

    private FileSnapshot Read(string path, long now)
    {
        if (!Path.IsPathFullyQualified(path)) return new(path, false, "卷未确认", path, null, null, false, false, now);
        using (var handle = Open(path))
        {
            if (!handle.IsInvalid && Native.GetFileInformationByHandle(handle, out var info))
            {
                var finalNt = FinalName(handle);
                var canonical = string.IsNullOrEmpty(finalNt) ? path : ToDos(finalNt);
                var onC = IsC(finalNt);
                var id = $"{info.VolumeSerial:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
                var size = ((long)info.SizeHigh << 32) | info.SizeLow;
                var creation = ((long)info.CreationHigh << 32) | info.CreationLow;
                return new(canonical, onC, string.IsNullOrEmpty(finalNt) ? "卷未确认" : "文件句柄解析", id,
                    size, creation > 0 ? new DateTimeOffset(DateTime.FromFileTimeUtc(creation)).ToUnixTimeMilliseconds() : null,
                    true, (info.Attributes & 0x10) != 0, now);
            }
        }
        // Deleted or inaccessible files: resolve an existing ancestor instead of trusting
        // a drive-letter prefix. This follows C→D and D→C directory junctions.
        var parent = Path.GetDirectoryName(path);
        for (var depth = 0; !string.IsNullOrEmpty(parent) && depth < 128; depth++)
        {
            using var handle = Open(parent);
            if (!handle.IsInvalid)
            {
                var nt = FinalName(handle);
                if (!string.IsNullOrEmpty(nt))
                {
                    var canonical = ToDos(nt).TrimEnd('\\') + "\\" + path[parent.Length..].TrimStart('\\');
                    return new(canonical, IsC(nt), "现存上级目录解析（元数据缺失）", canonical.ToUpperInvariant(), null, null, false, false, now);
                }
            }
            var next = Path.GetDirectoryName(parent.TrimEnd('\\'));
            if (next == parent) break;
            parent = next;
        }
        return new(path, false, "卷未确认", path, null, null, false, false, now);
    }

    private bool IsC(string nt) => nt.Equals(cDevice, StringComparison.OrdinalIgnoreCase) || nt.StartsWith(cDevice + "\\", StringComparison.OrdinalIgnoreCase);
    private static SafeFileHandle Open(string path) => Native.CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
    private static string FinalName(SafeFileHandle handle)
    {
        var text = new StringBuilder(1024);
        var length = Native.GetFinalPathNameByHandleW(handle, text, (uint)text.Capacity, 2);
        if (length >= text.Capacity)
        {
            text.EnsureCapacity((int)length + 1);
            length = Native.GetFinalPathNameByHandleW(handle, text, (uint)text.Capacity, 2);
        }
        return length == 0 ? "" : text.ToString();
    }

    public string ToDos(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path[4..];
        if (path.StartsWith(@"\??\", StringComparison.Ordinal)) return path[4..];
        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            return Environment.GetFolderPath(Environment.SpecialFolder.Windows) + path[11..];
        foreach (var mapping in drives)
            if (path.StartsWith(mapping.Device + "\\", StringComparison.OrdinalIgnoreCase)) return mapping.Drive + path[mapping.Device.Length..];
        return path;
    }
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct ProcessEntry
    {
        public uint Size, Usage, Pid;
        public UIntPtr Heap;
        public uint ModuleId, Threads, ParentPid;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Exe;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileInfo
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            VolumeSerial, SizeHigh, SizeLow, Links, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder image, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern uint QueryDosDeviceW(string device, StringBuilder target, int max);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder name, uint max, uint flags);
}
