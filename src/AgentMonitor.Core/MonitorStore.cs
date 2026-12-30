using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentMonitor.Core;

public sealed class MonitorStore : IDisposable
{
    private readonly object gate = new();
    private readonly SqliteConnection connection;
    private readonly string root;
    public string DatabasePath { get; }

    public MonitorStore(string root)
    {
        this.root = root;
        Directory.CreateDirectory(Path.Combine(root, "data"));
        DatabasePath = Path.Combine(root, "data", "monitor.db");
        connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString());
        connection.Open();
        Execute("PRAGMA auto_vacuum=INCREMENTAL; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA busy_timeout=5000; PRAGMA wal_autocheckpoint=512; PRAGMA journal_size_limit=2097152;");
        Execute("""
            CREATE TABLE IF NOT EXISTS activities(
              id INTEGER PRIMARY KEY AUTOINCREMENT, first_utc INTEGER NOT NULL, last_utc INTEGER NOT NULL,
              day TEXT NOT NULL, agent_id TEXT NOT NULL, agent_name TEXT NOT NULL, file_identity TEXT NOT NULL,
              path TEXT NOT NULL, new_path TEXT, operation TEXT NOT NULL, request_bytes INTEGER NOT NULL,
              requests INTEGER NOT NULL, size_delta INTEGER, unknown_requests INTEGER NOT NULL, failed_requests INTEGER NOT NULL,
              success_requests INTEGER NOT NULL DEFAULT 0, file_size INTEGER, size_observed_utc INTEGER, file_key TEXT NOT NULL DEFAULT '',
              payload TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_activities_day_agent ON activities(day,agent_id,id DESC);
            CREATE INDEX IF NOT EXISTS ix_activities_first ON activities(first_utc);
            CREATE TABLE IF NOT EXISTS metadata(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS health(id INTEGER PRIMARY KEY,utc INTEGER NOT NULL,severity TEXT NOT NULL,message TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_health_utc ON health(utc);
            CREATE TABLE IF NOT EXISTS coverage(id INTEGER PRIMARY KEY,start_utc INTEGER NOT NULL,end_utc INTEGER,state TEXT NOT NULL,detail TEXT NOT NULL);
            UPDATE coverage SET end_utc=start_utc WHERE end_utc < start_utc;
            """);
        MigrateActivities();
        Execute("""
            CREATE INDEX IF NOT EXISTS ix_activities_query ON activities(day,id DESC,file_key,first_utc,agent_id,agent_name,
              request_bytes,requests,size_delta,unknown_requests,failed_requests,operation);
            DROP INDEX IF EXISTS ix_activities_creation;
            CREATE INDEX IF NOT EXISTS ix_activities_success_create ON activities(day,file_key,first_utc,id)
              WHERE operation='Create' AND success_requests>0;
            CREATE INDEX IF NOT EXISTS ix_activities_file_size ON activities(file_key,size_observed_utc DESC,last_utc DESC,id DESC)
              WHERE file_size IS NOT NULL AND file_size>=0 AND size_observed_utc IS NOT NULL
                AND requests>failed_requests AND operation<>'Delete';
            PRAGMA user_version=2;
            """);
    }

    private void MigrateActivities()
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(activities)";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(1));
        }
        using var transaction = connection.BeginTransaction();
        foreach (var (name, declaration, value) in new[]
        {
            ("success_requests", "INTEGER NOT NULL DEFAULT 0", "COALESCE(json_extract(payload,'$.successCount'),0)"),
            ("file_size", "INTEGER", "json_extract(payload,'$.fileSize')"),
            ("size_observed_utc", "INTEGER", "json_extract(payload,'$.sizeObservedUtc')"),
            ("file_key", "TEXT NOT NULL DEFAULT ''", "CASE WHEN file_identity<>'' THEN 'identity:'||lower(file_identity) ELSE 'path:'||lower(path) END")
        })
        {
            if (columns.Contains(name)) continue;
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"ALTER TABLE activities ADD COLUMN {name} {declaration}; UPDATE activities SET {name}={value};";
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static string FileKey(Activity activity) => string.IsNullOrEmpty(activity.FileIdentity)
        ? "path:" + activity.Path.ToLowerInvariant() : "identity:" + activity.FileIdentity.ToLowerInvariant();

    private void Execute(string sql, params (string Key, object? Value)[] parameters)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var p in parameters) cmd.Parameters.AddWithValue(p.Key, p.Value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void InsertBatch(IReadOnlyList<Activity> records)
    {
        if (records.Count == 0) return;
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT INTO activities(first_utc,last_utc,day,agent_id,agent_name,file_identity,path,new_path,operation,request_bytes,requests,size_delta,unknown_requests,failed_requests,success_requests,file_size,size_observed_utc,file_key,payload)
                VALUES($first,$last,$day,$agent,$name,$identity,$path,$new,$op,$bytes,$requests,$delta,$unknown,$failed,$success,$size,$observed,$key,$payload)
                """;
            foreach (var name in new[] { "$first", "$last", "$day", "$agent", "$name", "$identity", "$path", "$new", "$op", "$bytes", "$requests", "$delta", "$unknown", "$failed", "$success", "$size", "$observed", "$key", "$payload" }) cmd.Parameters.AddWithValue(name, DBNull.Value);
            cmd.Prepare();
            foreach (var r in records)
            {
                cmd.Parameters["$first"].Value = r.FirstUtc; cmd.Parameters["$last"].Value = r.LastUtc; cmd.Parameters["$day"].Value = r.LocalDay;
                cmd.Parameters["$agent"].Value = r.AgentId; cmd.Parameters["$name"].Value = r.AgentName; cmd.Parameters["$identity"].Value = r.FileIdentity;
                cmd.Parameters["$path"].Value = r.Path; cmd.Parameters["$new"].Value = (object?)r.NewPath ?? DBNull.Value; cmd.Parameters["$op"].Value = r.Operation.ToString();
                cmd.Parameters["$bytes"].Value = r.RequestBytes; cmd.Parameters["$requests"].Value = r.RequestCount; cmd.Parameters["$delta"].Value = (object?)r.SizeDelta ?? DBNull.Value;
                cmd.Parameters["$unknown"].Value = r.UnknownCount; cmd.Parameters["$failed"].Value = r.FailedCount; cmd.Parameters["$payload"].Value = JsonSerializer.Serialize(r, Json.Options);
                cmd.Parameters["$success"].Value = r.SuccessCount; cmd.Parameters["$size"].Value = (object?)r.FileSize ?? DBNull.Value;
                cmd.Parameters["$observed"].Value = (object?)r.SizeObservedUtc ?? DBNull.Value; cmd.Parameters["$key"].Value = FileKey(r);
                cmd.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    public string? GetMetadata(string key)
    {
        lock (gate)
        {
            using var cmd = connection.CreateCommand(); cmd.CommandText = "SELECT value FROM metadata WHERE key=$key";
            cmd.Parameters.AddWithValue("$key", key); return cmd.ExecuteScalar() as string;
        }
    }

    public void SetMetadata(string key, string value)
    { lock (gate) Execute("INSERT INTO metadata(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("$key", key), ("$value", value)); }

    public void AddHealth(string severity, string message, long? at = null)
    { lock (gate) Execute("INSERT INTO health(utc,severity,message) VALUES($at,$severity,$message)", ("$at", at ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$severity", severity), ("$message", message)); }

    public void BeginState(string state, string detail, long? at = null)
    {
        lock (gate)
        {
            var now = at ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Execute("UPDATE coverage SET end_utc=$at WHERE end_utc IS NULL", ("$at", now));
            Execute("INSERT INTO coverage(start_utc,state,detail) VALUES($at,$state,$detail)", ("$at", now), ("$state", state), ("$detail", detail));
        }
    }

    public void RecoverCoverage(long now)
    {
        lock (gate)
        {
            if (long.TryParse(GetMetadata("heartbeat"), out var heartbeat))
            {
                Execute("UPDATE coverage SET end_utc=MAX(start_utc,$at) WHERE end_utc IS NULL", ("$at", heartbeat));
                Execute("INSERT INTO coverage(start_utc,end_utc,state,detail) VALUES($start,$end,'Offline','后台离线；此时间段没有采集数据')", ("$start", Math.Min(heartbeat, now)), ("$end", now));
            }
            if (GetMetadata("firstActivation") is null) SetMetadata("firstActivation", now.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static string Selection(SqliteCommand cmd, QueryFilter filter, bool paginate = false)
    {
        var hasStart = !string.IsNullOrWhiteSpace(filter.StartDay);
        var hasEnd = !string.IsNullOrWhiteSpace(filter.EndDay);
        if (hasStart != hasEnd) throw new ArgumentException("请同时提供开始和结束日期。");
        if (!DateOnly.TryParseExact(hasStart ? filter.StartDay : filter.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !DateOnly.TryParseExact(hasEnd ? filter.EndDay : filter.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
            throw new ArgumentException("日期格式不正确，请使用 yyyy-MM-dd。");
        if (end < start) throw new ArgumentException("结束日期不能早于开始日期。");
        if (end.DayNumber - start.DayNumber >= 366) throw new ArgumentException("每次最多查询 366 个自然日。");
        if (filter.ActivityKind is not ("All" or "NewFiles" or "Growth")) throw new ArgumentException("无效的活动类型筛选。");
        var search = filter.Search ?? "";
        if (search.Length > 1024) throw new ArgumentException("搜索内容过长。");
        cmd.Parameters.AddWithValue("$from", start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$to", end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$sizeFrom", LocalDayBoundaryUtc(start));
        cmd.Parameters.AddWithValue("$sizeUntil", end == DateOnly.MaxValue ? long.MaxValue : LocalDayBoundaryUtc(end.AddDays(1)));
        var where = "1=1";
        if (!string.IsNullOrEmpty(filter.AgentId)) { where += " AND a.agent_id=$agent"; cmd.Parameters.AddWithValue("$agent", filter.AgentId); }
        else if (!filter.IncludeUnconfirmed) where += " AND a.agent_id<>'unknown'";
        if (!string.IsNullOrWhiteSpace(search))
        {
            where += " AND (instr(lower(a.path),lower($search))>0 OR instr(lower(COALESCE(a.new_path,'')),lower($search))>0)";
            cmd.Parameters.AddWithValue("$search", search);
        }
        if (!string.IsNullOrEmpty(filter.Operation))
        {
            if (!Enum.TryParse<Operation>(filter.Operation, out var operation) || !Enum.IsDefined(operation)) throw new ArgumentException("无效的操作筛选。");
            where += " AND a.operation=$op"; cmd.Parameters.AddWithValue("$op", operation.ToString());
        }
        // Classify against every creation in the date range before applying Agent, path,
        // or operation filters. A later write must never become existing-file growth
        // merely because its creation belonged to another process or path.
        var creations = """
            ranked_creations AS (
              SELECT id,file_key,ROW_NUMBER() OVER(PARTITION BY file_key ORDER BY first_utc,id) AS position
              FROM activities INDEXED BY ix_activities_success_create
              WHERE day BETWEEN $from AND $to AND operation='Create' AND success_requests>0),
            creations AS MATERIALIZED (SELECT id,file_key FROM ranked_creations WHERE position=1)
            """;
        var source = filter.ActivityKind == "NewFiles"
            ? "creations c CROSS JOIN activities a ON a.id=c.id"
            : "activities a INDEXED BY ix_activities_query LEFT JOIN creations c ON c.file_key=a.file_key";
        var isNewFile = filter.ActivityKind == "NewFiles" ? "1" : "CASE WHEN c.id=a.id THEN 1 ELSE 0 END";
        var growth = filter.ActivityKind == "NewFiles" ? "0" : "CASE WHEN a.size_delta>0 AND c.id IS NULL AND a.requests>a.failed_requests THEN a.size_delta ELSE 0 END";
        if (filter.ActivityKind == "Growth") where += " AND a.size_delta>0 AND c.id IS NULL AND a.requests>a.failed_requests";
        var page = paginate ? " AND a.id<$before ORDER BY a.id DESC LIMIT $limit" : "";
        // No JSON payload enters a CTE or an aggregate. NewFiles reads only the indexed
        // successful creations, and the timeline retrieves payloads after pagination.
        return $"""
            WITH {creations},
            candidates AS (
              SELECT a.id,a.first_utc,a.day,a.agent_id,a.agent_name,a.file_key,a.request_bytes,a.requests,a.size_delta,
                a.unknown_requests,a.failed_requests,{isNewFile} AS is_new_file,{growth} AS existing_growth
              FROM {source} WHERE a.day BETWEEN $from AND $to AND {where}{page}),
            observed AS (
              SELECT a.*,CASE WHEN a.is_new_file=1 THEN (
                  SELECT observed.id FROM activities observed
                  WHERE observed.file_key=a.file_key AND observed.day BETWEEN $from AND $to
                    AND observed.file_size IS NOT NULL AND observed.file_size>=0 AND observed.size_observed_utc IS NOT NULL
                    AND observed.requests>observed.failed_requests AND observed.operation<>'Delete'
                    AND observed.size_observed_utc>=MAX(a.first_utc,$sizeFrom) AND observed.size_observed_utc<$sizeUntil
                  ORDER BY observed.size_observed_utc DESC,observed.last_utc DESC,observed.id DESC LIMIT 1
                ) END AS latest_size_id
              FROM candidates a),
            selected AS MATERIALIZED (
              SELECT a.id,a.day,a.agent_id,a.agent_name,a.file_key,a.request_bytes,a.requests,a.size_delta,
                a.unknown_requests,a.failed_requests,a.is_new_file,a.existing_growth,
                latest.file_size AS latest_file_size,latest.size_observed_utc AS latest_size_observed_utc
              FROM observed a LEFT JOIN activities latest ON latest.id=a.latest_size_id)
            """;
    }

    private static long LocalDayBoundaryUtc(DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        // Some time zones advance their clocks at midnight. The first valid instant
        // still forms an exclusive upper/inclusive lower calendar-day boundary.
        while (TimeZoneInfo.Local.IsInvalidTime(local)) local = local.AddMinutes(1);
        if (TimeZoneInfo.Local.IsAmbiguousTime(local))
            return new DateTimeOffset(local, TimeZoneInfo.Local.GetAmbiguousTimeOffsets(local).Max()).ToUnixTimeMilliseconds();
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneInfo.Local)).ToUnixTimeMilliseconds();
    }

    private const string TotalColumns = """
        COALESCE(SUM(request_bytes),0),COALESCE(SUM(requests),0),COUNT(DISTINCT file_key),COUNT(*),
        COALESCE(SUM(size_delta),0),COALESCE(SUM(CASE WHEN size_delta IS NULL THEN 1 ELSE 0 END),0),
        COALESCE(SUM(unknown_requests),0),COALESCE(SUM(failed_requests),0),
        COALESCE(SUM(is_new_file),0),COALESCE(SUM(CASE WHEN is_new_file=1 THEN latest_file_size ELSE 0 END),0),
        COALESCE(SUM(CASE WHEN is_new_file=1 AND latest_file_size IS NULL THEN 1 ELSE 0 END),0),
        COALESCE(SUM(existing_growth),0),COUNT(DISTINCT CASE WHEN existing_growth>0 THEN file_key END)
        """;

    private static string AggregateColumns(QueryFilter filter) => filter.ActivityKind == "Growth"
        ? """
          COALESCE(SUM(request_bytes),0),COALESCE(SUM(requests),0),COUNT(DISTINCT file_key),COUNT(*),
          COALESCE(SUM(size_delta),0),0,COALESCE(SUM(unknown_requests),0),COALESCE(SUM(failed_requests),0),
          0,0,0,COALESCE(SUM(size_delta),0),COUNT(DISTINCT file_key)
          """
        : TotalColumns;

    private SqliteConnection OpenQueryConnection()
    {
        var query = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        try
        {
            query.Open();
            using var command = query.CreateCommand();
            command.CommandText = "PRAGMA query_only=ON; PRAGMA temp_store=MEMORY; PRAGMA busy_timeout=5000;";
            command.ExecuteNonQuery();
            return query;
        }
        catch { query.Dispose(); throw; }
    }

    public List<Activity> QueryActivities(QueryFilter filter)
    {
        // WAL readers use their own snapshot and never hold the collector's write gate.
        using var query = OpenQueryConnection();
        using var transaction = query.BeginTransaction(deferred: true);
        {
            using var cmd = query.CreateCommand(); cmd.Transaction = transaction;
            cmd.CommandText = Selection(cmd, filter, paginate: true) + """
                SELECT page.id,activity.payload,page.latest_file_size,page.latest_size_observed_utc
                FROM selected page
                JOIN activities activity ON activity.id=page.id ORDER BY page.id DESC
                """;
            cmd.Parameters.AddWithValue("$before", filter.BeforeId); cmd.Parameters.AddWithValue("$limit", Math.Clamp(filter.Limit, 1, 500));
            using var reader = cmd.ExecuteReader(); var rows = new List<Activity>();
            while (reader.Read())
            {
                var activity = JsonSerializer.Deserialize<Activity>(reader.GetString(1), Json.Options)!;
                activity.Id = reader.GetInt64(0);
                activity.LatestFileSize = reader.IsDBNull(2) ? null : reader.GetInt64(2);
                activity.LatestSizeObservedUtc = reader.IsDBNull(3) ? null : reader.GetInt64(3);
                rows.Add(activity);
            }
            return rows;
        }
    }

    public Overview QueryOverview(QueryFilter filter)
    {
        using var query = OpenQueryConnection();
        using var transaction = query.BeginTransaction(deferred: true);
        SqliteCommand QueryCommand()
        { var command = query.CreateCommand(); command.Transaction = transaction; return command; }
        {
            var result = new Overview { DataBytes = GetDataBytes() };
            using (var cmd = QueryCommand())
            {
                // Reuse one narrow, materialized selection for all three aggregates.
                // Previously each refresh repeated the ranking and latest-size joins.
                var columns = AggregateColumns(filter);
                cmd.CommandText = Selection(cmd, filter) + $"""
                    SELECT 0 AS category,'' AS key,'' AS name,{columns} FROM selected
                    UNION ALL SELECT 1,agent_id,MAX(agent_name),{columns} FROM selected GROUP BY agent_id
                    UNION ALL SELECT 2,day,'',{columns} FROM selected GROUP BY day
                    """;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var totals = ReadTotals(reader, 3);
                    switch (reader.GetInt32(0))
                    {
                        case 0: result.Total = totals; break;
                        case 1:
                            totals.AgentId = reader.GetString(1); totals.AgentName = reader.GetString(2); result.Agents.Add(totals);
                            break;
                        case 2:
                            result.Days.Add(new(reader.GetString(1), totals.RequestBytes, totals.Files, totals.Records, totals.NewFiles,
                                totals.NewFileBytes, totals.NewFilesUnknownSize, totals.ExistingGrowthBytes, totals.GrowthFiles));
                            break;
                    }
                }
                result.Agents = result.Agents.OrderByDescending(x => x.RequestBytes).ThenBy(x => x.AgentId, StringComparer.Ordinal).ToList();
                result.Days = result.Days.OrderBy(x => x.Day, StringComparer.Ordinal).ToList();
            }
            using (var cmd = QueryCommand())
            { cmd.CommandText = "SELECT MIN(first_utc) FROM activities"; var value = cmd.ExecuteScalar(); result.OldestUtc = value is long l ? l : null; }
            using (var cmd = QueryCommand())
            { cmd.CommandText = "SELECT value FROM metadata WHERE key='firstActivation'"; if (long.TryParse(cmd.ExecuteScalar() as string, out var first)) result.FirstActivationUtc = first; }
            using (var cmd = QueryCommand())
            {
                cmd.CommandText = "SELECT utc,severity,message FROM health ORDER BY id DESC LIMIT 100";
                using var reader = cmd.ExecuteReader(); while (reader.Read()) result.Health.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
            }
            using (var cmd = QueryCommand())
            {
                cmd.CommandText = "SELECT start_utc,end_utc,state,detail FROM coverage ORDER BY id DESC LIMIT 100";
                using var reader = cmd.ExecuteReader(); while (reader.Read()) result.Coverage.Add(new(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.GetString(2), reader.GetString(3)));
            }
            return result;
        }
    }

    private static Totals ReadTotals(SqliteDataReader r, int o) => new()
    {
        RequestBytes = r.GetInt64(o), Requests = r.GetInt64(o + 1), Files = r.GetInt64(o + 2), Records = r.GetInt64(o + 3),
        KnownSizeDelta = r.GetInt64(o + 4), UnknownSizeRecords = r.GetInt64(o + 5), UnconfirmedRequests = r.GetInt64(o + 6),
        FailedRequests = r.GetInt64(o + 7), NewFiles = r.GetInt64(o + 8), NewFileBytes = r.GetInt64(o + 9),
        NewFilesUnknownSize = r.GetInt64(o + 10), ExistingGrowthBytes = r.GetInt64(o + 11), GrowthFiles = r.GetInt64(o + 12)
    };

    public long GetDataBytes()
    {
        long total = 0;
        foreach (var folder in new[] { Path.Combine(root, "data"), Path.Combine(root, "logs") })
            if (Directory.Exists(folder))
                foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
                    try { total += new FileInfo(file).Length; } catch (IOException) { }
        return total;
    }

    // Returns false when the physical data files could not be reduced below the limit.
    // The caller must suspend capture instead of growing beyond the configured budget.
    public bool Retain(int days, long maxBytes, long nowUtc)
    {
        lock (gate)
        {
            var cutoff = nowUtc - TimeSpan.FromDays(Math.Clamp(days, 1, 30)).TotalMilliseconds;
            Execute("DELETE FROM activities WHERE first_utc < $cutoff; DELETE FROM health WHERE utc < $cutoff; DELETE FROM coverage WHERE end_utc < $cutoff; UPDATE coverage SET start_utc=$cutoff WHERE start_utc<$cutoff;", ("$cutoff", (long)cutoff));
            Execute("DELETE FROM health WHERE id NOT IN (SELECT id FROM health ORDER BY id DESC LIMIT 5000); DELETE FROM coverage WHERE id NOT IN (SELECT id FROM coverage ORDER BY id DESC LIMIT 5000);");
            Execute("PRAGMA wal_checkpoint(TRUNCATE); PRAGMA incremental_vacuum;");
            var target = maxBytes * 9 / 10;
            for (var pass = 0; GetDataBytes() > target && pass < 1000; pass++)
            {
                using var count = connection.CreateCommand(); count.CommandText = "SELECT COUNT(*) FROM activities";
                var remaining = (long)(count.ExecuteScalar() ?? 0L);
                if (remaining == 0) break;
                var remove = Math.Clamp(remaining / 10, 1, 2000);
                Execute("DELETE FROM activities WHERE id IN (SELECT id FROM activities ORDER BY first_utc,id LIMIT $remove); PRAGMA wal_checkpoint(TRUNCATE); PRAGMA incremental_vacuum;", ("$remove", remove));
                SetMetadata("capacityPrunedAt", nowUtc.ToString(CultureInfo.InvariantCulture));
            }
            return GetDataBytes() <= maxBytes;
        }
    }

    public void Dispose()
    { lock (gate) { Execute("PRAGMA wal_checkpoint(TRUNCATE)"); connection.Dispose(); } }
}
