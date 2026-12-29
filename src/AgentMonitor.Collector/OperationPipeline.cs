using AgentMonitor.Core;

namespace AgentMonitor.Collector;

internal sealed class OperationPipeline(VolumeResolver volumes, Action<Activity> save, Action unresolved)
{
    private sealed class Pending(Signal signal)
    {
        public Signal Signal = signal;
        public Signal? End;
        public string? Target;
    }
    private readonly Dictionary<ulong, Pending> pending = [];
    private readonly Dictionary<ulong, (string Path, long At)> names = [];
    private readonly Dictionary<ulong, (string Path, long At)> targets = [];
    private readonly ActivityAggregator aggregator = new(save);

    public void Accept(Signal signal)
    {
        if (signal.Kind == SignalKind.Name)
        {
            if (signal.FileKey != 0 && !string.IsNullOrEmpty(signal.Path)) names[signal.FileKey] = (signal.Path, signal.At);
            return;
        }
        if (signal.Kind == SignalKind.RenameTarget)
        {
            if (pending.TryGetValue(signal.Irp, out var rename) && rename.Signal.Kind == SignalKind.Rename) rename.Target = signal.Path;
            else targets[signal.Irp] = (signal.Path, signal.At);
            return;
        }
        if (signal.Kind == SignalKind.Complete)
        {
            if (!pending.TryGetValue(signal.Irp, out var op)) return;
            op.End = signal;
            if (op.Signal.Kind != SignalKind.Rename) { Finalize(op); pending.Remove(signal.Irp); }
            return;
        }
        if (signal.Irp == 0) { Finalize(new(signal)); return; }
        if (pending.Remove(signal.Irp, out var earlier)) Finalize(earlier);
        var item = new Pending(signal);
        if (targets.Remove(signal.Irp, out var target) && Math.Abs(target.At - signal.At) < 2000) item.Target = target.Path;
        pending[signal.Irp] = item;
        if (pending.Count > 100_000) Flush(signal.At, true);
    }

    private void Finalize(Pending pending)
    {
        var s = pending.Signal;
        var completion = pending.End is null || pending.End.Status == 0x103 ? Completion.Unconfirmed : pending.End.Status >= 0 ? Completion.Succeeded : Completion.Failed;
        var path = s.Path;
        if (string.IsNullOrEmpty(path) && names.TryGetValue(s.FileKey, out var name) && name.At <= s.At + 2000) path = name.Path;
        if (string.IsNullOrEmpty(path)) { unresolved(); return; }
        var kind = s.Kind switch
        {
            SignalKind.Write => Operation.Write, SignalKind.Rename => Operation.Rename, SignalKind.Delete => Operation.Delete,
            SignalKind.SetLength => Operation.SetLength, _ => Operation.Create
        };
        if (s.Kind == SignalKind.Open)
        {
            // CreateFile is also used to open existing files. Only FILE_CREATED,
            // FILE_SUPERSEDED and FILE_OVERWRITTEN confirm a mutating open.
            if (completion == Completion.Succeeded)
            {
                if (pending.End!.Extra == 2) kind = Operation.Create;
                else if (pending.End.Extra is 0 or 3) kind = Operation.Truncate;
                else return;
            }
            else if (s.Disposition == 2) kind = Operation.Create;
            else if (s.Disposition is 0 or 4 or 5) kind = Operation.Truncate;
            else return;
        }
        try
        {
            var snapshot = volumes.Inspect(path, kind == Operation.Write);
            string? newPath = null;
            if (kind == Operation.Rename && !string.IsNullOrEmpty(pending.Target))
            {
                var target = volumes.Inspect(pending.Target);
                if (!target.Path.Equals(snapshot.Path, StringComparison.OrdinalIgnoreCase)) newPath = target.Path;
                // The new path can preserve the file ID and metadata after a successful rename.
                if (completion == Completion.Succeeded && target.Exists && target.OnCVolume && !snapshot.Exists)
                    snapshot = target with { Path = snapshot.Path };
            }
            if (snapshot.VolumeEvidence == "卷未确认") unresolved();
            aggregator.Add(new(s.At, s.Process, kind, path, s.Bytes, completion, pending.End?.Status, newPath, s.FileKey), snapshot);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { unresolved(); }
    }

    public void Flush(long now, bool all = false)
    {
        foreach (var item in pending.Where(p => all || p.Value.Signal.At < now - 2000 ||
                     (p.Value.Signal.Kind == SignalKind.Rename && p.Value.End is not null && p.Value.Signal.At < now - 500)).ToArray())
        { Finalize(item.Value); pending.Remove(item.Key); }
        aggregator.Flush(now, all);
        foreach (var key in targets.Where(p => p.Value.At < now - 5000).Select(p => p.Key).ToArray()) targets.Remove(key);
        if (names.Count > 100_000)
            foreach (var key in names.OrderBy(p => p.Value.At).Take(25_000).Select(p => p.Key).ToArray()) names.Remove(key);
    }
}
