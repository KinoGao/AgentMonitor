using System.Text.RegularExpressions;

namespace AgentMonitor.Core;

// A PID alone is never an identity. Keep each lifetime so delayed events and reused PIDs
// cannot inherit an Agent from an unrelated process. No command lines are retained.
public sealed class ProcessTracker
{
    private sealed record Entry(int Pid, int Parent, long Start, string Image, long? End = null);
    private readonly object gate = new();
    private readonly Dictionary<int, List<Entry>> entries = [];
    private List<(AgentRule Rule, Regex[] Patterns)> rules = [];
    private readonly Dictionary<string, ProcessIdentity> resolved = [];

    public ProcessTracker(IEnumerable<AgentRule> agents) => UpdateRules(agents);

    public void UpdateRules(IEnumerable<AgentRule> agents)
    {
        lock (gate)
        {
            rules = agents.Where(a => a.Enabled).Select(a => (a, a.ExecutablePatterns.Select(p =>
                new Regex("^" + Regex.Escape(p.Replace('/', '\\')).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)).ToArray())).ToList();
            resolved.Clear();
        }
    }

    public void Add(int pid, int parent, long startedUtc, string image)
    {
        if (pid < 0) return;
        lock (gate)
        {
            if (!entries.TryGetValue(pid, out var lifetimes)) entries[pid] = lifetimes = [];
            var same = lifetimes.FindIndex(p => Math.Abs(p.Start - startedUtc) < 2);
            if (same >= 0)
            {
                if (string.IsNullOrEmpty(lifetimes[same].Image))
                { lifetimes[same] = lifetimes[same] with { Image = image }; resolved.Clear(); }
                return;
            }
            // A missed stop is still bounded by the next observed lifetime.
            for (var i = 0; i < lifetimes.Count; i++)
                if (lifetimes[i].End is null && lifetimes[i].Start < startedUtc) lifetimes[i] = lifetimes[i] with { End = startedUtc - 1 };
            lifetimes.Add(new(pid, parent, startedUtc, image.Replace('/', '\\')));
            resolved.Clear();
        }
    }

    public void End(int pid, long atUtc)
    {
        lock (gate)
            if (entries.TryGetValue(pid, out var lives))
            {
                var index = lives.FindLastIndex(p => p.Start <= atUtc && (p.End is null || p.End >= atUtc));
                if (index >= 0) lives[index] = lives[index] with { End = atUtc };
            }
    }

    public ProcessIdentity Resolve(int pid, long atUtc)
    {
        lock (gate)
        {
            var process = Find(pid, atUtc);
            if (process is null) return ProcessIdentity.Unknown(pid, atUtc / 1000 * 1000);
            var key = $"{pid}:{process.Start}";
            if (resolved.TryGetValue(key, out var known)) return known;
            var current = process;
            var seen = new HashSet<int>();
            for (var depth = 0; current is not null && depth < 64 && seen.Add(current.Pid); depth++)
            {
                var match = rules.FirstOrDefault(r => r.Patterns.Any(p => p.IsMatch(current.Image))).Rule;
                if (match is not null)
                {
                    var identity = new ProcessIdentity(pid, process.Parent, process.Start, process.Image, match.Id, match.Name,
                        current.Pid, depth == 0 ? "程序路径命中" : "父子进程链");
                    resolved[key] = identity;
                    return identity;
                }
                current = Find(current.Parent, current.Start);
            }
            // Unknowns are not cached: a parent rundown may arrive later.
            return new(pid, process.Parent, process.Start, process.Image, "unknown", "未确认", 0, "未确认");
        }
    }

    private Entry? Find(int pid, long at) => entries.TryGetValue(pid, out var lives)
        ? lives.Where(p => p.Start <= at && (p.End is null || p.End >= at)).MaxBy(p => p.Start) : null;

    public void Prune(long nowUtc)
    {
        lock (gate)
        {
            // Preserve ancestors of live descendants, including exited launchers.
            var keep = new HashSet<(int, long)>();
            foreach (var entry in entries.Values.SelectMany(x => x).Where(e => e.End is null || e.End > nowUtc - 120_000).ToArray())
            {
                Entry? ancestor = entry;
                for (var i = 0; ancestor is not null && i < 64 && keep.Add((ancestor.Pid, ancestor.Start)); i++)
                    ancestor = Find(ancestor.Parent, ancestor.Start);
            }
            foreach (var pid in entries.Keys.ToArray())
            {
                entries[pid].RemoveAll(e => !keep.Contains((e.Pid, e.Start)));
                if (entries[pid].Count == 0) entries.Remove(pid);
            }
            resolved.Clear();
        }
    }
}
