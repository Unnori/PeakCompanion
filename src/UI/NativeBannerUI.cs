using System;
using BepInEx.Logging;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PeakCompanion.UI
{
    /// <summary>
    /// 复用《PEAK》原版“毒雾升起 / 岩浆翻涌”（GUIManager.fogRises / lavaRises）风格的叙事横幅：
    /// - 进局后首次 Tick 即静默克隆并预热（SetActive(false)），确保首次触发零卡顿；
    /// - 剥离原版 LocalizedText / TextFogEffect / AudioSource 等雾效脚本，保留原生排版与字形气质；
    /// - 按比例缩小字号（约 62%，22~32pt）以舒适展示精简双语说明，搭配柔和淡入微缩动画。
    /// </summary>
    public sealed class NativeBannerUI
    {
        private readonly ManualLogSource _log;
        private GameObject _cloneRoot;
        private CanvasGroup _canvasGroup;
        private TextMeshProUGUI _label;
        private RectTransform _rootRect;
        private Vector3 _baseScale = Vector3.one;
        private bool _prewarmAttempted;

        private bool _active;
        private float _shownAt;
        private float _holdUntil;
        private float _fadeOutSec = 0.85f;

        public bool IsReady => _cloneRoot != null && _label != null && _canvasGroup != null;
        public bool IsActive => _active;

        public NativeBannerUI(ManualLogSource log)
        {
            _log = log;
        }

        /// <summary>
        /// 当 GUIManager.instance 就绪后尽早静默克隆并预热，避免首次复活弹窗触发 UI 重建卡顿。
        /// </summary>
        public void EnsurePrewarmed()
        {
            if (IsReady) return;
            if (_prewarmAttempted && (GUIManager.instance == null || (GUIManager.instance.fogRises == null && GUIManager.instance.lavaRises == null)))
                return;

            TryBuildFromNativeTemplate();
        }

        public bool Show(string text, float holdSec, Color? tintOverride = null)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            EnsurePrewarmed();
            if (!IsReady) return false;

            _label.text = text.Trim();
            _label.color = tintOverride ?? new Color(1.0f, 0.93f, 0.66f, 1.0f);

            _active = true;
            _shownAt = Time.unscaledTime;
            _holdUntil = _shownAt + Mathf.Clamp(holdSec, 1.8f, 8.0f);
            _fadeOutSec = 0.85f;

            _canvasGroup.alpha = 0f;
            if (!_cloneRoot.activeSelf)
                _cloneRoot.SetActive(true);
            _cloneRoot.transform.SetAsLastSibling();
            return true;
        }

        public void HideImmediately()
        {
            _active = false;
            if (_canvasGroup != null) _canvasGroup.alpha = 0f;
            if (_cloneRoot != null && _cloneRoot.activeSelf)
                _cloneRoot.SetActive(false);
        }

        public void Tick()
        {
            if (!IsReady)
            {
                EnsurePrewarmed();
                return;
            }
            if (!_active) return;

            float now = Time.unscaledTime;
            float alpha;
            float scaleMul = 1.0f;

            float sinceShow = now - _shownAt;
            if (sinceShow < 0.38f)
            {
                float t = Mathf.Clamp01(sinceShow / 0.38f);
                float ease = 1f - (1f - t) * (1f - t);
                alpha = ease;
                scaleMul = Mathf.Lerp(1.05f, 1.0f, ease);
            }
            else if (now <= _holdUntil)
            {
                alpha = 1f;
            }
            else
            {
                float over = now - _holdUntil;
                alpha = Mathf.Clamp01(1f - over / Mathf.Max(0.2f, _fadeOutSec));
                if (alpha <= 0.002f)
                {
                    HideImmediately();
                    return;
                }
            }

            _canvasGroup.alpha = alpha;
            if (_rootRect != null)
                _rootRect.localScale = _baseScale * scaleMul;
        }

        private void TryBuildFromNativeTemplate()
        {
            try
            {
                if (GUIManager.instance == null) return;
                GameObject template = GUIManager.instance.fogRises != null
                    ? GUIManager.instance.fogRises
                    : GUIManager.instance.lavaRises;
                if (template == null) return;

                _prewarmAttempted = true;
                bool origActive = template.activeSelf;
                template.SetActive(false);

                _cloneRoot = UnityEngine.Object.Instantiate(template, template.transform.parent, false);
                _cloneRoot.name = "PeakCompanion_NativeBanner";

                template.SetActive(origActive);

                // 剥离原版毒雾/岩浆本地化覆盖、特殊震动文字特效和音效脚本，只保留视觉外观
                StripNonVisualBehaviours(_cloneRoot);

                // 禁用旧动画器以免自动播放毒雾动画（不额外引入 UnityEngine.AnimationModule 依赖）
                var allBehaviours = _cloneRoot.GetComponentsInChildren<Behaviour>(true);
                for (int i = 0; i < allBehaviours.Length; i++)
                {
                    Behaviour b = allBehaviours[i];
                    if (b == null) continue;
                    string tn = b.GetType().Name;
                    if (tn == "Animator" || tn == "Animation")
                        b.enabled = false;
                }
                var audios = _cloneRoot.GetComponentsInChildren<AudioSource>(true);
                for (int i = 0; i < audios.Length; i++) UnityEngine.Object.Destroy(audios[i]);

                _canvasGroup = _cloneRoot.GetComponent<CanvasGroup>();
                if (_canvasGroup == null)
                    _canvasGroup = _cloneRoot.AddComponent<CanvasGroup>();
                _canvasGroup.interactable = false;
                _canvasGroup.blocksRaycasts = false;
                _canvasGroup.alpha = 0f;

                _rootRect = _cloneRoot.GetComponent<RectTransform>();
                if (_rootRect != null)
                {
                    _baseScale = _rootRect.localScale;
                }

                // 调整背景图色调使其适配暖金伴侣气质（若有装饰底图）
                var imgs = _cloneRoot.GetComponentsInChildren<Image>(true);
                for (int i = 0; i < imgs.Length; i++)
                {
                    imgs[i].raycastTarget = false;
                }

                var tmps = _cloneRoot.GetComponentsInChildren<TextMeshProUGUI>(true);
                if (tmps == null || tmps.Length == 0)
                {
                    Dispose();
                    return;
                }

                // 取主标题 TMP，隐藏多余副文本（若有）
                _label = tmps[0];
                for (int i = 1; i < tmps.Length; i++)
                {
                    tmps[i].gameObject.SetActive(false);
                }

                // 确保支持中文字形（优先保留原版字体的描边气质；缺字时自动切高清 CJK TMP）
                bool nativeHasCjk = false;
                try
                {
                    nativeHasCjk = _label.font != null &&
                        _label.font.HasCharacter('小', true, true) &&
                        _label.font.HasCharacter('光', true, true) &&
                        _label.font.HasCharacter('篝', true, true);
                }
                catch { }

                if (!nativeHasCjk)
                {
                    TMP_FontAsset cjk = WorldBubbleUI.GetSharedCjkTmpFont(_log);
                    if (cjk != null) _label.font = cjk;
                }
                else if (_label.font != null && _label.font.atlasTextures != null)
                {
                    for (int i = 0; i < _label.font.atlasTextures.Length; i++)
                    {
                        if (_label.font.atlasTextures[i] != null)
                            _label.font.atlasTextures[i].ignoreMipmapLimit = true;
                    }
                }

                // 适度缩小字号以完整放下精简说明（原版毒雾标题极大，缩至 ~60% 既保持同款字体韵味又不挡屏）
                float origSize = _label.fontSize > 8f ? _label.fontSize : 46f;
                _label.enableAutoSizing = false;
                _label.fontSize = Mathf.Clamp(origSize * 0.58f, 22f, 32f);
                _label.alignment = TextAlignmentOptions.Center;
                _label.textWrappingMode = TextWrappingModes.Normal;
                _label.overflowMode = TextOverflowModes.Overflow;
                _label.raycastTarget = false;
                _label.text = string.Empty;

                // 放宽文本框宽度防止换行太挤
                RectTransform lblRect = _label.rectTransform;
                if (lblRect != null && lblRect.sizeDelta.x > 0f && lblRect.sizeDelta.x < 860f)
                {
                    lblRect.sizeDelta = new Vector2(860f, Mathf.Max(lblRect.sizeDelta.y, 72f));
                }

                // 静默隐藏待命（已预热）
                _cloneRoot.SetActive(false);
                _log?.LogInfo($"[UI] 已克隆并预热《PEAK》原生风格通知横幅（fontSize={_label.fontSize:F0}, nativeCjk={nativeHasCjk}）。");
            }
            catch (Exception ex)
            {
                _log?.LogDebug($"[UI] 克隆原生通知横幅失败（自动回退内建横幅）: {ex.Message}");
                Dispose();
            }
        }

        private static void StripNonVisualBehaviours(GameObject root)
        {
            var behaviours = root.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < behaviours.Length; i++)
            {
                MonoBehaviour mb = behaviours[i];
                if (mb == null) continue;
                if (mb is Graphic || mb is LayoutGroup || mb is ContentSizeFitter ||
                    mb is BaseMeshEffect || mb is Mask || mb is RectMask2D)
                    continue;

                UnityEngine.Object.Destroy(mb);
            }
        }

        public void Dispose()
        {
            _active = false;
            if (_cloneRoot != null)
            {
                UnityEngine.Object.Destroy(_cloneRoot);
                _cloneRoot = null;
            }
            _canvasGroup = null;
            _label = null;
            _rootRect = null;
        }
    }
}
