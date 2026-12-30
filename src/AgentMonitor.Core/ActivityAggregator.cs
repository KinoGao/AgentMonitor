namespace AgentMonitor.Core;

public sealed class ActivityAggregator
{
    private readonly Dictionary<string, Activity> writes = [];
    private readonly Dictionary<string, (long? Size, long? Created, long At)> observations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> pathIdentities = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<Activity> save;
    private readonly TimeZoneInfo zone;

    public ActivityAggregator(Action<Activity> save, TimeZoneInfo? zone = null)
    { this.save = save; this.zone = zone ?? TimeZoneInfo.Local; }

    public void Add(CapturedOperation operation, FileSnapshot file)
    {
        if (!file.OnCVolume || file.IsDirectory) return;
        var identity = file.Identity;
        if (file.Exists) pathIdentities[file.Path] = identity;
        else if (pathIdentities.TryGetValue(file.Path, out var earlierIdentity)) identity = earlierIdentity;
        // A successful deletion may already be gone; preserve its observed identity.
        if (!file.Exists && observations.TryGetValue(file.Path, out var byPath))
            observations.TryAdd(identity, byPath);
        observations.TryGetValue(identity, out var previous);
        var failed = operation.Completion == Completion.Failed;
        long? after = operation.Kind == Operation.Delete && operation.Completion == Completion.Succeeded && !file.Exists ? 0 : file.Size;
        long? before = operation.Kind == Operation.Create && operation.Completion == Completion.Succeeded ? 0 : previous.Size;
        long? delta = failed ? 0 : before is { } b && after is { } a ? a - b : null;
        if (!failed)
        {
            var state = (after, file.CreationUtc ?? previous.Created, file.ObservedUtc);
            observations[identity] = state;
            observations[file.Path] = state;
        }
        var p = operation.Process;
        var record = new Activity
        {
            FirstUtc = operation.AtUtc, LastUtc = operation.AtUtc,
            LocalDay = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(operation.AtUtc), zone).ToString("yyyy-MM-dd"),
            AgentId = p.AgentId, AgentName = p.AgentName, Pid = p.Pid, ProcessKey = p.Key, ProcessName = p.ProcessName,
            Executable = p.ImagePath, RootPid = p.RootPid, Attribution = p.Attribution, Operation = operation.Kind,
            Path = file.Path, NewPath = operation.NewPath, FileIdentity = identity, VolumeEvidence = file.VolumeEvidence,
            RequestBytes = operation.Bytes, CreationUtc = file.CreationUtc ?? previous.Created, FileSize = failed ? null : after, SizeDelta = delta,
            SizeObservedUtc = failed || after is null ? null : file.ObservedUtc,
            SuccessCount = operation.Completion == Completion.Succeeded ? 1 : 0,
            FailedCount = failed ? 1 : 0, UnknownCount = operation.Completion == Completion.Unconfirmed ? 1 : 0,
            NtStatus = operation.NtStatus is { } s ? $"0x{(uint)s:X8}" : null
        };
        if (operation.Kind != Operation.Write) { save(record); return; }
        var key = $"{p.Key}|{identity}|{operation.AtUtc / 1000}";
        if (!writes.TryGetValue(key, out var aggregate)) { writes[key] = record; return; }
        aggregate.FirstUtc = Math.Min(aggregate.FirstUtc, record.FirstUtc);
        aggregate.LastUtc = Math.Max(aggregate.LastUtc, record.LastUtc);
        aggregate.RequestBytes += record.RequestBytes; aggregate.RequestCount++;
        aggregate.SuccessCount += record.SuccessCount; aggregate.FailedCount += record.FailedCount; aggregate.UnknownCount += record.UnknownCount;
        if (record.FileSize is not null && record.SizeObservedUtc is { } observed &&
            (aggregate.SizeObservedUtc is null || observed >= aggregate.SizeObservedUtc))
        { aggregate.FileSize = record.FileSize; aggregate.SizeObservedUtc = observed; }
        aggregate.CreationUtc ??= record.CreationUtc;
        aggregate.SizeDelta = aggregate.SizeDelta is { } x && record.SizeDelta is { } y ? x + y : null;
        if (aggregate.NtStatus != record.NtStatus) aggregate.NtStatus = "多个状态";
    }

    public void Flush(long nowUtc, bool all = false)
    {
        foreach (var item in writes.Where(x => all || x.Value.LastUtc < nowUtc - 1500).ToArray())
        { save(item.Value); writes.Remove(item.Key); }
        if (observations.Count > 100_000)
        {
            foreach (var key in observations.OrderBy(p => p.Value.At).Take(observations.Count - 75_000).Select(p => p.Key).ToArray()) observations.Remove(key);
            foreach (var path in pathIdentities.Where(p => !observations.ContainsKey(p.Value)).Select(p => p.Key).ToArray()) pathIdentities.Remove(path);
        }
    }
}
