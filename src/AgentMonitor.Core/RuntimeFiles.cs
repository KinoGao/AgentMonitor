using System.Text;
using System.Text.Json;

namespace AgentMonitor.Core;

public sealed class TaskFiles : IDisposable
{
    public string DirectoryPath { get; }
    public TaskFiles(string purpose)
    {
        DirectoryPath = Path.Combine(@"D:\tmp", $"agentmonitor-{purpose}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(DirectoryPath);
        foreach (var name in new[] { "TEMP", "TMP", "TMPDIR" }) Environment.SetEnvironmentVariable(name, DirectoryPath);
    }
    public void Dispose()
    {
        var full = Path.GetFullPath(DirectoryPath);
        if (!full.StartsWith(@"D:\tmp\agentmonitor-", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("拒绝清理不属于本进程的临时目录。");
        try { Directory.Delete(full, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"临时目录未清理：{full}；{ex.Message}"); }
    }
}

public static class ConfigurationFile
{
    public static MonitorSettings Load(string root)
    {
        var path = Path.Combine(root, "config", "settings.json");
        if (!File.Exists(path)) throw new FileNotFoundException("尚未安装配置，请先双击发布包最外层的 AgentMonitor.exe，完成首次安装。", path);
        var settings = JsonSerializer.Deserialize<MonitorSettings>(File.ReadAllText(path, Encoding.UTF8), Json.Options)
            ?? throw new InvalidDataException("配置为空。");
        settings.Validate();
        return settings;
    }
    public static void Save(string root, MonitorSettings settings, string temporaryDirectory)
    {
        settings.Validate();
        Directory.CreateDirectory(Path.Combine(root, "config"));
        var path = Path.Combine(root, "config", "settings.json");
        var staging = Path.Combine(temporaryDirectory, $"settings-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(staging, JsonSerializer.Serialize(settings, Json.Options), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(staging, path, null);
            else { File.Copy(staging, path); File.Delete(staging); }
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }
}

public sealed class BoundedLog(string root)
{
    private readonly object gate = new();
    public void Write(string text)
    {
        lock (gate)
        {
            try
            {
                var directory = Path.Combine(root, "logs"); Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, "collector.log");
                if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) File.Move(path, path + ".1", true);
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} {text}{Environment.NewLine}", Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(ex.Message); }
        }
    }
}
