using System;
using HarmonyLib;

namespace PeakCompanion.Patches
{
    /// <summary>
    /// 挂钩《PEAK》原版 Peak.Quicksave 生命周期：
    /// - SaveNow：在玩家存档退出的同一瞬间同步落盘伴侣 1 格背包（与玩家自身槽位事务一致，零刷物）；
    /// - FinalizeRunSetup：读档恢复本局 RunId 时标记优先从 Quicksave 还原伴侣背包；
    /// - DestroySaveData：清除作废存档时同步删除伴侣背包 Quicksave 快照。
    /// </summary>
    [HarmonyPatch(typeof(Peak.Quicksave))]
    internal static class QuicksaveBagPatch
    {
        [HarmonyPatch(nameof(Peak.Quicksave.SaveNow))]
        [HarmonyPostfix]
        private static void OnQuicksaveSaveNowPostfix()
        {
            try
            {
                Plugin.NotifyQuicksaveSaved();
            }
            catch (Exception ex)
            {
                Plugin.LogSource?.LogWarning($"[QuicksaveBagPatch] SaveNow Postfix 异常: {ex.Message}");
            }
        }

        [HarmonyPatch(nameof(Peak.Quicksave.FinalizeRunSetup))]
        [HarmonyPostfix]
        private static void OnQuicksaveFinalizeRunSetupPostfix()
        {
            try
            {
                // 严禁在此处访问 Peak.Quicksave.SavedRunId：原版 FinalizeRunSetup 已清空 _loadedData/_hasLoadedData，
                // 再次读取 SavedRunId 会反向触发 LoadSaveData() 重读磁盘并污染原版读档状态；应直接读 RunManager.Instance.RunId。
                string runId = RunManager.Instance != null && RunManager.Instance.RunId != Guid.Empty
                    ? RunManager.Instance.RunId.ToString()
                    : string.Empty;
                Plugin.NotifyQuicksaveLoaded(runId);
            }
            catch (Exception ex)
            {
                Plugin.LogSource?.LogWarning($"[QuicksaveBagPatch] FinalizeRunSetup Postfix 异常: {ex.Message}");
            }
        }

        [HarmonyPatch(nameof(Peak.Quicksave.DestroySaveData))]
        [HarmonyPostfix]
        private static void OnQuicksaveDestroySaveDataPostfix()
        {
            try
            {
                Plugin.NotifyQuicksaveDestroyed();
            }
            catch (Exception ex)
            {
                Plugin.LogSource?.LogWarning($"[QuicksaveBagPatch] DestroySaveData Postfix 异常: {ex.Message}");
            }
        }
    }
}
