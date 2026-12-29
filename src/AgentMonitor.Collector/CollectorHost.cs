using System.Globalization;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Channels;
using AgentMonitor.Core;

namespace AgentMonitor.Collector;

internal sealed class CollectorHost : IAsyncDisposable
{
    private readonly string root, temporary;
    private MonitorSettings settings;
    private readonly MonitorStore store;
    private readonly BoundedLog log;
    private readonly ProcessTracker processes;
    private readonly Channel<Signal> queue = Channel.CreateBounded<Signal>(new BoundedChannelOptions(100_000) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly SemaphoreSlim transition = new(1, 1), pipelineGate = new(1, 1);
    private readonly OperationPipeline pipeline;
    private readonly List<Activity> batch = [];
    private readonly CancellationTokenSource stop = new();
    private CaptureEngine? capture;
    private Task? worker;
    private string state = "Starting", detail = "正在启动后台采集器。";
    private string? captureFailure;
    private long dropped, unresolved, stored, operations, previousLost, accumulatedLost, previousDropped;
    private readonly long started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public CancellationToken StopToken => stop.Token;

    public CollectorHost(string root, string temporary)
    {
        this.root = root; this.temporary = temporary;
        settings = ConfigurationFile.Load(root);
        if (string.IsNullOrWhiteSpace(settings.ControlUserSid)) throw new InvalidDataException("缺少控制用户，请重新运行安装程序。");
        log = new(root); store = new(root); processes = new(settings.Agents);
        store.RecoverCoverage(started);
        pipeline = new(new VolumeResolver(), a => { batch.Add(a); Interlocked.Increment(ref operations); }, () => Interlocked.Increment(ref unresolved));
    }

    public async Task Start()
    {
        worker = Task.Run(Work);
        await ChangeState(settings.DesiredState, false);
    }

    public async Task Serve() => await PipeProtocol.Serve(settings.ControlUserSid, Handle, stop.Token);

    private async Task<Response> Handle(Request request)
    {
        switch (request.Command)
        {
            case "status": return new() { Status = Status() };
            case "overview": return new() { Status = Status(), Overview = store.QueryOverview(request.Filter ?? new()) };
            case "activities": return new() { Status = Status(), Activities = store.QueryActivities(request.Filter ?? new()) };
            case "settings": return new() { Settings = Clone(settings), Status = Status() };
            case "pause": await ChangeState("Paused", true); return new() { Status = Status() };
            case "resume": await ChangeState("Running", true); return new() { Status = Status() };
            case "stop": await ChangeState("Stopped", true); return new() { Status = Status() };
            case "save-settings":
                await transition.WaitAsync(stop.Token);
                try
                {
                    var next = request.Settings ?? throw new ArgumentException("缺少设置。");
                    next.ControlUserSid = settings.ControlUserSid; next.DesiredState = settings.DesiredState; next.Validate();
                    ConfigurationFile.Save(root, next, temporary); settings = Clone(next); processes.UpdateRules(settings.Agents);
                    if (!store.Retain(settings.RetentionDays, Budget, Now)) throw new IOException("数据库无法缩减至指定容量，请查看采集健康状态。");
                    Health("Info", "设置已保存；识别规则对后续事件生效，历史归属保持原记录。");
                    return new() { Settings = Clone(settings), Status = Status() };
                }
                finally { transition.Release(); }
            case "shutdown":
                // Delay cancellation until the final reply has reached the client.
                _ = Task.Run(async () => { await Task.Delay(300); stop.Cancel(); });
                return new() { Status = Status() };
            default: throw new ArgumentException("未知的本地命令。");
        }
    }

    private static MonitorSettings Clone(MonitorSettings value) => JsonSerializer.Deserialize<MonitorSettings>(JsonSerializer.Serialize(value, Json.Options), Json.Options)!;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private long Budget => (long)settings.MaxStorageMb * 1024 * 1024;

    public CollectorStatus Status() => new()
    {
        State = state, Detail = detail, StartedUtc = started, HeartbeatUtc = Now,
        EtwLost = accumulatedLost + (capture?.Lost ?? 0), QueueDropped = Interlocked.Read(ref dropped),
        UnresolvedPaths = Interlocked.Read(ref unresolved), StoredRecords = Interlocked.Read(ref stored), CapturedOperations = Interlocked.Read(ref operations),
        IsElevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)
    };

    private async Task ChangeState(string desired, bool persist)
    {
        await transition.WaitAsync();
        try
        {
            if (persist)
            {
                settings.DesiredState = desired; ConfigurationFile.Save(root, settings, temporary);
            }
            if (desired == "Running" && state == "Running") return;
            await StopCapture();
            if (desired == "Running")
            {
                try
                {
                    if (!store.Retain(settings.RetentionDays, Budget, Now)) throw new IOException("监控数据已达到容量上限且无法释放空间。");
                    processes.UpdateRules(settings.Agents);
                    captureFailure = null;
                    capture = new(processes, signal => { if (!queue.Writer.TryWrite(signal)) Interlocked.Increment(ref dropped); }, Health);
                    capture.Start();
                    SetState("Running", "正在记录 C 盘实际卷上的文件活动；界面关闭后继续采集。");
                }
                catch (Exception ex)
                {
                    await StopCapture(); SetState("Faulted", "采集未启动：" + ex.Message); Health("Error", detail);
                }
            }
            else SetState(desired, desired == "Paused" ? "已暂停；此期间不采集，点击继续可恢复。" : "已停止采集；控制后台仍运行，可随时重新开始。");
        }
        finally { transition.Release(); }
    }

    private void SetState(string value, string message)
    { state = value; detail = message; store.BeginState(value, message); log.Write($"{value}: {message}"); }

    private async Task StopCapture()
    {
        var current = capture; capture = null;
        if (current is not null) { accumulatedLost += current.Lost; previousLost = accumulatedLost; await current.Stop(); }
        await pipelineGate.WaitAsync();
        try
        {
            while (queue.Reader.TryRead(out var signal)) pipeline.Accept(signal);
            pipeline.Flush(Now, true); Commit();
        }
        finally { pipelineGate.Release(); }
    }

    private void Commit()
    {
        if (batch.Count == 0) return;
        // Keep headroom for WAL transactions and oversized paths, including managed logs.
        if (store.GetDataBytes() > Budget * 8 / 10 && !store.Retain(settings.RetentionDays, Budget * 9 / 10, Now))
            throw new IOException("无法在监控数据容量上限内保存记录。");
        for (var offset = 0; offset < batch.Count; offset += 100)
        {
            var page = batch.Skip(offset).Take(100).ToArray(); store.InsertBatch(page); Interlocked.Add(ref stored, page.Length);
        }
        batch.Clear();
    }

    private void Health(string severity, string message)
    {
        if (severity == "Error") Interlocked.Exchange(ref captureFailure, message);
        log.Write($"{severity}: {message}");
        try { store.AddHealth(severity, message); } catch (Exception ex) { log.Write(ex.Message); }
    }

    private async Task Work()
    {
        var heartbeat = 0L; var maintenance = 0L;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await pipelineGate.WaitAsync(stop.Token);
                try
                {
                    for (var count = 0; count < 10_000 && queue.Reader.TryRead(out var signal); count++) pipeline.Accept(signal);
                    pipeline.Flush(Now); Commit();
                }
                finally { pipelineGate.Release(); }
                var now = Now;
                if (now - heartbeat > 2000)
                {
                    heartbeat = now; store.SetMetadata("heartbeat", now.ToString(CultureInfo.InvariantCulture));
                    var lost = accumulatedLost + (capture?.Lost ?? 0); var lostQueue = Interlocked.Read(ref dropped);
                    if (lost > previousLost || lostQueue > previousDropped)
                    {
                        Health("Warning", $"记录存在缺失：ETW 新丢失 {lost - previousLost} 个事件，队列新丢弃 {lostQueue - previousDropped} 个信号。");
                        detail = "正在采集；本次运行曾发生事件丢失，请查看采集健康。";
                    }
                    previousLost = lost; previousDropped = lostQueue;
                }
                if (captureFailure is not null && state == "Running")
                {
                    var reason = captureFailure; await ChangeState("Stopped", false); SetState("Faulted", reason);
                }
                if (now - maintenance > 60_000)
                {
                    maintenance = now; processes.Prune(now);
                    if (!store.Retain(settings.RetentionDays, Budget, now)) throw new IOException("监控数据未能缩减到容量上限内。");
                    var drive = new DriveInfo(Path.GetPathRoot(root)!);
                    if (drive.AvailableFreeSpace < 64L * 1024 * 1024) throw new IOException("D 盘剩余空间不足 64 MB，已停止采集。");
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.Write(ex.ToString());
                try { await ChangeState("Stopped", false); SetState("Faulted", ex.Message); }
                catch (Exception secondary) { state = "Faulted"; detail = ex.Message; log.Write(secondary.ToString()); batch.Clear(); }
                Health("Error", "处理或保存事件失败：" + ex.Message);
            }
            try { await Task.Delay(150, stop.Token); } catch (OperationCanceledException) { break; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        if (worker is not null) await worker;
        try
        {
            await StopCapture(); store.BeginState("Offline", "后台正常退出；此后没有采集数据。");
            store.SetMetadata("heartbeat", Now.ToString(CultureInfo.InvariantCulture));
        }
        finally { store.Dispose(); transition.Dispose(); pipelineGate.Dispose(); stop.Dispose(); }
    }
}
