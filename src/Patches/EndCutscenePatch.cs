using System.Collections;
using HarmonyLib;
using PeakCompanion.Core;

namespace PeakCompanion.Patches
{
    /// <summary>
    /// 挂钩《PEAK》山顶登机离开过场（PeakHandler），完整覆盖：
    /// 1) 普通结局（无队长，EndCutscene）；
    /// 2) 隐藏结局第一段（队长追上山顶，EndCutsceneFinal）与第二段（带队长登机，ContinueFinalCutscene）；
    /// 3) 结算页关闭后的起飞离场尾声（EndScreenComplete -> Next=true）；
    /// 4) 本地三版本安全无结算预览：拦截 OpenEndscreen 绝不触碰结算/存档，并在隐藏过场预览中接管 ContinueFinalCutscene 实现 1:1 两段连播。
    /// </summary>
    [HarmonyPatch(typeof(PeakHandler))]
    internal static class EndCutscenePatch
    {
        [HarmonyPatch("PrepareEndCutscene")]
        [HarmonyPrefix]
        private static void OnPrepareEndCutscenePrefix(PeakHandler __instance)
        {
            Plugin.NotifyCutscenePrepared(__instance);
        }

        [HarmonyPatch("SetCosmetic")]
        [HarmonyPostfix]
        private static void OnSetCosmetic(PeakHandler __instance, Character character, CustomizationRefs customizationRef)
        {
            Plugin.NotifyCutsceneScoutBound(__instance, character, customizationRef);
        }

        [HarmonyPatch("EndCutscene")]
        [HarmonyPostfix]
        private static void OnEndCutsceneStarted(PeakHandler __instance)
        {
            Plugin.NotifyCutsceneStageActivated(__instance, "EndCutscene");
        }

        [HarmonyPatch("EndCutsceneFinal")]
        [HarmonyPostfix]
        private static void OnEndCutsceneFinalStarted(PeakHandler __instance)
        {
            Plugin.NotifyCutsceneStageActivated(__instance, "EndCutsceneFinal");
        }

        [HarmonyPatch("ContinueFinalCutscene")]
        [HarmonyPrefix]
        private static bool OnContinueFinalCutscenePrefix(PeakHandler __instance)
        {
            if (CutsceneCompanionDirector.Instance != null &&
                CutsceneCompanionDirector.Instance.IsDebugPreviewActive)
            {
                CutsceneCompanionDirector.Instance.OnPreviewFinalCutsceneContinueRequested();
                return false;
            }
            return true;
        }

        [HarmonyPatch("ContinueFinalCutscene")]
        [HarmonyPostfix]
        private static void OnContinueFinalCutscene(PeakHandler __instance)
        {
            if (CutsceneCompanionDirector.Instance != null &&
                CutsceneCompanionDirector.Instance.IsDebugPreviewActive)
            {
                return;
            }
            Plugin.NotifyCutsceneStageActivated(__instance, "ContinueFinalCutscene");
        }

        [HarmonyPatch("OpenEndscreen")]
        [HarmonyPrefix]
        private static bool OnOpenEndscreenPrefix(ref IEnumerator __result)
        {
            if (CutsceneCompanionDirector.Instance != null &&
                CutsceneCompanionDirector.Instance.IsDebugPreviewActive)
            {
                __result = EmptyEnumerator();
                return false;
            }
            return true;
        }

        [HarmonyPatch("EndScreenComplete")]
        [HarmonyPostfix]
        private static void OnEndScreenComplete(PeakHandler __instance)
        {
            if (CutsceneCompanionDirector.Instance != null &&
                !CutsceneCompanionDirector.Instance.IsDebugPreviewActive)
            {
                Plugin.NotifyCutsceneStageActivated(__instance, "EndCutsceneTakeoff");
            }
        }

        [HarmonyPatch("OnDestroy")]
        [HarmonyPrefix]
        private static void OnPeakHandlerDestroy(PeakHandler __instance)
        {
            Plugin.NotifyCutsceneDestroyed(__instance);
        }

        private static IEnumerator EmptyEnumerator()
        {
            yield break;
        }
    }
}
