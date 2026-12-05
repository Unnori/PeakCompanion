using System;
using System.IO;
using BepInEx.Logging;
using Newtonsoft.Json;
using Unity.Collections;
using UnityEngine;
using Zorro.Core.Serizalization;

namespace PeakCompanion.Core
{
    /// <summary>
    /// 伴侣 1 格背包持久化引擎（严格绑定当前局 RunId，零跨局带物、零 SL 刷物）：
    /// - 采用双通道事务语义：
    ///   1) Quicksave 快照（PeakCompanion_QuicksaveBag.json）：严格仅在原版 Peak.Quicksave.SaveNow()
    ///      保存玩家物品栏的同一瞬间落盘，在 Peak.Quicksave.DestroySaveData() 时清除；
    ///      读档（FinalizeRunSetup）时优先加载此快照，保证伴侣背包与玩家身上槽位 100% 事务一致
    ///      （既不会“存完退出再读档丢物品”，也不会“存完取出后不存退出再读档刷物品”）。
    ///   2) 会话实时缓存（PeakCompanion_SessionBag.json）：每次存取/消耗/F6 热重载时更新，
    ///      仅在同一局（RunId 匹配）发生 F6 热重载或断线重连且非 Quicksave 读档时兜底还原；
    ///      返回机场或开启新 RunId 局时自动清空。
    /// - 物品实例数据直接走《PEAK》原生 Zorro BinarySerializer / BinaryDeserializer，
    ///   100% 无损保留熟度、剩余次数、提灯/蜡烛开关与燃料等全部 DataEntry。
    /// </summary>
    public static class CompanionBagPersistence
    {
        private const string QuicksaveFileName = "PeakCompanion_QuicksaveBag.json";
        private const string SessionFileName = "PeakCompanion_SessionBag.json";

        [Serializable]
        public sealed class SavedBagRecord
        {
            public int Version = 1;
            public string RunId = string.Empty;
            public bool HasItem;
            public ushort ItemId;
            public bool LightOn;
            public string ItemDataBase64 = string.Empty;
            public string SavedAtUtc = string.Empty;
        }

        private static string QuicksavePath => Path.Combine(Application.persistentDataPath, QuicksaveFileName);
        private static string SessionPath => Path.Combine(Application.persistentDataPath, SessionFileName);

        public static string ResolveCurrentRunId()
        {
            try
            {
                if (RunManager.Instance != null && RunManager.Instance.RunId != Guid.Empty)
                {
                    return RunManager.Instance.RunId.ToString();
                }
            }
            catch { }

            return string.Empty;
        }

        public static void SaveQuicksaveSnapshot(
            string runId,
            bool hasItem,
            ushort itemId,
            ItemInstanceData data,
            bool lightOn,
            ManualLogSource log)
        {
            if (string.IsNullOrWhiteSpace(runId))
            {
                log?.LogInfo("[BagPersist] 当前无有效 RunId，跳过 Quicksave 伴侣背包落盘。");
                return;
            }

            WriteRecord(QuicksavePath, runId, hasItem, itemId, data, lightOn, "Quicksave", log);
        }

        public static void SaveSessionSnapshot(
            string runId,
            bool hasItem,
            ushort itemId,
            ItemInstanceData data,
            bool lightOn,
            ManualLogSource log)
        {
            if (string.IsNullOrWhiteSpace(runId)) return;
            WriteRecord(SessionPath, runId, hasItem, itemId, data, lightOn, "Session", log);
        }

        public static bool TryLoadForRun(
            string expectedRunId,
            bool preferQuicksave,
            out bool foundRecord,
            out bool hasItem,
            out ushort itemId,
            out ItemInstanceData data,
            out bool lightOn,
            out string sourceLabel,
            ManualLogSource log)
        {
            foundRecord = false;
            hasItem = false;
            itemId = 0;
            data = null;
            lightOn = false;
            sourceLabel = string.Empty;

            if (string.IsNullOrWhiteSpace(expectedRunId))
                return false;

            // Quicksave 读档时优先以 Quicksave 事务快照为准（哪怕快照记录的是空包，也不能回退去读旧 Session，防 SL 刷物！）
            if (preferQuicksave)
            {
                if (TryReadMatchingRecord(QuicksavePath, expectedRunId, out SavedBagRecord qsRec, log))
                {
                    foundRecord = true;
                    sourceLabel = "Quicksave";
                    return UnpackRecord(qsRec, out hasItem, out itemId, out data, out lightOn, log);
                }
            }

            // 其次尝试同局 Session 实时缓存（支持 F6 ScriptEngine 热重载与断线重连）
            if (TryReadMatchingRecord(SessionPath, expectedRunId, out SavedBagRecord sessRec, log))
            {
                foundRecord = true;
                sourceLabel = "Session";
                return UnpackRecord(sessRec, out hasItem, out itemId, out data, out lightOn, log);
            }

            // 若未标记 preferQuicksave（例如加载完后首次进入局内 tick），仍检查 Quicksave 快照是否匹配当前 RunId
            if (!preferQuicksave && TryReadMatchingRecord(QuicksavePath, expectedRunId, out SavedBagRecord fallbackQs, log))
            {
                foundRecord = true;
                sourceLabel = "Quicksave";
                return UnpackRecord(fallbackQs, out hasItem, out itemId, out data, out lightOn, log);
            }

            return false;
        }

        public static void ClearQuicksaveSnapshot(ManualLogSource log)
        {
            DeleteFileQuietly(QuicksavePath, "Quicksave", log);
        }

        public static void ClearSessionSnapshot(ManualLogSource log)
        {
            DeleteFileQuietly(SessionPath, "Session", log);
        }

        public static void ClearStaleSnapshotsForNewRun(string newRunId, ManualLogSource log)
        {
            if (string.IsNullOrWhiteSpace(newRunId)) return;
            DeleteIfDifferentRun(SessionPath, newRunId, "Session", log);
            DeleteIfDifferentRun(QuicksavePath, newRunId, "Quicksave", log);
        }

        public static byte[] SerializeItemDataBytes(ItemInstanceData data, ManualLogSource log)
        {
            if (data == null) return Array.Empty<byte>();
            try
            {
                using (var serializer = new BinarySerializer())
                {
                    byte[] bytes = serializer.SerializeOneShot(data);
                    if (bytes != null && bytes.Length > 0)
                    {
                        return bytes;
                    }
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[BagPersist] ItemInstanceData 字节序列化失败: {ex.Message}");
            }
            return Array.Empty<byte>();
        }

        public static ItemInstanceData DeserializeItemDataBytes(byte[] bytes, ManualLogSource log, bool registerInstance = false)
        {
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                var restored = new ItemInstanceData(Guid.NewGuid());
                using (var deserializer = new BinaryDeserializer(bytes, Allocator.Temp))
                {
                    restored.Deserialize(deserializer);
                }
                // 避免不同物品实例复用同一 guid 造成 ItemInstanceDataHandler 冲突
                if (restored.guid == Guid.Empty || ItemInstanceDataHandler.TryGetInstanceData(restored.guid, out _))
                {
                    restored.guid = Guid.NewGuid();
                }
                if (registerInstance)
                {
                    try { ItemInstanceDataHandler.AddInstanceData(restored); } catch { }
                }
                return restored;
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[BagPersist] ItemInstanceData 字节反序列化失败（将回退默认空实例数据）: {ex.Message}");
                return null;
            }
        }

        public static string SerializeItemDataBase64(ItemInstanceData data, ManualLogSource log)
        {
            byte[] bytes = SerializeItemDataBytes(data, log);
            return bytes != null && bytes.Length > 0 ? Convert.ToBase64String(bytes) : string.Empty;
        }

        public static ItemInstanceData DeserializeItemDataBase64(string base64, ManualLogSource log)
        {
            if (string.IsNullOrWhiteSpace(base64)) return null;
            try
            {
                byte[] bytes = Convert.FromBase64String(base64);
                return DeserializeItemDataBytes(bytes, log, registerInstance: false);
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[BagPersist] ItemInstanceData Base64 解码失败（将回退默认空实例数据）: {ex.Message}");
                return null;
            }
        }

        private static void WriteRecord(
            string path,
            string runId,
            bool hasItem,
            ushort itemId,
            ItemInstanceData data,
            bool lightOn,
            string label,
            ManualLogSource log)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var rec = new SavedBagRecord
                {
                    Version = 1,
                    RunId = runId.Trim(),
                    HasItem = hasItem,
                    ItemId = hasItem ? itemId : (ushort)0,
                    LightOn = hasItem && lightOn,
                    ItemDataBase64 = hasItem ? SerializeItemDataBase64(data, log) : string.Empty,
                    SavedAtUtc = DateTime.UtcNow.ToString("O")
                };

                string json = JsonConvert.SerializeObject(rec, Formatting.Indented);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, json);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);

                log?.LogInfo($"[BagPersist:{label}] 已保存伴侣背包快照 | runId={rec.RunId} | hasItem={rec.HasItem} | itemId={rec.ItemId} | lightOn={rec.LightOn}");
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[BagPersist:{label}] 写入快照失败: {ex.Message}");
            }
        }

        private static bool TryReadMatchingRecord(string path, string expectedRunId, out SavedBagRecord record, ManualLogSource log)
        {
            record = null;
            try
            {
                if (!File.Exists(path)) return false;
                string json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json)) return false;

                SavedBagRecord parsed = JsonConvert.DeserializeObject<SavedBagRecord>(json);
                if (parsed == null || string.IsNullOrWhiteSpace(parsed.RunId)) return false;

                if (!string.Equals(parsed.RunId.Trim(), expectedRunId.Trim(), StringComparison.OrdinalIgnoreCase))
                    return false;

                record = parsed;
                return true;
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[BagPersist] 读取快照失败 ({Path.GetFileName(path)}): {ex.Message}");
                return false;
            }
        }

        private static bool UnpackRecord(
            SavedBagRecord rec,
            out bool hasItem,
            out ushort itemId,
            out ItemInstanceData data,
            out bool lightOn,
            ManualLogSource log)
        {
            hasItem = rec != null && rec.HasItem;
            itemId = hasItem ? rec.ItemId : (ushort)0;
            lightOn = hasItem && rec.LightOn;
            data = hasItem ? DeserializeItemDataBase64(rec.ItemDataBase64, log) : null;
            return true;
        }

        private static void DeleteIfDifferentRun(string path, string newRunId, string label, ManualLogSource log)
        {
            try
            {
                if (!File.Exists(path)) return;
                string json = File.ReadAllText(path);
                SavedBagRecord parsed = JsonConvert.DeserializeObject<SavedBagRecord>(json);
                if (parsed == null || !string.Equals(parsed.RunId?.Trim(), newRunId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(path);
                    log?.LogInfo($"[BagPersist:{label}] 检测到新局 RunId={newRunId}，已清理旧局伴侣背包快照。");
                }
            }
            catch { }
        }

        private static void DeleteFileQuietly(string path, string label, ManualLogSource log)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    log?.LogInfo($"[BagPersist:{label}] 已清理伴侣背包快照。");
                }
            }
            catch { }
        }
    }
}
