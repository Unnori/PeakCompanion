using HarmonyLib;
using PeakCompanion.Core;

namespace PeakCompanion.Patches
{
    /// <summary>
    /// 在原版 MainCameraMovement.LateUpdate（DefaultExecutionOrder = 500）刚完成当帧相机定位后立刻同步第一人称贴屏伴侣位姿：
    /// 此时仍处于 LateUpdate 阶段、严格早于 Unity 的 SkinnedMeshRenderer 蒙皮与 URP 渲染提交，
    /// 彻底解决在 beginCameraRendering 改坐标导致脸部（SkinnedMeshRenderer）与身体（MeshRenderer）错帧撕裂的问题。
    /// </summary>
    [HarmonyPatch(typeof(MainCameraMovement), "LateUpdate")]
    internal static class CameraAttachSyncPatch
    {
        [HarmonyPostfix]
        private static void OnAfterMainCameraLateUpdate()
        {
            CompanionController.SyncFirstPersonAttachmentAfterCamera();
        }
    }
}
