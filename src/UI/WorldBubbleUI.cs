using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Logging;
using PeakCompanion.Audio;
using PeakCompanion.Visual;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.TextCore.LowLevel;
using UnityEngine.UI;

namespace PeakCompanion.UI
{
    /// <summary>
    /// 伴侣高清晰度屏幕投影气泡（v0.7.0 彻底重构）：
    /// - 放弃易受低贴图 Mipmap 缩糊 / 像素化后处理 / 景深模糊影响的 WorldSpace 3D 文本，
    ///   改用共享 ScreenSpaceOverlay HUD 画布按小鱼 3D 头顶坐标实时投影渲染，任何画质档位下字体均 100% 锐利清晰；
    /// - 对所有动态 TMP 图集纹理强制开启 ignoreMipmapLimit = true，根治“低纹理质量下文字变糊”；
    /// - 内置快节奏逐字打字机演出 + 接入《PEAK》原生 3D 混音与环境混响的气泡语音音节（CompanionSfxSynth）；
    /// - 阅读停留计时从“整句话打完之后”才开始计算，大幅延长阅读时间，绝不会来不及看就消失。
    /// </summary>
    public sealed class WorldBubbleUI : MonoBehaviour
    {
        private static Canvas _sharedHudCanvas;
        private static RectTransform _sharedHudRect;
        private static bool _sharedHudMountedOnGame;
        private static Canvas _fallbackStandaloneCanvas;
        private static Canvas _cutsceneOverlayCanvas;
        private static RectTransform _cutsceneOverlayRect;
        private static Sprite _roundedCardSprite;
        private static Sprite _pointerTriSprite;
        private static TMP_FontAsset _cachedCjkTmpFont;
        private static bool _cachedFontIsOsFallback;
        private static Font _cachedOsUiFont;
        private static bool _cjkTmpAttempted;
        private static string _resolvedFontDesc = "Uninitialized";

        // 离屏高清烘焙画布（供 URP 后处理后硬件深度通道使用，气泡隐藏时相机完全停用 0 GPU 开销）
        // 高度 760px（对应 460.6 UI 单位）配合动态缩放，可完整容纳长中文与长英文气泡，短气泡物理尺寸 1:1 保持不变
        private const int BakeRtWidth = 960;
        private const int BakeRtHeight = 760;
        private const float BakeUiScale = 1.65f;
        private const int MaxBubbleWeightedUnits = 640; // 约 320 个中文字符或 640 个英文字符
        private const int BakeLayer = 31;
        private static int _bakeSlotCounter;
        private GameObject _bakeRigGo;
        private Camera _bakeCam;
        private Canvas _bakeCanvas;
        private RenderTexture _bakeRt;
        private bool _attachedToBakeCanvas;
        private Color _baseCardBgColor = new Color(0.08f, 0.11f, 0.16f, 0.91f);
        private Color _baseTailColor = new Color(0.08f, 0.11f, 0.16f, 0.91f);
        private Color _baseBodyTextColor = new Color(0.98f, 0.98f, 0.99f, 1f);
        private Color _baseNameTextColor = new Color(0.98f, 0.84f, 0.48f, 1f);

        private ManualLogSource _log;
        private CompanionSfxSynth _sfxSynth;
        private Func<bool> _suppressBlipsFn;
        private GameObject _bubbleRootGo;
        private RectTransform _bubbleRootRect;
        private CanvasGroup _canvasGroup;
        private RectTransform _panelRect;
        private Image _cardBgImage;
        private Outline _cardOutline;
        private GameObject _tailGo;
        private Image _tailImage;
        private GameObject _portraitFrameGo;
        private RawImage _portraitRawImage;
        private Image _headerRuleImage;
        private TextMeshProUGUI _tmpText;
        private Text _fallbackText;
        private TextMeshProUGUI _nameTmp;
        private Text _nameFallback;

        // Live2D (Spout2) 《PEAK》童子军手账风实时肖像卡状态
        private bool _portraitCardMode;
        private Texture _portraitTexture;
        private string _placementMode = "head"; // "head" | "hud_corner"
        private float _customCharInterval; // >0 时按外部字幕时长均匀逐字打出（vtuber World 字幕流）
        private bool _suppressBlipsForCurrentLine;

        // 逐字打字机状态
        private string _fullText = string.Empty;
        private string _currentExpression = "neutral";
        private int _revealedCount;
        private float _nextCharAt;
        private float _nextBlipAt;
        private bool _typingDone = true;
        private float _holdDurationAfterTyping = 6.0f;
        private float _visibleUntil;
        private float _fadeDuration = 0.55f;
        private float _heightOffset = 0.52f;
        private string _speakerName = string.Empty;
        private bool _usingTmp;
        private Vector2 _smoothedScreenPos;
        private bool _hasSmoothedPos;

        public string CurrentText => _fullText;
        public bool IsShowing => _canvasGroup != null && _canvasGroup.alpha > 0.01f;

        public void Initialize(string companionName, float heightOffset, ManualLogSource log, CompanionSfxSynth sfxSynth = null)
        {
            _log = log;
            _sfxSynth = sfxSynth;
            _speakerName = string.IsNullOrWhiteSpace(companionName) ? Loc.Name : companionName.Trim();
            _heightOffset = heightOffset;
            BuildHudBubble();
            SetVisualVisible(false, 0f);
        }

        public void BindSfxSynth(CompanionSfxSynth sfxSynth)
        {
            _sfxSynth = sfxSynth;
        }

        public void BindVoiceBlipSuppressor(Func<bool> suppressBlipsFn)
        {
            _suppressBlipsFn = suppressBlipsFn;
        }

        public void SetHeightOffset(float heightOffset)
        {
            _heightOffset = heightOffset;
        }

        public void SetSpeakerName(string companionName)
        {
            _speakerName = string.IsNullOrWhiteSpace(companionName) ? Loc.Name : companionName.Trim();
            ApplySpeakerNameText();
        }

        public void SetPortraitTexture(Texture portraitTex, bool enablePortraitCard)
        {
            bool nextMode = enablePortraitCard && portraitTex != null;
            bool texChanged = _portraitTexture != portraitTex;
            _portraitTexture = portraitTex;

            if (_portraitRawImage != null && texChanged)
            {
                _portraitRawImage.texture = portraitTex;
            }

            if (nextMode != _portraitCardMode)
            {
                _portraitCardMode = nextMode;
                ApplyCardVisualTheme();
            }
        }

        public void SetPlacementMode(string placementMode)
        {
            string norm = string.Equals(placementMode, "hud_corner", StringComparison.OrdinalIgnoreCase)
                ? "hud_corner"
                : "head";
            if (_placementMode == norm) return;
            _placementMode = norm;
            _hasSmoothedPos = false;
            UpdateTailVisibility();
        }

        public void ShowMessage(string text, float? overrideDurationSec = null, string expression = null)
        {
            ShowMessageInternal(text, overrideDurationSec, expression, speakDurationForTypewriter: null, suppressBlips: false);
        }

        /// <summary>
        /// 供可选 vtuber World 演出字幕流调用：按语速均匀逐字推进，静音伪水滴音节（避免与 vtuber TTS 叠音）。
        /// </summary>
        public void ShowSubtitleLine(string text, float speakDurationSec)
        {
            float safeSpeak = Mathf.Clamp(speakDurationSec, 0.35f, 16.0f);
            float holdAfter = Mathf.Clamp(text != null ? text.Length * 0.06f : 2.2f, 2.2f, 5.0f);
            ShowMessageInternal(text, holdAfter, null, speakDurationForTypewriter: safeSpeak, suppressBlips: true);
        }

        public void CutSubtitle()
        {
            if (string.IsNullOrEmpty(_fullText)) return;
            float now = Time.unscaledTime;
            _typingDone = true;
            if (_usingTmp && _tmpText != null) _tmpText.maxVisibleCharacters = int.MaxValue;
            else if (_fallbackText != null) _fallbackText.text = _fullText;
            _visibleUntil = Mathf.Min(_visibleUntil, now + 1.4f);
        }

        private void ShowMessageInternal(string text, float? overrideDurationSec, string expression, float? speakDurationForTypewriter, bool suppressBlips)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            EnsureHudBubbleAlive();
            EnsureCjkFontOnTexts();

            string cleaned = TrimToWeightedBudget(text.Trim(), MaxBubbleWeightedUnits, out int weightedUnits);

            _fullText = cleaned;
            _currentExpression = string.IsNullOrWhiteSpace(expression) ? "neutral" : expression.Trim().ToLowerInvariant();
            _revealedCount = 0;
            _typingDone = false;
            _suppressBlipsForCurrentLine = suppressBlips;
            _customCharInterval = speakDurationForTypewriter.HasValue && cleaned.Length > 0
                ? Mathf.Clamp(speakDurationForTypewriter.Value / cleaned.Length, 0.008f, 0.16f)
                : 0f;
            float now = Time.unscaledTime;
            _nextCharAt = now + (speakDurationForTypewriter.HasValue ? 0.01f : 0.04f);
            _nextBlipAt = now;

            // 阅读停留时间严格从“最后一个字打字完成之后”才开始计算，确保玩家能从容完整读完
            float computedHold = Mathf.Clamp(5.0f + weightedUnits * 0.08f, 5.8f, 18.0f);
            _holdDurationAfterTyping = overrideDurationSec.HasValue && overrideDurationSec.Value > 0.5f
                ? Mathf.Clamp(overrideDurationSec.Value + (speakDurationForTypewriter.HasValue ? 0f : 2.2f), 2.2f, 22.0f)
                : computedHold;

            // 打字期间 alpha 始终为 1（直到 _typingDone 置 true 时才重新赋值为 now + _holdDurationAfterTyping）
            _visibleUntil = now + 60f;

            // 使用 TMP maxVisibleCharacters 提前固定换行布局（避免打字过程中卡片宽度乱跳！）
            if (_usingTmp && _tmpText != null)
            {
                _tmpText.text = _fullText;
                _tmpText.maxVisibleCharacters = 0;
            }
            else if (_fallbackText != null)
            {
                _fallbackText.text = string.Empty;
            }

            AdjustPanelWidthForText(_fullText);
            SetVisualVisible(true, 1f);
            if (_usingTmp && _tmpText != null)
            {
                try { _tmpText.ForceMeshUpdate(true, true); } catch { }
            }
            if (_panelRect != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(_panelRect);
            }

            if (!suppressBlips && (_suppressBlipsFn == null || !_suppressBlipsFn()))
            {
                _sfxSynth?.PlayBubblePop();
            }
        }

        public void HideImmediately()
        {
            _visibleUntil = 0f;
            _fullText = string.Empty;
            _revealedCount = 0;
            _typingDone = true;
            _hasSmoothedPos = false;
            if (_bakeCam != null) _bakeCam.enabled = false;
            SetVisualVisible(false, 0f);
        }

        public void Tick(
            Camera mainCamera,
            Vector2? pinnedNormalizedScreenPos = null,
            FlatCompanionDepthRenderPass depthPass = null,
            bool useWorldDepthMode = false,
            Vector3? worldBubbleAnchorOverride = null,
            Color? hudEnvTint = null,
            bool isCutscene = false,
            int shadowOccludeMask = 0,
            float dt = 0.016f)
        {
            if (_bubbleRootGo == null || _canvasGroup == null)
            {
                if (!string.IsNullOrEmpty(_fullText))
                {
                    EnsureHudBubbleAlive();
                }
                if (_bubbleRootGo == null || _canvasGroup == null)
                {
                    if (_bakeCam != null) _bakeCam.enabled = false;
                    depthPass?.ClearBubblePending();
                    return;
                }
            }
            else if (!string.IsNullOrEmpty(_fullText))
            {
                // 切图（机场 -> 关卡）期间原场景 GUIManager 销毁后，确保共享 HUD 层在新场景就绪时立刻完成重绑
                GUIManager curGui = GUIManager.instance;
                if (curGui != null && curGui.hudCanvasGroup != null &&
                    (_sharedHudRect == null || !_sharedHudMountedOnGame || _sharedHudRect.transform.parent != curGui.hudCanvasGroup.transform))
                {
                    EnsureHudBubbleAlive();
                }
            }

            transform.localPosition = new Vector3(0f, _heightOffset, 0f);

            float now = Time.unscaledTime;

            // 1) 驱动逐字打字机与 3D 语音音节（累加计时，避免低帧/录屏时英文字母掉帧卡顿）
            if (!_typingDone && !string.IsNullOrEmpty(_fullText))
            {
                if (_nextCharAt < now - 0.12f)
                {
                    _nextCharAt = now - 0.12f;
                }

                int guard = 0;
                bool revealedAny = false;
                char lastNonSpaceCh = '\0';
                while (!_typingDone && now >= _nextCharAt && guard < 16)
                {
                    guard++;
                    _revealedCount++;
                    char ch = _fullText[_revealedCount - 1];
                    char nextCh = _revealedCount < _fullText.Length ? _fullText[_revealedCount] : '\0';
                    revealedAny = true;
                    if (!char.IsWhiteSpace(ch)) lastNonSpaceCh = ch;

                    if (_revealedCount >= _fullText.Length)
                    {
                        _typingDone = true;
                        // 最后一个字输出完毕后才开始倒计时消失
                        _visibleUntil = now + _holdDurationAfterTyping;
                    }
                    else
                    {
                        float stepDelay = _customCharInterval > 0f
                            ? _customCharInterval
                            : ComputeCharDelay(ch, nextCh);
                        _nextCharAt += stepDelay;
                    }
                }

                if (revealedAny)
                {
                    if (_usingTmp && _tmpText != null)
                    {
                        _tmpText.maxVisibleCharacters = _typingDone ? int.MaxValue : _revealedCount;
                        ProtectTmpAtlasCrispness(_tmpText.font);
                    }
                    else if (_fallbackText != null)
                    {
                        _fallbackText.text = _typingDone
                            ? _fullText
                            : _fullText.Substring(0, _revealedCount);
                        if (_panelRect != null) LayoutRebuilder.ForceRebuildLayoutImmediate(_panelRect);
                    }

                    // 按时间节流触发水滴音节（避免英文高速逐字打出时连响吵耳；TTS/外部字幕期间自动静音）
                    if (lastNonSpaceCh != '\0' &&
                        !_suppressBlipsForCurrentLine &&
                        now >= _nextBlipAt &&
                        (_suppressBlipsFn == null || !_suppressBlipsFn()))
                    {
                        _sfxSynth?.PlayCharacterBlip(lastNonSpaceCh, _currentExpression);
                        _nextBlipAt = now + (lastNonSpaceCh <= 127 ? 0.078f : 0.085f);
                    }
                }
            }

            // 2) 计算淡入淡出透明度
            float alpha = 0f;
            if (!_typingDone)
            {
                alpha = 1f;
            }
            else if (now < _visibleUntil)
            {
                alpha = 1f;
            }
            else if (!string.IsNullOrEmpty(_fullText))
            {
                float over = now - _visibleUntil;
                alpha = Mathf.Clamp01(1f - over / Mathf.Max(0.15f, _fadeDuration));
                if (alpha <= 0.002f)
                {
                    _fullText = string.Empty;
                    _hasSmoothedPos = false;
                    if (_bakeCam != null) _bakeCam.enabled = false;
                    depthPass?.ClearBubblePending();
                    SetVisualVisible(false, 0f);
                    return;
                }
            }
            else
            {
                if (_bakeCam != null) _bakeCam.enabled = false;
                depthPass?.ClearBubblePending();
                SetVisualVisible(false, 0f);
                return;
            }

            bool needCutsceneOverlay = isCutscene && _sharedHudCanvas != null && !_sharedHudCanvas.enabled;

            // 3) 固定探险手账卡片位（左下角）或第一人称/侧边贴屏固定锚点：保持 ScreenSpaceOverlay 清晰显示 + 柔和融入环境光
            if (_portraitCardMode && _placementMode == "hud_corner")
            {
                SwitchBubbleParentToBake(false, needCutsceneOverlay);
                depthPass?.ClearBubblePending();
                RectTransform activeHudRect = needCutsceneOverlay ? _cutsceneOverlayRect : _sharedHudRect;
                if (activeHudRect == null || _bubbleRootRect == null)
                {
                    SetVisualVisible(false, 0f);
                    return;
                }

                ApplyHudEnvTint(hudEnvTint);
                Vector2 hudSize = ResolveHudCanvasSize(activeHudRect);
                float cardHalfW = (_panelRect != null ? _panelRect.rect.width : 500f) * 0.5f;
                float hx = cardHalfW + 36f;
                float hy = Mathf.Max(158f, hudSize.y * 0.165f);
                Vector2 cornerAnchored = new Vector2(hx - hudSize.x * 0.5f, hy - hudSize.y * 0.5f);
                _smoothedScreenPos = cornerAnchored;
                _hasSmoothedPos = true;
                _bubbleRootRect.anchoredPosition = cornerAnchored;
                _bubbleRootRect.localScale = Vector3.one * 0.96f;
                UpdateTailVisibility(forceHide: true);
                SetVisualVisible(true, alpha);
                return;
            }

            if (pinnedNormalizedScreenPos.HasValue)
            {
                SwitchBubbleParentToBake(false, needCutsceneOverlay);
                depthPass?.ClearBubblePending();
                RectTransform activeHudRect = needCutsceneOverlay ? _cutsceneOverlayRect : _sharedHudRect;
                if (activeHudRect == null || _bubbleRootRect == null)
                {
                    SetVisualVisible(false, 0f);
                    return;
                }

                ApplyHudEnvTint(hudEnvTint);
                Vector2 pinnedCanvasSize = ResolveHudCanvasSize(activeHudRect);
                float psx = pinnedNormalizedScreenPos.Value.x * pinnedCanvasSize.x;
                float psy = pinnedNormalizedScreenPos.Value.y * pinnedCanvasSize.y;

                float pHalfW = (_panelRect != null ? _panelRect.rect.width : 380f) * 0.52f;
                float pCardH = (_panelRect != null ? _panelRect.rect.height : 96f) + 28f;
                psx = Mathf.Clamp(psx, pHalfW + 24f, Mathf.Max(pHalfW + 24f, pinnedCanvasSize.x - pHalfW - 24f));
                psy = Mathf.Clamp(psy, 40f, Mathf.Max(40f, pinnedCanvasSize.y - pCardH - 24f));

                Vector2 pinnedAnchored = new Vector2(psx - pinnedCanvasSize.x * 0.5f, psy - pinnedCanvasSize.y * 0.5f);
                _smoothedScreenPos = pinnedAnchored;
                _hasSmoothedPos = true;
                _bubbleRootRect.anchoredPosition = pinnedAnchored;
                _bubbleRootRect.localScale = Vector3.one * 0.94f;
                UpdateTailVisibility(forceHide: false);
                SetVisualVisible(true, alpha);
                return;
            }

            // 4) 世界空间 URP 硬件深度 + 光照/雾效渲染路径（全外观通用，0 拖影、完全真实 3D 遮挡！）
            if (useWorldDepthMode && mainCamera != null && depthPass != null && !depthPass.ShouldUseOverlayFallback)
            {
                EnsureBakeRigCreated();
                if (_bakeCam != null && _bakeRt != null && _bakeCanvas != null)
                {
                    SwitchBubbleParentToBake(true);
                    ApplyHudEnvTint(null); // 真实世界光影与雾效交由 FlatCompanionDepthRenderPass 统一处理
                    UpdateTailVisibility(forceHide: false);
                    _bubbleRootRect.anchoredPosition = new Vector2(0f, 12f);
                    _bubbleRootRect.localScale = Vector3.one;
                    // RT 内部保持 100% 锐利不透明，淡入淡出透明度由 3D 材质 alpha 驱动
                    SetVisualVisible(true, 1f);

                    // 使用 CameraType.Preview 手动按需渲染（完全绕过 PEAK 原生 SingleBufferFeature 与 0.4x renderScale，
                    // 既保证 960x760 满分辨率锐利中文 SDF 字体，又严格保留背景透明 Alpha=0 杜绝黑框！）
                    try
                    {
                        if (_panelRect != null)
                        {
                            LayoutRebuilder.ForceRebuildLayoutImmediate(_panelRect);
                        }
                        Canvas.ForceUpdateCanvases();

                        // 超长多行/含换行符文本自适应缩放兜底：确保卡片宽高绝不超出离屏 RT 边界被裁切
                        if (_panelRect != null)
                        {
                            float availW = (BakeRtWidth / BakeUiScale) - 18f;
                            float availH = (BakeRtHeight / BakeUiScale) - 20f;
                            float neededW = _panelRect.rect.width + 16f;
                            float neededH = _panelRect.rect.height + 28f;
                            float fitScale = 1f;
                            if (neededW > availW && neededW > 1f) fitScale = Mathf.Min(fitScale, availW / neededW);
                            if (neededH > availH && neededH > 1f) fitScale = Mathf.Min(fitScale, availH / neededH);
                            fitScale = Mathf.Clamp(fitScale, 0.42f, 1f);
                            if (fitScale < 0.999f)
                            {
                                _bubbleRootRect.localScale = Vector3.one * fitScale;
                                Canvas.ForceUpdateCanvases();
                            }
                        }

                        _bakeCam.Render();
                    }
                    catch { }

                    Vector3 worldAnchorPos = worldBubbleAnchorOverride ?? transform.position;
                    depthPass.PrepareBubbleQuad(
                        _bakeRt,
                        (float)BakeRtWidth / BakeRtHeight,
                        worldAnchorPos,
                        mainCamera,
                        alpha,
                        isCutscene,
                        shadowOccludeMask,
                        dt);
                    return;
                }
            }

            // 5) 传统 ScreenSpaceOverlay 屏幕投影兜底（关闭世界深度开关或硬件深度回退时生效）
            SwitchBubbleParentToBake(false, needCutsceneOverlay);
            depthPass?.ClearBubblePending();
            ApplyHudEnvTint(hudEnvTint);
            UpdateTailVisibility(forceHide: false);

            // 4) 3D 头顶锚点 -> 屏幕空间 HUD 投影（背向相机或过远时自动隐藏，绝不穿帮）
            RectTransform fallbackHudRect = needCutsceneOverlay ? _cutsceneOverlayRect : _sharedHudRect;
            if (mainCamera == null || fallbackHudRect == null || _bubbleRootRect == null)
            {
                SetVisualVisible(false, 0f);
                return;
            }

            Vector3 worldAnchor = transform.position;
            Vector3 screenPos = mainCamera.WorldToScreenPoint(worldAnchor);
            float dist = screenPos.z;
            if (dist <= 0.12f || dist > 28f)
            {
                SetVisualVisible(false, 0f);
                return;
            }

            // 距离微淡出（22m ~ 28m 柔和消隐）
            float distFade = dist <= 22f ? 1f : Mathf.Clamp01(1f - (dist - 22f) / 6f);
            float finalAlpha = alpha * distFade;
            if (finalAlpha <= 0.005f)
            {
                SetVisualVisible(false, 0f);
                return;
            }

            // 将像素坐标映射到参考分辨率画布坐标系，并限制在屏幕安全边距内防截断
            Vector2 canvasSize = ResolveHudCanvasSize(fallbackHudRect);
            float sx = Screen.width > 0 ? (screenPos.x / Screen.width) * canvasSize.x : canvasSize.x * 0.5f;
            float sy = Screen.height > 0 ? (screenPos.y / Screen.height) * canvasSize.y : canvasSize.y * 0.5f;

            // 上移一点留出小鱼头顶呼吸空间
            sy += 26f;

            float halfW = (_panelRect != null ? _panelRect.rect.width : 380f) * 0.52f;
            float cardH = (_panelRect != null ? _panelRect.rect.height : 96f) + 28f;
            sx = Mathf.Clamp(sx, halfW + 24f, Mathf.Max(halfW + 24f, canvasSize.x - halfW - 24f));
            sy = Mathf.Clamp(sy, 40f, Mathf.Max(40f, canvasSize.y - cardH - 24f));

            Vector2 targetAnchored = new Vector2(sx - canvasSize.x * 0.5f, sy - canvasSize.y * 0.5f);
            if (!_hasSmoothedPos || Vector2.Distance(_smoothedScreenPos, targetAnchored) > 260f)
            {
                _smoothedScreenPos = targetAnchored;
                _hasSmoothedPos = true;
            }
            else
            {
                _smoothedScreenPos = Vector2.Lerp(_smoothedScreenPos, targetAnchored, 1f - Mathf.Exp(-18f * Time.unscaledDeltaTime));
            }

            _bubbleRootRect.anchoredPosition = _smoothedScreenPos;

            // 温和距离缩放，始终保持清晰易读
            float scale = Mathf.Clamp(1.04f - Mathf.Max(0f, dist - 2.2f) * 0.016f, 0.78f, 1.04f);
            _bubbleRootRect.localScale = Vector3.one * scale;

            SetVisualVisible(true, finalAlpha);
        }

        private static float ComputeCharDelay(char ch, char nextCh)
        {
            if (ch == ' ' || ch == '\t')
                return 0.002f; // 英文词间空格几乎无顿挫
            if (ch == '\n' || ch == '\r')
                return 0.045f;
            if (ch == '。' || ch == '！' || ch == '？' || ch == '…')
                return 0.090f;
            if (ch == '，' || ch == '、' || ch == '；' || ch == '：')
                return 0.055f;
            if (ch <= 127)
            {
                if (ch == '.' && nextCh == '.')
                    return 0.016f; // 连续省略号快速带过
                if (ch == '!' || ch == '?' || ch == '.')
                    return 0.048f;
                if (ch == ',' || ch == ';' || ch == ':')
                    return 0.030f;
                return 0.008f; // 英文/数字约 120 字符/秒，干脆顺滑
            }
            return 0.026f;     // 中文约 38 字/秒，保持自然节奏
        }

        private static int ComputeWeightedUnits(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int units = 0;
            for (int i = 0; i < text.Length; i++)
            {
                units += text[i] > 127 ? 2 : 1;
            }
            return units;
        }

        private static string TrimToWeightedBudget(string text, int maxUnits, out int totalUnits)
        {
            totalUnits = 0;
            if (string.IsNullOrEmpty(text)) return string.Empty;

            int cutIdx = -1;
            int units = 0;
            for (int i = 0; i < text.Length; i++)
            {
                int w = text[i] > 127 ? 2 : 1;
                if (units + w > maxUnits)
                {
                    cutIdx = i;
                    break;
                }
                units += w;
            }

            if (cutIdx < 0)
            {
                totalUnits = units;
                return text;
            }

            // 仅在极端超长文本时触发：优先回退到最近的英文单词边界，避免把单词从中间腰斩
            int safeCut = Math.Max(0, cutIdx - 3);
            if (safeCut > 24 && safeCut < text.Length && text[safeCut] <= 127 && !char.IsWhiteSpace(text[safeCut]))
            {
                int spaceIdx = text.LastIndexOf(' ', safeCut, Math.Min(24, safeCut));
                if (spaceIdx > 16) safeCut = spaceIdx;
            }

            string trimmed = text.Substring(0, safeCut).TrimEnd() + "...";
            totalUnits = ComputeWeightedUnits(trimmed);
            return trimmed;
        }

        private static Vector2 ResolveHudCanvasSize(RectTransform targetRect = null)
        {
            RectTransform rt = targetRect != null ? targetRect : _sharedHudRect;
            if (rt != null)
            {
                Vector2 r = rt.rect.size;
                if (r.x > 10f && r.y > 10f) return r;
                if (rt.sizeDelta.x > 10f && rt.sizeDelta.y > 10f) return rt.sizeDelta;
            }
            return new Vector2(1920f, 1080f);
        }

        private static void EnsureCutsceneOverlayCanvas()
        {
            if (_cutsceneOverlayCanvas != null && _cutsceneOverlayRect != null) return;
            var canvasGo = new GameObject("PeakCompanion_CutsceneBubbleOverlayCanvas");
            UnityEngine.Object.DontDestroyOnLoad(canvasGo);

            _cutsceneOverlayCanvas = canvasGo.AddComponent<Canvas>();
            _cutsceneOverlayCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _cutsceneOverlayCanvas.sortingOrder = 60;
            _cutsceneOverlayCanvas.pixelPerfect = false;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            _cutsceneOverlayRect = canvasGo.GetComponent<RectTransform>();
        }

        private void EnsureHudBubbleAlive()
        {
            GUIManager gui = GUIManager.instance;
            bool needGameHudRebind = gui != null && gui.hudCanvasGroup != null &&
                (!_sharedHudMountedOnGame || _sharedHudRect == null || _sharedHudRect.transform.parent != gui.hudCanvasGroup.transform);

            if (needGameHudRebind)
            {
                EnsureSharedHudCanvas();
            }

            if (_bubbleRootGo == null || _sharedHudCanvas == null || _sharedHudRect == null)
            {
                BuildHudBubble();
                // 若正在播放台词过程中因切图重建了气泡骨架，立即恢复当前台词与字数进度
                if (!string.IsNullOrEmpty(_fullText))
                {
                    if (_usingTmp && _tmpText != null)
                    {
                        _tmpText.text = _fullText;
                        _tmpText.maxVisibleCharacters = _typingDone ? int.MaxValue : _revealedCount;
                    }
                    else if (_fallbackText != null)
                    {
                        _fallbackText.text = _typingDone
                            ? _fullText
                            : _fullText.Substring(0, Mathf.Clamp(_revealedCount, 0, _fullText.Length));
                    }
                    AdjustPanelWidthForText(_fullText);
                }
                return;
            }

            if (!_attachedToBakeCanvas && _sharedHudRect != null && _bubbleRootGo.transform.parent != _sharedHudRect.transform)
            {
                _bubbleRootGo.transform.SetParent(_sharedHudRect.transform, false);
                SetLayerRecursive(_bubbleRootGo.transform, _sharedHudRect.gameObject.layer);
                _bubbleRootRect.anchorMin = new Vector2(0.5f, 0.5f);
                _bubbleRootRect.anchorMax = new Vector2(0.5f, 0.5f);
                _bubbleRootRect.pivot = new Vector2(0.5f, 0f);
                _hasSmoothedPos = false;
            }
        }

        private static void EnsureSharedHudCanvas()
        {
            EnsureSpritesBuilt();

            // 优先直接挂载到《PEAK》原生 GUIManager.instance.hudCanvasGroup 下：
            // 拍照隐藏 HUD、望远镜、结算/过场隐藏与屏幕缩放全部 100% 跟随原版自动联动！
            try
            {
                GUIManager gui = GUIManager.instance;
                if (gui != null && gui.hudCanvasGroup != null)
                {
                    if (_sharedHudMountedOnGame && _sharedHudRect != null && _sharedHudCanvas != null &&
                        _sharedHudRect.transform.parent == gui.hudCanvasGroup.transform)
                    {
                        return;
                    }

                    Canvas parentCanvas = gui.hudCanvas != null
                        ? gui.hudCanvas
                        : gui.hudCanvasGroup.GetComponentInParent<Canvas>();
                    if (parentCanvas != null)
                    {
                        Transform existing = gui.hudCanvasGroup.transform.Find("PeakCompanion_BubbleLayer");
                        GameObject layerGo = existing != null
                            ? existing.gameObject
                            : new GameObject("PeakCompanion_BubbleLayer", typeof(RectTransform));
                        if (existing == null)
                        {
                            layerGo.transform.SetParent(gui.hudCanvasGroup.transform, false);
                        }
                        RectTransform layerRt = layerGo.GetComponent<RectTransform>();
                        layerRt.anchorMin = Vector2.zero;
                        layerRt.anchorMax = Vector2.one;
                        layerRt.offsetMin = Vector2.zero;
                        layerRt.offsetMax = Vector2.zero;
                        layerRt.localScale = Vector3.one;
                        layerRt.localRotation = Quaternion.identity;
                        layerGo.transform.SetAsLastSibling();

                        // 迁移主菜单兜底画布下已存在的气泡并销毁孤立画布
                        if (_fallbackStandaloneCanvas != null)
                        {
                            Transform oldRoot = _fallbackStandaloneCanvas.transform;
                            for (int i = oldRoot.childCount - 1; i >= 0; i--)
                            {
                                oldRoot.GetChild(i).SetParent(layerRt, false);
                            }
                            UnityEngine.Object.Destroy(_fallbackStandaloneCanvas.gameObject);
                            _fallbackStandaloneCanvas = null;
                        }

                        _sharedHudCanvas = parentCanvas;
                        _sharedHudRect = layerRt;
                        _sharedHudMountedOnGame = true;
                        return;
                    }
                }
            }
            catch { }

            if (_sharedHudCanvas != null && _sharedHudRect != null) return;

            // 仅在主菜单/GUIManager 尚未就绪时创建轻量临时画布，进局后自动迁移并销毁
            var canvasGo = new GameObject("PeakCompanion_HudBubbleFallbackCanvas");
            UnityEngine.Object.DontDestroyOnLoad(canvasGo);

            _fallbackStandaloneCanvas = canvasGo.AddComponent<Canvas>();
            _fallbackStandaloneCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _fallbackStandaloneCanvas.sortingOrder = 60;
            _fallbackStandaloneCanvas.pixelPerfect = false;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            _sharedHudCanvas = _fallbackStandaloneCanvas;
            _sharedHudRect = canvasGo.GetComponent<RectTransform>();
            _sharedHudMountedOnGame = false;
        }

        private void BuildHudBubble()
        {
            EnsureSharedHudCanvas();
            if (_bubbleRootGo != null)
            {
                UnityEngine.Object.Destroy(_bubbleRootGo);
                _bubbleRootGo = null;
            }

            // 关键：重建后的气泡挂载在共享 HUD 画布下，必须同步清零烘焙画布标志位！
            // 否则机场切关卡重建后 SwitchBubbleParentToBake(true) 会误以为已在烘焙画布而跳过迁移，把 (0, 12) 写死在屏幕正中央！
            _attachedToBakeCanvas = false;
            _hasSmoothedPos = false;

            _bubbleRootGo = new GameObject("CompanionBubble_" + _speakerName);
            _bubbleRootGo.transform.SetParent(_sharedHudRect != null ? _sharedHudRect.transform : _sharedHudCanvas.transform, false);
            _bubbleRootRect = _bubbleRootGo.AddComponent<RectTransform>();
            _bubbleRootRect.anchorMin = new Vector2(0.5f, 0.5f);
            _bubbleRootRect.anchorMax = new Vector2(0.5f, 0.5f);
            _bubbleRootRect.pivot = new Vector2(0.5f, 0f);
            _bubbleRootRect.sizeDelta = new Vector2(410f, 120f);

            _canvasGroup = _bubbleRootGo.AddComponent<CanvasGroup>();
            _canvasGroup.interactable = false;
            _canvasGroup.blocksRaycasts = false;

            // 外层描边 + 圆角卡片（普通态暗暖石板；Live2D 肖像卡态自动切换为《PEAK》童子军手账暖羊皮纸+深墨描边风格）
            var panelGo = new GameObject("CardPanel");
            panelGo.transform.SetParent(_bubbleRootGo.transform, false);
            _panelRect = panelGo.AddComponent<RectTransform>();
            _panelRect.anchorMin = new Vector2(0.5f, 0f);
            _panelRect.anchorMax = new Vector2(0.5f, 0f);
            _panelRect.pivot = new Vector2(0.5f, 0f);
            _panelRect.anchoredPosition = new Vector2(0f, 11f);
            _panelRect.sizeDelta = new Vector2(396f, 84f);

            _cardBgImage = panelGo.AddComponent<Image>();
            _cardBgImage.sprite = _roundedCardSprite;
            _cardBgImage.type = Image.Type.Sliced;
            _cardBgImage.color = new Color(0.08f, 0.11f, 0.16f, 0.91f);
            _cardBgImage.raycastTarget = false;

            _cardOutline = panelGo.AddComponent<Outline>();
            _cardOutline.effectColor = new Color(0.95f, 0.80f, 0.44f, 0.72f);
            _cardOutline.effectDistance = new Vector2(1.5f, -1.5f);

            var cardShadow = panelGo.AddComponent<Shadow>();
            cardShadow.effectColor = new Color(0f, 0f, 0f, 0.48f);
            cardShadow.effectDistance = new Vector2(0f, -4f);

            var rowLayout = panelGo.AddComponent<HorizontalLayoutGroup>();
            rowLayout.padding = new RectOffset(14, 18, 11, 13);
            rowLayout.spacing = 12f;
            rowLayout.childAlignment = TextAnchor.UpperLeft;
            rowLayout.childControlWidth = true;
            rowLayout.childControlHeight = true;
            rowLayout.childForceExpandWidth = false;
            rowLayout.childForceExpandHeight = false;

            var fitter = panelGo.AddComponent<ContentSizeFitter>();
            fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            // 左侧：可选 Live2D 实时肖像徽章框（《PEAK》童子军羊皮纸+暖金内框，非 Live2D 时完全隐藏不占宽）
            _portraitFrameGo = new GameObject("PortraitBadge");
            _portraitFrameGo.transform.SetParent(panelGo.transform, false);
            var portraitLe = _portraitFrameGo.AddComponent<LayoutElement>();
            portraitLe.minWidth = 88f;
            portraitLe.preferredWidth = 88f;
            portraitLe.minHeight = 88f;
            portraitLe.preferredHeight = 88f;
            portraitLe.flexibleWidth = 0f;
            portraitLe.flexibleHeight = 0f;

            var frameBg = _portraitFrameGo.AddComponent<Image>();
            frameBg.sprite = _roundedCardSprite;
            frameBg.type = Image.Type.Sliced;
            frameBg.color = new Color(0.91f, 0.85f, 0.75f, 1f); // 柔和暖沙底衬托透明 Live2D 角色
            frameBg.raycastTarget = false;

            var frameOutline = _portraitFrameGo.AddComponent<Outline>();
            frameOutline.effectColor = new Color(0.145f, 0.114f, 0.094f, 1f);
            frameOutline.effectDistance = new Vector2(2f, -2f);

            var goldRimGo = new GameObject("GoldRim");
            goldRimGo.transform.SetParent(_portraitFrameGo.transform, false);
            var goldRimRect = goldRimGo.AddComponent<RectTransform>();
            goldRimRect.anchorMin = Vector2.zero;
            goldRimRect.anchorMax = Vector2.one;
            goldRimRect.offsetMin = new Vector2(2f, 2f);
            goldRimRect.offsetMax = new Vector2(-2f, -2f);
            var goldRimImg = goldRimGo.AddComponent<Image>();
            goldRimImg.sprite = _roundedCardSprite;
            goldRimImg.type = Image.Type.Sliced;
            goldRimImg.color = new Color(0.95f, 0.76f, 0.31f, 0.32f);
            goldRimImg.raycastTarget = false;

            var maskGo = new GameObject("PortraitMask");
            maskGo.transform.SetParent(_portraitFrameGo.transform, false);
            var maskRect = maskGo.AddComponent<RectTransform>();
            maskRect.anchorMin = Vector2.zero;
            maskRect.anchorMax = Vector2.one;
            maskRect.offsetMin = new Vector2(4f, 4f);
            maskRect.offsetMax = new Vector2(-4f, -4f);
            var maskImg = maskGo.AddComponent<Image>();
            maskImg.sprite = _roundedCardSprite;
            maskImg.type = Image.Type.Sliced;
            maskImg.color = Color.white;
            maskImg.raycastTarget = false;
            var mask = maskGo.AddComponent<Mask>();
            mask.showMaskGraphic = false;

            var rawGo = new GameObject("Live2DPortraitRaw");
            rawGo.transform.SetParent(maskGo.transform, false);
            var rawRect = rawGo.AddComponent<RectTransform>();
            rawRect.anchorMin = Vector2.zero;
            rawRect.anchorMax = Vector2.one;
            rawRect.offsetMin = Vector2.zero;
            rawRect.offsetMax = Vector2.zero;
            _portraitRawImage = rawGo.AddComponent<RawImage>();
            _portraitRawImage.color = Color.white;
            _portraitRawImage.raycastTarget = false;
            if (_portraitTexture != null) _portraitRawImage.texture = _portraitTexture;
            _portraitFrameGo.SetActive(false);

            // 右侧：文字竖排容器（姓名栏 + 手账细线 + 逐字正文）
            var textColGo = new GameObject("TextColumn");
            textColGo.transform.SetParent(panelGo.transform, false);
            var textColLe = textColGo.AddComponent<LayoutElement>();
            textColLe.flexibleWidth = 1f;
            var colLayout = textColGo.AddComponent<VerticalLayoutGroup>();
            colLayout.padding = new RectOffset(2, 0, 0, 0);
            colLayout.spacing = 5f;
            colLayout.childAlignment = TextAnchor.UpperLeft;
            colLayout.childControlWidth = true;
            colLayout.childControlHeight = true;
            colLayout.childForceExpandWidth = true;
            colLayout.childForceExpandHeight = false;

            // 底部小三角尾巴，指向伴侣头顶
            _tailGo = new GameObject("PointerTail");
            _tailGo.transform.SetParent(_bubbleRootGo.transform, false);
            var tailRect = _tailGo.AddComponent<RectTransform>();
            tailRect.anchorMin = new Vector2(0.5f, 0f);
            tailRect.anchorMax = new Vector2(0.5f, 0f);
            tailRect.pivot = new Vector2(0.5f, 0f);
            tailRect.anchoredPosition = Vector2.zero;
            tailRect.sizeDelta = new Vector2(20f, 12f);
            _tailImage = _tailGo.AddComponent<Image>();
            _tailImage.sprite = _pointerTriSprite;
            _tailImage.color = new Color(0.08f, 0.11f, 0.16f, 0.91f);
            _tailImage.raycastTarget = false;

            // 优先使用《PEAK》原生 TMP 中文字体及其内置回退链，仅在无原生中文字形时轻量回退至系统动态字体
            TMP_FontAsset cjkTmp = ResolveCjkTmpFont(_log);
            if (cjkTmp != null)
            {
                _usingTmp = true;
                ProtectTmpAtlasCrispness(cjkTmp);
                _nameTmp = CreateTmpText(textColGo.transform, "NameLabel", _speakerName, 17f,
                    new Color(0.98f, 0.84f, 0.48f, 1f), cjkTmp, bold: true);
                CreateHeaderRule(textColGo.transform);
                _tmpText = CreateTmpText(textColGo.transform, "BodyText", string.Empty, 23f,
                    new Color(0.98f, 0.98f, 0.99f, 1f), cjkTmp, bold: false);
                _log?.LogInfo($"[UI] HUD 投影气泡已启用锐利 CJK TMP 字体：{_resolvedFontDesc}");
            }
            else
            {
                _usingTmp = false;
                Font osFont = ResolveOsUiFont(_log);
                _nameFallback = CreateLegacyText(textColGo.transform, "NameLabel", _speakerName, 17,
                    new Color(0.98f, 0.84f, 0.48f, 1f), osFont, FontStyle.Bold);
                CreateHeaderRule(textColGo.transform);
                _fallbackText = CreateLegacyText(textColGo.transform, "BodyText", string.Empty, 23,
                    new Color(0.98f, 0.98f, 0.99f, 1f), osFont, FontStyle.Normal);
                _log?.LogInfo($"[UI] HUD 投影气泡已启用锐利 CJK UI.Text 动态字体：{_resolvedFontDesc}");
            }

            ApplyCardVisualTheme();
        }

        private void CreateHeaderRule(Transform parent)
        {
            var ruleGo = new GameObject("HeaderRule");
            ruleGo.transform.SetParent(parent, false);
            var le = ruleGo.AddComponent<LayoutElement>();
            le.minHeight = 2f;
            le.preferredHeight = 2f;
            le.flexibleHeight = 0f;
            _headerRuleImage = ruleGo.AddComponent<Image>();
            _headerRuleImage.color = new Color(0.82f, 0.75f, 0.65f, 0.85f);
            _headerRuleImage.raycastTarget = false;
            ruleGo.SetActive(false);
        }

        private void ApplySpeakerNameText()
        {
            string display = _portraitCardMode ? ("★ " + _speakerName) : _speakerName;
            if (_nameTmp != null) _nameTmp.text = display;
            if (_nameFallback != null) _nameFallback.text = display;
        }

        private void ApplyCardVisualTheme()
        {
            if (_panelRect == null || _cardBgImage == null) return;

            if (_portraitCardMode)
            {
                // 《PEAK》原版童子军手册风：暖羊皮纸卡片 + 粗深棕墨线框 + 松木深褐标题 + 清晰深墨正文
                _panelRect.sizeDelta = new Vector2(506f, 110f);
                _baseCardBgColor = new Color(0.965f, 0.933f, 0.863f, 0.98f);
                _baseTailColor = new Color(0.965f, 0.933f, 0.863f, 0.98f);
                _baseNameTextColor = new Color(0.22f, 0.17f, 0.13f, 1f);
                _baseBodyTextColor = new Color(0.165f, 0.137f, 0.118f, 1f);
                _cardBgImage.color = _baseCardBgColor;
                if (_cardOutline != null)
                {
                    _cardOutline.effectColor = new Color(0.145f, 0.114f, 0.094f, 1f);
                    _cardOutline.effectDistance = new Vector2(2.4f, -2.4f);
                }
                if (_tailImage != null)
                {
                    _tailImage.color = _baseTailColor;
                }
                if (_portraitFrameGo != null) _portraitFrameGo.SetActive(true);
                if (_headerRuleImage != null) _headerRuleImage.gameObject.SetActive(true);
                if (_nameTmp != null) _nameTmp.color = _baseNameTextColor;
                if (_nameFallback != null) _nameFallback.color = _baseNameTextColor;
                if (_tmpText != null) _tmpText.color = _baseBodyTextColor;
                if (_fallbackText != null) _fallbackText.color = _baseBodyTextColor;
            }
            else
            {
                // 默认高对比度轻便气泡（不占画面）
                _panelRect.sizeDelta = new Vector2(396f, 84f);
                _baseCardBgColor = new Color(0.08f, 0.11f, 0.16f, 0.95f);
                _baseTailColor = new Color(0.08f, 0.11f, 0.16f, 0.95f);
                _baseNameTextColor = new Color(0.98f, 0.84f, 0.48f, 1f);
                _baseBodyTextColor = new Color(0.98f, 0.98f, 0.99f, 1f);
                _cardBgImage.color = _baseCardBgColor;
                if (_cardOutline != null)
                {
                    _cardOutline.effectColor = new Color(0.95f, 0.80f, 0.44f, 0.78f);
                    _cardOutline.effectDistance = new Vector2(1.5f, -1.5f);
                }
                if (_tailImage != null)
                {
                    _tailImage.color = _baseTailColor;
                }
                if (_portraitFrameGo != null) _portraitFrameGo.SetActive(false);
                if (_headerRuleImage != null) _headerRuleImage.gameObject.SetActive(false);
                if (_nameTmp != null) _nameTmp.color = _baseNameTextColor;
                if (_nameFallback != null) _nameFallback.color = _baseNameTextColor;
                if (_tmpText != null) _tmpText.color = _baseBodyTextColor;
                if (_fallbackText != null) _fallbackText.color = _baseBodyTextColor;
            }

            ApplySpeakerNameText();
            AdjustPanelWidthForText(_fullText);
            UpdateTailVisibility();
            LayoutRebuilder.ForceRebuildLayoutImmediate(_panelRect);
        }

        private void AdjustPanelWidthForText(string text)
        {
            if (_panelRect == null) return;
            int wUnits = ComputeWeightedUnits(text);
            float targetW;
            if (_portraitCardMode)
            {
                targetW = wUnits > 200 ? 556f : (wUnits > 110 ? 532f : 506f);
            }
            else
            {
                targetW = wUnits > 220 ? 536f : (wUnits > 120 ? 488f : (wUnits > 64 ? 444f : 396f));
            }
            Vector2 sd = _panelRect.sizeDelta;
            if (Mathf.Abs(sd.x - targetW) > 0.5f)
            {
                _panelRect.sizeDelta = new Vector2(targetW, sd.y);
            }
        }

        private void UpdateTailVisibility(bool forceHide = false)
        {
            if (_tailGo == null) return;
            bool showTail = !forceHide && !(_portraitCardMode && _placementMode == "hud_corner");
            if (_tailGo.activeSelf != showTail) _tailGo.SetActive(showTail);
        }

        private void EnsureCjkFontOnTexts()
        {
            if (!_usingTmp || _tmpText == null) return;
            if (_cachedCjkTmpFont != null && !_cachedFontIsOsFallback && _tmpText.font == _cachedCjkTmpFont)
            {
                ProtectTmpAtlasCrispness(_cachedCjkTmpFont);
                return;
            }

            TMP_FontAsset refreshed = ResolveCjkTmpFont(_log);
            if (refreshed != null)
            {
                ProtectTmpAtlasCrispness(refreshed);
                if (_nameTmp != null) _nameTmp.font = refreshed;
                if (_tmpText != null) _tmpText.font = refreshed;
            }
        }

        /// <summary>
        /// 根治“低纹理质量设置下文字变花变糊”：强制所有动态图集纹理忽略 globalTextureMipmapLimit！
        /// </summary>
        private static void ProtectTmpAtlasCrispness(TMP_FontAsset font)
        {
            if (font == null) return;
            try
            {
                if (font.atlasTextures != null)
                {
                    for (int i = 0; i < font.atlasTextures.Length; i++)
                    {
                        Texture2D tex = font.atlasTextures[i];
                        if (tex == null) continue;
                        tex.ignoreMipmapLimit = true;
                        tex.filterMode = FilterMode.Bilinear;
                        tex.anisoLevel = 4;
                        tex.mipMapBias = 0f;
                    }
                }
                else if (font.atlasTexture is Texture2D singleTex)
                {
                    singleTex.ignoreMipmapLimit = true;
                    singleTex.filterMode = FilterMode.Bilinear;
                }
            }
            catch { }
        }

        private void SetVisualVisible(bool visible, float alpha)
        {
            if (_canvasGroup != null) _canvasGroup.alpha = visible ? alpha : 0f;
            if (_bubbleRootGo != null && _bubbleRootGo.activeSelf != visible)
                _bubbleRootGo.SetActive(visible);
        }

        private static void EnsureSpritesBuilt()
        {
            if (_roundedCardSprite == null)
            {
                const int size = 48;
                const int r = 12;
                var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
                tex.ignoreMipmapLimit = true;
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.filterMode = FilterMode.Bilinear;
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        float dx = Mathf.Max(0f, Mathf.Max(r - x, x - (size - 1 - r)));
                        float dy = Mathf.Max(0f, Mathf.Max(r - y, y - (size - 1 - r)));
                        float dist = Mathf.Sqrt(dx * dx + dy * dy);
                        float a = Mathf.Clamp01((r - dist) + 0.5f);
                        tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                    }
                }
                tex.Apply();
                _roundedCardSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(r, r, r, r));
            }

            if (_pointerTriSprite == null)
            {
                const int w = 24;
                const int h = 14;
                var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
                tex.ignoreMipmapLimit = true;
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.filterMode = FilterMode.Bilinear;
                for (int y = 0; y < h; y++)
                {
                    float halfWidth = (y / (float)(h - 1)) * (w * 0.5f);
                    for (int x = 0; x < w; x++)
                    {
                        float dist = Mathf.Abs((x + 0.5f) - w * 0.5f);
                        float a = Mathf.Clamp01(halfWidth - dist + 0.6f);
                        tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                    }
                }
                tex.Apply();
                _pointerTriSprite = Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0f), 100f);
            }
        }

        private static TMP_FontAsset _cachedCleanUiTmpFont;
        private static bool _cleanUiTmpAttempted;

        public static TMP_FontAsset GetSharedCjkTmpFont(ManualLogSource log = null)
        {
            TMP_FontAsset f = ResolveCjkTmpFont(log);
            if (f != null) ProtectTmpAtlasCrispness(f);
            return f;
        }

        /// <summary>
        /// 供高密度设置菜单正文/控件使用的清晰常规无衬线中文字体（54pt 动态 SDF，关闭 Mipmap 缩减）：
        /// 《PEAK》原生标题字体为超粗手绘描边体（适合 24pt+ 大标题与 HUD 气泡），在 14-16pt 设置正文处极易笔画粘连发糊；
        /// 本接口优先返回常规字重（msyh.ttc / Deng.ttf / Noto Sans CJK）以确保小字号清晰锐利，缺失时回退原版字体。
        /// </summary>
        public static TMP_FontAsset GetCleanUiBodyTmpFont(ManualLogSource log = null)
        {
            if (_cachedCleanUiTmpFont != null)
            {
                ProtectTmpAtlasCrispness(_cachedCleanUiTmpFont);
                return _cachedCleanUiTmpFont;
            }

            if (!_cleanUiTmpAttempted)
            {
                _cleanUiTmpAttempted = true;
                _cachedCleanUiTmpFont = TryCreateDynamicOsTmpFont(log, preferRegularWeight: true);
            }

            if (_cachedCleanUiTmpFont != null)
            {
                ProtectTmpAtlasCrispness(_cachedCleanUiTmpFont);
                return _cachedCleanUiTmpFont;
            }

            return GetSharedCjkTmpFont(log);
        }

        private static TMP_FontAsset ResolveCjkTmpFont(ManualLogSource log)
        {
            // 已命中《PEAK》原生中文字体则直接复用
            if (_cachedCjkTmpFont != null && !_cachedFontIsOsFallback)
                return _cachedCjkTmpFont;

            // 1) 始终优先查找《PEAK》原生自带 TMP 字体及其内置中文字形回退链（绝不用微软雅黑抢占游戏字体！）
            TMP_FontAsset gameCjk = TryFindGameCjkTmpFont();
            if (gameCjk != null)
            {
                _cachedCjkTmpFont = gameCjk;
                _cachedFontIsOsFallback = false;
                ProtectTmpAtlasCrispness(_cachedCjkTmpFont);
                _resolvedFontDesc = $"PEAK Native TMP ({gameCjk.name})";
                return _cachedCjkTmpFont;
            }

            if (_cachedCjkTmpFont != null)
                return _cachedCjkTmpFont;

            // 2) 仅当游戏自身无可用中文字形（如主菜单尚未加载或纯英文字体环境）时，才轻量回退至系统字体
            if (!_cjkTmpAttempted)
            {
                _cjkTmpAttempted = true;
                TMP_FontAsset dynamicOs = TryCreateDynamicOsTmpFont(log);
                if (dynamicOs != null)
                {
                    _cachedCjkTmpFont = dynamicOs;
                    _cachedFontIsOsFallback = true;
                    return _cachedCjkTmpFont;
                }
            }

            return null;
        }

        private static TMP_FontAsset TryCreateDynamicOsTmpFont(ManualLogSource log, bool preferRegularWeight = false)
        {
            List<string> candidatePaths = CollectCandidateCjkFontPaths(preferRegularWeight);
            Shader tmpShader = FindWorkingTmpShader();

            for (int i = 0; i < candidatePaths.Count; i++)
            {
                string path = candidatePaths[i];
                try
                {
                    // 更高采样点大小（54pt + 6px padding）确保中文字形在任意清晰度下都棱角分明
                    TMP_FontAsset asset = TMP_FontAsset.CreateFontAsset(
                        path,
                        0,
                        54,
                        6,
                        GlyphRenderMode.SDFAA,
                        1024,
                        1024);

                    if (asset == null) continue;
                    asset.atlasPopulationMode = AtlasPopulationMode.Dynamic;
                    asset.isMultiAtlasTexturesEnabled = true;
                    EnsureValidTmpMaterial(asset, tmpShader);
                    ProtectTmpAtlasCrispness(asset);

                    if (VerifyCjkGlyphs(asset))
                    {
                        ProtectTmpAtlasCrispness(asset);
                        asset.name = "PeakCompanion_CJK_" + Path.GetFileNameWithoutExtension(path);
                        UnityEngine.Object.DontDestroyOnLoad(asset);
                        _resolvedFontDesc = $"Dynamic OS File ({Path.GetFileName(path)}, 54pt SDF)";
                        return asset;
                    }
                    UnityEngine.Object.Destroy(asset);
                }
                catch (Exception ex)
                {
                    log?.LogDebug($"[UI] 从字体文件创建 TMP_FontAsset 跳过 ({path}): {ex.Message}");
                }
            }

            string[] families = { "Microsoft YaHei", "Microsoft YaHei UI", "SimHei", "DengXian", "PingFang SC", "Noto Sans CJK SC" };
            for (int i = 0; i < families.Length; i++)
            {
                try
                {
                    TMP_FontAsset asset = TMP_FontAsset.CreateFontAsset(families[i], "Regular", 54);
                    if (asset == null) continue;
                    asset.isMultiAtlasTexturesEnabled = true;
                    EnsureValidTmpMaterial(asset, tmpShader);
                    ProtectTmpAtlasCrispness(asset);

                    if (VerifyCjkGlyphs(asset))
                    {
                        ProtectTmpAtlasCrispness(asset);
                        asset.name = "PeakCompanion_CJK_" + families[i];
                        UnityEngine.Object.DontDestroyOnLoad(asset);
                        _resolvedFontDesc = $"DynamicOS Family ({families[i]}, 54pt SDF)";
                        return asset;
                    }
                    UnityEngine.Object.Destroy(asset);
                }
                catch (Exception ex)
                {
                    log?.LogDebug($"[UI] CreateFontAsset(family={families[i]}) 跳过: {ex.Message}");
                }
            }

            return null;
        }

        private static List<string> CollectCandidateCjkFontPaths(bool preferRegularWeight = false)
        {
            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddIfExists(string p)
            {
                if (!string.IsNullOrWhiteSpace(p) && File.Exists(p) && seen.Add(p))
                    results.Add(p);
            }

            string winFonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (!string.IsNullOrEmpty(winFonts))
            {
                if (preferRegularWeight)
                {
                    AddIfExists(Path.Combine(winFonts, "msyh.ttc"));
                    AddIfExists(Path.Combine(winFonts, "msyh.ttf"));
                    AddIfExists(Path.Combine(winFonts, "Deng.ttf"));
                    AddIfExists(Path.Combine(winFonts, "simhei.ttf"));
                    AddIfExists(Path.Combine(winFonts, "msyhbd.ttc"));
                    AddIfExists(Path.Combine(winFonts, "Dengb.ttf"));
                    AddIfExists(Path.Combine(winFonts, "simsun.ttc"));
                }
                else
                {
                    AddIfExists(Path.Combine(winFonts, "msyhbd.ttc"));
                    AddIfExists(Path.Combine(winFonts, "msyh.ttc"));
                    AddIfExists(Path.Combine(winFonts, "msyh.ttf"));
                    AddIfExists(Path.Combine(winFonts, "simhei.ttf"));
                    AddIfExists(Path.Combine(winFonts, "Dengb.ttf"));
                    AddIfExists(Path.Combine(winFonts, "Deng.ttf"));
                    AddIfExists(Path.Combine(winFonts, "simsun.ttc"));
                }
            }

            try
            {
                string[] osPaths = Font.GetPathsToOSFonts();
                if (osPaths != null)
                {
                    for (int i = 0; i < osPaths.Length; i++)
                    {
                        string p = osPaths[i];
                        if (string.IsNullOrEmpty(p)) continue;
                        string file = Path.GetFileName(p).ToLowerInvariant();
                        if (file.Contains("msyh") || file.Contains("simhei") || file.Contains("notosanscjk") ||
                            file.Contains("notosanssc") || file.Contains("pingfang") || file.Contains("sourcehansans") ||
                            file.Contains("deng"))
                        {
                            AddIfExists(p);
                        }
                    }
                }
            }
            catch { }

            return results;
        }

        private static TMP_FontAsset TryFindGameCjkTmpFont()
        {
            try
            {
                if (GUIManager.instance != null)
                {
                    var ascent = GUIManager.instance.GetComponentInChildren<AscentUI>(true);
                    if (ascent != null && ascent.text != null && VerifyCjkGlyphs(ascent.text.font))
                        return ascent.text.font;

                    if (GUIManager.instance.heroDayText != null && VerifyCjkGlyphs(GUIManager.instance.heroDayText.font))
                        return GUIManager.instance.heroDayText.font;

                    if (GUIManager.instance.interactNameText != null && VerifyCjkGlyphs(GUIManager.instance.interactNameText.font))
                        return GUIManager.instance.interactNameText.font;
                }

                var loaded = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
                if (loaded != null)
                {
                    for (int i = 0; i < loaded.Length; i++)
                    {
                        if (VerifyCjkGlyphs(loaded[i]))
                            return loaded[i];
                    }
                }
            }
            catch { }
            return null;
        }

        private static bool VerifyCjkGlyphs(TMP_FontAsset font)
        {
            if (font == null) return false;
            try
            {
                return font.HasCharacter('你', true, true)
                    && font.HasCharacter('我', true, true)
                    && font.HasCharacter('攀', true, true)
                    && font.HasCharacter('A', true, true);
            }
            catch
            {
                return false;
            }
        }

        private static Shader FindWorkingTmpShader()
        {
            try
            {
                if (TMP_Settings.defaultFontAsset != null &&
                    TMP_Settings.defaultFontAsset.material != null &&
                    TMP_Settings.defaultFontAsset.material.shader != null)
                {
                    return TMP_Settings.defaultFontAsset.material.shader;
                }
            }
            catch { }

            Shader s = Shader.Find("TextMeshPro/Mobile/Distance Field");
            if (s != null) return s;
            return Shader.Find("TextMeshPro/Distance Field");
        }

        private static void EnsureValidTmpMaterial(TMP_FontAsset asset, Shader fallbackShader)
        {
            if (asset == null) return;
            if (asset.material != null && asset.material.shader != null) return;
            if (fallbackShader != null)
            {
                Material mat = new Material(fallbackShader);
                if (asset.atlasTexture != null) mat.mainTexture = asset.atlasTexture;
                asset.material = mat;
            }
        }

        private static Font ResolveOsUiFont(ManualLogSource log)
        {
            if (_cachedOsUiFont != null) return _cachedOsUiFont;
            try
            {
                Font f = Font.CreateDynamicFontFromOSFont(
                    new[] { "Microsoft YaHei", "Microsoft YaHei UI", "SimHei", "DengXian", "PingFang SC", "Arial" },
                    32);
                if (f != null)
                {
                    UnityEngine.Object.DontDestroyOnLoad(f);
                    _cachedOsUiFont = f;
                    _resolvedFontDesc = "UI.Text OS Dynamic Font (Microsoft YaHei / SimHei)";
                    return _cachedOsUiFont;
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[UI] 创建系统动态字体失败: {ex.Message}");
            }

            Font builtin = null;
            try { builtin = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); } catch { }
            _cachedOsUiFont = builtin;
            _resolvedFontDesc = "LegacyRuntime.ttf (Fallback)";
            return builtin;
        }

        private static TextMeshProUGUI CreateTmpText(Transform parent, string name, string initial,
            float fontSize, Color color, TMP_FontAsset font, bool bold)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var txt = go.AddComponent<TextMeshProUGUI>();
            txt.font = font;
            txt.fontSize = fontSize;
            txt.fontStyle = bold ? FontStyles.Bold : FontStyles.Normal;
            txt.color = color;
            txt.text = initial;
            txt.textWrappingMode = TextWrappingModes.Normal;
            txt.overflowMode = TextOverflowModes.Overflow;
            txt.alignment = TextAlignmentOptions.TopLeft;
            txt.lineSpacing = 6f;
            txt.raycastTarget = false;
            return txt;
        }

        private static Text CreateLegacyText(Transform parent, string name, string initial,
            int fontSize, Color color, Font font, FontStyle style)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var txt = go.AddComponent<Text>();
            if (font != null) txt.font = font;
            txt.fontSize = fontSize;
            txt.fontStyle = style;
            txt.color = color;
            txt.text = initial;
            txt.horizontalOverflow = HorizontalWrapMode.Wrap;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            txt.alignment = TextAnchor.UpperLeft;
            txt.lineSpacing = 1.15f;
            txt.raycastTarget = false;
            return txt;
        }

        private void EnsureBakeRigCreated()
        {
            if (_bakeRigGo != null && _bakeCam != null && _bakeCanvas != null && _bakeRt != null && _bakeRt.IsCreated())
                return;

            DisposeBakeRig();

            _bakeRt = new RenderTexture(BakeRtWidth, BakeRtHeight, 16, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                name = "PeakCompanion_BubbleBakeRT",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                anisoLevel = 4,
                useMipMap = false,
                autoGenerateMips = false,
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };
            _bakeRt.Create();

            int slot = ++_bakeSlotCounter;
            _bakeRigGo = new GameObject($"PeakCompanion_BubbleBakeRig_{slot}");
            UnityEngine.Object.DontDestroyOnLoad(_bakeRigGo);
            _bakeRigGo.transform.position = new Vector3(slot * 40f, -6500f, 0f);
            _bakeRigGo.layer = BakeLayer;

            var camGo = new GameObject("BubbleBakeCam");
            camGo.transform.SetParent(_bakeRigGo.transform, false);
            camGo.layer = BakeLayer;
            _bakeCam = camGo.AddComponent<Camera>();
            // 关键：CameraType.Preview 直接绕过 PEAK 的 SingleBufferFeature（其入口检查 cameraType == Preview 立即返回）
            // 与 URP renderScale=0.4，彻底消除黑底与低清模糊！由 Tick() 按需调用 _bakeCam.Render()，气泡隐藏时 0 GPU 开销。
            _bakeCam.cameraType = CameraType.Preview;
            _bakeCam.orthographic = true;
            _bakeCam.orthographicSize = 1f;
            _bakeCam.aspect = (float)BakeRtWidth / BakeRtHeight;
            _bakeCam.nearClipPlane = 0.1f;
            _bakeCam.farClipPlane = 5f;
            _bakeCam.clearFlags = CameraClearFlags.SolidColor;
            _bakeCam.backgroundColor = new Color(0f, 0f, 0f, 0f);
            _bakeCam.cullingMask = 1 << BakeLayer;
            _bakeCam.depth = -100f;
            _bakeCam.allowHDR = false;
            _bakeCam.allowMSAA = false;
            _bakeCam.targetTexture = _bakeRt;
            _bakeCam.enabled = false;

            try
            {
                UniversalAdditionalCameraData uacd = camGo.GetComponent<UniversalAdditionalCameraData>() ?? camGo.AddComponent<UniversalAdditionalCameraData>();
                uacd.renderPostProcessing = false;
                uacd.antialiasing = AntialiasingMode.None;
                uacd.dithering = false;
                uacd.renderShadows = false;
                uacd.volumeLayerMask = 0;
                uacd.requiresColorOption = CameraOverrideOption.Off;
                uacd.requiresDepthOption = CameraOverrideOption.Off;
            }
            catch { }

            var canvasGo = new GameObject("BubbleBakeCanvas");
            canvasGo.transform.SetParent(_bakeRigGo.transform, false);
            canvasGo.layer = BakeLayer;
            _bakeCanvas = canvasGo.AddComponent<Canvas>();
            // WorldSpace 画布在任何 CameraType（含 Preview）下都会正常被相机剔除并绘制，且与正交视锥精确 1:1 映射
            _bakeCanvas.renderMode = RenderMode.WorldSpace;
            _bakeCanvas.worldCamera = _bakeCam;
            _bakeCanvas.pixelPerfect = false;

            float canvasW = BakeRtWidth / BakeUiScale;
            float canvasH = BakeRtHeight / BakeUiScale;
            RectTransform canvasRect = canvasGo.GetComponent<RectTransform>();
            canvasRect.localPosition = new Vector3(0f, 0f, 2f);
            canvasRect.localRotation = Quaternion.identity;
            canvasRect.sizeDelta = new Vector2(canvasW, canvasH);
            canvasRect.localScale = Vector3.one * (2f / canvasH);
        }

        private void SwitchBubbleParentToBake(bool toBake, bool useCutsceneOverlay = false)
        {
            if (_bubbleRootGo == null || _bubbleRootRect == null) return;
            if (!toBake && _bakeCam != null) _bakeCam.enabled = false;

            if (!toBake)
            {
                if (useCutsceneOverlay)
                {
                    EnsureCutsceneOverlayCanvas();
                }
                else if (_sharedHudRect == null || _sharedHudCanvas == null)
                {
                    EnsureSharedHudCanvas();
                }
            }

            Transform expectedParent = toBake
                ? (_bakeCanvas != null ? _bakeCanvas.transform : null)
                : (useCutsceneOverlay && _cutsceneOverlayRect != null
                    ? _cutsceneOverlayRect.transform
                    : (_sharedHudRect != null ? _sharedHudRect.transform : (_sharedHudCanvas != null ? _sharedHudCanvas.transform : null)));

            if (expectedParent == null) return;
            if (_attachedToBakeCanvas == toBake && _bubbleRootGo.transform.parent == expectedParent) return;

            if (toBake && _bakeCanvas != null)
            {
                _bubbleRootGo.transform.SetParent(_bakeCanvas.transform, false);
                SetLayerRecursive(_bubbleRootGo.transform, BakeLayer);
                _bubbleRootRect.anchorMin = new Vector2(0.5f, 0f);
                _bubbleRootRect.anchorMax = new Vector2(0.5f, 0f);
                _bubbleRootRect.pivot = new Vector2(0.5f, 0f);
                _bubbleRootRect.anchoredPosition = new Vector2(0f, 12f);
                _bubbleRootRect.localScale = Vector3.one;
                _attachedToBakeCanvas = true;
            }
            else
            {
                _bubbleRootGo.transform.SetParent(expectedParent, false);
                SetLayerRecursive(_bubbleRootGo.transform, expectedParent.gameObject.layer);
                _bubbleRootRect.anchorMin = new Vector2(0.5f, 0.5f);
                _bubbleRootRect.anchorMax = new Vector2(0.5f, 0.5f);
                _bubbleRootRect.pivot = new Vector2(0.5f, 0f);
                _attachedToBakeCanvas = false;
                _hasSmoothedPos = false;
            }

            if (_panelRect != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(_panelRect);
            }
        }

        private void ApplyHudEnvTint(Color? envTint)
        {
            Color mul = Color.white;
            if (envTint.HasValue)
            {
                Color c = envTint.Value;
                Color safe = new Color(Mathf.Max(c.r, 0.45f), Mathf.Max(c.g, 0.47f), Mathf.Max(c.b, 0.50f), 1f);
                mul = Color.Lerp(Color.white, safe, 0.32f);
            }

            if (_cardBgImage != null)
            {
                Color bg = _baseCardBgColor * mul;
                bg.a = _baseCardBgColor.a;
                _cardBgImage.color = bg;
            }
            if (_tailImage != null)
            {
                Color tl = _baseTailColor * mul;
                tl.a = _baseTailColor.a;
                _tailImage.color = tl;
            }
            if (_nameTmp != null)
            {
                Color nc = _baseNameTextColor * mul;
                nc.a = _baseNameTextColor.a;
                _nameTmp.color = nc;
            }
            if (_nameFallback != null)
            {
                Color nc = _baseNameTextColor * mul;
                nc.a = _baseNameTextColor.a;
                _nameFallback.color = nc;
            }
            if (_tmpText != null)
            {
                Color bc = _baseBodyTextColor * mul;
                bc.a = _baseBodyTextColor.a;
                _tmpText.color = bc;
            }
            if (_fallbackText != null)
            {
                Color bc = _baseBodyTextColor * mul;
                bc.a = _baseBodyTextColor.a;
                _fallbackText.color = bc;
            }
            if (_portraitRawImage != null)
            {
                _portraitRawImage.color = mul;
            }
        }

        private static void SetLayerRecursive(Transform root, int layer)
        {
            if (root == null) return;
            root.gameObject.layer = layer;
            for (int i = 0; i < root.childCount; i++)
            {
                SetLayerRecursive(root.GetChild(i), layer);
            }
        }

        private void DisposeBakeRig()
        {
            if (_attachedToBakeCanvas && _bubbleRootGo != null && _sharedHudCanvas != null)
            {
                _bubbleRootGo.transform.SetParent(_sharedHudCanvas.transform, false);
                _attachedToBakeCanvas = false;
            }
            if (_bakeCam != null)
            {
                _bakeCam.enabled = false;
                _bakeCam.targetTexture = null;
                _bakeCam = null;
            }
            _bakeCanvas = null;
            if (_bakeRigGo != null)
            {
                UnityEngine.Object.Destroy(_bakeRigGo);
                _bakeRigGo = null;
            }
            if (_bakeRt != null)
            {
                _bakeRt.Release();
                UnityEngine.Object.Destroy(_bakeRt);
                _bakeRt = null;
            }
        }

        private void OnDestroy()
        {
            DisposeBakeRig();
            if (_bubbleRootGo != null)
            {
                UnityEngine.Object.Destroy(_bubbleRootGo);
                _bubbleRootGo = null;
            }
        }
    }
}
