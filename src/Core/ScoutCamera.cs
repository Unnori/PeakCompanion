using System;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;

namespace PeakCompanion.Core
{
    /// <summary>
    /// peak_scout 离屏高空/前探相机（v0.6.2 防贴墙智能后撤全景版）：
    /// - 仅在触发拍照瞬间启用离屏 Camera 渲染到 RenderTexture 并编码 PNG，完成后立刻关闭并释放临时缓冲，平时零开销；
    /// - 智能防贴墙机制：不再盲目把相机贴在小鱼正前方（贴崖壁时会拍成一堵土墙），而是基于 TerrainMap 球体碰撞检测
    ///   在小鱼身后与斜上方多候选机位中自动评分，选取镜头前方无遮挡、能完整拍到目标崖壁/周边落脚点与全局地形的最佳机位！
    /// - 针对 Unity 6 URP 做了 UniversalAdditionalCameraData 反射适配。
    /// </summary>
    public sealed class ScoutCamera : MonoBehaviour
    {
        private Camera _cam;
        private ManualLogSource _log;

        public void Initialize(ManualLogSource log)
        {
            _log = log;
            var camGo = new GameObject("PeakCompanion_ScoutCam");
            camGo.transform.SetParent(transform, false);
            _cam = camGo.AddComponent<Camera>();
            _cam.enabled = false;
            _cam.stereoTargetEye = StereoTargetEyeMask.None;
            _cam.depth = -50f;
            _cam.allowHDR = false;
            _cam.allowMSAA = false;

            ConfigureUrpCameraData(camGo);
        }

        public bool CapturePng(
            Vector3 originPos,
            Vector3 forwardFlat,
            float forwardMeters,
            float upMeters,
            float pitchDeg,
            int width,
            int height,
            out ScoutResultDto result,
            out string error,
            Vector3? focusWorldPoint = null,
            Vector3? wallNormalHint = null,
            bool allowSmartPullback = true)
        {
            result = null;
            error = null;

            if (_cam == null)
            {
                error = "ScoutCamera 未初始化。";
                return false;
            }

            int safeW = Mathf.Clamp(width <= 0 ? 768 : width, 256, 1280);
            int safeH = Mathf.Clamp(height <= 0 ? 432 : height, 144, 720);
            float safeForward = Mathf.Clamp(forwardMeters, -8f, 35f);
            float safeUp = Mathf.Clamp(upMeters, -5f, 40f);
            float safePitch = Mathf.Clamp(pitchDeg, -80f, 80f);

            Camera mainCam = ResolveMainCamera();
            Vector3 dirFlat = forwardFlat.sqrMagnitude > 0.001f ? forwardFlat.normalized : Vector3.forward;
            if (mainCam != null && forwardFlat.sqrMagnitude <= 0.001f)
            {
                Vector3 f = mainCam.transform.forward;
                f.y = 0f;
                dirFlat = f.sqrMagnitude > 0.001f ? f.normalized : mainCam.transform.forward;
            }

            Vector3 camPos;
            Quaternion finalRot;
            float pulledBackMeters = 0f;

            if (allowSmartPullback)
            {
                ResolvePanoramicUnobstructedPose(
                    originPos,
                    dirFlat,
                    safeForward,
                    safeUp,
                    safePitch,
                    focusWorldPoint,
                    wallNormalHint,
                    out camPos,
                    out finalRot,
                    out pulledBackMeters);
            }
            else
            {
                // 融为一体透过玩家双眼观察：保持玩家眼位不做大范围后撤
                camPos = originPos + dirFlat * safeForward + Vector3.up * safeUp;
                Quaternion yawRot = Quaternion.LookRotation(dirFlat, Vector3.up);
                finalRot = yawRot * Quaternion.Euler(safePitch, 0f, 0f);
            }

            RenderTexture rt = null;
            Texture2D tex = null;
            RenderTexture prevActive = RenderTexture.active;

            try
            {
                if (mainCam != null)
                {
                    _cam.cullingMask = mainCam.cullingMask;
                    _cam.clearFlags = mainCam.clearFlags;
                    _cam.backgroundColor = mainCam.backgroundColor;
                    _cam.nearClipPlane = Mathf.Max(0.08f, mainCam.nearClipPlane);
                    _cam.farClipPlane = Mathf.Clamp(mainCam.farClipPlane, 150f, 3000f);
                    // 智能后撤俯瞰时适当拓宽视场角（~78°），保证看到完整地形上下文
                    _cam.fieldOfView = allowSmartPullback
                        ? Mathf.Clamp(Mathf.Max(mainCam.fieldOfView, 78f), 65f, 92f)
                        : Mathf.Clamp(mainCam.fieldOfView, 50f, 95f);
                }
                else
                {
                    _cam.clearFlags = CameraClearFlags.Skybox;
                    _cam.nearClipPlane = 0.1f;
                    _cam.farClipPlane = 1200f;
                    _cam.fieldOfView = 78f;
                }

                _cam.transform.position = camPos;
                _cam.transform.rotation = finalRot;

                rt = RenderTexture.GetTemporary(safeW, safeH, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                rt.antiAliasing = 1;
                _cam.targetTexture = rt;
                _cam.enabled = true;
                _cam.Render();

                RenderTexture.active = rt;
                tex = new Texture2D(safeW, safeH, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, safeW, safeH), 0, 0, false);
                tex.Apply(false, false);

                byte[] png = ImageConversion.EncodeToPNG(tex);
                if (png == null || png.Length == 0)
                {
                    error = "PNG 编码返回空字节。";
                    return false;
                }

                Vector3 lookDir = finalRot * Vector3.forward;
                result = new ScoutResultDto
                {
                    PngBase64 = Convert.ToBase64String(png),
                    Width = safeW,
                    Height = safeH,
                    CameraPos = new Vec3Dto
                    {
                        X = (float)Math.Round(camPos.x, 2),
                        Y = (float)Math.Round(camPos.y, 2),
                        Z = (float)Math.Round(camPos.z, 2)
                    },
                    LookDir = new Vec3Dto
                    {
                        X = (float)Math.Round(lookDir.x, 3),
                        Y = (float)Math.Round(lookDir.y, 3),
                        Z = (float)Math.Round(lookDir.z, 3)
                    },
                    AltitudeMeters = (float)Math.Round(camPos.y, 1),
                    PulledBackMeters = (float)Math.Round(pulledBackMeters, 1)
                };
                return true;
            }
            catch (Exception ex)
            {
                error = $"离屏探路渲染异常: {ex.Message}";
                _log?.LogWarning($"[ScoutCamera] {error}");
                return false;
            }
            finally
            {
                if (_cam != null)
                {
                    _cam.targetTexture = null;
                    _cam.enabled = false;
                }
                RenderTexture.active = prevActive;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                if (tex != null) UnityEngine.Object.Destroy(tex);
            }
        }

        /// <summary>
        /// 多候选机位评分算法：
        /// 把截图机位拉到小鱼身后（或远离崖壁法线方向的开阔空中）+ 适度抬升俯瞰，
        /// 结合 TerrainMap SphereCast 避障与前景 3 射线净空评分，彻底杜绝“贴着岩壁截到一片墙”。
        /// </summary>
        private static void ResolvePanoramicUnobstructedPose(
            Vector3 companionPos,
            Vector3 dirFlat,
            float forwardMeters,
            float upMeters,
            float pitchDeg,
            Vector3? focusWorldPoint,
            Vector3? wallNormalHint,
            out Vector3 bestPos,
            out Quaternion bestRot,
            out float pulledBackMeters)
        {
            int mask = GetTerrainMask();

            // 1. 确定观察焦点（优先玩家标记点 / 悬崖目标面，否则看向前上方开阔路径）
            Vector3 lookTarget = focusWorldPoint.HasValue
                ? focusWorldPoint.Value + Vector3.up * 0.6f
                : companionPos + dirFlat * Mathf.Clamp(forwardMeters + 6.5f, 4.5f, 22f) + Vector3.up * Mathf.Clamp(upMeters * 0.4f - 0.6f, -3f, 6f);

            // 2. 计算离开崖壁的后撤主方向（优先结合崖壁法线水平分量，其次小鱼背向）
            Vector3 backDir = -dirFlat;
            if (wallNormalHint.HasValue)
            {
                Vector3 wn = wallNormalHint.Value;
                wn.y = 0f;
                if (wn.sqrMagnitude > 0.04f)
                {
                    backDir = (wn.normalized * 0.72f + (-dirFlat) * 0.28f).normalized;
                }
            }
            else if (focusWorldPoint.HasValue)
            {
                Vector3 awayFromFocus = companionPos - focusWorldPoint.Value;
                awayFromFocus.y = 0f;
                if (awayFromFocus.sqrMagnitude > 0.25f)
                {
                    backDir = awayFromFocus.normalized;
                }
            }

            Vector3 rightDir = Vector3.Cross(Vector3.up, -backDir).normalized;
            if (rightDir.sqrMagnitude < 0.001f) rightDir = Vector3.right;

            // 先把起点从贴墙位置微微外推，防止 SphereCast 起点卡在岩体内部
            Vector3 safeOrigin = companionPos;
            if (Physics.CheckSphere(safeOrigin, 0.35f, mask, QueryTriggerInteraction.Ignore))
            {
                safeOrigin += backDir * 0.85f + Vector3.up * 0.5f;
            }

            float desiredUp = Mathf.Clamp(upMeters > 0.5f ? upMeters : 2.8f, 1.8f, 12f);

            // 3. 生成 6 个身后/侧后/高空全景候选方向，用 SphereCast 确保机位本身不穿墙
            Vector3[] rawOffsets =
            {
                backDir * 5.2f + Vector3.up * desiredUp,                                    // 正后上方标准全景
                backDir * 7.2f + Vector3.up * (desiredUp + 2.2f),                           // 远高空大全局视角
                (backDir * 0.82f + rightDir * 0.57f) * 5.6f + Vector3.up * (desiredUp + 1f), // 右后侧 35°
                (backDir * 0.82f - rightDir * 0.57f) * 5.6f + Vector3.up * (desiredUp + 1f), // 左后侧 35°
                backDir * 3.4f + Vector3.up * (desiredUp + 4.0f),                           // 偏高俯瞰
                backDir * 2.8f + Vector3.up * 1.4f                                          // 紧凑后撤（狭小洞穴/裂谷兜底）
            };

            bestPos = safeOrigin + Vector3.up * 1.5f;
            bestRot = Quaternion.LookRotation((lookTarget - bestPos).normalized, Vector3.up);
            float bestScore = float.NegativeInfinity;

            for (int i = 0; i < rawOffsets.Length; i++)
            {
                Vector3 offset = rawOffsets[i];
                float reqDist = offset.magnitude;
                Vector3 dir = offset / Mathf.Max(reqDist, 0.001f);

                Vector3 candPos;
                if (Physics.SphereCast(safeOrigin, 0.36f, dir, out RaycastHit backHit, reqDist, mask, QueryTriggerInteraction.Ignore))
                {
                    float safeDist = Mathf.Max(0.45f, backHit.distance - 0.45f);
                    candPos = safeOrigin + dir * safeDist;
                }
                else
                {
                    candPos = safeOrigin + offset;
                }

                // 如果该候选机位仍然卡在地形里，跳过
                if (Physics.CheckSphere(candPos, 0.28f, mask, QueryTriggerInteraction.Ignore))
                    continue;

                Vector3 toTarget = lookTarget - candPos;
                float targetDist = toTarget.magnitude;
                Vector3 aimDir = targetDist > 0.1f ? toTarget / targetDist : dirFlat;
                Quaternion candRot = Quaternion.LookRotation(aimDir, Vector3.up);

                // 当没有明确标记焦点且用户传了特定俯仰角时，轻度融合用户 pitch
                if (!focusWorldPoint.HasValue && Mathf.Abs(pitchDeg) > 1f)
                {
                    Vector3 flatAim = new Vector3(aimDir.x, 0f, aimDir.z);
                    if (flatAim.sqrMagnitude > 0.01f)
                    {
                        candRot = Quaternion.LookRotation(flatAim.normalized, Vector3.up) * Quaternion.Euler(Mathf.Clamp(pitchDeg, -60f, 60f), 0f, 0f);
                        aimDir = candRot * Vector3.forward;
                    }
                }

                // 核心评分：检测镜头正前方与左右 ±18° 的视线净空，严厉惩罚贴墙（< 2.2m）！
                float centerClear = MeasureRayClearance(candPos, aimDir, 18f, mask);
                float leftClear = MeasureRayClearance(candPos, candRot * Quaternion.Euler(0f, -18f, 0f) * Vector3.forward, 14f, mask);
                float rightClear = MeasureRayClearance(candPos, candRot * Quaternion.Euler(0f, 18f, 0f) * Vector3.forward, 14f, mask);
                float minFrontClear = Mathf.Min(centerClear, Mathf.Min(leftClear, rightClear));

                float score = Mathf.Min(centerClear, 12f) * 2.2f + Mathf.Min(leftClear + rightClear, 20f) * 0.6f;

                // 贴墙重罚：镜头前 < 2.2m 有岩壁基本会拍成一堵墙
                if (centerClear < 2.2f) score -= (2.2f - centerClear) * 30f;
                if (minFrontClear < 1.4f) score -= (1.4f - minFrontClear) * 20f;

                // 焦点可见性加分（视线不被半路岩石遮断）
                if (targetDist > 0.8f && centerClear >= targetDist - 1.1f)
                    score += 12f;

                // 理想后撤距离加分（3.5m ~ 8.5m 最能看清全局地形与小鱼周边关系）
                float pullDist = Vector3.Distance(candPos, companionPos);
                if (pullDist >= 3.0f && pullDist <= 9.5f)
                    score += 6f;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestPos = candPos;
                    bestRot = candRot;
                }
            }

            pulledBackMeters = Vector3.Distance(bestPos, companionPos);
        }

        private static float MeasureRayClearance(Vector3 origin, Vector3 dir, float maxDist, int mask)
        {
            if (Physics.Raycast(origin, dir, out RaycastHit hit, maxDist, mask, QueryTriggerInteraction.Ignore))
                return hit.distance;
            return maxDist;
        }

        private static int GetTerrainMask()
        {
            try { return HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap); }
            catch { return Physics.DefaultRaycastLayers; }
        }

        private void ConfigureUrpCameraData(GameObject camGo)
        {
            try
            {
                Type urpDataType = Type.GetType(
                    "UnityEngine.Rendering.Universal.UniversalAdditionalCameraData, Unity.RenderPipelines.Universal.Runtime");
                if (urpDataType == null) return;

                Component urpData = camGo.GetComponent(urpDataType) ?? camGo.AddComponent(urpDataType);
                if (urpData == null) return;

                PropertyInfo renderPost = urpDataType.GetProperty("renderPostProcessing", BindingFlags.Public | BindingFlags.Instance);
                if (renderPost != null && renderPost.CanWrite)
                    renderPost.SetValue(urpData, false, null);

                PropertyInfo renderShadows = urpDataType.GetProperty("renderShadows", BindingFlags.Public | BindingFlags.Instance);
                if (renderShadows != null && renderShadows.CanWrite)
                    renderShadows.SetValue(urpData, true, null);
            }
            catch (Exception ex)
            {
                _log?.LogDebug($"[ScoutCamera] 配置 URP CameraData 跳过: {ex.Message}");
            }
        }

        public static Camera ResolveMainCamera()
        {
            try
            {
                if (Camera.main != null) return Camera.main;
                if (MainCamera.instance != null)
                {
                    var cam = MainCamera.instance.GetComponent<Camera>();
                    if (cam != null) return cam;
                }
            }
            catch { }
            return null;
        }
    }
}
