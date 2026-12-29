using AgentMonitor.Core;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace AgentMonitor.Collector;

internal enum SignalKind { Write, Open, Rename, Delete, SetLength, Complete, Name, RenameTarget }
internal sealed record Signal(SignalKind Kind, long At, ProcessIdentity Process, ulong Irp = 0, ulong FileKey = 0,
    string Path = "", long Bytes = 0, int Disposition = 0, int Status = 0, ulong Extra = 0);

internal sealed class CaptureEngine(ProcessTracker processes, Action<Signal> enqueue, Action<string, string> health)
{
    private const string SessionName = "AgentMonitor.CVolume.v1";
    private static readonly Guid FileProvider = new("edd08927-9cc4-4e65-b970-c2560fb5c289");
    private TraceEventSession? session;
    private Task? pump;
    private volatile bool stopping;
    public long Lost => session?.Source.EventsLost ?? 0;

    public void Start()
    {
        if (session is not null) return;
        stopping = false;
        // Reclaim only our named ETW session after an unclean exit.
        if (TraceEventSession.GetActiveSessionNames().Contains(SessionName, StringComparer.OrdinalIgnoreCase))
        {
            using var abandoned = new TraceEventSession(SessionName, TraceEventSessionOptions.Attach);
            abandoned.Stop();
            health("Warning", "回收了上次异常退出遗留的 ETW 会话；此前可能存在采集缺口。");
        }
        var current = new TraceEventSession(SessionName) { StopOnDispose = true, BufferSizeMB = 64 };
        try
        {
            // Accessing Source starts a session, so select the system logger first.
            current.EnableKernelProvider(KernelTraceEventParser.Keywords.Process | KernelTraceEventParser.Keywords.Thread |
                KernelTraceEventParser.Keywords.FileIO | KernelTraceEventParser.Keywords.FileIOInit | KernelTraceEventParser.Keywords.DiskFileIO);
            var kernel = current.Source.Kernel;
            kernel.ProcessStart += e =>
            {
                var native = ProcessSnapshot.Get(e.ProcessID);
                var eventTime = Utc(e);
                var sameLifetime = native.StartUtc is { } start && start <= eventTime + 1 && eventTime - start < 5000;
                processes.Add(e.ProcessID, e.ParentID, sameLifetime ? native.StartUtc!.Value : eventTime,
                    sameLifetime && !string.IsNullOrEmpty(native.Image) ? native.Image : e.ImageFileName);
            };
            kernel.ProcessDCStart += e =>
            {
                var native = ProcessSnapshot.Get(e.ProcessID);
                if (native.StartUtc is { } start) processes.Add(e.ProcessID, e.ParentID, start, string.IsNullOrEmpty(native.Image) ? e.ImageFileName : native.Image);
            };
            kernel.ProcessStop += e => processes.End(e.ProcessID, Utc(e));
            kernel.FileIOWrite += e => enqueue(new(SignalKind.Write, Utc(e), Identity(e), e.IrpPtr, e.FileKey, e.FileName, (uint)e.IoSize));
            kernel.FileIOCreate += e =>
            {
                if ((int)e.CreateDisposition != 1) enqueue(new(SignalKind.Open, Utc(e), Identity(e), e.IrpPtr, 0, e.FileName, Disposition: (int)e.CreateDisposition));
            };
            kernel.FileIORename += e => enqueue(new(SignalKind.Rename, Utc(e), Identity(e), e.IrpPtr, e.FileKey, e.FileName));
            kernel.FileIODelete += e => enqueue(new(SignalKind.Delete, Utc(e), Identity(e), e.IrpPtr, e.FileKey, e.FileName));
            kernel.FileIOSetInfo += e =>
            {
                if (e.InfoClass is 19 or 20) enqueue(new(SignalKind.SetLength, Utc(e), Identity(e), e.IrpPtr, e.FileKey, e.FileName));
            };
            kernel.FileIOOperationEnd += e => enqueue(new(SignalKind.Complete, Utc(e), ProcessIdentity.Unknown(0, 0), e.IrpPtr, Status: e.NtStatus, Extra: e.ExtraInfo));
            kernel.FileIOName += e => enqueue(new(SignalKind.Name, Utc(e), ProcessIdentity.Unknown(0, 0), FileKey: e.FileKey, Path: e.FileName));
            kernel.FileIOFileCreate += e => enqueue(new(SignalKind.Name, Utc(e), ProcessIdentity.Unknown(0, 0), FileKey: e.FileKey, Path: e.FileName));
            current.Source.Dynamic.All += e =>
            {
                if (e.ProviderGuid != FileProvider || (int)e.ID != 27) return;
                try
                {
                    enqueue(new(SignalKind.RenameTarget, Utc(e), Identity(e),
                        Convert.ToUInt64(e.PayloadByName("Irp")), Convert.ToUInt64(e.PayloadByName("FileKey")),
                        Convert.ToString(e.PayloadByName("FilePath")) ?? ""));
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidCastException or FormatException)
                { health("Warning", "当前 Windows 的重命名路径事件无法解析：" + ex.Message); }
            };
            try { current.EnableProvider(FileProvider, TraceEventLevel.Informational, 0x800); }
            catch (Exception ex) { health("Warning", "重命名目标路径提供程序不可用；仍记录重命名请求：" + ex.Message); }
            ProcessSnapshot.Populate(processes);
            session = current;
            pump = Task.Run(() =>
            {
                try { current.Source.Process(); }
                catch (Exception ex) when (stopping) { System.Diagnostics.Debug.WriteLine(ex); }
                catch (Exception ex) { health("Error", "ETW 采集已中断：" + ex.Message); }
                if (!stopping) health("Error", "ETW 事件流意外结束；本次采集已中断。");
            });
        }
        catch { current.Dispose(); throw; }
    }

    private static long Utc(TraceEvent e) => new DateTimeOffset(e.TimeStamp.ToUniversalTime()).ToUnixTimeMilliseconds();
    private ProcessIdentity Identity(TraceEvent e) => processes.Resolve(e.ProcessID, Utc(e));

    public async Task Stop()
    {
        stopping = true;
        var current = Interlocked.Exchange(ref session, null);
        if (current is null) return;
        current.Stop();
        current.Source.StopProcessing();
        if (pump is not null)
            try { await pump.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { health("Warning", "ETW 停止等待超时。"); }
        current.Dispose();
    }
}
