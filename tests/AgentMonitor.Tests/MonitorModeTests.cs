using System.Globalization;
using System.Text.Json;
using AgentMonitor.Core;
using Microsoft.Data.Sqlite;

namespace AgentMonitor.Tests;

public static class MonitorModeTests
{
    public static void Verify(string temporary)
    {
        VerifyRanges(Path.Combine(temporary, "monitor-mode-ranges"));
        VerifyModes(Path.Combine(temporary, "monitor-mode-kinds"));
        VerifyObservationBoundaries(Path.Combine(temporary, "monitor-mode-observation-days"));
        VerifyPagination(Path.Combine(temporary, "monitor-mode-pages"));
        VerifyAggregation(Path.Combine(temporary, "monitor-mode-aggregation"));
        VerifyRetention(Path.Combine(temporary, "monitor-mode-retention"));
        VerifyMigration(Path.Combine(temporary, "monitor-mode-migration"));
        VerifyConcurrentQueries(Path.Combine(temporary, "monitor-mode-concurrent"));
    }

    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException(message);
    }

    private static long At(string day, int seconds = 0) =>
        new DateTimeOffset(DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            .AddSeconds(seconds).ToUnixTimeMilliseconds();

    private static Activity Row(string day, string identity, Operation operation = Operation.Write,
        long? size = null, long? delta = null, string agent = "agent", int seconds = 0,
        int succeeded = 1, int failed = 0, int unknown = 0, string? path = null) => new()
    {
        FirstUtc = At(day, seconds), LastUtc = At(day, seconds), LocalDay = day,
        AgentId = agent, AgentName = agent, FileIdentity = identity,
        Path = path ?? $@"C:\fixtures\{identity.Replace(':', '-')}.txt",
        Operation = operation, RequestBytes = 16, RequestCount = 1, SuccessCount = succeeded,
        FailedCount = failed, UnknownCount = unknown, FileSize = size, SizeDelta = delta,
        SizeObservedUtc = size is null ? null : At(day, seconds)
    };

    private static QueryFilter Filter(string start, string end, string kind = "All", bool unconfirmed = false) => new()
    { StartDay = start, EndDay = end, ActivityKind = kind, IncludeUnconfirmed = unconfirmed, Limit = 500 };

    private static void CheckConsistent(MonitorStore store, QueryFilter filter)
    {
        var overview = store.QueryOverview(filter);
        var activities = store.QueryActivities(filter);
        Check(activities.Count == overview.Total.Records, "timeline and overview selected different records");
        Check(activities.Sum(x => x.RequestBytes) == overview.Total.RequestBytes, "timeline and overview byte totals differ");
        Check(overview.Days.Sum(x => x.Records) == overview.Total.Records, "trend and overview selected different records");
        Check(overview.Days.Sum(x => x.RequestBytes) == overview.Total.RequestBytes, "trend and overview byte totals differ");
        Check(overview.Days.Sum(x => x.NewFiles) == overview.Total.NewFiles, "trend and overview new-file counts differ");
        Check(overview.Days.Sum(x => x.NewFileBytes) == overview.Total.NewFileBytes, "trend and overview new-file sizes differ");
        Check(overview.Days.Sum(x => x.ExistingGrowthBytes) == overview.Total.ExistingGrowthBytes, "trend and overview growth totals differ");
        Check(overview.Agents.Sum(x => x.Records) == overview.Total.Records, "Agent and overview records differ");
    }

    private static void VerifyRanges(string root)
    {
        using var store = new MonitorStore(root);
        store.InsertBatch([
            Row("2026-10-31", "before", seconds: 86_399), Row("2026-11-01", "start"),
            Row("2026-11-24", "seven-start"), Row("2026-11-30", "end", seconds: 86_399), Row("2026-12-01", "after")
        ]);
        var month = Filter("2026-11-01", "2026-11-30");
        month.Day = "ignored-when-explicit-range-is-provided";
        Check(store.QueryActivities(month).Count == 3, "30-day inclusive boundaries lost or included a neighboring day");
        CheckConsistent(store, month);
        Check(store.QueryOverview(Filter("2026-11-24", "2026-11-30")).Total.Records == 2, "7-day range is wrong");
        var legacy = new QueryFilter { Day = "2026-11-01" };
        Check(store.QueryActivities(legacy).Count == 1 && store.QueryOverview(legacy).Days.Single().Day == legacy.Day,
            "legacy Day no longer means a single selected day");
        Check(store.QueryActivities(Filter("2026-11-30", "2026-11-30")).Count == 1, "single-day explicit range is wrong");
        Reject(() => store.QueryOverview(new() { StartDay = "2026-11-01" }), "missing end date was accepted");
        Reject(() => store.QueryActivities(new() { EndDay = "2026-11-30" }), "missing start date was accepted");
        Reject(() => store.QueryActivities(Filter("2026-12-01", "2026-11-01")), "reversed range was accepted");
        Reject(() => store.QueryOverview(Filter("2026-2-01", "2026-11-01")), "noncanonical date was accepted");
        Reject(() => store.QueryOverview(Filter("2026-02-30", "2026-11-01")), "impossible date was accepted");
        store.QueryOverview(Filter("2024-01-01", "2024-12-31"));
        Reject(() => store.QueryActivities(Filter("2024-01-01", "2025-01-01")), "367-day range was accepted");
        Reject(() => store.QueryOverview(Filter("2026-11-01", "2026-11-30", "Other")), "invalid activity kind was accepted");
        var invalidOperation = Filter("2026-11-01", "2026-11-30");
        invalidOperation.Operation = "99";
        Reject(() => store.QueryActivities(invalidOperation), "undefined operation was accepted");
    }

    private static void VerifyModes(string root)
    {
        using var store = new MonitorStore(root);
        const string first = "2026-12-01", last = "2026-12-02";
        store.InsertBatch([
            Row(first, "Vol:New", Operation.Create, 0, 0, seconds: 1, path: @"C:\fixtures\new.txt"),
            Row(first, "Vol:New", Operation.Create, 0, 0, seconds: 2, path: @"C:\fixtures\new.txt"),
            Row(last, "vol:new", size: 300, delta: 300, agent: "other-agent", seconds: 10, path: @"C:\fixtures\renamed.txt"),
            Row(last, "vol:new", size: 700, delta: 0, seconds: 20, succeeded: 0, failed: 1),
            Row(last, "vol:new", seconds: 30), Row(last, "vol:new", Operation.Delete, 0, -300, seconds: 40),
            Row("2026-12-03", "vol:new", size: 900, delta: 600, seconds: 1),
            Row(first, "empty", Operation.Create, 0, 0, seconds: 3), Row(first, "missing-size", Operation.Create, seconds: 4),
            Row(first, "failed-create", Operation.Create, 100, 100, seconds: 5, succeeded: 0, failed: 1),
            Row(first, "unknown-create", Operation.Create, 100, null, seconds: 6, succeeded: 0, unknown: 1),
            Row(first, "unattributed-create", Operation.Create, 25, 25, agent: "unknown", seconds: 7),
            Row(first, "existing", size: 100, path: @"C:\fixtures\needle%_'.txt"),
            Row(first, "existing", size: 150, delta: 50, seconds: 10, path: @"C:\fixtures\needle%_'.txt"),
            Row(last, "existing", size: 175, delta: 25, seconds: 11, path: @"C:\fixtures\needle%_'.txt"),
            Row(last, "existing", size: 155, delta: -20, seconds: 12), Row(last, "existing", size: 155, delta: 0, seconds: 13),
            Row(last, "existing", size: 999, delta: 844, seconds: 14, succeeded: 0, failed: 1),
            Row(last, "unknown-baseline", size: 1000, delta: null, seconds: 15),
            Row(last, "unattributed-growth", size: 60, delta: 20, agent: "unknown", seconds: 16)
        ]);
        var all = Filter(first, last);
        var totals = store.QueryOverview(all).Total;
        Check(totals.NewFiles == 3 && totals.NewFileBytes == 300 && totals.NewFilesUnknownSize == 1,
            "successful unique creations or latest in-range observed sizes are wrong");
        Check(totals.ExistingGrowthBytes == 75 && totals.GrowthFiles == 1, "new-file writes, failures or unknown baselines entered existing growth");
        CheckConsistent(store, all);
        var newFiles = Filter(first, last, "NewFiles");
        var created = store.QueryActivities(newFiles);
        Check(created.Count == 3 && created.All(x => x.Operation == Operation.Create && x.SuccessCount > 0), "NewFiles contains duplicate, failed or unknown creations");
        var newFile = created.Single(x => x.FileIdentity == "Vol:New");
        Check(newFile.FileSize == 0 && newFile.LatestFileSize == 300 && newFile.LatestSizeObservedUtc == At(last, 10),
            "creation size was treated as final, or a failed/deleted/out-of-range observation replaced the latest size");
        var empty = created.Single(x => x.FileIdentity == "empty");
        Check(empty.LatestFileSize == 0 && empty.LatestSizeObservedUtc == At(first, 3), "real zero-byte observation was changed to unknown");
        Check(created.Single(x => x.FileIdentity == "missing-size").LatestFileSize is null, "unknown file size was filled with zero");
        CheckConsistent(store, newFiles);
        var growth = Filter(first, last, "Growth");
        Check(store.QueryActivities(growth).Count == 2 && store.QueryOverview(growth).Total.ExistingGrowthBytes == 75, "Growth selection is wrong");
        CheckConsistent(store, growth);
        var allC = Filter(first, last, unconfirmed: true);
        var allCTotals = store.QueryOverview(allC).Total;
        Check(allCTotals.NewFiles == 4 && allCTotals.NewFileBytes == 325 && allCTotals.ExistingGrowthBytes == 95 && allCTotals.GrowthFiles == 2,
            "unattributed C-volume records are missing from the all-C scope");
        CheckConsistent(store, allC);
        var onlyOther = Filter(first, last, "Growth");
        onlyOther.AgentId = "other-agent";
        Check(store.QueryOverview(onlyOther).Total.Records == 0 && store.QueryActivities(onlyOther).Count == 0,
            "filtering out a different Agent's creation reclassified its later write as existing-file growth");
        var onlyAgent = Filter(first, last, "NewFiles");
        onlyAgent.AgentId = "agent";
        Check(store.QueryOverview(onlyAgent).Total.NewFileBytes == 300, "latest size correlation incorrectly stopped at an Agent boundary");
        CheckConsistent(store, onlyAgent);
        var searched = Filter(first, last, "Growth");
        searched.Search = "needle%_'"; searched.Operation = "Write";
        Check(store.QueryActivities(searched).Count == 2, "literal path search or operation filter is wrong");
        CheckConsistent(store, searched);
        searched.Operation = "Rename";
        Check(store.QueryOverview(searched).Total.Records == 0 && store.QueryActivities(searched).Count == 0, "operation filter differs across views");
    }

    private static void VerifyPagination(string root)
    {
        using var store = new MonitorStore(root);
        store.InsertBatch(Enumerable.Range(0, 5).Select(i => Row(i < 2 ? "2026-12-01" : "2026-12-02", $"page-{i}", Operation.Create, i, i, seconds: i)).ToArray());
        store.InsertBatch([Row("2026-12-02", "page-1", Operation.Create, 99, 99, seconds: 50)]);
        foreach (var kind in new[] { "All", "NewFiles" })
        {
            var query = Filter("2026-12-01", "2026-12-02", kind);
            query.Limit = 2;
            var ids = new List<long>();
            while (true)
            {
                var page = store.QueryActivities(query);
                if (page.Count == 0) break;
                Check(page.All(x => x.Id < query.BeforeId), "cursor order changed");
                ids.AddRange(page.Select(x => x.Id));
                query.BeforeId = page[^1].Id;
            }
            Check(ids.Count == (kind == "All" ? 6 : 5) && ids.Distinct().Count() == ids.Count, "range pagination duplicated or lost records");
            Check(store.QueryOverview(query).Total.Records == ids.Count, "overview was accidentally limited by the timeline cursor");
        }
    }

    private static void VerifyObservationBoundaries(string root)
    {
        using var store = new MonitorStore(root);
        const string day = "2026-12-02";
        var start = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(
            DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified),
            TimeZoneInfo.Local)).ToUnixTimeMilliseconds();
        var end = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(
            new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Unspecified), TimeZoneInfo.Local)).ToUnixTimeMilliseconds();
        var created = Row(day, "late-observation", Operation.Create, 0, 0);
        created.FirstUtc = created.LastUtc = start; created.SizeObservedUtc = start;
        var beforeMidnight = Row(day, "late-observation", size: 100, delta: 100);
        beforeMidnight.FirstUtc = beforeMidnight.LastUtc = end - 1; beforeMidnight.SizeObservedUtc = end - 1;
        var afterMidnight = Row(day, "late-observation", size: 900, delta: 800);
        afterMidnight.FirstUtc = afterMidnight.LastUtc = end - 1;
        afterMidnight.SizeObservedUtc = end;
        store.InsertBatch([created, beforeMidnight, afterMidnight]);
        var filter = Filter(day, day, "NewFiles");
        var row = store.QueryActivities(filter).Single();
        Check(row.LatestFileSize == 100 && row.LatestSizeObservedUtc == end - 1,
            "an activity from the last selected day used a size observed outside that calendar day");
        Check(store.QueryOverview(filter).Total.NewFileBytes == 100, "overview used an out-of-range observation");
        Check(store.QueryActivities(Filter(day, "2026-12-03", "NewFiles")).Single().LatestFileSize == 900,
            "extending the selected range did not admit its later size observation");
    }

    private static void VerifyAggregation(string root)
    {
        const string day = "2026-12-02";
        var at = At(day);
        var rows = new List<Activity>();
        var agent = new ProcessIdentity(10, 1, at, @"D:\agent.exe", "agent", "agent", 10, "test");
        var aggregator = new ActivityAggregator(rows.Add, TimeZoneInfo.Utc);
        FileSnapshot Snapshot(long? size, int milliseconds) => new(@"C:\fixture.txt", true, "test", "same-file", size, at, true, false, at + milliseconds);
        aggregator.Add(new(at, agent, Operation.Write, @"C:\fixture.txt", 10, Completion.Succeeded), Snapshot(100, 0));
        aggregator.Flush(at + 1500, true);
        Check(rows.Single().SizeDelta is null, "an unknown initial baseline became zero");
        aggregator.Add(new(at + 2000, agent, Operation.Write, @"C:\fixture.txt", 50, Completion.Succeeded), Snapshot(150, 2000));
        aggregator.Add(new(at + 2100, agent, Operation.Write, @"C:\fixture.txt", 50, Completion.Succeeded), Snapshot(150, 2100));
        aggregator.Add(new(at + 2200, agent, Operation.Write, @"C:\fixture.txt", 50, Completion.Failed), Snapshot(999, 2200));
        aggregator.Flush(at + 4000, true);
        Check(rows[1].SizeDelta == 50 && rows[1].FileSize == 150 && rows[1].SizeObservedUtc == at + 2100,
            "same-size observations duplicated growth or a failed write replaced valid size metadata");
        using var store = new MonitorStore(root);
        store.InsertBatch(rows);
        var totals = store.QueryOverview(Filter(day, day, "Growth")).Total;
        Check(totals.ExistingGrowthBytes == 50 && totals.GrowthFiles == 1 && totals.Records == 1, "aggregated growth was counted more than once");
    }

    private static void VerifyRetention(string root)
    {
        var settings = new MonitorSettings();
        Check(settings.RetentionDays == 30, "new settings do not retain 30 days by default");
        settings.Validate(); settings.RetentionDays = 7; settings.Validate(); settings.RetentionDays = 31;
        Reject(settings.Validate, "retention beyond 30 days was accepted");
        settings.RetentionDays = 0; Reject(settings.Validate, "zero-day retention was accepted");
        var legacySettings = JsonSerializer.Deserialize<MonitorSettings>("{\"retentionDays\":7}", Json.Options)!;
        Check(legacySettings.RetentionDays == 7, "an existing custom retention setting was silently changed");
        var legacyFilter = JsonSerializer.Deserialize<QueryFilter>("{\"day\":\"2026-12-30\"}", Json.Options)!;
        Check(legacyFilter.ActivityKind == "All" && legacyFilter.StartDay is null && legacyFilter.EndDay is null, "old filter payload defaults are incompatible");
        Check(JsonSerializer.Deserialize<Totals>("{\"records\":1}", Json.Options)!.NewFiles == 0, "old totals payload is incompatible");
        using var store = new MonitorStore(root);
        store.InsertBatch([Row("2026-11-29", "31-days"), Row("2026-11-30", "30-days"), Row("2026-12-01", "29-days"),
            Row("2026-12-22", "8-days"), Row("2026-12-30", "today")]);
        Check(store.Retain(30, 32 * 1024 * 1024, At("2026-12-30")), "30-day retention did not complete");
        var query = Filter("2026-11-29", "2026-12-30");
        Check(store.QueryActivities(query).Count == 4 && store.QueryActivities(query).Any(x => x.FileIdentity == "30-days"), "30-day cutoff is wrong");
        Check(store.Retain(7, 32 * 1024 * 1024, At("2026-12-30")), "existing 7-day retention did not complete");
        Check(store.QueryActivities(query).Single().FileIdentity == "today", "existing 7-day retention setting no longer works");
    }

    private static void VerifyMigration(string root)
    {
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(data);
        var database = Path.Combine(data, "monitor.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            connection.Open();
            using var schema = connection.CreateCommand();
            schema.CommandText = """
                CREATE TABLE activities(id INTEGER PRIMARY KEY AUTOINCREMENT,first_utc INTEGER NOT NULL,last_utc INTEGER NOT NULL,
                day TEXT NOT NULL,agent_id TEXT NOT NULL,agent_name TEXT NOT NULL,file_identity TEXT NOT NULL,path TEXT NOT NULL,new_path TEXT,
                operation TEXT NOT NULL,request_bytes INTEGER NOT NULL,requests INTEGER NOT NULL,size_delta INTEGER,
                unknown_requests INTEGER NOT NULL,failed_requests INTEGER NOT NULL,payload TEXT NOT NULL);
                PRAGMA user_version=1;
                """;
            schema.ExecuteNonQuery();
            foreach (var record in new[] { Row("2026-12-01", "old-file", Operation.Create, 0, 0),
                Row("2026-12-02", "old-file", size: 128, delta: 128), Row("2026-12-02", "old-unknown", succeeded: 0, unknown: 1) })
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = """
                    INSERT INTO activities(first_utc,last_utc,day,agent_id,agent_name,file_identity,path,operation,request_bytes,requests,size_delta,unknown_requests,failed_requests,payload)
                    VALUES($at,$at,$day,$agent,$agent,$identity,$path,$operation,16,1,$delta,$unknown,0,$payload)
                    """;
                insert.Parameters.AddWithValue("$at", record.FirstUtc);
                insert.Parameters.AddWithValue("$day", record.LocalDay);
                insert.Parameters.AddWithValue("$agent", record.AgentId);
                insert.Parameters.AddWithValue("$identity", record.FileIdentity);
                insert.Parameters.AddWithValue("$path", record.Path);
                insert.Parameters.AddWithValue("$operation", record.Operation.ToString());
                insert.Parameters.AddWithValue("$delta", (object?)record.SizeDelta ?? DBNull.Value);
                insert.Parameters.AddWithValue("$unknown", record.UnknownCount);
                var payload = record.FileIdentity == "old-unknown"
                    ? JsonSerializer.Serialize(new { firstUtc = 0, lastUtc = 0, localDay = "2026-12-02", agentId = "agent", path = @"C:\old.txt", fileIdentity = "old-unknown" })
                    : JsonSerializer.Serialize(record, Json.Options);
                insert.Parameters.AddWithValue("$payload", payload);
                insert.ExecuteNonQuery();
            }
        }
        using (var migrated = new MonitorStore(root))
        {
            var filter = Filter("2026-12-01", "2026-12-02", "NewFiles");
            Check(migrated.QueryOverview(filter).Total.NewFiles == 1 && migrated.QueryOverview(filter).Total.NewFileBytes == 128,
                "old schema success and size payloads were not migrated");
            Check(migrated.QueryActivities(filter).Single().LatestFileSize == 128, "old schema identity correlation failed");
            Check(migrated.QueryOverview(Filter("2026-12-01", "2026-12-02", "Growth")).Total.Records == 0,
                "old schema migration classified new-file writes as growth");
        }
        using var reopened = new MonitorStore(root);
        Check(reopened.QueryOverview(Filter("2026-12-01", "2026-12-02")).Total.Records == 3, "schema migration is not idempotent");
    }

    private static void VerifyConcurrentQueries(string root)
    {
        using var store = new MonitorStore(root);
        const string day = "2026-12-02";
        store.SetMetadata("firstActivation", At(day).ToString(CultureInfo.InvariantCulture));
        store.AddHealth("Information", "concurrent-reader fixture", At(day));
        store.BeginState("Running", "concurrent-reader fixture", At(day));
        var query = Filter(day, day, "NewFiles");
        var writer = Task.Run(() =>
        {
            for (var batch = 0; batch < 24; batch++)
                store.InsertBatch(Enumerable.Range(batch * 20, 20).Select(i =>
                    Row(day, $"concurrent-{i}", Operation.Create, i, i, seconds: i)).ToArray());
        });
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            for (var pass = 0; pass < 8; pass++)
            {
                var overview = store.QueryOverview(query);
                Check(overview.Total.NewFiles == overview.Total.Records && overview.Total.Records % 20 == 0,
                    "a read snapshot observed a partially committed write batch");
                Check(overview.Agents.Sum(x => x.Records) == overview.Total.Records && overview.Days.Sum(x => x.Records) == overview.Total.Records,
                    "overview aggregates came from different read snapshots");
                Check(overview.FirstActivationUtc == At(day) && overview.Health.Count == 1 && overview.Coverage.Count == 1,
                    "metadata, health or coverage were not readable alongside concurrent inserts");
                var page = store.QueryActivities(query);
                Check(page.Select(x => x.Id).Distinct().Count() == page.Count && page.All(x => x.LatestFileSize == x.FileSize),
                    "concurrent insert corrupted a timeline page");
            }
        })).ToArray();
        Task.WaitAll(readers.Append(writer).ToArray());
        Check(store.QueryOverview(query).Total.NewFiles == 480, "concurrent reads lost committed inserts");
    }
}
