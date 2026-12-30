using AgentMonitor.Core;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;

namespace AgentMonitor.Desktop;

internal static class Display
{
    public static string Bytes(long value)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var amount = Math.Abs((double)value); var unit = 0;
        while (amount >= 1024 && unit < units.Length - 1) { amount /= 1024; unit++; }
        return $"{(value < 0 ? "−" : "")}{amount:0.##} {units[unit]}";
    }
    public static string Delta(long value) => (value > 0 ? "+" : "") + Bytes(value);
    public static string Time(long? utc) => utc is { } value ? DateTimeOffset.FromUnixTimeMilliseconds(value).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff") : "未获取";
    public static string State(string value) => value switch
    { "Running" => "正在采集", "Paused" => "已暂停", "Stopped" => "已停止", "Faulted" => "采集异常", "Starting" => "正在启动", _ => "后台离线" };
}

internal sealed record FilterItem(string Id, string Name);
internal sealed record DayView(string DayLabel, string Description, double Ratio)
{
    public GridLength Filled => new(Math.Clamp(Ratio, 0, 1), GridUnitType.Star);
    public GridLength Empty => new(1 - Math.Clamp(Ratio, 0, 1), GridUnitType.Star);
}
internal sealed class AgentView(Totals totals, string kind = "All")
{
    public string AgentName => totals.AgentName;
    public long RankValue => kind switch { "NewFiles" => totals.NewFileBytes, "Growth" => totals.ExistingGrowthBytes, _ => totals.RequestBytes };
    public string BytesText => kind == "NewFiles" && totals.NewFiles > 0 && totals.NewFilesUnknownSize == totals.NewFiles ? "未知" : Display.Bytes(RankValue);
    public string FilesText => (kind switch { "NewFiles" => totals.NewFiles, "Growth" => totals.GrowthFiles, _ => totals.Files }).ToString("N0");
    public string RequestsText => (kind == "NewFiles" ? totals.NewFilesUnknownSize : totals.Requests).ToString("N0");
    public string UnknownText => totals.UnconfirmedRequests.ToString("N0");
}

internal sealed class ActivityView(Activity row, string kind = "All")
{
    public Activity Row => row;
    public string TimeText => DateTimeOffset.FromUnixTimeMilliseconds(row.FirstUtc).ToLocalTime().ToString("MM-dd HH:mm:ss.fff");
    public string AgentProcess => $"{row.AgentName} / {row.ProcessName} ({row.Pid})";
    public string Path => row.Path;
    public string FileName => System.IO.Path.GetFileName(row.Path.TrimEnd('\\')) is { Length: > 0 } name ? name : row.Path;
    public string DirectoryText => System.IO.Path.GetDirectoryName(row.Path) ?? row.Path;
    public string ProcessLabel => $"{row.ProcessName} · {row.Pid}";
    public string NewPathText => row.Operation == Operation.Rename ? row.NewPath ?? "未获取，无法确认最终位置" : "—";
    public string AttributionText => $"{row.AgentName} · {row.Attribution}\n根进程 PID：{(row.RootPid == 0 ? "未确认" : row.RootPid)}";
    public string ActivityTimesText => $"{Display.Time(row.FirstUtc)}\n{Display.Time(row.LastUtc)}";
    public string CreationText => Display.Time(row.CreationUtc);
    public string SizeObservationText => $"{SizeText}\n{Display.Time(kind == "NewFiles" ? row.LatestSizeObservedUtc : row.SizeObservedUtc)}{(kind == "NewFiles" ? "\n所选范围内最后观测，可能继续变化" : "")}";
    public string SizeDeltaText => row.SizeDelta is { } delta ? Display.Delta(delta) : "未知（缺少前后观测）";
    public string CompletionDetail => $"{Display.Bytes(row.RequestBytes)} · {row.RequestCount:N0} 次请求\n成功 {row.SuccessCount:N0} / 失败 {row.FailedCount:N0} / 未确认 {row.UnknownCount:N0}\nNTSTATUS：{row.NtStatus ?? "未获取"}";
    public string BytesText => kind switch
    {
        "NewFiles" => SizeText,
        "Growth" => row.SizeDelta is { } growth ? Display.Delta(growth) : "未知",
        _ => row.Operation == Operation.Write ? Display.Bytes(row.RequestBytes) : "—"
    };
    public string SizeText => (kind == "NewFiles" ? row.LatestFileSize : row.FileSize) is { } value ? Display.Bytes(value) : "未获取";
    public string CompletionText => row.UnknownCount == row.RequestCount ? "未确认" : row.FailedCount == row.RequestCount ? "返回失败"
        : row.SuccessCount == row.RequestCount ? "返回成功" : "混合状态";
    public string OperationText => row.Operation switch
    {
        Operation.Write => row.RequestCount > 1 ? $"写入 ×{row.RequestCount}" : "写入",
        Operation.Create => row.SuccessCount > 0 ? "创建" : "创建请求", Operation.Truncate => "截断 / 覆盖",
        Operation.Rename => "重命名请求", Operation.Delete => "删除请求", Operation.SetLength => "大小设置", _ => "未确认"
    };
    public string Detail => $"""
        文件：{row.Path}
        重命名目标：{(row.Operation == Operation.Rename ? row.NewPath ?? "未获取，不能据此推断最终位置" : "—")}
        Agent：{row.AgentName}　归属依据：{row.Attribution}　根进程 PID：{(row.RootPid == 0 ? "未确认" : row.RootPid)}
        进程：{row.Executable}　PID：{row.Pid}　生命周期：{row.ProcessKey}
        首次活动：{Display.Time(row.FirstUtc)}　末次活动：{Display.Time(row.LastUtc)}　请求次数：{row.RequestCount:N0}
        创建时间：{Display.Time(row.CreationUtc)}　文件大小观测：{SizeText}　观测时间：{Display.Time(row.SizeObservedUtc)}
        已观测大小变化：{(row.SizeDelta is { } delta ? Display.Delta(delta) : "未知（缺少前后观测）")}　卷依据：{row.VolumeEvidence}
        累计写入请求量：{Display.Bytes(row.RequestBytes)}　返回成功：{row.SuccessCount}　返回失败：{row.FailedCount}　未确认：{row.UnknownCount}　NTSTATUS：{row.NtStatus ?? "未获取"}
        说明：元数据是采集后的观测值；并发修改可能影响大小归因。删除请求返回成功仍可能处于等待关闭状态。
        """;
}

internal sealed class CleanupCandidateView(CleanupCandidate candidate, DateTime cutoffUtc) : INotifyPropertyChanged
{
    private bool selected;
    private bool canSelect = true;
    private string statusText = $"临时目录内，{cutoffUtc.ToLocalTime():yyyy-MM-dd HH:mm} 前未修改";
    public CleanupCandidate Candidate { get; } = candidate;
    public bool Consumed { get; set; }
    public string Path => Candidate.Path;
    public string SizeText => Display.Bytes(Candidate.Size);
    public string ModifiedText => Candidate.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public bool Selected
    {
        get => selected;
        set { if (selected == value) return; selected = value; OnPropertyChanged(); }
    }
    public bool CanSelect
    {
        get => canSelect;
        set { if (canSelect == value) return; canSelect = value; OnPropertyChanged(); }
    }
    public string StatusText
    {
        get => statusText;
        set { if (statusText == value) return; statusText = value; OnPropertyChanged(); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
}
