using HarmonyLib;
using PeakCompanion.Audio;
using PeakCompanion.Core;
using PeakCompanion.UI;

namespace PeakCompanion.Patches
{
    /// <summary>
    /// 与《PEAK》原版暂停键（Esc）优先级协同：
    /// 窗口鼠标解锁与输入屏蔽已由 PeakNativeModalWindow 接入原生 MenuWindow.AllActiveWindows，零反射；
    /// 本补丁仅保证按 Esc 时先取消语音/改键/伴侣面板/本地过场预览，不会同时弹出原版暂停菜单。
    /// </summary>
    [HarmonyPatch(typeof(GUIManager), "UpdatePaused")]
    internal static class PeakPauseInterceptPatch
    {
        private static bool Prefix()
        {
            try
            {
                Character local = Character.localCharacter;
                if (local == null || local.input == null || !local.input.pauseWasPressed)
                    return true;

                if (GameVoiceCapture.TryConsumeEscape() || CompanionSettingsUI.TryConsumeEscape() || CompanionInventory.TryConsumeEscape())
                {
                    local.input.pauseWasPressed = false;
                    return false;
                }
            }
            catch { }
            return true;
        }
    }
}
