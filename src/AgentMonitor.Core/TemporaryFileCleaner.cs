using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentMonitor.Core;

/// <summary>Manual, scan-authorized cleanup of this interactive user's local Temp files.</summary>
/// <remarks>Never called by the elevated collector. Child names are single components opened
/// relative to held parent handles, without following final reparse points. Physical paths
/// and identities are verified; deletion uses that same exclusively opened file handle.
/// There is intentionally no path-based deletion or compatibility fallback.</remarks>
public sealed class TemporaryFileCleaner
{
    private const int MaximumCandidates = 20_000, MaximumEntries = 100_000, MaximumDepth = 64;
    private readonly object gate = new();
    private readonly bool requireCVolume;
    private readonly Dictionary<string, Authorization> authorized = new(StringComparer.Ordinal);
    public string RootPath { get; }
    public bool IsSupported { get; }
    public string UnavailableReason { get; }

    public TemporaryFileCleaner() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp"), true) { }

    // The only alternative root is for the friend test assembly's D:\tmp fixtures.
    internal TemporaryFileCleaner(string root, bool requireCVolume)
    {
        this.requireCVolume = requireCVolume;
        try { RootPath = ValidateRoot(root, requireCVolume); }
        catch (ArgumentException ex) when (requireCVolume)
        { RootPath = ""; UnavailableReason = ex.Message; return; }
        UnavailableReason = SupportReason(requireCVolume);
        IsSupported = UnavailableReason.Length == 0;
    }

    /// <summary>Revokes a displayed scan when its cutoff or other UI conditions change.</summary>
    public void InvalidateScan() { lock (gate) authorized.Clear(); }

    /// <summary>Checks the root using read handles, without enumerating or deleting files.</summary>
    public void VerifyAvailability()
    {
        lock (gate) { EnsureSupported(); using var root = OpenRoot(); }
    }

    public CleanupScanResult Scan(DateTime cutoffUtc, CancellationToken token = default)
    {
        lock (gate)
        {
            // Even a failed or cancelled rescan revokes the previous selection.
            authorized.Clear();
            EnsureSupported();
            if (cutoffUtc.Kind != DateTimeKind.Utc || cutoffUtc > DateTime.UtcNow.AddDays(-1) ||
                cutoffUtc < DateTime.FromFileTimeUtc(0))
                throw new ArgumentException("清理截止时间必须是 UTC，且至少早于当前时间 24 小时。", nameof(cutoffUtc));
            token.ThrowIfCancellationRequested();
            using var root = OpenRoot();
            var state = new ScanState(cutoffUtc, token);
            var parents = root.Directories.Select(d => d.Stamp).ToList();
            Walk(root.Directories[^1], parents, 0, state);
            token.ThrowIfCancellationRequested();
            foreach (var entry in state.Authorizations) authorized.Add(entry.Candidate.Id, entry);
            return new(Array.AsReadOnly(state.Authorizations.Select(a => a.Candidate).ToArray()),
                state.Skipped, state.Truncated, cutoffUtc);
        }
    }

    public CleanupResult DeleteSelected(IEnumerable<string> candidateIds, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(candidateIds);
        lock (gate)
        {
            // Copy before clearing, then consume the complete scan authorization exactly once.
            var selected = candidateIds.Take(MaximumCandidates + 1).ToArray();
            var previous = new Dictionary<string, Authorization>(authorized, StringComparer.Ordinal);
            authorized.Clear();
            if (selected.Length > MaximumCandidates) throw new ArgumentException("选择项目过多，请重新扫描。", nameof(candidateIds));
            var results = new List<CleanupItemResult>(selected.Length);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var deleted = 0; var bytes = 0L;
            RootLease? root = null;
            string? rootFailure = null;
            try
            {
                if (!token.IsCancellationRequested)
                {
                    try { EnsureSupported(); root = OpenRoot(); }
                    catch (Exception ex) when (IsExpected(ex)) { rootFailure = ex.Message; }
                }
                foreach (var id in selected)
                {
                    var key = id ?? "";
                    previous.TryGetValue(key, out var entry);
                    var path = entry?.Candidate.Path ?? "";
                    if (token.IsCancellationRequested)
                    {
                        results.Add(new(key, path, CleanupItemStatus.Cancelled, "操作已取消；未删除。"));
                        continue;
                    }
                    if (entry is null || !seen.Add(key))
                    {
                        results.Add(new(key, path, CleanupItemStatus.Skipped, "扫描授权已失效或项目未在当前扫描列表中，请重新扫描。"));
                        continue;
                    }
                    if (root is null)
                    {
                        results.Add(new(key, path, CleanupItemStatus.Skipped, rootFailure ?? "临时目录不可用。"));
                        continue;
                    }
                    try
                    {
                        DeleteOne(root, entry, token);
                        deleted++; bytes = checked(bytes + entry.Candidate.Size);
                        results.Add(new(key, path, CleanupItemStatus.Deleted, "已永久删除。"));
                    }
                    catch (OperationCanceledException)
                    {
                        results.Add(new(key, path, CleanupItemStatus.Cancelled, "操作已取消；未删除。"));
                    }
                    catch (Exception ex) when (IsExpected(ex))
                    {
                        results.Add(new(key, path, CleanupItemStatus.Skipped, ex.Message));
                    }
                }
            }
            finally { root?.Dispose(); }
            return new(deleted, bytes, results.Count(i => i.Status == CleanupItemStatus.Skipped),
                results.Any(i => i.Status == CleanupItemStatus.Cancelled), results.AsReadOnly());
        }
    }

    private static string ValidateRoot(string root, bool production)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) || root.Length < 4 ||
            root[1] != ':' || root[2] != '\\' || root[3..].Contains(':') || root.Contains('/'))
            throw new ArgumentException("清理目录必须是可信的本地绝对路径。", nameof(root));
        var full = Path.GetFullPath(root).TrimEnd('\\');
        if (!string.Equals(full, root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
            root[3..].Split('\\').Any(p => !SafeName(p)))
            throw new ArgumentException("清理目录含有不可信的路径部分。", nameof(root));
        if (!production && !full.StartsWith(@"D:\tmp\", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("测试清理根目录仅允许位于 D:\tmp 下。", nameof(root));
        return full;
    }

    private static string SupportReason(bool production)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            return "安全临时文件清理需要 Windows 10（19041）或更新系统；监控功能仍可使用。";
        if (!production) return "";
        try { ValidateUser(); return ""; }
        catch (Exception ex) when (IsExpected(ex)) { return ex.Message; }
    }

    private void EnsureSupported()
    {
        if (!IsSupported) throw new InvalidOperationException(UnavailableReason);
        if (requireCVolume) ValidateUser();
    }

    private static void ValidateUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var impersonation = WindowsIdentity.GetCurrent(true);
        if (!Environment.UserInteractive || Process.GetCurrentProcess().SessionId == 0 || identity.IsSystem ||
            !identity.IsAuthenticated || identity.User is null || impersonation is not null)
            throw new InvalidOperationException("请在当前交互用户的桌面会话中运行清理。");
        if (!CleanupNative.GetTokenInformation(identity.AccessToken, 20, out var elevated, sizeof(int), out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法确认当前用户令牌，拒绝清理。");
        if (elevated != 0) throw new InvalidOperationException("请以普通权限打开桌面程序后清理；提升权限会话不允许删除临时文件。");
        // A non-elevated RunAs account in somebody else's session is not the
        // interactive user's account. Resolve the session logon name back to its SID.
        var session = Process.GetCurrentProcess().SessionId;
        var user = SessionText(session, 5);
        var domain = SessionText(session, 7);
        try
        {
            var sid = (SecurityIdentifier)new NTAccount(domain, user).Translate(typeof(SecurityIdentifier));
            if (!sid.Equals(identity.User)) throw new InvalidOperationException("清理进程必须使用当前桌面登录用户的普通权限令牌。");
        }
        catch (IdentityNotMappedException ex) { throw new InvalidOperationException("无法确认当前桌面登录用户，拒绝清理。", ex); }
    }

    private static string SessionText(int session, int kind)
    {
        if (!CleanupNative.WTSQuerySessionInformationW(IntPtr.Zero, session, kind, out var buffer, out var bytes))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法确认当前交互会话用户，拒绝清理。");
        try
        {
            var text = bytes >= 2 ? Marshal.PtrToStringUni(buffer) : null;
            return !string.IsNullOrWhiteSpace(text) ? text :
                throw new InvalidOperationException("当前交互会话没有可验证的登录用户。");
        }
        finally { CleanupNative.WTSFreeMemory(buffer); }
    }

    private RootLease OpenRoot()
    {
        var lease = new RootLease();
        try
        {
            var drive = RootPath[..3];
            var path = drive;
            lease.Directories.Add(OpenDirectory(path));
            if (!IsVolumeRoot(lease.Directories[0].Stamp.FinalName))
                throw new IOException("驱动器根路径存在重映射，拒绝清理。");
            var volume = lease.Directories[0].Stamp.Metadata.Volume;
            if (requireCVolume)
            {
                var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
                if (!string.Equals(RootPath, ValidateRoot(expected, true), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("当前用户的临时目录已变更，请重新打开清理页面。");
                using var c = OpenDirectory(@"C:\");
                if (!IsVolumeRoot(c.Stamp.FinalName) || c.Stamp.Metadata.Volume != volume ||
                    !SameVolumeName(c.Stamp.FinalName, lease.Directories[0].Stamp.FinalName))
                    throw new IOException("当前用户的临时目录不在 C 盘实际卷，已禁用清理。");
            }
            foreach (var part in RootPath[3..].Split('\\'))
            {
                path = Path.Combine(path, part);
                var directory = OpenDirectory(path, lease.Directories[^1]);
                lease.Directories.Add(directory);
                VerifyChild(lease.Directories[^2].Stamp, part, directory.Stamp.FinalName, directory.Stamp.Metadata);
                if (directory.Stamp.Metadata.Volume != volume) throw new IOException("目录跨越了卷边界，拒绝清理。");
            }
            var fs = new StringBuilder(32);
            if (!CleanupNative.GetVolumeInformationByHandleW(lease.Directories[^1].Handle, null, 0,
                out _, out _, out _, fs, fs.Capacity) || !string.Equals(fs.ToString(), "NTFS", StringComparison.OrdinalIgnoreCase))
                throw new IOException("安全清理仅支持可验证文件身份的本地 NTFS 临时目录。");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private static bool SameVolumeName(string a, string b) =>
        string.Equals(a.Split('\\', StringSplitOptions.RemoveEmptyEntries)[1],
            b.Split('\\', StringSplitOptions.RemoveEmptyEntries)[1], StringComparison.OrdinalIgnoreCase);

    private static bool IsVolumeRoot(string finalName) => finalName.EndsWith('}') &&
        finalName.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length == 2;

    private static OpenedDirectory OpenDirectory(string path, OpenedDirectory? parent = null)
    {
        // FILE_LIST_DIRECTORY is a real read access: merely READ_ATTRIBUTES would not
        // participate in share checks. No write/delete sharing protects each ancestor.
        var handle = Open(path, 0x0001 | 0x0080, 1, parent?.Handle);
        try
        {
            var metadata = ReadMetadata(handle);
            if (!metadata.Directory || (metadata.Attributes & 0x400) != 0 || metadata.DeletePending)
                throw new IOException("目录类型或重解析状态不可信，已跳过。");
            return new(handle, new(path, FinalName(handle), metadata));
        }
        catch { handle.Dispose(); throw; }
    }

    private void Walk(OpenedDirectory directory, List<DirectoryStamp> parents, int depth, ScanState state)
    {
        foreach (var name in Enumerate(directory.Handle, state.Token))
        {
            state.Token.ThrowIfCancellationRequested();
            if (++state.Entries > MaximumEntries || state.Authorizations.Count >= MaximumCandidates)
            { state.Truncated = true; return; }
            if (!SafeName(name)) { state.Skipped++; continue; }
            var path = Path.Combine(directory.Stamp.Path, name);
            try
            {
                // Open once as a directory-capable handle; the handle's metadata, never
                // an enumeration attribute, decides whether recursion is permitted.
                using var child = Open(path, 0x0001 | 0x0080, 1, directory.Handle);
                var metadata = ReadMetadata(child);
                var final = FinalName(child);
                VerifyChild(directory.Stamp, name, final, metadata);
                if (metadata.Directory)
                {
                    if (depth >= MaximumDepth) { state.Skipped++; state.Truncated = true; continue; }
                    var stamp = new DirectoryStamp(path, final, metadata);
                    parents.Add(stamp);
                    try { Walk(new(child, stamp), parents, depth + 1, state); }
                    finally { parents.RemoveAt(parents.Count - 1); }
                }
                else
                {
                    // Close the preliminary shared handle before acquiring a genuinely
                    // exclusive data-access handle. All ancestors stay held throughout.
                    child.Dispose();
                    using var file = OpenFile(path, false, directory.Handle);
                    metadata = ReadMetadata(file);
                    VerifyChild(directory.Stamp, name, FinalName(file), metadata);
                    if (!Eligible(metadata, state.Cutoff)) { state.Skipped++; continue; }
                    var candidate = new CleanupCandidate(Guid.NewGuid().ToString("N"), path, metadata.Length,
                        DateTime.FromFileTimeUtc(metadata.LastWrite));
                    state.Authorizations.Add(new(candidate, metadata, parents.ToArray(), state.Cutoff));
                }
            }
            catch (Exception ex) when (IsExpected(ex)) { state.Skipped++; }
            if (state.Truncated && (state.Entries > MaximumEntries || state.Authorizations.Count >= MaximumCandidates)) return;
        }
    }

    private static void DeleteOne(RootLease root, Authorization entry, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var opened = new List<OpenedDirectory>();
        try
        {
            var chain = new List<OpenedDirectory>();
            for (var i = 0; i < entry.Parents.Length; i++)
            {
                OpenedDirectory current;
                if (i < root.Directories.Count) current = root.Directories[i];
                else { current = OpenDirectory(entry.Parents[i].Path, chain[^1]); opened.Add(current); }
                chain.Add(current);
                if (!SameDirectory(current.Stamp, entry.Parents[i]))
                    throw new IOException("上级目录自扫描后已变更，已跳过；请重新扫描。");
                if (i > 0) VerifyChild(entry.Parents[i - 1], Path.GetFileName(current.Stamp.Path),
                    current.Stamp.FinalName, current.Stamp.Metadata);
            }
            var parent = entry.Parents[^1];
            using var file = OpenFile(entry.Candidate.Path, true, chain[^1].Handle);
            var metadata = ReadMetadata(file);
            VerifyChild(parent, Path.GetFileName(entry.Candidate.Path), FinalName(file), metadata);
            if (!Eligible(metadata, entry.Cutoff) || metadata != entry.Metadata)
                throw new IOException("文件自扫描后已变更、存在硬链接或不再符合清理条件，已跳过。");
            foreach (var directory in chain)
            {
                var current = directory.Stamp with { Metadata = ReadMetadata(directory.Handle), FinalName = FinalName(directory.Handle) };
                if (!SameDirectory(current, directory.Stamp) || current.Metadata.DeletePending ||
                    (current.Metadata.Attributes & 0x400) != 0)
                    throw new IOException("删除前目录安全状态已改变，已跳过。");
            }
            if (ReadMetadata(file) != entry.Metadata)
                throw new IOException("删除前文件元数据已改变，已跳过。");
            token.ThrowIfCancellationRequested();
            // FILE_DISPOSITION_INFO, deliberately without POSIX/ignore-readonly flags.
            // The same exclusively opened and verified handle authorizes the unlink.
            var disposition = new CleanupNative.Disposition { Delete = 1 };
            if (!CleanupNative.SetFileInformationByHandle(file, 4, ref disposition, 1))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "文件占用、权限不足或系统拒绝删除，已跳过。");
        }
        finally { for (var i = opened.Count - 1; i >= 0; i--) opened[i].Dispose(); }
    }

    private static bool SameDirectory(DirectoryStamp current, DirectoryStamp previous) =>
        current.Metadata.Volume == previous.Metadata.Volume && current.Metadata.IdLow == previous.Metadata.IdLow &&
        current.Metadata.IdHigh == previous.Metadata.IdHigh && current.Metadata.Creation == previous.Metadata.Creation &&
        string.Equals(current.FinalName, previous.FinalName, StringComparison.OrdinalIgnoreCase);

    private static void VerifyChild(DirectoryStamp parent, string name, string final, Metadata metadata)
    {
        if (metadata.Volume != parent.Metadata.Volume || (metadata.Attributes & 0x400) != 0 || metadata.DeletePending ||
            !string.Equals(final, parent.FinalName.TrimEnd('\\') + "\\" + name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("文件或目录越过了可信路径边界，已跳过。");
    }

    private static bool Eligible(Metadata m, DateTime cutoff) => !m.Directory && !m.DeletePending && m.Links == 1 &&
        m.Length >= 0 && m.LastWrite > 0 && m.LastWrite <= cutoff.ToFileTimeUtc() &&
        (m.Attributes & (0x1u | 0x4u | 0x400u | 0x1000u | 0x40000u | 0x400000u)) == 0;

    private static bool SafeName(string name) => name.Length is > 0 and <= 255 && name is not ("." or "..") &&
        !name.EndsWith('.') && !name.EndsWith(' ') && name.IndexOfAny(['\\', '/', ':', '\0']) < 0;

    private static SafeFileHandle OpenFile(string path, bool delete, SafeFileHandle parent) =>
        Open(path, 0x0001 | 0x0002 | 0x0080 | (delete ? 0x00010000u : 0), 0, parent);

    private static SafeFileHandle Open(string path, uint access, uint share, SafeFileHandle? parent)
    {
        // Only the drive root is an absolute NT name. Every untrusted component is
        // opened against its already-opened parent object; no intermediate lookup occurs.
        var name = parent is null ? @"\??\" + path : Path.GetFileName(path);
        if (parent is null && (path.Length != 3 || path[1] != ':' || path[2] != '\\') ||
            parent is not null && !SafeName(name))
            throw new IOException("拒绝非单组件的相对清理路径。");
        var text = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<CleanupNative.UnicodeString>());
        var held = false;
        try
        {
            Marshal.StructureToPtr(new CleanupNative.UnicodeString
            { Length = checked((ushort)(name.Length * 2)), MaximumLength = checked((ushort)(name.Length * 2 + 2)), Buffer = text }, unicode, false);
            parent?.DangerousAddRef(ref held);
            var attributes = new CleanupNative.ObjectAttributes
            { Length = (uint)Marshal.SizeOf<CleanupNative.ObjectAttributes>(), RootDirectory = parent?.DangerousGetHandle() ?? IntPtr.Zero, ObjectName = unicode, Attributes = 0x40 };
            // FILE_OPEN_REPARSE_POINT applies to the final (and sole) component.
            // Do not combine FILE_DIRECTORY_FILE: NtCreateFile's documented options
            // for that flag exclude FILE_OPEN_REPARSE_POINT. Query the opened type.
            var status = CleanupNative.NtCreateFile(out var result, access | 0x00100000u, ref attributes,
                out _, IntPtr.Zero, 0, share, 1, 0x00200000u | 0x20u, IntPtr.Zero, 0);
            if (status < 0 || result.IsInvalid)
            {
                result.Dispose(); var error = (int)CleanupNative.RtlNtStatusToDosError(status);
                throw new Win32Exception(error, "路径重解析、文件占用或权限不足，已跳过（Windows " + error + "）。");
            }
            return result;
        }
        finally
        {
            if (held) parent!.DangerousRelease();
            Marshal.FreeHGlobal(unicode); Marshal.FreeHGlobal(text);
        }
    }

    private static Metadata ReadMetadata(SafeFileHandle handle)
    {
        if (CleanupNative.GetFileType(handle) != 1 ||
            !CleanupNative.GetBasic(handle, 0, out var basic, (uint)Marshal.SizeOf<CleanupNative.Basic>()) ||
            !CleanupNative.GetStandard(handle, 1, out var standard, (uint)Marshal.SizeOf<CleanupNative.Standard>()) ||
            !CleanupNative.GetIdentity(handle, 18, out var identity, (uint)Marshal.SizeOf<CleanupNative.Identity>()))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法可靠读取文件身份，已跳过。");
        return new(identity.Volume, identity.Low, identity.High, basic.Creation, basic.LastWrite, basic.Change,
            standard.EndOfFile, standard.Links, basic.Attributes, standard.Directory != 0, standard.DeletePending != 0);
    }

    private static string FinalName(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(32768);
        var length = CleanupNative.GetFinalPathNameByHandleW(handle, buffer, buffer.Capacity, 1);
        if (length == 0 || length >= buffer.Capacity || !buffer.ToString().StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            throw new IOException("无法验证文件的实际本地卷路径，已跳过。");
        return buffer.ToString().TrimEnd('\\');
    }

    private static IEnumerable<string> Enumerate(SafeFileHandle directory, CancellationToken token)
    {
        const int capacity = 64 * 1024, nameOffset = 104;
        var memory = Marshal.AllocHGlobal(capacity);
        try
        {
            var first = true;
            var bytes = new byte[capacity];
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!CleanupNative.GetDirectory(directory, first ? 11 : 10, memory, capacity))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == 18) yield break;
                    throw new Win32Exception(error, "目录无法完整枚举，已跳过。");
                }
                first = false; Marshal.Copy(memory, bytes, 0, capacity);
                var offset = 0;
                while (true)
                {
                    if (offset > capacity - nameOffset) throw new IOException("目录枚举结果不可信。");
                    var next = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
                    var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 60, 4));
                    if (length == 0 || (length & 1) != 0 || length > capacity - offset - nameOffset ||
                        (next != 0 && (next < nameOffset + length || (next & 7) != 0 || next > capacity - offset - nameOffset)))
                        throw new IOException("目录枚举结果不可信。");
                    var name = Encoding.Unicode.GetString(bytes, offset + nameOffset, (int)length);
                    if (name is not ("." or "..")) yield return name;
                    if (next == 0) break;
                    offset += (int)next;
                }
            }
        }
        finally { Marshal.FreeHGlobal(memory); }
    }

    private static bool IsExpected(Exception ex) => ex is IOException or UnauthorizedAccessException or
        Win32Exception or InvalidOperationException or EntryPointNotFoundException or DllNotFoundException;

    private sealed record Metadata(ulong Volume, ulong IdLow, ulong IdHigh, long Creation, long LastWrite,
        long Change, long Length, uint Links, uint Attributes, bool Directory, bool DeletePending);
    private sealed record DirectoryStamp(string Path, string FinalName, Metadata Metadata);
    private sealed record Authorization(CleanupCandidate Candidate, Metadata Metadata, DirectoryStamp[] Parents, DateTime Cutoff);
    private sealed record OpenedDirectory(SafeFileHandle Handle, DirectoryStamp Stamp) : IDisposable
    { public void Dispose() => Handle.Dispose(); }
    private sealed class RootLease : IDisposable
    {
        public List<OpenedDirectory> Directories { get; } = [];
        public void Dispose() { for (var i = Directories.Count - 1; i >= 0; i--) Directories[i].Dispose(); }
    }
    private sealed class ScanState(DateTime cutoff, CancellationToken token)
    {
        public DateTime Cutoff { get; } = cutoff;
        public CancellationToken Token { get; } = token;
        public List<Authorization> Authorizations { get; } = [];
        public int Skipped, Entries;
        public bool Truncated;
    }
}

internal static class CleanupNative
{
    [StructLayout(LayoutKind.Sequential)] internal struct UnicodeString
    { internal ushort Length, MaximumLength; internal IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] internal struct ObjectAttributes
    { internal uint Length; internal IntPtr RootDirectory, ObjectName; internal uint Attributes; internal IntPtr SecurityDescriptor, SecurityQos; }
    [StructLayout(LayoutKind.Sequential)] internal struct IoStatus { internal IntPtr Status, Information; }
    [StructLayout(LayoutKind.Sequential)] internal struct Basic
    { internal long Creation, LastAccess, LastWrite, Change; internal uint Attributes; }
    [StructLayout(LayoutKind.Sequential)] internal struct Standard
    { internal long Allocation, EndOfFile; internal uint Links; internal byte DeletePending, Directory; }
    [StructLayout(LayoutKind.Sequential)] internal struct Identity
    { internal ulong Volume, Low, High; }
    [StructLayout(LayoutKind.Sequential)] internal struct Disposition { internal byte Delete; }
    [DllImport("ntdll.dll")]
    internal static extern int NtCreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attributes,
        out IoStatus status, IntPtr allocation, uint fileAttributes, uint share, uint disposition, uint options, IntPtr eaBuffer, uint eaLength);
    [DllImport("ntdll.dll")] internal static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetBasic(SafeFileHandle file, int kind, out Basic data, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetStandard(SafeFileHandle file, int kind, out Standard data, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetIdentity(SafeFileHandle file, int kind, out Identity data, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetDirectory(SafeFileHandle file, int kind, IntPtr data, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref Disposition data, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder name, int size, uint flags);
    [DllImport("kernel32.dll")] internal static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, StringBuilder? name, int nameSize,
        out uint serial, out uint maxComponent, out uint flags, StringBuilder fileSystem, int fileSystemSize);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int information, int size, out int returned);
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int kind, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll")] internal static extern void WTSFreeMemory(IntPtr buffer);
}
