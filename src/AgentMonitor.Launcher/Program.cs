using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

[assembly: AssemblyTitle("AgentMonitor")]
[assembly: AssemblyDescription("AgentMonitor desktop launcher")]
[assembly: AssemblyCompany("KinoGao")]
[assembly: AssemblyProduct("AgentMonitor")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Kino (KinoGao)")]
[assembly: AssemblyVersion("1.0.1.0")]
[assembly: AssemblyFileVersion("1.0.1.0")]

namespace AgentMonitor.Launcher
{
    internal static class Program
    {
        private const string InstallRoot = @"D:\AgentMonitor";

        [STAThread]
        private static int Main()
        {
            try
            {
                var packageRoot = AppDomain.CurrentDomain.BaseDirectory;
                var action = LauncherPolicy.Decide(packageRoot, InstallRoot, typeof(Program).Assembly.GetName().Version.ToString());
                if (action == LaunchAction.MissingFiles)
                    throw new InvalidOperationException("请完整解压 AgentMonitor 发布包，再双击最外层的 AgentMonitor.exe。首次使用需要完成一次 Windows 管理员授权。");
                if (action == LaunchAction.Install) Install(packageRoot);
                if (!LauncherPolicy.IsInstalled(InstallRoot))
                    throw new InvalidOperationException("安装未完成。请重新双击发布包中的 AgentMonitor.exe，并完成 Windows 管理员授权。");

                var executable = Path.Combine(InstallRoot, "app", "desktop", "AgentMonitor.exe");
                Process.Start(new ProcessStartInfo(executable)
                {
                    WorkingDirectory = Path.GetDirectoryName(executable),
                    UseShellExecute = false
                });
                return 0;
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, "AgentMonitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        private static void Install(string packageRoot)
        {
            var temporary = Path.Combine(@"D:\tmp", "agentmonitor-launcher-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporary);
            try
            {
                var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
                var start = new ProcessStartInfo(powershell,
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + Path.Combine(packageRoot, "Install.ps1") + "\" -NoLaunch")
                {
                    WorkingDirectory = packageRoot,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (var name in new[] { "TEMP", "TMP", "TMPDIR" }) start.EnvironmentVariables[name] = temporary;
                using (var process = Process.Start(start))
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    var errors = process.StandardError.ReadToEndAsync();
                    process.WaitForExit();
                    if (process.ExitCode != 0)
                    {
                        var detail = errors.Result.Trim();
                        if (detail.Length > 1200) detail = detail.Substring(0, 1200);
                        throw new InvalidOperationException("安装未完成；如取消了 Windows 管理员授权，可以重新双击 AgentMonitor.exe。\n\n" + detail);
                    }
                    output.GetAwaiter().GetResult();
                }
            }
            finally
            {
                try { Directory.Delete(temporary, true); }
                catch (IOException error) { ReportCleanup(temporary, error); }
                catch (UnauthorizedAccessException error) { ReportCleanup(temporary, error); }
            }
        }

        private static void ReportCleanup(string path, Exception error)
        {
            MessageBox.Show("安装临时文件未能清理：\n" + path + "\n" + error.Message,
                "AgentMonitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
