using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentMonitor.Core;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
}

public sealed class AgentRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新 Agent";
    public bool Enabled { get; set; } = true;
    public List<string> ExecutablePatterns { get; set; } = [];
    [JsonIgnore]
    public string PatternText
    {
        get => string.Join("; ", ExecutablePatterns);
        set => ExecutablePatterns = (value ?? "").Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }
}

public sealed class MonitorSettings
{
    public int RetentionDays { get; set; } = 30;
    public int MaxStorageMb { get; set; } = 2048;
    public string DesiredState { get; set; } = "Running";
    public string ControlUserSid { get; set; } = "";
    public List<AgentRule> Agents { get; set; } =
    [
        new() { Id = "codex", Name = "Codex", ExecutablePatterns =
        [ @"C:\Program Files\WindowsApps\OpenAI.Codex_*\app\ChatGPT.exe",
          @"C:\Users\*\AppData\Local\OpenAI\Codex\bin\*\codex.exe" ] },
        new() { Id = "deepseek-harness", Name = "DeepSeek Harness", ExecutablePatterns =
        [ @"D:\AI_Agent\DeepSeek Harness\DeepSeek Harness.exe" ] }
    ];

    public void Validate()
    {
        if (RetentionDays is < 1 or > 30) throw new ArgumentException("保留天数必须为 1–30 天。");
        if (MaxStorageMb is < 32 or > 65536) throw new ArgumentException("数据上限必须为 32–65536 MB。");
        if (DesiredState is not ("Running" or "Paused" or "Stopped")) throw new ArgumentException("无效的采集状态。");
        if (Agents.Count > 100) throw new ArgumentException("最多可配置 100 个 Agent。");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in Agents)
        {
            if (string.IsNullOrWhiteSpace(rule.Id) || !ids.Add(rule.Id)) throw new ArgumentException("Agent 标识不能为空或重复。");
            if (string.IsNullOrWhiteSpace(rule.Name) || rule.Name.Length > 100) throw new ArgumentException("Agent 名称须为 1–100 字符。");
            if (rule.ExecutablePatterns.Count is < 1 or > 20) throw new ArgumentException($"{rule.Name} 需要 1–20 个程序路径。");
            foreach (var pattern in rule.ExecutablePatterns)
            {
                if (pattern.Length > 1024 || pattern.Length < 7 || !Regex.IsMatch(pattern, @"^[a-zA-Z]:\\") ||
                    !pattern.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || pattern.Contains(".."))
                    throw new ArgumentException($"{rule.Name}：请输入完整的 .exe 路径，可用 * 匹配版本目录。");
            }
        }
    }
}

public sealed record ProcessIdentity(int Pid, int ParentPid, long StartedUtc, string ImagePath,
    string AgentId, string AgentName, int RootPid, string Attribution)
{
    public string Key => $"{Pid}:{StartedUtc}";
    public string ProcessName => string.IsNullOrWhiteSpace(ImagePath) ? $"PID {Pid}" : Path.GetFileName(ImagePath);
    public static ProcessIdentity Unknown(int pid, long at) => new(pid, 0, at, "", "unknown", "未确认", 0, "未确认");
}

public enum Operation { Write, Create, Truncate, Rename, Delete, SetLength }
public enum Completion { Unconfirmed, Succeeded, Failed }

public sealed class Activity
{
    public long Id { get; set; }
    public long FirstUtc { get; set; }
    public long LastUtc { get; set; }
    public string LocalDay { get; set; } = "";
    public string AgentId { get; set; } = "unknown";
    public string AgentName { get; set; } = "未确认";
    public int Pid { get; set; }
    public string ProcessKey { get; set; } = "";
    public string ProcessName { get; set; } = "";
    public string Executable { get; set; } = "";
    public string Attribution { get; set; } = "";
    public int RootPid { get; set; }
    public Operation Operation { get; set; }
    public string Path { get; set; } = "";
    public string? NewPath { get; set; }
    public string FileIdentity { get; set; } = "";
    public string VolumeEvidence { get; set; } = "";
    public long RequestBytes { get; set; }
    public int RequestCount { get; set; } = 1;
    public int SuccessCount { get; set; }
    public int FailedCount { get; set; }
    public int UnknownCount { get; set; }
    public long? CreationUtc { get; set; }
    public long? FileSize { get; set; }
    public long? SizeDelta { get; set; }
    public long? SizeObservedUtc { get; set; }
    public long? LatestFileSize { get; set; }
    public long? LatestSizeObservedUtc { get; set; }
    public string? NtStatus { get; set; }
}

public sealed record CapturedOperation(long AtUtc, ProcessIdentity Process, Operation Kind, string Path,
    long Bytes = 0, Completion Completion = Completion.Unconfirmed, int? NtStatus = null,
    string? NewPath = null, ulong FileKey = 0);

public sealed record FileSnapshot(string Path, bool OnCVolume, string VolumeEvidence, string Identity,
    long? Size, long? CreationUtc, bool Exists, bool IsDirectory, long ObservedUtc);

public sealed class QueryFilter
{
    public string Day { get; set; } = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public string? StartDay { get; set; }
    public string? EndDay { get; set; }
    public string ActivityKind { get; set; } = "All";
    public string? AgentId { get; set; }
    public bool IncludeUnconfirmed { get; set; }
    public string Search { get; set; } = "";
    public string? Operation { get; set; }
    public long BeforeId { get; set; } = long.MaxValue;
    public int Limit { get; set; } = 200;
}

public sealed class Totals
{
    public string AgentId { get; set; } = "";
    public string AgentName { get; set; } = "";
    public long RequestBytes { get; set; }
    public long Requests { get; set; }
    public long Files { get; set; }
    public long Records { get; set; }
    public long KnownSizeDelta { get; set; }
    public long UnknownSizeRecords { get; set; }
    public long UnconfirmedRequests { get; set; }
    public long FailedRequests { get; set; }
    public long NewFiles { get; set; }
    public long NewFileBytes { get; set; }
    public long NewFilesUnknownSize { get; set; }
    public long ExistingGrowthBytes { get; set; }
    public long GrowthFiles { get; set; }
}

public sealed record DayTotal(string Day, long RequestBytes, long Files, long Records,
    long NewFiles = 0, long NewFileBytes = 0, long NewFilesUnknownSize = 0,
    long ExistingGrowthBytes = 0, long GrowthFiles = 0);
public sealed class Overview
{
    public Totals Total { get; set; } = new();
    public List<Totals> Agents { get; set; } = [];
    public List<DayTotal> Days { get; set; } = [];
    public long? OldestUtc { get; set; }
    public long? FirstActivationUtc { get; set; }
    public long DataBytes { get; set; }
    public List<HealthEntry> Health { get; set; } = [];
    public List<CoverageSegment> Coverage { get; set; } = [];
}

public sealed record HealthEntry(long AtUtc, string Severity, string Message);
public sealed record CoverageSegment(long StartUtc, long? EndUtc, string State, string Detail);
public sealed class CollectorStatus
{
    public string State { get; set; } = "Offline";
    public string Detail { get; set; } = "无法连接后台采集器。";
    public long HeartbeatUtc { get; set; }
    public long StartedUtc { get; set; }
    public long EtwLost { get; set; }
    public long QueueDropped { get; set; }
    public long UnresolvedPaths { get; set; }
    public long CapturedOperations { get; set; }
    public long StoredRecords { get; set; }
    public bool IsElevated { get; set; }
}

public sealed class Request
{
    public string Command { get; set; } = "status";
    public QueryFilter? Filter { get; set; }
    public MonitorSettings? Settings { get; set; }
}

public sealed class Response
{
    public bool Ok { get; set; } = true;
    public string? Error { get; set; }
    public CollectorStatus? Status { get; set; }
    public MonitorSettings? Settings { get; set; }
    public Overview? Overview { get; set; }
    public List<Activity>? Activities { get; set; }
}
