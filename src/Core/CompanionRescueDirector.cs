using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx.Logging;
using PeakCompanion.Config;
using PeakCompanion.UI;
using PeakCompanion.Visual;
using Photon.Pun;
using UnityEngine;

namespace PeakCompanion.Core
{
    /// <summary>
    /// 挂载在原版 ShittyPiton / ClimbHandle 上的极轻标签，仅用于提供自定义提示名与防误松手识别。
    /// </summary>
    internal sealed class CompanionGripTag : MonoBehaviour
    {
        public string DisplayLabel = string.Empty;
        public bool IsExpired;
    }

    /// <summary>
    /// 统管两套每局各限 1 次、遵循 Cortico Philosophy 的叙事兜底机制：
    /// 1) 攀爬高空致死预警 & 绝境抓手（默认不作为！）：
    ///    - 使用 FallLethalityEstimator 实时读取角色活体物理参数、天阶倍率与真实永久状态和（去除自动消退临时状态）；
    ///    - 跳过已装备自动降落伞的情况（可消耗品优先）；
    ///    - 仅当攀爬中摔落明确致死且总体力 <= 40% 时向桌宠推送客观事实警报 peak.climb_lethal_risk；
    ///    - 由伴侣自主决定是否调用 peak_grip_rescue(arm / grab / disarm)；触发后或玩家安全脱离致死高度时自动关闭预备（回归默认不作为）并告知模型；
    ///    - 在线模式下零硬编码台词（绝不替 Persona 抢话），仅离线模式展示内置气泡提示。
    /// 2) 真性死亡晕倒 -> 伴侣自主决定牺牲复活 -> 与玩家融为一体直至下一篝火重逢：
    ///    - 在线晕倒瞬间推送客观事实 peak.fatal_collapse（显式声明 10s 延迟死线缓冲），由伴侣自主权衡是否牺牲；
    ///    - 在线模式下未传 farewellText 不编台词，下一篝火重逢亦不编台词，仅推事实事件 peak.companion_reunited 由伴侣自己开口。
    /// </summary>
    public sealed class CompanionRescueDirector : MonoBehaviour
    {
        private const string NativeShittyHandResource = "0_items/climbingspikehammered_shitty hand";

        private static readonly MethodInfo OutOfStaminaMethod =
            typeof(Character).GetMethod("OutOfStamina", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly MethodInfo TorsoPosMethod =
            typeof(Character).GetMethod("TorsoPos", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly MethodInfo GetBodypartRigMethod =
            typeof(Character).GetMethod("GetBodypartRig", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly MethodInfo ReviveCharacterMethod =
            typeof(Character).GetMethod("ReviveCharacter", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly MethodInfo DieInstantlyMethod =
            typeof(Character).GetMethod("DieInstantly", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly MethodInfo WarpPlayerMethod =
            typeof(Character).GetMethod("WarpPlayer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly MethodInfo SetPetrifyMethod =
            typeof(CharacterData).GetMethod("SetPetrify", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo ClimbingHandleOffsetField =
            typeof(CharacterClimbing).GetField("handleOffset", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo ClimbingLettingGoField =
            typeof(CharacterClimbing).GetField("lettingGo", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo ClimbingToggleField =
            typeof(CharacterClimbing).GetField("climbToggledOn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private CompanionConfig _config;
        private CompanionController _controller;
        private string _assetsDir;
        private string _modelsDir;
        private ManualLogSource _log;

        // 单局跟踪（按 RunManager.RunId 与机场大厅重置）
        private Guid _trackedRunId = Guid.Empty;
        private bool _wasInAirport = true;

        // ===== 机制一：绝境抓手（每局限 1 次；致死风险默认自动临时预备消延迟，伴侣可随时 disarm 撤回） =====
        private bool _gripRescueArmed;
        private bool _gripDisarmedByCompanionThisClimb;
        private string _armedGrabLine;
        private bool _gripRescueUsedThisRun;
        private bool _lethalAlertSentThisClimb;
        private float _safeFromLethalSince = -1f;
        private float _lastLethalEvalTime = -999f;
        private FallRiskAssessment _lastAssessment;
        private bool _loggedLivePhysicsOnce;

        private GameObject _gripHandleGo;
        private ClimbHandle _gripHandle;
        private CompanionGripTag _gripTag;
        private PhotonView _gripPhotonView;
        private ShittyPiton _gripShittyPiton;
        private bool _gripHandleIsNetworked;
        private bool _gripActive;
        private bool _gripPlayerHanging;
        private bool _gripUsingTrueFormPng;
        private bool _gripUsingCustomHandGlb;
        private bool _gripUsingNativeGoldenHand;
        private float _gripHangSeconds;
        private bool _gripBreaking;
        private float _gripSinceLastCrack;
        private int _gripCracksDone;
        private float _gripUnhungSince = -1f;
        private float _gripLatchStartTime;
        private bool _gripNeedsInputRelease;
        private Vector3 _gripBaseAnchorPos;
        private Vector3 _gripWallOutNormal = Vector3.back;

        // 抓手视觉组件
        private GameObject _gripVisualRoot;
        private GameObject _gripGoldenAnchor;
        private NativeGoldenGripVisual _gripGoldenVisual;
        private GameObject _gripGlbAnchor;
        private GlbVisualLoader _gripGlbVisual;

        // 本地一键预览金色抓手（机场或任意场景近距离验收外观）
        private int _debugGripPreviewMode; // 0=关, 1=稳固暖金, 2=裂解炽橙
        private GameObject _debugGripPreviewGo;
        private NativeGoldenGripVisual _debugGripPreviewVisual;
        private Transform _gripTrueFormQuad;
        private Transform _gripWingLeft;
        private Transform _gripWingRight;
        private Transform _gripHaloRing;
        private LineRenderer _ribbonLeft;
        private LineRenderer _ribbonRight;
        private Material _trueFormMat;
        private Texture2D _trueFormTex;
        private Material _auraMat;
        private Material _ribbonMat;
        private ParticleSystem _gripSparks;

        // ===== 机制二：牺牲复活 + 与玩家融为一体直至下一篝火（每局限 1 次） =====
        private const float BrinkDeathTimerThreshold = 0.985f;
        private bool _sacrificeReviveUsedThisRun;
        private bool _mergedWithPlayer;
        private bool _fatalEpisodeNotified;
        private bool _awaitingSacrificeDecision;
        private float _decisionGraceRemaining;
        private float _giveUpHoldSec;
        private bool _playerGaveUp;
        private bool _petrifyGraceActive;
        private bool _allowPetrifyDeathNow;
        private bool _sacrificeSequenceRunning;
        private float _sacrificeSequenceStart;
        private bool _sacrificeImplosionTriggered;
        private bool _sacrificeReviveTriggered;
        private float _postReviveSyncAt = -1f;
        private Vector3 _sacrificeBurstOrigin;
        private Vector3 _sacrificeReviveAnchorPos;
        private bool _hasSacrificeReviveAnchor;
        private string _sacrificeFarewellText;
        private string _sacrificeDroppedItemName;

        // 预热池化粒子效果、光柱仪式、伴侣牺牲印记与原生风格横幅
        private Texture2D _softGlowTex;
        private Material _particleMat;
        private GameObject _sacrificeAuraGo;
        private Transform _sacrificeHaloRing;
        private Transform _sacrificePillar;
        private Material _sacrificePillarMat;
        private ParticleSystem _sacrificeGatherPs;
        private LineRenderer[] _sacrificeRibbons;
        private Material _sacrificeRibbonMat;
        private GameObject _implosionFxGo;
        private ParticleSystem _implosionPs;
        private ParticleSystem.Particle[] _particleBuf;
        private bool _implosionActive;
        private float _implosionEndTime;
        private float _implosionStartTime;
        private GameObject _arrivalPulseGo;
        private ParticleSystem _arrivalPulsePs;
        private float _arrivalPulseEndTime;
        private GameObject _reunionFxGo;
        private float _reunionFxEndTime;

        // 伴侣牺牲常驻印记（方案 A：双腕伴侣色+暖金光环 + 躯干背侧微尘，两段式：融合明亮 -> 篝火重聚后温润常驻至本局结束）
        private SacrificeMarkVisual _sacrificeMark;
        private int _debugMarkPreviewMode; // 0=关闭预览, 1=融合期双环, 2=篝火重聚后单环

        private NativeBannerUI _nativeBanner;
        private Texture2D _veilTex;
        private float _veilAlpha;
        private float _veilTargetAlpha;
        private float _veilFadeSpeed = 2.0f;
        private string _bannerText;
        private float _bannerShownAt;
        private float _bannerUntil;
        private float _bannerFadeSec = 0.85f;
        private GUIStyle _bannerStyle;
        private GUIStyle _bannerShadowStyle;

        public bool GripRescueArmed => _gripRescueArmed;
        public bool GripRescueUsedThisRun => _gripRescueUsedThisRun;
        public bool SacrificeReviveUsedThisRun => _sacrificeReviveUsedThisRun;
        public bool MergedWithPlayer => _mergedWithPlayer;
        public bool IsGripVisualDrivingCompanion => _gripActive && _gripPlayerHanging;
        public bool IsSacrificeSequenceRunning => _sacrificeSequenceRunning;
        public bool IsPendingFatalCollapse => (_awaitingSacrificeDecision || _petrifyGraceActive) && !_sacrificeReviveUsedThisRun && !_mergedWithPlayer;
        public bool ShouldHideCompanionBody => _mergedWithPlayer || (_gripActive && _gripPlayerHanging && _gripUsingTrueFormPng);
        public bool HasActiveSacrificeMark => _sacrificeMark != null && _sacrificeMark.IsActive;
        public bool SacrificeMarkIsMergedPhase => _sacrificeMark != null && _sacrificeMark.IsMergedPhase;
        public int DebugMarkPreviewMode => _debugMarkPreviewMode;
        public int DebugGripPreviewMode => _debugGripPreviewMode;

        /// <summary>
        /// 本地预览《PEAK》原版半透明金色抓手（在机场或局内玩家面前悬空展示，随时可关，不消耗抓手次数）：
        /// mode: 0 = 关闭预览，1 = 稳固暖金光，2 = 裂解炽橙预警光。
        /// </summary>
        public bool SetDebugGripPreview(int mode, out string feedback)
        {
            int nextMode = Mathf.Clamp(mode, 0, 2);
            if (nextMode == 0)
            {
                CleanupDebugGripPreview();
                feedback = Loc.T("已关闭金色抓手预览。", "Golden grip preview closed.");
                return true;
            }

            Character local = StateSampler.TryGetLocalCharacter();
            if (local == null || local.data == null)
            {
                CleanupDebugGripPreview();
                feedback = Loc.T("请先进入机场或爬山场景后再预览。", "Enter the Airport or a run first to preview.");
                return false;
            }

            _debugGripPreviewMode = nextMode;
            if (_debugGripPreviewVisual == null || !_debugGripPreviewVisual.IsBuilt || _debugGripPreviewGo == null)
            {
                CleanupDebugGripPreview();
                _debugGripPreviewMode = nextMode;

                Vector3 flatFwd = local.data.lookDirection_Flat;
                flatFwd.y = 0f;
                if (flatFwd.sqrMagnitude < 0.001f) flatFwd = Vector3.forward;
                flatFwd.Normalize();

                _debugGripPreviewGo = new GameObject("PeakCompanion_DebugGoldenGripPreview");
                DontDestroyOnLoad(_debugGripPreviewGo);
                // 放在玩家正前方 1.15m 略高于视线处，朝向与真实抓手一致（+Z 远离玩家，-Z 掌心朝向玩家）
                _debugGripPreviewGo.transform.position = local.Head + flatFwd * 1.15f + Vector3.up * 0.02f;
                _debugGripPreviewGo.transform.rotation = Quaternion.LookRotation(flatFwd, Vector3.up);

                _debugGripPreviewVisual = new NativeGoldenGripVisual(_log);
                if (!_debugGripPreviewVisual.Build(_debugGripPreviewGo.transform, local))
                {
                    CleanupDebugGripPreview();
                    feedback = Loc.T("暂未找到原版手部网格，请确认已进入场景。", "Native hand mesh not loaded yet.");
                    return false;
                }
            }

            feedback = nextMode == 1
                ? Loc.T("已在面前生成「原版半透明金色抓手」（稳固金光），可走近绕行查看。", "Previewing translucent golden PEAK hand (stable gold) in front of you.")
                : Loc.T("已切换为「裂解炽橙预警」预览状态。", "Switched preview to cracking ember-amber state.");
            return true;
        }

        private void TickDebugGripPreview(float dt)
        {
            if (_debugGripPreviewMode <= 0 || _debugGripPreviewVisual == null || !_debugGripPreviewVisual.IsBuilt)
                return;

            float t = Time.unscaledTime;
            float stress = _debugGripPreviewMode == 2 ? 0.72f : 0f;
            float flicker = _debugGripPreviewMode == 2 ? (0.72f + 0.28f * Mathf.Abs(Mathf.Sin(t * 18f))) : 1f;
            _debugGripPreviewVisual.UpdateVisual(stress, flicker, t, dt);
        }

        private void CleanupDebugGripPreview()
        {
            _debugGripPreviewMode = 0;
            if (_debugGripPreviewVisual != null)
            {
                _debugGripPreviewVisual.Dispose();
                _debugGripPreviewVisual = null;
            }
            if (_debugGripPreviewGo != null)
            {
                Destroy(_debugGripPreviewGo);
                _debugGripPreviewGo = null;
            }
        }

        /// <summary>
        /// 本地视觉调试预览（不修改本局真实的牺牲复活计数或融合状态）：
        /// mode: 0 = 关闭预览并还原真实状态，1 = 融合期灵流双环，2 = 篝火重聚后余烬单环。
        /// </summary>
        public void SetDebugMarkPreview(int mode)
        {
            _debugMarkPreviewMode = Mathf.Clamp(mode, 0, 2);
            Character local = StateSampler.TryGetLocalCharacter();
            Color col = _controller != null ? _controller.CurrentBaseColor : new Color(0.42f, 0.80f, 0.96f, 1f);

            if (_debugMarkPreviewMode > 0 && local != null)
            {
                bool isMergedLook = _debugMarkPreviewMode == 1;
                _sacrificeMark?.SetState(local, active: true, isMergedPhase: isMergedLook, companionColor: col);
                OnSacrificeMarkChanged?.Invoke(true, isMergedLook, col);
            }
            else
            {
                if (_sacrificeReviveUsedThisRun && local != null)
                {
                    _sacrificeMark?.SetState(local, active: true, isMergedPhase: _mergedWithPlayer, companionColor: col);
                    OnSacrificeMarkChanged?.Invoke(true, _mergedWithPlayer, col);
                }
                else
                {
                    ClearSacrificeMark(broadcast: true);
                }
            }
        }

        public event Action<string, string, string> OnNarrativeEdge;
        public event Action<ClimbLethalRiskPayload> OnClimbLethalRiskDetected;
        public event Action<FatalCollapsePayload> OnFatalCollapseDetected;
        public event Action<CompanionReunitedPayload> OnCompanionReunited;
        public event Action OnCompanionVanishedInWorld;
        public event Action OnCompanionRevealedInWorld;
        public event Action<bool, bool, Color> OnSacrificeMarkChanged;

        public void Initialize(CompanionConfig config, CompanionController controller, string pluginDir, ManualLogSource log)
        {
            _config = config;
            _controller = controller;
            _assetsDir = Path.Combine(pluginDir ?? string.Empty, "assets");
            _modelsDir = Path.Combine(pluginDir ?? string.Empty, "models");
            _log = log;
            _gripRescueArmed = false;
            _nativeBanner = new NativeBannerUI(_log);
            _sacrificeMark = new SacrificeMarkVisual(isLocalPlayer: true);
            SacrificeMarkVisual.PrewarmSharedAssets();
            PrewarmSacrificeFx();
        }

        public bool TryHandleGripRescueAction(string action, string grabLine, out string message)
        {
            string act = (action ?? string.Empty).Trim().ToLowerInvariant();
            Character local = StateSampler.TryGetLocalCharacter();
            string cleanLine = !string.IsNullOrWhiteSpace(grabLine) ? grabLine.Trim() : null;

            if (_mergedWithPlayer)
            {
                message = "你当前已牺牲实体与玩家融为一体，直到点燃下一处篝火前无法使用绝境抓手。";
                return false;
            }

            switch (act)
            {
                case "disarm":
                {
                    bool wasArmed = _gripRescueArmed;
                    _gripRescueArmed = false;
                    _gripDisarmedByCompanionThisClimb = true;
                    _armedGrabLine = null;
                    message = wasArmed
                        ? "已取消绝境抓手预备，本次攀爬期间不再自动预挂。"
                        : "绝境抓手原本即处于未预备状态，本次攀爬期间保持不干预。";
                    _log?.LogInfo($"[GripRescue] {message}");
                    return true;
                }
                case "arm":
                {
                    if (_gripRescueUsedThisRun)
                    {
                        message = "本局的绝境抓手已经使用过（每局限 1 次），无法再次预备。";
                        return false;
                    }
                    if (local == null || local.data == null || local.inAirport)
                    {
                        message = "当前不在爬山局内，无法开启绝境抓手预备。";
                        return false;
                    }
                    _gripRescueArmed = true;
                    _gripDisarmedByCompanionThisClimb = false;
                    _armedGrabLine = cleanLine;
                    _safeFromLethalSince = -1f;
                    message = "已开启绝境抓手短时预备（反应延迟 Fallback）：若玩家在致死高度攀爬力竭打叉下滑将瞬间落手；触发完成或玩家连续安全着陆/脱离致死高度后会自动关闭预备。";
                    _log?.LogInfo("[GripRescue] 伴侣已主动开启绝境抓手短时预备。");
                    return true;
                }
                case "grab":
                {
                    if (_gripRescueUsedThisRun)
                    {
                        message = "本局的绝境抓手已经使用过（每局限 1 次）。";
                        return false;
                    }
                    if (local == null || local.data == null || local.inAirport)
                    {
                        message = "当前不在爬山局内，无法伸手抓取。";
                        return false;
                    }
                    if (local.data.dead || local.data.passedOut || local.data.fullyPassedOut)
                    {
                        message = "玩家当前已晕倒或阵亡，无法使用攀爬抓手。";
                        return false;
                    }
                    if (!local.data.isClimbing || local.data.isGrounded || local.data.currentClimbHandle != null)
                    {
                        message = "玩家当前不在岩壁攀爬悬空状态（已着地或已挂在岩钉上），暂不适用抓手。";
                        return false;
                    }
                    if (HasInfiniteStamina(local))
                    {
                        message = "暂不提前消耗每局限 1 次的绝境抓手：玩家当前处于无限体力状态，不会力竭坠落。";
                        _log?.LogInfo($"[GripRescue] 已拦截提前 grab：{message}");
                        return false;
                    }

                    float curStam = Mathf.Max(0f, local.data.currentStamina);
                    float extraStam = Mathf.Max(0f, local.data.extraStamina);
                    float totalStam = curStam + extraStam;
                    bool outOfStam = CheckOutOfStamina(local);
                    if (extraStam >= 0.01f || (!outOfStam && totalStam > 0.08f))
                    {
                        if (!_gripRescueArmed)
                        {
                            _gripRescueArmed = true;
                            _gripDisarmedByCompanionThisClimb = false;
                            _safeFromLethalSince = -1f;
                        }
                        if (!string.IsNullOrWhiteSpace(cleanLine))
                        {
                            _armedGrabLine = cleanLine;
                        }
                        message = extraStam >= 0.01f
                            ? $"暂不提前消耗每局限 1 次的绝境抓手：玩家当前仍有额外体力 {extraStam:P0}（常规体力 {curStam:P0}，总计 {totalStam:P0}），尚未力竭打叉！已保持预备待命，仅当常规体力与额外体力全部耗尽并开始下滑时才会 0ms 自动拉住玩家。"
                            : $"暂不提前消耗每局限 1 次的绝境抓手：玩家当前仍有体力 {totalStam:P0}（常规 {curStam:P0} + 额外 {extraStam:P0}），尚未力竭打叉！已保持预备待命，将在玩家真正力竭下滑时 0ms 自动出手。";
                        _log?.LogInfo($"[GripRescue] 已拦截提前 grab 并保持预备待命：cur={curStam:P0}, extra={extraStam:P0}, total={totalStam:P0}, outOfStam={outOfStam}");
                        return false;
                    }

                    bool bridgeOnline = _controller != null && _controller.IsBridgeOnline;
                    StartGripRescue(local, bridgeOnline, cleanLine);
                    message = $"已立即化作抓手拉住正在攀爬的玩家双手（海拔 {local.Center.y:F1}m，本局 1/1 次数已消耗，风化岩钉裂解计时开始）。";
                    return true;
                }
                default:
                    message = "action 必须是 arm、grab 或 disarm 之一。";
                    return false;
            }
        }

        public void Tick(Character local, Camera mainCam, bool bridgeOnline, float dt)
        {
            if (_config == null || local == null || local.data == null)
            {
                CleanupGripHandle();
                return;
            }

            SyncRunReset(local);
            _nativeBanner?.Tick();
            TickSacrificeSequence(local, mainCam, dt);
            TickPostReviveNetworkSync(local);
            TickImplosionParticles(local, dt);
            TickArrivalPulseCleanup();
            TickReunionFxCleanup();
            TickDebugGripPreview(dt);
            if (_sacrificeMark != null && _sacrificeMark.IsActive)
            {
                if (_controller != null) _sacrificeMark.UpdateColor(_controller.CurrentBaseColor);
                _sacrificeMark.Tick(local, mainCam, dt);
            }

            // 驱动全屏柔和暖金光幕平滑淡入/淡出
            if (_veilAlpha > 0.0005f || _veilTargetAlpha > 0.0005f)
            {
                _veilAlpha = Mathf.MoveTowards(_veilAlpha, _veilTargetAlpha, dt * _veilFadeSpeed);
            }

            if (_mergedWithPlayer)
            {
                if (_controller != null && !_sacrificeSequenceRunning)
                {
                    _controller.transform.position = GetSafeTorsoPos(local) + Vector3.up * 0.25f;
                }
                CleanupGripHandle();
                return;
            }

            // 机制一：实时解算摔落致死风险、推送高空致死警报、管理自动解除与触发
            if (!_sacrificeSequenceRunning)
            {
                if (_gripActive)
                {
                    TickActiveGripHandle(local, mainCam, bridgeOnline, dt);
                }
                else
                {
                    TickGripRiskAndTrigger(local, bridgeOnline);
                }
            }

            // 机制二：真性死亡晕倒监测与离线兜底
            TickFatalCollapseMonitor(local, bridgeOnline);
        }

        public void OnLocalPlayerPassedOut(Character local)
        {
            if (local == null || local.data == null || local.inAirport || _mergedWithPlayer || _sacrificeSequenceRunning)
                return;

            SyncRunReset(local);
            AutoDisarmIfNeeded("玩家进入晕倒状态");
            EvaluateFatalCollapse(local, _controller != null && _controller.IsBridgeOnline, fromPassOutEvent: true);
        }

        private void UpdateHoldEGiveUp(Character local, float dt, bool inGraceBuffer)
        {
            bool holdingE = local != null && local.input != null && local.input.interactIsPressed;
            if (holdingE)
            {
                _giveUpHoldSec += dt;
                float threshold = inGraceBuffer ? 1.20f : 1.55f;
                if (_giveUpHoldSec >= threshold && !_playerGaveUp)
                {
                    _playerGaveUp = true;
                    _log?.LogInfo($"[SacrificeRevive] 检测到玩家持续长按 E（{_giveUpHoldSec:F1}s）主动放弃治疗，立即放行原版死亡。");
                }
            }
            else
            {
                _giveUpHoldSec = 0f;
            }
        }

        public bool ShouldInterceptPetrifyDeath(Character local)
        {
            if (local == null || !local.IsLocal || local.data == null || local.inAirport || local.data.dead)
                return false;

            // 严格排除 KillPlane 与仪式匕首献祭（RPC_PetrifyInstantly 已全房广播，绝不单端拦截防跨端脑裂与虚空坠落）
            if (PeakCompanion.Patches.KillPlaneDeathContextPatch.IsInsideKillPlaneDeath)
                return false;
            if (local.refs != null && local.refs.afflictions != null && local.refs.afflictions.killedByDagger)
                return false;

            // 严格仅拦截自然石化满条触发的秒杀，绝不干扰虚空跌落 KillPlane 或被吞食等死亡
            if (!local.data.shouldPetrify)
                return false;

            if (_allowPetrifyDeathNow || _playerGaveUp || _sacrificeReviveUsedThisRun || _mergedWithPlayer)
                return false;

            bool hasCheckpoint = false;
            try { hasCheckpoint = local.WillDoCheckpoint(out _); } catch { }
            if (hasCheckpoint)
                return false;

            if (_sacrificeSequenceRunning)
                return true;

            bool bridgeOnline = _controller != null && _controller.IsBridgeOnline;
            if (!bridgeOnline)
            {
                if (_config != null && _config.OfflineAutoSacrificeRevive.Value)
                {
                    string offlineLine = _config.EnableOfflineBubbles.Value
                        ? Loc.T("别怕…我来把石化碎掉，去下一处篝火等我。", "Don't be scared... I'll break the stone. Meet me at the next campfire.")
                        : null;
                    BeginSacrificeReviveSequence(local, bridgeOnline: false, explicitLine: offlineLine);
                    return true;
                }
                return false;
            }

            // 在线模式：保留玩家真实石像定身外观，但暂挂死亡判定 10 秒等待小鱼决策
            if (!_petrifyGraceActive)
            {
                float graceSec = Mathf.Clamp(_config.SacrificeDecisionGraceSec.Value, 2f, 25f);
                _petrifyGraceActive = true;
                _awaitingSacrificeDecision = true;
                _decisionGraceRemaining = graceSec;
                _giveUpHoldSec = 0f;
                _log?.LogInfo($"[SacrificeRevive] 拦截石化秒杀：玩家已石化定身，已暂挂死亡判定 {graceSec:F0}s 等待桌宠决策。");
                EvaluateFatalCollapse(local, bridgeOnline: true, fromPassOutEvent: true);
            }

            return _petrifyGraceActive && _decisionGraceRemaining > 0f && !_playerGaveUp;
        }

        public void ApplySacrificeDecisionGrace(Character local)
        {
            if (local == null || local.data == null) return;

            if (_sacrificeSequenceRunning)
            {
                if (local.data.deathTimer > 0.96f)
                    local.data.deathTimer = 0.96f;
                return;
            }

            if (_sacrificeReviveUsedThisRun || _mergedWithPlayer || local.inAirport || local.data.dead)
                return;

            // 1) 优先处理石化定身 10 秒暂挂倒计时（此时玩家已变石像但可能尚未进入 fullyPassedOut）
            if (_petrifyGraceActive)
            {
                if (!local.data.shouldPetrify)
                {
                    _petrifyGraceActive = false;
                    _awaitingSacrificeDecision = false;
                    _decisionGraceRemaining = 0f;
                    _giveUpHoldSec = 0f;
                    return;
                }

                UpdateHoldEGiveUp(local, Time.fixedDeltaTime, inGraceBuffer: true);
                _decisionGraceRemaining -= Time.fixedDeltaTime;

                if (_playerGaveUp || _decisionGraceRemaining <= 0f)
                {
                    _petrifyGraceActive = false;
                    _awaitingSacrificeDecision = false;
                    _allowPetrifyDeathNow = true;
                    _log?.LogInfo(_playerGaveUp
                        ? "[SacrificeRevive] 石化暂挂期间玩家长按 E 放弃，立即放行石化死亡。"
                        : "[SacrificeRevive] 石化 10 秒决策缓冲已到期，放行原版石化死亡。");
                    try { DieInstantlyMethod?.Invoke(local, null); } catch { }
                }
                return;
            }

            if (!local.data.passedOut && !local.data.fullyPassedOut)
            {
                _giveUpHoldSec = 0f;
                _playerGaveUp = false;
                if (_awaitingSacrificeDecision)
                {
                    _awaitingSacrificeDecision = false;
                    _decisionGraceRemaining = 0f;
                    _log?.LogInfo("[SacrificeRevive] 玩家已在缓冲期间自然苏醒，自动撤销牺牲复活等待状态。");
                }
                return;
            }

            // 2) 常规晕倒期间追踪“长按 E 主动弃疗”：若玩家明确求死则立刻放行原版死亡
            UpdateHoldEGiveUp(local, Time.fixedDeltaTime, inGraceBuffer: _awaitingSacrificeDecision);
            if (_playerGaveUp)
            {
                if (_awaitingSacrificeDecision)
                {
                    _awaitingSacrificeDecision = false;
                    _decisionGraceRemaining = 0f;
                }
                return;
            }

            float statusSum = local.refs != null && local.refs.afflictions != null ? local.refs.afflictions.statusSum : 1f;
            bool isCarried = local.data.carrier != null;
            bool hasCheckpoint = false;
            try { hasCheckpoint = local.WillDoCheckpoint(out _); } catch { }

            // 若在 0.985 死线处状态已经跌破 100%（正在等待原版 3 秒苏醒），绝不放行误死也不触发牺牲
            if (local.data.fullyPassedOut && local.data.deathTimer >= BrinkDeathTimerThreshold && statusSum < 1.0f)
            {
                local.data.deathTimer = BrinkDeathTimerThreshold;
                if (_awaitingSacrificeDecision)
                {
                    _awaitingSacrificeDecision = false;
                    _decisionGraceRemaining = 0f;
                }
                return;
            }

            // 消除 FixedUpdate -> HandlePassedOut 的 1 帧竞态：
            // 当倒计时真正逼近 0.985 死线且 statusSum 仍 >= 100% 且玩家未主动弃疗时，先原地暂挂并立刻评估通知（在线）或自动牺牲（离线）
            if (!_awaitingSacrificeDecision &&
                !_fatalEpisodeNotified &&
                local.data.fullyPassedOut &&
                local.data.deathTimer >= BrinkDeathTimerThreshold &&
                statusSum >= 1.0f &&
                !isCarried &&
                !hasCheckpoint)
            {
                bool bridgeOnline = _controller != null && _controller.IsBridgeOnline;
                if (bridgeOnline || (_config != null && _config.OfflineAutoSacrificeRevive.Value))
                {
                    local.data.deathTimer = BrinkDeathTimerThreshold;
                    EvaluateFatalCollapse(local, bridgeOnline, fromPassOutEvent: false);
                }
            }

            if (!_awaitingSacrificeDecision)
                return;

            if (local.data.deathTimer >= BrinkDeathTimerThreshold)
            {
                if (_decisionGraceRemaining > 0f)
                {
                    local.data.deathTimer = BrinkDeathTimerThreshold;
                    _decisionGraceRemaining -= Time.fixedDeltaTime;
                }
                else
                {
                    _awaitingSacrificeDecision = false;
                    _log?.LogInfo("[SacrificeRevive] 延迟等待缓冲已到期，放行原版死亡流程。");
                }
            }
        }

        public bool TryHandleSacrificeDecision(bool accept, string farewellText, out string message)
        {
            Character local = StateSampler.TryGetLocalCharacter();
            if (!accept)
            {
                bool wasPetrify = _petrifyGraceActive;
                _awaitingSacrificeDecision = false;
                _decisionGraceRemaining = 0f;
                _petrifyGraceActive = false;
                if (wasPetrify && local != null && local.data != null && !local.data.dead && local.data.shouldPetrify)
                {
                    _allowPetrifyDeathNow = true;
                    try { DieInstantlyMethod?.Invoke(local, null); } catch { }
                }
                message = "已收到决策：不执行牺牲复活，已解除死线等待缓冲。";
                _log?.LogInfo("[SacrificeRevive] 伴侣决定不执行牺牲复活。");
                return true;
            }

            if (_mergedWithPlayer)
            {
                message = "你已处于牺牲融合状态，需点燃下一处篝火后才能重聚。";
                return false;
            }

            if (_sacrificeReviveUsedThisRun)
            {
                message = "本局的牺牲复活已经使用过（每局限 1 次）。";
                return false;
            }

            if (_sacrificeSequenceRunning)
            {
                message = "牺牲复活粒子过程正在执行中。";
                return true;
            }

            if (local == null || local.data == null || local.inAirport)
            {
                message = "当前不在爬山局内，无法执行牺牲复活。";
                return false;
            }

            if (local.data.dead)
            {
                message = "玩家已经阵亡，牺牲复活只能在真正断气前触发。";
                return false;
            }

            if (local.refs != null && local.refs.afflictions != null && local.refs.afflictions.killedByDagger)
            {
                message = "玩家正处于仪式匕首献祭石化流程中，你无法干涉原版献祭仪式。";
                return false;
            }

            if (!local.data.passedOut && !local.data.fullyPassedOut && !local.data.shouldPetrify)
            {
                message = "玩家当前处于清醒状态，无需执行牺牲复活。";
                return false;
            }

            bool bridgeOnline = _controller != null && _controller.IsBridgeOnline;
            string explicitLine = !string.IsNullOrWhiteSpace(farewellText) ? farewellText.Trim() : null;
            _petrifyGraceActive = false;
            _allowPetrifyDeathNow = false;
            BeginSacrificeReviveSequence(local, bridgeOnline, explicitLine);
            CompanionBalanceRules rules = CompanionBalancePolicy.Resolve(_config);
            message = $"已启动牺牲复活：你化作光粒子进入玩家体内，清除含诅咒与石化在内全部负面状态并原地唤醒玩家，赋予 {rules.SacrificeInvincibilitySec:F0} 秒原生金光无敌并在玩家双腕与肩背留下本局常驻的牺牲印记；此后你在游戏内消失并与玩家融为一体，直到下一处营地篝火被点燃。";
            return true;
        }

        public void OnCampfireLit(Campfire campfire)
        {
            if (!_mergedWithPlayer || campfire == null) return;
            if (campfire.forceLit) return;

            _mergedWithPlayer = false;
            _awaitingSacrificeDecision = false;
            _fatalEpisodeNotified = false;

            Character local = StateSampler.TryGetLocalCharacter();
            Vector3 firePos = campfire.transform.position;
            Vector3 spawnPos = firePos + Vector3.up * 1.45f;
            if (local != null)
            {
                Vector3 toPlayer = local.Head - firePos;
                toPlayer.y = 0f;
                if (toPlayer.sqrMagnitude > 0.01f)
                {
                    spawnPos += toPlayer.normalized * 0.75f;
                }
            }

            bool bridgeOnline = _controller != null && _controller.IsBridgeOnline;
            bool allowOfflineBubble = !bridgeOnline && _config != null && _config.EnableOfflineBubbles.Value;

            if (_controller != null)
            {
                // 在线模式下绝不替 Persona 编台词！仅离线无桌宠时展示默认重逢气泡
                _controller.OnReunitedAtCampfire(spawnPos, allowOfflineBubble);
                _controller.SfxSynth?.PlayReunionChime();
            }
            OnCompanionRevealedInWorld?.Invoke();

            SpawnCampfireReunionFx(firePos, spawnPos);

            // 两段式印记演变：篝火重聚后双腕光环与微尘不消失，转为温润低调的「永久铭刻态」直至本局结束
            if (_sacrificeReviveUsedThisRun && _sacrificeMark != null)
            {
                Color c = _controller != null ? _controller.CurrentBaseColor : new Color(0.42f, 0.80f, 0.96f, 1f);
                _sacrificeMark.SetState(local, active: true, isMergedPhase: false, companionColor: c);
                OnSacrificeMarkChanged?.Invoke(true, false, c);
            }

            ShowNarrativeBanner(
                Loc.F("篝火余烬重燃 · {0}归来", "FROM THE EMBERS · {1} HAS RETURNED", Loc.Name, Loc.NameUpper),
                4.2f);

            string biome = StateSampler.ResolveBiomeName();
            string segment = StateSampler.ResolveSegmentName();
            string fireName = !string.IsNullOrWhiteSpace(campfire.nameOverride) ? campfire.nameOverride : campfire.name;
            string summary = $"营地篝火已点燃（{segment} / {biome}，海拔 {firePos.y:F1}m，篝火={fireName}），你已退出融合状态并在篝火旁恢复实体与游戏内全部交互能力。";

            _log?.LogInfo($"[SacrificeRevive] {summary}");
            // 仅通过专用事件 peak.companion_reunited（flush）推送一次，不再重复发同名 state_edge 避免连续两次唤醒 LLM
            OnCompanionReunited?.Invoke(new CompanionReunitedPayload
            {
                Biome = biome,
                Segment = segment,
                AltitudeMeters = (float)Math.Round(firePos.y, 1),
                CampfireName = fireName,
                Summary = summary
            });
        }

        private void OnPlayerRegrabbedGrip(Character interactor)
        {
            if (!_gripActive || _gripHandle == null || (_gripTag != null && _gripTag.IsExpired) || interactor == null || !interactor.IsLocal || _mergedWithPlayer)
                return;

            // 首次触发时已经通过 RPCA_Hang 进入挂起状态，忽略重复回调
            if (_gripPlayerHanging)
                return;

            try
            {
                SuppressResidualClimbInputs(interactor);
                _gripLatchStartTime = Time.unscaledTime;
                _gripNeedsInputRelease = true;
                _gripPlayerHanging = true;
                _gripUnhungSince = -1f;
                _controller?.EnterGripRescueState();

                // 离线模式才显示内置提示气泡；在线模式仅通知事实，不代写台词
                bool bridgeOnline = _controller != null && _controller.IsBridgeOnline;
                if (!bridgeOnline && _config.EnableOfflineBubbles.Value)
                {
                    _controller?.ShowRescueBubble(Loc.T("又抓住了！趁体力恢复赶紧找落脚点！", "Got you again! Catch your breath and find a ledge!"), "worried");
                }
                else
                {
                    OnNarrativeEdge?.Invoke("grip_rescue_regrabbed", "normal", "玩家在 5 秒消散窗口内重新抓住了你的临时挂点。");
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[GripRescue] 处理重新抓住伴侣挂点事件失败: {ex.Message}");
            }
        }

        // ======================== 单局计数重置 ========================

        private void SyncRunReset(Character local)
        {
            bool inAirport = local.inAirport;
            Guid currentRunId = Guid.Empty;
            try
            {
                if (RunManager.Instance != null)
                    currentRunId = RunManager.Instance.RunId;
            }
            catch { }

            bool returnedToAirport = inAirport && !_wasInAirport;
            bool runIdChanged = !inAirport && currentRunId != Guid.Empty && currentRunId != _trackedRunId;

            if (returnedToAirport || runIdChanged)
            {
                _trackedRunId = inAirport ? Guid.Empty : currentRunId;
                ResetRunFlags(returnedToAirport ? "返回机场大厅" : $"新开爬山局 RunId={currentRunId}");
            }

            _wasInAirport = inAirport;
        }

        private void ResetRunFlags(string reason)
        {
            bool hadState = _gripRescueUsedThisRun || _gripRescueArmed || _sacrificeReviveUsedThisRun || _mergedWithPlayer;
            _gripRescueUsedThisRun = false;
            _gripRescueArmed = false;
            _gripDisarmedByCompanionThisClimb = false;
            _armedGrabLine = null;
            _lethalAlertSentThisClimb = false;
            _safeFromLethalSince = -1f;
            _sacrificeReviveUsedThisRun = false;
            _mergedWithPlayer = false;
            _fatalEpisodeNotified = false;
            _awaitingSacrificeDecision = false;
            _decisionGraceRemaining = 0f;
            _giveUpHoldSec = 0f;
            _playerGaveUp = false;
            _petrifyGraceActive = false;
            _allowPetrifyDeathNow = false;
            StatusTrendAnalyzer.Shared.Reset();
            _sacrificeSequenceRunning = false;
            _sacrificeImplosionTriggered = false;
            _sacrificeReviveTriggered = false;
            _postReviveSyncAt = -1f;
            _hasSacrificeReviveAnchor = false;
            _veilAlpha = 0f;
            _veilTargetAlpha = 0f;
            _bannerText = null;
            _nativeBanner?.HideImmediately();
            CleanupGripHandle();
            DeactivateSacrificeAuraFx();
            DeactivateImplosionFx();
            ClearSacrificeMark(broadcast: true);

            if (hadState)
            {
                _log?.LogInfo($"[FallbackRescue] 已重置本局双兜底次数与状态（原因：{reason}）。");
            }
        }

        // ======================== 机制一实现：真实物理致死解算 + 警报 + 自动解除 ========================

        private void TickGripRiskAndTrigger(Character local, bool bridgeOnline)
        {
            if (_gripRescueUsedThisRun || _mergedWithPlayer)
                return;

            if (local.inAirport || local.data.dead || local.data.passedOut || local.data.fullyPassedOut)
            {
                AutoDisarmIfNeeded("玩家不在可攀爬安全状态");
                _lethalAlertSentThisClimb = false;
                _safeFromLethalSince = -1f;
                return;
            }

            bool isWallClimbing = local.data.isClimbing && !local.data.isGrounded && local.data.currentClimbHandle == null;
            bool needEval = isWallClimbing || _gripRescueArmed || _lethalAlertSentThisClimb;
            if (!needEval) return;

            // 每 0.12s 做一次精确物理与射线评估（< 0.005ms，零帧率负担）
            if (Time.unscaledTime - _lastLethalEvalTime >= 0.12f)
            {
                _lastLethalEvalTime = Time.unscaledTime;
                bool companionHasGlider = _controller != null && _controller.Inventory != null && _controller.Inventory.HasAutoGliderProtection;
                _lastAssessment = FallLethalityEstimator.Evaluate(local, companionHasGlider);

                if (!_loggedLivePhysicsOnce && local.refs != null && local.refs.movement != null)
                {
                    _loggedLivePhysicsOnce = true;
                    var mv = local.refs.movement;
                    _log?.LogInfo(
                        $"[FallLethality] 实时活体物理参数已校准：maxGravity={mv.maxGravity:F2}, drag={mv.drag:F3}, fixedDt={Time.fixedDeltaTime:F4}, ascent={_lastAssessment.Ascent}, fallMult={_lastAssessment.FallDamageMultiplier:F2}x");
                }
            }

            // 1. 稳健安全解除判定（带持续时长与悬空净空滞回，杜绝攀爬途中轻点一个小凸台/跳起瞬间误关预备）：
            float safeHoldSec = Mathf.Clamp(_config.GripSafeDisarmHoldSec.Value, 1.0f, 10.0f);
            float keepClearanceM = Mathf.Clamp(_config.GripSafeClearanceKeepMeters.Value, 3.0f, 25.0f);
            bool stillAtDangerousHeight = _lastAssessment.IsLethal || _lastAssessment.GroundClearanceMeters >= keepClearanceM;

            bool clearlySafe;
            float safeDelay = safeHoldSec;
            if (_lastAssessment.HasParachute)
            {
                clearlySafe = true;
                safeDelay = 1.2f;
            }
            else if (local.data.isGrounded)
            {
                if (!stillAtDangerousHeight)
                {
                    // 真正回到安全低落差地面：连续稳站 safeHoldSec 秒后解除（若体力已恢复 >= 85% 可略微提前）
                    clearlySafe = true;
                    safeDelay = local.data.TotalStamina >= 0.85f ? Mathf.Max(2.0f, safeHoldSec * 0.75f) : safeHoldSec;
                }
                else
                {
                    // 脚下净空仍属高危/致死（如半山腰窄凸台）：必须持续站稳且体力回满 >= 90% 才算真正安全，轻踩落点绝不误关！
                    clearlySafe = local.data.TotalStamina >= 0.90f;
                    safeDelay = safeHoldSec + 1.5f;
                }
            }
            else if (isWallClimbing)
            {
                clearlySafe = !stillAtDangerousHeight && local.data.TotalStamina > 0.70f;
                safeDelay = safeHoldSec;
            }
            else
            {
                // 空中跳跃或换抓瞬间绝不计入安全着陆
                clearlySafe = false;
            }

            if (clearlySafe)
            {
                if (_safeFromLethalSince < 0f)
                    _safeFromLethalSince = Time.unscaledTime;

                if (Time.unscaledTime - _safeFromLethalSince >= safeDelay)
                {
                    _lethalAlertSentThisClimb = false;
                    _gripDisarmedByCompanionThisClimb = false;
                    if (_gripRescueArmed)
                    {
                        string reason = _lastAssessment.HasParachute
                            ? "玩家持有自动降落伞（优先使用可消耗降落伞）"
                            : local.data.isGrounded
                                ? $"玩家已连续稳站安全区域 {safeDelay:F1}s（海拔 {local.Center.y:F1}m，净空 {_lastAssessment.GroundClearanceMeters:F1}m，体力 {local.data.TotalStamina:P0}）"
                                : $"玩家已连续脱离致死高空 {safeDelay:F1}s（当前净空 {_lastAssessment.GroundClearanceMeters:F1}m，预计摔伤 {_lastAssessment.PredictedFallInjury:P0}）";
                        AutoDisarmIfNeeded(reason);
                    }
                }
            }
            else
            {
                _safeFromLethalSince = -1f;
            }

            if (!isWallClimbing) return;

            // 2. 自动降落伞与无限体力优先：持有降落伞或处于无限体力 Buff 时直接跳过致死警报与兜底触发！
            if (_lastAssessment.HasParachute || !_lastAssessment.IsLethal || HasInfiniteStamina(local))
                return;

            // 3. 在线模式高空致死预警：默认同步开启临时自动预备（0ms 消除推理延迟），并明确告知伴侣可随时 disarm 撤回
            if (bridgeOnline && !_lethalAlertSentThisClimb)
            {
                float alertStamThreshold = Mathf.Clamp(_config.GripAlertStaminaThreshold.Value, 0.10f, 0.90f);
                if (local.data.TotalStamina <= alertStamThreshold)
                {
                    _lethalAlertSentThisClimb = true;
                    if (_config.GripAutoArmOnLethalRisk.Value &&
                        !_gripRescueArmed &&
                        !_gripDisarmedByCompanionThisClimb)
                    {
                        _gripRescueArmed = true;
                        _safeFromLethalSince = -1f;
                        _log?.LogInfo("[GripRescue] 检测到高空致死风险，已自动开启临时预备（仅常规与额外体力双双耗尽打叉下滑时才触发；伴侣可随时 disarm 撤回）。");
                    }
                    EmitClimbLethalRisk(local, _lastAssessment);
                }
            }

            // 4. 触发判定：
            //    - 在线模式：必须伴侣已明确 arm（开启短时预备）！
            //    - 离线模式：仅当配置 OfflineAutoGripRescue == true！
            bool allowFallbackTrigger = bridgeOnline
                ? _gripRescueArmed
                : (_config != null && _config.OfflineAutoGripRescue.Value);

            if (!allowFallbackTrigger) return;

            bool outOfStam = CheckOutOfStamina(local);
            float slideDelay = Mathf.Clamp(_config.GripTriggerSlideDelaySec.Value, 0.10f, 1.5f);
            if (!outOfStam || local.data.outOfStaminaClimbingFor < slideDelay)
                return;

            string lineToSpeak = bridgeOnline ? _armedGrabLine : null;
            StartGripRescue(local, bridgeOnline, lineToSpeak);
        }

        private void EmitClimbLethalRisk(Character local, FallRiskAssessment risk)
        {
            float curStam = Mathf.Max(0f, local.data.currentStamina);
            float extraStam = Mathf.Max(0f, local.data.extraStamina);
            float totalStam = Mathf.Max(0f, local.data.TotalStamina);
            var payload = new ClimbLethalRiskPayload
            {
                PlayerName = !string.IsNullOrWhiteSpace(local.characterName) ? local.characterName : "玩家",
                Biome = StateSampler.ResolveBiomeName(),
                Segment = StateSampler.ResolveSegmentName(),
                Ascent = risk.Ascent,
                FallDamageMultiplier = (float)Math.Round(risk.FallDamageMultiplier, 2),
                AltitudeMeters = (float)Math.Round(local.Center.y, 1),
                GroundClearanceMeters = (float)Math.Round(risk.GroundClearanceMeters, 1),
                HitGround = risk.HitGround,
                Stamina = (float)Math.Round(curStam, 3),
                ExtraStamina = (float)Math.Round(extraStam, 3),
                TotalStamina = (float)Math.Round(totalStam, 3),
                IsOutOfStamina = CheckOutOfStamina(local),
                PermanentStatusSum = (float)Math.Round(risk.PermanentStatusSum, 3),
                PredictedFallInjury = (float)Math.Round(risk.PredictedFallInjury, 3),
                ProjectedPermanentSum = (float)Math.Round(risk.ProjectedPermanentSum, 3),
                EstimatedFallSeconds = (float)Math.Round(risk.EstimatedFallSeconds, 2),
                EstimatedImpactSpeed = (float)Math.Round(risk.EstimatedImpactSpeed, 1),
                GripRescueArmed = _gripRescueArmed,
                CanUseGripRescue = !_gripRescueUsedThisRun && !_mergedWithPlayer
            };

            _log?.LogInfo(
                $"[GripRescue] 检测到高空致死攀爬风险：净空={risk.GroundClearanceMeters:F1}m, 永久状态={risk.PermanentStatusSum:P0}, 预计摔伤={risk.PredictedFallInjury:P0} (Ascent {risk.Ascent}, {risk.FallDamageMultiplier:F1}x), 剩余体力={totalStam:P0}（常规={curStam:P0}+额外={extraStam:P0}） -> 已推送至伴侣决策。");
            OnClimbLethalRiskDetected?.Invoke(payload);
        }

        private void AutoDisarmIfNeeded(string reason)
        {
            if (!_gripRescueArmed) return;
            _gripRescueArmed = false;
            _armedGrabLine = null;
            string summary = $"绝境抓手预备已自动关闭并回归默认不作为状态（原因：{reason}）。";
            _log?.LogInfo($"[GripRescue] {summary}");
            OnNarrativeEdge?.Invoke("grip_rescue_disarmed", "normal", summary);
        }

        private void StartGripRescue(Character local, bool bridgeOnline, string companionLine)
        {
            if (local.refs == null || local.refs.climbing == null)
                return;

            try
            {
                _gripRescueUsedThisRun = true;
                _gripRescueArmed = false; // 触发后自动回归默认不作为！
                _armedGrabLine = null;
                CleanupGripHandle();

                Vector3 handL = GetHandPosition(local, BodypartType.Hand_L, local.Head + Vector3.up * 0.22f - Vector3.right * 0.16f);
                Vector3 handR = GetHandPosition(local, BodypartType.Hand_R, local.Head + Vector3.up * 0.22f + Vector3.right * 0.16f);
                Vector3 handMid = (handL + handR) * 0.5f;

                Vector3 wallForward = Vector3.forward;
                if (local.data.climbNormal.sqrMagnitude > 0.01f)
                {
                    wallForward = -local.data.climbNormal;
                    wallForward.y = 0f;
                }
                if (wallForward.sqrMagnitude < 0.01f && local.data.lookDirection_Flat.sqrMagnitude > 0.01f)
                {
                    wallForward = local.data.lookDirection_Flat;
                    wallForward.y = 0f;
                }
                wallForward = wallForward.sqrMagnitude > 0.001f ? wallForward.normalized : Vector3.forward;
                // 指向岩壁外侧空气（+Z 朝向山壁、-Z 掌心朝向玩家）
                _gripWallOutNormal = -wallForward;

                // 修正凸壁穿模根因：不再沿 wallForward (+0.30m) 硬塞进实心山体，改为在岩壁外侧留出安全净空，
                // 再由 TerrainClearanceHelper (SphereCast + ComputePenetration) 精确推离任意凸岩或反斜面。
                Vector3 safeAirOrigin = local.Head + _gripWallOutNormal * 0.22f;
                Vector3 rawAnchor = handMid + Vector3.up * 0.68f + _gripWallOutNormal * 0.14f;
                _gripBaseAnchorPos = TerrainClearanceHelper.PushOutOfTerrain(
                    rawAnchor,
                    safeAirOrigin,
                    _gripWallOutNormal,
                    clearanceRadius: 0.28f);
                Quaternion gripRot = Quaternion.LookRotation(wallForward, Vector3.up);

                // 优先复用《PEAK》原版带 PhotonView 的 ShittyPiton / ClimbHandle（100% 原生联机挂手、原版交互与松手 RPC、原版裂解音效）
                if (PhotonNetwork.InRoom)
                {
                    try
                    {
                        GameObject spawned = PhotonNetwork.Instantiate(NativeShittyHandResource, _gripBaseAnchorPos, gripRot);
                        if (spawned != null)
                        {
                            _gripHandleGo = spawned;
                            _gripHandle = spawned.GetComponentInChildren<ClimbHandle>(true);
                            _gripPhotonView = spawned.GetComponent<PhotonView>();
                            _gripShittyPiton = spawned.GetComponentInChildren<ShittyPiton>(true);
                            _gripHandleIsNetworked = _gripPhotonView != null;

                            if (_gripShittyPiton != null)
                            {
                                // 由本调度器按用户配置的 GripStableSec / GripCracksToBreak 节奏驱动裂解，避免原版随机 1~5s 提前碎裂；
                                // 仍完整保留 ShittyPiton 原版 cracKSFX / breakSFX / vfx 资产！
                                _gripShittyPiton.enabled = false;
                            }

                            // 本端隐藏原版暗色岩钉子网格，由金色半透明抓手 / 自定义模型呈现在上方
                            Renderer[] rawRenderers = spawned.GetComponentsInChildren<Renderer>(true);
                            for (int i = 0; i < rawRenderers.Length; i++)
                            {
                                if (rawRenderers[i] != null) rawRenderers[i].enabled = false;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _log?.LogWarning($"[GripRescue] 联机实例化原版 ShittyPiton 失败，回退本地 ClimbHandle: {ex.Message}");
                    }
                }

                if (_gripHandleGo == null || _gripHandle == null)
                {
                    if (_gripHandleGo != null)
                    {
                        Destroy(_gripHandleGo);
                        _gripHandleGo = null;
                    }
                    _gripHandleIsNetworked = false;
                    _gripPhotonView = null;
                    _gripShittyPiton = null;

                    _gripHandleGo = new GameObject("PeakCompanion_GripPiton");
                    DontDestroyOnLoad(_gripHandleGo);
                    _gripHandleGo.transform.position = _gripBaseAnchorPos;
                    _gripHandleGo.transform.rotation = gripRot;

                    var col = _gripHandleGo.AddComponent<SphereCollider>();
                    col.radius = 0.55f;
                    col.isTrigger = true;
                    int interactLayer = LayerMask.NameToLayer("Interactible");
                    if (interactLayer >= 0) _gripHandleGo.layer = interactLayer;

                    _gripHandle = _gripHandleGo.AddComponent<ClimbHandle>();
                }

                _gripTag = _gripHandle.gameObject.GetComponent<CompanionGripTag>() ?? _gripHandle.gameObject.AddComponent<CompanionGripTag>();
                _gripTag.DisplayLabel = Loc.F("{0}的手", "{0}'s Hand", Loc.Name);
                _gripTag.IsExpired = false;

                _gripActive = true;
                _gripPlayerHanging = true;
                _gripLatchStartTime = Time.unscaledTime;
                _gripNeedsInputRelease = true;
                _gripHangSeconds = 0f;
                _gripBreaking = false;
                _gripSinceLastCrack = 0f;
                _gripCracksDone = 0;
                _gripUnhungSince = -1f;

                _gripHandle.onHangStart += OnPlayerRegrabbedGrip;
                _gripHandle.onHangStop += OnPlayerUnhungFromGrip;

                local.refs.climbing.StopAnyClimbing();
                if (_gripHandleIsNetworked && _gripPhotonView != null)
                {
                    _gripPhotonView.RPC("RPCA_Hang", RpcTarget.All, local.photonView);
                }
                else
                {
                    _gripHandle.RPCA_Hang(local.photonView);
                }
                SuppressResidualClimbInputs(local);

                BuildGripVisuals(_gripHandleGo.transform, local);

                // 第 0 帧即刻多感官反馈：震屏 + 金色抓握火花 + 清脆抓取音效 + 原生风格短横幅，让玩家瞬间确认「已被拉住」
                TriggerCameraShake(_gripBaseAnchorPos, 1.55f, 0.24f);
                EmitGripSparks(26, new Color(1f, 0.88f, 0.45f, 1f));
                _controller?.SfxSynth?.PlayReunionChime();
                ShowNarrativeBanner(
                    Loc.F("{0}拉住了你的手！先稳住喘口气", "{1} CAUGHT YOUR HAND! CATCH YOUR BREATH", Loc.Name, Loc.NameUpper),
                    1.95f);

                _controller?.EnterGripRescueState();

                // 严格遵循 Cortico Philosophy：
                // - 在线模式：只有伴侣自己显式传入 companionLine 才弹出气泡，绝不硬编码替 Persona 说话！
                // - 离线模式（无 Persona）：允许展示简洁的内置提示气泡。
                if (bridgeOnline)
                {
                    if (!string.IsNullOrWhiteSpace(companionLine))
                    {
                        _controller?.ShowRescueBubble(companionLine, "worried");
                    }
                }
                else if (_config.EnableOfflineBubbles.Value)
                {
                    _controller?.ShowRescueBubble(Loc.T("抓紧我！先喘口气回体力！", "Hold on tight! Catch your breath!"), "worried");
                }

                string modeLabel = _gripUsingNativeGoldenHand
                    ? "原版半透明金色抓手"
                    : (_gripUsingCustomHandGlb
                        ? "自定义3D手部模型"
                        : (_gripUsingTrueFormPng ? "2D真身立绘" : "默认光翼光带"));
                int maxCracksCfg = Mathf.Clamp(_config.GripCracksToBreak.Value, 2, 6);
                float intervalCfg = Mathf.Clamp(_config.GripCrackIntervalSec.Value, 0.5f, 4.0f);
                float stableCfg = Mathf.Clamp(_config.GripStableSec.Value, 0.4f, 6.0f);
                float totalHoldSec = stableCfg + (maxCracksCfg - 1) * intervalCfg;
                string summary =
                    $"绝境抓手已触发（形态={modeLabel}，海拔 {local.Center.y:F1}m，脚下净空 {_lastAssessment.GroundClearanceMeters:F1}m，本局 1/1 次数已消耗，预备态已自动关闭）；玩家已收到首帧抓握反馈并按 0.2/s 恢复体力，风化裂解共 {maxCracksCfg} 段（每段 {intervalCfg:F1}s，总抓持约 {totalHoldSec:F1}s）。";
                _log?.LogInfo($"[GripRescue] {summary}");
                OnNarrativeEdge?.Invoke("grip_rescue_triggered", "high", summary);
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[GripRescue] 启动绝境抓手失败: {ex.Message}");
                CleanupGripHandle();
            }
        }

        private void OnPlayerUnhungFromGrip()
        {
            if (!_gripActive) return;

            bool wasBroken = _gripCracksDone >= Mathf.Clamp(_config.GripCracksToBreak.Value, 2, 6);
            _gripPlayerHanging = false;
            _gripUnhungSince = Time.unscaledTime;

            if (!wasBroken)
            {
                Character local = StateSampler.TryGetLocalCharacter();
                float stam = local != null && local.data != null ? local.data.TotalStamina : 0f;
                _controller?.ExitGripRescueToReturning("happy");
                OnNarrativeEdge?.Invoke(
                    "grip_rescue_released",
                    "normal",
                    $"玩家已主动脱离你的抓手（当前总体力 {stam:P0}），临时挂点将在 {_config.GripDespawnAfterReleaseSec.Value:F0} 秒后自动消散。");
                _log?.LogInfo("[GripRescue] 玩家已主动脱离抓手，临时抓手挂点进入 5 秒消散倒计时。");
            }
        }

        public bool ShouldBlockAccidentalGripCancel(Character ch, bool grabWall)
        {
            if (!_gripActive || !_gripPlayerHanging || _gripHandle == null || (_gripTag != null && _gripTag.IsExpired) || ch == null || ch.data == null)
                return false;
            if (ch.data.dead || ch.data.passedOut || ch.data.fullyPassedOut)
                return false;
            if (!grabWall)
                return false;

            float sinceLatch = Time.unscaledTime - _gripLatchStartTime;
            // 显式按 E（interact）或 Space（jump）脱离挂点时，仅做极短防抖（0.22s）后立刻放行
            if (ch.input != null && (ch.input.interactWasPressed || ch.input.jumpWasPressed))
            {
                return sinceLatch < 0.22f;
            }

            // 仍在初挂 0.95s 缓冲期内，或玩家尚未松开触发前按住的 LMB / WASD 攀爬键 -> 阻止 HandleClimbHandle 误把人甩回岩壁
            return sinceLatch < 0.95f || _gripNeedsInputRelease;
        }

        private static void SuppressResidualClimbInputs(Character local)
        {
            if (local == null || local.refs == null || local.refs.climbing == null) return;
            try
            {
                CharacterClimbing climbing = local.refs.climbing;
                if (ClimbingHandleOffsetField != null)
                    ClimbingHandleOffsetField.SetValue(climbing, Vector2.zero);
                if (ClimbingToggleField != null)
                    ClimbingToggleField.SetValue(climbing, false);
                if (local.data != null)
                    local.data.sincePressClimb = 1f;
                bool primaryHeld = (local.input != null && local.input.usePrimaryIsPressed) || Input.GetMouseButton(0);
                if (primaryHeld && ClimbingLettingGoField != null)
                    ClimbingLettingGoField.SetValue(climbing, true);
            }
            catch { }
        }

        private void TickActiveGripHandle(Character local, Camera mainCam, bool bridgeOnline, float dt)
        {
            if (_gripHandle == null || _gripHandleGo == null)
            {
                _gripActive = false;
                return;
            }

            bool stillHungOnMe = local.data.currentClimbHandle == _gripHandle && !local.data.dead && !local.data.fullyPassedOut;
            if (_gripPlayerHanging && !stillHungOnMe)
            {
                OnPlayerUnhungFromGrip();
            }

            if (_gripPlayerHanging)
            {
                float sinceLatch = Time.unscaledTime - _gripLatchStartTime;
                bool primaryHeld = (local.input != null && local.input.usePrimaryIsPressed) || Input.GetMouseButton(0);
                bool moveHeld = local.input != null && local.input.movementInput.sqrMagnitude >= 0.04f;
                if (_gripNeedsInputRelease && !primaryHeld && !moveHeld)
                {
                    _gripNeedsInputRelease = false;
                }

                // 在初挂缓冲或尚未松开旧攀爬按键期间，持续归零 handleOffset，避免玩家只是惯性按着 W+左键就被自动甩回墙上
                if ((_gripNeedsInputRelease || sinceLatch < 0.95f) && local.refs != null && local.refs.climbing != null && ClimbingHandleOffsetField != null)
                {
                    ClimbingHandleOffsetField.SetValue(local.refs.climbing, Vector2.zero);
                }

                _gripHangSeconds += dt;
                float stableSec = Mathf.Clamp(_config.GripStableSec.Value, 0.4f, 6.0f);
                float crackInterval = Mathf.Clamp(_config.GripCrackIntervalSec.Value, 0.5f, 4.0f);
                int maxCracks = Mathf.Clamp(_config.GripCracksToBreak.Value, 2, 6);

                if (!_gripBreaking && _gripHangSeconds >= stableSec)
                {
                    _gripBreaking = true;
                    _gripSinceLastCrack = 0f;
                    ExecuteGripCrack(local, bridgeOnline, maxCracks, crackInterval);
                    if (!_gripActive) return;
                }
                else if (_gripBreaking)
                {
                    _gripSinceLastCrack += dt;
                    if (_gripSinceLastCrack >= crackInterval)
                    {
                        _gripSinceLastCrack = 0f;
                        ExecuteGripCrack(local, bridgeOnline, maxCracks, crackInterval);
                        if (!_gripActive) return;
                    }
                }
            }
            else
            {
                if (_gripUnhungSince < 0f) _gripUnhungSince = Time.unscaledTime;
                float despawnSec = Mathf.Clamp(_config.GripDespawnAfterReleaseSec.Value, 1.5f, 15.0f);
                if (Time.unscaledTime - _gripUnhungSince >= despawnSec)
                {
                    _log?.LogInfo("[GripRescue] 临时抓手挂点 5 秒消散倒计时结束，已清除。");
                    CleanupGripHandle();
                    return;
                }
            }

            UpdateGripVisuals(local, mainCam, dt);
        }

        private void ExecuteGripCrack(Character local, bool bridgeOnline, int maxCracks, float crackInterval)
        {
            _gripCracksDone++;

            // 物理上的打滑下沉（6.5cm），同步执行凸壁防穿模外推，避免下沉后埋进下方鼓包岩壁
            Vector3 slippedPos = _gripBaseAnchorPos + Vector3.down * 0.065f;
            Vector3? slipSafeAir = local != null ? (Vector3?)(local.Head + _gripWallOutNormal * 0.22f) : null;
            _gripBaseAnchorPos = TerrainClearanceHelper.PushOutOfTerrain(
                slippedPos,
                slipSafeAir,
                _gripWallOutNormal,
                clearanceRadius: 0.26f);
            if (_gripHandleGo != null)
            {
                _gripHandleGo.transform.position = _gripBaseAnchorPos;
            }

            float shakeStrength = 1.8f + _gripCracksDone * 0.85f;
            TriggerCameraShake(_gripBaseAnchorPos, shakeStrength, 0.24f);
            PlayNativePitonSfx(_gripShittyPiton != null ? _gripShittyPiton.cracKSFX : null, _gripBaseAnchorPos);

            Color sparkColor = _gripCracksDone >= maxCracks - 1
                ? new Color(1f, 0.28f, 0.16f, 1f)
                : new Color(1f, 0.65f, 0.22f, 1f);
            EmitGripSparks(18 + _gripCracksDone * 7, sparkColor);

            float curStam = local != null && local.data != null ? local.data.TotalStamina : 0f;
            float remainSec = Mathf.Max(0f, (maxCracks - _gripCracksDone) * crackInterval);

            if (_gripCracksDone == 1)
            {
                if (!bridgeOnline && _config.EnableOfflineBubbles.Value)
                {
                    _controller?.ShowRescueBubble(Loc.T("手在打滑…抓紧找落脚点！", "My grip is slipping... find a ledge!"), "worried");
                }
                else if (bridgeOnline)
                {
                    // 首段风化使用 high 立即直推，避免被搭车积压到 3/4 才与末段同批到达！
                    OnNarrativeEdge?.Invoke(
                        "grip_rescue_cracking",
                        "high",
                        $"你的抓手进入风化打滑阶段（裂解 1/{maxCracks}，距断开剩余约 {remainSec:F1}s，挂点已下沉，玩家当前总体力 {curStam:P0}）。");
                }
            }
            else if (_gripCracksDone == maxCracks - 1)
            {
                if (!bridgeOnline && _config.EnableOfflineBubbles.Value)
                {
                    _controller?.ShowRescueBubble(Loc.T("我快抓不住你了！快跳！", "I'm losing my grip! Jump now!"), "surprised");
                }
                else if (bridgeOnline)
                {
                    OnNarrativeEdge?.Invoke(
                        "grip_rescue_cracking",
                        "high",
                        $"你的抓手接近裂解上限（裂解 {_gripCracksDone}/{maxCracks}，约 {remainSec:F1}s 后将断开，玩家当前总体力 {curStam:P0}）。");
                }
            }
            else if (_gripCracksDone >= maxCracks)
            {
                if (!bridgeOnline && _config.EnableOfflineBubbles.Value)
                {
                    _controller?.ShowRescueBubble(Loc.T("撑不住了…！", "Can't hold on...!"), "worried");
                }

                EmitGripSparks(42, new Color(1f, 0.35f, 0.18f, 1f));
                TriggerCameraShake(_gripBaseAnchorPos, 4.2f, 0.35f);
                PlayNativePitonSfx(_gripShittyPiton != null ? _gripShittyPiton.breakSFX : null, _gripBaseAnchorPos);
                if (_gripShittyPiton != null && _gripShittyPiton.vfx != null)
                {
                    try
                    {
                        _gripShittyPiton.vfx.transform.SetParent(null, true);
                        _gripShittyPiton.vfx.SetActive(true);
                        Destroy(_gripShittyPiton.vfx, 3.0f);
                    }
                    catch { }
                }

                if (_gripTag != null) _gripTag.IsExpired = true;
                _gripPlayerHanging = false;
                try
                {
                    if (local != null && local.refs != null && local.refs.climbing != null && local.data.currentClimbHandle == _gripHandle)
                    {
                        // 保留断落后原生岩壁重抓机制（CancelHandle(true)），让玩家有机会顺势再抓回岩壁
                        local.refs.climbing.CancelHandle(true);
                    }
                }
                catch { }

                _controller?.ExitGripRescueToReturning("worried");
                CleanupGripHandle();
                OnNarrativeEdge?.Invoke(
                    "grip_rescue_broken",
                    "high",
                    $"你的抓手达到风化裂解上限（{maxCracks}/{maxCracks}）并已断开，已触发原生岩壁重抓尝试（玩家当前海拔 {local.Center.y:F1}m，总体力 {curStam:P0}）。");
                _log?.LogInfo("[GripRescue] 伴侣抓手到达风化上限断开，已触发 CancelHandle(true)。");
            }
        }

        private static void PlayNativePitonSfx(SFX_Instance[] sfxArray, Vector3 worldPos)
        {
            if (sfxArray == null || sfxArray.Length == 0) return;
            for (int i = 0; i < sfxArray.Length; i++)
            {
                if (sfxArray[i] != null)
                {
                    try { sfxArray[i].Play(worldPos); } catch { }
                }
            }
        }

        private void BuildGripVisuals(Transform handleTransform, Character local)
        {
            _gripVisualRoot = new GameObject("GripVisualRoot");
            _gripVisualRoot.transform.SetParent(handleTransform, false);
            _gripVisualRoot.transform.localPosition = Vector3.zero;

            string style = (_config != null ? _config.GripVisualMode.Value : "native_golden") ?? "native_golden";
            style = style.Trim().ToLowerInvariant();

            _gripUsingNativeGoldenHand = false;
            _gripUsingCustomHandGlb = false;
            _gripUsingTrueFormPng = false;
            _trueFormTex = null;

            if (style == "custom")
            {
                _gripUsingCustomHandGlb = TryBuildCustomGripHandGlb(_gripVisualRoot.transform, local);
                if (!_gripUsingCustomHandGlb)
                {
                    _trueFormTex = TryLoadTrueFormGripTexture();
                    _gripUsingTrueFormPng = _trueFormTex != null;
                }
                if (!_gripUsingCustomHandGlb && !_gripUsingTrueFormPng)
                {
                    _gripUsingNativeGoldenHand = TryBuildNativeGoldenGripHand(_gripVisualRoot.transform, local);
                }
            }
            else if (style != "light_wings")
            {
                // 默认开箱即用：复用《PEAK》原版抓握手臂 + 半透明金色光灵渲染
                _gripUsingNativeGoldenHand = TryBuildNativeGoldenGripHand(_gripVisualRoot.transform, local);
                if (!_gripUsingNativeGoldenHand)
                {
                    _gripUsingCustomHandGlb = TryBuildCustomGripHandGlb(_gripVisualRoot.transform, local);
                    if (!_gripUsingCustomHandGlb)
                    {
                        _trueFormTex = TryLoadTrueFormGripTexture();
                        _gripUsingTrueFormPng = _trueFormTex != null;
                    }
                }
            }

            Color gold = new Color(1f, 0.85f, 0.42f, 0.92f);
            _auraMat = ShaderHelper.CreateOpaqueMaterial(gold, new Color(1f, 0.72f, 0.25f, 1f), _log);
            _ribbonMat = CreateRibbonMaterial(gold);

            if (_gripUsingTrueFormPng)
            {
                GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
                quad.name = "TrueFormGripPortrait";
                quad.transform.SetParent(_gripVisualRoot.transform, false);
                ShaderHelper.StripAllColliders(quad);

                float aspect = _trueFormTex.height > 0 ? Mathf.Clamp((float)_trueFormTex.width / _trueFormTex.height, 0.4f, 2.0f) : 0.8f;
                float height = 1.48f;
                quad.transform.localScale = new Vector3(height * aspect, height, 1f);
                quad.transform.localPosition = new Vector3(0f, 0.36f, 0.05f);
                _gripTrueFormQuad = quad.transform;

                _trueFormMat = ShaderHelper.CreateTransparentTextureMaterial(_trueFormTex, _log);
                var r = quad.GetComponent<Renderer>();
                if (r != null)
                {
                    r.sharedMaterial = _trueFormMat;
                    r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    r.receiveShadows = false;
                }
            }
            else if (!_gripUsingNativeGoldenHand && !_gripUsingCustomHandGlb)
            {
                _gripWingLeft = CreateWingBlade(_gripVisualRoot.transform, "LightWing_L", new Vector3(-0.34f, 0.14f, -0.05f), Quaternion.Euler(10f, 15f, 28f));
                _gripWingRight = CreateWingBlade(_gripVisualRoot.transform, "LightWing_R", new Vector3(0.34f, 0.14f, -0.05f), Quaternion.Euler(10f, -15f, -28f));
            }

            GameObject ring = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            ring.name = "GripHaloAnchor";
            ring.transform.SetParent(_gripVisualRoot.transform, false);
            ring.transform.localPosition = new Vector3(0f, -0.58f, -0.26f);
            ring.transform.localScale = new Vector3(0.36f, 0.025f, 0.36f);
            ShaderHelper.StripAllColliders(ring);
            var ringRend = ring.GetComponent<Renderer>();
            if (ringRend != null && _auraMat != null)
            {
                ringRend.sharedMaterial = _auraMat;
                ringRend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
            _gripHaloRing = ring.transform;

            _ribbonLeft = CreateTetherRibbon(_gripVisualRoot.transform, "TetherRibbon_L");
            _ribbonRight = CreateTetherRibbon(_gripVisualRoot.transform, "TetherRibbon_R");
            _gripSparks = CreateBurstParticleSystem(_gripVisualRoot.transform, "GripSparks");
        }

        private Transform CreateWingBlade(Transform parent, string name, Vector3 localPos, Quaternion localRot)
        {
            GameObject wing = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            wing.name = name;
            wing.transform.SetParent(parent, false);
            wing.transform.localPosition = localPos;
            wing.transform.localRotation = localRot;
            wing.transform.localScale = new Vector3(0.16f, 0.44f, 0.05f);
            ShaderHelper.StripAllColliders(wing);
            var r = wing.GetComponent<Renderer>();
            if (r != null && _auraMat != null)
            {
                r.sharedMaterial = _auraMat;
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
            return wing.transform;
        }

        private LineRenderer CreateTetherRibbon(Transform parent, string name)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var lr = go.AddComponent<LineRenderer>();
            lr.positionCount = 8;
            lr.useWorldSpace = true;
            lr.startWidth = 0.055f;
            lr.endWidth = 0.028f;
            lr.numCapVertices = 4;
            lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            lr.receiveShadows = false;
            if (_ribbonMat != null) lr.sharedMaterial = _ribbonMat;
            return lr;
        }

        private void UpdateGripVisuals(Character local, Camera mainCam, float dt)
        {
            if (_gripVisualRoot == null || _gripHandleGo == null) return;

            int maxCracks = Mathf.Clamp(_config.GripCracksToBreak.Value, 2, 6);
            float stress = _gripBreaking ? Mathf.Clamp01((float)_gripCracksDone / maxCracks) : 0f;
            float t = Time.unscaledTime;

            Color stageColor = stress < 0.01f
                ? new Color(1.0f, 0.88f, 0.46f, 0.95f)
                : (stress < 0.65f
                    ? Color.Lerp(new Color(1.0f, 0.78f, 0.30f, 0.95f), new Color(1.0f, 0.46f, 0.16f, 0.95f), stress / 0.65f)
                    : Color.Lerp(new Color(1.0f, 0.46f, 0.16f, 0.95f), new Color(1.0f, 0.20f, 0.14f, 0.98f), (stress - 0.65f) / 0.35f));

            float flicker = 1f;
            if (!_gripPlayerHanging && _gripUnhungSince >= 0f)
            {
                float left = Mathf.Clamp(_config.GripDespawnAfterReleaseSec.Value - (t - _gripUnhungSince), 0f, 15f);
                flicker = left < 1.8f ? (0.35f + 0.65f * Mathf.Abs(Mathf.Sin(t * 14f))) : 0.65f;
            }
            else if (stress >= 0.65f)
            {
                flicker = 0.65f + 0.35f * Mathf.Abs(Mathf.Sin(t * 22f));
            }

            Color activeColor = new Color(stageColor.r, stageColor.g, stageColor.b, stageColor.a * flicker);
            ShaderHelper.ApplyColor(_auraMat, activeColor);
            if (_auraMat != null && _auraMat.HasProperty("_EmissionColor"))
                _auraMat.SetColor("_EmissionColor", activeColor * (1.2f + stress * 1.4f));

            float tremorAmp = _gripPlayerHanging ? (0.008f + stress * 0.032f) : 0.003f;
            Vector3 tremor = new Vector3(
                Mathf.Sin(t * (28f + stress * 24f)) * tremorAmp,
                Mathf.Cos(t * (33f + stress * 20f)) * tremorAmp * 0.7f,
                0f);

            Vector3? gripSafeAir = local != null ? (Vector3?)(local.Head + _gripWallOutNormal * 0.24f) : null;

            if (_gripPlayerHanging && _controller != null)
            {
                // 将伴侣悬停位抬高到金色抓手正上方，并用岩体防穿模外推确保在凸壁/反斜面下完整露脸绝不穿墙！
                float companionLiftY = _gripUsingNativeGoldenHand ? 0.44f : 0.22f;
                Vector3 rawCompanionPos = _gripHandleGo.transform.TransformPoint(new Vector3(0f, companionLiftY, -0.06f)) + tremor;
                Vector3 companionAnchor = TerrainClearanceHelper.PushOutOfTerrain(
                    rawCompanionPos,
                    gripSafeAir,
                    _gripWallOutNormal,
                    clearanceRadius: 0.26f);
                _controller.transform.position = companionAnchor;
                if (mainCam != null)
                {
                    Vector3 face = mainCam.transform.position - companionAnchor;
                    face.y *= 0.25f;
                    if (face.sqrMagnitude > 0.001f)
                        _controller.transform.rotation = Quaternion.LookRotation(face.normalized, Vector3.up);
                }
            }

            if (_gripGoldenAnchor != null)
            {
                _gripGoldenAnchor.SetActive(_gripPlayerHanging);
                if (_gripPlayerHanging)
                {
                    // 手掌抓握中心抬至玩家眼前下方并实时外推离开凸壁，彻底杜绝金色抓手插进岩壁穿帮
                    Vector3 rawHandWorld = _gripHandleGo.transform.TransformPoint(new Vector3(0f, -0.42f, -0.15f)) + tremor;
                    Vector3 safeHandWorld = TerrainClearanceHelper.PushOutOfTerrain(
                        rawHandWorld,
                        gripSafeAir,
                        _gripWallOutNormal,
                        clearanceRadius: 0.22f);
                    _gripGoldenAnchor.transform.position = safeHandWorld;
                    _gripGoldenVisual?.UpdateVisual(stress, flicker, t, dt);
                }
            }

            if (_gripGlbAnchor != null)
            {
                _gripGlbAnchor.SetActive(_gripPlayerHanging);
                if (_gripPlayerHanging)
                {
                    Vector3 rawGlbWorld = _gripHandleGo.transform.TransformPoint(new Vector3(0f, -0.18f, -0.14f)) + tremor;
                    _gripGlbAnchor.transform.position = TerrainClearanceHelper.PushOutOfTerrain(
                        rawGlbWorld,
                        gripSafeAir,
                        _gripWallOutNormal,
                        clearanceRadius: 0.22f);
                }
            }

            if (_gripTrueFormQuad != null)
            {
                _gripTrueFormQuad.gameObject.SetActive(_gripPlayerHanging);
                if (_gripPlayerHanging)
                {
                    _gripTrueFormQuad.localPosition = new Vector3(0f, 0.36f, 0.05f) + tremor;
                    if (mainCam != null)
                    {
                        Vector3 dir = _gripTrueFormQuad.position - mainCam.transform.position;
                        dir.y *= 0.25f;
                        if (dir.sqrMagnitude > 0.001f)
                            _gripTrueFormQuad.rotation = Quaternion.LookRotation(dir.normalized, Vector3.up);
                    }
                    ShaderHelper.ApplyColor(_trueFormMat, new Color(1f, Mathf.Lerp(1f, 0.82f, stress), Mathf.Lerp(1f, 0.78f, stress), 1f));
                }
            }

            if (_gripWingLeft != null && _gripWingRight != null)
            {
                _gripWingLeft.gameObject.SetActive(_gripPlayerHanging);
                _gripWingRight.gameObject.SetActive(_gripPlayerHanging);
                if (_gripPlayerHanging)
                {
                    float flap = Mathf.Sin(t * (10f + stress * 16f)) * (12f + stress * 14f);
                    _gripWingLeft.localRotation = Quaternion.Euler(10f, 15f, 28f + flap);
                    _gripWingRight.localRotation = Quaternion.Euler(10f, -15f, -28f - flap);
                }
            }

            if (_gripHaloRing != null)
            {
                _gripHaloRing.Rotate(0f, dt * (60f + stress * 180f), 0f, Space.Self);
                float pulse = 0.34f + Mathf.Sin(t * (5f + stress * 12f)) * 0.04f;
                _gripHaloRing.localScale = new Vector3(pulse, 0.024f, pulse);
            }

            if (_ribbonLeft != null && _ribbonRight != null)
            {
                _ribbonLeft.enabled = _gripPlayerHanging;
                _ribbonRight.enabled = _gripPlayerHanging;
                if (_gripPlayerHanging)
                {
                    float topY = _gripUsingNativeGoldenHand ? 0.24f : 0.02f;
                    Vector3 topL = _gripHandleGo.transform.TransformPoint(new Vector3(-0.14f, topY, -0.06f)) + tremor;
                    Vector3 topR = _gripHandleGo.transform.TransformPoint(new Vector3(0.14f, topY, -0.06f)) + tremor;
                    Vector3 handL = GetHandPosition(local, BodypartType.Hand_L, _gripHandleGo.transform.TransformPoint(new Vector3(-0.14f, -0.7f, -0.3f)));
                    Vector3 handR = GetHandPosition(local, BodypartType.Hand_R, _gripHandleGo.transform.TransformPoint(new Vector3(0.14f, -0.7f, -0.3f)));
                    Color ribbonCol = _gripUsingNativeGoldenHand
                        ? new Color(activeColor.r, activeColor.g, activeColor.b, activeColor.a * 0.45f)
                        : activeColor;

                    UpdateRibbonArc(_ribbonLeft, topL, handL, ribbonCol, stress, t, 0f);
                    UpdateRibbonArc(_ribbonRight, topR, handR, ribbonCol, stress, t, 1.7f);
                }
            }
        }

        private static void UpdateRibbonArc(LineRenderer lr, Vector3 start, Vector3 end, Color col, float stress, float time, float phase)
        {
            lr.startColor = col;
            lr.endColor = new Color(col.r, col.g, col.b, col.a * 0.72f);
            float width = Mathf.Lerp(0.058f, 0.026f, stress);
            lr.startWidth = width;
            lr.endWidth = width * 0.55f;

            int count = lr.positionCount;
            for (int i = 0; i < count; i++)
            {
                float u = i / (float)(count - 1);
                Vector3 p = Vector3.Lerp(start, end, u);
                float bow = Mathf.Sin(u * Mathf.PI);
                float wave = Mathf.Sin(time * (14f + stress * 22f) + u * 6f + phase) * (0.014f + stress * 0.034f) * bow;
                p.x += wave;
                p.z += Mathf.Cos(time * 16f + u * 5f + phase) * (0.01f + stress * 0.02f) * bow;
                lr.SetPosition(i, p);
            }
        }

        private bool TryBuildNativeGoldenGripHand(Transform parent, Character local)
        {
            try
            {
                _gripGoldenAnchor = new GameObject("NativeGoldenGripAnchor");
                _gripGoldenAnchor.transform.SetParent(parent, false);
                _gripGoldenAnchor.transform.localPosition = new Vector3(0f, -0.42f, -0.15f);
                _gripGoldenAnchor.transform.localRotation = Quaternion.identity;

                var visual = new NativeGoldenGripVisual(_log);
                if (visual.Build(_gripGoldenAnchor.transform, local))
                {
                    _gripGoldenVisual = visual;
                    return true;
                }
                visual.Dispose();
                Destroy(_gripGoldenAnchor);
                _gripGoldenAnchor = null;
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[GripRescue] 创建原版半透明金色抓手失败: {ex.Message}");
                if (_gripGoldenVisual != null) { _gripGoldenVisual.Dispose(); _gripGoldenVisual = null; }
                if (_gripGoldenAnchor != null) { Destroy(_gripGoldenAnchor); _gripGoldenAnchor = null; }
            }
            return false;
        }

        private bool TryBuildCustomGripHandGlb(Transform parent, Character local)
        {
            if (string.IsNullOrEmpty(_modelsDir) || !Directory.Exists(_modelsDir)) return false;

            string configured = _config != null ? _config.TrueFormGripGlb.Value : "grip_hand.glb";
            string[] candidates = { configured, "grip_hand.glb", "true_form_grip.glb" };
            string pickedFile = null;
            for (int i = 0; i < candidates.Length; i++)
            {
                string c = candidates[i];
                if (string.IsNullOrWhiteSpace(c)) continue;
                string full = Path.IsPathRooted(c) ? c : Path.Combine(_modelsDir, c.Trim());
                if (File.Exists(full))
                {
                    pickedFile = full;
                    break;
                }
            }
            if (string.IsNullOrEmpty(pickedFile)) return false;

            try
            {
                _gripGlbAnchor = new GameObject("CustomGripHandGlbAnchor");
                _gripGlbAnchor.transform.SetParent(parent, false);
                _gripGlbAnchor.transform.localPosition = new Vector3(0f, -0.18f, -0.14f);
                _gripGlbAnchor.transform.localRotation = Quaternion.identity;

                var loader = new GlbVisualLoader(_modelsDir, pickedFile, _log);
                if (loader.Build(_gripGlbAnchor.transform, 0.56f))
                {
                    _gripGlbVisual = loader;
                    if (local != null && loader.Root != null)
                    {
                        ShaderHelper.TryAlignVisualWithPeakPlayer(loader.Root, local, allowCastShadows: false, _log);
                    }
                    _log?.LogInfo($"[GripRescue] 已加载自定义 3D 抓手模型：{pickedFile}");
                    return true;
                }
                loader.Dispose();
                Destroy(_gripGlbAnchor);
                _gripGlbAnchor = null;
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[GripRescue] 加载自定义 3D 抓手模型失败 ({pickedFile}): {ex.Message}");
                if (_gripGlbVisual != null) { _gripGlbVisual.Dispose(); _gripGlbVisual = null; }
                if (_gripGlbAnchor != null) { Destroy(_gripGlbAnchor); _gripGlbAnchor = null; }
            }
            return false;
        }

        private Texture2D TryLoadTrueFormGripTexture()
        {
            if (string.IsNullOrEmpty(_assetsDir) || !Directory.Exists(_assetsDir)) return null;

            string configured = _config != null ? _config.TrueFormGripImage.Value : "true_form_grip.png";
            string[] candidates =
            {
                configured,
                "true_form_grip.png",
                "grip_rescue.png",
                "true_form.png"
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                string name = candidates[i];
                if (string.IsNullOrWhiteSpace(name)) continue;
                string fullPath = Path.IsPathRooted(name) ? name : Path.Combine(_assetsDir, name.Trim());
                if (!File.Exists(fullPath)) continue;

                try
                {
                    byte[] bytes = File.ReadAllBytes(fullPath);
                    var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    if (ImageConversion.LoadImage(tex, bytes, false))
                    {
                        tex.wrapMode = TextureWrapMode.Clamp;
                        tex.filterMode = FilterMode.Bilinear;
                        _log?.LogInfo($"[GripRescue] 已加载真身抓手立绘 PNG：{fullPath}");
                        return tex;
                    }
                    Destroy(tex);
                }
                catch (Exception ex)
                {
                    _log?.LogWarning($"[GripRescue] 读取真身抓手立绘失败 ({fullPath}): {ex.Message}");
                }
            }

            return null;
        }

        private void CleanupGripHandle()
        {
            _gripActive = false;
            _gripPlayerHanging = false;
            _gripUsingTrueFormPng = false;
            _gripUsingCustomHandGlb = false;
            _gripUsingNativeGoldenHand = false;
            _gripBreaking = false;
            _gripUnhungSince = -1f;

            if (_gripGoldenVisual != null)
            {
                _gripGoldenVisual.Dispose();
                _gripGoldenVisual = null;
            }
            _gripGoldenAnchor = null;

            if (_gripGlbVisual != null)
            {
                _gripGlbVisual.Dispose();
                _gripGlbVisual = null;
            }
            _gripGlbAnchor = null;

            if (_gripHandle != null)
            {
                _gripHandle.onHangStart -= OnPlayerRegrabbedGrip;
                _gripHandle.onHangStop -= OnPlayerUnhungFromGrip;
                _gripHandle = null;
            }
            if (_gripTag != null)
            {
                _gripTag.IsExpired = true;
                _gripTag = null;
            }
            if (_gripHandleGo != null)
            {
                try
                {
                    if (_gripHandleIsNetworked && _gripPhotonView != null && _gripPhotonView.IsMine && PhotonNetwork.InRoom)
                        PhotonNetwork.Destroy(_gripHandleGo);
                    else
                        Destroy(_gripHandleGo);
                }
                catch
                {
                    try { Destroy(_gripHandleGo); } catch { }
                }
                _gripHandleGo = null;
            }
            _gripPhotonView = null;
            _gripShittyPiton = null;
            _gripHandleIsNetworked = false;
            _gripVisualRoot = null;
            _gripTrueFormQuad = null;
            _gripWingLeft = null;
            _gripWingRight = null;
            _gripHaloRing = null;
            _ribbonLeft = null;
            _ribbonRight = null;
            _gripSparks = null;

            if (_trueFormMat != null) { Destroy(_trueFormMat); _trueFormMat = null; }
            if (_trueFormTex != null) { Destroy(_trueFormTex); _trueFormTex = null; }
            if (_auraMat != null) { Destroy(_auraMat); _auraMat = null; }
            if (_ribbonMat != null) { Destroy(_ribbonMat); _ribbonMat = null; }
        }

        // ======================== 机制二实现：真性死亡判定 + 牺牲复活 + 融合 ========================

        private void TickFatalCollapseMonitor(Character local, bool bridgeOnline)
        {
            if (_mergedWithPlayer || _sacrificeSequenceRunning) return;
            if (local.refs != null && local.refs.afflictions != null && local.refs.afflictions.killedByDagger) return;

            // 每帧以统一短窗连续采样器同步推进趋势（仅按 0.16s 写环，倒地瞬间自动清零，绝不残留倒地前踩火惯性）
            if (!local.inAirport && !local.data.dead)
            {
                StatusTrendAnalyzer.Shared.Sample(local);
            }

            bool collapsed = local.data.passedOut || local.data.fullyPassedOut || local.data.shouldPetrify;
            if (!collapsed || local.data.dead || local.inAirport)
            {
                if (!collapsed)
                {
                    _fatalEpisodeNotified = false;
                    _awaitingSacrificeDecision = false;
                    _decisionGraceRemaining = 0f;
                    _giveUpHoldSec = 0f;
                    _playerGaveUp = false;
                    _petrifyGraceActive = false;
                    _allowPetrifyDeathNow = false;
                }
                return;
            }

            if (_playerGaveUp) return;
            EvaluateFatalCollapse(local, bridgeOnline, fromPassOutEvent: false);
        }

        private void EvaluateFatalCollapse(Character local, bool bridgeOnline, bool fromPassOutEvent)
        {
            if (_mergedWithPlayer || _sacrificeSequenceRunning || local.data.dead || local.inAirport || _playerGaveUp)
                return;
            if (local.refs != null && local.refs.afflictions != null && local.refs.afflictions.killedByDagger)
                return;

            float statusSum = local.refs != null && local.refs.afflictions != null ? local.refs.afflictions.statusSum : 0f;
            float permanentSum = FallLethalityEstimator.ComputePermanentStatusSum(local);
            float tempSum = Mathf.Max(0f, statusSum - permanentSum);
            float weightVal = 0f;
            try
            {
                if (local.refs != null && local.refs.afflictions != null)
                    weightVal = Mathf.Max(0f, local.refs.afflictions.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Weight));
            }
            catch { }
            float permWithoutWeight = Mathf.Max(0f, permanentSum - weightVal);

            CollapseDiagnosisDto diag = StatusTrendAnalyzer.Shared.BuildCollapseDiagnosis(local, null, permanentSum, tempSum);

            bool hasMeaningfulTemp = FallLethalityEstimator.HasMeaningfulTempStatuses(local, true);
            bool nobodyAlive = FallLethalityEstimator.NobodyIsAlive(local, true);
            bool willZombify = local.refs != null && local.refs.afflictions != null && local.refs.afflictions.willZombify;
            bool shouldPetrify = local.data.shouldPetrify;
            bool hasCheckpoint = false;
            try { hasCheckpoint = local.WillDoCheckpoint(out _); } catch { }
            bool isCarried = local.data.carrier != null;
            float deathTimer = Mathf.Clamp01(local.data.deathTimer);

            // 1) 持续动态重算确认真性死亡：
            //    - 扣除未丢弃背包负重后永久状态仍 >= 100%，或已进入 fullyPassedOut（已完成 DropAllItems）且 !hasMeaningfulTemp；
            //    - 或孢子尸变 / 石化条满，在突破阈值的当帧立刻判定为真死！
            //    （避免“85% 重伤 + 20% 背包负重”在 1s PassOutDone 丢包前被误判为真死！）
            bool isImmediateTrueDeath =
                shouldPetrify ||
                willZombify ||
                (!hasMeaningfulTemp && (local.data.fullyPassedOut || permWithoutWeight >= 1.0f));

            // 2) 可自愈晕倒（hasMeaningfulTemp == true）：
            //    在 0.00 -> 0.985 整段期间绝不提前误报（把完整 59 秒自愈窗口留给玩家）；
            //    只有倒计时真正触及 0.985 死线且 statusSum 仍 >= 100% 未能自愈时，才在死线前最后一刻暂挂并通知！
            bool isDeadlineReached =
                local.data.fullyPassedOut &&
                deathTimer >= BrinkDeathTimerThreshold &&
                statusSum >= 1.0f &&
                !isCarried &&
                !hasCheckpoint;

            if (!isImmediateTrueDeath && !isDeadlineReached)
                return;

            float fullDurationSec = (isImmediateTrueDeath && nobodyAlive) ? 10f : 60f;
            float remainingSec = Mathf.Max(0f, (1f - deathTimer) * fullDurationSec);
            float graceSec = Mathf.Clamp(_config.SacrificeDecisionGraceSec.Value, 2f, 25f);

            // 离线模式：仅在真正抵达 0.985 死线且 statusSum 仍 >= 100% 时才触发自动牺牲（绝不抢走自然苏醒窗口）
            if (!bridgeOnline)
            {
                if (!_sacrificeReviveUsedThisRun &&
                    _config.OfflineAutoSacrificeRevive.Value &&
                    local.data.fullyPassedOut &&
                    deathTimer >= BrinkDeathTimerThreshold &&
                    statusSum >= 1.0f &&
                    !isCarried &&
                    !hasCheckpoint)
                {
                    string offlineLine = _config.EnableOfflineBubbles.Value
                        ? Loc.T("别怕…这次换我来撑住你，去下一处篝火等我。", "Don't be scared... I'll carry you this time. Meet me at the next campfire.")
                        : null;
                    BeginSacrificeReviveSequence(local, bridgeOnline: false, explicitLine: offlineLine);
                }
                return;
            }

            // 在线模式：仅当确认真死（包括晕倒中途恶化突破真死阈值、石化定身）或倒计时真正触及 0.985 死线时推送纯事实事件
            if (!_fatalEpisodeNotified && (fromPassOutEvent || local.data.passedOut || local.data.fullyPassedOut || shouldPetrify))
            {
                _fatalEpisodeNotified = true;
                bool canSacrifice = !_sacrificeReviveUsedThisRun && !_mergedWithPlayer;
                if (canSacrifice)
                {
                    _awaitingSacrificeDecision = true;
                    _decisionGraceRemaining = graceSec;
                }

                string statusTrend = diag.StatusTrend;
                float? estRecoverSec = diag.EstimatedRecoverSeconds;

                string triggerKind = isImmediateTrueDeath ? "permanent_fatal" : "death_timer_deadline";
                List<AliveTeammateHintDto> aliveTeammates = CollectAliveTeammates(local, out float? nearestDist);

                string reason;
                if (shouldPetrify)
                {
                    reason = $"shouldPetrify=true（石化已满 100%，玩家已化作石像定身，死亡判定已暂挂 {graceSec:F0} 秒等待决策）";
                }
                else if (willZombify)
                {
                    reason = "willZombify=true（孢子感染达到尸变阈值，确认真性死亡）";
                }
                else if (!hasMeaningfulTemp)
                {
                    reason = $"HasMeaningfulTempStatuses=false（扣除可消退临时状态 {tempSum:P0} 后，永久状态已达 {permanentSum:P0} >= 100%，无法自然苏醒）";
                }
                else
                {
                    string trendDesc = diag.Kind == "recovering"
                        ? (estRecoverSec.HasValue ? $"当前状态仍在回落中（约 {estRecoverSec.Value:F1}s 后可跌破 100% 自愈）" : "当前状态仍在缓慢回落中")
                        : (diag.Kind == "hazard_worsening"
                            ? (!string.IsNullOrEmpty(diag.RisingHazard) ? $"当前仍在持续受创（{diag.RisingHazard}）" : "当前状态仍在持续恶化上升")
                            : (diag.Kind == "cooldown_pending"
                                ? "已离源等待原生冷却，但已来不及在死线前自愈"
                                : "当前状态停滞未消退"));
                    reason = $"已触及倒计时死线（deathTimer={deathTimer:F3}，statusSum={statusSum:P0} >= 100% 尚未自然苏醒；{trendDesc}）";
                }

                var payload = new FatalCollapsePayload
                {
                    PlayerName = !string.IsNullOrWhiteSpace(local.characterName) ? local.characterName : "玩家",
                    Biome = StateSampler.ResolveBiomeName(),
                    Segment = StateSampler.ResolveSegmentName(),
                    AltitudeMeters = (float)Math.Round(local.Center.y, 1),
                    IsTrueDeath = true,
                    TriggerKind = triggerKind,
                    Reason = reason,
                    RemainingSeconds = (float)Math.Round(remainingSec, 1),
                    DecisionGraceSeconds = canSacrifice ? (float)Math.Round(graceSec, 1) : 0f,
                    DeathTimer = (float)Math.Round(deathTimer, 3),
                    HasMeaningfulTempStatuses = hasMeaningfulTemp,
                    PermanentStatusSum = (float)Math.Round(permanentSum, 3),
                    TempStatusSum = (float)Math.Round(tempSum, 3),
                    StatusSumDeltaPerSec = diag.StatusSumDeltaPerSec,
                    StatusTrend = statusTrend,
                    TempStatusDeltaPerSec = diag.TempStatusDeltaPerSec,
                    TempStatusTrend = diag.TempStatusTrend,
                    EstimatedRecoverSeconds = estRecoverSec,
                    WillZombify = willZombify,
                    ShouldPetrify = shouldPetrify,
                    PlayerHoldingGiveUp = local.input != null && local.input.interactIsPressed,
                    HasCheckpointFlag = hasCheckpoint,
                    IsCarried = isCarried,
                    CanSacrificeRevive = canSacrifice,
                    SacrificeAlreadyUsedThisRun = _sacrificeReviveUsedThisRun,
                    NearestAliveTeammateMeters = nearestDist.HasValue ? (float?)Math.Round(nearestDist.Value, 1) : null,
                    AliveTeammates = aliveTeammates,
                    Afflictions = CaptureAfflictions(local)
                };

                _log?.LogInfo($"[SacrificeRevive] 触发致死决策事件 [{triggerKind}]（{reason}，剩余约 {remainingSec:F1}s，存活队友={aliveTeammates.Count}），已推送至桌宠。");
                OnFatalCollapseDetected?.Invoke(payload);
            }
        }

        private void BeginSacrificeReviveSequence(Character local, bool bridgeOnline, string explicitLine)
        {
            CleanupGripHandle();
            DeactivateSacrificeAuraFx();
            DeactivateImplosionFx();

            _sacrificeReviveUsedThisRun = true;
            _awaitingSacrificeDecision = false;
            _decisionGraceRemaining = 0f;
            _petrifyGraceActive = false;
            _allowPetrifyDeathNow = false;
            _sacrificeSequenceRunning = true;
            _sacrificeSequenceStart = Time.unscaledTime;
            _sacrificeImplosionTriggered = false;
            _sacrificeReviveTriggered = false;
            _sacrificeFarewellText = explicitLine;
            _sacrificeDroppedItemName = string.Empty;

            // 记录玩家生前安全坐标（避开原版死亡虚空暂存点 DeathPos=(0,5000,-5000)），防止极端竞态下在虚空复活下坠
            _hasSacrificeReviveAnchor = TryResolveSafeLivingPos(local, out _sacrificeReviveAnchorPos);

            Camera cam = ScoutCamera.ResolveMainCamera();
            Vector3 startPos = ResolveSacrificeSpotlightPos(local, cam, 0f);

            if (_controller != null)
            {
                _controller.transform.position = startPos;
                if (cam != null)
                {
                    Vector3 lookCam = cam.transform.position - startPos;
                    lookCam.y *= 0.35f;
                    if (lookCam.sqrMagnitude > 0.001f)
                        _controller.transform.rotation = Quaternion.LookRotation(lookCam.normalized, Vector3.up);
                }

                _controller.SetExpressionTimed("worried", 4.0f, playVfx: true, forceVfx: true);
                _controller.SfxSynth?.PlaySacrificeGather();

                // 在线模式下：只有伴侣自己显式传入 farewellText 才弹出气泡，绝不替 Persona 编造！
                if (!string.IsNullOrWhiteSpace(_sacrificeFarewellText))
                {
                    _controller.ShowRescueBubble(_sacrificeFarewellText, "worried");
                }
            }

            ActivateSacrificeAuraFx(startPos);
            TriggerCameraShake(GetSafeTorsoPos(local), 0.75f, 0.35f);

            _veilTargetAlpha = 0.16f;
            _veilFadeSpeed = 0.22f;
            ShowNarrativeBanner(
                Loc.F("{0}正在化作微光…", "{1} DISSOLVES INTO LIGHT...", Loc.Name, Loc.NameUpper),
                2.8f);

            _log?.LogInfo($"[SacrificeRevive] 启动三幕式牺牲复活光柱演出（3.45s，online={bridgeOnline}, hasLine={!string.IsNullOrWhiteSpace(_sacrificeFarewellText)}）。");
        }

        private Vector3 ResolveSacrificeSpotlightPos(Character local, Camera mainCam, float act1T)
        {
            Vector3 torso = GetSafeTorsoPos(local);
            if (mainCam != null)
            {
                Transform ct = mainCam.transform;
                float dist = Mathf.Lerp(1.22f, 0.96f, act1T);
                float lift = Mathf.Lerp(0.14f, -0.02f, act1T);
                return ct.position + ct.forward * dist + ct.up * lift;
            }
            return torso + Vector3.up * Mathf.Lerp(1.08f, 0.68f, act1T);
        }

        private void TickSacrificeSequence(Character local, Camera mainCam, float dt)
        {
            if (!_sacrificeSequenceRunning) return;

            float elapsed = Time.unscaledTime - _sacrificeSequenceStart;
            Vector3 torso = GetSafeTorsoPos(local);

            // 第一幕（0.00s -> 1.35s）：飞至镜头正前方聚光、光环与光柱旋转汇聚、机身微微膨大发光
            if (!_sacrificeImplosionTriggered)
            {
                float act1T = Mathf.Clamp01(elapsed / 1.35f);
                Vector3 spotPos = ResolveSacrificeSpotlightPos(local, mainCam, act1T);

                if (_controller != null)
                {
                    _controller.transform.position = Vector3.Lerp(_controller.transform.position, spotPos, 1f - Mathf.Exp(-10f * dt));
                    if (mainCam != null)
                    {
                        Vector3 lookCam = mainCam.transform.position - _controller.transform.position;
                        lookCam.y *= 0.35f;
                        if (lookCam.sqrMagnitude > 0.001f)
                            _controller.transform.rotation = Quaternion.Slerp(
                                _controller.transform.rotation,
                                Quaternion.LookRotation(lookCam.normalized, Vector3.up),
                                Mathf.Clamp01(dt * 8f));
                    }

                    float pulse = 1.0f + act1T * 0.34f + Mathf.Sin(elapsed * 16f) * 0.045f * act1T;
                    _controller.SetVisualScaleMultiplier(pulse);
                }

                UpdateSacrificeAuraFx(
                    _controller != null ? _controller.transform.position : spotPos,
                    act1T,
                    dt);

                if (elapsed >= 1.35f)
                {
                    _sacrificeImplosionTriggered = true;
                    _sacrificeBurstOrigin = _controller != null ? _controller.transform.position : spotPos;

                    _controller?.SetVisualScaleMultiplier(1.0f);
                    DeactivateSacrificeAuraFx();

                    _mergedWithPlayer = true;

                    // 伴侣化光消失瞬间同步掉落背包内携带物品（若玩家此刻滞留死亡暂存虚空，则优先落于生前安全锚点或延后至复活传回后落于身旁）
                    bool localInDeathVoid = local != null && IsNearDeathVoidPos(local.Center);
                    Vector3? bagDropPos = null;
                    bool dropBagNow = false;
                    if (!localInDeathVoid && !IsNearDeathVoidPos(_sacrificeBurstOrigin))
                    {
                        bagDropPos = _sacrificeBurstOrigin;
                        dropBagNow = true;
                    }
                    else if (_hasSacrificeReviveAnchor && !IsNearDeathVoidPos(_sacrificeReviveAnchorPos))
                    {
                        bagDropPos = _sacrificeReviveAnchorPos + Vector3.up * 0.45f;
                        dropBagNow = true;
                    }
                    else if (TryResolveSafeLivingPos(local, out Vector3 safeLivingPos))
                    {
                        bagDropPos = safeLivingPos + Vector3.up * 0.45f;
                        dropBagNow = true;
                    }

                    if (_controller != null)
                    {
                        _controller.EnterMergedWithPlayerState(bagDropPos, dropBagNow, out string droppedBagName);
                        if (!string.IsNullOrWhiteSpace(droppedBagName))
                        {
                            _sacrificeDroppedItemName = droppedBagName;
                        }
                    }
                    OnCompanionVanishedInWorld?.Invoke();

                    ActivateSacrificeImplosionFx(_sacrificeBurstOrigin);
                    TriggerCameraShake(torso, 2.2f, 0.45f);

                    _veilTargetAlpha = 0.36f;
                    _veilFadeSpeed = 0.30f;
                }
                return;
            }

            // 第二幕（1.35s -> 2.75s）：4 条螺旋光带与 180 颗光粒持续汇入胸口
            if (!_sacrificeReviveTriggered)
            {
                float act2T = Mathf.Clamp01((elapsed - 1.35f) / 1.40f);
                UpdateSacrificeRibbons(_sacrificeBurstOrigin, torso, act2T, elapsed);

                if (elapsed >= 2.75f)
                {
                    // 第三幕（2.75s）：暖金超新星爆发、清零全状态（含石化）、套奶白金同款原生无敌、凝结脚下安全平台！
                    _sacrificeReviveTriggered = true;
                    CompanionBalanceRules rules = CompanionBalancePolicy.Resolve(_config);
                    CleanseAndRevivePlayer(local, rules);
                    _controller?.SfxSynth?.PlaySacrificeReviveChord();

                    _veilAlpha = Mathf.Max(_veilAlpha, 0.42f);
                    _veilTargetAlpha = 0f;
                    _veilFadeSpeed = 0.34f;

                    string banner = Loc.T(
                        $"{Loc.Name}化光护体 · {rules.SacrificeInvincibilitySec:F0}秒无敌 · 印记铭身 · 下处篝火重聚",
                        $"{Loc.NameUpper} BECAME LIGHT · {rules.SacrificeInvincibilitySec:F0}S SHIELD · MARKED · NEXT CAMPFIRE");
                    ShowNarrativeBanner(banner, 4.6f);
                }
                return;
            }

            // 第三幕收尾（2.75s -> 3.45s）：余晖渐隐，结束仪式锁
            if (elapsed >= 3.45f)
            {
                _sacrificeSequenceRunning = false;
                HideSacrificeRibbons();
            }
        }

        private void TickPostReviveNetworkSync(Character local)
        {
            if (_postReviveSyncAt < 0f || Time.unscaledTime < _postReviveSyncAt)
                return;

            _postReviveSyncAt = -1f;
            if (local == null || local.data == null) return;
            if (local.data.dead || local.data.passedOut || local.data.fullyPassedOut) return;

            try
            {
                local.data.passOutValue = 0f;
                local.data.deathTimer = 0f;
                local.data.fallSeconds = 0f;
                local.refs?.ragdoll?.ToggleCollision(true);
                if (local.photonView != null && local.photonView.IsMine)
                {
                    local.photonView.RPC("RPCA_UnFall", RpcTarget.All);
                    local.data.PushAll();
                }
                local.refs?.afflictions?.PushStatuses();
                local.refs?.afflictions?.PushAfflictions();
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[SacrificeRevive] 复活后二次联机状态保底同步异常: {ex.Message}");
            }
        }

        private static readonly FieldInfo LastLivingPosField =
            typeof(Character).GetField("LastLivingPosition", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly PropertyInfo LastLivingPosProp =
            typeof(Character).GetProperty("LastLivingPosition", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo DebugLastDiedField =
            typeof(Character).GetField("debugLastDied", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private static bool IsNearDeathVoidPos(Vector3 pos)
        {
            Vector3 deathPos = Character.DeathPos();
            return Vector3.Distance(pos, deathPos) < 350f || pos.y > 4200f;
        }

        private static bool TryResolveSafeLivingPos(Character local, out Vector3 safePos)
        {
            safePos = Vector3.zero;
            if (local == null) return false;

            try
            {
                Vector3 center = local.Center;
                if (center.sqrMagnitude > 0.01f && !IsNearDeathVoidPos(center))
                {
                    safePos = center;
                    return true;
                }
            }
            catch { }

            try
            {
                if (LastLivingPosProp != null && LastLivingPosProp.GetValue(local) is Vector3 lp && lp.sqrMagnitude > 0.01f && !IsNearDeathVoidPos(lp))
                {
                    safePos = lp;
                    return true;
                }
                if (LastLivingPosField != null && LastLivingPosField.GetValue(local) is Vector3 lf && lf.sqrMagnitude > 0.01f && !IsNearDeathVoidPos(lf))
                {
                    safePos = lf;
                    return true;
                }
                if (DebugLastDiedField != null && DebugLastDiedField.GetValue(local) is Vector3 dd && dd.sqrMagnitude > 0.01f && !IsNearDeathVoidPos(dd))
                {
                    safePos = dd;
                    return true;
                }
            }
            catch { }

            return false;
        }

        private void EnsureNotStrandedAtDeathPos(Character local)
        {
            if (local == null) return;
            try
            {
                if (!IsNearDeathVoidPos(local.Center))
                    return;

                Vector3 targetPos;
                if (_hasSacrificeReviveAnchor && !IsNearDeathVoidPos(_sacrificeReviveAnchorPos))
                {
                    targetPos = _sacrificeReviveAnchorPos;
                }
                else if (!TryResolveSafeLivingPos(local, out targetPos))
                {
                    return;
                }

                _log?.LogWarning($"[SacrificeRevive] 检测到复活坐标异常滞留于死亡暂存区 {local.Center}，已强制传回生前安全位 {targetPos}。");
                WarpPlayerMethod?.Invoke(local, new object[] { targetPos + Vector3.up * 0.45f, true });
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[SacrificeRevive] 死亡暂存区传回保护异常: {ex.Message}");
            }
        }

        private void CleanseAndRevivePlayer(Character local, CompanionBalanceRules rules)
        {
            if (local == null || local.data == null) return;

            try
            {
                // 1) 清零含诅咒与石化在内的全部负面状态，解除石像定身并回满体力
                if (local.refs != null && local.refs.afflictions != null)
                {
                    local.refs.afflictions.RemoveAllThorns();
                    local.refs.afflictions.ClearAllStatus(excludeCurse: false, excludePetrify: false);
                    local.refs.afflictions.ClearAllAfflictions();
                }

                try { SetPetrifyMethod?.Invoke(local.data, new object[] { 0 }); } catch { }

                local.data.deathTimer = 0f;
                local.data.passOutValue = 0f;
                local.data.fallSeconds = 0f;
                local.AddStamina(1.0f);

                if (local.data.dead)
                {
                    // ReviveCharacter 是 [PunRPC]，必须走 RpcTarget.All 广播给全房（含未装本 Mod 的队友），
                    // 否则远端客户端不会重新开启 ragdoll 碰撞体、也不会清除 dead/passedOut/fullyPassedOut 导致永久布娃娃与语音静音！
                    if (local.photonView != null)
                    {
                        local.photonView.RPC("ReviveCharacter", RpcTarget.All, false);
                    }
                    else
                    {
                        ReviveCharacterMethod?.Invoke(local, new object[] { false });
                    }
                    if (local.refs != null && local.refs.afflictions != null)
                    {
                        local.refs.afflictions.ClearAllStatus(excludeCurse: false, excludePetrify: false);
                    }
                    try { SetPetrifyMethod?.Invoke(local.data, new object[] { 0 }); } catch { }
                    local.data.dead = false;
                    local.data.passedOut = false;
                    local.data.fullyPassedOut = false;
                    local.data.deathTimer = 0f;
                    local.data.passOutValue = 0f;
                    local.data.fallSeconds = 0f;
                    local.refs?.ragdoll?.ToggleCollision(true);
                    if (local.photonView != null)
                    {
                        local.photonView.RPC("RPCA_UnFall", RpcTarget.All);
                    }
                    EnsureNotStrandedAtDeathPos(local);
                    local.data.PushAll();
                }
                else if (local.data.passedOut || local.data.fullyPassedOut)
                {
                    if (local.photonView != null)
                    {
                        // RPCA_UnPassOut 在 IsLocal 端会异步播放 FadeToBlack 过渡后才执行 UnPassOutDone 清标志；
                        // 必须先清零本地 passedOut/fullyPassedOut 再调用 PushAll()，否则紧随其后的 RPC_SyncOnJoin 会把
                        // 尚未清零的 passedOut=true / fullyPassedOut=true 广播回远端，把刚苏醒的远端瞬间覆写回永久布娃娃+语音静音！
                        local.photonView.RPC("RPCA_UnPassOut", RpcTarget.All);
                    }
                    local.data.passedOut = false;
                    local.data.fullyPassedOut = false;
                    local.data.dead = false;
                    local.data.deathTimer = 0f;
                    local.data.passOutValue = 0f;
                    local.data.fallSeconds = 0f;
                    local.refs?.ragdoll?.ToggleCollision(true);
                    if (local.photonView != null)
                    {
                        local.photonView.RPC("RPCA_UnFall", RpcTarget.All);
                    }
                    EnsureNotStrandedAtDeathPos(local);
                    local.data.PushAll();
                }
                else
                {
                    // 石化拦截但尚未进入 passedOut：同步清石化并刷新
                    local.data.passedOut = false;
                    local.data.fullyPassedOut = false;
                    local.data.dead = false;
                    local.data.fallSeconds = 0f;
                    local.refs?.ragdoll?.ToggleCollision(true);
                    if (local.photonView != null)
                    {
                        local.photonView.RPC("RPCA_UnFall", RpcTarget.All);
                    }
                    EnsureNotStrandedAtDeathPos(local);
                    local.data.PushAll();
                }

                // 过渡动画结束后约 1.15s 再补发一次 PushAll + 状态同步，兜底高延迟乱序场景
                _postReviveSyncAt = Time.unscaledTime + 1.15f;

                // 兜底：若第一幕因处于死亡暂存虚空而延后掉落，或首次掉落失败，则在传回生前安全位后立即把背包物品掉落在玩家身旁
                if (_controller?.Inventory != null && _controller.Inventory.HasItem)
                {
                    Vector3 fallbackDrop = !IsNearDeathVoidPos(local.Center)
                        ? local.Center + Vector3.up * 0.45f
                        : (_hasSacrificeReviveAnchor && !IsNearDeathVoidPos(_sacrificeReviveAnchorPos)
                            ? _sacrificeReviveAnchorPos + Vector3.up * 0.45f
                            : local.Center + Vector3.up * 0.45f);
                    if (_controller.Inventory.DropStoredItemOnSacrifice(local, fallbackDrop, out string lateDropped) &&
                        !string.IsNullOrWhiteSpace(lateDropped))
                    {
                        _sacrificeDroppedItemName = lateDropped;
                    }
                }

                // 2) 赋予《PEAK》原生奶白金同款无敌（Peak.Afflictions.Affliction_Invincibility：单人 8s / 多人平衡 5s）
                if (local.refs != null && local.refs.afflictions != null && rules.SacrificeInvincibilitySec > 0.5f)
                {
                    try
                    {
                        var inv = new Peak.Afflictions.Affliction_Invincibility
                        {
                            totalTime = rules.SacrificeInvincibilitySec,
                            isFromMilk = false,
                            isFromAmulet = false
                        };
                        local.refs.afflictions.AddAffliction(inv, false);
                    }
                    catch (Exception iex)
                    {
                        _log?.LogWarning($"[SacrificeRevive] 施加原生无敌状态失败: {iex.Message}");
                    }

                    local.refs.afflictions.ForcePushAfflictions(0.05f);
                    local.refs.afflictions.ForcePushStatus(0.05f);
                }

                // 3) 在玩家双腕与肩背刻下伴侣牺牲印记（阶段一：融合明亮流光态；篝火重聚后转为温润常驻铭刻态直至本局结束）
                Color markColor = _controller != null ? _controller.CurrentBaseColor : new Color(0.42f, 0.80f, 0.96f, 1f);
                _sacrificeMark?.SetState(local, active: true, isMergedPhase: true, companionColor: markColor);
                OnSacrificeMarkChanged?.Invoke(true, true, markColor);

                SpawnArrivalPulseFx(GetSafeTorsoPos(local), burstCount: 110);
                TriggerCameraShake(GetSafeTorsoPos(local), 1.6f, 0.34f);

                string droppedBagNote = !string.IsNullOrWhiteSpace(_sacrificeDroppedItemName)
                    ? $"你背包里原本存放的「{_sacrificeDroppedItemName}」已在化光时掉落到玩家身旁，你的背包现已清空。"
                    : string.Empty;
                string summary =
                    $"牺牲复活已执行：玩家全部负面状态（含诅咒与石化）已清零并原地苏醒，已赋予 {rules.SacrificeInvincibilitySec:F0} 秒原生金光无敌，并在玩家双腕与肩背留下了本局常驻的牺牲印记；{droppedBagNote}你当前处于与玩家融为一体的隐藏状态，需点燃下一处营地篝火后恢复实体。";
                _log?.LogInfo($"[SacrificeRevive] {summary}");
                OnNarrativeEdge?.Invoke("companion_sacrificed", "high", summary);
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[SacrificeRevive] 清除状态与复活玩家异常: {ex.Message}");
            }
        }

        private void ClearSacrificeMark(bool broadcast)
        {
            bool wasActive = _sacrificeMark != null && _sacrificeMark.IsActive;
            _sacrificeMark?.SetState(null, active: false, isMergedPhase: false, companionColor: Color.white);
            if (broadcast && wasActive)
            {
                OnSacrificeMarkChanged?.Invoke(false, false, Color.white);
            }
        }

        // ======================== 预热池化粒子特效、光柱与光带（消除首次触发卡顿） ========================

        private void PrewarmSacrificeFx()
        {
            try
            {
                _softGlowTex = CreateSoftGlowTexture();
                _particleMat = CreateParticleMaterial(_softGlowTex);
                _sacrificePillarMat = CreateRibbonMaterial(new Color(1.0f, 0.90f, 0.52f, 0.28f));
                _sacrificeRibbonMat = CreateRibbonMaterial(new Color(1.0f, 0.92f, 0.58f, 0.85f));

                _veilTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _veilTex.SetPixel(0, 0, Color.white);
                _veilTex.Apply();

                Vector3 farAway = new Vector3(0f, -9999f, 0f);

                // 1) 预建聚光光柱与旋转光环池对象
                _sacrificeAuraGo = new GameObject("PeakCompanion_SacrificeAura_Pool");
                DontDestroyOnLoad(_sacrificeAuraGo);
                _sacrificeAuraGo.transform.position = farAway;

                GameObject pillar = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                pillar.name = "LightPillar";
                pillar.transform.SetParent(_sacrificeAuraGo.transform, false);
                pillar.transform.localPosition = Vector3.up * 0.45f;
                pillar.transform.localScale = new Vector3(0.18f, 2.2f, 0.18f);
                ShaderHelper.StripAllColliders(pillar);
                var pillarRend = pillar.GetComponent<Renderer>();
                if (pillarRend != null && _sacrificePillarMat != null)
                {
                    pillarRend.sharedMaterial = _sacrificePillarMat;
                    pillarRend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    pillarRend.receiveShadows = false;
                }
                _sacrificePillar = pillar.transform;

                GameObject halo = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                halo.name = "LightHalo";
                halo.transform.SetParent(_sacrificeAuraGo.transform, false);
                halo.transform.localPosition = Vector3.zero;
                halo.transform.localScale = new Vector3(0.45f, 0.018f, 0.45f);
                ShaderHelper.StripAllColliders(halo);
                var haloRend = halo.GetComponent<Renderer>();
                if (haloRend != null && _sacrificePillarMat != null)
                {
                    haloRend.sharedMaterial = _sacrificePillarMat;
                    haloRend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    haloRend.receiveShadows = false;
                }
                _sacrificeHaloRing = halo.transform;

                _sacrificeGatherPs = CreateBurstParticleSystem(_sacrificeAuraGo.transform, "GatherSparks");
                if (_sacrificeGatherPs != null)
                {
                    var main = _sacrificeGatherPs.main;
                    main.loop = true;
                    main.startLifetime = 0.85f;
                    main.startSpeed = new ParticleSystem.MinMaxCurve(0.4f, 1.4f);
                    main.startSize = new ParticleSystem.MinMaxCurve(0.06f, 0.16f);
                    main.gravityModifier = -0.35f;
                    main.maxParticles = 120;
                    main.startColor = new ParticleSystem.MinMaxGradient(
                        new Color(1.0f, 0.94f, 0.58f, 1f),
                        new Color(0.55f, 0.96f, 1.0f, 1f));
                    var em = _sacrificeGatherPs.emission;
                    em.enabled = true;
                    em.rateOverTime = 42f;
                    WarmupParticleSystem(_sacrificeGatherPs);
                }
                _sacrificeAuraGo.SetActive(false);

                // 2) 预建 180 颗旋涡光粒 + 4 条流光丝带池对象
                _implosionFxGo = new GameObject("PeakCompanion_SacrificeImplosion_Pool");
                DontDestroyOnLoad(_implosionFxGo);
                _implosionFxGo.transform.position = farAway;

                _implosionPs = _implosionFxGo.AddComponent<ParticleSystem>();
                var imain = _implosionPs.main;
                imain.loop = false;
                imain.duration = 2.0f;
                imain.startLifetime = 1.65f;
                imain.startSpeed = new ParticleSystem.MinMaxCurve(1.8f, 3.6f);
                imain.startSize = new ParticleSystem.MinMaxCurve(0.08f, 0.24f);
                imain.startColor = new ParticleSystem.MinMaxGradient(
                    new Color(1.0f, 0.93f, 0.56f, 1f),
                    new Color(0.58f, 0.97f, 1.0f, 1f));
                imain.simulationSpace = ParticleSystemSimulationSpace.World;
                imain.maxParticles = 240;
                imain.playOnAwake = false;

                var iem = _implosionPs.emission;
                iem.enabled = false;
                var ishape = _implosionPs.shape;
                ishape.enabled = true;
                ishape.shapeType = ParticleSystemShapeType.Sphere;
                ishape.radius = 0.34f;

                var irend = _implosionFxGo.GetComponent<ParticleSystemRenderer>();
                if (irend != null && _particleMat != null)
                {
                    irend.sharedMaterial = _particleMat;
                    irend.renderMode = ParticleSystemRenderMode.Billboard;
                }
                _particleBuf = new ParticleSystem.Particle[240];
                WarmupParticleSystem(_implosionPs);

                _sacrificeRibbons = new LineRenderer[4];
                for (int i = 0; i < 4; i++)
                {
                    var rGo = new GameObject($"SacrificeRibbon_{i}");
                    rGo.transform.SetParent(_implosionFxGo.transform, false);
                    var lr = rGo.AddComponent<LineRenderer>();
                    lr.positionCount = 14;
                    lr.useWorldSpace = true;
                    lr.startWidth = 0.065f;
                    lr.endWidth = 0.018f;
                    lr.numCapVertices = 4;
                    lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    lr.receiveShadows = false;
                    if (_sacrificeRibbonMat != null) lr.sharedMaterial = _sacrificeRibbonMat;
                    lr.enabled = false;
                    _sacrificeRibbons[i] = lr;
                }
                _implosionFxGo.SetActive(false);

                // 3) 预建超新星苏醒爆发粒子池对象
                _arrivalPulseGo = new GameObject("PeakCompanion_RevivePulse_Pool");
                DontDestroyOnLoad(_arrivalPulseGo);
                _arrivalPulseGo.transform.position = farAway;
                _arrivalPulsePs = CreateBurstParticleSystem(_arrivalPulseGo.transform, "Pulse");
                if (_arrivalPulsePs != null)
                {
                    var pmain = _arrivalPulsePs.main;
                    pmain.maxParticles = 140;
                    pmain.startSpeed = new ParticleSystem.MinMaxCurve(2.2f, 5.4f);
                    pmain.startSize = new ParticleSystem.MinMaxCurve(0.10f, 0.28f);
                    pmain.startLifetime = 1.05f;
                    pmain.gravityModifier = -0.12f;
                    pmain.startColor = new ParticleSystem.MinMaxGradient(
                        new Color(1f, 0.96f, 0.68f, 1f),
                        new Color(0.55f, 0.97f, 1f, 1f));
                    WarmupParticleSystem(_arrivalPulsePs);
                }
                _arrivalPulseGo.SetActive(false);

                _log?.LogInfo("[SacrificeRevive] 牺牲复活粒子、光柱材质与伴侣印记共享网格已在加载阶段预热完成（首次触发零卡顿）。");
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[SacrificeRevive] 特效预热异常: {ex.Message}");
            }
        }

        private static void WarmupParticleSystem(ParticleSystem ps)
        {
            if (ps == null) return;
            try
            {
                ps.Emit(1);
                ps.Simulate(0.02f, true, false);
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            }
            catch { }
        }

        private void ActivateSacrificeAuraFx(Vector3 center)
        {
            if (_sacrificeAuraGo == null) return;
            _sacrificeAuraGo.transform.position = center;
            if (_sacrificePillar != null)
            {
                _sacrificePillar.localPosition = Vector3.up * 0.45f;
                _sacrificePillar.localScale = new Vector3(0.14f, 1.6f, 0.14f);
            }
            if (_sacrificeHaloRing != null)
            {
                _sacrificeHaloRing.localPosition = Vector3.zero;
                _sacrificeHaloRing.localScale = new Vector3(0.42f, 0.018f, 0.42f);
            }
            _sacrificeAuraGo.SetActive(true);
            if (_sacrificeGatherPs != null)
            {
                _sacrificeGatherPs.Clear();
                _sacrificeGatherPs.Play();
            }
        }

        private void UpdateSacrificeAuraFx(Vector3 center, float act1T, float dt)
        {
            if (_sacrificeAuraGo == null || !_sacrificeAuraGo.activeSelf) return;
            _sacrificeAuraGo.transform.position = center;

            if (_sacrificePillar != null)
            {
                float radius = Mathf.Lerp(0.14f, 0.58f, act1T);
                float height = Mathf.Lerp(1.6f, 3.6f, act1T);
                _sacrificePillar.localScale = new Vector3(radius, height, radius);
            }
            if (_sacrificeHaloRing != null)
            {
                float hr = Mathf.Lerp(0.42f, 1.15f, act1T);
                _sacrificeHaloRing.localScale = new Vector3(hr, 0.018f, hr);
                _sacrificeHaloRing.Rotate(dt * 40f, dt * 210f, dt * 30f, Space.Self);
            }
            if (_sacrificePillarMat != null)
            {
                float a = Mathf.Lerp(0.12f, 0.34f, act1T);
                ShaderHelper.ApplyColor(_sacrificePillarMat, new Color(1.0f, 0.91f, 0.58f, a));
            }
        }

        private void DeactivateSacrificeAuraFx()
        {
            if (_sacrificeGatherPs != null)
                _sacrificeGatherPs.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            if (_sacrificeAuraGo != null)
                _sacrificeAuraGo.SetActive(false);
        }

        private void ActivateSacrificeImplosionFx(Vector3 origin)
        {
            if (_implosionFxGo == null || _implosionPs == null) return;
            _implosionFxGo.transform.position = origin;
            _implosionFxGo.SetActive(true);
            _implosionPs.Clear();
            _implosionPs.Emit(180);

            if (_sacrificeRibbons != null)
            {
                for (int i = 0; i < _sacrificeRibbons.Length; i++)
                {
                    if (_sacrificeRibbons[i] != null)
                        _sacrificeRibbons[i].enabled = true;
                }
            }

            _implosionActive = true;
            _implosionStartTime = Time.unscaledTime;
            _implosionEndTime = Time.unscaledTime + 2.15f;
        }

        private void UpdateSacrificeRibbons(Vector3 origin, Vector3 target, float act2T, float elapsed)
        {
            if (_sacrificeRibbons == null) return;
            Vector3 axis = target - origin;
            float len = axis.magnitude;
            Vector3 fwd = len > 0.01f ? (axis / len) : Vector3.down;
            Vector3 right = Vector3.Cross(fwd, Mathf.Abs(fwd.y) > 0.9f ? Vector3.right : Vector3.up).normalized;
            Vector3 up = Vector3.Cross(right, fwd).normalized;

            float fade = Mathf.Sin(Mathf.Clamp01(act2T) * Mathf.PI);
            for (int r = 0; r < _sacrificeRibbons.Length; r++)
            {
                LineRenderer lr = _sacrificeRibbons[r];
                if (lr == null || !lr.enabled) continue;

                bool gold = (r % 2 == 0);
                Color cStart = gold
                    ? new Color(1.0f, 0.93f, 0.52f, 0.88f * fade)
                    : new Color(0.55f, 0.96f, 1.0f, 0.82f * fade);
                Color cEnd = new Color(1.0f, 0.98f, 0.88f, 0.45f * fade);
                lr.startColor = cStart;
                lr.endColor = cEnd;
                lr.startWidth = 0.068f * Mathf.Max(0.25f, fade);
                lr.endWidth = 0.016f;

                float phase = r * (Mathf.PI * 0.5f) + elapsed * 4.8f;
                int n = lr.positionCount;
                for (int i = 0; i < n; i++)
                {
                    float u = i / (float)(n - 1);
                    float pathT = Mathf.Lerp(Mathf.Clamp01(act2T * 0.72f), Mathf.Clamp01(act2T * 1.25f), u);
                    Vector3 p = Vector3.Lerp(origin, target, pathT);
                    float radius = Mathf.Sin(pathT * Mathf.PI) * 0.52f * (1f - act2T * 0.45f);
                    float ang = phase + pathT * 5.2f;
                    p += (right * Mathf.Cos(ang) + up * Mathf.Sin(ang)) * radius;
                    lr.SetPosition(i, p);
                }
            }
        }

        private void HideSacrificeRibbons()
        {
            if (_sacrificeRibbons == null) return;
            for (int i = 0; i < _sacrificeRibbons.Length; i++)
            {
                if (_sacrificeRibbons[i] != null)
                    _sacrificeRibbons[i].enabled = false;
            }
        }

        private void DeactivateImplosionFx()
        {
            _implosionActive = false;
            HideSacrificeRibbons();
            if (_implosionPs != null)
                _implosionPs.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            if (_implosionFxGo != null)
                _implosionFxGo.SetActive(false);
        }

        private void TickImplosionParticles(Character local, float dt)
        {
            if (!_implosionActive || _implosionPs == null || _implosionFxGo == null) return;
            if (Time.unscaledTime >= _implosionEndTime)
            {
                DeactivateImplosionFx();
                return;
            }

            float age = Time.unscaledTime - _implosionStartTime;
            if (age < 0.28f) return;

            float pullStrength = Mathf.Clamp01((age - 0.28f) / 0.85f);
            Vector3 target = GetSafeTorsoPos(local);
            int count = _implosionPs.GetParticles(_particleBuf);
            for (int i = 0; i < count; i++)
            {
                Vector3 pos = _particleBuf[i].position;
                Vector3 toTarget = target - pos;
                float dist = toTarget.magnitude;
                if (dist > 0.05f)
                {
                    Vector3 dir = toTarget / dist;
                    Vector3 swirl = Vector3.Cross(dir, Vector3.up) * Mathf.Clamp01(dist * 0.85f) * (2.6f * (1f - pullStrength * 0.45f));
                    Vector3 desiredVel = dir * (3.8f + pullStrength * 6.5f) + swirl;
                    _particleBuf[i].velocity = Vector3.Lerp(_particleBuf[i].velocity, desiredVel, Mathf.Clamp01(dt * (5.5f + pullStrength * 6f)));
                }
                else
                {
                    _particleBuf[i].remainingLifetime = 0f;
                }
            }
            _implosionPs.SetParticles(_particleBuf, count);
        }

        private void SpawnArrivalPulseFx(Vector3 center, int burstCount = 56)
        {
            if (_arrivalPulseGo == null || _arrivalPulsePs == null) return;
            _arrivalPulseGo.transform.position = center;
            _arrivalPulseGo.SetActive(true);
            _arrivalPulsePs.Clear();
            _arrivalPulsePs.Emit(Mathf.Clamp(burstCount, 12, 130));
            _arrivalPulseEndTime = Time.unscaledTime + 1.75f;
        }

        private void TickArrivalPulseCleanup()
        {
            if (_arrivalPulseGo != null && _arrivalPulseGo.activeSelf && Time.unscaledTime >= _arrivalPulseEndTime)
            {
                _arrivalPulsePs?.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                _arrivalPulseGo.SetActive(false);
            }
        }

        public void ShowSubtleBanner(string text, float holdSec = 2.6f, Color? tintOverride = null)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            // 若此刻正在展示更高优先级的叙事横幅（如篝火重逢），不覆盖
            if (!string.IsNullOrEmpty(_bannerText) || (_nativeBanner != null && _nativeBanner.IsActive))
                return;

            if (_nativeBanner != null && _nativeBanner.Show(text, holdSec, tintOverride))
            {
                return;
            }

            _bannerText = text;
            _bannerShownAt = Time.unscaledTime;
            _bannerUntil = Time.unscaledTime + Mathf.Clamp(holdSec, 1.8f, 6.0f);
            _bannerFadeSec = 0.75f;
        }

        private void ShowNarrativeBanner(string text, float holdSec)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            // 优先使用克隆自《PEAK》原版“毒雾升起/岩浆翻涌”的原生风格通知横幅
            if (_nativeBanner != null && _nativeBanner.Show(text, holdSec))
            {
                _bannerText = null;
                return;
            }

            // 兜底：若当前场景尚未挂载 GUIManager，则使用简洁无框阴影文字
            _bannerText = text;
            _bannerShownAt = Time.unscaledTime;
            _bannerUntil = Time.unscaledTime + Mathf.Clamp(holdSec, 2.0f, 8.0f);
            _bannerFadeSec = 0.85f;
        }

        private void OnGUI()
        {
            float now = Time.unscaledTime;
            float bannerAlpha = 0f;
            if (!string.IsNullOrEmpty(_bannerText))
            {
                float fadeIn = Mathf.Clamp01((now - _bannerShownAt) / 0.35f);
                if (now <= _bannerUntil)
                {
                    bannerAlpha = fadeIn;
                }
                else
                {
                    float over = now - _bannerUntil;
                    bannerAlpha = Mathf.Clamp01(1f - over / Mathf.Max(0.2f, _bannerFadeSec));
                    if (bannerAlpha <= 0.002f)
                    {
                        _bannerText = null;
                        bannerAlpha = 0f;
                    }
                }
            }

            if (_veilAlpha <= 0.002f && bannerAlpha <= 0.002f) return;

            if (_veilTex == null)
            {
                _veilTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _veilTex.SetPixel(0, 0, Color.white);
                _veilTex.Apply();
            }

            Color prevColor = GUI.color;

            // 1) 全屏柔和暖金晨光幕（穿透黑屏晕倒遮罩，柔和不刺眼）
            if (_veilAlpha > 0.002f)
            {
                GUI.color = new Color(1.0f, 0.90f, 0.58f, Mathf.Clamp01(_veilAlpha));
                GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), _veilTex);
            }

            // 2) 仅在原生横幅未就绪时启用简洁无框兜底文案
            if (bannerAlpha > 0.002f && !string.IsNullOrEmpty(_bannerText))
            {
                if (_bannerStyle == null)
                {
                    _bannerStyle = new GUIStyle(GUI.skin.label)
                    {
                        alignment = TextAnchor.MiddleCenter,
                        fontSize = Mathf.Clamp(Mathf.RoundToInt(Screen.height * 0.024f), 18, 28),
                        fontStyle = FontStyle.Bold,
                        wordWrap = true
                    };
                    _bannerShadowStyle = new GUIStyle(_bannerStyle);
                }

                float boxW = Mathf.Min(Screen.width * 0.78f, 840f);
                float boxH = 54f;
                float boxX = (Screen.width - boxW) * 0.5f;
                float boxY = Screen.height * 0.76f;

                var textRect = new Rect(boxX, boxY, boxW, boxH);
                _bannerShadowStyle.normal.textColor = new Color(0f, 0f, 0f, 0.85f * bannerAlpha);
                GUI.color = Color.white;
                GUI.Label(new Rect(textRect.x + 2f, textRect.y + 2f, textRect.width, textRect.height), _bannerText, _bannerShadowStyle);

                _bannerStyle.normal.textColor = new Color(1.0f, 0.93f, 0.66f, bannerAlpha);
                GUI.Label(textRect, _bannerText, _bannerStyle);
            }

            GUI.color = prevColor;
        }

        private void SpawnCampfireReunionFx(Vector3 firePos, Vector3 spawnPos)
        {
            if (_reunionFxGo != null) Destroy(_reunionFxGo);
            _reunionFxGo = new GameObject("PeakCompanion_CampfireReunionFx");
            DontDestroyOnLoad(_reunionFxGo);
            _reunionFxGo.transform.position = firePos + Vector3.up * 0.35f;

            var ps = CreateBurstParticleSystem(_reunionFxGo.transform, "ReunionEmbers");
            if (ps != null)
            {
                var main = ps.main;
                main.startSpeed = new ParticleSystem.MinMaxCurve(1.2f, 3.0f);
                main.startSize = new ParticleSystem.MinMaxCurve(0.08f, 0.22f);
                main.startLifetime = 1.25f;
                main.gravityModifier = -0.35f;
                main.startColor = new ParticleSystem.MinMaxGradient(
                    new Color(1.0f, 0.76f, 0.32f, 1f),
                    new Color(1.0f, 0.95f, 0.72f, 1f));
                ps.Emit(64);
            }

            SpawnArrivalPulseFx(spawnPos, burstCount: 60);
            _reunionFxEndTime = Time.unscaledTime + 2.4f;
        }

        private void TickReunionFxCleanup()
        {
            if (_reunionFxGo != null && Time.unscaledTime >= _reunionFxEndTime)
            {
                Destroy(_reunionFxGo);
                _reunionFxGo = null;
            }
        }

        private ParticleSystem CreateBurstParticleSystem(Transform parent, string name)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.loop = false;
            main.playOnAwake = false;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = 0.65f;
            main.startSpeed = new ParticleSystem.MinMaxCurve(1.2f, 3.4f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.06f, 0.14f);
            main.gravityModifier = 0.25f;
            main.maxParticles = 100;

            var emission = ps.emission;
            emission.enabled = false;

            var shape = ps.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.18f;

            var rend = go.GetComponent<ParticleSystemRenderer>();
            if (rend != null && _particleMat != null)
            {
                rend.sharedMaterial = _particleMat;
                rend.renderMode = ParticleSystemRenderMode.Billboard;
            }
            return ps;
        }

        private void EmitGripSparks(int count, Color color)
        {
            if (_gripSparks == null) return;
            try
            {
                var main = _gripSparks.main;
                main.startColor = color;
                _gripSparks.Emit(count);
            }
            catch { }
        }

        // ======================== 辅助查询与材质构建 ========================

        private static List<AliveTeammateHintDto> CollectAliveTeammates(Character local, out float? nearestMeters)
        {
            nearestMeters = null;
            var list = new List<AliveTeammateHintDto>();
            try
            {
                // 使用原版 PlayerHandler.GetAllPlayerCharacters()，剔除 Bot / 僵尸 / 侦察长（与 StateSampler.ReadTeammates 一致）
                var all = PlayerHandler.GetAllPlayerCharacters();
                if (all == null) return list;

                for (int i = 0; i < all.Count; i++)
                {
                    Character other = all[i];
                    if (other == null || other == local || other.data == null) continue;
                    if (other.isBot || other.isZombie || other.isScoutmaster) continue;
                    if (other.data.dead || other.data.passedOut || other.data.fullyPassedOut) continue;

                    float dist = Vector3.Distance(local.Center, other.Center);
                    if (!nearestMeters.HasValue || dist < nearestMeters.Value)
                        nearestMeters = dist;

                    list.Add(new AliveTeammateHintDto
                    {
                        Name = !string.IsNullOrWhiteSpace(other.characterName) ? other.characterName : "队友",
                        ActorNumber = other.photonView != null && other.photonView.Owner != null ? other.photonView.Owner.ActorNumber : -1,
                        DistanceMeters = (float)Math.Round(dist, 1),
                        AltitudeMeters = (float)Math.Round(other.Center.y, 1),
                        IsCarryingPlayer = local.data.carrier == other
                    });
                }

                list.Sort((a, b) => a.DistanceMeters.CompareTo(b.DistanceMeters));
            }
            catch { }

            return list;
        }

        private static AfflictionSnapshot CaptureAfflictions(Character ch)
        {
            var snap = new AfflictionSnapshot();
            try
            {
                var aff = ch.refs != null ? ch.refs.afflictions : null;
                if (aff == null) return snap;

                snap.Injury = Round3(aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Injury));
                snap.Hunger = Round3(aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Hunger));
                snap.Cold = Round3(aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Cold));
                snap.Poison = Round3(aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Poison));
                snap.Hot = Round3(aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Hot));
                snap.Drowsy = Round3(aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Drowsy));
                snap.Curse = Round3(aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Curse));
                snap.Weight = Round3(aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Weight));
                snap.Thorns = Round3(aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Thorns));
                snap.Spores = Round3(aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Spores));
                snap.StatusSum = Round3(aff.statusSum);
            }
            catch { }
            return snap;
        }

        private static float Round3(float v) => (float)Math.Round(v, 3);

        private static bool HasInfiniteStamina(Character ch)
        {
            if (ch == null) return false;
            try { return ch.infiniteStam; }
            catch { return false; }
        }

        private static bool CheckOutOfStamina(Character ch)
        {
            if (ch == null || ch.data == null) return false;
            if (HasInfiniteStamina(ch)) return false;

            // 硬性双重校验：只要还有任何有效常规体力或额外体力（extraStamina），绝不判定为力竭打叉！
            float curStam = Mathf.Max(0f, ch.data.currentStamina);
            float extraStam = Mathf.Max(0f, ch.data.extraStamina);
            if (extraStam >= 0.005f || curStam >= 0.005f || (curStam + extraStam) >= 0.005f)
                return false;

            if (OutOfStaminaMethod != null)
            {
                try
                {
                    if (OutOfStaminaMethod.Invoke(ch, null) is bool b)
                        return b;
                }
                catch { }
            }
            return true;
        }

        private static bool InvokeBoolMethod(MethodInfo method, object target, bool fallback)
        {
            if (method == null || target == null) return fallback;
            try
            {
                if (method.Invoke(target, null) is bool b)
                    return b;
            }
            catch { }
            return fallback;
        }

        private static Vector3 GetSafeTorsoPos(Character ch)
        {
            if (ch == null) return Vector3.zero;
            if (TorsoPosMethod != null)
            {
                try
                {
                    if (TorsoPosMethod.Invoke(ch, null) is Vector3 pos)
                        return pos;
                }
                catch { }
            }
            return ch.Center;
        }

        private static Vector3 GetHandPosition(Character ch, BodypartType part, Vector3 fallback)
        {
            if (ch == null || GetBodypartRigMethod == null) return fallback;
            try
            {
                if (GetBodypartRigMethod.Invoke(ch, new object[] { part }) is Rigidbody rb && rb != null)
                    return rb.position;
            }
            catch { }
            return fallback;
        }

        private static void TriggerCameraShake(Vector3 pos, float amount, float duration)
        {
            try
            {
                if (GamefeelHandler.instance != null)
                {
                    GamefeelHandler.instance.AddPerlinShakeProximity(pos, amount, duration, 15f, 12f);
                }
            }
            catch { }
        }

        private static Texture2D CreateSoftGlowTexture()
        {
            const int size = 32;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            float half = (size - 1) * 0.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - half) / half;
                    float dy = (y - half) / half;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01(1f - d);
                    a = a * a;
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                }
            }
            tex.Apply(false, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            return tex;
        }

        private static Material CreateParticleMaterial(Texture2D glowTex)
        {
            Shader s = Shader.Find("Sprites/Default")
                ?? Shader.Find("Universal Render Pipeline/Particles/Unlit")
                ?? Shader.Find("Universal Render Pipeline/Unlit");
            if (s == null) return null;
            var mat = new Material(s);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", glowTex);
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", glowTex);
            ShaderHelper.ApplyColor(mat, Color.white);
            return mat;
        }

        private static Material CreateRibbonMaterial(Color color)
        {
            Shader s = Shader.Find("Sprites/Default")
                ?? Shader.Find("Universal Render Pipeline/Unlit");
            if (s == null) return null;
            var mat = new Material(s);
            ShaderHelper.ApplyColor(mat, color);
            return mat;
        }

        private void OnDestroy()
        {
            CleanupGripHandle();
            CleanupDebugGripPreview();
            _sacrificeMark?.Dispose();
            _sacrificeMark = null;
            _nativeBanner?.Dispose();
            if (_sacrificeAuraGo != null) Destroy(_sacrificeAuraGo);
            if (_implosionFxGo != null) Destroy(_implosionFxGo);
            if (_arrivalPulseGo != null) Destroy(_arrivalPulseGo);
            if (_reunionFxGo != null) Destroy(_reunionFxGo);
            if (_sacrificePillarMat != null) Destroy(_sacrificePillarMat);
            if (_sacrificeRibbonMat != null) Destroy(_sacrificeRibbonMat);
            if (_veilTex != null) Destroy(_veilTex);
            if (_particleMat != null) Destroy(_particleMat);
            if (_softGlowTex != null) Destroy(_softGlowTex);
        }
    }
}
