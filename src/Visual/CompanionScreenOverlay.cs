using System;
using UnityEngine;
using UnityEngine.UI;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 平面伴侣（Live2D Spout2 与 2D 纸片人）高清屏幕覆盖渲染器：
    /// 1. 渲染管线解耦：通过独立 ScreenSpaceOverlay 画布渲染（sortingOrder = -5），
    ///    完全绕开《PEAK》3D 主相机的 URP TAA / 运动模糊 / 像素化 / 雾效与后处理，
    ///    使 Live2D 实时画面与 2D 立绘在任意奔跑、转头、高速运动下都保持原生像素级锐利；
    ///    同时天然位于《PEAK》原生 HUD / 暂停菜单 / 黑屏转场（0）与气泡（60）下方，绝不遮挡操作界面。
    /// 2. 两种显示模式：
    ///    - World-Projected（浮空/飞回/投掷/巡检/登机过场）：按 3D 锚点精确透视投影到屏幕并带地形遮挡柔和消隐；
    ///    - Side-Docked（平面专属 C 键贴贴）：固定停靠在屏幕左/右一侧（避开底部体力条与快捷栏），
    ///      完全不随镜头俯仰或旋转偏移，仅保留轻柔呼吸、进场滑入与蓄力抛掷反馈。
    /// </summary>
    public sealed class CompanionScreenOverlay : IDisposable
    {
        private GameObject _canvasGo;
        private Canvas _canvas;
        private GameObject _holderGo;
        private RectTransform _holderRect;
        private CanvasGroup _canvasGroup;
        private RawImage _rawImage;

        private float _animTime;
        private float _occlusionAlpha = 1f;
        private bool _wasVisible;
        private bool _disposed;

        public bool IsShowing { get; private set; }
        public bool IsSideDocked { get; private set; }
        public bool HasBubbleAnchor { get; private set; }
        public Vector2 BubbleAnchorNormalizedPos { get; private set; }

        private void EnsureCreated()
        {
            if (_disposed || (_canvasGo != null && _rawImage != null)) return;

            _canvasGo = new GameObject("PeakCompanion_FlatOverlayCanvas");
            UnityEngine.Object.DontDestroyOnLoad(_canvasGo);

            _canvas = _canvasGo.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            // 关键层级设计：
            // 3D 场景与 URP 后处理/TAA -> 本高清覆盖层 (-5) -> 《PEAK》原生 HUD/暂停菜单/黑屏转场 (0) -> 气泡 (60) -> Alt+C OnGUI
            _canvas.sortingOrder = -5;
            _canvas.pixelPerfect = false;

            var scaler = _canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor = 1f;
            scaler.referencePixelsPerUnit = 100f;

            _holderGo = new GameObject("FlatCompanionPresenter");
            _holderGo.transform.SetParent(_canvasGo.transform, false);
            _holderRect = _holderGo.AddComponent<RectTransform>();
            _holderRect.anchorMin = Vector2.zero;
            _holderRect.anchorMax = Vector2.zero;
            _holderRect.pivot = new Vector2(0.5f, 0.5f);
            _holderRect.anchoredPosition = Vector2.zero;
            _holderRect.sizeDelta = new Vector2(256f, 320f);

            _canvasGroup = _holderGo.AddComponent<CanvasGroup>();
            _canvasGroup.interactable = false;
            _canvasGroup.blocksRaycasts = false;
            _canvasGroup.alpha = 0f;

            _rawImage = _holderGo.AddComponent<RawImage>();
            _rawImage.color = Color.white;
            _rawImage.raycastTarget = false;
            _rawImage.uvRect = new Rect(0f, 0f, 1f, 1f);

            _holderGo.SetActive(false);
        }

        /// <summary>
        /// 世界投影高清模式：用于浮空跟随、飞回、标记巡检、投掷抛物线、幽灵态与直升机登机过场。
        /// 位置每帧直连 WorldToScreenPoint（零滞后拖影），大小严格随相机 FOV 与距离自然透视缩放。
        /// </summary>
        public void RenderWorldProjected(
            Texture texture,
            float aspect,
            Vector3 worldCenterPos,
            float worldHeight,
            Camera activeCam,
            Vector3 velocity,
            float extraRollDeg,
            bool ghostMode,
            Color baseColor,
            Color envTint,
            bool skipOcclusion,
            int occludeMask,
            float dt,
            Transform ignoreRootA = null,
            Transform ignoreRootB = null,
            Transform ignoreRootC = null)
        {
            if (_disposed || texture == null || activeCam == null || Screen.width <= 0 || Screen.height <= 0)
            {
                Hide();
                return;
            }

            EnsureCreated();
            _animTime += Mathf.Clamp(dt, 0.0001f, 0.1f);
            IsSideDocked = false;

            Vector3 sp = activeCam.WorldToScreenPoint(worldCenterPos);
            float dist = sp.z;
            if (dist <= 0.14f || dist > 42f)
            {
                Hide();
                return;
            }

            float safeAspect = Mathf.Clamp(aspect, 0.35f, 1.85f);
            float halfTan = Mathf.Tan(Mathf.Clamp(activeCam.fieldOfView, 30f, 120f) * 0.5f * Mathf.Deg2Rad);
            float pxH = (Mathf.Clamp(worldHeight, 0.22f, 2.4f) / Mathf.Max(0.08f, 2f * dist * halfTan)) * Screen.height;
            pxH = Mathf.Clamp(pxH, 48f, Screen.height * 0.60f);
            float pxW = Mathf.Clamp(pxH * safeAspect, 32f, Screen.width * 0.56f);

            // 完全移出屏幕范围时隐藏，避免多余 UI 绘制
            if (sp.x + pxW * 0.5f < -24f || sp.x - pxW * 0.5f > Screen.width + 24f ||
                sp.y + pxH * 0.5f < -24f || sp.y - pxH * 0.5f > Screen.height + 24f)
            {
                Hide();
                return;
            }

            // 兜底射线遮挡检测（仅硬件深度通道回退时启用）：严格过滤玩家自身第一人称手持物与伴侣自身碰撞体，彻底消除持物闪烁
            bool occluded = false;
            if (!skipOcclusion && dist > 0.45f)
            {
                Vector3 camPos = activeCam.transform.position;
                Vector3 toTarget = worldCenterPos - camPos;
                float rayDist = toTarget.magnitude - 0.24f;
                if (rayDist > 0.18f)
                {
                    occluded = IsOccludedIgnoringSelf(camPos, toTarget.normalized, rayDist, occludeMask, ignoreRootA, ignoreRootB, ignoreRootC);
                }
            }

            if (!_wasVisible)
            {
                _occlusionAlpha = occluded ? 0f : 1f;
            }
            else
            {
                _occlusionAlpha = Mathf.MoveTowards(_occlusionAlpha, occluded ? 0f : 1f, Mathf.Clamp(dt, 0.001f, 0.1f) * 7.5f);
            }

            float distFade = dist <= 28f ? 1f : Mathf.Clamp01(1f - (dist - 28f) / 14f);
            float finalAlpha = _occlusionAlpha * distFade;
            if (finalAlpha <= 0.01f)
            {
                SetVisibleInternal(false, 0f);
                HasBubbleAnchor = false;
                return;
            }

            EnvironmentLightingSampler.SampleFog(worldCenterPos, dist, out Color fogCol, out float fogFactor);
            Color tinted = Color.Lerp(envTint, fogCol, fogFactor * 0.72f);
            BindTextureAndTint(texture, ghostMode, baseColor, tinted);

            float sway = Mathf.Sin(_animTime * 1.9f) * 1.8f;
            float velTilt = Mathf.Clamp(-Vector3.Dot(velocity, activeCam.transform.right) * 1.35f, -6.5f, 6.5f);

            _holderRect.anchoredPosition = new Vector2(sp.x, sp.y);
            _holderRect.sizeDelta = new Vector2(pxW, pxH);
            _holderRect.localScale = Vector3.one;
            _holderRect.localRotation = Quaternion.Euler(0f, 0f, sway + velTilt + extraRollDeg);

            SetVisibleInternal(true, finalAlpha);

            if (dist <= 28f && finalAlpha >= 0.25f)
            {
                HasBubbleAnchor = true;
                float bx = Mathf.Clamp01(sp.x / Screen.width);
                float by = Mathf.Clamp01((sp.y + pxH * 0.5f + 10f) / Screen.height);
                BubbleAnchorNormalizedPos = new Vector2(bx, by);
            }
            else
            {
                HasBubbleAnchor = false;
            }
        }

        /// <summary>
        /// 平面专属屏幕一侧固定贴贴模式（仅用于 Live2D 与 2D 纸片人；内置小鱼与 3D .glb 保持原版 3D 贴脸逻辑）：
        /// 严格固定在屏幕左/右一侧，绝不随镜头转动或俯仰晃动，同时避开底部体力/状态条与物品快捷栏。
        /// </summary>
        public void RenderSideDocked(
            Texture texture,
            float aspect,
            int sideSign,
            float companionScale,
            float attachElapsedSec,
            bool isChargingThrow,
            float throwCharge,
            bool avoidBottomLeftCard,
            bool ghostMode,
            Color baseColor,
            Color envTint,
            float dt)
        {
            if (_disposed || texture == null || Screen.width <= 0 || Screen.height <= 0)
            {
                Hide();
                return;
            }

            EnsureCreated();
            _animTime += Mathf.Clamp(dt, 0.0001f, 0.1f);
            _occlusionAlpha = 1f;
            IsSideDocked = true;

            float safeAspect = Mathf.Clamp(aspect, 0.35f, 1.85f);
            float scaleNorm = Mathf.Clamp(companionScale / 0.34f, 0.68f, 1.50f);
            float pxH = Mathf.Clamp(Screen.height * 0.34f * scaleNorm, 175f, Screen.height * 0.54f);
            float pxW = Mathf.Clamp(pxH * safeAspect, 110f, Screen.width * 0.34f);

            float sidePad = Mathf.Clamp(Screen.width * 0.016f, 16f, 44f);
            float bottomClearance = sideSign < 0
                ? Screen.height * (avoidBottomLeftCard ? 0.285f : 0.165f)
                : Screen.height * 0.155f;

            float targetX = sideSign < 0
                ? sidePad + pxW * 0.5f
                : Screen.width - sidePad - pxW * 0.5f;
            float targetY = Mathf.Min(bottomClearance + pxH * 0.5f, Screen.height * 0.68f);

            // 贴贴进场：从对应屏幕边缘丝滑滑入并轻轻踮脚弹一下
            float enterT = Mathf.Clamp01(attachElapsedSec / 0.24f);
            float easeOut = 1f - (1f - enterT) * (1f - enterT) * (1f - enterT);
            float slideOffsetX = (sideSign < 0 ? -1f : 1f) * (pxW * 0.65f) * (1f - easeOut);
            float arriveHopY = Mathf.Sin(enterT * Mathf.PI) * 12f;

            // 柔和原地呼吸（与镜头旋转 0 耦合）
            float breatheY = Mathf.Sin(_animTime * 1.85f) * 3.8f;
            float gentleSway = Mathf.Sin(_animTime * 1.25f) * 1.15f;

            // 长按 C 蓄力投掷时的轻微后撤蓄力与微震反馈
            float chargePullX = 0f;
            float chargeJitterX = 0f;
            float chargeJitterY = 0f;
            float chargeSquashX = 1f;
            float chargeSquashY = 1f;
            if (isChargingThrow && throwCharge > 0.01f)
            {
                float c = Mathf.Clamp01(throwCharge);
                chargePullX = (sideSign < 0 ? -1f : 1f) * c * 18f;
                chargeJitterX = Mathf.Sin(_animTime * 48f) * c * 4.5f;
                chargeJitterY = Mathf.Cos(_animTime * 54f) * c * 4.5f;
                chargeSquashX = 1f - c * 0.045f;
                chargeSquashY = 1f + c * 0.035f;
            }

            float finalX = targetX + slideOffsetX + chargePullX + chargeJitterX;
            float finalY = targetY + arriveHopY + breatheY + chargeJitterY;

            // 侧边贴贴时仅温和融入 36% 环境光（黑夜/篝火/提灯有氛围感，但始终清晰耐看）
            Color cozyDockedTint = Color.Lerp(Color.white, envTint, 0.36f);
            BindTextureAndTint(texture, ghostMode, baseColor, cozyDockedTint);

            _holderRect.anchoredPosition = new Vector2(finalX, finalY);
            _holderRect.sizeDelta = new Vector2(pxW, pxH);
            _holderRect.localScale = new Vector3(chargeSquashX, chargeSquashY, 1f);
            _holderRect.localRotation = Quaternion.Euler(0f, 0f, gentleSway);

            SetVisibleInternal(true, Mathf.Lerp(0.45f, 1f, easeOut));

            HasBubbleAnchor = true;
            float bx = Mathf.Clamp01(finalX / Screen.width);
            float by = Mathf.Clamp01((finalY + pxH * 0.5f + 12f) / Screen.height);
            BubbleAnchorNormalizedPos = new Vector2(bx, by);
        }

        private static bool IsOccludedIgnoringSelf(
            Vector3 origin,
            Vector3 dir,
            float maxDist,
            int occludeMask,
            Transform ignoreA,
            Transform ignoreB,
            Transform ignoreC)
        {
            try
            {
                RaycastHit[] hits = Physics.RaycastAll(origin, dir, maxDist, occludeMask, QueryTriggerInteraction.Ignore);
                if (hits == null || hits.Length == 0) return false;
                for (int i = 0; i < hits.Length; i++)
                {
                    Collider col = hits[i].collider;
                    if (col == null || col.isTrigger) continue;
                    Transform ct = col.transform;
                    if (ignoreA != null && (ct == ignoreA || ct.IsChildOf(ignoreA))) continue;
                    if (ignoreB != null && (ct == ignoreB || ct.IsChildOf(ignoreB))) continue;
                    if (ignoreC != null && (ct == ignoreC || ct.IsChildOf(ignoreC))) continue;
                    return true;
                }
            }
            catch { }
            return false;
        }

        public void Hide()
        {
            IsSideDocked = false;
            HasBubbleAnchor = false;
            SetVisibleInternal(false, 0f);
        }

        private void BindTextureAndTint(Texture texture, bool ghostMode, Color baseColor, Color envTint)
        {
            if (_rawImage == null) return;
            if (_rawImage.texture != texture)
            {
                _rawImage.texture = texture;
            }

            if (ghostMode)
            {
                float pulse = 0.5f + 0.5f * Mathf.Sin(_animTime * 2.1f);
                Color spectral = Color.Lerp(baseColor, new Color(0.76f, 0.95f, 1.0f, 1f), 0.62f);
                spectral.a = Mathf.Lerp(0.50f, 0.72f, pulse);
                _rawImage.color = spectral;
            }
            else
            {
                envTint.a = 1f;
                _rawImage.color = envTint;
            }
        }

        private void SetVisibleInternal(bool visible, float alpha)
        {
            IsShowing = visible;
            _wasVisible = visible;
            if (_canvasGroup != null)
            {
                _canvasGroup.alpha = visible ? Mathf.Clamp01(alpha) : 0f;
            }
            if (_holderGo != null && _holderGo.activeSelf != visible)
            {
                _holderGo.SetActive(visible);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            IsShowing = false;
            IsSideDocked = false;
            HasBubbleAnchor = false;
            if (_canvasGo != null)
            {
                UnityEngine.Object.Destroy(_canvasGo);
                _canvasGo = null;
            }
            _canvas = null;
            _holderGo = null;
            _holderRect = null;
            _canvasGroup = null;
            _rawImage = null;
        }
    }
}
