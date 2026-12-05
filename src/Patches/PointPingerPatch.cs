using HarmonyLib;
using UnityEngine;

namespace PeakCompanion.Patches
{
    /// <summary>
    /// 监听本地玩家的鼠标中键标记（PointPinger.ReceivePoint_Rpc），引导伴侣飞往标记点悬停观察。
    /// 按当前设计仅在游戏内执行伴侣飞行交互，不向 Cortico World / 桌宠推送该事件。
    /// </summary>
    [HarmonyPatch(typeof(PointPinger), "ReceivePoint_Rpc")]
    internal static class PointPingerPatch
    {
        private static void Postfix(PointPinger __instance, Vector3 point, Vector3 hitNormal)
        {
            if (__instance == null || __instance.character == null) return;
            try
            {
                if (!__instance.character.IsLocal) return;
                Plugin.NotifyLocalPlayerPing(point, hitNormal);
            }
            catch
            {
                // 保护原版标记逻辑绝不报错
            }
        }
    }
}
