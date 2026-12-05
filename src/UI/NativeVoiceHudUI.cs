using System;
using System.Collections.Generic;
using BepInEx.Logging;
using PeakCompanion.Audio;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PeakCompanion.UI
{
    /// <summary>
    /// 贴合《PEAK》原生 HUD 视觉语言的按键通话（Push-to-Talk）实时状态指示器：
    /// - 直接挂载在 GUIManager.instance.hudCanvasGroup 下（自动适配分辨率缩放，自动随过场动画/望远镜/截图隐藏）；
    /// - 复用游戏原生字体（ASCII 优先 GUIManager.interactNameText.font，中文自动切换锐利描边 CJK TMP）；
    /// - 程序化 2× 超采样 SDF 绘制《PEAK》童子军粗墨线圆角胶囊、按键帽 [Mouse5]、麦克风/勾选/提示图标与 5 段实时声波电平条；
    /// - 全流程零猜想诚实反馈：按住聆听（实时电平 + 边说边识别预览）→ 松手识别中 → 识别结果与历史条数确认 → 异常/静音/未连桌宠直出。
    /// </summary>
    public sealed class NativeVoiceHudUI : IDisposable
    {
        private enum HudPhase
        {
            Hidden = 0,
            Listening = 1,
            Transcribing = 2,
            Sent = 3,
            Empty = 4,
            Cancel = 5,
            Error = 6
        }

        private const int MeterBarCount = 5;
        private static readonly float[] BarShapeWeights = { 0.56f, 0.86f, 1.00f, 0.84f, 0.54f };
        private static readonly float[] BarPhaseOffsets = { 0.0f, 1.15f, 2.35f, 3.55f, 4.75f };

        // 《PEAK》原生 HUD 配色语言（暖深褐墨框 + 奶白粗字 + 体力松林青绿 + 徽章暖金 + 珊瑚警示红）
        private static readonly Color PillBgListening = new Color(0.13f, 0.11f, 0.09f, 0.84f);
        private static readonly Color PillBgCaption = new Color(0.12f, 0.10f, 0.08f, 0.80f);
        private static readonly Color KeycapBg = new Color(0.96f, 0.92f, 0.84f, 1.00f);
        private static readonly Color KeycapInk = new Color(0.14f, 0.11f, 0.09f, 1.00f);
        private static readonly Color TextCream = new Color(1.00f, 0.97f, 0.91f, 1.00f);
        private static readonly Color TextMuted = new Color(0.84f, 0.79f, 0.70f, 0.92f);
        private static readonly Color AccentLime = new Color(0.55f, 0.91f, 0.36f, 1.00f);
        private static readonly Color AccentGold = new Color(0.96f, 0.77f, 0.30f, 1.00f);
        private static readonly Color AccentMint = new Color(0.49f, 0.89f, 0.50f, 1.00f);
        private static readonly Color AccentAmber = new Color(0.95f, 0.70f, 0.29f, 1.00f);
        private static readonly Color AccentCoral = new Color(0.91f, 0.42f, 0.35f, 1.00f);
        private static readonly Color BarTrackColor = new Color(1.00f, 0.96f, 0.88f, 0.18f);

        private readonly ManualLogSource _log;
        private readonly List<UnityEngine.Object> _ownedAssets = new List<UnityEngine.Object>();

        private Transform _mountedParent;
        private GameObject _fallbackCanvasGo;
        private GameObject _rootGo;
        private RectTransform _rootRect;
        private CanvasGroup _rootGroup;

        // 上方实时字幕预览条（边说边识别 / 识别完成回显）
        private GameObject _captionGo;
        private RectTransform _captionRect;
        private CanvasGroup _captionGroup;
        private TextMeshProUGUI _captionTmp;

        // 主原生风胶囊
        private RectTransform _pillRect;
        private Image _pillBgImage;
        private GameObject _keycapGo;
        private TextMeshProUGUI _keycapTmp;
        private Image _iconImage;
        private RectTransform _iconRect;
        private GameObject _meterGo;
        private readonly RectTransform[] _barFillRects = new RectTransform[MeterBarCount];
        private readonly Image[] _barFillImages = new Image[MeterBarCount];
        private readonly float[] _barSmoothed = new float[MeterBarCount];
        private TextMeshProUGUI _statusTmp;
        private GameObject _timerGo;
        private TextMeshProUGUI _timerTmp;
        private TextMeshProUGUI _subHintTmp;

        // 程序化 2× 超采样 SDF 原生风图标
        private Sprite _pillSprite;
        private Sprite _captionSprite;
        private Sprite _keycapSprite;
        private Sprite _barSprite;
        private Sprite _micSprite;
        private Sprite _checkSprite;
        private Sprite _alertSprite;
        private Sprite _cancelSprite;

        private HudPhase _phase = HudPhase.Hidden;
        private string _activeSessionId = string.Empty;
        private string _keyLabel = "Mouse5";
        private string _partialOrFinalText = string.Empty;
        private string _detailText = string.Empty;
        private int _historyCount;

        private float _phaseChangedAt;
        private float _holdUntil;
        private float _fadeDuration = 0.35f;
        private float _currentAlpha;
        private float _popAnimT = 1f;
        private float _smoothedLevel;

        private string _lastStatusStr = string.Empty;
        private string _lastTimerStr = string.Empty;
        private string _lastSubHintStr = string.Empty;
        private string _lastCaptionStr = string.Empty;
        private string _lastKeycapStr = string.Empty;

        public bool IsVisible => _phase != HudPhase.Hidden || _currentAlpha > 0.01f;

        public NativeVoiceHudUI(ManualLogSource log)
        {
            _log = log;
        }

        public void EnsurePrewarmed()
        {
            if (_rootGo != null && _mountedParent != null) return;
            TryBuildUi();
        }

        public void OnLocalPttCue(PttLocalCue cue)
        {
            EnsurePrewarmed();
            if (_rootGo == null) return;

            float now = Time.unscaledTime;
            if (!string.IsNullOrEmpty(cue.KeyLabel))
            {
                _keyLabel = cue.KeyLabel;
            }

            switch (cue.Kind)
            {
                case PttLocalCueKind.Start:
                    _activeSessionId = cue.SessionId;
                    _partialOrFinalText = string.Empty;
                    _detailText = string.Empty;
                    _historyCount = 0;
                    _smoothedLevel = 0f;
                    SetPhase(HudPhase.Listening, now, holdSec: 999f, pop: true);
                    break;

                case PttLocalCueKind.EndDispatched:
                    if (!string.IsNullOrEmpty(_activeSessionId) && !string.IsNullOrEmpty(cue.SessionId) && _activeSessionId != cue.SessionId)
                        return;
                    if (cue.WorldSupportsSession)
                    {
                        // 等待桌宠 STT 回传识别文本（最多 8 秒兜底防挂死）
                        SetPhase(HudPhase.Transcribing, now, holdSec: 8.0f, pop: false);
                    }
                    else
                    {
                        // 兼容尚未重启的旧版桌宠 World：单段直传完成后给出清晰送达反馈
                        _detailText = Loc.F("已发送语音给 {0}", "Voice sent to {0}", Loc.Name);
                        SetPhase(HudPhase.Sent, now, holdSec: 1.85f, pop: true);
                    }
                    break;

                case PttLocalCueKind.EndQuickTap:
                    if (cue.WorldSupportsSession)
                    {
                        SetPhase(HudPhase.Transcribing, now, holdSec: 4.0f, pop: false);
                    }
                    else
                    {
                        _detailText = Loc.T("已请求推送近期语音缓存", "Requested buffered voice push");
                        SetPhase(HudPhase.Sent, now, holdSec: 1.55f, pop: true);
                    }
                    break;

                case PttLocalCueKind.EndEmpty:
                    if (cue.WorldSupportsSession)
                    {
                        // 等桌宠端统一回执（或短兜底）
                        _detailText = Loc.T("未检测到有效语音", "No speech detected");
                        SetPhase(HudPhase.Empty, now, holdSec: 1.55f, pop: false);
                    }
                    else
                    {
                        _detailText = Loc.T("未检测到有效语音", "No speech detected");
                        SetPhase(HudPhase.Empty, now, holdSec: 1.55f, pop: false);
                    }
                    break;

                case PttLocalCueKind.Cancel:
                    _activeSessionId = string.Empty;
                    _partialOrFinalText = string.Empty;
                    _detailText = Loc.T("已取消本次通话", "Cancelled");
                    SetPhase(HudPhase.Cancel, now, holdSec: 0.85f, pop: false);
                    break;

                case PttLocalCueKind.BridgeOffline:
                    _activeSessionId = string.Empty;
                    _partialOrFinalText = string.Empty;
                    _detailText = Loc.T("桥接未连接（无法按键通话）", "Bridge disconnected");
                    SetPhase(HudPhase.Error, now, holdSec: 1.9f, pop: true);
                    break;

                case PttLocalCueKind.NoMicrophone:
                    _activeSessionId = string.Empty;
                    _partialOrFinalText = string.Empty;
                    _detailText = Loc.T("未检测到可用麦克风", "No microphone found");
                    SetPhase(HudPhase.Error, now, holdSec: 2.2f, pop: true);
                    break;
            }
        }

        /// <summary>
        /// 接收桌宠端经本地桥接发回的真实 STT 状态（listening 预览 / transcribing / sent / empty / error）。
        /// 优先按结构化 code 本地化，并对旧版 World 发来的中文回执做兜底英文映射，杜绝英文界面出现中文残留。
        /// </summary>
        public void ApplyRemoteFeedback(
            string sessionId,
            string phase,
            string text,
            string detail,
            int historyCount,
            string code = null,
            float? audioDurationSec = null)
        {
            EnsurePrewarmed();
            if (_rootGo == null) return;

            string norm = (phase ?? string.Empty).Trim().ToLowerInvariant();
            // 若玩家已经开始了新一轮按键通话，忽略上一轮迟到的旧回执
            if (!string.IsNullOrEmpty(_activeSessionId) &&
                !string.IsNullOrEmpty(sessionId) &&
                _activeSessionId != sessionId &&
                _phase == HudPhase.Listening)
            {
                return;
            }

            float now = Time.unscaledTime;
            string cleanText = LocalizeRemoteText(SanitizePreview(text), code, audioDurationSec);
            string cleanDetail = LocalizeRemoteDetail(SanitizePreview(detail, maxChars: 44), norm, historyCount, code, audioDurationSec);

            switch (norm)
            {
                case "listening":
                case "partial":
                    if (!string.IsNullOrEmpty(cleanText))
                    {
                        _partialOrFinalText = cleanText;
                    }
                    break;

                case "transcribing":
                    if (!string.IsNullOrEmpty(cleanText))
                    {
                        _partialOrFinalText = cleanText;
                    }
                    if (_phase != HudPhase.Listening)
                    {
                        SetPhase(HudPhase.Transcribing, now, holdSec: 8.5f, pop: false);
                    }
                    break;

                case "sent":
                case "recognized":
                    if (!string.IsNullOrEmpty(cleanText))
                    {
                        _partialOrFinalText = cleanText;
                    }
                    _detailText = cleanDetail;
                    _historyCount = Math.Max(0, historyCount);
                    if (_activeSessionId == sessionId) _activeSessionId = string.Empty;
                    float hold = string.IsNullOrEmpty(_partialOrFinalText) ? 1.85f : Mathf.Clamp(2.0f + _partialOrFinalText.Length * 0.045f, 2.2f, 3.6f);
                    SetPhase(HudPhase.Sent, now, holdSec: hold, pop: true);
                    break;

                case "empty":
                    if (_activeSessionId == sessionId) _activeSessionId = string.Empty;
                    _partialOrFinalText = string.Empty;
                    _detailText = string.IsNullOrEmpty(cleanDetail) ? Loc.T("未识别到有效语音", "No speech recognized") : cleanDetail;
                    SetPhase(HudPhase.Empty, now, holdSec: 1.75f, pop: false);
                    break;

                case "error":
                    if (_activeSessionId == sessionId) _activeSessionId = string.Empty;
                    _partialOrFinalText = string.Empty;
                    _detailText = string.IsNullOrEmpty(cleanDetail) ? Loc.T("语音识别失败", "STT failed") : cleanDetail;
                    SetPhase(HudPhase.Error, now, holdSec: 2.6f, pop: true);
                    break;
            }
        }

        private static bool ContainsCjk(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '\u4E00' && c <= '\u9FFF') return true;
            }
            return false;
        }

        private static string LocalizeRemoteText(string raw, string code, float? audioDurationSec)
        {
            string normCode = (code ?? string.Empty).Trim().ToLowerInvariant();
            if (normCode == "audio_sent")
            {
                if (audioDurationSec.HasValue && audioDurationSec.Value > 0.01f)
                {
                    return Loc.F("已发送录音 ({0:0.0}s)", "Audio sent ({0:0.0}s)", audioDurationSec.Value);
                }
                return Loc.T("已发送录音", "Audio sent");
            }

            if (string.IsNullOrEmpty(raw) || Loc.IsChinese) return raw;

            if (raw.StartsWith("已发送录音", StringComparison.Ordinal))
            {
                int open = raw.IndexOf('(');
                int close = raw.IndexOf(')');
                if (open >= 0 && close > open)
                {
                    return "Audio sent " + raw.Substring(open, close - open + 1);
                }
                return "Audio sent";
            }
            return raw;
        }

        private static string LocalizeRemoteDetail(string raw, string phase, int historyCount, string code, float? audioDurationSec)
        {
            string normCode = (code ?? string.Empty).Trim().ToLowerInvariant();
            switch (normCode)
            {
                case "stt_not_configured":
                    return Loc.T("未配置 STT 转写服务", "STT service not configured");
                case "no_buffered_voice":
                    return Loc.T("近期暂无缓存语音", "No recent buffered voice");
                case "no_speech":
                    return Loc.T("未识别到有效语音", "No speech recognized");
                case "history_pushed":
                    return historyCount > 0
                        ? Loc.F("已推送 {0} 条近期语音历史", "Sent {0} buffered voice lines", historyCount)
                        : Loc.T("已推送近期语音历史", "Sent buffered voice history");
                case "audio_sent":
                    return audioDurationSec.HasValue && audioDurationSec.Value > 0.01f
                        ? Loc.F("已发送录音 ({0:0.0}s)", "Audio sent ({0:0.0}s)", audioDurationSec.Value)
                        : Loc.T("已发送录音", "Audio sent");
            }

            if (string.IsNullOrEmpty(raw) || Loc.IsChinese) return raw;

            if (raw.Contains("近期暂无缓存语音")) return "No recent buffered voice";
            if (raw.Contains("未配置") && raw.IndexOf("STT", StringComparison.OrdinalIgnoreCase) >= 0) return "STT service not configured";
            if (raw.Contains("未识别到有效语音")) return "No speech recognized";
            if (raw.Contains("已推送") && raw.Contains("语音历史"))
            {
                return historyCount > 0 ? $"Sent {historyCount} buffered voice lines" : "Sent buffered voice history";
            }
            if (raw.Contains("模型") || raw.Contains("本地") && raw.Contains("就绪")) return "Local ASR model not ready";
            if (raw.Contains("超时")) return "Voice recognition timed out";
            if (raw.Contains("未配置")) return "Voice service not configured";
            if (ContainsCjk(raw))
            {
                if (phase == "empty") return "No speech recognized";
                if (phase == "sent" || phase == "recognized") return "Voice sent";
                return "Voice recognition failed";
            }
            return raw;
        }

        public void HideImmediately()
        {
            _phase = HudPhase.Hidden;
            _activeSessionId = string.Empty;
            _partialOrFinalText = string.Empty;
            _detailText = string.Empty;
            _currentAlpha = 0f;
            if (_rootGroup != null) _rootGroup.alpha = 0f;
            if (_rootGo != null && _rootGo.activeSelf) _rootGo.SetActive(false);
        }

        public void Tick(GameVoiceCapture voiceCapture)
        {
            // 检测场景切换导致原 GUIManager 销毁后的自动重建
            if (_rootGo == null || _mountedParent == null)
            {
                if (GUIManager.instance != null)
                {
                    TryBuildUi();
                }
                if (_rootGo == null) return;
            }
            else if (_fallbackCanvasGo != null && GUIManager.instance != null && GUIManager.instance.hudCanvas != null)
            {
                // 从主菜单进入局内场景后，自动迁移挂载到原生 hudCanvasGroup 下
                ReattachToNativeHud();
            }

            float now = Time.unscaledTime;
            float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0.001f, 0.05f);

            // 若当前处于 Listening 但按键已经释放（兜底保护防状态卡死）
            if (_phase == HudPhase.Listening && (voiceCapture == null || !voiceCapture.IsPushToWakeHeld))
            {
                if (now - _phaseChangedAt > 0.25f)
                {
                    SetPhase(HudPhase.Hidden, now, 0f, false);
                }
            }

            // 计算目标透明度
            float targetAlpha;
            if (_phase == HudPhase.Hidden)
            {
                targetAlpha = 0f;
            }
            else if (_phase == HudPhase.Listening)
            {
                targetAlpha = 1f;
            }
            else if (now <= _holdUntil)
            {
                targetAlpha = 1f;
            }
            else
            {
                float over = now - _holdUntil;
                targetAlpha = Mathf.Clamp01(1f - over / Mathf.Max(0.15f, _fadeDuration));
                if (targetAlpha <= 0.004f)
                {
                    _phase = HudPhase.Hidden;
                    _partialOrFinalText = string.Empty;
                    _detailText = string.Empty;
                    targetAlpha = 0f;
                }
            }

            float alphaSpeed = targetAlpha > _currentAlpha ? 14f : 10f;
            _currentAlpha = Mathf.MoveTowards(_currentAlpha, targetAlpha, dt * alphaSpeed);

            bool shouldActive = _currentAlpha > 0.004f || _phase != HudPhase.Hidden;
            if (_rootGo.activeSelf != shouldActive)
            {
                _rootGo.SetActive(shouldActive);
            }
            if (!shouldActive) return;

            _rootGroup.alpha = _currentAlpha;

            // 弹性入场缩放动画（贴合 PEAK 原生轻快回弹手感）
            if (_popAnimT < 1f)
            {
                _popAnimT = Mathf.Min(1f, _popAnimT + dt * 7.2f);
            }
            float springScale = EvaluateSpringScale(_popAnimT);
            float slideOffsetY = (1f - _currentAlpha) * -10f;
            _rootRect.anchoredPosition = new Vector2(0f, slideOffsetY);
            _rootRect.localScale = Vector3.one * springScale;

            UpdateVisualsForCurrentPhase(voiceCapture, now, dt);
        }

        private void UpdateVisualsForCurrentPhase(GameVoiceCapture voiceCapture, float now, float dt)
        {
            float rawLevel = voiceCapture != null && _phase == HudPhase.Listening ? voiceCapture.CurrentPttLevel : 0f;
            float smoothSpeed = rawLevel > _smoothedLevel ? 22f : 11f;
            _smoothedLevel = Mathf.Lerp(_smoothedLevel, rawLevel, Mathf.Clamp01(dt * smoothSpeed));

            bool showKeycap = _phase == HudPhase.Listening || _phase == HudPhase.Error;
            if (_keycapGo != null && _keycapGo.activeSelf != showKeycap)
            {
                _keycapGo.SetActive(showKeycap);
            }
            if (showKeycap && _keycapTmp != null)
            {
                string keyStr = FormatShortKeycap(_keyLabel);
                if (keyStr != _lastKeycapStr)
                {
                    _lastKeycapStr = keyStr;
                    _keycapTmp.text = keyStr;
                }
            }

            bool showMeter = _phase == HudPhase.Listening || _phase == HudPhase.Transcribing;
            if (_meterGo != null && _meterGo.activeSelf != showMeter)
            {
                _meterGo.SetActive(showMeter);
            }

            string statusStr;
            string timerStr = string.Empty;
            string subHintStr = string.Empty;
            Color iconColor;

            switch (_phase)
            {
                case HudPhase.Listening:
                {
                    float holdSec = voiceCapture != null ? voiceCapture.PttHoldDurationSec : Mathf.Max(0f, now - _phaseChangedAt);
                    bool heardAudio = voiceCapture != null && voiceCapture.HasHeardPttAudio;
                    bool noAudioYet = !heardAudio && holdSec >= 1.35f;

                    iconColor = noAudioYet
                        ? AccentAmber
                        : Color.Lerp(AccentGold, AccentLime, Mathf.Clamp01(_smoothedLevel * 1.45f));
                    SetIconSprite(_micSprite, iconColor);

                    if (_iconRect != null)
                    {
                        float pulse = 1.0f + _smoothedLevel * 0.14f + Mathf.Sin(now * 5.2f) * 0.02f;
                        _iconRect.localScale = Vector3.one * pulse;
                    }

                    // 5 段实时声波柱（按真实麦克风音量起舞）
                    for (int i = 0; i < MeterBarCount; i++)
                    {
                        float wave = 0.72f + 0.28f * Mathf.Sin(now * 10.5f + BarPhaseOffsets[i]);
                        float idleBreath = 0.14f + 0.06f * Mathf.Sin(now * 3.8f + i * 0.9f);
                        float targetH = Mathf.Clamp01(idleBreath + _smoothedLevel * BarShapeWeights[i] * wave * 1.15f);
                        _barSmoothed[i] = Mathf.Lerp(_barSmoothed[i], targetH, Mathf.Clamp01(dt * 20f));
                        ApplyBarVisual(i, _barSmoothed[i], iconColor);
                    }

                    int tenths = Mathf.FloorToInt(holdSec * 10f);
                    timerStr = $"{tenths / 10}.{tenths % 10}s";
                    statusStr = Loc.F("聆听中 · {0}", "Listening - {0}", Loc.Name);
                    if (noAudioYet)
                    {
                        subHintStr = Loc.T("未检测到声音 · 请检查麦克风", "No audio detected - check mic");
                    }
                    else if (holdSec >= 0.30f)
                    {
                        subHintStr = Loc.T("松开发送 · Esc 取消", "Release to send - Esc cancel");
                    }
                    break;
                }

                case HudPhase.Transcribing:
                {
                    iconColor = AccentGold;
                    SetIconSprite(_micSprite, iconColor);
                    if (_iconRect != null) _iconRect.localScale = Vector3.one;

                    // 顺滑跑马波浪动画（识别中）
                    for (int i = 0; i < MeterBarCount; i++)
                    {
                        float p = (Mathf.Sin(now * 7.5f - i * 0.78f) + 1f) * 0.5f;
                        float h = 0.18f + p * 0.56f;
                        _barSmoothed[i] = Mathf.Lerp(_barSmoothed[i], h, Mathf.Clamp01(dt * 14f));
                        ApplyBarVisual(i, _barSmoothed[i], AccentGold);
                    }

                    int dots = ((int)(now * 3.2f) % 3) + 1;
                    string dotStr = dots == 1 ? "." : (dots == 2 ? ".." : "...");
                    statusStr = Loc.F("识别中{0}", "Recognizing{0}", dotStr);
                    break;
                }

                case HudPhase.Sent:
                {
                    iconColor = AccentMint;
                    SetIconSprite(_checkSprite, iconColor);
                    if (_iconRect != null) _iconRect.localScale = Vector3.one;

                    if (_historyCount > 0)
                    {
                        statusStr = Loc.F("已传给 {0} · 附 {1} 条历史", "Sent to {0} (+{1} history)", Loc.Name, _historyCount);
                    }
                    else if (!string.IsNullOrEmpty(_detailText) && string.IsNullOrEmpty(_partialOrFinalText))
                    {
                        statusStr = _detailText;
                    }
                    else
                    {
                        statusStr = Loc.F("已传给 {0}", "Sent to {0}", Loc.Name);
                    }
                    break;
                }

                case HudPhase.Cancel:
                {
                    iconColor = TextMuted;
                    SetIconSprite(_cancelSprite, iconColor);
                    if (_iconRect != null) _iconRect.localScale = Vector3.one;
                    statusStr = string.IsNullOrEmpty(_detailText) ? Loc.T("已取消", "Cancelled") : _detailText;
                    break;
                }

                case HudPhase.Empty:
                {
                    iconColor = AccentAmber;
                    SetIconSprite(_alertSprite, iconColor);
                    if (_iconRect != null) _iconRect.localScale = Vector3.one;
                    statusStr = string.IsNullOrEmpty(_detailText) ? Loc.T("未识别到有效语音", "No speech recognized") : _detailText;
                    break;
                }

                default: // Error
                {
                    iconColor = AccentCoral;
                    SetIconSprite(_alertSprite, iconColor);
                    if (_iconRect != null) _iconRect.localScale = Vector3.one;
                    statusStr = string.IsNullOrEmpty(_detailText) ? Loc.T("语音识别失败", "Voice error") : _detailText;
                    break;
                }
            }

            if (_statusTmp != null && statusStr != _lastStatusStr)
            {
                _lastStatusStr = statusStr;
                _statusTmp.text = statusStr;
            }

            if (_timerGo != null && _timerTmp != null)
            {
                bool showTimer = !string.IsNullOrEmpty(timerStr);
                if (_timerGo.activeSelf != showTimer)
                {
                    _timerGo.SetActive(showTimer);
                }
                if (showTimer && timerStr != _lastTimerStr)
                {
                    _lastTimerStr = timerStr;
                    _timerTmp.text = timerStr;
                }
            }

            if (_subHintTmp != null)
            {
                bool showSub = !string.IsNullOrEmpty(subHintStr);
                if (_subHintTmp.gameObject.activeSelf != showSub)
                {
                    _subHintTmp.gameObject.SetActive(showSub);
                }
                if (showSub && subHintStr != _lastSubHintStr)
                {
                    _lastSubHintStr = subHintStr;
                    _subHintTmp.text = subHintStr;
                    _subHintTmp.color = subHintStr.Contains("未检测到") || subHintStr.Contains("No audio")
                        ? AccentAmber
                        : TextMuted;
                }
            }

            // 上方实时字幕预览条（边说边识别预览 / 识别完成回显）
            bool showCaption = !string.IsNullOrEmpty(_partialOrFinalText) &&
                               (_phase == HudPhase.Listening || _phase == HudPhase.Transcribing || _phase == HudPhase.Sent);
            if (_captionGo != null)
            {
                bool justActivated = false;
                if (_captionGo.activeSelf != showCaption)
                {
                    _captionGo.SetActive(showCaption);
                    justActivated = showCaption;
                }
                if (showCaption && _captionTmp != null)
                {
                    string formatted = _phase == HudPhase.Sent
                        ? (Loc.IsChinese ? $"「{_partialOrFinalText}」" : $"\"{_partialOrFinalText}\"")
                        : (Loc.IsChinese ? $"“{_partialOrFinalText}…”" : $"\"{_partialOrFinalText}...\"");
                    bool textChanged = formatted != _lastCaptionStr;
                    if (textChanged)
                    {
                        _lastCaptionStr = formatted;
                        _captionTmp.text = formatted;
                    }
                    _captionTmp.color = _phase == HudPhase.Sent ? TextCream : new Color(0.97f, 0.94f, 0.85f, 0.94f);
                    if (justActivated || textChanged)
                    {
                        // 强制重建 TMP 主网格与 CJK Fallback SubMeshUI，并同步刷新圆角胶囊布局
                        _captionTmp.ForceMeshUpdate(true, true);
                        if (_captionRect != null)
                        {
                            LayoutRebuilder.ForceRebuildLayoutImmediate(_captionRect);
                        }
                    }
                    if (_captionGroup != null)
                    {
                        _captionGroup.alpha = Mathf.MoveTowards(_captionGroup.alpha, 1f, dt * 10f);
                    }
                }
                else if (_captionGroup != null)
                {
                    _captionGroup.alpha = 0f;
                }
            }
        }

        private void ApplyBarVisual(int idx, float normalized01, Color color)
        {
            RectTransform rt = _barFillRects[idx];
            Image img = _barFillImages[idx];
            if (rt == null || img == null) return;
            float maxH = 22f;
            float h = Mathf.Lerp(5f, maxH, Mathf.Clamp01(normalized01));
            Vector2 sz = rt.sizeDelta;
            if (Mathf.Abs(sz.y - h) > 0.15f)
            {
                rt.sizeDelta = new Vector2(sz.x, h);
            }
            img.color = color;
        }

        private void SetIconSprite(Sprite sp, Color tint)
        {
            if (_iconImage == null) return;
            if (_iconImage.sprite != sp) _iconImage.sprite = sp;
            _iconImage.color = tint;
        }

        private void SetPhase(HudPhase next, float now, float holdSec, bool pop)
        {
            _phase = next;
            _phaseChangedAt = now;
            _holdUntil = now + holdSec;
            _fadeDuration = next == HudPhase.Cancel ? 0.22f : 0.36f;
            if (pop)
            {
                _popAnimT = 0f;
            }
            if (next != HudPhase.Hidden && _rootGo != null && !_rootGo.activeSelf)
            {
                _rootGo.SetActive(true);
            }
        }

        private static float EvaluateSpringScale(float t)
        {
            if (t >= 1f) return 1f;
            // 轻微过冲回弹（0.86 -> 1.035 -> 1.0）
            float inv = 1f - t;
            return 1f - inv * inv * (0.14f - 0.18f * Mathf.Sin(t * Mathf.PI));
        }

        private static string FormatShortKeycap(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "PTT";
            string s = raw.Trim();
            if (s.Equals("Mouse4", StringComparison.OrdinalIgnoreCase)) return "M4";
            if (s.Equals("Mouse5", StringComparison.OrdinalIgnoreCase)) return "M5";
            if (s.Equals("MiddleMouse", StringComparison.OrdinalIgnoreCase)) return "M3";
            if (s.Length > 7) return s.Substring(0, 7);
            return s.ToUpperInvariant();
        }

        private static string SanitizePreview(string raw, int maxChars = 42)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            if (s.Length > maxChars)
            {
                s = s.Substring(0, maxChars - 1) + "…";
            }
            return s;
        }

        private void ReattachToNativeHud()
        {
            if (_rootGo == null || GUIManager.instance == null) return;
            Transform targetParent = ResolveNativeHudParent();
            if (targetParent == null) return;

            _rootGo.transform.SetParent(targetParent, false);
            _mountedParent = targetParent;
            if (_fallbackCanvasGo != null)
            {
                UnityEngine.Object.Destroy(_fallbackCanvasGo);
                _fallbackCanvasGo = null;
            }
            ApplyNativeFontIfReady();
        }

        private static Transform ResolveNativeHudParent()
        {
            try
            {
                GUIManager gui = GUIManager.instance;
                if (gui == null) return null;
                if (gui.hudCanvasGroup != null) return gui.hudCanvasGroup.transform;
                if (gui.hudCanvas != null) return gui.hudCanvas.transform;
            }
            catch { }
            return null;
        }

        private void TryBuildUi()
        {
            try
            {
                DisposeUiObjectsOnly();
                EnsureProceduralSprites();

                Transform parent = ResolveNativeHudParent();
                if (parent == null)
                {
                    // 主菜单或 GUIManager 尚未就绪时使用轻量自建 Overlay Canvas，进局后自动无缝迁移至原生 hudCanvas
                    _fallbackCanvasGo = new GameObject("PeakCompanion_VoiceHudFallbackCanvas");
                    UnityEngine.Object.DontDestroyOnLoad(_fallbackCanvasGo);
                    Canvas cv = _fallbackCanvasGo.AddComponent<Canvas>();
                    cv.renderMode = RenderMode.ScreenSpaceOverlay;
                    cv.sortingOrder = 160;
                    CanvasScaler scaler = _fallbackCanvasGo.AddComponent<CanvasScaler>();
                    scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                    scaler.referenceResolution = new Vector2(1920f, 1080f);
                    scaler.matchWidthOrHeight = 0.5f;
                    parent = _fallbackCanvasGo.transform;
                }
                _mountedParent = parent;

                TMP_FontAsset uiFont = ResolveBestHudFont();
                TMP_FontAsset keyFont = ResolveNativeAsciiFont() ?? uiFont;

                // 根节点：定位于底部居中偏上（完美避开左下体力条、右下物品栏与中心准星/蓄力条）
                _rootGo = new GameObject("PeakCompanion_NativeVoiceHud", typeof(RectTransform), typeof(CanvasGroup));
                _rootGo.transform.SetParent(parent, false);
                _rootRect = _rootGo.GetComponent<RectTransform>();
                _rootRect.anchorMin = new Vector2(0.5f, 0.115f);
                _rootRect.anchorMax = new Vector2(0.5f, 0.115f);
                _rootRect.pivot = new Vector2(0.5f, 0.0f);
                _rootRect.anchoredPosition = Vector2.zero;
                _rootRect.sizeDelta = new Vector2(600f, 110f);

                _rootGroup = _rootGo.GetComponent<CanvasGroup>();
                _rootGroup.interactable = false;
                _rootGroup.blocksRaycasts = false;
                _rootGroup.alpha = 0f;

                VerticalLayoutGroup rootLayout = _rootGo.AddComponent<VerticalLayoutGroup>();
                rootLayout.childAlignment = TextAnchor.LowerCenter;
                rootLayout.spacing = 6f;
                rootLayout.childControlWidth = false;
                rootLayout.childControlHeight = true;
                rootLayout.childForceExpandWidth = false;
                rootLayout.childForceExpandHeight = false;

                // 1) 上方实时识别字幕条（平时隐藏，识别出文字或回显时顺滑浮现）
                _captionGo = new GameObject("VoiceCaptionRibbon", typeof(RectTransform), typeof(CanvasGroup), typeof(Image), typeof(HorizontalLayoutGroup), typeof(ContentSizeFitter));
                _captionGo.transform.SetParent(_rootGo.transform, false);
                _captionRect = _captionGo.GetComponent<RectTransform>();
                _captionGroup = _captionGo.GetComponent<CanvasGroup>();
                _captionGroup.alpha = 0f;
                _captionGroup.blocksRaycasts = false;
                Image capBg = _captionGo.GetComponent<Image>();
                capBg.sprite = _captionSprite;
                capBg.type = Image.Type.Sliced;
                capBg.color = PillBgCaption;
                capBg.raycastTarget = false;

                HorizontalLayoutGroup capLayout = _captionGo.GetComponent<HorizontalLayoutGroup>();
                capLayout.padding = new RectOffset(16, 16, 7, 7);
                capLayout.childAlignment = TextAnchor.MiddleCenter;
                capLayout.childControlWidth = true;
                capLayout.childControlHeight = true;
                capLayout.childForceExpandWidth = false;
                capLayout.childForceExpandHeight = false;

                ContentSizeFitter capFitter = _captionGo.GetComponent<ContentSizeFitter>();
                capFitter.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
                capFitter.verticalFit = ContentSizeFitter.FitMode.Unconstrained;

                GameObject capTextGo = new GameObject("CaptionText", typeof(RectTransform), typeof(TextMeshProUGUI), typeof(LayoutElement));
                capTextGo.transform.SetParent(_captionGo.transform, false);
                _captionTmp = capTextGo.GetComponent<TextMeshProUGUI>();
                ConfigureNativeTmp(_captionTmp, uiFont, 19f, TextCream, FontStyles.Bold);
                _captionTmp.alignment = TextAlignmentOptions.Center;
                _captionTmp.textWrappingMode = TextWrappingModes.NoWrap;
                // 严禁使用 Ellipsis 叠加固定窄高（PEAK 原生字体加粗行高 > 26px 会直接把整行字垂向裁空只剩黑框）；
                // 超长截断统一由 SanitizePreview(..., maxChars) 在赋值前完成
                _captionTmp.overflowMode = TextOverflowModes.Overflow;
                LayoutElement capLe = capTextGo.GetComponent<LayoutElement>();
                capLe.minHeight = 28f;
                capLe.flexibleWidth = 0f;
                _captionGo.SetActive(false);

                // 2) 中间主胶囊（原生童子军粗墨线徽章风）
                GameObject pillGo = new GameObject("VoiceMainPill", typeof(RectTransform), typeof(Image), typeof(HorizontalLayoutGroup), typeof(ContentSizeFitter));
                pillGo.transform.SetParent(_rootGo.transform, false);
                _pillRect = pillGo.GetComponent<RectTransform>();
                _pillBgImage = pillGo.GetComponent<Image>();
                _pillBgImage.sprite = _pillSprite;
                _pillBgImage.type = Image.Type.Sliced;
                _pillBgImage.color = PillBgListening;
                _pillBgImage.raycastTarget = false;

                HorizontalLayoutGroup pillLayout = pillGo.GetComponent<HorizontalLayoutGroup>();
                pillLayout.padding = new RectOffset(14, 18, 8, 8);
                pillLayout.spacing = 10f;
                pillLayout.childAlignment = TextAnchor.MiddleCenter;
                pillLayout.childControlWidth = true;
                pillLayout.childControlHeight = true;
                pillLayout.childForceExpandWidth = false;
                pillLayout.childForceExpandHeight = false;

                ContentSizeFitter pillFitter = pillGo.GetComponent<ContentSizeFitter>();
                pillFitter.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
                pillFitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

                // 2a) 原生风按键帽 [M5]
                _keycapGo = new GameObject("KeycapBadge", typeof(RectTransform), typeof(Image), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
                _keycapGo.transform.SetParent(pillGo.transform, false);
                Image keyBg = _keycapGo.GetComponent<Image>();
                keyBg.sprite = _keycapSprite;
                keyBg.type = Image.Type.Sliced;
                keyBg.color = KeycapBg;
                keyBg.raycastTarget = false;

                HorizontalLayoutGroup keyLayout = _keycapGo.GetComponent<HorizontalLayoutGroup>();
                keyLayout.padding = new RectOffset(7, 7, 2, 2);
                keyLayout.childAlignment = TextAnchor.MiddleCenter;
                keyLayout.childControlWidth = true;
                keyLayout.childControlHeight = true;

                LayoutElement keyLe = _keycapGo.GetComponent<LayoutElement>();
                keyLe.minWidth = 28f;
                keyLe.minHeight = 24f;
                keyLe.preferredHeight = 24f;

                GameObject keyTextGo = new GameObject("KeycapText", typeof(RectTransform), typeof(TextMeshProUGUI));
                keyTextGo.transform.SetParent(_keycapGo.transform, false);
                _keycapTmp = keyTextGo.GetComponent<TextMeshProUGUI>();
                ConfigureNativeTmp(_keycapTmp, keyFont, 15f, KeycapInk, FontStyles.Bold, withOutline: false);
                _keycapTmp.alignment = TextAlignmentOptions.Center;
                _keycapTmp.textWrappingMode = TextWrappingModes.NoWrap;
                _keycapTmp.text = FormatShortKeycap(_keyLabel);

                // 2b) 粗墨线麦克风 / 勾选 / 提示图标
                GameObject iconGo = new GameObject("StatusIcon", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
                iconGo.transform.SetParent(pillGo.transform, false);
                _iconRect = iconGo.GetComponent<RectTransform>();
                _iconImage = iconGo.GetComponent<Image>();
                _iconImage.sprite = _micSprite;
                _iconImage.preserveAspect = true;
                _iconImage.color = AccentLime;
                _iconImage.raycastTarget = false;
                LayoutElement iconLe = iconGo.GetComponent<LayoutElement>();
                iconLe.minWidth = 26f;
                iconLe.minHeight = 26f;
                iconLe.preferredWidth = 26f;
                iconLe.preferredHeight = 26f;

                // 2c) 5 段实时声波柱容器
                _meterGo = new GameObject("VoiceMeter", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
                _meterGo.transform.SetParent(pillGo.transform, false);
                HorizontalLayoutGroup meterLayout = _meterGo.GetComponent<HorizontalLayoutGroup>();
                meterLayout.spacing = 4f;
                meterLayout.childAlignment = TextAnchor.MiddleCenter;
                meterLayout.childControlWidth = false;
                meterLayout.childControlHeight = false;
                LayoutElement meterLe = _meterGo.GetComponent<LayoutElement>();
                meterLe.minWidth = 38f;
                meterLe.preferredWidth = 38f;
                meterLe.minHeight = 24f;
                meterLe.preferredHeight = 24f;

                for (int i = 0; i < MeterBarCount; i++)
                {
                    GameObject barTrackGo = new GameObject($"Bar_{i}", typeof(RectTransform), typeof(Image));
                    barTrackGo.transform.SetParent(_meterGo.transform, false);
                    RectTransform trackRt = barTrackGo.GetComponent<RectTransform>();
                    trackRt.sizeDelta = new Vector2(4.5f, 22f);
                    Image trackImg = barTrackGo.GetComponent<Image>();
                    trackImg.sprite = _barSprite;
                    trackImg.type = Image.Type.Sliced;
                    trackImg.color = BarTrackColor;
                    trackImg.raycastTarget = false;

                    GameObject fillGo = new GameObject("Fill", typeof(RectTransform), typeof(Image));
                    fillGo.transform.SetParent(barTrackGo.transform, false);
                    RectTransform fillRt = fillGo.GetComponent<RectTransform>();
                    fillRt.anchorMin = new Vector2(0.5f, 0.5f);
                    fillRt.anchorMax = new Vector2(0.5f, 0.5f);
                    fillRt.pivot = new Vector2(0.5f, 0.5f);
                    fillRt.anchoredPosition = Vector2.zero;
                    fillRt.sizeDelta = new Vector2(4.5f, 6f);

                    Image fillImg = fillGo.GetComponent<Image>();
                    fillImg.sprite = _barSprite;
                    fillImg.type = Image.Type.Sliced;
                    fillImg.color = AccentLime;
                    fillImg.raycastTarget = false;

                    _barFillRects[i] = fillRt;
                    _barFillImages[i] = fillImg;
                }

                // 2d) 状态文案（粗奶白原生风文字）
                GameObject statusGo = new GameObject("StatusLabel", typeof(RectTransform), typeof(TextMeshProUGUI), typeof(LayoutElement));
                statusGo.transform.SetParent(pillGo.transform, false);
                _statusTmp = statusGo.GetComponent<TextMeshProUGUI>();
                ConfigureNativeTmp(_statusTmp, uiFont, 19f, TextCream, FontStyles.Bold);
                _statusTmp.alignment = TextAlignmentOptions.MidlineLeft;
                _statusTmp.textWrappingMode = TextWrappingModes.NoWrap;
                LayoutElement statusLe = statusGo.GetComponent<LayoutElement>();
                statusLe.preferredHeight = 25f;

                // 2e) 固定宽度计时文字（仅按住聆听时显示，避免数字宽度变化导致胶囊水平抖动）
                _timerGo = new GameObject("TimerLabel", typeof(RectTransform), typeof(TextMeshProUGUI), typeof(LayoutElement));
                _timerGo.transform.SetParent(pillGo.transform, false);
                _timerTmp = _timerGo.GetComponent<TextMeshProUGUI>();
                ConfigureNativeTmp(_timerTmp, keyFont, 16f, TextMuted, FontStyles.Bold);
                _timerTmp.alignment = TextAlignmentOptions.MidlineRight;
                _timerTmp.textWrappingMode = TextWrappingModes.NoWrap;
                LayoutElement timerLe = _timerGo.GetComponent<LayoutElement>();
                timerLe.minWidth = 44f;
                timerLe.preferredWidth = 44f;
                timerLe.preferredHeight = 24f;
                _timerGo.SetActive(false);

                // 3) 胶囊下方极简操作提示（仅按住时出现，不挡视线）
                GameObject subGo = new GameObject("SubHint", typeof(RectTransform), typeof(TextMeshProUGUI), typeof(LayoutElement));
                subGo.transform.SetParent(_rootGo.transform, false);
                _subHintTmp = subGo.GetComponent<TextMeshProUGUI>();
                ConfigureNativeTmp(_subHintTmp, uiFont, 14f, TextMuted, FontStyles.Bold);
                _subHintTmp.alignment = TextAlignmentOptions.Center;
                _subHintTmp.textWrappingMode = TextWrappingModes.NoWrap;
                LayoutElement subLe = subGo.GetComponent<LayoutElement>();
                subLe.preferredHeight = 18f;
                subGo.SetActive(false);

                _rootGo.SetActive(false);
                _lastStatusStr = string.Empty;
                _lastTimerStr = string.Empty;
                _lastSubHintStr = string.Empty;
                _lastCaptionStr = string.Empty;
                _lastKeycapStr = string.Empty;
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[UI:VoiceHUD] 初始化原生语音指示器失败: {ex.Message}");
            }
        }

        private void ApplyNativeFontIfReady()
        {
            TMP_FontAsset uiFont = ResolveBestHudFont();
            TMP_FontAsset keyFont = ResolveNativeAsciiFont() ?? uiFont;
            if (uiFont != null)
            {
                if (_statusTmp != null) { _statusTmp.font = uiFont; _statusTmp.ForceMeshUpdate(true, true); }
                if (_captionTmp != null) { _captionTmp.font = uiFont; _captionTmp.ForceMeshUpdate(true, true); }
                if (_subHintTmp != null) { _subHintTmp.font = uiFont; _subHintTmp.ForceMeshUpdate(true, true); }
            }
            if (keyFont != null)
            {
                if (_keycapTmp != null) _keycapTmp.font = keyFont;
                if (_timerTmp != null) _timerTmp.font = keyFont;
            }
        }

        private TMP_FontAsset ResolveNativeAsciiFont()
        {
            try
            {
                GUIManager gui = GUIManager.instance;
                if (gui == null) return null;
                TMP_FontAsset f = gui.interactNameText != null ? gui.interactNameText.font : null;
                if (f == null && gui.interactPromptText != null) f = gui.interactPromptText.font;
                if (f != null && f.atlasTextures != null)
                {
                    for (int i = 0; i < f.atlasTextures.Length; i++)
                    {
                        if (f.atlasTextures[i] != null) f.atlasTextures[i].ignoreMipmapLimit = true;
                    }
                }
                return f;
            }
            catch
            {
                return null;
            }
        }

        private TMP_FontAsset ResolveBestHudFont()
        {
            TMP_FontAsset nativeFont = ResolveNativeAsciiFont();
            if (!Loc.IsChinese && nativeFont != null) return nativeFont;

            if (nativeFont != null)
            {
                try
                {
                    if (nativeFont.HasCharacter('聆', true, true) &&
                        nativeFont.HasCharacter('听', true, true) &&
                        nativeFont.HasCharacter('识', true, true))
                    {
                        return nativeFont;
                    }
                }
                catch { }
            }

            return WorldBubbleUI.GetSharedCjkTmpFont(_log) ?? nativeFont;
        }

        private static void ConfigureNativeTmp(TextMeshProUGUI tmp, TMP_FontAsset font, float size, Color color, FontStyles style, bool withOutline = true)
        {
            if (tmp == null) return;
            if (font != null) tmp.font = font;
            tmp.fontSize = size;
            tmp.color = color;
            tmp.fontStyle = style;
            tmp.raycastTarget = false;
            tmp.richText = false;
            if (withOutline)
            {
                try
                {
                    tmp.outlineWidth = 0.16f;
                    tmp.outlineColor = new Color32(22, 17, 13, 230);
                }
                catch { }
            }
        }

        private void EnsureProceduralSprites()
        {
            if (_pillSprite != null) return;

            // 9-slice 粗墨线圆角胶囊（PEAK 体力条 & 提示卡质感）
            _pillSprite = BuildRoundedCapsuleSprite(64, 64, 24f, 3.2f, Color.white, new Color(0.08f, 0.06f, 0.05f, 0.96f), 26);
            _captionSprite = BuildRoundedCapsuleSprite(64, 48, 16f, 2.4f, Color.white, new Color(0.08f, 0.06f, 0.05f, 0.90f), 18);
            _keycapSprite = BuildRoundedCapsuleSprite(48, 48, 11f, 2.8f, Color.white, new Color(0.14f, 0.11f, 0.09f, 1.0f), 14);
            _barSprite = BuildRoundedCapsuleSprite(16, 32, 7.5f, 0f, Color.white, Color.white, 7);

            // 2× 超采样 SDF 粗墨线扁平图标
            _micSprite = BuildMicrophoneSprite(96);
            _checkSprite = BuildCheckSprite(96);
            _alertSprite = BuildAlertSprite(96);
            _cancelSprite = BuildCancelSprite(96);
        }

        private Sprite BuildRoundedCapsuleSprite(int w, int h, float radius, float borderWidth, Color fill, Color border, int sliceBorder)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.ignoreMipmapLimit = true;

            float halfW = w * 0.5f;
            float halfH = h * 0.5f;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float px = (x + 0.5f) - halfW;
                    float py = (y + 0.5f) - halfH;
                    float dist = SdRoundedBox(px, py, halfW - 0.5f, halfH - 0.5f, radius);
                    if (dist > 0.85f)
                    {
                        tex.SetPixel(x, y, Color.clear);
                    }
                    else
                    {
                        float outerA = Mathf.Clamp01(0.5f - dist);
                        float innerT = borderWidth > 0.01f ? Mathf.Clamp01(0.5f - (dist + borderWidth)) : 1f;
                        Color c = Color.Lerp(border, fill, innerT);
                        c.a *= outerA;
                        tex.SetPixel(x, y, c);
                    }
                }
            }
            tex.Apply();
            _ownedAssets.Add(tex);

            Sprite sp = Sprite.Create(
                tex,
                new Rect(0, 0, w, h),
                new Vector2(0.5f, 0.5f),
                100f,
                0,
                SpriteMeshType.FullRect,
                new Vector4(sliceBorder, sliceBorder, sliceBorder, sliceBorder));
            _ownedAssets.Add(sp);
            return sp;
        }

        private Sprite BuildMicrophoneSprite(int size)
        {
            return BuildSdfIconSprite(size, (nx, ny) =>
            {
                // 顶部麦克风胶囊头
                float head = SdRoundedBox(nx, ny - 0.18f, 0.21f, 0.34f, 0.21f);
                // 中部 U 形支架（半圆弧）
                float arcDist = Mathf.Abs(Mathf.Sqrt(nx * nx + (ny - 0.05f) * (ny - 0.05f)) - 0.36f) - 0.055f;
                float uMask = ny > 0.07f ? (ny - 0.07f) : 0f;
                float cradle = Mathf.Max(arcDist, uMask - 0.01f);
                // 底部立柱 + 底座横杠
                float stem = SdRoundedBox(nx, ny + 0.44f, 0.055f, 0.15f, 0.04f);
                float foot = SdRoundedBox(nx, ny + 0.60f, 0.24f, 0.055f, 0.05f);
                return Mathf.Min(Mathf.Min(head, cradle), Mathf.Min(stem, foot));
            });
        }

        private Sprite BuildCheckSprite(int size)
        {
            return BuildSdfIconSprite(size, (nx, ny) =>
            {
                float s1 = SdSegment(nx, ny, -0.44f, -0.02f, -0.12f, -0.34f) - 0.095f;
                float s2 = SdSegment(nx, ny, -0.12f, -0.34f, 0.48f, 0.32f) - 0.095f;
                return Mathf.Min(s1, s2);
            });
        }

        private Sprite BuildAlertSprite(int size)
        {
            return BuildSdfIconSprite(size, (nx, ny) =>
            {
                float ring = Mathf.Abs(Mathf.Sqrt(nx * nx + ny * ny) - 0.56f) - 0.065f;
                float bar = SdRoundedBox(nx, ny - 0.10f, 0.065f, 0.22f, 0.06f);
                float dot = Mathf.Sqrt(nx * nx + (ny + 0.27f) * (ny + 0.27f)) - 0.075f;
                return Mathf.Min(ring, Mathf.Min(bar, dot));
            });
        }

        private Sprite BuildCancelSprite(int size)
        {
            return BuildSdfIconSprite(size, (nx, ny) =>
            {
                float s1 = SdSegment(nx, ny, -0.36f, -0.36f, 0.36f, 0.36f) - 0.09f;
                float s2 = SdSegment(nx, ny, -0.36f, 0.36f, 0.36f, -0.36f) - 0.09f;
                return Mathf.Min(s1, s2);
            });
        }

        private Sprite BuildSdfIconSprite(int size, Func<float, float, float> sdf)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.ignoreMipmapLimit = true;

            Color outlineCol = new Color(0.10f, 0.08f, 0.06f, 0.92f);
            float aa = 2.2f / size;
            float outlineThickness = 0.085f;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float nx = ((x + 0.5f) / size) * 2f - 1f;
                    float ny = ((y + 0.5f) / size) * 2f - 1f;
                    float d = sdf(nx, ny);

                    float outerA = Mathf.Clamp01((outlineThickness - d) / aa);
                    if (outerA <= 0.002f)
                    {
                        tex.SetPixel(x, y, Color.clear);
                        continue;
                    }
                    float fillT = Mathf.Clamp01((-d) / aa);
                    Color c = Color.Lerp(outlineCol, Color.white, fillT);
                    c.a = Mathf.Lerp(outlineCol.a, 1f, fillT) * outerA;
                    tex.SetPixel(x, y, c);
                }
            }
            tex.Apply();
            _ownedAssets.Add(tex);

            Sprite sp = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f);
            _ownedAssets.Add(sp);
            return sp;
        }

        private static float SdRoundedBox(float px, float py, float bx, float by, float r)
        {
            float qx = Mathf.Abs(px) - bx + r;
            float qy = Mathf.Abs(py) - by + r;
            float outDist = Mathf.Sqrt(Mathf.Max(qx, 0f) * Mathf.Max(qx, 0f) + Mathf.Max(qy, 0f) * Mathf.Max(qy, 0f));
            float inDist = Mathf.Min(Mathf.Max(qx, qy), 0f);
            return outDist + inDist - r;
        }

        private static float SdSegment(float px, float py, float ax, float ay, float bx, float by)
        {
            float pax = px - ax;
            float pay = py - ay;
            float bax = bx - ax;
            float bay = by - ay;
            float denom = bax * bax + bay * bay;
            float h = denom > 1e-6f ? Mathf.Clamp01((pax * bax + pay * bay) / denom) : 0f;
            float dx = pax - bax * h;
            float dy = pay - bay * h;
            return Mathf.Sqrt(dx * dx + dy * dy);
        }

        private void DisposeUiObjectsOnly()
        {
            if (_rootGo != null)
            {
                UnityEngine.Object.Destroy(_rootGo);
                _rootGo = null;
            }
            if (_fallbackCanvasGo != null)
            {
                UnityEngine.Object.Destroy(_fallbackCanvasGo);
                _fallbackCanvasGo = null;
            }
            _mountedParent = null;
            _rootRect = null;
            _rootGroup = null;
            _captionGo = null;
            _captionRect = null;
            _captionGroup = null;
            _captionTmp = null;
            _pillRect = null;
            _pillBgImage = null;
            _keycapGo = null;
            _keycapTmp = null;
            _iconImage = null;
            _iconRect = null;
            _meterGo = null;
            _statusTmp = null;
            _timerGo = null;
            _timerTmp = null;
            _subHintTmp = null;
            for (int i = 0; i < MeterBarCount; i++)
            {
                _barFillRects[i] = null;
                _barFillImages[i] = null;
            }
        }

        public void Dispose()
        {
            _phase = HudPhase.Hidden;
            DisposeUiObjectsOnly();
            for (int i = 0; i < _ownedAssets.Count; i++)
            {
                if (_ownedAssets[i] != null) UnityEngine.Object.Destroy(_ownedAssets[i]);
            }
            _ownedAssets.Clear();
            _pillSprite = null;
            _captionSprite = null;
            _keycapSprite = null;
            _barSprite = null;
            _micSprite = null;
            _checkSprite = null;
            _alertSprite = null;
            _cancelSprite = null;
        }
    }
}
