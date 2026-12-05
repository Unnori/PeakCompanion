using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Logging;
using PeakCompanion.Bridge;
using PeakCompanion.Config;
using PeakCompanion.Core;
using PeakCompanion.Visual;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace PeakCompanion.UI
{
    /// <summary>
    /// 《PEAK》原生 uGUI + MenuWindow 伴侣控制台（默认隐藏，按 Alt+C 呼出，支持随时改键）：
    /// - 暗色高对比度左导航 + 右内容双栏布局，彻底清除冗长堆砌文案，所有控件严格定宽定高不拉伸；
    /// - 顶栏大标题采用《PEAK》原生展示字体，正文与控件采用常规字重清晰 CJK SDF，彻底解决小字笔画粘连发糊与符号缺字；
    /// - 通过 PeakNativeModalWindow 注册至 MenuWindow.AllActiveWindows，由原版 GUIManager.UpdateWindowStatus() 原生接管鼠标与输入屏蔽。
    /// </summary>
    public sealed class CompanionSettingsUI : MonoBehaviour
    {
        private static readonly string[] ExpressionSlots = { "neutral", "happy", "worried", "excited", "thinking", "surprised" };
        private static readonly string[] ExpressionLabelsZh = { "默认", "开心", "担心", "兴奋", "思考", "惊讶" };
        private static readonly string[] ExpressionLabelsEn = { "Neutral", "Happy", "Worried", "Excited", "Thinking", "Surprised" };

        // 深色松木岩板调色盘（贴近《PEAK》原生暂停/设置菜单的暗色高对比观感）
        private static readonly Color ColWinBg = new Color(0.086f, 0.114f, 0.133f, 0.96f);
        private static readonly Color ColSidebarBg = new Color(0.067f, 0.088f, 0.104f, 0.98f);
        private static readonly Color ColHeaderBg = new Color(0.075f, 0.102f, 0.118f, 0.99f);
        private static readonly Color ColCardBg = new Color(0.122f, 0.157f, 0.184f, 0.96f);
        private static readonly Color ColCardBorder = new Color(0.22f, 0.28f, 0.31f, 0.85f);
        private static readonly Color ColTextMain = new Color(0.95f, 0.94f, 0.90f, 1f);
        private static readonly Color ColTextMuted = new Color(0.62f, 0.68f, 0.72f, 1f);
        private static readonly Color ColAccentGreen = new Color(0.18f, 0.50f, 0.34f, 1f);
        private static readonly Color ColAccentGold = new Color(0.93f, 0.73f, 0.28f, 1f);
        private static readonly Color ColBtnSec = new Color(0.20f, 0.25f, 0.29f, 1f);
        private static readonly Color ColBtnDanger = new Color(0.74f, 0.28f, 0.24f, 1f);
        private static readonly Color ColChipOff = new Color(0.17f, 0.21f, 0.25f, 1f);
        private static readonly Color ColInputBg = new Color(0.08f, 0.10f, 0.13f, 1f);
        private static readonly Color ColKeycapBg = new Color(0.059f, 0.082f, 0.102f, 1f);
        private static readonly Color ColKeycapBorder = new Color(0.32f, 0.42f, 0.48f, 1f);
        private static readonly Color ColMasterCardBg = new Color(0.102f, 0.133f, 0.157f, 0.98f);
        private static readonly Color ColLockedGreen = new Color(0.13f, 0.24f, 0.19f, 1f);
        private static readonly Color ColLockedDanger = new Color(0.27f, 0.14f, 0.14f, 1f);
        private static readonly Color ColRule = new Color(1f, 1f, 1f, 0.08f);
        private static readonly Color ColOkBg = new Color(0.11f, 0.26f, 0.18f, 0.95f);
        private static readonly Color ColWarnBg = new Color(0.29f, 0.23f, 0.10f, 0.95f);
        private static readonly Color ColErrBg = new Color(0.32f, 0.13f, 0.12f, 0.95f);

        private static readonly Color[] FallbackScoutColors =
        {
            Hex("#6CC9F0"), Hex("#F2C14E"), Hex("#5BC27A"), Hex("#E86A58"), Hex("#B58CF2"),
            Hex("#F495B8"), Hex("#F29248"), Hex("#58B8B0"), Hex("#9CD45A"), Hex("#ECE5D6")
        };

        private static CompanionSettingsUI _activeInstance;

        public delegate bool ToggleEnabledDelegate(bool enable, out string feedback);

        private CompanionConfig _config;
        private CompanionController _companion;
        private Func<LocalBridgeServer> _bridgeGetter;
        private Func<string, int, string, bool, bool> _restartBridgeFn;
        private Func<bool> _isToggleAllowedFn;
        private ToggleEnabledDelegate _trySetEnabledFn;
        private ManualLogSource _log;

        private bool _isOpen;
        private int _activeTab; // 0=常规与玩法, 1=外观与素材, 2=语音与联机, 3=离线与连接
        private int _selectedExprSlot;
        private int _keyCaptureMode; // 0=无, 1=交互键, 2=面板键, 3=按键通话

        private string _nameDraft = string.Empty;
        private string _hostDraft = "127.0.0.1";
        private string _portDraft = "18765";
        private string _tokenDraft = string.Empty;

        private string _importFeedback = string.Empty;
        private bool _importFeedbackIsError;
        private string _masterToggleFeedback = string.Empty;
        private bool _masterToggleFeedbackIsError;
        private string _bridgeNotice = string.Empty;
        private bool _lastRenderedBridgeOnline;

        private List<string> _spoutSenders = new List<string>();
        private float _nextSpoutListRefreshAt;
        private List<DiscoveredLocalWorld> _discoveredWorlds = new List<DiscoveredLocalWorld>();
        private float _nextDiscoveryRefreshAt;
        private float _nextLiveRefreshAt;

        // uGUI 骨架句柄
        private GameObject _canvasGo;
        private GameObject _scrimGo;
        private GameObject _windowGo;
        private PeakNativeModalWindow _modalWindow;
        private ScrollRect _scrollRect;
        private RectTransform _bodyContent;
        private TextMeshProUGUI _headerTitleText;
        private TextMeshProUGUI _headerHintText;
        private Image _headerStatusBg;
        private TextMeshProUGUI _headerStatusText;

        private readonly Image[] _navBgImages = new Image[4];
        private readonly GameObject[] _navAccentBars = new GameObject[4];
        private readonly TextMeshProUGUI[] _navLabelTexts = new TextMeshProUGUI[4];
        private TextMeshProUGUI _sidebarFooterText;

        // 左侧顶栏常驻总开关控件（永不随右侧重绘销毁，杜绝闪烁）
        private TextMeshProUGUI _masterSwitchTitleText;
        private Button _masterSwitchBtn;
        private Image _masterSwitchBtnBg;
        private TextMeshProUGUI _masterSwitchBtnText;
        private TextMeshProUGUI _masterSwitchHintText;

        // 轻量实时刷新控件句柄
        private RawImage _liveSpoutBodyImg;
        private RawImage _liveSpoutPortraitImg;
        private TextMeshProUGUI _liveSpoutBodyPlaceholder;
        private TextMeshProUGUI _liveSpoutPortraitPlaceholder;
        private TextMeshProUGUI _liveVoiceStatusText;

        private TMP_FontAsset _titleFont;
        private TMP_FontAsset _bodyFont;
        private Sprite _roundedSprite;
        private readonly List<TMP_InputField> _activeInputFields = new List<TMP_InputField>();

        public static bool IsAnyPanelOpen => _activeInstance != null && _activeInstance._isOpen;

        public static bool TryConsumeEscape()
        {
            if (_activeInstance == null || !_activeInstance._isOpen) return false;
            if (_activeInstance._keyCaptureMode != 0)
            {
                _activeInstance._keyCaptureMode = 0;
                _activeInstance.RebuildBodyPreserveScroll();
                return true;
            }
            _activeInstance.ClosePanel();
            return true;
        }

        public void Initialize(
            CompanionConfig config,
            CompanionController companion,
            Func<LocalBridgeServer> bridgeGetter,
            Func<string, int, string, bool, bool> restartBridgeFn,
            Func<bool> isToggleAllowedFn,
            ToggleEnabledDelegate trySetEnabledFn,
            ManualLogSource log)
        {
            _activeInstance = this;
            _config = config;
            _companion = companion;
            _bridgeGetter = bridgeGetter;
            _restartBridgeFn = restartBridgeFn;
            _isToggleAllowedFn = isToggleAllowedFn;
            _trySetEnabledFn = trySetEnabledFn;
            _log = log;
            SyncDraftsFromConfig();
        }

        private void SyncDraftsFromConfig()
        {
            if (_config == null) return;
            _nameDraft = !string.IsNullOrWhiteSpace(_config.CompanionName.Value)
                ? _config.CompanionName.Value
                : Loc.Name;
            _hostDraft = _config.BridgeHost.Value ?? "127.0.0.1";
            _portDraft = _config.BridgePort.Value.ToString();
            _tokenDraft = _config.BridgeToken.Value ?? string.Empty;
        }

        public void OpenPanel()
        {
            SyncDraftsFromConfig();
            RefreshSpoutSenderList(force: true);
            RefreshDiscoveredWorlds(force: true);
            EnsureUiBuilt();
            _isOpen = true;
            _keyCaptureMode = 0;
            _masterToggleFeedback = string.Empty;
            _masterToggleFeedbackIsError = false;
            _companion?.Inventory?.CloseBagMenu();

            if (_scrimGo != null) _scrimGo.SetActive(true);
            _modalWindow?.BindPanel(_scrimGo);
            _modalWindow?.SetModalOpen(true);

            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;

            RefreshChrome();
            RebuildBody(resetScroll: true);
            RefreshLiveWidgets();
            PlayClickSfx();
        }

        public void ClosePanel()
        {
            if (!_isOpen) return;
            _isOpen = false;
            _keyCaptureMode = 0;
            _modalWindow?.SetModalOpen(false);
            if (_scrimGo != null) _scrimGo.SetActive(false);
        }

        private void Update()
        {
            if (_config == null) return;

            if (_isOpen)
            {
                if (_keyCaptureMode != 0)
                {
                    PollKeyCapture();
                    return;
                }

                if (InputKeyHelper.GetKeyDown(KeyCode.Escape))
                {
                    ClosePanel();
                    return;
                }

                if (Time.unscaledTime >= _nextLiveRefreshAt)
                {
                    _nextLiveRefreshAt = Time.unscaledTime + 0.25f;
                    RefreshLiveWidgets();
                }
            }

            if (_isOpen && IsAnyInputFieldFocused())
                return;

            HotkeyBinding panelKey = InputKeyHelper.ParseHotkey(
                _config.PanelToggleHotkey.Value,
                new HotkeyBinding { Alt = true, Key = KeyCode.C });

            if (InputKeyHelper.IsHotkeyDown(panelKey))
            {
                if (_isOpen) ClosePanel();
                else OpenPanel();
            }
        }

        private bool IsAnyInputFieldFocused()
        {
            for (int i = 0; i < _activeInputFields.Count; i++)
            {
                if (_activeInputFields[i] != null && _activeInputFields[i].isFocused)
                    return true;
            }
            return false;
        }

        private void PollKeyCapture()
        {
            if (InputKeyHelper.GetKeyDown(KeyCode.Escape))
            {
                _keyCaptureMode = 0;
                RebuildBodyPreserveScroll();
                return;
            }

            foreach (KeyCode k in Enum.GetValues(typeof(KeyCode)))
            {
                if (k == KeyCode.None || k == KeyCode.Mouse0 || k == KeyCode.Mouse1 ||
                    k == KeyCode.LeftAlt || k == KeyCode.RightAlt ||
                    k == KeyCode.LeftControl || k == KeyCode.RightControl ||
                    k == KeyCode.LeftShift || k == KeyCode.RightShift ||
                    k == KeyCode.LeftCommand || k == KeyCode.RightCommand)
                {
                    continue;
                }

                if (InputKeyHelper.GetKeyDown(k))
                {
                    if (_keyCaptureMode == 1)
                    {
                        _config.CompanionActionKey.Value = InputKeyHelper.FormatKeyName(k);
                    }
                    else if (_keyCaptureMode == 2)
                    {
                        var cur = new HotkeyBinding
                        {
                            Alt = InputKeyHelper.IsAltHeld(),
                            Ctrl = InputKeyHelper.IsCtrlHeld(),
                            Shift = InputKeyHelper.IsShiftHeld(),
                            Key = k
                        };
                        _config.PanelToggleHotkey.Value = InputKeyHelper.FormatHotkey(cur);
                    }
                    else if (_keyCaptureMode == 3)
                    {
                        _config.VoicePushToWakeKey.Value = InputKeyHelper.FormatKeyName(k);
                    }
                    _keyCaptureMode = 0;
                    PlayClickSfx();
                    RefreshChrome();
                    RebuildBodyPreserveScroll();
                    return;
                }
            }
        }

        private void RefreshSpoutSenderList(bool force)
        {
            if (!force && Time.unscaledTime < _nextSpoutListRefreshAt) return;
            _nextSpoutListRefreshAt = Time.unscaledTime + 2.5f;
            try { _spoutSenders = Spout2Receiver.ListSenders(); }
            catch { _spoutSenders = new List<string>(); }
        }

        private void RefreshDiscoveredWorlds(bool force)
        {
            if (!force && Time.unscaledTime < _nextDiscoveryRefreshAt) return;
            _nextDiscoveryRefreshAt = Time.unscaledTime + 1.5f;
            try { _discoveredWorlds = LocalWorldDiscovery.ScanRunningWorlds(_log); }
            catch { _discoveredWorlds = new List<DiscoveredLocalWorld>(); }
        }

        // ======================== 窗口骨架（左导航 + 右内容双栏） ========================

        private void EnsureUiBuilt()
        {
            _titleFont = WorldBubbleUI.GetSharedCjkTmpFont(_log);
            _bodyFont = WorldBubbleUI.GetCleanUiBodyTmpFont(_log);
            if (_bodyFont == null) _bodyFont = _titleFont;
            if (_titleFont == null) _titleFont = _bodyFont;
            if (_canvasGo != null) return;

            EnsureRoundedSprite();
            EnsureEventSystem();

            _canvasGo = new GameObject("PeakCompanion_SettingsMenuCanvas");
            DontDestroyOnLoad(_canvasGo);

            Canvas canvas = _canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 140;

            CanvasScaler scaler = _canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            _canvasGo.AddComponent<GraphicRaycaster>();

            // 半透明暗色背景遮罩（点击窗外关闭）
            _scrimGo = new GameObject("ModalScrim");
            _scrimGo.transform.SetParent(_canvasGo.transform, false);
            RectTransform scrimRt = _scrimGo.AddComponent<RectTransform>();
            scrimRt.anchorMin = Vector2.zero;
            scrimRt.anchorMax = Vector2.one;
            scrimRt.offsetMin = Vector2.zero;
            scrimRt.offsetMax = Vector2.zero;

            Image scrimImg = _scrimGo.AddComponent<Image>();
            scrimImg.color = new Color(0.03f, 0.05f, 0.06f, 0.64f);
            Button scrimBtn = _scrimGo.AddComponent<Button>();
            scrimBtn.transition = Selectable.Transition.None;
            scrimBtn.onClick.AddListener(() => { if (_keyCaptureMode == 0) ClosePanel(); });

            _modalWindow = _canvasGo.AddComponent<PeakNativeModalWindow>();
            _modalWindow.BindPanel(_scrimGo);

            // 主窗体（920 x 650 居中暗色松木岩板）
            _windowGo = new GameObject("SettingsWindow");
            _windowGo.transform.SetParent(_scrimGo.transform, false);
            RectTransform winRt = _windowGo.AddComponent<RectTransform>();
            winRt.anchorMin = new Vector2(0.5f, 0.5f);
            winRt.anchorMax = new Vector2(0.5f, 0.5f);
            winRt.pivot = new Vector2(0.5f, 0.5f);
            winRt.sizeDelta = new Vector2(920f, 650f);

            Image winBg = _windowGo.AddComponent<Image>();
            winBg.sprite = _roundedSprite;
            winBg.type = Image.Type.Sliced;
            winBg.color = ColWinBg;
            winBg.raycastTarget = true;

            Outline winBorder = _windowGo.AddComponent<Outline>();
            winBorder.effectColor = ColCardBorder;
            winBorder.effectDistance = new Vector2(1.5f, -1.5f);

            VerticalLayoutGroup winV = _windowGo.AddComponent<VerticalLayoutGroup>();
            winV.padding = new RectOffset(0, 0, 0, 0);
            winV.spacing = 0f;
            winV.childControlWidth = true;
            winV.childControlHeight = true;
            winV.childForceExpandWidth = true;
            winV.childForceExpandHeight = false;

            BuildTopBar(_windowGo.transform);

            // 下半区：左导航 + 右滚动内容
            GameObject splitGo = new GameObject("SplitBody");
            splitGo.transform.SetParent(_windowGo.transform, false);
            LayoutElement splitLe = splitGo.AddComponent<LayoutElement>();
            splitLe.flexibleHeight = 1f;
            splitLe.flexibleWidth = 1f;

            HorizontalLayoutGroup splitH = splitGo.AddComponent<HorizontalLayoutGroup>();
            splitH.padding = new RectOffset(0, 0, 0, 0);
            splitH.spacing = 0f;
            splitH.childControlWidth = true;
            splitH.childControlHeight = true;
            splitH.childForceExpandWidth = false;
            splitH.childForceExpandHeight = true;

            BuildLeftSidebar(splitGo.transform);
            BuildRightScrollPane(splitGo.transform);

            _scrimGo.SetActive(false);
        }

        private void BuildTopBar(Transform parent)
        {
            GameObject bar = new GameObject("TopBar");
            bar.transform.SetParent(parent, false);
            LayoutElement le = bar.AddComponent<LayoutElement>();
            le.minHeight = 58f;
            le.preferredHeight = 58f;
            le.flexibleHeight = 0f;

            Image bg = bar.AddComponent<Image>();
            bg.color = ColHeaderBg;

            HorizontalLayoutGroup h = bar.AddComponent<HorizontalLayoutGroup>();
            h.padding = new RectOffset(20, 16, 8, 8);
            h.spacing = 12f;
            h.childAlignment = TextAnchor.MiddleLeft;
            h.childControlWidth = true;
            h.childControlHeight = true;
            h.childForceExpandWidth = false;
            h.childForceExpandHeight = false;

            _headerTitleText = AddText(bar.transform, string.Empty, 22f, ColTextMain, useTitleFont: true);
            LayoutElement titleLe = _headerTitleText.gameObject.AddComponent<LayoutElement>();
            titleLe.flexibleWidth = 0f;
            titleLe.flexibleHeight = 0f;

            _headerHintText = AddText(bar.transform, string.Empty, 13f, ColTextMuted, flexWidth: true);

            // 状态胶囊（严格定宽）
            GameObject pill = new GameObject("StatusPill");
            pill.transform.SetParent(bar.transform, false);
            LayoutElement pLe = pill.AddComponent<LayoutElement>();
            pLe.minWidth = 104f;
            pLe.preferredWidth = 104f;
            pLe.flexibleWidth = 0f;
            pLe.minHeight = 28f;
            pLe.preferredHeight = 28f;
            pLe.flexibleHeight = 0f;
            _headerStatusBg = pill.AddComponent<Image>();
            _headerStatusBg.sprite = _roundedSprite;
            _headerStatusBg.type = Image.Type.Sliced;
            _headerStatusBg.color = ColAccentGreen;
            HorizontalLayoutGroup pH = pill.AddComponent<HorizontalLayoutGroup>();
            pH.padding = new RectOffset(10, 10, 2, 2);
            pH.childAlignment = TextAnchor.MiddleCenter;
            pH.childControlWidth = true;
            pH.childControlHeight = true;
            _headerStatusText = AddText(pill.transform, string.Empty, 13f, Color.white);
            _headerStatusText.alignment = TextAlignmentOptions.Center;

            // 关闭按钮（ASCII "X"，绝不缺字，严格定宽 34x30）
            AddButton(bar.transform, "X", ColBtnDanger, Color.white, () =>
            {
                PlayClickSfx();
                ClosePanel();
            }, width: 34f, height: 30f);

            // 底部 2px 暖金分割线
            GameObject goldLine = new GameObject("HeaderGoldLine");
            goldLine.transform.SetParent(bar.transform, false);
            LayoutElement glLe = goldLine.AddComponent<LayoutElement>();
            glLe.ignoreLayout = true;
            RectTransform glRt = goldLine.GetComponent<RectTransform>();
            glRt.anchorMin = new Vector2(0f, 0f);
            glRt.anchorMax = new Vector2(1f, 0f);
            glRt.pivot = new Vector2(0.5f, 0f);
            glRt.offsetMin = Vector2.zero;
            glRt.offsetMax = new Vector2(0f, 2f);
            Image glImg = goldLine.AddComponent<Image>();
            glImg.color = ColAccentGold;
            glImg.raycastTarget = false;
        }

        private void BuildLeftSidebar(Transform parent)
        {
            GameObject rail = new GameObject("LeftSidebar");
            rail.transform.SetParent(parent, false);
            LayoutElement le = rail.AddComponent<LayoutElement>();
            le.minWidth = 186f;
            le.preferredWidth = 186f;
            le.flexibleWidth = 0f;

            Image bg = rail.AddComponent<Image>();
            bg.color = ColSidebarBg;

            VerticalLayoutGroup v = rail.AddComponent<VerticalLayoutGroup>();
            v.padding = new RectOffset(10, 10, 12, 14);
            v.spacing = 6f;
            v.childControlWidth = true;
            v.childControlHeight = true;
            v.childForceExpandWidth = true;
            v.childForceExpandHeight = false;

            // 常驻顶置「本机伴侣总开关」卡片（跨全部页签一眼可见，且绝不随右侧面板重建闪现）
            BuildSidebarMasterSwitchCard(rail.transform);
            AddRule(rail.transform);

            for (int i = 0; i < 4; i++)
            {
                int tabIdx = i;
                GameObject itemGo = new GameObject($"NavItem_{i}");
                itemGo.transform.SetParent(rail.transform, false);
                LayoutElement ile = itemGo.AddComponent<LayoutElement>();
                ile.minHeight = 40f;
                ile.preferredHeight = 40f;
                ile.flexibleHeight = 0f;

                Image itemBg = itemGo.AddComponent<Image>();
                itemBg.sprite = _roundedSprite;
                itemBg.type = Image.Type.Sliced;
                itemBg.color = Color.clear;

                Button btn = itemGo.AddComponent<Button>();
                btn.targetGraphic = itemBg;
                ColorBlock cb = btn.colors;
                cb.normalColor = Color.white;
                cb.highlightedColor = new Color(1.12f, 1.12f, 1.12f, 1f);
                cb.pressedColor = new Color(0.90f, 0.90f, 0.90f, 1f);
                cb.fadeDuration = 0f;
                btn.colors = cb;
                btn.onClick.AddListener(() =>
                {
                    if (_activeTab == tabIdx) return;
                    _activeTab = tabIdx;
                    _keyCaptureMode = 0;
                    PlayClickSfx();
                    RefreshChrome();
                    RebuildBody(resetScroll: true);
                    RefreshLiveWidgets();
                });

                // 左侧 3px 选中金条
                GameObject accent = new GameObject("Accent");
                accent.transform.SetParent(itemGo.transform, false);
                RectTransform art = accent.AddComponent<RectTransform>();
                art.anchorMin = new Vector2(0f, 0.18f);
                art.anchorMax = new Vector2(0f, 0.82f);
                art.pivot = new Vector2(0f, 0.5f);
                art.offsetMin = new Vector2(2f, 0f);
                art.offsetMax = new Vector2(5f, 0f);
                Image aImg = accent.AddComponent<Image>();
                aImg.color = ColAccentGold;
                aImg.raycastTarget = false;

                GameObject lblGo = new GameObject("Label");
                lblGo.transform.SetParent(itemGo.transform, false);
                RectTransform lrt = lblGo.AddComponent<RectTransform>();
                lrt.anchorMin = Vector2.zero;
                lrt.anchorMax = Vector2.one;
                lrt.offsetMin = new Vector2(14f, 0f);
                lrt.offsetMax = new Vector2(-8f, 0f);
                TextMeshProUGUI lbl = lblGo.AddComponent<TextMeshProUGUI>();
                if (_bodyFont != null) lbl.font = _bodyFont;
                lbl.fontSize = 15f;
                lbl.color = ColTextMain;
                lbl.alignment = TextAlignmentOptions.MidlineLeft;
                lbl.raycastTarget = false;

                _navBgImages[i] = itemBg;
                _navAccentBars[i] = accent;
                _navLabelTexts[i] = lbl;
            }

            // 弹性占位把底部快捷键提示推到最下方
            GameObject spacer = new GameObject("FlexSpacer");
            spacer.transform.SetParent(rail.transform, false);
            LayoutElement spLe = spacer.AddComponent<LayoutElement>();
            spLe.flexibleHeight = 1f;

            _sidebarFooterText = AddText(rail.transform, string.Empty, 12f, ColTextMuted);
            _sidebarFooterText.alignment = TextAlignmentOptions.BottomLeft;
        }

        private void BuildSidebarMasterSwitchCard(Transform parent)
        {
            GameObject card = new GameObject("MasterSwitchCard");
            card.transform.SetParent(parent, false);

            Image bg = card.AddComponent<Image>();
            bg.sprite = _roundedSprite;
            bg.type = Image.Type.Sliced;
            bg.color = ColMasterCardBg;

            Outline outline = card.AddComponent<Outline>();
            outline.effectColor = ColCardBorder;
            outline.effectDistance = new Vector2(1f, -1f);

            VerticalLayoutGroup v = card.AddComponent<VerticalLayoutGroup>();
            v.padding = new RectOffset(10, 10, 9, 9);
            v.spacing = 6f;
            v.childControlWidth = true;
            v.childControlHeight = true;
            v.childForceExpandWidth = true;
            v.childForceExpandHeight = false;

            _masterSwitchTitleText = AddText(card.transform, string.Empty, 12.5f, ColAccentGold);

            GameObject btnGo = new GameObject("MasterSwitchBtn");
            btnGo.transform.SetParent(card.transform, false);
            LayoutElement ble = btnGo.AddComponent<LayoutElement>();
            ble.minHeight = 32f;
            ble.preferredHeight = 32f;
            ble.flexibleHeight = 0f;
            ble.flexibleWidth = 1f;

            _masterSwitchBtnBg = btnGo.AddComponent<Image>();
            _masterSwitchBtnBg.sprite = _roundedSprite;
            _masterSwitchBtnBg.type = Image.Type.Sliced;
            _masterSwitchBtnBg.color = ColAccentGreen;

            _masterSwitchBtn = btnGo.AddComponent<Button>();
            _masterSwitchBtn.targetGraphic = _masterSwitchBtnBg;
            ColorBlock cb = _masterSwitchBtn.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(1.10f, 1.10f, 1.10f, 1f);
            cb.pressedColor = new Color(0.88f, 0.88f, 0.88f, 1f);
            cb.disabledColor = Color.white; // 锁定色直接由 _masterSwitchBtnBg 精确控制，绝不叠加发灰或闪烁
            cb.fadeDuration = 0f;
            _masterSwitchBtn.colors = cb;
            _masterSwitchBtn.onClick.AddListener(() =>
            {
                if (_config == null) return;
                bool curEnabled = _config.Enabled.Value;
                PlayClickSfx();
                if (_trySetEnabledFn != null)
                {
                    bool ok = _trySetEnabledFn(!curEnabled, out string fb);
                    _masterToggleFeedback = fb;
                    _masterToggleFeedbackIsError = !ok;
                }
                else
                {
                    _config.Enabled.Value = !curEnabled;
                }
                RefreshChrome();
                RefreshLiveWidgets();
                if (_activeTab == 3) RebuildBodyPreserveScroll();
            });

            HorizontalLayoutGroup bPad = btnGo.AddComponent<HorizontalLayoutGroup>();
            bPad.padding = new RectOffset(8, 8, 2, 2);
            bPad.childAlignment = TextAnchor.MiddleCenter;
            bPad.childControlWidth = true;
            bPad.childControlHeight = true;
            bPad.childForceExpandWidth = false;
            bPad.childForceExpandHeight = false;

            _masterSwitchBtnText = AddText(btnGo.transform, string.Empty, 14f, Color.white);
            _masterSwitchBtnText.alignment = TextAlignmentOptions.Center;
            _masterSwitchBtnText.textWrappingMode = TextWrappingModes.NoWrap;

            _masterSwitchHintText = AddText(card.transform, string.Empty, 11.5f, ColTextMuted);
            _masterSwitchHintText.alignment = TextAlignmentOptions.MidlineLeft;
        }

        private void RefreshMasterSwitchWidget()
        {
            if (_config == null || _masterSwitchBtn == null) return;

            bool localEnabled = _config.Enabled.Value;
            bool toggleAllowed = _isToggleAllowedFn == null || _isToggleAllowedFn();

            if (_masterSwitchTitleText != null)
                _masterSwitchTitleText.text = Loc.T("本机伴侣总开关", "Companion Master");

            _masterSwitchBtn.interactable = toggleAllowed;

            if (_masterSwitchBtnBg != null)
            {
                _masterSwitchBtnBg.color = toggleAllowed
                    ? (localEnabled ? ColAccentGreen : ColBtnDanger)
                    : (localEnabled ? ColLockedGreen : ColLockedDanger);
            }

            if (_masterSwitchBtnText != null)
            {
                _masterSwitchBtnText.text = localEnabled ? Loc.T("已开启", "Enabled") : Loc.T("已关闭", "Disabled");
                _masterSwitchBtnText.color = toggleAllowed ? Color.white : ColTextMuted;
            }

            if (_masterSwitchHintText != null)
            {
                if (!string.IsNullOrEmpty(_masterToggleFeedback))
                {
                    _masterSwitchHintText.text = _masterToggleFeedback;
                    _masterSwitchHintText.color = _masterToggleFeedbackIsError ? Hex("#F4978E") : Hex("#8FE0AE");
                }
                else if (!toggleAllowed)
                {
                    _masterSwitchHintText.text = Loc.T("局内锁定 (返回机场切换)", "Locked in run (Airport)");
                    _masterSwitchHintText.color = ColTextMuted;
                }
                else
                {
                    _masterSwitchHintText.text = Loc.T("机场内可随时启停", "Toggle anytime at Airport");
                    _masterSwitchHintText.color = ColTextMuted;
                }
            }
        }

        private void BuildRightScrollPane(Transform parent)
        {
            GameObject pane = new GameObject("RightContentPane");
            pane.transform.SetParent(parent, false);
            LayoutElement le = pane.AddComponent<LayoutElement>();
            le.flexibleWidth = 1f;
            le.flexibleHeight = 1f;

            _scrollRect = pane.AddComponent<ScrollRect>();
            _scrollRect.horizontal = false;
            _scrollRect.vertical = true;
            _scrollRect.movementType = ScrollRect.MovementType.Clamped;
            _scrollRect.scrollSensitivity = 42f;

            GameObject viewport = new GameObject("Viewport");
            viewport.transform.SetParent(pane.transform, false);
            RectTransform vpRt = viewport.AddComponent<RectTransform>();
            vpRt.anchorMin = Vector2.zero;
            vpRt.anchorMax = Vector2.one;
            vpRt.offsetMin = new Vector2(16f, 12f);
            vpRt.offsetMax = new Vector2(-18f, -12f);
            viewport.AddComponent<RectMask2D>();
            Image vpHit = viewport.AddComponent<Image>();
            vpHit.color = new Color(0f, 0f, 0f, 0.001f);

            GameObject content = new GameObject("Content");
            content.transform.SetParent(viewport.transform, false);
            _bodyContent = content.AddComponent<RectTransform>();
            _bodyContent.anchorMin = new Vector2(0f, 1f);
            _bodyContent.anchorMax = new Vector2(1f, 1f);
            _bodyContent.pivot = new Vector2(0.5f, 1f);
            _bodyContent.offsetMin = Vector2.zero;
            _bodyContent.offsetMax = Vector2.zero;

            VerticalLayoutGroup v = content.AddComponent<VerticalLayoutGroup>();
            v.padding = new RectOffset(0, 6, 2, 14);
            v.spacing = 12f;
            v.childControlWidth = true;
            v.childControlHeight = true;
            v.childForceExpandWidth = true;
            v.childForceExpandHeight = false;

            ContentSizeFitter csf = content.AddComponent<ContentSizeFitter>();
            csf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            // 细长竖向滚动条
            GameObject sbGo = new GameObject("Scrollbar");
            sbGo.transform.SetParent(pane.transform, false);
            RectTransform sbRt = sbGo.AddComponent<RectTransform>();
            sbRt.anchorMin = new Vector2(1f, 0f);
            sbRt.anchorMax = new Vector2(1f, 1f);
            sbRt.pivot = new Vector2(1f, 0.5f);
            sbRt.offsetMin = new Vector2(-10f, 12f);
            sbRt.offsetMax = new Vector2(-4f, -12f);
            Image sbTrack = sbGo.AddComponent<Image>();
            sbTrack.color = new Color(1f, 1f, 1f, 0.06f);

            GameObject slideArea = new GameObject("SlidingArea");
            slideArea.transform.SetParent(sbGo.transform, false);
            RectTransform saRt = slideArea.AddComponent<RectTransform>();
            saRt.anchorMin = Vector2.zero;
            saRt.anchorMax = Vector2.one;
            saRt.offsetMin = Vector2.zero;
            saRt.offsetMax = Vector2.zero;

            GameObject handleGo = new GameObject("Handle");
            handleGo.transform.SetParent(slideArea.transform, false);
            RectTransform hRt = handleGo.AddComponent<RectTransform>();
            hRt.anchorMin = Vector2.zero;
            hRt.anchorMax = Vector2.one;
            hRt.offsetMin = Vector2.zero;
            hRt.offsetMax = Vector2.zero;
            Image hImg = handleGo.AddComponent<Image>();
            hImg.color = new Color(0.70f, 0.76f, 0.78f, 0.40f);

            Scrollbar sb = sbGo.AddComponent<Scrollbar>();
            sb.direction = Scrollbar.Direction.BottomToTop;
            sb.handleRect = hRt;
            sb.targetGraphic = hImg;

            _scrollRect.viewport = vpRt;
            _scrollRect.content = _bodyContent;
            _scrollRect.verticalScrollbar = sb;
            _scrollRect.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHideAndExpandViewport;
        }

        private bool IsBridgeOnline(LocalBridgeServer bridge)
        {
            return _config != null && _config.Enabled.Value && bridge != null && bridge.ClientCount > 0;
        }

        private void RefreshChrome()
        {
            if (_headerTitleText != null)
            {
                _headerTitleText.text = Loc.F("PeakCompanion  |  {0}", "PeakCompanion  |  {0}", Loc.Name);
            }
            if (_headerHintText != null && _config != null)
            {
                _headerHintText.text = Loc.F(
                    "交互 {0}  |  面板 {1}",
                    "Action {0}  |  Menu {1}",
                    _config.CompanionActionKey.Value,
                    _config.PanelToggleHotkey.Value);
            }

            string[] navLabels =
            {
                Loc.T("常规与玩法", "General & Play"),
                Loc.T("外观与素材", "Appearance"),
                Loc.T("语音与联机", "Voice & Co-op"),
                Loc.T("离线与连接", "Offline & Link")
            };

            for (int i = 0; i < 4; i++)
            {
                bool active = _activeTab == i;
                if (_navLabelTexts[i] != null)
                {
                    _navLabelTexts[i].text = navLabels[i];
                    _navLabelTexts[i].color = active ? Color.white : ColTextMuted;
                }
                if (_navBgImages[i] != null)
                {
                    _navBgImages[i].color = active ? ColAccentGreen : Color.clear;
                }
                if (_navAccentBars[i] != null)
                {
                    _navAccentBars[i].SetActive(active);
                }
            }

            if (_sidebarFooterText != null)
            {
                _sidebarFooterText.text = Loc.T("Esc 关闭窗口", "Esc to Close");
            }

            RefreshMasterSwitchWidget();
        }

        private void RefreshLiveWidgets()
        {
            if (!_isOpen || _config == null) return;
            RefreshMasterSwitchWidget();

            LocalBridgeServer bridge = _bridgeGetter != null ? _bridgeGetter() : null;
            bool bridgeOnline = IsBridgeOnline(bridge);
            if (_headerStatusText != null && _headerStatusBg != null)
            {
                if (!_config.Enabled.Value)
                {
                    _headerStatusText.text = Loc.T("本机已关", "Disabled");
                    _headerStatusBg.color = ColBtnDanger;
                }
                else if (bridgeOnline)
                {
                    _headerStatusText.text = Loc.F("已连接 ({0})", "Online ({0})", bridge.ClientCount);
                    _headerStatusBg.color = ColAccentGreen;
                }
                else
                {
                    _headerStatusText.text = Loc.T("离线模式", "Offline");
                    _headerStatusBg.color = Hex("#9A7120");
                }
            }

            // 离线与在线状态切换时自动刷新页面内容（确保离线 Coopanion 提示实时隐藏/出现）
            if (bridgeOnline != _lastRenderedBridgeOnline)
            {
                RebuildBodyPreserveScroll();
                return;
            }

            if (_activeTab == 1 && (_liveSpoutBodyImg != null || _liveSpoutPortraitImg != null))
            {
                Spout2Receiver sp = _companion?.VisualManager?.SpoutReceiver;
                bool live = sp != null && sp.IsLive;
                ApplyLivePreviewTex(_liveSpoutBodyImg, _liveSpoutBodyPlaceholder, live ? sp.FullBodyTexture : null);
                ApplyLivePreviewTex(_liveSpoutPortraitImg, _liveSpoutPortraitPlaceholder, live ? sp.PortraitTexture : null);
            }

            if (_activeTab == 2 && _liveVoiceStatusText != null)
            {
                var vc = Plugin.VoiceCaptureInstance;
                if (vc != null)
                {
                    string rawLast = vc.LastSpeakerName;
                    string lastStr;
                    if (string.IsNullOrEmpty(rawLast))
                    {
                        lastStr = "-";
                    }
                    else if (rawLast == "玩家")
                    {
                        lastStr = Loc.T("玩家", "Player");
                    }
                    else if (!Loc.IsChinese && rawLast.StartsWith("队友#", StringComparison.Ordinal))
                    {
                        lastStr = "Ally #" + rawLast.Substring(3);
                    }
                    else
                    {
                        lastStr = rawLast;
                    }
                    _liveVoiceStatusText.text = Loc.F(
                        "状态: {0}  |  已发 {1} 段  |  最近: {2}",
                        "Status: {0}  |  Sent {1}  |  Last: {2}",
                        vc.StatusSummary, vc.EmittedUtteranceCount, lastStr);
                }
            }
        }

        private static void ApplyLivePreviewTex(RawImage img, TextMeshProUGUI placeholder, Texture tex)
        {
            if (img == null) return;
            img.texture = tex;
            img.color = tex != null ? Color.white : new Color(1f, 1f, 1f, 0f);
            if (placeholder != null) placeholder.gameObject.SetActive(tex == null);
        }

        private void RebuildBodyPreserveScroll()
        {
            float saved = _scrollRect != null ? _scrollRect.verticalNormalizedPosition : 1f;
            RebuildBody(resetScroll: false);
            if (_scrollRect != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(_bodyContent);
                _scrollRect.verticalNormalizedPosition = Mathf.Clamp01(saved);
            }
        }

        private void RebuildBody(bool resetScroll)
        {
            if (_bodyContent == null || _config == null) return;

            _titleFont = WorldBubbleUI.GetSharedCjkTmpFont(_log);
            _bodyFont = WorldBubbleUI.GetCleanUiBodyTmpFont(_log) ?? _titleFont;

            _activeInputFields.Clear();
            _liveSpoutBodyImg = null;
            _liveSpoutPortraitImg = null;
            _liveSpoutBodyPlaceholder = null;
            _liveSpoutPortraitPlaceholder = null;
            _liveVoiceStatusText = null;

            for (int i = _bodyContent.childCount - 1; i >= 0; i--)
            {
                Transform child = _bodyContent.GetChild(i);
                child.SetParent(null, false);
                child.gameObject.SetActive(false);
                Destroy(child.gameObject);
            }

            LocalBridgeServer bridge = _bridgeGetter != null ? _bridgeGetter() : null;
            bool bridgeOnline = IsBridgeOnline(bridge);
            _lastRenderedBridgeOnline = bridgeOnline;

            // 仅在离线独立模式下展示完整 AI 体验提示；接入 Coopanion 后自动隐藏
            if (_config.Enabled.Value && !bridgeOnline)
            {
                AddBanner(
                    _bodyContent,
                    1,
                    Loc.T("当前为离线独立模式", "Offline Standalone Mode"),
                    Loc.T(
                        "想要完整的 AI 语音对话、高空探路与自主互动体验，请下载配置 Coopanion 并启用 cortico-world-peak 扩展（coo.palailab.org）。",
                        "For full AI chat, 3D voice, aerial scouting, and autonomous interactions, install Coopanion with cortico-world-peak (coo.palailab.org)."));
            }

            switch (_activeTab)
            {
                case 0: BuildGeneralAndGameplayTab(_bodyContent); break;
                case 1: BuildAppearanceTab(_bodyContent); break;
                case 2: BuildVoiceAndCoopTab(_bodyContent); break;
                default: BuildOfflineAndBridgeTab(_bodyContent); break;
            }

            LayoutRebuilder.ForceRebuildLayoutImmediate(_bodyContent);
            if (resetScroll && _scrollRect != null)
                _scrollRect.verticalNormalizedPosition = 1f;
        }

        // ======================== Tab 1：外观与素材 ========================

        private void BuildAppearanceTab(Transform root)
        {
            CompanionVisualManager vm = _companion?.VisualManager;
            string reqMode = (_config.VisualMode.Value ?? "placeholder").Trim().ToLowerInvariant();

            // 卡片 1：外观与缩放
            Transform c1 = AddCard(root, Loc.T("外观模式", "Appearance"), hdr =>
            {
                AddButton(hdr, Loc.T("重载", "Reload"), ColBtnSec, ColTextMain, () =>
                {
                    PlayClickSfx();
                    _companion?.ReloadVisualFromConfig();
                    RebuildBodyPreserveScroll();
                }, width: 62f, height: 24f);
            });

            Transform modeRow = AddRow(c1, 32f);
            AddText(modeRow, Loc.T("显示模式", "Mode"), 14.5f, ColTextMain, flexWidth: true);
            AddChip(modeRow, Loc.T("3D 小鱼", "3D Fish"), reqMode == "placeholder" || reqMode == "fish", () => ApplyVisualMode("placeholder"));
            AddChip(modeRow, Loc.T("2D 立绘", "2D PNG"), reqMode == "billboard", () => ApplyVisualMode("billboard"));
            AddChip(modeRow, ".glb", reqMode == "glb", () => ApplyVisualMode("glb"));
            AddChip(modeRow, "Live2D", reqMode == "live2d_spout2" || reqMode == "live2d", () => ApplyVisualMode("live2d_spout2"));

            if (vm != null && !string.IsNullOrEmpty(vm.LastLoadError))
            {
                AddBanner(c1, 2, Loc.F("外观已回退 ({0})", "Fallback ({0})", vm.ActiveMode), vm.LastLoadError);
            }

            AddSliderRow(c1, Loc.T("伴侣缩放", "Scale"), _config.CompanionScale.Value, 0.20f, 1.00f,
                v => $"{v:F2}x",
                v => _config.CompanionScale.Value = (float)Math.Round(v, 2),
                () => { _config.CompanionScale.Value = 0.34f; RebuildBodyPreserveScroll(); });

            // 卡片 2：配色
            Transform c2 = AddCard(root, Loc.T("模型配色", "Color"));
            AddToggleRow(c2, Loc.T("跟随玩家肤色", "Follow Player Skin"), _config.FollowPlayerColor.Value, null, v =>
            {
                _config.FollowPlayerColor.Value = v;
                _companion?.RefreshBaseColor(force: true);
                RebuildBodyPreserveScroll();
            });

            Color curColor = _companion != null
                ? _companion.CurrentBaseColor
                : CompanionConfig.ParseColorHex(_config.CustomColorHex.Value, FallbackScoutColors[0]);
            List<Color> palette = GetPeakScoutPalette();
            Transform swRow = AddRow(c2, 30f);
            AddText(swRow, Loc.T("角色色盘", "Palette"), 14.5f, ColTextMain, flexWidth: true);
            for (int i = 0; i < palette.Count && i < 12; i++)
            {
                Color sw = palette[i];
                bool isSel = !_config.FollowPlayerColor.Value && ColorDistance(curColor, sw) < 0.08f;
                AddColorSwatch(swRow, sw, isSel, () =>
                {
                    PlayClickSfx();
                    _config.FollowPlayerColor.Value = false;
                    _config.CustomColorHex.Value = CompanionConfig.ToColorHex(sw);
                    _companion?.RefreshBaseColor(force: true);
                    RebuildBodyPreserveScroll();
                });
            }

            if (!_config.FollowPlayerColor.Value)
            {
                Color custom = CompanionConfig.ParseColorHex(_config.CustomColorHex.Value, curColor);
                void UpdateRgb(float nr, float ng, float nb)
                {
                    Color updated = new Color(nr, ng, nb, 1f);
                    _config.CustomColorHex.Value = CompanionConfig.ToColorHex(updated);
                    _companion?.RefreshBaseColor(force: true);
                }
                AddSliderRow(c2, "R", custom.r, 0.08f, 1f, v => Mathf.RoundToInt(v * 255).ToString(), v => { custom.r = v; UpdateRgb(custom.r, custom.g, custom.b); });
                AddSliderRow(c2, "G", custom.g, 0.08f, 1f, v => Mathf.RoundToInt(v * 255).ToString(), v => { custom.g = v; UpdateRgb(custom.r, custom.g, custom.b); });
                AddSliderRow(c2, "B", custom.b, 0.08f, 1f, v => Mathf.RoundToInt(v * 255).ToString(), v => { custom.b = v; UpdateRgb(custom.r, custom.g, custom.b); });
            }

            // 卡片 3：自定义素材导入
            Transform c4 = AddCard(root, Loc.T("自定义素材", "Custom Assets"));

            Transform glbRow = AddRow(c4, 32f);
            AddText(glbRow, Loc.F("3D 模型 ({0})", "3D Model ({0})", _config.GlbFileName.Value), 14.5f, ColTextMain, flexWidth: true);
            AddButton(glbRow, Loc.T("导入 .glb", "Import .glb"), ColAccentGreen, Color.white, () => { PlayClickSfx(); ImportGlbAsset(); RebuildBodyPreserveScroll(); }, width: 92f, height: 28f);
            AddButton(glbRow, Loc.T("目录", "Dir"), ColBtnSec, ColTextMain, () => { PlayClickSfx(); NativeFileDialog.OpenFolderInExplorer(vm?.ModelsDir); }, width: 56f, height: 28f);

            Transform pngSlotRow = AddRow(c4, 30f);
            AddText(pngSlotRow, Loc.T("2D 表情槽位", "2D Slot"), 14.5f, ColTextMain, flexWidth: true);
            for (int i = 0; i < ExpressionSlots.Length; i++)
            {
                int idx = i;
                bool exists = vm != null && File.Exists(Path.Combine(vm.AssetsDir, ExpressionSlots[i] + ".png"));
                string tag = Loc.IsChinese ? ExpressionLabelsZh[i] : ExpressionLabelsEn[i];
                AddChip(pngSlotRow, exists ? tag + "*" : tag, _selectedExprSlot == idx, () =>
                {
                    PlayClickSfx();
                    _selectedExprSlot = idx;
                    RebuildBodyPreserveScroll();
                });
            }

            string curSlotKey = ExpressionSlots[_selectedExprSlot];
            bool curSlotExists = vm != null && File.Exists(Path.Combine(vm.AssetsDir, curSlotKey + ".png"));
            Transform pngActionRow = AddRow(c4, 30f);
            AddText(
                pngActionRow,
                Loc.F(
                    "目标文件: assets/{0}.png ({1})",
                    "Target: assets/{0}.png ({1})",
                    curSlotKey,
                    curSlotExists ? Loc.T("已有贴图", "Found") : Loc.T("未导入", "Missing")),
                13f,
                ColTextMuted,
                flexWidth: true);
            AddButton(pngActionRow, Loc.T("导入 .png", "Import .png"), ColAccentGreen, Color.white, () => { PlayClickSfx(); ImportExpressionPng(curSlotKey); RebuildBodyPreserveScroll(); }, width: 92f, height: 28f);
            AddButton(pngActionRow, Loc.T("目录", "Dir"), ColBtnSec, ColTextMain, () => { PlayClickSfx(); NativeFileDialog.OpenFolderInExplorer(vm?.AssetsDir); }, width: 56f, height: 28f);

            if (!string.IsNullOrEmpty(_importFeedback))
            {
                AddBanner(c4, _importFeedbackIsError ? 2 : 0, _importFeedbackIsError ? Loc.T("提示", "Notice") : Loc.T("完成", "Done"), _importFeedback);
            }

            // 卡片 4：Live2D (Spout2)
            BuildLive2DSpoutCard(root, vm, reqMode);
        }

        private void BuildLive2DSpoutCard(Transform root, CompanionVisualManager vm, string reqMode)
        {
            bool isLive2DMode = reqMode == "live2d_spout2" || reqMode == "live2d";
            bool hybridPortrait = _config.Live2DBubblePortraitWithOtherModels.Value;

            bool expanded = isLive2DMode || hybridPortrait;
            Spout2Receiver sp = vm?.SpoutReceiver;
            Transform card = AddCard(root, "Live2D (Spout2)", expanded ? (Action<Transform>)(hdr =>
            {
                AddButton(hdr, Loc.T("刷新发送端", "Refresh"), ColBtnSec, ColTextMain, () =>
                {
                    PlayClickSfx();
                    RefreshSpoutSenderList(force: true);
                    sp?.ForceRefresh();
                    RebuildBodyPreserveScroll();
                }, width: 84f, height: 24f);
            }) : null);
            if (!isLive2DMode)
            {
                AddToggleRow(card, Loc.T("气泡左侧嵌入 Live2D 头像", "Embed Live2D Portrait in Bubble"), hybridPortrait, null, v =>
                {
                    _config.Live2DBubblePortraitWithOtherModels.Value = v;
                    if (v) RefreshSpoutSenderList(force: true);
                    RebuildBodyPreserveScroll();
                });
                if (!hybridPortrait) return;
            }

            RefreshSpoutSenderList(force: false);
            if (sp != null && sp.IsLive)
            {
                AddBanner(card, 0, Loc.F("已接入: {0}", "Live: {0}", sp.ActiveSenderName), $"{sp.SourceWidth}x{sp.SourceHeight}  |  {sp.DxgiFormat}");
            }
            else
            {
                string prob = sp != null && !string.IsNullOrEmpty(sp.Problem) ? sp.Problem : Loc.T("请在 VTube Studio 开启 Spout2 输出", "Enable Spout2 in VTube Studio");
                AddBanner(card, 1, Loc.T("等待 Spout2 画面", "Waiting for Spout2"), prob);
            }

            Transform senderRow = AddRow(card, 30f);
            AddText(senderRow, Loc.T("发送端", "Sender"), 14.5f, ColTextMain, flexWidth: true);
            string curWanted = (_config.SpoutSenderName.Value ?? string.Empty).Trim();
            AddChip(senderRow, Loc.T("自动", "Auto"), string.IsNullOrEmpty(curWanted), () => { PlayClickSfx(); _config.SpoutSenderName.Value = string.Empty; sp?.ForceRefresh(); RebuildBodyPreserveScroll(); });
            for (int i = 0; i < _spoutSenders.Count && i < 2; i++)
            {
                string sName = _spoutSenders[i];
                string disp = sName.Length > 14 ? sName.Substring(0, 12) + ".." : sName;
                AddChip(senderRow, disp, string.Equals(curWanted, sName, StringComparison.OrdinalIgnoreCase), () => { PlayClickSfx(); _config.SpoutSenderName.Value = sName; sp?.ForceRefresh(); RebuildBodyPreserveScroll(); });
            }

            // 预览框 + 快捷控制
            Transform previewRow = AddRow(card, 128f);
            BuildLive2DPreviewTile(previewRow, Loc.T("立绘", "Body"), 92f, 108f, out _liveSpoutBodyImg, out _liveSpoutBodyPlaceholder);
            BuildLive2DPreviewTile(previewRow, Loc.T("头像", "Portrait"), 96f, 96f, out _liveSpoutPortraitImg, out _liveSpoutPortraitPlaceholder);

            GameObject ctrlCol = new GameObject("SpoutCtrls");
            ctrlCol.transform.SetParent(previewRow, false);
            LayoutElement ccLe = ctrlCol.AddComponent<LayoutElement>();
            ccLe.flexibleWidth = 1f;
            VerticalLayoutGroup ccV = ctrlCol.AddComponent<VerticalLayoutGroup>();
            ccV.spacing = 6f;
            ccV.childControlWidth = true;
            ccV.childControlHeight = true;
            ccV.childForceExpandWidth = true;
            ccV.childForceExpandHeight = false;

            if (isLive2DMode)
                AddToggleRow(ctrlCol.transform, Loc.T("肖像气泡", "Portrait Bubble"), _config.Live2DBubblePortrait.Value, null, v => { _config.Live2DBubblePortrait.Value = v; RebuildBodyPreserveScroll(); });
            AddToggleRow(ctrlCol.transform, Loc.T("上下翻转", "Flip Y"), _config.SpoutFlipY.Value, null, v => { _config.SpoutFlipY.Value = v; RebuildBodyPreserveScroll(); });

            string place = (_config.Live2DBubblePlacement.Value ?? "head").Trim().ToLowerInvariant();
            Transform placeRow = AddRow(ctrlCol.transform, 28f);
            AddText(placeRow, Loc.T("气泡位置", "Anchor"), 14f, ColTextMain, flexWidth: true);
            AddChip(placeRow, Loc.T("头顶", "Head"), place != "hud_corner", () => { PlayClickSfx(); _config.Live2DBubblePlacement.Value = "head"; RebuildBodyPreserveScroll(); });
            AddChip(placeRow, Loc.T("左下", "Corner"), place == "hud_corner", () => { PlayClickSfx(); _config.Live2DBubblePlacement.Value = "hud_corner"; RebuildBodyPreserveScroll(); });

            Transform actRow = AddRow(ctrlCol.transform, 28f);
            AddFlexibleSpacer(actRow);
            AddButton(actRow, Loc.T("重置裁剪", "Reset"), ColBtnSec, ColTextMain, () =>
            {
                PlayClickSfx();
                _config.SpoutFlipY.Value = true;
                _config.SpoutBodyZoom.Value = 1.15f;
                _config.SpoutBodyCenterX.Value = 0.50f;
                _config.SpoutBodyCenterY.Value = 0.50f;
                _config.SpoutBodyAspect.Value = 0.78f;
                _config.SpoutPortraitZoom.Value = 1.85f;
                _config.SpoutPortraitCenterX.Value = 0.50f;
                _config.SpoutPortraitCenterY.Value = 0.68f;
                RebuildBodyPreserveScroll();
            }, width: 84f, height: 28f);

            AddRule(card);
            if (isLive2DMode)
            {
                AddSliderRow(card, Loc.T("全身缩放", "Body Zoom"), _config.SpoutBodyZoom.Value, 0.5f, 3.5f, v => $"{v:F2}", v => _config.SpoutBodyZoom.Value = (float)Math.Round(v, 2));
                AddSliderRow(card, Loc.T("全身水平 X", "Body X"), _config.SpoutBodyCenterX.Value, 0f, 1f, v => $"{v:F2}", v => _config.SpoutBodyCenterX.Value = (float)Math.Round(v, 2));
                AddSliderRow(card, Loc.T("全身垂直 Y", "Body Y"), _config.SpoutBodyCenterY.Value, 0f, 1f, v => $"{v:F2}", v => _config.SpoutBodyCenterY.Value = (float)Math.Round(v, 2));
                AddSliderRow(card, Loc.T("立绘宽高比", "Aspect"), _config.SpoutBodyAspect.Value, 0.45f, 1.45f, v => $"{v:F2}", v => _config.SpoutBodyAspect.Value = (float)Math.Round(v, 2));
            }
            AddSliderRow(card, Loc.T("头像缩放", "Portrait Zoom"), _config.SpoutPortraitZoom.Value, 0.7f, 4.5f, v => $"{v:F2}", v => _config.SpoutPortraitZoom.Value = (float)Math.Round(v, 2));
            AddSliderRow(card, Loc.T("头像水平 X", "Portrait X"), _config.SpoutPortraitCenterX.Value, 0f, 1f, v => $"{v:F2}", v => _config.SpoutPortraitCenterX.Value = (float)Math.Round(v, 2));
            AddSliderRow(card, Loc.T("头像垂直 Y", "Portrait Y"), _config.SpoutPortraitCenterY.Value, 0f, 1f, v => $"{v:F2}", v => _config.SpoutPortraitCenterY.Value = (float)Math.Round(v, 2));
        }

        private void BuildLive2DPreviewTile(Transform parent, string caption, float w, float h, out RawImage rawImg, out TextMeshProUGUI placeholder)
        {
            GameObject col = new GameObject("PreviewTile");
            col.transform.SetParent(parent, false);
            LayoutElement le = col.AddComponent<LayoutElement>();
            le.minWidth = w + 4f;
            le.preferredWidth = w + 4f;
            le.flexibleWidth = 0f;
            VerticalLayoutGroup v = col.AddComponent<VerticalLayoutGroup>();
            v.spacing = 3f;
            v.childAlignment = TextAnchor.UpperCenter;
            v.childControlWidth = true;
            v.childControlHeight = true;
            v.childForceExpandWidth = false;
            v.childForceExpandHeight = false;

            GameObject frame = new GameObject("Frame");
            frame.transform.SetParent(col.transform, false);
            LayoutElement fle = frame.AddComponent<LayoutElement>();
            fle.minWidth = w;
            fle.preferredWidth = w;
            fle.minHeight = h;
            fle.preferredHeight = h;
            fle.flexibleWidth = 0f;
            fle.flexibleHeight = 0f;
            Image fBg = frame.AddComponent<Image>();
            fBg.color = ColInputBg;
            Outline fOut = frame.AddComponent<Outline>();
            fOut.effectColor = ColCardBorder;
            fOut.effectDistance = new Vector2(1f, -1f);

            GameObject imgGo = new GameObject("Tex");
            imgGo.transform.SetParent(frame.transform, false);
            RectTransform irt = imgGo.AddComponent<RectTransform>();
            irt.anchorMin = Vector2.zero;
            irt.anchorMax = Vector2.one;
            irt.offsetMin = new Vector2(2f, 2f);
            irt.offsetMax = new Vector2(-2f, -2f);
            rawImg = imgGo.AddComponent<RawImage>();
            rawImg.color = new Color(1f, 1f, 1f, 0f);

            GameObject phGo = new GameObject("Wait");
            phGo.transform.SetParent(frame.transform, false);
            RectTransform phRt = phGo.AddComponent<RectTransform>();
            phRt.anchorMin = Vector2.zero;
            phRt.anchorMax = Vector2.one;
            phRt.offsetMin = Vector2.zero;
            phRt.offsetMax = Vector2.zero;
            placeholder = phGo.AddComponent<TextMeshProUGUI>();
            placeholder.font = _bodyFont;
            placeholder.text = Loc.T("无画面", "Idle");
            placeholder.fontSize = 12f;
            placeholder.color = ColTextMuted;
            placeholder.alignment = TextAlignmentOptions.Center;

            TextMeshProUGUI cap = AddText(col.transform, caption, 12f, ColTextMuted);
            cap.alignment = TextAlignmentOptions.Center;
        }

        // ======================== Tab 0：常规与玩法 ========================

        private void BuildGeneralAndGameplayTab(Transform root)
        {
            // 卡片 1：基础与快捷键（总开关常驻左侧栏顶部）
            Transform c1 = AddCard(root, Loc.T("基础与快捷键", "General & Keys"));

            string langMode = (_config.UiLanguage.Value ?? "auto").Trim().ToLowerInvariant();
            Transform langRow = AddRow(c1, 30f);
            AddText(langRow, Loc.T("界面语言", "Language"), 14.5f, ColTextMain, flexWidth: true);
            AddChip(langRow, Loc.T("自动", "Auto"), langMode == "auto", () => { PlayClickSfx(); _config.UiLanguage.Value = "auto"; RefreshChrome(); RebuildBodyPreserveScroll(); });
            AddChip(langRow, "中文", langMode == "zh", () => { PlayClickSfx(); _config.UiLanguage.Value = "zh"; RefreshChrome(); RebuildBodyPreserveScroll(); });
            AddChip(langRow, "EN", langMode == "en", () => { PlayClickSfx(); _config.UiLanguage.Value = "en"; RefreshChrome(); RebuildBodyPreserveScroll(); });

            Transform nameRow = AddRow(c1, 32f);
            AddText(nameRow, Loc.T("伴侣名称", "Name"), 14.5f, ColTextMain, flexWidth: true);
            AddInputField(nameRow, _nameDraft, 24, 180f, s => _nameDraft = s);
            AddButton(nameRow, Loc.T("应用", "Apply"), ColAccentGreen, Color.white, () =>
            {
                PlayClickSfx();
                if (!string.IsNullOrWhiteSpace(_nameDraft))
                {
                    _config.CompanionName.Value = _nameDraft.Trim();
                    RefreshChrome();
                    RebuildBodyPreserveScroll();
                }
            }, width: 64f, height: 28f);

            AddRule(c1);

            string actKeyVal = (_config.CompanionActionKey.Value ?? "C").Trim();
            bool actIsDefault = string.Equals(actKeyVal, "C", StringComparison.OrdinalIgnoreCase);
            AddKeybindRow(
                c1,
                Loc.T("伴侣交互键", "Action Key"),
                Loc.T("短按贴贴或解除，长按抛掷或开背包", "Tap to hug/release, hold to throw or open bag"),
                actKeyVal,
                isCapturing: _keyCaptureMode == 1,
                capturePrompt: Loc.T("请按任意键...", "Press key..."),
                onStartCapture: () => { _keyCaptureMode = _keyCaptureMode == 1 ? 0 : 1; RebuildBodyPreserveScroll(); },
                secondaryLabel: Loc.T("重置", "Reset"),
                secondaryInteractable: !actIsDefault,
                onSecondaryClick: () =>
                {
                    _keyCaptureMode = 0;
                    _config.CompanionActionKey.Value = "C";
                    RefreshChrome();
                    RebuildBodyPreserveScroll();
                });

            string panelKeyVal = (_config.PanelToggleHotkey.Value ?? "Alt+C").Trim();
            bool panelIsDefault = string.Equals(panelKeyVal, "Alt+C", StringComparison.OrdinalIgnoreCase);
            AddKeybindRow(
                c1,
                Loc.T("面板快捷键", "Menu Hotkey"),
                Loc.T("支持直接按 Alt/Ctrl/Shift 组合键", "Supports Alt/Ctrl/Shift combinations"),
                panelKeyVal,
                isCapturing: _keyCaptureMode == 2,
                capturePrompt: Loc.T("请按组合键...", "Press combo..."),
                onStartCapture: () => { _keyCaptureMode = _keyCaptureMode == 2 ? 0 : 2; RebuildBodyPreserveScroll(); },
                secondaryLabel: Loc.T("重置", "Reset"),
                secondaryInteractable: !panelIsDefault,
                onSecondaryClick: () =>
                {
                    _keyCaptureMode = 0;
                    _config.PanelToggleHotkey.Value = "Alt+C";
                    RefreshChrome();
                    RebuildBodyPreserveScroll();
                });

            // 卡片 2：玩法与平衡（详细数值机制归档至 README，菜单内保持极简）
            Transform c2 = AddCard(root, Loc.T("玩法与平衡", "Gameplay & Balance"));
            CompanionBalanceRules curRules = CompanionBalancePolicy.Resolve(_config);
            string cfgBal = (_config.BalanceMode.Value ?? "auto").Trim().ToLowerInvariant();
            Transform balRow = AddRow(c2, 30f);
            AddText(balRow, Loc.F("平衡档位 ({0}人)", "Balance ({0}P)", curRules.PlayerCount), 14.5f, ColTextMain, flexWidth: true);
            AddChip(balRow, Loc.T("自动", "Auto"), cfgBal == "auto", () => { PlayClickSfx(); _config.BalanceMode.Value = "auto"; RebuildBodyPreserveScroll(); });
            AddChip(balRow, Loc.T("单人", "Solo"), cfgBal == "solo_partner", () => { PlayClickSfx(); _config.BalanceMode.Value = "solo_partner"; RebuildBodyPreserveScroll(); });
            AddChip(balRow, Loc.T("多人", "Co-op"), cfgBal == "coop_balanced", () => { PlayClickSfx(); _config.BalanceMode.Value = "coop_balanced"; RebuildBodyPreserveScroll(); });
            AddChip(balRow, Loc.T("纯伴游", "Banter"), cfgBal == "banter_companion", () => { PlayClickSfx(); _config.BalanceMode.Value = "banter_companion"; RebuildBodyPreserveScroll(); });

            if (cfgBal == "auto" || cfgBal == "coop_balanced" || curRules.Profile == CompanionBalanceProfile.CoopBalanced)
            {
                float curReach = CompanionBalancePolicy.ResolveCoopHandPlacedReachMeters(_config);
                AddSliderRow(c2, Loc.T("多人手放距离", "Co-op Reach"), curReach,
                    CompanionBalancePolicy.MinCoopHandPlacedReachMeters,
                    CompanionBalancePolicy.MaxCoopHandPlacedReachMeters,
                    v => $"{Mathf.Round(v * 2f) * 0.5f:0.#}m",
                    v => _config.CoopHandPlacedReachMeters.Value = Mathf.Clamp(Mathf.Round(v * 2f) * 0.5f, CompanionBalancePolicy.MinCoopHandPlacedReachMeters, CompanionBalancePolicy.MaxCoopHandPlacedReachMeters),
                    () => { _config.CoopHandPlacedReachMeters.Value = CompanionBalancePolicy.DefaultCoopHandPlacedReachMeters; RebuildBodyPreserveScroll(); });
            }

            HugAssistRules hugRules = CompanionBalancePolicy.ResolveHugAssist(_config);
            Transform hugTierRow = AddRow(c2, 30f);
            AddText(hugTierRow, Loc.T("贴贴强度", "Hug Balance"), 14.5f, ColTextMain, flexWidth: true);
            AddChip(hugTierRow, Loc.T("原版还原", "Vanilla"), hugRules.Tier == HugAssistTier.Vanilla, () => { PlayClickSfx(); _config.HugAssistTier.Value = "vanilla"; RebuildBodyPreserveScroll(); });
            AddChip(hugTierRow, Loc.T("均衡探索", "Balanced"), hugRules.Tier == HugAssistTier.Balanced, () => { PlayClickSfx(); _config.HugAssistTier.Value = "balanced"; RebuildBodyPreserveScroll(); });
            AddChip(hugTierRow, Loc.T("轻松休闲", "Casual"), hugRules.Tier == HugAssistTier.Casual, () => { PlayClickSfx(); _config.HugAssistTier.Value = "casual"; RebuildBodyPreserveScroll(); });

            AddToggleRow(c2, Loc.T("攀爬「拉一把」协作", "Climbing Helping Hand"), _config.EnableHelpingHand.Value, null, v => { _config.EnableHelpingHand.Value = v; RebuildBodyPreserveScroll(); });
            if (_config.EnableHelpingHand.Value)
            {
                HelpingHandTier hhTier = CompanionBalancePolicy.ResolveHelpingHandTier(_config);
                Transform hhTierRow = AddRow(c2, 30f);
                AddText(hhTierRow, Loc.T("拉一把强度", "Hand Balance"), 14.5f, ColTextMain, flexWidth: true);
                AddChip(hhTierRow, Loc.T("严苛挑战", "Strict"), hhTier == HelpingHandTier.Strict, () => { PlayClickSfx(); _config.HelpingHandTier.Value = "strict"; RebuildBodyPreserveScroll(); });
                AddChip(hhTierRow, Loc.T("均衡探索", "Balanced"), hhTier == HelpingHandTier.Balanced, () => { PlayClickSfx(); _config.HelpingHandTier.Value = "balanced"; RebuildBodyPreserveScroll(); });
                AddChip(hhTierRow, Loc.T("轻松搭档", "Relaxed"), hhTier == HelpingHandTier.Relaxed, () => { PlayClickSfx(); _config.HelpingHandTier.Value = "relaxed"; RebuildBodyPreserveScroll(); });

                if (cfgBal == "auto" || cfgBal == "coop_balanced" || curRules.Profile == CompanionBalanceProfile.CoopBalanced)
                {
                    CoopHelpingHandMode coopHh = CompanionBalancePolicy.ResolveCoopHelpingHandMode(_config);
                    Transform coopHhRow = AddRow(c2, 30f);
                    AddText(coopHhRow, Loc.T("多人拉一把", "Co-op Hand"), 14.5f, ColTextMain, flexWidth: true);
                    AddChip(coopHhRow, Loc.T("落单救急", "Stranded"), coopHh == CoopHelpingHandMode.Stranded, () => { PlayClickSfx(); _config.CoopHelpingHandMode.Value = "stranded"; RebuildBodyPreserveScroll(); });
                    AddChip(coopHhRow, Loc.T("仅陷阱脱困", "Trap Only"), coopHh == CoopHelpingHandMode.TrapOnly, () => { PlayClickSfx(); _config.CoopHelpingHandMode.Value = "trap_only"; RebuildBodyPreserveScroll(); });
                    AddChip(coopHhRow, Loc.T("多人关闭", "Off"), coopHh == CoopHelpingHandMode.Off, () => { PlayClickSfx(); _config.CoopHelpingHandMode.Value = "off"; RebuildBodyPreserveScroll(); });

                    if (coopHh == CoopHelpingHandMode.Stranded)
                    {
                        float curYield = CompanionBalancePolicy.ResolveCoopHelpingHandYieldMeters(_config);
                        AddSliderRow(c2, Loc.T("多人落单半径", "Co-op Yield Dist"), curYield,
                            CompanionBalancePolicy.MinCoopHelpingHandYieldMeters,
                            CompanionBalancePolicy.MaxCoopHelpingHandYieldMeters,
                            v => $"{Mathf.Round(v):0}m",
                            v => _config.CoopHelpingHandYieldMeters.Value = Mathf.Clamp(Mathf.Round(v), CompanionBalancePolicy.MinCoopHelpingHandYieldMeters, CompanionBalancePolicy.MaxCoopHelpingHandYieldMeters),
                            () => { _config.CoopHelpingHandYieldMeters.Value = CompanionBalancePolicy.DefaultCoopHelpingHandYieldMeters; RebuildBodyPreserveScroll(); });
                    }
                }
            }

            AddRule(c2);
            AddToggleRow(c2, Loc.T("动态左右侧停靠", "Dynamic Left/Right Side"), _config.DynamicSide.Value, null, v => { _config.DynamicSide.Value = v; RebuildBodyPreserveScroll(); });
            AddToggleRow(c2, Loc.T("中键标记飞行", "Ping Flight"), _config.EnablePingFly.Value, null, v => { _config.EnablePingFly.Value = v; RebuildBodyPreserveScroll(); });
            if (_config.EnablePingFly.Value)
            {
                AddSliderRow(c2, Loc.T("标记牵引上限", "Ping Range"), Mathf.Clamp(_config.PingMaxDistance.Value, 8f, 45f), 8f, 45f,
                    v => $"{Mathf.Round(v):0}m", v => _config.PingMaxDistance.Value = Mathf.Round(v),
                    () => { _config.PingMaxDistance.Value = 22f; RebuildBodyPreserveScroll(); });
            }
            AddToggleRow(c2, Loc.T("气泡深度遮挡与环境光", "World-Depth Bubbles"), _config.BubbleWorldDepthMode.Value, null, v => { _config.BubbleWorldDepthMode.Value = v; RebuildBodyPreserveScroll(); });
            AddToggleRow(c2, Loc.T("双向受击物理反应", "Hit Reactions"), _config.EnableCompanionHitReaction.Value, null, v => { _config.EnableCompanionHitReaction.Value = v; RebuildBodyPreserveScroll(); });

            string mMode = (_config.MischiefMode.Value ?? "playful").Trim().ToLowerInvariant();
            Transform misRow = AddRow(c2, 30f);
            AddText(misRow, Loc.T("整活尺度", "Mischief"), 14.5f, ColTextMain, flexWidth: true);
            AddChip(misRow, Loc.T("关闭", "Off"), mMode == "off", () => { PlayClickSfx(); _config.MischiefMode.Value = "off"; RebuildBodyPreserveScroll(); });
            AddChip(misRow, Loc.T("轻度", "Playful"), mMode != "off" && mMode != "chaotic", () => { PlayClickSfx(); _config.MischiefMode.Value = "playful"; RebuildBodyPreserveScroll(); });
            AddChip(misRow, Loc.T("混乱", "Chaotic"), mMode == "chaotic", () => { PlayClickSfx(); _config.MischiefMode.Value = "chaotic"; RebuildBodyPreserveScroll(); });

            if (mMode != "off")
            {
                float curPrankCd = Mathf.Clamp(_config.PrankThrowCooldownSec.Value, 0f, 90f);
                AddSliderRow(c2, Loc.T("使坏冷却", "Prank CD"), curPrankCd, 0f, 90f,
                    v => v < 0.8f ? Loc.T("关闭", "Off") : $"{Mathf.Round(v):0}s",
                    v => _config.PrankThrowCooldownSec.Value = v < 0.8f ? 0f : Mathf.Round(v),
                    () => { _config.PrankThrowCooldownSec.Value = 0f; RebuildBodyPreserveScroll(); });
                AddToggleRow(c2, Loc.T("出手后清除使坏备忘", "Clear Prank Memo on Throw"), _config.AutoClearPrankWatchOnThrow.Value, null, v => { _config.AutoClearPrankWatchOnThrow.Value = v; RebuildBodyPreserveScroll(); });
            }
        }

        // ======================== Tab 2：语音与联机 ========================

        private void BuildVoiceAndCoopTab(Transform root)
        {
            Transform c1 = AddCard(root, Loc.T("联机与发声", "Co-op & Voice Output"));
            AddToggleRow(c1, Loc.T("Photon 联机同步", "Photon Sync"), _config.EnablePhotonSync.Value, null, v => { _config.EnablePhotonSync.Value = v; RebuildBodyPreserveScroll(); });
            AddToggleRow(c1, Loc.T("伴侣 3D 语音发声", "3D Voice Output"), _config.EnableVoiceOutput.Value, null, v => { _config.EnableVoiceOutput.Value = v; RebuildBodyPreserveScroll(); });
            if (_config.EnableVoiceOutput.Value)
            {
                AddSliderRow(c1, Loc.T("发声音量", "Voice Volume"), _config.VoiceOutputVolume.Value, 0f, 1f,
                    v => $"{Mathf.RoundToInt(v * 100f)}%", v => _config.VoiceOutputVolume.Value = (float)Math.Round(v, 2));
            }

            Transform c2 = AddCard(root, Loc.T("语音识别与按键通话", "Voice STT & Push-to-Talk"));
            AddToggleRow(c2, Loc.T("启用语音识别与按键通话", "Enable Voice STT & PTT"), _config.EnableVoiceCapture.Value, null, v => { _config.EnableVoiceCapture.Value = v; RebuildBodyPreserveScroll(); });
            if (_config.EnableVoiceCapture.Value)
            {
                string curScope = (_config.VoiceCaptureScope.Value ?? "all").Trim().ToLowerInvariant();
                Transform scopeRow = AddRow(c2, 30f);
                AddText(scopeRow, Loc.T("采音范围", "Capture Scope"), 14.5f, ColTextMain, flexWidth: true);
                AddChip(scopeRow, Loc.T("全部", "All"), curScope == "all", () => { PlayClickSfx(); _config.VoiceCaptureScope.Value = "all"; RebuildBodyPreserveScroll(); });
                AddChip(scopeRow, Loc.T("队友", "Allies"), curScope == "teammates", () => { PlayClickSfx(); _config.VoiceCaptureScope.Value = "teammates"; RebuildBodyPreserveScroll(); });
                AddChip(scopeRow, Loc.T("仅自己", "Self"), curScope == "player", () => { PlayClickSfx(); _config.VoiceCaptureScope.Value = "player"; RebuildBodyPreserveScroll(); });

                if (curScope != "player")
                {
                    float curMaxDist = _config.TeammateVoiceMaxDistance.Value;
                    Transform rangeRow = AddRow(c2, 30f);
                    AddText(rangeRow, Loc.T("队友听距上限", "Ally Voice Range"), 14.5f, ColTextMain, flexWidth: true);
                    AddChip(rangeRow, "35m", curMaxDist >= 30f && curMaxDist <= 42f, () => { PlayClickSfx(); _config.TeammateVoiceMaxDistance.Value = 35f; RebuildBodyPreserveScroll(); });
                    AddChip(rangeRow, "50m", curMaxDist > 42f && curMaxDist <= 65f, () => { PlayClickSfx(); _config.TeammateVoiceMaxDistance.Value = 50f; RebuildBodyPreserveScroll(); });
                    AddChip(rangeRow, "80m", curMaxDist > 65f, () => { PlayClickSfx(); _config.TeammateVoiceMaxDistance.Value = 80f; RebuildBodyPreserveScroll(); });
                    AddChip(rangeRow, Loc.T("原版", "Vanilla"), curMaxDist <= 0.5f, () => { PlayClickSfx(); _config.TeammateVoiceMaxDistance.Value = 0f; RebuildBodyPreserveScroll(); });

                    int curCap = Mathf.Clamp(_config.MaxActiveTeammateVoiceTracks.Value, 1, 12);
                    Transform capRow = AddRow(c2, 30f);
                    AddText(capRow, Loc.T("同时监听上限", "Max Ally Tracks"), 14.5f, ColTextMain, flexWidth: true);
                    AddChip(capRow, Loc.T("4人", "4"), curCap <= 4, () => { PlayClickSfx(); _config.MaxActiveTeammateVoiceTracks.Value = 4; RebuildBodyPreserveScroll(); });
                    AddChip(capRow, Loc.T("6人", "6"), curCap >= 5 && curCap <= 7, () => { PlayClickSfx(); _config.MaxActiveTeammateVoiceTracks.Value = 6; RebuildBodyPreserveScroll(); });
                    AddChip(capRow, Loc.T("10人", "10"), curCap >= 8, () => { PlayClickSfx(); _config.MaxActiveTeammateVoiceTracks.Value = 10; RebuildBodyPreserveScroll(); });
                }

                string curPtwRaw = (_config.VoicePushToWakeKey.Value ?? "Mouse5").Trim();
                KeyCode parsedPtw = InputKeyHelper.ParseKey(curPtwRaw, KeyCode.None);
                bool ptwBound = parsedPtw != KeyCode.None;
                string ptwDisplay = ptwBound ? InputKeyHelper.FormatKeyName(parsedPtw) : Loc.T("未绑定", "Unbound");
                AddKeybindRow(
                    c2,
                    Loc.T("按键通话键", "PTT Key"),
                    Loc.T("按住录音识别，松开直接发给伴侣", "Hold to speak, release to send to companion"),
                    ptwDisplay,
                    isCapturing: _keyCaptureMode == 3,
                    capturePrompt: Loc.T("请按任意键...", "Press key..."),
                    onStartCapture: () => { _keyCaptureMode = _keyCaptureMode == 3 ? 0 : 3; RebuildBodyPreserveScroll(); },
                    secondaryLabel: ptwBound ? Loc.T("解绑", "Clear") : Loc.T("默认", "Default"),
                    secondaryInteractable: true,
                    onSecondaryClick: () =>
                    {
                        _keyCaptureMode = 0;
                        _config.VoicePushToWakeKey.Value = ptwBound ? "None" : "Mouse5";
                        RebuildBodyPreserveScroll();
                    },
                    isUnbound: !ptwBound);

                _liveVoiceStatusText = AddText(c2, string.Empty, 12.5f, ColTextMuted);
            }
        }

        // ======================== Tab 3：离线与连接 ========================

        private void BuildOfflineAndBridgeTab(Transform root)
        {
            // 卡片 1：离线独立行为
            Transform c1 = AddCard(root, Loc.T("离线独立行为", "Offline Standalone"));
            AddToggleRow(c1, Loc.T("双标使用包内道具", "Double-Ping to Use Item"), _config.OfflineDoublePingUse.Value, null, v => { _config.OfflineDoublePingUse.Value = v; RebuildBodyPreserveScroll(); });
            AddToggleRow(c1, Loc.T("离线自动照料", "Offline Auto-Care"), _config.EnableOfflineAutoAid.Value, null, v => { _config.EnableOfflineAutoAid.Value = v; RebuildBodyPreserveScroll(); });
            if (_config.EnableOfflineAutoAid.Value)
            {
                AddToggleRow(c1, Loc.T("  零浪费自动喂食", "  Auto-Food"), _config.OfflineAutoFood.Value, null, v => { _config.OfflineAutoFood.Value = v; RebuildBodyPreserveScroll(); });
                AddToggleRow(c1, Loc.T("  智能自动医疗", "  Auto-Medical"), _config.OfflineAutoMedical.Value, null, v => { _config.OfflineAutoMedical.Value = v; RebuildBodyPreserveScroll(); });
                AddToggleRow(c1, Loc.T("  攀爬空体力补给", "  Climb Stamina Aid"), _config.OfflineAutoStamina.Value, null, v => { _config.OfflineAutoStamina.Value = v; RebuildBodyPreserveScroll(); });
                AddToggleRow(c1, Loc.T("  自动拔除黏附物", "  Auto-Pluck Hazards"), _config.OfflineAutoPluck.Value, null, v => { _config.OfflineAutoPluck.Value = v; RebuildBodyPreserveScroll(); });
                AddToggleRow(c1, Loc.T("  暗处自动开关提灯", "  Auto Lantern"), _config.OfflineAutoLantern.Value, null, v => { _config.OfflineAutoLantern.Value = v; RebuildBodyPreserveScroll(); });
            }

            string offPrank = (_config.OfflinePrankRetaliate.Value ?? "retaliate_only").Trim().ToLowerInvariant();
            Transform offPrankRow = AddRow(c1, 30f);
            AddText(offPrankRow, Loc.T("离线打闹", "Offline Prank"), 14.5f, ColTextMain, flexWidth: true);
            AddChip(offPrankRow, Loc.T("关闭", "Off"), offPrank == "off", () => { PlayClickSfx(); _config.OfflinePrankRetaliate.Value = "off"; RebuildBodyPreserveScroll(); });
            AddChip(offPrankRow, Loc.T("仅反击", "Retaliate"), offPrank != "off" && offPrank != "playful_auto", () => { PlayClickSfx(); _config.OfflinePrankRetaliate.Value = "retaliate_only"; RebuildBodyPreserveScroll(); });
            AddChip(offPrankRow, Loc.T("自动玩闹", "Auto"), offPrank == "playful_auto", () => { PlayClickSfx(); _config.OfflinePrankRetaliate.Value = "playful_auto"; RebuildBodyPreserveScroll(); });

            AddToggleRow(c1, Loc.T("离线自动岩台拉一把与脱困", "Auto Helping Hand & Unstick"), _config.OfflineAutoHelpingHand.Value, null, v => { _config.OfflineAutoHelpingHand.Value = v; RebuildBodyPreserveScroll(); });
            AddToggleRow(c1, Loc.T("高空致死自动抓手", "Auto Grip Rescue"), _config.OfflineAutoGripRescue.Value, null, v => { _config.OfflineAutoGripRescue.Value = v; RebuildBodyPreserveScroll(); });
            AddToggleRow(c1, Loc.T("真性死亡自动牺牲复活", "Auto Sacrifice Revive"), _config.OfflineAutoSacrificeRevive.Value, null, v => { _config.OfflineAutoSacrificeRevive.Value = v; RebuildBodyPreserveScroll(); });
            AddToggleRow(c1, Loc.T("离线内置提示气泡", "Offline Bubbles"), _config.EnableOfflineBubbles.Value, null, v => { _config.EnableOfflineBubbles.Value = v; RebuildBodyPreserveScroll(); });

            // 卡片 2：Coopanion 本地桥接与多开选择
            LocalBridgeServer bridge = _bridgeGetter != null ? _bridgeGetter() : null;
            bool masterEnabled = _config.Enabled.Value;
            RefreshDiscoveredWorlds(force: false);

            Transform cBridge = AddCard(root, Loc.T("Coopanion 本地连接", "Coopanion Bridge"), hdr =>
            {
                AddButton(hdr, Loc.T("刷新发现", "Scan"), ColBtnSec, ColTextMain, () =>
                {
                    PlayClickSfx();
                    RefreshDiscoveredWorlds(force: true);
                    RebuildBodyPreserveScroll();
                }, width: 82f, height: 24f);
            });

            if (!masterEnabled)
                AddBanner(cBridge, 1, Loc.T("本机伴侣已关闭", "Companion Disabled"), Loc.T("请返回机场后，在左侧顶部「本机伴侣总开关」处开启。", "Re-enable via the Master switch at top-left (Airport only)."));
            else if (bridge == null)
                AddBanner(cBridge, 2, Loc.T("桥接未初始化", "Not Initialized"), "BepInEx/LogOutput.log");
            else if (!string.IsNullOrEmpty(bridge.LastStartupError))
                AddBanner(cBridge, 2, Loc.T("启动失败", "Startup Error"), bridge.LastStartupError);
            else if (bridge.ClientCount > 0)
            {
                string shiftNote = bridge.PortAutoShifted
                    ? Loc.F("  |  已从 {0} 顺延", "  |  shifted from {0}", bridge.ConfiguredPort)
                    : string.Empty;
                AddBanner(cBridge, 0, Loc.F("已连接本地 Coopanion ({0})", "Connected ({0})", bridge.ClientCount),
                    $"{bridge.WebSocketUrl}{shiftNote}");
            }
            else if (bridge.IsListening)
            {
                string waitDetail = bridge.PortAutoShifted
                    ? Loc.F("{0}  |  默认端口 {1} 被占用，已自动顺延", "{0}  |  Auto-shifted from busy port {1}", bridge.WebSocketUrl, bridge.ConfiguredPort)
                    : bridge.WebSocketUrl;
                AddBanner(cBridge, 1, Loc.T("等待 Coopanion 连入", "Waiting for Coopanion"), waitDetail);
            }
            else
                AddBanner(cBridge, 2, Loc.T("监听已停止", "Bridge Stopped"), Loc.T("请点击下方保存并重启。", "Click Save & Restart below."));

            if (masterEnabled && bridge != null && !string.IsNullOrEmpty(bridge.LastAuthError))
                AddBanner(cBridge, 2, Loc.F("鉴权拦截 ({0})", "Auth Rejected ({0})", bridge.AuthRejectionCount), bridge.LastAuthError);

            if (_discoveredWorlds == null || _discoveredWorlds.Count == 0)
            {
                AddText(cBridge, Loc.T(
                    "暂未发现运行中的本地 PEAK World。启动 Coopanion 并启用 cortico-world-peak 后点击「刷新发现」即可一键连接。",
                    "No running local PEAK Worlds found. Launch Coopanion with cortico-world-peak enabled, then click Scan."), 12.5f, ColTextMuted);
            }
            else
            {
                for (int i = 0; i < _discoveredWorlds.Count; i++)
                {
                    DiscoveredLocalWorld w = _discoveredWorlds[i];
                    bool isCurrentPort = bridge != null && bridge.IsListening && bridge.Port == w.Port;
                    bool isCurrentConnected = isCurrentPort && bridge.ClientCount > 0;
                    string statusTag;
                    Color statusCol;
                    if (isCurrentConnected)
                    {
                        statusTag = Loc.T("当前已连", "Connected");
                        statusCol = Hex("#8FE0AE");
                    }
                    else if (w.Paused)
                    {
                        statusTag = Loc.T("已手动断开", "Paused");
                        statusCol = ColTextMuted;
                    }
                    else if (isCurrentPort)
                    {
                        statusTag = Loc.T("当前端口", "Current");
                        statusCol = ColAccentGold;
                    }
                    else if (w.Connected)
                    {
                        statusTag = Loc.T("已连其他窗口", "Busy");
                        statusCol = ColTextMuted;
                    }
                    else
                    {
                        statusTag = Loc.T("等待连接", "Ready");
                        statusCol = Hex("#8FE0AE");
                    }

                    string shiftTag = w.Port != w.ConfiguredPort
                        ? Loc.F(" (顺延自 {0})", " (shifted from {0})", w.ConfiguredPort)
                        : string.Empty;

                    Transform wRow = AddRow(cBridge, 34f);
                    AddText(wRow, $"{w.CompanionName}  <color=#9BB0BA>{w.Host}:{w.Port}{shiftTag}</color>", 13.5f, ColTextMain, flexWidth: true);
                    TextMeshProUGUI stTxt = AddText(wRow, statusTag, 12.5f, statusCol, prefWidth: 88f);
                    stTxt.alignment = TextAlignmentOptions.MidlineRight;

                    DiscoveredLocalWorld captured = w;
                    string btnLabel = isCurrentConnected ? Loc.T("当前", "Active") : Loc.T("连接此实体", "Connect");
                    Color btnBg = isCurrentConnected ? ColBtnSec : (w.Paused ? ColBtnSec : ColAccentGreen);
                    Color btnFg = isCurrentConnected || w.Paused ? ColTextMuted : Color.white;
                    AddButton(wRow, btnLabel, btnBg, btnFg, () =>
                    {
                        PlayClickSfx();
                        ConnectToDiscoveredWorld(captured);
                        RefreshChrome();
                        RebuildBodyPreserveScroll();
                    }, width: 92f, height: 26f, interactable: masterEnabled && !isCurrentConnected);
                }
            }

            AddRule(cBridge);
            Transform ep1 = AddRow(cBridge, 32f);
            AddText(ep1, "Host", 14f, ColTextMain, prefWidth: 52f);
            AddInputField(ep1, _hostDraft, 32, 180f, s => _hostDraft = s);
            AddText(ep1, Loc.T("端口", "Port"), 14f, ColTextMain, prefWidth: 46f);
            AddInputField(ep1, _portDraft, 8, 96f, s => _portDraft = s);
            AddButton(ep1, Loc.T("默认 18765", "Default"), ColBtnSec, ColTextMain, () =>
            {
                PlayClickSfx();
                _hostDraft = "127.0.0.1";
                _portDraft = "18765";
                ApplyBridgeSettingsAndRestart(allowFallback: true);
                RefreshDiscoveredWorlds(force: true);
                RefreshChrome();
                RebuildBodyPreserveScroll();
            }, width: 92f, height: 28f, interactable: masterEnabled);
            if (bridge != null)
            {
                AddButton(ep1, Loc.T("复制地址", "Copy URL"), ColBtnSec, ColTextMain, () =>
                {
                    PlayClickSfx();
                    GUIUtility.systemCopyBuffer = bridge.WebSocketUrl;
                    _bridgeNotice = Loc.F("已复制: {0}", "Copied: {0}", bridge.WebSocketUrl);
                    RebuildBodyPreserveScroll();
                }, width: 84f, height: 28f);
            }
            AddFlexibleSpacer(ep1);

            Transform ep2 = AddRow(cBridge, 32f);
            AddText(ep2, "Token", 14f, ColTextMain, prefWidth: 52f);
            AddInputField(ep2, _tokenDraft, 64, -1f, s => _tokenDraft = s);
            AddButton(ep2, Loc.T("保存并重启", "Save & Restart"), ColAccentGold, Hex("#1A1610"), () =>
            {
                PlayClickSfx();
                ApplyBridgeSettingsAndRestart(allowFallback: true);
                RefreshDiscoveredWorlds(force: true);
                RefreshChrome();
                RebuildBodyPreserveScroll();
            }, width: 118f, height: 30f, interactable: masterEnabled);

            if (!string.IsNullOrEmpty(_bridgeNotice))
            {
                AddText(cBridge, _bridgeNotice, 12.5f, Hex("#C7D8CE"));
            }
        }

        // ======================== 严格定宽定高 uGUI 构建器 ========================

        private Transform AddCard(Transform parent, string title, Action<Transform> headerRightBuilder = null)
        {
            GameObject card = new GameObject("Card");
            card.transform.SetParent(parent, false);
            Image bg = card.AddComponent<Image>();
            bg.sprite = _roundedSprite;
            bg.type = Image.Type.Sliced;
            bg.color = ColCardBg;

            Outline o = card.AddComponent<Outline>();
            o.effectColor = ColCardBorder;
            o.effectDistance = new Vector2(1f, -1f);

            VerticalLayoutGroup v = card.AddComponent<VerticalLayoutGroup>();
            v.padding = new RectOffset(16, 16, 12, 12);
            v.spacing = 8f;
            v.childControlWidth = true;
            v.childControlHeight = true;
            v.childForceExpandWidth = true;
            v.childForceExpandHeight = false;

            if (!string.IsNullOrEmpty(title) || headerRightBuilder != null)
            {
                if (headerRightBuilder != null)
                {
                    Transform hdrRow = AddRow(card.transform, 26f);
                    AddText(hdrRow, title ?? string.Empty, 15.5f, ColAccentGold, flexWidth: true);
                    headerRightBuilder(hdrRow);
                }
                else
                {
                    AddText(card.transform, title, 15.5f, ColAccentGold);
                }
            }
            return card.transform;
        }

        private void AddBanner(Transform parent, int level, string title, string body)
        {
            Color bgCol = level == 0 ? ColOkBg : (level == 1 ? ColWarnBg : ColErrBg);
            Color fgCol = level == 0 ? Hex("#8FE0AE") : (level == 1 ? ColAccentGold : Hex("#F4978E"));

            GameObject go = new GameObject("Banner");
            go.transform.SetParent(parent, false);
            Image bg = go.AddComponent<Image>();
            bg.sprite = _roundedSprite;
            bg.type = Image.Type.Sliced;
            bg.color = bgCol;

            VerticalLayoutGroup v = go.AddComponent<VerticalLayoutGroup>();
            v.padding = new RectOffset(12, 12, 8, 8);
            v.spacing = 2f;
            v.childControlWidth = true;
            v.childControlHeight = true;
            v.childForceExpandWidth = true;
            v.childForceExpandHeight = false;

            AddText(go.transform, title, 14f, fgCol);
            if (!string.IsNullOrEmpty(body))
                AddText(go.transform, body, 12.5f, ColTextMain);
        }

        private Transform AddRow(Transform parent, float height = 30f)
        {
            GameObject row = new GameObject("Row");
            row.transform.SetParent(parent, false);
            LayoutElement le = row.AddComponent<LayoutElement>();
            le.minHeight = height;
            le.preferredHeight = height;
            le.flexibleHeight = 0f;

            HorizontalLayoutGroup h = row.AddComponent<HorizontalLayoutGroup>();
            h.spacing = 6f;
            h.childAlignment = TextAnchor.MiddleLeft;
            h.childControlWidth = true;
            h.childControlHeight = true;
            h.childForceExpandWidth = false;
            h.childForceExpandHeight = false;
            return row.transform;
        }

        private TextMeshProUGUI AddText(Transform parent, string text, float fontSize, Color color, bool useTitleFont = false, float prefWidth = -1f, bool flexWidth = false)
        {
            GameObject go = new GameObject("Label");
            go.transform.SetParent(parent, false);
            TextMeshProUGUI tmp = go.AddComponent<TextMeshProUGUI>();
            TMP_FontAsset f = useTitleFont ? _titleFont : _bodyFont;
            if (f != null) tmp.font = f;
            tmp.text = text ?? string.Empty;
            tmp.fontSize = fontSize;
            tmp.color = color;
            tmp.fontStyle = FontStyles.Normal; // 严禁在小字上强叠 Bold 导致笔画发糊
            tmp.textWrappingMode = TextWrappingModes.Normal;
            tmp.richText = true;
            tmp.raycastTarget = false;

            if (prefWidth > 0f || flexWidth)
            {
                LayoutElement le = go.AddComponent<LayoutElement>();
                if (prefWidth > 0f)
                {
                    le.minWidth = prefWidth;
                    le.preferredWidth = prefWidth;
                    le.flexibleWidth = 0f;
                }
                else if (flexWidth)
                {
                    le.flexibleWidth = 1f;
                }
            }
            return tmp;
        }

        private Button AddButton(Transform parent, string label, Color bgColor, Color textColor, Action onClick, float width = -1f, float height = 28f, bool interactable = true)
        {
            GameObject go = new GameObject("Button");
            go.transform.SetParent(parent, false);

            LayoutElement le = go.AddComponent<LayoutElement>();
            le.minHeight = height;
            le.preferredHeight = height;
            le.flexibleHeight = 0f;
            le.flexibleWidth = 0f; // 关键：杜绝 HorizontalLayoutGroup 把定宽按钮横向拉伸！
            if (width > 0f)
            {
                le.minWidth = width;
                le.preferredWidth = width;
            }

            Image img = go.AddComponent<Image>();
            img.sprite = _roundedSprite;
            img.type = Image.Type.Sliced;
            img.color = bgColor;

            Button btn = go.AddComponent<Button>();
            btn.targetGraphic = img;
            btn.interactable = interactable;
            ColorBlock cb = btn.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(1.12f, 1.12f, 1.12f, 1f);
            cb.pressedColor = new Color(0.86f, 0.86f, 0.86f, 1f);
            cb.disabledColor = new Color(0.55f, 0.55f, 0.55f, 0.52f);
            cb.fadeDuration = 0f; // 零渐变时长：彻底杜绝禁用按钮重绘时闪现高亮
            btn.colors = cb;
            if (onClick != null) btn.onClick.AddListener(() => onClick());

            HorizontalLayoutGroup pad = go.AddComponent<HorizontalLayoutGroup>();
            pad.padding = new RectOffset(10, 10, 2, 2);
            pad.childAlignment = TextAnchor.MiddleCenter;
            pad.childControlWidth = true;
            pad.childControlHeight = true;
            pad.childForceExpandWidth = false;
            pad.childForceExpandHeight = false;

            TextMeshProUGUI tmp = AddText(go.transform, label, 13.5f, textColor);
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            return btn;
        }

        private void AddChip(Transform parent, string label, bool active, Action onClick)
        {
            AddButton(parent, label, active ? ColAccentGreen : ColChipOff, active ? Color.white : ColTextMuted, onClick, width: -1f, height: 28f);
        }

        private void AddKeybindRow(
            Transform parent,
            string label,
            string hint,
            string currentDisplay,
            bool isCapturing,
            string capturePrompt,
            Action onStartCapture,
            string secondaryLabel = null,
            bool secondaryInteractable = true,
            Action onSecondaryClick = null,
            bool isUnbound = false)
        {
            Transform row = AddRow(parent, string.IsNullOrEmpty(hint) ? 32f : 42f);

            if (string.IsNullOrEmpty(hint))
            {
                AddText(row, label, 14.5f, ColTextMain, flexWidth: true);
            }
            else
            {
                GameObject col = new GameObject("KeybindLbl");
                col.transform.SetParent(row, false);
                LayoutElement le = col.AddComponent<LayoutElement>();
                le.flexibleWidth = 1f;
                VerticalLayoutGroup v = col.AddComponent<VerticalLayoutGroup>();
                v.spacing = 1f;
                v.childControlWidth = true;
                v.childControlHeight = true;
                v.childForceExpandWidth = true;
                v.childForceExpandHeight = false;
                AddText(col.transform, label, 14.5f, ColTextMain);
                AddText(col.transform, hint, 11.5f, ColTextMuted);
            }

            // 独立暗色凹陷键帽控件（与普通绿色选项芯片彻底区分，点击即录键）
            GameObject keyGo = new GameObject("KeycapButton");
            keyGo.transform.SetParent(row, false);
            LayoutElement kle = keyGo.AddComponent<LayoutElement>();
            kle.minWidth = 134f;
            kle.preferredWidth = 134f;
            kle.flexibleWidth = 0f;
            kle.minHeight = 30f;
            kle.preferredHeight = 30f;
            kle.flexibleHeight = 0f;

            Image kImg = keyGo.AddComponent<Image>();
            kImg.sprite = _roundedSprite;
            kImg.type = Image.Type.Sliced;
            kImg.color = isCapturing ? ColAccentGold : ColKeycapBg;

            Outline kOutline = keyGo.AddComponent<Outline>();
            kOutline.effectColor = isCapturing ? ColAccentGold : ColKeycapBorder;
            kOutline.effectDistance = new Vector2(1.2f, -1.2f);

            Button kBtn = keyGo.AddComponent<Button>();
            kBtn.targetGraphic = kImg;
            ColorBlock kcb = kBtn.colors;
            kcb.normalColor = Color.white;
            kcb.highlightedColor = new Color(1.16f, 1.16f, 1.16f, 1f);
            kcb.pressedColor = new Color(0.88f, 0.88f, 0.88f, 1f);
            kcb.fadeDuration = 0f;
            kBtn.colors = kcb;
            kBtn.onClick.AddListener(() =>
            {
                PlayClickSfx();
                onStartCapture?.Invoke();
            });

            HorizontalLayoutGroup kPad = keyGo.AddComponent<HorizontalLayoutGroup>();
            kPad.padding = new RectOffset(10, 10, 2, 2);
            kPad.childAlignment = TextAnchor.MiddleCenter;
            kPad.childControlWidth = true;
            kPad.childControlHeight = true;
            kPad.childForceExpandWidth = false;
            kPad.childForceExpandHeight = false;

            string keyText = isCapturing ? capturePrompt : currentDisplay;
            Color keyTextColor = isCapturing ? Hex("#1A1610") : (isUnbound ? ColTextMuted : ColTextMain);
            TextMeshProUGUI kTmp = AddText(keyGo.transform, keyText, 13.5f, keyTextColor);
            kTmp.alignment = TextAlignmentOptions.Center;
            kTmp.textWrappingMode = TextWrappingModes.NoWrap;

            if (!string.IsNullOrEmpty(secondaryLabel))
            {
                AddButton(
                    row,
                    secondaryLabel,
                    ColBtnSec,
                    secondaryInteractable ? ColTextMain : ColTextMuted,
                    () =>
                    {
                        PlayClickSfx();
                        onSecondaryClick?.Invoke();
                    },
                    width: 58f,
                    height: 28f,
                    interactable: secondaryInteractable);
            }
        }

        private void AddToggleRow(Transform parent, string label, bool value, string hint, Action<bool> onChanged)
        {
            Transform row = AddRow(parent, string.IsNullOrEmpty(hint) ? 30f : 42f);

            if (string.IsNullOrEmpty(hint))
            {
                AddText(row, label, 14.5f, ColTextMain, flexWidth: true);
            }
            else
            {
                GameObject col = new GameObject("ToggleLbl");
                col.transform.SetParent(row, false);
                LayoutElement le = col.AddComponent<LayoutElement>();
                le.flexibleWidth = 1f;
                VerticalLayoutGroup v = col.AddComponent<VerticalLayoutGroup>();
                v.spacing = 1f;
                v.childControlWidth = true;
                v.childControlHeight = true;
                v.childForceExpandWidth = true;
                v.childForceExpandHeight = false;
                AddText(col.transform, label, 14.5f, ColTextMain);
                AddText(col.transform, hint, 12f, ColTextMuted);
            }

            AddButton(row, value ? Loc.T("开启", "ON") : Loc.T("关闭", "OFF"),
                value ? ColAccentGreen : ColBtnSec,
                value ? Color.white : ColTextMuted,
                () =>
                {
                    PlayClickSfx();
                    onChanged?.Invoke(!value);
                }, width: 64f, height: 26f);
        }

        private void AddSliderRow(Transform parent, string label, float value, float min, float max, Func<float, string> formatFn, Action<float> onChanged, Action onReset = null)
        {
            Transform row = AddRow(parent, 28f);
            AddText(row, label, 14.5f, ColTextMain, flexWidth: true);

            GameObject sliderGo = new GameObject("Slider");
            sliderGo.transform.SetParent(row, false);
            LayoutElement sLe = sliderGo.AddComponent<LayoutElement>();
            sLe.minWidth = 185f;
            sLe.preferredWidth = 185f;
            sLe.flexibleWidth = 0f;
            sLe.minHeight = 22f;
            sLe.preferredHeight = 22f;
            sLe.flexibleHeight = 0f;

            GameObject bgGo = new GameObject("Background");
            bgGo.transform.SetParent(sliderGo.transform, false);
            RectTransform bgRt = bgGo.AddComponent<RectTransform>();
            bgRt.anchorMin = new Vector2(0f, 0.36f);
            bgRt.anchorMax = new Vector2(1f, 0.64f);
            bgRt.offsetMin = Vector2.zero;
            bgRt.offsetMax = Vector2.zero;
            Image bgImg = bgGo.AddComponent<Image>();
            bgImg.sprite = _roundedSprite;
            bgImg.type = Image.Type.Sliced;
            bgImg.color = new Color(0.08f, 0.10f, 0.13f, 1f);

            GameObject fillArea = new GameObject("FillArea");
            fillArea.transform.SetParent(sliderGo.transform, false);
            RectTransform faRt = fillArea.AddComponent<RectTransform>();
            faRt.anchorMin = new Vector2(0f, 0.36f);
            faRt.anchorMax = new Vector2(1f, 0.64f);
            faRt.offsetMin = Vector2.zero;
            faRt.offsetMax = Vector2.zero;

            GameObject fillGo = new GameObject("Fill");
            fillGo.transform.SetParent(fillArea.transform, false);
            RectTransform fRt = fillGo.AddComponent<RectTransform>();
            fRt.anchorMin = Vector2.zero;
            fRt.anchorMax = Vector2.one;
            fRt.offsetMin = Vector2.zero;
            fRt.offsetMax = Vector2.zero;
            Image fillImg = fillGo.AddComponent<Image>();
            fillImg.sprite = _roundedSprite;
            fillImg.type = Image.Type.Sliced;
            fillImg.color = ColAccentGreen;

            GameObject handleArea = new GameObject("HandleSlideArea");
            handleArea.transform.SetParent(sliderGo.transform, false);
            RectTransform haRt = handleArea.AddComponent<RectTransform>();
            haRt.anchorMin = Vector2.zero;
            haRt.anchorMax = Vector2.one;
            haRt.offsetMin = new Vector2(8f, 0f);
            haRt.offsetMax = new Vector2(-8f, 0f);

            GameObject handleGo = new GameObject("Handle");
            handleGo.transform.SetParent(handleArea.transform, false);
            RectTransform hRt = handleGo.AddComponent<RectTransform>();
            hRt.sizeDelta = new Vector2(16f, 16f);
            Image handleImg = handleGo.AddComponent<Image>();
            handleImg.sprite = _roundedSprite;
            handleImg.type = Image.Type.Sliced;
            handleImg.color = ColAccentGold;

            TextMeshProUGUI valText = AddText(row, formatFn(value), 13.5f, ColTextMuted, prefWidth: 52f);
            valText.alignment = TextAlignmentOptions.MidlineRight;

            Slider slider = sliderGo.AddComponent<Slider>();
            slider.fillRect = fRt;
            slider.handleRect = hRt;
            slider.targetGraphic = handleImg;
            slider.minValue = min;
            slider.maxValue = max;
            slider.SetValueWithoutNotify(Mathf.Clamp(value, min, max));
            slider.onValueChanged.AddListener(v =>
            {
                valText.text = formatFn(v);
                onChanged?.Invoke(v);
            });

            if (onReset != null)
            {
                AddButton(row, Loc.T("重置", "Reset"), ColBtnSec, ColTextMain, () => { PlayClickSfx(); onReset(); }, width: 52f, height: 24f);
            }
        }

        private TMP_InputField AddInputField(Transform parent, string initialText, int charLimit, float width, Action<string> onChanged)
        {
            GameObject go = new GameObject("InputField");
            go.transform.SetParent(parent, false);
            LayoutElement le = go.AddComponent<LayoutElement>();
            le.minHeight = 28f;
            le.preferredHeight = 28f;
            le.flexibleHeight = 0f;
            if (width > 0f) { le.minWidth = width; le.preferredWidth = width; le.flexibleWidth = 0f; }
            else le.flexibleWidth = 1f;

            Image bg = go.AddComponent<Image>();
            bg.sprite = _roundedSprite;
            bg.type = Image.Type.Sliced;
            bg.color = ColInputBg;
            Outline outline = go.AddComponent<Outline>();
            outline.effectColor = ColCardBorder;
            outline.effectDistance = new Vector2(1f, -1f);

            GameObject textArea = new GameObject("TextArea");
            textArea.transform.SetParent(go.transform, false);
            RectTransform taRt = textArea.AddComponent<RectTransform>();
            taRt.anchorMin = Vector2.zero;
            taRt.anchorMax = Vector2.one;
            taRt.offsetMin = new Vector2(8f, 2f);
            taRt.offsetMax = new Vector2(-8f, -2f);
            textArea.AddComponent<RectMask2D>();

            GameObject txtGo = new GameObject("Text");
            txtGo.transform.SetParent(textArea.transform, false);
            RectTransform txtRt = txtGo.AddComponent<RectTransform>();
            txtRt.anchorMin = Vector2.zero;
            txtRt.anchorMax = Vector2.one;
            txtRt.offsetMin = Vector2.zero;
            txtRt.offsetMax = Vector2.zero;
            TextMeshProUGUI txt = txtGo.AddComponent<TextMeshProUGUI>();
            if (_bodyFont != null) txt.font = _bodyFont;
            txt.fontSize = 14f;
            txt.color = ColTextMain;
            txt.alignment = TextAlignmentOptions.MidlineLeft;

            TMP_InputField input = go.AddComponent<TMP_InputField>();
            input.textViewport = taRt;
            input.textComponent = txt;
            input.fontAsset = _bodyFont;
            input.caretColor = ColAccentGold;
            input.selectionColor = new Color(0.93f, 0.73f, 0.28f, 0.35f);
            input.characterLimit = charLimit;
            input.text = initialText ?? string.Empty;
            input.onValueChanged.AddListener(s => onChanged?.Invoke(s));
            _activeInputFields.Add(input);
            return input;
        }

        private void AddColorSwatch(Transform parent, Color swatchColor, bool selected, Action onClick)
        {
            GameObject go = new GameObject("Swatch");
            go.transform.SetParent(parent, false);
            LayoutElement le = go.AddComponent<LayoutElement>();
            le.minWidth = 26f;
            le.preferredWidth = 26f;
            le.flexibleWidth = 0f;
            le.minHeight = 26f;
            le.preferredHeight = 26f;
            le.flexibleHeight = 0f;

            Image img = go.AddComponent<Image>();
            img.sprite = _roundedSprite;
            img.type = Image.Type.Sliced;
            img.color = swatchColor;

            Outline o = go.AddComponent<Outline>();
            o.effectColor = selected ? ColAccentGold : new Color(0f, 0f, 0f, 0.65f);
            o.effectDistance = selected ? new Vector2(2f, -2f) : new Vector2(1f, -1f);

            Button btn = go.AddComponent<Button>();
            btn.targetGraphic = img;
            ColorBlock scb = btn.colors;
            scb.fadeDuration = 0f;
            btn.colors = scb;
            btn.onClick.AddListener(() => onClick?.Invoke());
        }

        private void AddRule(Transform parent)
        {
            GameObject go = new GameObject("Rule");
            go.transform.SetParent(parent, false);
            LayoutElement le = go.AddComponent<LayoutElement>();
            le.minHeight = 1f;
            le.preferredHeight = 1f;
            le.flexibleHeight = 0f;
            Image img = go.AddComponent<Image>();
            img.color = ColRule;
            img.raycastTarget = false;
        }

        private static void AddFlexibleSpacer(Transform parent)
        {
            GameObject sp = new GameObject("FlexSpacer");
            sp.transform.SetParent(parent, false);
            LayoutElement le = sp.AddComponent<LayoutElement>();
            le.flexibleWidth = 1f;
        }

        private void PlayClickSfx()
        {
            try { _companion?.SfxSynth?.PlayBubblePop(); } catch { }
        }

        private void EnsureRoundedSprite()
        {
            if (_roundedSprite != null) return;
            const int size = 24;
            const int r = 6;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                ignoreMipmapLimit = true
            };
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = Mathf.Max(0f, Mathf.Max(r - x, x - (size - 1 - r)));
                    float dy = Mathf.Max(0f, Mathf.Max(r - y, y - (size - 1 - r)));
                    float a = Mathf.Clamp01((r - Mathf.Sqrt(dx * dx + dy * dy)) + 0.5f);
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                }
            }
            tex.Apply();
            _roundedSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(r, r, r, r));
        }

        private static void EnsureEventSystem()
        {
            if (EventSystem.current != null) return;
            GameObject esGo = new GameObject("PeakCompanion_FallbackEventSystem");
            esGo.AddComponent<EventSystem>();
            esGo.AddComponent<StandaloneInputModule>();
        }

        // ======================== 业务操作方法 ========================

        private void ApplyVisualMode(string mode)
        {
            PlayClickSfx();
            bool changed = !string.Equals(_config.VisualMode.Value, mode, StringComparison.OrdinalIgnoreCase);
            _config.VisualMode.Value = mode;
            if (!changed) _companion?.ReloadVisualFromConfig();
            SetImportFeedback(Loc.F("已切换为：{0}", "Mode: {0}", mode), false);
            RebuildBodyPreserveScroll();
        }

        private void ImportGlbAsset()
        {
            CompanionVisualManager vm = _companion?.VisualManager;
            if (vm == null) return;

            string picked = NativeFileDialog.PickGlbFile(vm.ModelsDir);
            if (string.IsNullOrEmpty(picked)) return;

            try
            {
                vm.EnsureDirectories();
                string fileName = Path.GetFileName(picked);
                if (string.IsNullOrWhiteSpace(fileName)) fileName = "companion.glb";
                string destPath = Path.Combine(vm.ModelsDir, fileName);

                if (!string.Equals(Path.GetFullPath(picked), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
                    File.Copy(picked, destPath, overwrite: true);

                bool fileChanged = !string.Equals(_config.GlbFileName.Value, fileName, StringComparison.OrdinalIgnoreCase);
                bool modeChanged = !string.Equals(_config.VisualMode.Value, "glb", StringComparison.OrdinalIgnoreCase);
                _config.GlbFileName.Value = fileName;
                _config.VisualMode.Value = "glb";
                if (!fileChanged && !modeChanged) _companion.ReloadVisualFromConfig();

                if (!string.IsNullOrEmpty(vm.LastLoadError)) SetImportFeedback(vm.LastLoadError, true);
                else SetImportFeedback(Loc.F("已加载 3D 模型: {0}", "Loaded 3D: {0}", vm.LastLoadSummary), false);
            }
            catch (Exception ex) { SetImportFeedback(ex.Message, true); }
        }

        private void ImportExpressionPng(string slotName)
        {
            CompanionVisualManager vm = _companion?.VisualManager;
            if (vm == null) return;

            string picked = NativeFileDialog.PickPngFile(Loc.F("选择 {0} 表情立绘 (.png)", "Select {0} sprite (.png)", slotName), vm.AssetsDir);
            if (string.IsNullOrEmpty(picked)) return;

            try
            {
                vm.EnsureDirectories();
                string destPath = Path.Combine(vm.AssetsDir, slotName + ".png");
                if (!string.Equals(Path.GetFullPath(picked), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
                    File.Copy(picked, destPath, overwrite: true);

                bool modeChanged = !string.Equals(_config.VisualMode.Value, "billboard", StringComparison.OrdinalIgnoreCase);
                _config.VisualMode.Value = "billboard";
                if (!modeChanged) _companion.ReloadVisualFromConfig();
                SetImportFeedback(Loc.F("已导入 assets/{0}.png", "Imported assets/{0}.png", slotName), false);
            }
            catch (Exception ex) { SetImportFeedback(ex.Message, true); }
        }

        private void ConnectToDiscoveredWorld(DiscoveredLocalWorld world)
        {
            if (world == null) return;
            _hostDraft = string.IsNullOrWhiteSpace(world.Host) ? "127.0.0.1" : world.Host.Trim();
            _portDraft = world.Port.ToString();
            ApplyBridgeSettingsAndRestart(allowFallback: false);
            RefreshDiscoveredWorlds(force: true);
            LocalBridgeServer b = _bridgeGetter != null ? _bridgeGetter() : null;
            if (b != null && b.IsListening && b.Port == world.Port)
            {
                _bridgeNotice = world.Paused
                    ? Loc.F("已切换监听至「{0}」({1})，该实体当前在 World 端已手动断开，恢复后将自动连入。", "Switched to '{0}' ({1}). That World is currently paused; click Reconnect there to link.", world.CompanionName, b.WebSocketUrl)
                    : Loc.F("已切换监听至「{0}」({1})，等待自动握手连接...", "Switched listener to '{0}' ({1}), waiting for handshake...", world.CompanionName, b.WebSocketUrl);
            }
        }

        private void ApplyBridgeSettingsAndRestart(bool allowFallback = true)
        {
            string host = string.IsNullOrWhiteSpace(_hostDraft) ? "127.0.0.1" : _hostDraft.Trim();
            if (!int.TryParse((_portDraft ?? string.Empty).Trim(), out int port) || port < 1024 || port > 65535)
            {
                _bridgeNotice = Loc.T("[错误] 端口需在 1024 - 65535 之间。", "[Error] Port must be 1024 - 65535.");
                return;
            }
            string token = _tokenDraft ?? string.Empty;

            _config.BridgeHost.Value = host;
            _config.BridgePort.Value = port;
            _config.BridgeToken.Value = token;

            bool restarted = _restartBridgeFn != null && _restartBridgeFn(host, port, token, allowFallback);
            LocalBridgeServer b = _bridgeGetter != null ? _bridgeGetter() : null;
            if (restarted && b != null && b.IsListening)
            {
                _bridgeNotice = b.PortAutoShifted
                    ? Loc.F("端口 {0} 已被占用，已自动顺延监听 {1}", "Port {0} was busy; auto-shifted to {1}", port, b.WebSocketUrl)
                    : Loc.F("已重启并监听 {0}", "Restarted on {0}", b.WebSocketUrl);
            }
            else
            {
                _bridgeNotice = Loc.F("重启失败: {0}", "Restart failed: {0}", b?.LastStartupError ?? "Unknown");
            }
        }

        private void SetImportFeedback(string msg, bool isError)
        {
            _importFeedback = msg;
            _importFeedbackIsError = isError;
        }

        private static List<Color> GetPeakScoutPalette()
        {
            var list = new List<Color>();
            try
            {
                if (Customization.Instance != null && Customization.Instance.skins != null)
                {
                    var skins = Customization.Instance.skins;
                    for (int i = 0; i < skins.Length; i++)
                    {
                        if (skins[i] == null || skins[i].isBlank) continue;
                        Color c = skins[i].color;
                        c.a = 1f;
                        if (c.maxColorComponent > 0.05f) list.Add(c);
                    }
                }
            }
            catch { }

            if (list.Count == 0) list.AddRange(FallbackScoutColors);
            return list;
        }

        private static float ColorDistance(Color a, Color b)
        {
            float dr = a.r - b.r;
            float dg = a.g - b.g;
            float db = a.b - b.b;
            return Mathf.Sqrt(dr * dr + dg * dg + db * db);
        }

        private static Color Hex(string hex)
        {
            return ColorUtility.TryParseHtmlString(hex, out Color c) ? c : Color.white;
        }

        private void OnDestroy()
        {
            if (_activeInstance == this) _activeInstance = null;
            _modalWindow?.SetModalOpen(false);
            if (_canvasGo != null) { Destroy(_canvasGo); _canvasGo = null; }
            if (_roundedSprite != null)
            {
                Texture2D t = _roundedSprite.texture;
                Destroy(_roundedSprite);
                if (t != null) Destroy(t);
                _roundedSprite = null;
            }
        }
    }
}
