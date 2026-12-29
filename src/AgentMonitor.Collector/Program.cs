using System.Text.Json;
using AgentMonitor.Core;

namespace AgentMonitor.Collector;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var temporary = new TaskFiles("collector");
        var root = @"D:\AgentMonitor";
        var rootIndex = Array.IndexOf(args, "--root");
        if (rootIndex >= 0 && rootIndex + 1 < args.Length) root = Path.GetFullPath(args[rootIndex + 1]);
        var commandIndex = Array.IndexOf(args, "--command");
        if (commandIndex >= 0 && commandIndex + 1 < args.Length)
        {
            try
            {
                var response = await PipeProtocol.Call(new() { Command = args[commandIndex + 1], Filter = new() { IncludeUnconfirmed = args.Contains("--include-unconfirmed") } }, 10000);
                Console.WriteLine(JsonSerializer.Serialize(response, Json.Options)); return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 2; }
        }
        using var mutex = new Mutex(false, @"Global\AgentMonitor.Collector.v1", out var owner);
        if (!owner) { Console.Error.WriteLine("后台采集器已经运行。"); return 3; }
        try
        {
            await using var host = new CollectorHost(root, temporary.DirectoryPath);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; _ = PipeProtocol.Call(new() { Command = "shutdown" }); };
            await host.Start();
            Console.WriteLine("AgentMonitor 后台已启动。关闭桌面查看界面不会停止采集。");
            await host.Serve(); return 0;
        }
        catch (Exception ex) { new BoundedLog(root).Write(ex.ToString()); Console.Error.WriteLine(ex.Message); return 1; }
    }
}
