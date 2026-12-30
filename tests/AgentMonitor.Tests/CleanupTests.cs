using System.Runtime.InteropServices;
using AgentMonitor.Core;

namespace AgentMonitor.Tests;

internal static class CleanupTests
{
    public static void Verify(string temporary)
    {
        var root = Path.Combine(temporary, "manual-cleanup");
        Directory.CreateDirectory(root);
        var outside = Path.Combine(temporary, "cleanup-outside.txt");
        OldFile(outside);
        var cleaner = new TemporaryFileCleaner(root, requireCVolume: false);
        Check(cleaner.IsSupported, cleaner.UnavailableReason);
        var cutoff = DateTime.UtcNow.AddDays(-7);
        var old = Path.Combine(root, "old.txt"); OldFile(old);
        var recent = Path.Combine(root, "recent.txt"); File.WriteAllText(recent, "recent");
        var folder = Path.Combine(root, "keep-directory"); Directory.CreateDirectory(folder);
        var nested = Path.Combine(folder, "nested.txt"); OldFile(nested);
        var heldPath = Path.Combine(root, "held.txt"); OldFile(heldPath);
        using (var held = new FileStream(heldPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var scan = cleaner.Scan(cutoff);
            Check(scan.Candidates.Count == 2 && scan.SkippedCount >= 2, "scan admitted recent/locked files or lost old files");
            Check(scan.Candidates.All(c => c.Path != outside && c.Path != heldPath), "scan escaped its root or admitted an occupied file");
            var unknown = cleaner.DeleteSelected([outside, "../cleanup-outside.txt", Guid.NewGuid().ToString("N")]);
            Check(unknown.DeletedCount == 0 && unknown.SkippedCount == 3 && File.Exists(outside), "caller path was treated as authorization");
        }
        var first = cleaner.Scan(cutoff);
        var oldId = first.Candidates.Single(c => c.Path == old).Id;
        var second = cleaner.Scan(cutoff);
        Check(!second.Candidates.Any(c => c.Id == oldId), "scan IDs were reused");
        var expired = cleaner.DeleteSelected([oldId]);
        Check(expired.SkippedCount == 1 && File.Exists(old), "rescan did not revoke old IDs");

        var beforeChanged = cleaner.Scan(cutoff);
        var changedId = beforeChanged.Candidates.Single(c => c.Path == old).Id;
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-20));
        var changed = cleaner.DeleteSelected([changedId]);
        Check(changed.DeletedCount == 0 && changed.SkippedCount == 1 && File.Exists(old), "old-but-changed timestamp was not rejected");

        var beforeReplacement = cleaner.Scan(cutoff);
        var replacementId = beforeReplacement.Candidates.Single(c => c.Path == old).Id;
        File.Move(old, old + ".original"); OldFile(old);
        Check(cleaner.DeleteSelected([replacementId]).DeletedCount == 0 && File.Exists(old), "replacement file passed identity validation");

        var lockScan = cleaner.Scan(cutoff);
        var lockId = lockScan.Candidates.Single(c => c.Path == heldPath).Id;
        using (var held = new FileStream(heldPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            Check(cleaner.DeleteSelected([lockId]).DeletedCount == 0, "delete was permitted while a file reader remained open");
        Check(File.Exists(heldPath), "locked file disappeared");

        var hardlink = Path.Combine(root, "hardlink.txt");
        Check(CreateHardLinkW(hardlink, outside, IntPtr.Zero), "could not create D-volume hardlink fixture");
        var hardScan = cleaner.Scan(cutoff);
        Check(hardScan.Candidates.All(c => c.Path != hardlink), "hardlink was offered for deletion");
        var linkAfterScanPath = Path.Combine(root, "link-after-scan.txt"); OldFile(linkAfterScanPath);
        var linkAfterScan = cleaner.Scan(cutoff).Candidates.Single(c => c.Path == linkAfterScanPath);
        var extraLink = Path.Combine(temporary, "cleanup-extra-link.txt");
        Check(CreateHardLinkW(extraLink, linkAfterScanPath, IntPtr.Zero), "could not create second D-volume hardlink fixture");
        Check(cleaner.DeleteSelected([linkAfterScan.Id]).DeletedCount == 0 && File.Exists(linkAfterScanPath), "a hardlink added after scan was not rejected");

        // A directory symlink is optional without developer mode/admin rights. A
        // junction fixture below exercises reparse protection on ordinary Windows.
        var outsideFolder = Path.Combine(temporary, "cleanup-outside-folder"); Directory.CreateDirectory(outsideFolder);
        var outsideNested = Path.Combine(outsideFolder, "outside.txt"); OldFile(outsideNested);
        var junction = Path.Combine(root, "outside-junction");
        CreateJunction(junction, outsideFolder);
        try
        {
            var withReparse = cleaner.Scan(cutoff);
            Check(withReparse.Candidates.All(c => !c.Path.StartsWith(junction + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)), "scan followed a junction outside its root");
        }
        finally { Directory.Delete(junction); }

        var parentChange = cleaner.Scan(cutoff).Candidates.Single(c => c.Path == nested);
        var originalFolder = folder + "-original"; Directory.Move(folder, originalFolder);
        CreateJunction(folder, outsideFolder);
        try { Check(cleaner.DeleteSelected([parentChange.Id]).DeletedCount == 0 && File.Exists(outsideNested), "directory replaced by a junction escaped the root"); }
        finally { Directory.Delete(folder); Directory.Move(originalFolder, folder); }

        var reparented = cleaner.Scan(cutoff).Candidates.Single(c => c.Path == nested);
        Directory.Move(folder, originalFolder); Directory.CreateDirectory(folder); OldFile(nested);
        Check(cleaner.DeleteSelected([reparented.Id]).DeletedCount == 0 && File.Exists(nested), "directory identity replacement was accepted");

        var cancelledScan = cleaner.Scan(cutoff);
        cleaner.InvalidateScan();
        Check(cleaner.DeleteSelected([cancelledScan.Candidates[0].Id]).DeletedCount == 0, "explicit invalidation retained authorization");
        cancelledScan = cleaner.Scan(cutoff);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { cleaner.Scan(cutoff, cancelled.Token); throw new InvalidOperationException("cancelled scan succeeded"); }
            catch (OperationCanceledException) { }
        }
        Check(cleaner.DeleteSelected([cancelledScan.Candidates[0].Id]).DeletedCount == 0, "cancelled rescan retained authorization");
        var cancelledDelete = cleaner.Scan(cutoff);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            var result = cleaner.DeleteSelected(cancelledDelete.Candidates.Select(c => c.Id), cancelled.Token);
            Check(result.Cancelled && result.DeletedCount == 0 && result.Items.All(i => i.Status == CleanupItemStatus.Cancelled), "cancelled delete changed files");
        }
        Check(cleaner.DeleteSelected([cancelledDelete.Candidates[0].Id]).DeletedCount == 0, "cancelled delete retained authorization");

        var final = cleaner.Scan(cutoff);
        var selected = final.Candidates.Single(c => c.Path == old);
        var finalResult = cleaner.DeleteSelected([selected.Id, selected.Id]);
        Check(finalResult.DeletedCount == 1 && finalResult.DeletedBytes == selected.Size && finalResult.SkippedCount == 1 && !File.Exists(old), "selected file was not deleted exactly once");
        Check(cleaner.DeleteSelected([selected.Id]).DeletedCount == 0, "deletion ID was usable twice");
        Check(File.Exists(outside) && File.Exists(outsideNested) && File.Exists(recent) && Directory.Exists(folder), "cleanup affected an unselected file or directory");
        Reject(() => cleaner.Scan(DateTime.Now.AddDays(-7)), "local cutoff accepted");
        Reject(() => cleaner.Scan(DateTime.UtcNow), "recent cutoff accepted");
        Reject(() => new TemporaryFileCleaner(@"D:\tmp\..\unsafe", false), "root traversal accepted");
        Reject(() => new TemporaryFileCleaner(@"C:\Windows\Temp", false), "test root allowed C drive");
    }

    private static void OldFile(string path)
    { File.WriteAllText(path, "D-volume cleanup fixture"); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-30)); }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action action, string message)
    { try { action(); } catch (ArgumentException) { return; } throw new InvalidOperationException(message); }

    private static void CreateJunction(string link, string target)
    {
        // mklink /J is intentionally confined to this task's D-volume fixtures.
        if (!Path.GetFullPath(link).StartsWith(@"D:\tmp\", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFullPath(target).StartsWith(@"D:\tmp\", StringComparison.OrdinalIgnoreCase) || link.Contains('"') || target.Contains('"'))
            throw new InvalidOperationException("junction fixture escaped task directory");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        { FileName = "cmd.exe", Arguments = "/d /c mklink /J \"" + link + "\" \"" + target + "\"",
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = process.StandardOutput.ReadToEnd(); var error = process.StandardError.ReadToEnd(); process.WaitForExit();
        Check(process.ExitCode == 0, "could not create junction fixture: " + output + error);
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);
}
