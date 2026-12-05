using System;
using HarmonyLib;
using PeakCompanion.Core;
using PeakCompanion.UI;
using Photon.Pun;
using UnityEngine;

namespace PeakCompanion.Patches
{
    /// <summary>
    /// 伴侣绝境抓手（基于原版带 PhotonView 的 ShittyPiton / ClimbHandle）的轻量防误松手保护：
    /// - 正常松手完全放行《PEAK》原版 CharacterClimbing.CancelHandle -> RPCA_UnHang，零反射复写；
    /// - 仅在初挂 0.95s 缓冲期内拦截玩家惯性按住攀爬键触发的误脱手，以及在极少数离线无 PhotonView 兜底时调用公开 RPCA_UnHang。
    /// </summary>
    [HarmonyPatch(typeof(CharacterClimbing), "CancelHandle")]
    internal static class CompanionGripCancelHandlePatch
    {
        private static bool Prefix(CharacterClimbing __instance, bool grabWall)
        {
            if (__instance == null) return true;
            Character ch = __instance.GetComponent<Character>();
            if (ch == null || ch.data == null || ch.data.currentClimbHandle == null)
                return true;

            ClimbHandle handle = ch.data.currentClimbHandle;
            CompanionGripTag tag = handle.GetComponent<CompanionGripTag>();
            if (tag == null)
                return true;

            // 防止攀爬瞬间玩家还按住 LMB / W 导致 HandleClimbHandle 立即触发 CancelHandle(grabWall: true) 把人甩回岩壁
            if (Plugin.ShouldBlockAccidentalGripCancel(ch, grabWall))
                return false;

            // 正常联机/单人房路径：原生 ShittyPiton 自带有效 PhotonView，直接放行原版 CancelHandle 全流程！
            if (handle.GetComponent<PhotonView>() != null)
                return true;

            // 极少数离线无 PhotonView 兜底：调用 ClimbHandle 公开方法 RPCA_UnHang
            try
            {
                handle.RPCA_UnHang(ch.photonView);
            }
            catch (Exception ex)
            {
                Plugin.LogSource?.LogWarning($"[CompanionGrip] 离线兜底松手异常: {ex.Message}");
            }
            return false;
        }
    }

    /// <summary>
    /// 伴侣抓手在即将销毁时不再显示交互提示，且提供专属提示名（替代默认岩钉文案）。
    /// </summary>
    [HarmonyPatch(typeof(ClimbHandle), "IsInteractible")]
    internal static class CompanionGripInteractiblePatch
    {
        private static void Postfix(ClimbHandle __instance, ref bool __result)
        {
            if (!__result || __instance == null) return;
            CompanionGripTag tag = __instance.GetComponent<CompanionGripTag>();
            if (tag != null && tag.IsExpired)
                __result = false;
        }
    }

    [HarmonyPatch(typeof(ClimbHandle), "GetName")]
    internal static class CompanionGripNamePatch
    {
        private static bool Prefix(ClimbHandle __instance, ref string __result)
        {
            if (__instance == null) return true;
            CompanionGripTag tag = __instance.GetComponent<CompanionGripTag>();
            if (tag != null)
            {
                __result = string.IsNullOrWhiteSpace(tag.DisplayLabel) ? Loc.F("{0}的手", "{0}'s Hand", Loc.Name) : tag.DisplayLabel;
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// 监听本地玩家晕倒（Character.RPCA_PassOut），立即执行真性死亡判定与伴侣牺牲决策通知。
    /// </summary>
    [HarmonyPatch(typeof(Character), "RPCA_PassOut")]
    internal static class CharacterPassOutPatch
    {
        private static void Postfix(Character __instance)
        {
            if (__instance == null || !__instance.IsLocal) return;
            try
            {
                Plugin.NotifyLocalPlayerPassedOut(__instance);
            }
            catch { }
        }
    }

    /// <summary>
    /// 在线等待伴侣决定是否牺牲复活时，对单人 10 秒 deathTimer 提供有上限的死线缓冲，
    /// 防止 LLM 思考延迟导致来不及救人；超时或伴侣拒绝后立刻放行原版死亡流程。
    /// </summary>
    [HarmonyPatch(typeof(Character), "UpdateVariablesFixed")]
    internal static class CharacterDeathGracePatch
    {
        private static void Postfix(Character __instance)
        {
            if (__instance == null || !__instance.IsLocal) return;
            try
            {
                Plugin.ApplySacrificeDecisionGrace(__instance);
            }
            catch { }
        }
    }

    /// <summary>
    /// 追踪 KillPlane.OnCollisionStay 执行作用域，确保带石化属性的 KillPlane（如熔岩/深渊边界）绝不被石化缓冲误拦。
    /// </summary>
    [HarmonyPatch(typeof(Peak.KillPlane), "OnCollisionStay")]
    internal static class KillPlaneDeathContextPatch
    {
        internal static bool IsInsideKillPlaneDeath;

        private static void Prefix()
        {
            IsInsideKillPlaneDeath = true;
        }

        private static void Finalizer()
        {
            IsInsideKillPlaneDeath = false;
        }
    }

    /// <summary>
    /// 仅拦截自然石化满条在本地客户端发起 RPCA_Die 之前触发的 Character.DieInstantly：
    /// - 保留玩家真实变石像定身的原版表现，同时提供与常规真死一致的 10 秒决策缓冲；
    /// - 绝不拦截 Character.DieInstantlyLocal（其唯一调用方是仪式匕首 RPC_PetrifyInstantly(RpcTarget.All)，
    ///   此时全房远端已同步生成石像并传送角色至 DeathPos=(0,5000,-5000)，单端拦截必致跨端脑裂、二次石化与虚空坠落）；
    /// - 绝不干扰 KillPlane 或被吞食等死亡。
    /// </summary>
    [HarmonyPatch(typeof(Character), "DieInstantly")]
    internal static class CharacterDieInstantlyPetrifyPatch
    {
        private static bool Prefix(Character __instance)
        {
            if (__instance == null || !__instance.IsLocal) return true;
            if (KillPlaneDeathContextPatch.IsInsideKillPlaneDeath) return true;
            try
            {
                if (Plugin.ShouldInterceptPetrifyDeath(__instance))
                {
                    return false;
                }
            }
            catch { }
            return true;
        }
    }

    /// <summary>
    /// 监听营地篝火点燃（Campfire.Light_Rpc），让已牺牲与玩家融为一体的伴侣在下一处篝火旁重聚现身。
    /// </summary>
    [HarmonyPatch(typeof(Campfire), "Light_Rpc")]
    internal static class CampfireLightPatch
    {
        private static void Postfix(Campfire __instance)
        {
            if (__instance == null) return;
            try
            {
                Plugin.NotifyCampfireLit(__instance);
            }
            catch { }
        }
    }
}
