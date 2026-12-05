using System;
using HarmonyLib;
using PeakCompanion.Core;
using UnityEngine;

namespace PeakCompanion.Patches
{
    /// <summary>
    /// 统一「C 键贴贴能力、0.75x 原版负重共担、阳伞遮阳与站稳回气 +20%」原生钩子：
    /// 1) UpdateWeight Postfix：当玩家按 C 贴贴共享伴侣持有道具的原生能力（阳伞、古老雕像、护符、提灯等）时，
    ///    按《PEAK》原版公式（CarryWeight * 0.75f * 0.025f）叠加共担负重；松开 C 立即清零。
    /// 2) AddSunHeat Prefix：当玩家按 C 贴贴共享伴侣已撑开的原版阳伞时，按原版 Parasol.isOpen 规则阻断平顶山烈日过热。
    /// 3) UpdateVariablesFixed Postfix：当玩家按 C 贴贴且脚踩地面非攀爬、满足原版 CanRegenStamina() 时，
    ///    直接经由原版 Character.AddStamina 叠加 +20% 站稳体力恢复（原版 0.2f/s -> 0.24f/s）。
    /// </summary>
    [HarmonyPatch(typeof(CharacterAfflictions), "UpdateWeight")]
    internal static class CompanionSharedWeightPatch
    {
        private static readonly Action<CharacterAfflictions> InvokeUpdateWeight = BuildInvoker();

        private static Action<CharacterAfflictions> BuildInvoker()
        {
            var mi = AccessTools.Method(typeof(CharacterAfflictions), "UpdateWeight");
            return mi != null ? AccessTools.MethodDelegate<Action<CharacterAfflictions>>(mi) : null;
        }

        internal static void RefreshNow(CharacterAfflictions afflictions)
        {
            if (afflictions == null || InvokeUpdateWeight == null) return;
            InvokeUpdateWeight(afflictions);
        }

        private static void Postfix(CharacterAfflictions __instance)
        {
            if (__instance == null || __instance.character == null || !__instance.character.IsLocal)
                return;
            if (__instance.character.data != null && __instance.character.data.isSkeleton)
                return;

            float extraCarryWeightUnits = CompanionInventory.ActiveSharedCarryWeightUnits;
            if (extraCarryWeightUnits <= 0.001f)
                return;

            float cur = __instance.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Weight);
            __instance.SetStatus(
                CharacterAfflictions.STATUSTYPE.Weight,
                cur + extraCarryWeightUnits * 0.025f,
                pushStatus: true);
        }
    }

    [HarmonyPatch(typeof(CharacterAfflictions), "AddSunHeat")]
    internal static class CompanionSharedParasolSunShadePatch
    {
        private static bool Prefix(CharacterAfflictions __instance)
        {
            if (__instance == null || __instance.character == null || !__instance.character.IsLocal)
                return true;

            if (CompanionInventory.IsLocalSharingOpenParasol)
                return false;

            return true;
        }
    }

    [HarmonyPatch(typeof(Character), "UpdateVariablesFixed")]
    internal static class CompanionHugGroundedRegenPatch
    {
        private const float NativeStaminaRegenPerSec = 0.2f;

        private static readonly Func<Character, bool> InvokeCanRegenStamina = BuildCanRegenInvoker();

        private static Func<Character, bool> BuildCanRegenInvoker()
        {
            var mi = AccessTools.Method(typeof(Character), "CanRegenStamina");
            return mi != null ? AccessTools.MethodDelegate<Func<Character, bool>>(mi) : null;
        }

        private static void Postfix(Character __instance)
        {
            if (__instance == null || !__instance.IsLocal || __instance.inAirport)
                return;
            if (!CompanionInventory.IsLocalHuggingActive)
                return;

            float bonusRatio = CompanionInventory.ActiveHugGroundedRegenBonusRatio;
            if (bonusRatio <= 0.0001f)
                return;

            CharacterData data = __instance.data;
            if (data == null || data.dead || data.passedOut || data.fullyPassedOut)
                return;

            // 严格限制在「脚踩地面且非攀爬」状态，避免空中或悬崖攀爬白嫖体力
            if (!data.isGrounded || data.isClimbing || data.isRopeClimbing || data.isVineClimbing)
                return;

            if (InvokeCanRegenStamina == null || !InvokeCanRegenStamina(__instance))
                return;

            float maxStamina = __instance.GetMaxStamina();
            if (data.currentStamina >= maxStamina - 0.0005f)
                return;

            __instance.AddStamina(Time.fixedDeltaTime * NativeStaminaRegenPerSec * bonusRatio);
            CompanionInventory.MarkGroundedRegenBoostTick();
        }
    }
}
