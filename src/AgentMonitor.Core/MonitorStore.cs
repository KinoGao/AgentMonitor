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
              payload TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_activities_day_agent ON activities(day,agent_id,id DESC);
            CREATE INDEX IF NOT EXISTS ix_activities_first ON activities(first_utc);
            CREATE TABLE IF NOT EXISTS metadata(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS health(id INTEGER PRIMARY KEY,utc INTEGER NOT NULL,severity TEXT NOT NULL,message TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_health_utc ON health(utc);
            CREATE TABLE IF NOT EXISTS coverage(id INTEGER PRIMARY KEY,start_utc INTEGER NOT NULL,end_utc INTEGER,state TEXT NOT NULL,detail TEXT NOT NULL);
            UPDATE coverage SET end_utc=start_utc WHERE end_utc < start_utc;
            PRAGMA user_version=1;
            """);
    }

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
                INSERT INTO activities(first_utc,last_utc,day,agent_id,agent_name,file_identity,path,new_path,operation,request_bytes,requests,size_delta,unknown_requests,failed_requests,payload)
                VALUES($first,$last,$day,$agent,$name,$identity,$path,$new,$op,$bytes,$requests,$delta,$unknown,$failed,$payload)
                """;
            foreach (var name in new[] { "$first", "$last", "$day", "$agent", "$name", "$identity", "$path", "$new", "$op", "$bytes", "$requests", "$delta", "$unknown", "$failed", "$payload" }) cmd.Parameters.AddWithValue(name, DBNull.Value);
            cmd.Prepare();
            foreach (var r in records)
            {
                cmd.Parameters["$first"].Value = r.FirstUtc; cmd.Parameters["$last"].Value = r.LastUtc; cmd.Parameters["$day"].Value = r.LocalDay;
                cmd.Parameters["$agent"].Value = r.AgentId; cmd.Parameters["$name"].Value = r.AgentName; cmd.Parameters["$identity"].Value = r.FileIdentity;
                cmd.Parameters["$path"].Value = r.Path; cmd.Parameters["$new"].Value = (object?)r.NewPath ?? DBNull.Value; cmd.Parameters["$op"].Value = r.Operation.ToString();
                cmd.Parameters["$bytes"].Value = r.RequestBytes; cmd.Parameters["$requests"].Value = r.RequestCount; cmd.Parameters["$delta"].Value = (object?)r.SizeDelta ?? DBNull.Value;
                cmd.Parameters["$unknown"].Value = r.UnknownCount; cmd.Parameters["$failed"].Value = r.FailedCount; cmd.Parameters["$payload"].Value = JsonSerializer.Serialize(r, Json.Options);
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

    private static void AddFilter(SqliteCommand cmd, QueryFilter filter, out string where)
    {
        if (!DateOnly.TryParseExact(filter.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) throw new ArgumentException("日期格式不正确。");
        if (filter.Search.Length > 1024) throw new ArgumentException("搜索内容过长。");
        where = "1=1";
        if (!string.IsNullOrEmpty(filter.AgentId)) { where += " AND agent_id=$agent"; cmd.Parameters.AddWithValue("$agent", filter.AgentId); }
        else if (!filter.IncludeUnconfirmed) where += " AND agent_id <> 'unknown'";
        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            where += " AND (instr(lower(path),lower($search))>0 OR instr(lower(COALESCE(new_path,'')),lower($search))>0)";
            cmd.Parameters.AddWithValue("$search", filter.Search);
        }
        if (!string.IsNullOrEmpty(filter.Operation))
        {
            if (!Enum.TryParse<Operation>(filter.Operation, out _)) throw new ArgumentException("无效的操作筛选。");
            where += " AND operation=$op"; cmd.Parameters.AddWithValue("$op", filter.Operation);
        }
    }

    public List<Activity> QueryActivities(QueryFilter filter)
    {
        lock (gate)
        {
            using var cmd = connection.CreateCommand(); AddFilter(cmd, filter, out var where);
            cmd.CommandText = $"SELECT id,payload FROM activities WHERE {where} AND day=$day AND id<$before ORDER BY id DESC LIMIT $limit";
            cmd.Parameters.AddWithValue("$day", filter.Day); cmd.Parameters.AddWithValue("$before", filter.BeforeId); cmd.Parameters.AddWithValue("$limit", Math.Clamp(filter.Limit, 1, 500));
            using var reader = cmd.ExecuteReader(); var rows = new List<Activity>();
            while (reader.Read())
            {
                var activity = JsonSerializer.Deserialize<Activity>(reader.GetString(1), Json.Options)!; activity.Id = reader.GetInt64(0); rows.Add(activity);
            }
            return rows;
        }
    }

    public Overview QueryOverview(QueryFilter filter)
    {
        lock (gate)
        {
            var result = new Overview { DataBytes = GetDataBytes() };
            using (var cmd = connection.CreateCommand())
            {
                AddFilter(cmd, filter, out var where);
                cmd.Parameters.AddWithValue("$day", filter.Day);
                var columns = "COALESCE(SUM(request_bytes),0),COALESCE(SUM(requests),0),COUNT(DISTINCT file_identity),COUNT(*),COALESCE(SUM(size_delta),0),COALESCE(SUM(CASE WHEN size_delta IS NULL THEN 1 ELSE 0 END),0),COALESCE(SUM(unknown_requests),0),COALESCE(SUM(failed_requests),0)";
                cmd.CommandText = $"SELECT {columns} FROM activities WHERE {where} AND day=$day";
                using var reader = cmd.ExecuteReader(); if (reader.Read()) result.Total = ReadTotals(reader, 0);
            }
            using (var cmd = connection.CreateCommand())
            {
                AddFilter(cmd, filter, out var where); cmd.Parameters.AddWithValue("$day", filter.Day);
                cmd.CommandText = $"SELECT agent_id,MAX(agent_name),COALESCE(SUM(request_bytes),0),SUM(requests),COUNT(DISTINCT file_identity),COUNT(*),COALESCE(SUM(size_delta),0),SUM(CASE WHEN size_delta IS NULL THEN 1 ELSE 0 END),SUM(unknown_requests),SUM(failed_requests) FROM activities WHERE {where} AND day=$day GROUP BY agent_id ORDER BY SUM(request_bytes) DESC";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) { var row = ReadTotals(reader, 2); row.AgentId = reader.GetString(0); row.AgentName = reader.GetString(1); result.Agents.Add(row); }
            }
            using (var cmd = connection.CreateCommand())
            {
                AddFilter(cmd, filter, out var where);
                var day = DateOnly.ParseExact(filter.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                cmd.Parameters.AddWithValue("$from", day.AddDays(-6).ToString("yyyy-MM-dd")); cmd.Parameters.AddWithValue("$to", filter.Day);
                cmd.CommandText = $"SELECT day,SUM(request_bytes),COUNT(DISTINCT file_identity),COUNT(*) FROM activities WHERE {where} AND day BETWEEN $from AND $to GROUP BY day ORDER BY day";
                using var reader = cmd.ExecuteReader(); while (reader.Read()) result.Days.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)));
            }
            using (var cmd = connection.CreateCommand())
            { cmd.CommandText = "SELECT MIN(first_utc) FROM activities"; var value = cmd.ExecuteScalar(); result.OldestUtc = value is long l ? l : null; }
            if (long.TryParse(GetMetadata("firstActivation"), out var first)) result.FirstActivationUtc = first;
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT utc,severity,message FROM health ORDER BY id DESC LIMIT 100";
                using var reader = cmd.ExecuteReader(); while (reader.Read()) result.Health.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
            }
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT start_utc,end_utc,state,detail FROM coverage ORDER BY id DESC LIMIT 100";
                using var reader = cmd.ExecuteReader(); while (reader.Read()) result.Coverage.Add(new(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.GetString(2), reader.GetString(3)));
            }
            return result;
        }
    }

    private static Totals ReadTotals(SqliteDataReader r, int o) => new()
    { RequestBytes = r.GetInt64(o), Requests = r.GetInt64(o + 1), Files = r.GetInt64(o + 2), Records = r.GetInt64(o + 3), KnownSizeDelta = r.GetInt64(o + 4), UnknownSizeRecords = r.GetInt64(o + 5), UnconfirmedRequests = r.GetInt64(o + 6), FailedRequests = r.GetInt64(o + 7) };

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
            var cutoff = nowUtc - TimeSpan.FromDays(Math.Clamp(days, 1, 7)).TotalMilliseconds;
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
