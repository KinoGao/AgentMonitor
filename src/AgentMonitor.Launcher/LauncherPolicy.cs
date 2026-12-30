using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace AgentMonitor.Launcher
{
    public enum LaunchAction { OpenInstalled, Install, MissingFiles }

    public static class LauncherPolicy
    {
        public static LaunchAction Decide(string packageRoot, string installRoot)
        {
            return Decide(packageRoot, installRoot, string.Empty);
        }

        public static LaunchAction Decide(string packageRoot, string installRoot, string packageVersion)
        {
            var completePackage = File.Exists(Path.Combine(packageRoot, "Install.ps1"))
                && File.Exists(Path.Combine(packageRoot, "desktop", "AgentMonitor.exe"))
                && File.Exists(Path.Combine(packageRoot, "collector", "AgentMonitor.Collector.exe"));
            if (IsInstalled(installRoot))
                return completePackage && IsOlderInstallation(installRoot, packageVersion)
                    ? LaunchAction.Install : LaunchAction.OpenInstalled;
            return completePackage ? LaunchAction.Install : LaunchAction.MissingFiles;
        }

        private static bool IsOlderInstallation(string installRoot, string packageVersion)
        {
            if (string.IsNullOrEmpty(packageVersion)) return false;
            try
            {
                var available = new Version(packageVersion);
                using (var stream = OpenManifest(installRoot))
                {
                    var manifest = new DataContractJsonSerializer(typeof(InstallManifest)).ReadObject(stream) as InstallManifest;
                    if (manifest == null || string.IsNullOrEmpty(manifest.Version)) return false;
                    var installed = new Version(manifest.Version);
                    return available.Major > installed.Major
                        || (available.Major == installed.Major && available.Minor > installed.Minor)
                        || (available.Major == installed.Major && available.Minor == installed.Minor && available.Build > installed.Build);
                }
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (SerializationException) { return false; }
            catch (ArgumentException) { return false; }
            catch (FormatException) { return false; }
            catch (OverflowException) { return false; }
        }

        public static bool IsInstalled(string installRoot)
        {
            if (!File.Exists(Path.Combine(installRoot, "app", "desktop", "AgentMonitor.exe"))
                || !File.Exists(Path.Combine(installRoot, "app", "collector", "AgentMonitor.Collector.exe"))
                || !File.Exists(Path.Combine(installRoot, "config", "settings.json"))) return false;
            try
            {
                using (var stream = OpenManifest(installRoot))
                {
                    var manifest = new DataContractJsonSerializer(typeof(InstallManifest)).ReadObject(stream) as InstallManifest;
                    return manifest != null && manifest.Product == "AgentMonitor"
                        && string.IsNullOrEmpty(manifest.UninstalledAt);
                }
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (SerializationException) { return false; }
        }

        private static MemoryStream OpenManifest(string installRoot)
        {
            // Windows PowerShell 5.1 writes UTF-8 JSON with a BOM; the Framework JSON reader rejects that prefix.
            var json = File.ReadAllText(Path.Combine(installRoot, "installed.json"), Encoding.UTF8);
            return new MemoryStream(Encoding.UTF8.GetBytes(json));
        }

        [DataContract]
        private sealed class InstallManifest
        {
            public InstallManifest() { Product = string.Empty; UninstalledAt = string.Empty; Version = string.Empty; }
            [DataMember(Name = "product")] public string Product { get; set; }
            [DataMember(Name = "uninstalledAt")] public string UninstalledAt { get; set; }
            [DataMember(Name = "version")] public string Version { get; set; }
        }
    }
}
