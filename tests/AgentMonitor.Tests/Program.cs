using System.Security.Principal;
using AgentMonitor.Core;
using AgentMonitor.Collector;
using AgentMonitor.Launcher;

namespace AgentMonitor.Tests;

internal static class Program
{
    private static int passed, failed;
    private static readonly long Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public static async Task<int> Main()
    {
        using var temporary = new TaskFiles("tests");
        Run("launcher distinguishes first install, reopening, incomplete and removed installations", () => TestLauncher(temporary.DirectoryPath));
        Run("process ancestry survives exits and PID reuse", TestAttribution);
        Run("delayed parent discovery and cycles", TestDelayedParent);
        Run("write aggregation, status counts, local dates and metadata gaps", TestAggregation);
        Run("drive junctions resolve to the actual volume", () => TestVolumes(temporary.DirectoryPath));
        Run("SQLite queries, escaped search and cursor pagination", () => TestQueries(temporary.DirectoryPath));
        Run("monitor ranges, new files, growth and thirty-day retention", () => MonitorModeTests.Verify(temporary.DirectoryPath));
        Run("temporary cleanup validates snapshots and file boundaries", () => CleanupTests.Verify(temporary.DirectoryPath));
        Run("age retention removes records only", () => TestAgeRetention(temporary.DirectoryPath));
        Run("capacity retention reclaims physical database space", () => TestCapacity(temporary.DirectoryPath));
        Run("IRP completion distinguishes opens, creation and missing completion", TestCompletion);
        Run("configuration validation and atomic persistence", () => TestSettings(temporary.DirectoryPath));
        try { await TestPipe(); passed++; Console.WriteLine("PASS local IPC framing and ACL"); }
        catch (Exception ex) { failed++; Console.WriteLine("FAIL local IPC: " + ex); }
        Console.WriteLine($"{passed} passed; {failed} failed.");
        return failed == 0 ? 0 : 1;
    }
    private static void Run(string name, Action action)
    {
        try { action(); passed++; Console.WriteLine("PASS " + name); }
        catch (Exception ex) { failed++; Console.WriteLine("FAIL " + name + ": " + ex); }
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void TestLauncher(string temporary)
    {
        var package = Path.Combine(temporary, "launcher package");
        var installed = Path.Combine(temporary, "launcher installed");
        Directory.CreateDirectory(package);
        Check(LauncherPolicy.Decide(package, installed) == LaunchAction.MissingFiles, "a lone launcher was treated as a complete release");
        Directory.CreateDirectory(Path.Combine(package, "desktop"));
        Directory.CreateDirectory(Path.Combine(package, "collector"));
        File.WriteAllText(Path.Combine(package, "Install.ps1"), "test fixture");
        File.WriteAllText(Path.Combine(package, "desktop", "AgentMonitor.exe"), "test fixture");
        File.WriteAllText(Path.Combine(package, "collector", "AgentMonitor.Collector.exe"), "test fixture");
        Check(LauncherPolicy.Decide(package, installed) == LaunchAction.Install, "first launch did not request installation");
        Directory.CreateDirectory(Path.Combine(installed, "app", "desktop"));
        Directory.CreateDirectory(Path.Combine(installed, "app", "collector"));
        Directory.CreateDirectory(Path.Combine(installed, "config"));
        File.WriteAllText(Path.Combine(installed, "app", "desktop", "AgentMonitor.exe"), "test fixture");
        File.WriteAllText(Path.Combine(installed, "app", "collector", "AgentMonitor.Collector.exe"), "test fixture");
        File.WriteAllText(Path.Combine(installed, "config", "settings.json"), "{}");
        var manifest = Path.Combine(installed, "installed.json");
        File.WriteAllText(manifest, "{\"product\":\"AgentMonitor\",\"version\":\"1.0.0\"}", new System.Text.UTF8Encoding(true));
        Check(LauncherPolicy.Decide(package, installed) == LaunchAction.OpenInstalled, "reopening an existing installation attempted to reinstall");
        Check(LauncherPolicy.Decide(Path.Combine(temporary, "missing package"), installed) == LaunchAction.OpenInstalled, "installed launch still depends on the original download");
        Check(LauncherPolicy.Decide(package, installed, "1.0.0.0") == LaunchAction.OpenInstalled, "same-version launch attempted to reinstall");
        Check(LauncherPolicy.Decide(package, installed, "1.0.1.0") == LaunchAction.Install, "newer release did not offer an upgrade");
        File.WriteAllText(manifest, "{\"product\":\"AgentMonitor\",\"version\":\"1.0.1\"}");
        Check(LauncherPolicy.Decide(package, installed, "1.0.1.0") == LaunchAction.OpenInstalled, "upgraded installation still requested installation");
        Check(LauncherPolicy.Decide(package, installed, "1.0.0.0") == LaunchAction.OpenInstalled, "an old download attempted to downgrade the installation");
        File.WriteAllText(manifest, "{\"product\":\"AgentMonitor\",\"uninstalledAt\":\"2026-12-30T00:00:00Z\"}");
        Check(LauncherPolicy.Decide(package, installed) == LaunchAction.Install, "an uninstalled collector was treated as a working installation");
        File.WriteAllText(manifest, "not JSON");
        Check(!LauncherPolicy.IsInstalled(installed), "malformed manifest was accepted");
        File.WriteAllText(manifest, "{\"product\":\"OtherApp\"}");
        Check(!LauncherPolicy.IsInstalled(installed), "an unrelated installation was accepted");
    }
    private static List<AgentRule> Rules() => [new() { Id = "agent", Name = "Test Agent", ExecutablePatterns = [@"D:\Agent\*\agent.exe"] }];
    private static ProcessIdentity Identity(int pid = 10) => new(pid, 1, 1000, @"D:\Agent\v1\agent.exe", "agent", "Test Agent", 10, "程序路径命中");
    private static void TestAttribution()
    {
        var tracker = new ProcessTracker(Rules());
        tracker.Add(10, 1, 1000, @"D:\Agent\v1\agent.exe");
        tracker.Add(20, 10, 1100, @"C:\Windows\powershell.exe");
        tracker.Add(30, 20, 1200, @"D:\python.exe");
        tracker.End(10, 1300); tracker.Add(10, 1, 1400, @"C:\unrelated.exe");
        tracker.End(20, 1500); tracker.Add(20, 10, 1600, @"C:\unrelated.exe");
        tracker.Add(40, 20, 1700, @"D:\node.exe");
        Check(tracker.Resolve(30, 1800).AgentId == "agent", "old descendant lost its historical root");
        Check(tracker.Resolve(40, 1800).AgentId == "unknown", "reused PID inherited an unrelated Agent");
        Check(tracker.Resolve(10, 1800).AgentId == "unknown", "new lifetime incorrectly matched old executable");
        tracker.Prune(200_000);
        Check(tracker.Resolve(30, 200_001).AgentId == "agent", "pruning removed an exited ancestor of a live child");
    }
    private static void TestDelayedParent()
    {
        var tracker = new ProcessTracker(Rules()); tracker.Add(20, 10, 1100, @"D:\tool.exe");
        Check(tracker.Resolve(20, 1200).AgentId == "unknown", "unknown process was guessed");
        tracker.Add(10, 1, 1000, @"D:\Agent\v1\agent.exe");
        Check(tracker.Resolve(20, 1200).AgentId == "agent", "late ancestor was not discovered");
        tracker.Add(50, 51, 2000, ""); tracker.Add(51, 50, 2000, "");
        Check(tracker.Resolve(50, 2100).AgentId == "unknown", "cycle was misclassified");
    }
    private static FileSnapshot Snapshot(long? size = 100, string path = @"C:\fixture.txt", bool exists = true) =>
        new(path, true, "test fixture", "volume:file1", size, 1000, exists, false, Now);
    private static void TestAggregation()
    {
        var rows = new List<Activity>();
        var zone = TimeZoneInfo.CreateCustomTimeZone("test+8", TimeSpan.FromHours(8), "test", "test");
        var aggregator = new ActivityAggregator(rows.Add, zone);
        var at = new DateTimeOffset(2026, 12, 29, 16, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        aggregator.Add(new(at, Identity(), Operation.Create, @"C:\fixture.txt", Completion: Completion.Succeeded), Snapshot(0));
        aggregator.Add(new(at + 100, Identity(), Operation.Write, @"C:\fixture.txt", 1024, Completion.Succeeded), Snapshot(100));
        aggregator.Add(new(at + 200, Identity(), Operation.Write, @"C:\fixture.txt", 2048, Completion.Failed), Snapshot(100));
        aggregator.Add(new(at + 300, Identity(11), Operation.Write, @"C:\fixture.txt", 512), Snapshot(200));
        aggregator.Add(new(at + 400, Identity(), Operation.Rename, @"C:\fixture.txt"), Snapshot(200));
        aggregator.Add(new(at + 500, Identity(), Operation.Rename, @"C:\fixture.txt"), Snapshot(200));
        aggregator.Flush(at + 3000, true);
        Check(rows.Count == 5, "non-write operations were merged or process boundary was ignored");
        var merged = rows.Single(r => r.Operation == Operation.Write && r.Pid == 10);
        Check(merged.RequestCount == 2 && merged.RequestBytes == 3072 && merged.SuccessCount == 1 && merged.FailedCount == 1, "request totals differ from input");
        Check(merged.FirstUtc == at + 100 && merged.LastUtc == at + 200 && merged.LocalDay == "2026-12-30", "timestamps or local calendar date are wrong");
        Check(merged.SizeDelta == 100, "observed size difference is wrong");
        var missing = new ActivityAggregator(rows.Add);
        missing.Add(new(at, Identity(), Operation.Write, @"C:\missing.txt", 1), Snapshot(null) with { Identity = "other" });
        missing.Flush(at, true); Check(rows[^1].SizeDelta is null, "unknown baseline was silently changed to zero");
        missing.Add(new(at, Identity(), Operation.Write, @"D:\file.txt", 1), Snapshot() with { OnCVolume = false });
        missing.Flush(at, true); Check(rows.Count == 6, "D-volume event was included");
    }
    private static void TestVolumes(string temporary)
    {
        var volumes = new VolumeResolver(); var local = Path.Combine(temporary, "volume-check.txt"); File.WriteAllText(local, "test");
        Check(!volumes.Inspect(local).OnCVolume, "D file was counted on C");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Check(volumes.Inspect(windows).OnCVolume, "C directory not recognized");
        Check(volumes.Inspect(Path.Combine(windows, "agentmonitor-nonexistent-path-123", "missing.txt")).OnCVolume, "missing C path lost its resolved ancestor");
        var junction = Environment.GetEnvironmentVariable("AGENTMONITOR_C_TO_D_FIXTURE");
        if (!string.IsNullOrWhiteSpace(junction))
        {
            Check(File.Exists(junction), "configured C-to-D junction fixture does not exist");
            Check(!volumes.Inspect(junction).OnCVolume, "C-to-D junction was counted on C");
        }
    }
    private static Activity Row(long at, string path, string agent = "agent") => new()
    { FirstUtc = at, LastUtc = at, LocalDay = DateTimeOffset.FromUnixTimeMilliseconds(at).ToLocalTime().ToString("yyyy-MM-dd"),
      AgentId = agent, AgentName = agent, Path = path, FileIdentity = path, Operation = Operation.Write, RequestBytes = 1024, RequestCount = 1, UnknownCount = 1 };
    private static QueryFilter Today(bool unknown = false) => new() { IncludeUnconfirmed = unknown };
    private static void TestQueries(string temporary)
    {
        using var store = new MonitorStore(Path.Combine(temporary, "queries"));
        store.InsertBatch([Row(Now, @"C:\a%_'.txt"), Row(Now + 1, @"C:\other.txt", "unknown"), Row(Now + 2, @"C:\third.txt")]);
        Check(store.QueryOverview(Today()).Total.RequestBytes == 2048, "default unknown scope failed");
        Check(store.QueryOverview(Today(true)).Total.RequestBytes == 3072, "include-unknown totals failed");
        var search = Today(true); search.Search = "%_'"; Check(store.QueryActivities(search).Count == 1, "literal search or parameter binding failed");
        var query = Today(true); query.Limit = 2; var first = store.QueryActivities(query);
        query.BeforeId = first[^1].Id; var second = store.QueryActivities(query);
        Check(first.Count == 2 && second.Count == 1 && second[0].Id < first[^1].Id, "cursor duplicates or loses rows");
        Check(store.QueryOverview(Today()).Total.UnknownSizeRecords == 2, "missing size observations were reported as complete");
    }
    private static void TestAgeRetention(string temporary)
    {
        var root = Path.Combine(temporary, "age"); using var store = new MonitorStore(root);
        var monitored = Path.Combine(temporary, "never-delete-me.txt"); File.WriteAllText(monitored, "user content");
        store.InsertBatch([Row(Now - (long)TimeSpan.FromDays(8).TotalMilliseconds, monitored), Row(Now, @"C:\latest.txt")]);
        Check(store.Retain(7, 32 * 1024 * 1024, Now), "age retention failed");
        Check(store.QueryActivities(Today(true)).Count == 1 && File.Exists(monitored), "retention affected a monitored file");
        var old = Today(true); old.Day = DateTimeOffset.FromUnixTimeMilliseconds(Now).AddDays(-8).ToLocalTime().ToString("yyyy-MM-dd");
        Check(store.QueryActivities(old).Count == 0, "expired rows retained");
    }
    private static void TestCapacity(string temporary)
    {
        using var store = new MonitorStore(Path.Combine(temporary, "capacity"));
        for (var page = 0; page < 12; page++) store.InsertBatch(Enumerable.Range(0, 500).Select(i => Row(Now, $"C:\\fixture-{page:D2}-{i:D4}-{new string('x', 300)}.txt")).ToArray());
        var before = store.GetDataBytes();
        Check(before > 2 * 1024 * 1024, "capacity test did not create enough data");
        Check(store.Retain(7, 2 * 1024 * 1024, Now), "physical database did not shrink below cap");
        Check(store.GetDataBytes() <= 2 * 1024 * 1024, "WAL or free pages still exceed cap");
        var after = store.QueryOverview(Today(true));
        Check(after.Total.Records is > 0 and < 6000, "capacity pruning lost all recent rows or did nothing");
        Check(store.QueryActivities(Today(true))[0].Path.Contains("fixture-11-0499"), "newest records were not retained");
    }
    private static void TestCompletion()
    {
        var rows = new List<Activity>(); var pipeline = new OperationPipeline(new VolumeResolver(), rows.Add, () => { });
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "win.ini");
        pipeline.Accept(new(SignalKind.Open, Now, Identity(), 1, Path: path, Disposition: 3));
        pipeline.Accept(new(SignalKind.Complete, Now + 1, Identity(), 1, Status: 0, Extra: 1));
        pipeline.Flush(Now + 3000, true); Check(rows.Count == 0, "opening an existing file was recorded as creation");
        pipeline.Accept(new(SignalKind.Open, Now, Identity(), 2, Path: path, Disposition: 3));
        pipeline.Accept(new(SignalKind.Complete, Now + 1, Identity(), 2, Status: 0, Extra: 2));
        pipeline.Accept(new(SignalKind.Write, Now, Identity(), 3, Path: path, Bytes: 4096));
        pipeline.Flush(Now + 3000, true);
        Check(rows.Any(r => r.Operation == Operation.Create && r.SuccessCount == 1), "confirmed creation missing");
        Check(rows.Single(r => r.Operation == Operation.Write).UnknownCount == 1, "missing completion was reported as successful");
    }
    private static void TestSettings(string temporary)
    {
        var settings = new MonitorSettings { ControlUserSid = WindowsIdentity.GetCurrent().User!.Value }; settings.Validate();
        var root = Path.Combine(temporary, "configtest"); ConfigurationFile.Save(root, settings, temporary);
        settings.MaxStorageMb = 100; ConfigurationFile.Save(root, settings, temporary);
        Check(ConfigurationFile.Load(root).MaxStorageMb == 100, "atomic config replacement failed");
        settings.RetentionDays = 31;
        try { settings.Validate(); throw new InvalidOperationException("accepted retention longer than 30 days"); }
        catch (ArgumentException) { }
    }
    private static async Task TestPipe()
    {
        var name = "AgentMonitor.Test." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var server = PipeProtocol.Serve(WindowsIdentity.GetCurrent().User!.Value, request => Task.FromResult(new Response { Status = new() { Detail = request.Command } }), stop.Token, name);
        var reply = await PipeProtocol.Call(new() { Command = "framing-中文" }, 5000, name);
        Check(reply.Status?.Detail == "framing-中文", "message changed in transit");
        stop.Cancel(); await server;
    }
}
