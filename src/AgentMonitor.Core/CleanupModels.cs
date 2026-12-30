namespace AgentMonitor.Core;

/// <summary>A display snapshot. Only the cleaner-issued Id authorizes a later deletion.</summary>
public sealed record CleanupCandidate(string Id, string Path, long Size, DateTime LastWriteUtc);

public sealed record CleanupScanResult(IReadOnlyList<CleanupCandidate> Candidates, int SkippedCount,
    bool Truncated, DateTime CutoffUtc);

public enum CleanupItemStatus { Deleted, Skipped, Cancelled }

public sealed record CleanupItemResult(string Id, string Path, CleanupItemStatus Status, string Detail);

/// <summary>DeletedBytes is the logical length of deleted files, not a free-space measurement.</summary>
public sealed record CleanupResult(int DeletedCount, long DeletedBytes, int SkippedCount, bool Cancelled,
    IReadOnlyList<CleanupItemResult> Items);
