using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using BepInEx.Logging;
using Newtonsoft.Json.Linq;
using PeakCompanion.UI;

namespace PeakCompanion.Bridge
{
    public sealed class DiscoveredLocalWorld
    {
        public string InstanceId { get; set; } = string.Empty;
        public string CompanionName { get; set; } = string.Empty;
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 18765;
        public int ConfiguredPort { get; set; } = 18765;
        public int Pid { get; set; }
        public bool Paused { get; set; }
        public bool Connected { get; set; }
        public long UpdatedAt { get; set; }
    }

    /// <summary>
    /// 扫描本机 %LOCALAPPDATA%\Coopanion\peak-worlds\*.json 占位记录，发现当前正在运行的所有本地 PEAK World 实例，
    /// 供游戏内 Alt+C 面板一键切换连接的实体（支持单机多开，不含任何密钥）。
    /// </summary>
    public static class LocalWorldDiscovery
    {
        private const long StaleHeartbeatMs = 180_000;

        public static string ResolveDiscoveryDirectory()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                return Path.Combine(localAppData, "Coopanion", "peak-worlds");
            }
            return Path.Combine(Path.GetTempPath(), "coopanion-peak-worlds");
        }

        public static List<DiscoveredLocalWorld> ScanRunningWorlds(ManualLogSource log = null)
        {
            var results = new List<DiscoveredLocalWorld>();
            string dir = ResolveDiscoveryDirectory();
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                return results;
            }

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string[] files;
            try
            {
                files = Directory.GetFiles(dir, "*.json");
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[Discovery] 读取本地 World 目录失败: {ex.Message}");
                return results;
            }

            for (int i = 0; i < files.Length; i++)
            {
                string file = files[i];
                try
                {
                    string raw = File.ReadAllText(file);
                    if (string.IsNullOrWhiteSpace(raw)) continue;

                    JObject obj = JObject.Parse(raw);
                    string instanceId = (obj.Value<string>("instanceId") ?? string.Empty).Trim();
                    int port = obj.Value<int?>("port") ?? 0;
                    int pid = obj.Value<int?>("pid") ?? 0;
                    long updatedAt = obj.Value<long?>("updatedAt") ?? 0;

                    if (string.IsNullOrEmpty(instanceId) || port < 1024 || port > 65535 || pid <= 0)
                    {
                        continue;
                    }

                    if (!IsProcessAlive(pid))
                    {
                        continue;
                    }

                    if (updatedAt > 0 && (nowMs - updatedAt) > StaleHeartbeatMs)
                    {
                        continue;
                    }

                    string name = (obj.Value<string>("companionName") ?? string.Empty).Trim();
                    string host = (obj.Value<string>("host") ?? string.Empty).Trim();
                    int configuredPort = obj.Value<int?>("configuredPort") ?? port;

                    results.Add(new DiscoveredLocalWorld
                    {
                        InstanceId = instanceId,
                        CompanionName = string.IsNullOrEmpty(name) ? Loc.T("小伴", "Companion") : name,
                        Host = string.IsNullOrEmpty(host) ? "127.0.0.1" : host,
                        Port = port,
                        ConfiguredPort = configuredPort >= 1024 && configuredPort <= 65535 ? configuredPort : port,
                        Pid = pid,
                        Paused = obj.Value<bool?>("paused") ?? false,
                        Connected = obj.Value<bool?>("connected") ?? false,
                        UpdatedAt = updatedAt
                    });
                }
                catch
                {
                    // 忽略正在原子写入或格式损坏的单个文件
                }
            }

            results.Sort((a, b) =>
            {
                int cmp = a.Port.CompareTo(b.Port);
                if (cmp != 0) return cmp;
                return string.Compare(a.CompanionName, b.CompanionName, StringComparison.OrdinalIgnoreCase);
            });
            return results;
        }

        private static bool IsProcessAlive(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                using (Process proc = Process.GetProcessById(pid))
                {
                    return !proc.HasExited;
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
