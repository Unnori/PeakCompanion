using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using PeakCompanion.Audio;
using PeakCompanion.Config;
using PeakCompanion.UI;
using PeakCompanion.Visual;
using UnityEngine;

namespace PeakCompanion.Core
{
    public enum CompanionInteractionState
    {
        Hovering = 0,
        Attached = 1,
        Thrown = 2,
        Returning = 3,
        PingInspecting = 4,
        GripRescue = 5,
        Merged = 6,
        StunnedPhysics = 8,
        Guiding = 9,
        HelpingHand = 10
    }

    [DefaultExecutionOrder(31000)]
    public sealed class CompanionController : MonoBehaviour
    {
        private CompanionConfig _config;
        private ManualLogSource _log;
        private CompanionVisualManager _visualManager;
        private CompanionScreenOverlay _screenOverlay;
        private FlatCompanionDepthRenderPass _flatDepthPass;
        private WorldBubbleUI _bubbleUI;
        private CompanionVoiceOutput _voiceOutput;
        private CompanionSfxSynth _sfxSynth;
        private ScoutCamera _scoutCamera;
        private CompanionInventory _inventory;
        private CompanionRescueDirector _rescueDirector;
        private CompanionPrankController _prankController;
        private CompanionHelpingHandController _helpingHand;
        private ExpressionVfx _expressionVfx;
        private GuideBeaconVfx _guideBeaconVfx;

        private Transform _visualAnchor;
        private float _expressionExpiresAt;
        private float _currentMoveSpeed;
        private Vector3 _filteredHeadPos;
        private bool _hasFilteredHead;
        private Vector3 _lastPosition;
        private bool _hasSnappedToPlayer;
        private float _bobTime;

        // 动态左右侧停靠（+1 右侧，-1 左侧）与慢速方位锚点
        private int _preferredSide = 1;
        private float _anchorYaw;
        private float _anchorYawVel;

        // 专属按键状态机（Mouse4 / XButton1 可配）
        private CompanionInteractionState _interactionState = CompanionInteractionState.Hovering;
        private bool _actionKeyDown;
        private float _actionKeyPressTime;
        private bool _actionKeyConsumedByHold;
        private bool _isChargingThrow;
        private float _throwCharge;
        private bool _droveNativeThrowBar;

        // 投掷与飞回参数
        private Vector3 _throwVelocity;
        private float _throwStartTime;
        private bool _throwHasBounced;
        private float _throwSpinAngle;
        private float _returnStartTime;

        // 受击眩晕真实 Unity 物理引擎接管体（仅眩晕期间激活，沿动量飞出翻滚且不主动飞回，直到计时结束或玩家按 C 召回）
        private sealed class StunCollisionForwarder : MonoBehaviour
        {
            public CompanionController Owner;
            private void OnCollisionEnter(Collision collision) => Owner?.HandleStunCollision(collision);
        }

        private GameObject _stunBodyGo;
        private Rigidbody _stunRb;
        private SphereCollider _stunCollider;
        private PhysicsMaterial _stunPhysMat;
        private float _stunEndsAt;
        private float _stunFlatRollDeg;
        private float _stunRollSign = 1f;
        private float _nextStunBounceSfxAt;
        private Quaternion _stunStandeeRot = Quaternion.identity;
        private Vector3 _stunRestGroundPoint;
        private Vector3 _stunRestGroundNormal = Vector3.up;
        private bool _stunIsLyingOnGround;
        private Quaternion _thrownStandeeRot = Quaternion.identity;
        private Vector3 _thrownTumbleAxis = Vector3.right;

        // 鼠标中键标记飞行参数（离线模式支持到达后双标部署背包道具）
        private Vector3 _pingSurfacePoint;
        private Vector3 _pingHoverPoint;
        private Vector3 _pingNormal = Vector3.up;
        private float _pingStartTime;
        private float _pingArrivedTime;
        private bool _pingArrived;
        private bool _hasRecentPing;
        private float _recentPingTime;
        private float _pingConfirmTapAt = -999f;
        private Vector3 _pingConfirmPoint;

        // 动作短暂前飞参数（与中键标点完全隔离，绝不覆写玩家真实标点，也不借用 7s 标点驻留时长）
        private bool _isBriefSpotVisit;
        private Vector3 _briefSpotHoverPoint;
        private Vector3 _briefSpotLookTarget;
        private bool _briefSpotHasExplicitLookTarget;
        private float _briefSpotHoldSec = 1.25f;
        private bool _masterDisabled;

        // 临时偏移模式（peak_move）
        private string _moveMode = "follow";
        private float _moveModeUntil;
        private float _moveModeOffset = 2.6f;
        private float _orbitAngle;

        // 桌宠自主判断路线后的实地飞行带路（单点 + 多段接力）
        private struct GuideWaypointEntry
        {
            public string Id;
            public string Label;
            public string Direction;
            public Vector3 SurfacePos;
            public Vector3 SurfaceNormal;
            public Vector3 HoverPos;
            public bool ClampedToLeash;
        }

        private readonly List<GuideWaypointEntry> _guideQueue = new List<GuideWaypointEntry>();
        private int _guideIndex;
        private float _guideStartTime;
        private float _guideArrivedTime;
        private float _guideHoldSec = 20.0f;
        private bool _guideArrived;
        private float _guideNextPulseAt;
        private float _guideNextTrailAt;

        // 动作小演出（peak_emote）
        private string _activeEmote;
        private float _emoteStartTime;
        private float _emoteDuration;
        private float _emoteIntensity = 1f;

        // 抱小鱼恒温与原生 ScreenVFX 边晕反馈状态
        private float _thermalAccumDt;
        private float _nextThermalVfxTime;
        private float _nextRegenVfxTime;
        private bool _thermalComfortActive;
        private string _thermalComfortMode = "none";
        private bool _attachedByAi;
        private bool _attachedForCollapseRescue;
        private float _lastCollapseHugReleasedAt = -999f;
        private bool _offlineCollapseHugAttempted;
        private readonly CompanionHugScreenVfx _hugScreenVfx = new CompanionHugScreenVfx();

        private Func<bool> _isBridgeConnectedFn;
        private float _nextColorPollTime;
        private float _nextProactiveInteractAt;

        // 玩家注视对视双阈值迟滞状态机（避免单阈值临界反复转头鬼畜）
        private bool _isGazeLocked;
        private float _gazeInDuration;
        private float _gazeOutDuration;
        private float _gazeStateChangedAt = -999f;
        private float _gazeAnchorFreezeUntil = -999f;

        // 第一人称贴屏零抖动锁定（在 MainCameraMovement.LateUpdate 后、引擎蒙皮与渲染前统一锁位，杜绝 SkinnedMesh 与 MeshRenderer 错帧）
        private static CompanionController _activeInstance;
        internal static CompanionController ActiveInstance => _activeInstance;
        private bool _isFirstPersonAttached;
        private Camera _attachedMainCam;
        private float _attachStartTime;
        private Vector3 _attachStartLocalPos;
        private Vector3 _cachedCheekWorldPos;
        private float _cachedCheekYaw;
        private bool _hasCachedCheekPose;
        private float _cheekYawSmooth;
        private float _cheekYawVel;
        private bool _hasCheekYaw;
        private bool _debugGhostPreview;
        private bool _isInCutsceneFollow;
        private bool _isPttListening;
        private CustomizationRefs _cutsceneLastScoutRef;
        private Vector3 _cutsceneLastRawAnchor;
        private Vector3 _cutsceneSmoothVel;
        private float _cutsceneSideSign = 1f;
        private float _cutsceneSideFlipLockUntil;

        public string MoveMode => _moveMode;
        public bool IsMasterDisabled => _masterDisabled;
        public bool DebugGhostPreview => _debugGhostPreview;
        public bool IsGhostMode => _visualManager != null && _visualManager.IsGhostMode;

        public void SetPttListening(bool listening)
        {
            if (_isPttListening == listening) return;
            _isPttListening = listening;
            if (listening &&
                !_masterDisabled &&
                !MergedWithPlayer &&
                (_interactionState == CompanionInteractionState.Hovering || _interactionState == CompanionInteractionState.Attached))
            {
                TriggerEmote("hop", 0.34f, 0.22f);
            }
        }

        public void SetMasterDisabled(bool disabled)
        {
            _masterDisabled = disabled;
            if (disabled)
            {
                _inventory?.CloseBagMenu();
                _inventory?.SetMasterDisabled(true);
                DeactivateStunPhysicsBody();
                _isFirstPersonAttached = false;
                _attachedMainCam = null;
                HideNativeThrowBar();
                _isChargingThrow = false;
                _throwCharge = 0f;
                _pingConfirmTapAt = -999f;
                StopGuidingBeacon();
                _helpingHand?.AbortForHigherPriority("伴侣总开关已关闭");
                _interactionState = CompanionInteractionState.Hovering;
                _visualManager?.SetGhostMode(false);
                SetVisible(false);
                _flatDepthPass?.ClearPending();
                _screenOverlay?.Hide();
                _bubbleUI?.HideImmediately();
                _voiceOutput?.StopAndReleaseClip("master_disabled");
                _prankController?.SetHitTriggerEnabled(false);
                _prankController?.ClearAilment();
            }
            else
            {
                _inventory?.SetMasterDisabled(false);
                _prankController?.SetHitTriggerEnabled(true);
                _hasSnappedToPlayer = false;
                RefreshBaseColor(force: true);
            }
        }

        public void SetDebugGhostPreview(bool enabled)
        {
            _debugGhostPreview = enabled;
            if (!enabled)
            {
                Character local = StateSampler.TryGetLocalCharacter();
                bool stillDead = local != null && local.data != null && local.data.dead && !MergedWithPlayer;
                if (!stillDead) _visualManager?.SetGhostMode(false);
            }
        }
        public string ActiveVisualMode => _visualManager != null ? _visualManager.ActiveMode : "none";
        public string RequestedVisualMode => _visualManager != null ? _visualManager.RequestedMode : "placeholder";
        public string CurrentExpression => _visualManager != null ? _visualManager.CurrentExpression : "neutral";
        public Color CurrentBaseColor => _visualManager != null ? _visualManager.CurrentBaseColor : new Color(0.55f, 0.84f, 0.98f, 1f);
        public CompanionVisualManager VisualManager => _visualManager;
        public CompanionSfxSynth SfxSynth => _sfxSynth;
        public bool IsVisible => _visualAnchor != null && _visualAnchor.gameObject.activeSelf;
        public CompanionInteractionState InteractionState => _interactionState;
        public string InteractionStateName => _interactionState == CompanionInteractionState.StunnedPhysics
            ? "stunned_physics"
            : (_interactionState == CompanionInteractionState.HelpingHand
                ? "helping_hand"
                : _interactionState.ToString().ToLowerInvariant());
        public string PreferredSideName => _preferredSide < 0 ? "left" : "right";
        public bool IsBridgeOnline => _isBridgeConnectedFn != null && _isBridgeConnectedFn();
        public bool GripRescueArmed => _rescueDirector != null && _rescueDirector.GripRescueArmed;
        public bool MergedWithPlayer => _rescueDirector != null && _rescueDirector.MergedWithPlayer;
        public CompanionRescueDirector RescueDirector => _rescueDirector;
        public CompanionPrankController PrankController => _prankController;
        public CompanionHelpingHandController HelpingHand => _helpingHand;
        public CompanionInventory Inventory => _inventory;
        internal Transform StunPhysicsBodyTransform => _stunBodyGo != null ? _stunBodyGo.transform : null;

        public bool ConsumeRecentCollapseHugRelease(float windowSec = 4.5f)
        {
            if (_lastCollapseHugReleasedAt > 0f && (Time.unscaledTime - _lastCollapseHugReleasedAt) <= windowSec)
            {
                _lastCollapseHugReleasedAt = -999f;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 若伴侣正处于“晕倒贴贴救助”态且玩家已苏醒（非倒地且未阵亡），在状态采样前即刻完成松开并盖戳，
        /// 消除 Plugin.Update(采样) 早于 CompanionController.Update 执行导致的同帧竞态与旧状态快照。
        /// </summary>
        public bool ReleaseCollapseHugIfPlayerAwake(Character local)
        {
            if (local == null || local.data == null || local.data.dead) return false;
            bool isCollapsed = local.data.passedOut || local.data.fullyPassedOut;
            if (isCollapsed || _interactionState != CompanionInteractionState.Attached || !_attachedForCollapseRescue)
                return false;

            _lastCollapseHugReleasedAt = Time.unscaledTime;
            DetachToFloating(local);
            SetExpressionTimed("happy", 3.5f, playVfx: true);
            return true;
        }

        public Vector3? RecentPingPoint => _hasRecentPing && (Time.unscaledTime - _recentPingTime) <= 90f ? (Vector3?)_pingSurfacePoint : null;
        public Vector3? RecentPingNormal => _hasRecentPing && (Time.unscaledTime - _recentPingTime) <= 90f ? (Vector3?)_pingNormal : null;
        public float RecentPingAgeSec => _hasRecentPing ? Mathf.Max(0f, Time.unscaledTime - _recentPingTime) : float.PositiveInfinity;

        public event Action<string, string, float?> OnSpoken;
        public event Action<string, float> OnEmoteTriggered;
        public event Action<string, string, string> OnProactiveEvent;
        public event Action<Vector3, Vector3, Vector3, float, string> OnStunnedPhysicsTriggered;

        public void Initialize(CompanionConfig config, string pluginDir, Func<bool> isBridgeConnectedFn, ManualLogSource log)
        {
            _config = config;
            _isBridgeConnectedFn = isBridgeConnectedFn;
            _log = log;

            var anchorGo = new GameObject("VisualAnchor");
            anchorGo.transform.SetParent(transform, false);
            _visualAnchor = anchorGo.transform;

            _visualManager = new CompanionVisualManager(pluginDir, _log);
            _visualManager.EnsureDirectories();
            _visualManager.Rebuild(_visualAnchor, _config.VisualMode.Value, _config.GlbFileName.Value, _config.CompanionScale.Value);
            _visualManager.SyncSpoutConfig(_config);

            _screenOverlay = new CompanionScreenOverlay();
            _flatDepthPass = new FlatCompanionDepthRenderPass(_log);

            _sfxSynth = gameObject.AddComponent<CompanionSfxSynth>();
            _sfxSynth.Initialize(pluginDir, _config.EnableVoiceOutput.Value, _config.VoiceOutputVolume.Value, _log);

            var bubbleGo = new GameObject("BubbleAnchor");
            bubbleGo.transform.SetParent(transform, false);
            _bubbleUI = bubbleGo.AddComponent<WorldBubbleUI>();
            _bubbleUI.Initialize(Loc.Name, Mathf.Max(0.38f, _config.CompanionScale.Value * 1.25f), _log, _sfxSynth);
            _bubbleUI.SetPlacementMode(_config.Live2DBubblePlacement.Value);

            _voiceOutput = gameObject.AddComponent<CompanionVoiceOutput>();
            _voiceOutput.Initialize(_config.EnableVoiceOutput.Value, _config.VoiceOutputVolume.Value, _log);
            _bubbleUI.BindVoiceBlipSuppressor(() => _voiceOutput != null && _voiceOutput.ShouldSuppressBubbleBlips);

            _expressionVfx = anchorGo.AddComponent<ExpressionVfx>();
            _expressionVfx.Initialize();

            _guideBeaconVfx = anchorGo.AddComponent<GuideBeaconVfx>();
            _guideBeaconVfx.Initialize();

            _inventory = gameObject.AddComponent<CompanionInventory>();
            _inventory.Initialize(_visualAnchor, _config, _log);
            _inventory.OnCompanionFeedback += HandleInventoryFeedback;
            _inventory.OnNarrativeEvent += HandleInventoryNarrativeEvent;

            _scoutCamera = gameObject.AddComponent<ScoutCamera>();
            _scoutCamera.Initialize(_log);

            _rescueDirector = gameObject.AddComponent<CompanionRescueDirector>();
            _rescueDirector.Initialize(_config, this, pluginDir, _log);

            _prankController = gameObject.AddComponent<CompanionPrankController>();
            _prankController.Initialize(_config, this, _log);
            _prankController.OnPrankNarrativeEdge += HandlePrankNarrativeEdge;

            _helpingHand = gameObject.AddComponent<CompanionHelpingHandController>();
            _helpingHand.Initialize(_config, this, _log);

            _activeInstance = this;
            SetVisible(false);
        }

        public void EnterHelpingHandState()
        {
            if (_interactionState == CompanionInteractionState.Attached)
            {
                Character local = StateSampler.TryGetLocalCharacter();
                DetachToFloating(local);
            }
            StopGuidingBeacon();
            HideNativeThrowBar();
            _isChargingThrow = false;
            _throwCharge = 0f;
            _inventory?.CloseBagMenu();
            _moveMode = "follow";
            _moveModeUntil = 0f;
            _interactionState = CompanionInteractionState.HelpingHand;
        }

        public void OnHelpingHandFinished()
        {
            if (_interactionState == CompanionInteractionState.HelpingHand)
            {
                _interactionState = CompanionInteractionState.Hovering;
            }
        }

        public void EnterGripRescueState()
        {
            _helpingHand?.AbortForHigherPriority("进入绝境抓手");
            DeactivateStunPhysicsBody();
            StopGuidingBeacon();
            HideNativeThrowBar();
            _isChargingThrow = false;
            _throwCharge = 0f;
            _inventory?.CloseBagMenu();
            _moveMode = "follow";
            _moveModeUntil = 0f;
            _interactionState = CompanionInteractionState.GripRescue;
            SetExpressionTimed("worried", 15f, playVfx: true, forceVfx: true);
            if (_visualAnchor != null)
            {
                _visualAnchor.localPosition = Vector3.zero;
                _visualAnchor.localRotation = Quaternion.identity;
                _visualAnchor.localScale = Vector3.one * 1.38f;
            }
        }

        public void ExitGripRescueToReturning(string expression)
        {
            if (_visualAnchor != null)
            {
                _visualAnchor.localScale = Vector3.one;
            }
            if (_interactionState == CompanionInteractionState.GripRescue)
            {
                _interactionState = CompanionInteractionState.Returning;
                _returnStartTime = Time.unscaledTime;
                _currentMoveSpeed = 0f;
            }
            SetExpressionTimed(string.IsNullOrWhiteSpace(expression) ? "happy" : expression, 5.5f, playVfx: true);
        }

        public void EnterMergedWithPlayerState()
        {
            EnterMergedWithPlayerState(null, dropBagNow: true, out _);
        }

        public void EnterMergedWithPlayerState(Vector3? bagDropPos, bool dropBagNow, out string droppedBagItemName)
        {
            droppedBagItemName = string.Empty;
            DeactivateStunPhysicsBody();
            StopGuidingBeacon();
            HideNativeThrowBar();
            _isChargingThrow = false;
            _throwCharge = 0f;
            _inventory?.CloseBagMenu();
            if (dropBagNow && _inventory != null)
            {
                _inventory.DropStoredItemOnSacrifice(StateSampler.TryGetLocalCharacter(), bagDropPos, out droppedBagItemName);
            }
            else
            {
                _inventory?.ClearTransientAbilitiesOnMerge(StateSampler.TryGetLocalCharacter());
            }
            _moveMode = "follow";
            _moveModeUntil = 0f;
            _interactionState = CompanionInteractionState.Merged;
            if (_visualAnchor != null)
            {
                _visualAnchor.localScale = Vector3.one;
            }
            SetVisible(false);
        }

        public void SetVisualScaleMultiplier(float multiplier)
        {
            if (_visualAnchor != null)
            {
                _visualAnchor.localScale = Vector3.one * Mathf.Clamp(multiplier, 0.25f, 2.5f);
            }
        }

        public void OnReunitedAtCampfire(Vector3 spawnPos, bool allowOfflineBubble)
        {
            DeactivateStunPhysicsBody();
            transform.position = spawnPos;
            _lastPosition = spawnPos;
            _hasSnappedToPlayer = true;
            _currentMoveSpeed = 0f;
            _interactionState = CompanionInteractionState.Hovering;
            if (_visualAnchor != null)
            {
                _visualAnchor.localScale = Vector3.one;
            }
            SetVisible(true);
            _visualManager?.SetExpression("happy");
            TriggerEmote("cheer", 1.15f, 1.8f);
            if (allowOfflineBubble)
            {
                ShowRescueBubble(Loc.T("火光暖起来了…我回来了！", "The campfire's warm... I'm back!"), "happy");
            }
        }

        public void ShowRescueBubble(string text, string expression)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (!string.IsNullOrWhiteSpace(expression))
                SetExpressionTimed(expression, 4.5f, playVfx: true);
            _bubbleUI?.ShowMessage(text, 4.5f, CurrentExpression);
            OnSpoken?.Invoke(text, CurrentExpression, 4.5f);
        }

        /// <summary>
        /// 在过场实机预览中按 T 触发一次实时气泡 + 表情 + 动作演练，直观验证过场中小鱼自由说话与动作完全不受阻挡。
        /// </summary>
        public void TriggerCutsceneLiveTest(CutsceneStageKind stageKind)
        {
            string line;
            string expr;
            string emote;
            if (stageKind == CutsceneStageKind.HiddenScoutmasterChase)
            {
                line = Loc.T("哇啊啊队长真的追上来了！快跑快跑！", "Whoa! The Scoutmaster actually caught up! Run!");
                expr = "surprised";
                emote = "hop";
            }
            else if (stageKind == CutsceneStageKind.WithScoutmasterBoarding)
            {
                line = Loc.T("居然连队长都一起拉上直升机了，太酷啦！", "We actually brought the Scoutmaster onto the chopper too!");
                expr = "excited";
                emote = "cheer";
            }
            else
            {
                line = Loc.T("登顶成功啦！直升机起飞，回家咯！", "We made it to the Peak! Chopper's taking off!");
                expr = "happy";
                emote = "spin";
            }

            SetExpressionTimed(expr, 4.8f, playVfx: true, forceVfx: true);
            TriggerEmote(emote, 1.05f, 1.55f);
            _bubbleUI?.ShowMessage(line, 4.5f, expr);
            OnSpoken?.Invoke(line, expr, 4.5f);
        }

        public void FlyToSpotBriefly(Vector3 worldPos, Vector3? lookTarget = null, float holdDurationSec = 1.25f)
        {
            if (_interactionState == CompanionInteractionState.GripRescue ||
                _interactionState == CompanionInteractionState.StunnedPhysics ||
                MergedWithPlayer)
            {
                return;
            }

            Character local = StateSampler.TryGetLocalCharacter();
            float distFromSelf = Vector3.Distance(transform.position, worldPos);
            float distFromPlayer = local != null ? Vector3.Distance(local.Head, worldPos) : float.MaxValue;

            // 动作点本来就在伴侣与玩家近身范围内（例如原地丢回/近身抛掷）：原地开心反馈即可，绝不切去半空悬停发呆
            if (distFromSelf < 0.85f &&
                distFromPlayer < 2.0f &&
                (_interactionState == CompanionInteractionState.Hovering ||
                 _interactionState == CompanionInteractionState.Returning))
            {
                SetExpressionTimed("happy", 3.0f, playVfx: true);
                if (string.IsNullOrEmpty(_activeEmote))
                {
                    TriggerEmote("nod", 0.65f, 0.7f);
                }
                return;
            }

            if (_interactionState == CompanionInteractionState.Attached)
            {
                HideNativeThrowBar();
                _isChargingThrow = false;
                _throwCharge = 0f;
            }

            StopGuidingBeacon();
            _isBriefSpotVisit = true;
            _briefSpotHoverPoint = worldPos;
            if (lookTarget.HasValue && Vector3.Distance(lookTarget.Value, worldPos) >= 0.35f)
            {
                _briefSpotLookTarget = lookTarget.Value;
                _briefSpotHasExplicitLookTarget = true;
            }
            else
            {
                _briefSpotHasExplicitLookTarget = false;
            }
            _briefSpotHoldSec = Mathf.Clamp(holdDurationSec, 0.45f, 3.0f);
            _pingStartTime = Time.unscaledTime;
            _pingArrivedTime = 0f;
            _pingArrived = false;
            _interactionState = CompanionInteractionState.PingInspecting;
            SetExpressionTimed("happy", 3.5f, playVfx: true);
        }

        /// <summary>
        /// 统一表情切换入口：同步驱动 3D 形态键与粒子特效，并在超时后自动温和回归 neutral，彻底杜绝表情卡死。
        /// </summary>
        public void SetExpressionTimed(string expression, float durationSec = 5.0f, bool playVfx = true, bool forceVfx = false)
        {
            string norm = string.IsNullOrWhiteSpace(expression) ? "neutral" : expression.Trim().ToLowerInvariant();
            string prev = _visualManager != null ? _visualManager.CurrentExpression : "neutral";
            _visualManager?.SetExpression(norm);

            if (norm == "neutral")
            {
                _expressionExpiresAt = 0f;
            }
            else
            {
                float ttl = durationSec > 0.5f ? durationSec : (norm == "worried" ? 6.5f : 4.8f);
                _expressionExpiresAt = Time.unscaledTime + ttl;
                if (playVfx && (forceVfx || !string.Equals(prev, norm, StringComparison.OrdinalIgnoreCase)))
                {
                    _expressionVfx?.PlayForExpression(norm, forceVfx);
                }
            }
        }

        /// <summary>
        /// 供 Alt+C 伴侣手册「实时表情预览」按钮调用：立刻切换表情并释放粒子特效。
        /// </summary>
        public void PreviewExpression(string expression)
        {
            SetExpressionTimed(expression, 8.0f, playVfx: true, forceVfx: true);
            if (!string.Equals(expression, "neutral", StringComparison.OrdinalIgnoreCase))
            {
                TriggerEmote(expression == "excited" ? "cheer" : "hop", 0.55f, 0.55f);
            }
        }

        /// <summary>
        /// 响应本地玩家鼠标中键标记点：
        /// - 在合理牵引半径内（默认 22m，可在面板调 8-45m）飞往目标附近悬停；
        /// - 中远距离标记（上限内但超出牵引半径）会沿射线飞至牵引上限处遥望，不至于飞没影；
        /// - 极远山顶/天际线标记（> max(maxDist*2.4, 55m)）仍记录真实标点供物品使用，但不拖走小鱼。
        /// </summary>
        public void FlyToPing(Vector3 point, Vector3 hitNormal)
        {
            if (_config == null || !_config.Enabled.Value || _masterDisabled || !_config.EnablePingFly.Value || !IsVisible)
                return;

            Character local = StateSampler.TryGetLocalCharacter();
            if (local == null) return;

            float maxDist = Mathf.Clamp(_config.PingMaxDistance.Value, 8f, 45f);
            float ignoreBeyond = Mathf.Max(maxDist * 2.4f, 55f);
            Vector3 fromPlayer = point - local.Head;
            float dist = fromPlayer.magnitude;
            if (dist < 0.8f) return;

            Vector3 safeNormal = hitNormal.sqrMagnitude > 0.001f ? hitNormal.normalized : Vector3.up;

            // 离线模式双标道具部署：当伴侣已飞抵标记点附近且背包里装着可部署/可用道具时，短时间内再次连标两次同一位置即立刻使用！
            bool canDoublePingUse =
                !IsBridgeOnline &&
                _config.OfflineDoublePingUse.Value &&
                _inventory != null &&
                _inventory.HasItem &&
                _inventory.IsEligibleForOfflineDoublePing() &&
                !_isBriefSpotVisit &&
                _interactionState == CompanionInteractionState.PingInspecting &&
                (_pingArrived || Vector3.Distance(transform.position, _pingHoverPoint) <= 1.45f) &&
                Vector3.Distance(point, _pingSurfacePoint) <= 3.2f;

            if (canDoublePingUse)
            {
                float now = Time.unscaledTime;
                _pingSurfacePoint = point;
                _pingNormal = safeNormal;
                _hasRecentPing = true;
                _recentPingTime = now;
                _pingArrivedTime = now; // 延长悬停时间，等待第二下确认标点

                if (now - _pingConfirmTapAt <= 2.6f && Vector3.Distance(point, _pingConfirmPoint) <= 3.2f)
                {
                    _pingConfirmTapAt = -999f;
                    if (_inventory.TryUseStoredItem(local, "player", point, safeNormal, out Vector3? moveSpot, out string useMsg, confirmed: false))
                    {
                        if (moveSpot.HasValue) FlyToSpotBriefly(moveSpot.Value);
                        _sfxSynth?.PlayBubblePop();
                        TriggerEmote("cheer", 0.75f, 0.85f);
                        SetExpressionTimed("happy", 3.5f, playVfx: true);
                        if (_config.EnableOfflineBubbles.Value && !string.IsNullOrWhiteSpace(useMsg))
                        {
                            ShowRescueBubble(useMsg, "happy");
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(useMsg))
                    {
                        SetExpressionTimed("worried", 3.0f, playVfx: false);
                        if (_config.EnableOfflineBubbles.Value)
                        {
                            ShowRescueBubble(useMsg, "worried");
                        }
                    }
                    return;
                }
                else
                {
                    _pingConfirmTapAt = now;
                    _pingConfirmPoint = point;
                    _sfxSynth?.PlayBubblePop();
                    TriggerEmote("hop", 0.55f, 0.7f);
                    SetExpressionTimed("excited", 2.8f, playVfx: true);
                    if (_config.EnableOfflineBubbles.Value)
                    {
                        string itemName = _inventory.CurrentItemInfo?.Name ?? Loc.T("道具", "item");
                        ShowRescueBubble(
                            Loc.F("再标一次就用「{0}」！", "Ping once more to use '{0}'!", itemName),
                            "excited");
                    }
                    return;
                }
            }

            _pingConfirmTapAt = -999f;

            // 记录真实标记点（供放绳/岩钉/藤蔓/魔豆等道具定位）
            _pingSurfacePoint = point;
            _pingNormal = safeNormal;
            _hasRecentPing = true;
            _recentPingTime = Time.unscaledTime;

            if (dist > ignoreBeyond)
            {
                // 极远山峰/地平线标点：不把小鱼拖出视野
                return;
            }

            if (_interactionState == CompanionInteractionState.GripRescue ||
                _interactionState == CompanionInteractionState.StunnedPhysics ||
                _interactionState == CompanionInteractionState.HelpingHand ||
                MergedWithPlayer)
            {
                // 正在绝境抓手、拉一把、被砸晕物理倒地或已牺牲融合时不响应标记飞行
                return;
            }

            if (_interactionState == CompanionInteractionState.Attached)
            {
                HideNativeThrowBar();
                _isChargingThrow = false;
                _throwCharge = 0f;
            }

            Vector3 hoverDest = dist > maxDist
                ? local.Head + fromPlayer.normalized * maxDist + Vector3.up * 0.45f
                : point + safeNormal * 0.62f + Vector3.up * 0.42f;

            StopGuidingBeacon();
            _isBriefSpotVisit = false;
            _briefSpotHasExplicitLookTarget = false;
            _pingHoverPoint = hoverDest;
            _pingStartTime = Time.unscaledTime;
            _pingArrivedTime = 0f;
            _pingArrived = false;
            _moveMode = "follow";
            _moveModeUntil = 0f;
            _interactionState = CompanionInteractionState.PingInspecting;
            SetExpressionTimed("thinking", 4.5f, playVfx: true);
        }

        public CompanionStateDto BuildCompanionState()
        {
            return new CompanionStateDto
            {
                Name = Loc.Name,
                VisualMode = RequestedVisualMode,
                ActiveVisualMode = ActiveVisualMode,
                MoveMode = _moveMode,
                Expression = CurrentExpression,
                InteractionState = MergedWithPlayer ? "merged" : InteractionStateName,
                PreferredSide = PreferredSideName,
                GripRescueArmed = _rescueDirector != null && _rescueDirector.GripRescueArmed,
                GripRescueUsedThisRun = _rescueDirector != null && _rescueDirector.GripRescueUsedThisRun,
                SacrificeReviveUsedThisRun = _rescueDirector != null && _rescueDirector.SacrificeReviveUsedThisRun,
                MergedWithPlayer = MergedWithPlayer,
                PendingFatalCollapse = _rescueDirector != null && _rescueDirector.IsPendingFatalCollapse,
                ThermalComfortActive = _thermalComfortActive,
                ThermalComfortMode = _thermalComfortMode,
                HugSharedItem = _inventory != null ? _inventory.ActiveHugShareLabel : string.Empty,
                HugRegenBoost = CompanionInventory.IsGroundedRegenBoostingNow,
                HugRegenBoostPct = CompanionInventory.IsGroundedRegenBoostingNow
                    ? Mathf.RoundToInt(CompanionInventory.ActiveHugGroundedRegenBonusRatio * 100f)
                    : 0,
                HugAssistTier = CompanionBalancePolicy.ResolveHugAssist(_config).TierId,
                HasGliderReady = _inventory != null && _inventory.HasGliderReady,
                BalanceProfile = CompanionBalancePolicy.Resolve(_config).ProfileId,
                MischiefMode = _prankController != null ? _prankController.ResolveNormalizedMischiefMode() : "playful",
                ActiveAilment = _prankController != null ? _prankController.ActiveAilment : "none",
                AilmentRemainingSec = _prankController != null ? (float)Math.Round(_prankController.AilmentRemainingSec, 1) : 0f,
                PrankCooldownRemainingSec = _prankController != null ? (float)Math.Round(_prankController.PrankCooldownRemainingSec, 1) : 0f,
                NearbyPrankItems = _prankController != null ? _prankController.GetNearbyPrankItemsSnapshot(forceRefresh: false) : new System.Collections.Generic.List<NearbyPrankItemDto>(),
                PrankWatch = _prankController != null ? _prankController.BuildPrankWatchDto() : null,
                HelpingHandPhase = _helpingHand != null && _helpingHand.Phase != HelpingHandPhase.Idle ? _helpingHand.PhaseName : null,
                HelpingHandWaitSec = _helpingHand != null && _helpingHand.WaitRemainingSec > 0.1f ? (float?)Math.Round(_helpingHand.WaitRemainingSec, 1) : null,
                HelpingHandEscortActive = _helpingHand != null && _helpingHand.IsEscortActive ? (bool?)true : null,
                HelpingHandEscortRemainingUses = _helpingHand != null && _helpingHand.IsEscortActive ? (int?)_helpingHand.EscortRemainingUses : null,
                HelpingHandEscortRemainingSec = _helpingHand != null && _helpingHand.IsEscortActive ? (float?)Math.Round(_helpingHand.EscortRemainingSec, 1) : null,
                HelpingHandCooldownSec = _helpingHand != null && _helpingHand.CooldownRemainingSec > 0.1f ? (float?)Math.Round(_helpingHand.CooldownRemainingSec, 1) : null,
                HelpingHandQuotaRemaining = _helpingHand != null && _helpingHand.LedgeQuotaMax > 0 ? (int?)_helpingHand.LedgeQuotaRemaining : null,
                HelpingHandQuotaMax = _helpingHand != null && _helpingHand.LedgeQuotaMax > 0 ? (int?)_helpingHand.LedgeQuotaMax : null,
                BagItem = _inventory != null ? _inventory.CurrentItemInfo : null
            };
        }

        private void HandlePrankNarrativeEdge(string edgeType, string severity, string summary)
        {
            OnProactiveEvent?.Invoke(edgeType, severity, summary);
        }

        public void DetachForPrankFlight()
        {
            if (_interactionState == CompanionInteractionState.Attached)
            {
                Character local = StateSampler.TryGetLocalCharacter();
                DetachToFloating(local);
            }
        }

        public void ReloadVisualFromConfig()
        {
            if (_visualManager == null || _visualAnchor == null || _config == null) return;
            Loc.CompanionName = _config.CompanionName.Value;
            _visualManager.Rebuild(_visualAnchor, _config.VisualMode.Value, _config.GlbFileName.Value, _config.CompanionScale.Value);
            _visualManager.SyncSpoutConfig(_config);
            RefreshBaseColor(force: true);
            _bubbleUI?.SetSpeakerName(Loc.Name);
            _bubbleUI?.SetHeightOffset(ComputeBubbleHeightOffset());
            _bubbleUI?.SetPlacementMode(_config.Live2DBubblePlacement.Value);
            _voiceOutput?.ApplySettings(_config.EnableVoiceOutput.Value, _config.VoiceOutputVolume.Value);
            _sfxSynth?.ApplySettings(_config.EnableVoiceOutput.Value, _config.VoiceOutputVolume.Value);
        }

        /// <summary>
        /// 轻量更新伴侣名称与音量/发声开关，绝不销毁重建 3D / Spout 外观管线。
        /// </summary>
        public void ApplyAudioAndNameConfig()
        {
            if (_config == null) return;
            Loc.CompanionName = _config.CompanionName.Value;
            _bubbleUI?.SetSpeakerName(Loc.Name);
            _voiceOutput?.ApplySettings(_config.EnableVoiceOutput.Value, _config.VoiceOutputVolume.Value);
            _sfxSynth?.ApplySettings(_config.EnableVoiceOutput.Value, _config.VoiceOutputVolume.Value);
        }

        private float ComputeBubbleHeightOffset()
        {
            float scale = _config != null ? _config.CompanionScale.Value : 0.34f;
            if (_visualManager != null && _visualManager.IsLive2DModeRequested)
            {
                return Mathf.Clamp(scale * 1.65f, 0.48f, 1.35f);
            }
            return Mathf.Max(0.38f, scale * 1.25f);
        }

        public void ShowVtuberSubtitle(string text, float speakDurationSec)
        {
            if (string.IsNullOrWhiteSpace(text) || MergedWithPlayer) return;
            EnsureFreshLivePortraitForBubble();
            _bubbleUI?.ShowSubtitleLine(text, speakDurationSec);
        }

        public void CutVtuberSubtitle()
        {
            _bubbleUI?.CutSubtitle();
        }

        public void ShowPreviewBubble(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            EnsureFreshLivePortraitForBubble();
            _bubbleUI?.ShowMessage(text, 5.5f, "happy");
        }

        private void EnsureFreshLivePortraitForBubble()
        {
            if (_visualManager == null || _config == null) return;
            _visualManager.SyncSpoutConfig(_config);
            if (_visualManager.IsSpoutWanted)
            {
                _visualManager.TickSpout(needFullBody: _visualManager.IsLive2DModeRequested, needPortrait: true);
            }
            Texture portrait = _visualManager.LivePortraitTexture;
            _bubbleUI?.SetPortraitTexture(portrait, portrait != null);
            _bubbleUI?.SetPlacementMode(_config.Live2DBubblePlacement.Value);
        }

        public void RefreshBaseColor(bool force = false)
        {
            if (_config == null || _visualManager == null) return;

            Color target = CompanionConfig.ParseColorHex(_config.CustomColorHex.Value, new Color(0.55f, 0.84f, 0.98f, 1f));
            if (_config.FollowPlayerColor.Value)
            {
                Character local = StateSampler.TryGetLocalCharacter();
                if (local != null)
                {
                    try
                    {
                        var cust = local.GetComponent<CharacterCustomization>() ?? local.GetComponentInChildren<CharacterCustomization>(true);
                        if (cust != null)
                        {
                            Color pc = cust.PlayerColor;
                            pc.a = 1f;
                            if (pc.maxColorComponent > 0.04f)
                            {
                                target = pc;
                            }
                        }
                    }
                    catch { }
                }
            }

            Color cur = _visualManager.CurrentBaseColor;
            bool changed = force ||
                Mathf.Abs(cur.r - target.r) > 0.01f ||
                Mathf.Abs(cur.g - target.g) > 0.01f ||
                Mathf.Abs(cur.b - target.b) > 0.01f;
            if (changed)
            {
                _visualManager.SetBaseColor(target);
            }
        }

        public void Say(string text, string expression, string emote, float? durationSec, string audioWavBase64, out string audioNote, bool expectVoice = false)
        {
            audioNote = null;
            if ((expectVoice || !string.IsNullOrWhiteSpace(audioWavBase64)) && _voiceOutput != null)
            {
                _voiceOutput.NotifyVoiceIncoming(2.8f);
            }

            if (!string.IsNullOrWhiteSpace(expression))
            {
                float exprDur = durationSec.HasValue ? Mathf.Clamp(durationSec.Value, 3.0f, 10.0f) : 5.5f;
                SetExpressionTimed(expression, exprDur, playVfx: true);
            }

            if (!string.IsNullOrWhiteSpace(emote))
            {
                TriggerEmote(emote, 1f, 1.4f);
            }

            EnsureFreshLivePortraitForBubble();
            _bubbleUI?.ShowMessage(text, durationSec, CurrentExpression);

            if (!string.IsNullOrWhiteSpace(audioWavBase64) && _voiceOutput != null)
            {
                if (!_voiceOutput.TryPlayWavBase64(audioWavBase64, null, out string err))
                {
                    audioNote = err;
                }
            }

            OnSpoken?.Invoke(text, CurrentExpression, durationSec);
        }

        public bool PlayVoice(string audioWavBase64, float? volumeOverride, out string error)
        {
            if (_voiceOutput == null)
            {
                error = "游戏内 3D 发声模块尚未初始化。";
                return false;
            }
            return _voiceOutput.TryPlayWavBase64(audioWavBase64, volumeOverride, out error);
        }

        public void StopVoice()
        {
            _voiceOutput?.StopAndReleaseClip("rpc_voice_stop");
        }

        public void SetMoveMode(string mode, float durationSec, float offsetMeters)
        {
            string normalized = (mode ?? "follow").Trim().ToLowerInvariant();
            if (normalized != "follow" && normalized != "ahead" && normalized != "high" && normalized != "orbit")
            {
                normalized = "follow";
            }

            if (_interactionState == CompanionInteractionState.GripRescue ||
                _interactionState == CompanionInteractionState.StunnedPhysics ||
                MergedWithPlayer)
            {
                return;
            }

            if (_interactionState == CompanionInteractionState.Attached && (normalized != "follow" || _attachedByAi))
            {
                DetachToFloating(StateSampler.TryGetLocalCharacter());
            }
            else if (_interactionState == CompanionInteractionState.PingInspecting ||
                     _interactionState == CompanionInteractionState.Guiding ||
                     _interactionState == CompanionInteractionState.HelpingHand)
            {
                if (_interactionState == CompanionInteractionState.HelpingHand)
                {
                    _helpingHand?.AbortForHigherPriority($"切换移动模式为 {normalized}");
                }
                StopGuidingBeacon();
                _isBriefSpotVisit = false;
                _briefSpotHasExplicitLookTarget = false;
                _interactionState = normalized == "follow"
                    ? CompanionInteractionState.Returning
                    : CompanionInteractionState.Hovering;
                if (_interactionState == CompanionInteractionState.Returning)
                {
                    _returnStartTime = Time.unscaledTime;
                }
            }

            _moveMode = normalized;
            _moveModeOffset = Mathf.Clamp(offsetMeters > 0.1f ? offsetMeters : 2.6f, 0.8f, 12.0f);
            _moveModeUntil = normalized == "follow"
                ? 0f
                : Time.unscaledTime + Mathf.Clamp(durationSec > 0.5f ? durationSec : 8.0f, 1.5f, 30.0f);
            _orbitAngle = 0f;
        }

        /// <summary>
        /// 判定昏倒中的玩家是否处于「非真性死亡 + 存在伴侣可贴贴消退的假状态（寒冷/炎热/昏睡）」。
        /// 严格复用《PEAK》原版 Character.HasMeaningfulTempStatuses()、willZombify 与 shouldPetrify：
        /// 一旦属于真性死亡，一律返回 false，绝不干扰真死推送与牺牲复活流程。
        /// </summary>
        public bool CanHugRelieveCollapsedPlayer(Character local, out string relievableSummary)
        {
            relievableSummary = string.Empty;
            if (local == null || local.data == null || local.inAirport || local.data.dead)
                return false;
            if (!local.data.passedOut && !local.data.fullyPassedOut)
                return false;
            if (local.refs == null || local.refs.afflictions == null)
                return false;

            CharacterAfflictions aff = local.refs.afflictions;
            bool hasMeaningfulTemp = FallLethalityEstimator.HasMeaningfulTempStatuses(local, true);
            bool isTrueDeath = !hasMeaningfulTemp || aff.willZombify || local.data.shouldPetrify;
            if (isTrueDeath)
                return false;

            HugAssistRules rules = _inventory != null
                ? _inventory.CurrentHugAssistRules
                : CompanionBalancePolicy.ResolveHugAssist(_config);

            bool lanternCold = false;
            bool lanternHot = false;
            bool lanternDrowsy = false;
            if (_inventory != null && _inventory.IsLightCurrentlyLit)
            {
                var effects = _inventory.CollectActiveLanternEffects(out _, out _);
                for (int i = 0; i < effects.Count; i++)
                {
                    if (effects[i].ReducePerSec <= 0f) continue;
                    if (effects[i].StatusType == CharacterAfflictions.STATUSTYPE.Cold) lanternCold = true;
                    else if (effects[i].StatusType == CharacterAfflictions.STATUSTYPE.Hot) lanternHot = true;
                    else if (effects[i].StatusType == CharacterAfflictions.STATUSTYPE.Drowsy) lanternDrowsy = true;
                }
            }

            float cold = 0f;
            float hot = 0f;
            float drowsy = 0f;
            try
            {
                cold = Mathf.Max(0f, aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Cold));
                hot = Mathf.Max(0f, aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Hot));
                drowsy = Mathf.Max(0f, aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Drowsy));
            }
            catch { }

            var labels = new List<string>(3);
            if (cold >= 0.03f && !local.data.isInFog && (rules.ColdReliefPerSec > 0.0001f || lanternCold))
                labels.Add(Loc.T("寒冷", "Cold"));
            if (hot >= 0.03f && (rules.HotReliefPerSec > 0.0001f || lanternHot))
                labels.Add(Loc.T("炎热", "Hot"));
            if (drowsy >= 0.03f && (rules.DrowsyReliefPerSec > 0.0001f || lanternDrowsy))
                labels.Add(Loc.T("昏睡", "Drowsy"));

            if (labels.Count == 0)
                return false;

            relievableSummary = string.Join(Loc.T("、", "/"), labels);
            return true;
        }

        /// <summary>
        /// 由桌宠（peak_move mode="hug"）或离线自动照料发起的主动贴贴：
        /// - 玩家清醒时：主动贴靠到屏幕侧边互动（可随时按 C 或调 peak_move(mode="follow") 解除）；
        /// - 玩家晕倒且非真死时：飞到玩家脸颊旁贴贴，协助消退寒冷/炎热/昏睡直到玩家自然苏醒后自动轻放回悬浮；
        /// - 玩家已判定真性死亡时：直接拒绝并提示交由 peak_rescue 决策。
        /// </summary>
        public bool TryStartHug(bool byAi, bool forCollapseRescue, out string message)
        {
            message = string.Empty;
            if (_interactionState == CompanionInteractionState.GripRescue ||
                _interactionState == CompanionInteractionState.StunnedPhysics ||
                MergedWithPlayer)
            {
                message = "你当前正处于抓手救援、物理眩晕或融合态，暂时无法主动贴贴。";
                return false;
            }

            Character local = StateSampler.TryGetLocalCharacter();
            if (local == null || local.data == null)
            {
                message = "当前不在爬山局内，无法主动贴贴。";
                return false;
            }

            if (local.data.dead)
            {
                message = "玩家已经阵亡，无法通过贴贴唤醒。";
                return false;
            }

            bool isCollapsed = local.data.passedOut || local.data.fullyPassedOut;
            if (isCollapsed)
            {
                bool hasMeaningfulTemp = FallLethalityEstimator.HasMeaningfulTempStatuses(local, true);
                bool willZombify = local.refs != null && local.refs.afflictions != null && local.refs.afflictions.willZombify;
                if (!hasMeaningfulTemp || willZombify || local.data.shouldPetrify)
                {
                    message = "玩家当前已判定为不可逆真性死亡，贴贴无法救回，请视情况通过 peak_rescue 决策是否牺牲复活。";
                    return false;
                }

                bool canRelieve = CanHugRelieveCollapsedPlayer(local, out string relievable);
                Camera cam = ScoutCamera.ResolveMainCamera();
                AttachToScreenCorner(local, cam, emitProactive: false);
                _attachedByAi = byAi;
                _attachedForCollapseRescue = true;
                SetExpressionTimed("worried", 6.0f, playVfx: true);
                message = canRelieve
                    ? $"已主动飞到晕倒的玩家身旁贴贴，正在协助消退{relievable}（不会叠加额外负重，玩家苏醒后自动松开）。"
                    : "已飞到晕倒的玩家身旁守候贴贴（当前档位或道具对现有异常无直接消退加成）。";
                return true;
            }

            Camera awakeCam = ScoutCamera.ResolveMainCamera();
            AttachToScreenCorner(local, awakeCam, emitProactive: false);
            _attachedByAi = byAi;
            _attachedForCollapseRescue = forCollapseRescue;
            message = "已主动贴近玩家开始贴贴（随时可按互动键或调 peak_move(mode=\"follow\") 松开）。";
            return true;
        }

        /// <summary>
        /// 桌宠判断可走安全路线后驱动伴侣实地起飞带路（支持单点与最多 3 段接力带路）：
        /// 伴侣沿可见弧线飞到目标落脚点上方悬停并转身面向玩家招手，脚下亮起柔和光环，
        /// 玩家靠近后自动领往下一站或开心回归跟随。
        /// </summary>
        public bool StartGuideWaypoints(List<TerrainScanner.CachedWaypoint> waypoints, float durationSec, out string summary)
        {
            summary = string.Empty;
            if (waypoints == null || waypoints.Count == 0)
            {
                summary = "缺少可飞往的带路路点。";
                return false;
            }
            if (_interactionState == CompanionInteractionState.GripRescue ||
                _interactionState == CompanionInteractionState.StunnedPhysics ||
                MergedWithPlayer)
            {
                summary = "你当前正处于救援、物理眩晕或融合态，暂时无法起飞带路。";
                return false;
            }

            Character local = StateSampler.TryGetLocalCharacter();
            if (local == null || local.data == null)
            {
                summary = "当前不在局内，无法起飞带路。";
                return false;
            }

            if (_interactionState == CompanionInteractionState.Attached)
            {
                DetachToFloating(local);
            }

            StopGuidingBeacon();
            _guideQueue.Clear();

            float maxLeash = Mathf.Clamp(_config != null ? _config.PingMaxDistance.Value + 4f : 26f, 16f, 42f);
            int terrainMask = GetTerrainMask();
            int limit = Mathf.Min(3, waypoints.Count);

            for (int i = 0; i < limit; i++)
            {
                TerrainScanner.CachedWaypoint wp = waypoints[i];
                if (wp == null) continue;

                Vector3 surfPos = wp.Position;
                Vector3 surfNorm = wp.Normal.sqrMagnitude > 0.001f ? wp.Normal.normalized : Vector3.up;
                Vector3 fromPlayer = surfPos - local.Head;
                float dist = fromPlayer.magnitude;
                bool clamped = false;

                Vector3 hoverPos;
                if (dist > maxLeash && dist > 0.01f)
                {
                    clamped = true;
                    hoverPos = local.Head + (fromPlayer / dist) * maxLeash + Vector3.up * 0.55f;
                    surfPos = hoverPos - Vector3.up * 0.65f;
                    surfNorm = Vector3.up;
                }
                else
                {
                    float liftUp = 0.72f;
                    if (Physics.Raycast(surfPos + Vector3.up * 0.15f, Vector3.up, out RaycastHit ceilHit, 1.45f, terrainMask, QueryTriggerInteraction.Ignore))
                    {
                        liftUp = Mathf.Clamp(ceilHit.distance - 0.35f, 0.32f, 0.72f);
                    }
                    hoverPos = surfPos + surfNorm * 0.32f + Vector3.up * liftUp;
                    // 带路悬停位同样过 TerrainClearanceHelper 外推，防止停在凹凸岩壁边缘时半个身子埋进山岩
                    hoverPos = TerrainClearanceHelper.PushOutOfTerrain(
                        hoverPos,
                        safeAirOrigin: surfPos + Vector3.up * 1.15f,
                        preferredOutNormal: (surfNorm + Vector3.up * 0.5f).normalized,
                        clearanceRadius: 0.28f,
                        terrainMask: terrainMask);
                }

                _guideQueue.Add(new GuideWaypointEntry
                {
                    Id = wp.Id,
                    Label = wp.Label,
                    Direction = wp.Direction,
                    SurfacePos = surfPos,
                    SurfaceNormal = surfNorm,
                    HoverPos = hoverPos,
                    ClampedToLeash = clamped
                });
            }

            if (_guideQueue.Count == 0)
            {
                summary = "未解析到有效带路坐标。";
                return false;
            }

            _guideIndex = 0;
            _guideHoldSec = Mathf.Clamp(durationSec > 1.0f ? durationSec : 20.0f, 6.0f, 40.0f);
            _guideStartTime = Time.unscaledTime;
            _guideArrivedTime = 0f;
            _guideArrived = false;
            _guideNextPulseAt = Time.unscaledTime + 3.2f;
            _guideNextTrailAt = Time.unscaledTime;
            _moveMode = "follow";
            _moveModeUntil = 0f;
            _interactionState = CompanionInteractionState.Guiding;

            GuideWaypointEntry first = _guideQueue[0];
            _guideBeaconVfx?.ShowAt(first.SurfacePos, first.SurfaceNormal);
            SetExpressionTimed("excited", 6.0f, playVfx: true);
            TriggerEmote("hop", 0.65f, 0.55f);
            _sfxSynth?.PlayBubblePop();

            if (_guideQueue.Count == 1)
            {
                string clampNote = first.ClampedToLeash ? "（目标偏远，已飞至最远可视边界指向该方向）" : "";
                summary = $"已起飞带路前往 {first.Id}（{first.Label}·{first.Direction}），脚下已亮起引导光环并面向玩家等待{clampNote}。";
            }
            else
            {
                var legs = new List<string>(_guideQueue.Count);
                for (int i = 0; i < _guideQueue.Count; i++)
                {
                    GuideWaypointEntry g = _guideQueue[i];
                    legs.Add($"{g.Id}({g.Label}·{g.Direction})");
                }
                summary = $"已开启 {_guideQueue.Count} 段接力带路：{string.Join(" -> ", legs)}；先飞往 {first.Id} 悬停带路，玩家靠近后自动起飞领往下一站。";
            }

            _log?.LogInfo($"[Guide] {summary}");
            return true;
        }

        private void StopGuidingBeacon()
        {
            _guideQueue.Clear();
            _guideIndex = 0;
            _guideArrived = false;
            _guideBeaconVfx?.Hide();
        }

        public void TriggerEmote(string emote, float intensity, float durationSec)
        {
            string normalized = (emote ?? "hop").Trim().ToLowerInvariant();
            if (normalized != "spin" && normalized != "hop" && normalized != "wiggle" && normalized != "nod" && normalized != "cheer")
            {
                normalized = "hop";
            }

            _activeEmote = normalized;
            _emoteStartTime = Time.unscaledTime;
            _emoteDuration = Mathf.Clamp(durationSec > 0.2f ? durationSec : 1.3f, 0.4f, 6.0f);
            _emoteIntensity = Mathf.Clamp(intensity > 0.1f ? intensity : 1.0f, 0.3f, 2.5f);

            OnEmoteTriggered?.Invoke(_activeEmote, _emoteDuration);
        }

        public bool CaptureScout(float forwardMeters, float upMeters, float pitchDeg, int width, int height,
            out ScoutResultDto result, out string error)
        {
            result = null;
            error = null;
            if (_scoutCamera == null)
            {
                error = "ScoutCamera 未就绪。";
                return false;
            }

            Character local = StateSampler.TryGetLocalCharacter();
            Vector3 origin = transform.position;
            Vector3 forwardFlat = Vector3.forward;
            bool viaPlayerEyes = MergedWithPlayer;

            if (viaPlayerEyes)
            {
                // 已牺牲与玩家融为一体：直接借助玩家的眼睛观察前方（不允许伴侣飞出很远探路）
                Camera cam = ScoutCamera.ResolveMainCamera();
                if (cam != null)
                {
                    origin = cam.transform.position;
                    Vector3 f = cam.transform.forward;
                    f.y = 0f;
                    forwardFlat = f.sqrMagnitude > 0.001f ? f.normalized : cam.transform.forward;
                }
                else if (local != null)
                {
                    origin = local.Head;
                    if (local.data != null && local.data.lookDirection_Flat.sqrMagnitude > 0.001f)
                        forwardFlat = local.data.lookDirection_Flat.normalized;
                }
                forwardMeters = Mathf.Clamp(forwardMeters, 0f, 1.5f);
                upMeters = Mathf.Clamp(upMeters, -0.5f, 0.8f);
            }
            else if (local != null)
            {
                try
                {
                    if (!IsVisible) origin = local.Head + Vector3.up * 0.5f;
                    if (local.data != null && local.data.lookDirection_Flat.sqrMagnitude > 0.001f)
                        forwardFlat = local.data.lookDirection_Flat.normalized;
                }
                catch { }
            }
            else
            {
                Camera cam = ScoutCamera.ResolveMainCamera();
                if (cam != null)
                {
                    origin = cam.transform.position;
                    Vector3 f = cam.transform.forward;
                    f.y = 0f;
                    forwardFlat = f.sqrMagnitude > 0.001f ? f.normalized : cam.transform.forward;
                }
            }

            Vector3? focusPoint = null;
            Vector3? wallNormal = null;
            if (!viaPlayerEyes)
            {
                Vector3? recentPing = RecentPingPoint;
                if (recentPing.HasValue &&
                    ((!_isBriefSpotVisit && _interactionState == CompanionInteractionState.PingInspecting) ||
                     Vector3.Distance(origin, recentPing.Value) <= 14f))
                {
                    focusPoint = recentPing.Value;
                    wallNormal = RecentPingNormal;
                }
            }

            int w = width > 0 ? width : (_config != null ? _config.ScoutDefaultWidth.Value : 768);
            int h = height > 0 ? height : (_config != null ? _config.ScoutDefaultHeight.Value : 432);
            bool ok = _scoutCamera.CapturePng(
                origin,
                forwardFlat,
                forwardMeters,
                upMeters,
                pitchDeg,
                w,
                h,
                out result,
                out error,
                focusWorldPoint: focusPoint,
                wallNormalHint: wallNormal,
                allowSmartPullback: !viaPlayerEyes);
            if (ok && result != null)
            {
                result.ViaPlayerEyes = viaPlayerEyes;
                try
                {
                    Vector3 scanAnchor = focusPoint ?? (local != null ? local.Center : origin);
                    string scanMode = focusPoint.HasValue ? "ping" : (local != null ? "player" : "companion");
                    TerrainScanResultDto scan = TerrainScanner.Scan(local, scanAnchor, forwardFlat, scanMode, 2.5f);
                    result.TerrainSummary = scan.CompactSummary;
                }
                catch { }
            }
            return ok;
        }

        public bool CaptureTerrainScan(string focus, float gridStepMeters, out TerrainScanResultDto result, out string error)
        {
            result = null;
            error = null;
            Character local = StateSampler.TryGetLocalCharacter();
            Camera cam = ScoutCamera.ResolveMainCamera();

            Vector3 fwd = Vector3.forward;
            if (local != null && local.data != null && local.data.lookDirection_Flat.sqrMagnitude > 0.001f)
            {
                fwd = local.data.lookDirection_Flat.normalized;
            }
            else if (cam != null)
            {
                Vector3 cf = cam.transform.forward;
                cf.y = 0f;
                if (cf.sqrMagnitude > 0.001f) fwd = cf.normalized;
            }

            string mode = string.IsNullOrWhiteSpace(focus) ? "player" : focus.Trim().ToLowerInvariant();
            Vector3 anchor;
            if (mode == "ping" && RecentPingPoint.HasValue)
            {
                anchor = RecentPingPoint.Value;
                if (local != null)
                {
                    Vector3 toPing = anchor - local.Center;
                    toPing.y = 0f;
                    if (toPing.sqrMagnitude > 0.25f) fwd = toPing.normalized;
                }
            }
            else if (mode == "companion" && !MergedWithPlayer && IsVisible)
            {
                anchor = transform.position;
            }
            else if (local != null)
            {
                mode = "player";
                anchor = local.Center;
            }
            else if (cam != null)
            {
                mode = "camera";
                anchor = cam.transform.position;
            }
            else
            {
                error = "当前不在局内，无法扫描 3D 地形数据。";
                return false;
            }

            try
            {
                result = TerrainScanner.Scan(local, anchor, fwd, mode, gridStepMeters > 0.5f ? gridStepMeters : 2.5f);
                return true;
            }
            catch (Exception ex)
            {
                error = $"地形扫描异常: {ex.Message}";
                return false;
            }
        }

        private void LateUpdate()
        {
            if (_config == null || !_config.Enabled.Value || _masterDisabled)
            {
                DeactivateStunPhysicsBody();
                StopGuidingBeacon();
                _isFirstPersonAttached = false;
                _attachedMainCam = null;
                HideNativeThrowBar();
                _inventory?.CloseBagMenu();
                _inventory?.TickHugAbilityShare(null, false, 0f);
                _hugScreenVfx.Tick(0f, 0f, Time.unscaledDeltaTime);
                SetVisible(false);
                _flatDepthPass?.ClearPending();
                _screenOverlay?.Hide();
                _bubbleUI?.HideImmediately();
                _voiceOutput?.StopAndReleaseClip("disabled");
                return;
            }

            Character local = StateSampler.TryGetLocalCharacter();
            if (local == null || local.data == null)
            {
                DeactivateStunPhysicsBody();
                StopGuidingBeacon();
                _isFirstPersonAttached = false;
                _attachedMainCam = null;
                HideNativeThrowBar();
                SetVisible(false);
                _bubbleUI?.HideImmediately();
                _voiceOutput?.StopAndReleaseClip("no_local_char");
                _hasSnappedToPlayer = false;
                _hasFilteredHead = false;
                _hasCheekYaw = false;
                _hasCachedCheekPose = false;
                _currentMoveSpeed = 0f;
                _interactionState = CompanionInteractionState.Hovering;
                _inventory?.CloseBagMenu();
                _inventory?.TickHugAbilityShare(null, false, 0f);
                _hugScreenVfx.Tick(0f, 0f, Time.unscaledDeltaTime);

                // 在主菜单打开 Alt+C 调整 Live2D (Spout2) 取景时也实时刷新双路预览
                if (_visualManager != null)
                {
                    _visualManager.SyncSpoutConfig(_config);
                    bool previewInMenu = CompanionSettingsUI.IsAnyPanelOpen && _visualManager.IsSpoutWanted;
                    _visualManager.TickSpout(previewInMenu, previewInMenu);
                }
                return;
            }

            // 本局已结束进入结算页（全员阵亡结算页 / 直升机登顶确认结算页）：
            // 立即隐藏游戏内伴侣、气泡与 3D 播报，避免在结算画面中错位显示或吞掉桌宠台词
            if (StateSampler.IsEndScreenOrRunEnded(local, out _))
            {
                DeactivateStunPhysicsBody();
                StopGuidingBeacon();
                _isFirstPersonAttached = false;
                _attachedMainCam = null;
                HideNativeThrowBar();
                _inventory?.CloseBagMenu();
                _inventory?.TickHugAbilityShare(local, false, 0f);
                _hugScreenVfx.Tick(0f, 0f, Time.unscaledDeltaTime);
                _visualManager?.SetGhostMode(false);
                SetVisible(false);
                _flatDepthPass?.ClearPending();
                _screenOverlay?.Hide();
                _bubbleUI?.HideImmediately();
                _voiceOutput?.StopAndReleaseClip("end_screen");
                return;
            }

            try
            {
                float dt = Mathf.Clamp(Time.deltaTime, 0.0001f, 0.1f);
                _bobTime += dt;
                Camera mainCam = ScoutCamera.ResolveMainCamera();
                bool bridgeOnline = _isBridgeConnectedFn != null && _isBridgeConnectedFn();

                if (_visualManager != null)
                {
                    _visualManager.SyncSpoutConfig(_config);
                    bool panelOpen = CompanionSettingsUI.IsAnyPanelOpen;
                    bool needBody = _visualManager.IsLive2DModeRequested || (panelOpen && _visualManager.IsSpoutWanted);
                    bool needPortrait = (_bubbleUI != null && _bubbleUI.IsShowing) || (panelOpen && _visualManager.IsSpoutWanted);
                    _visualManager.TickSpout(needBody, needPortrait);

                    Texture livePortrait = _visualManager.LivePortraitTexture;
                    _bubbleUI?.SetPortraitTexture(livePortrait, livePortrait != null);
                    _bubbleUI?.SetPlacementMode(_config.Live2DBubblePlacement.Value);
                }

                // 0) 结局实机过场期间（含本地无结算三版本预览）：
                //    与正常局内完全一致的自然身侧伴飞流程（以角色躯干参考系驱动，彻底去掉生硬锁死头部与头顶绕圈），
                //    支持平滑阻尼惯性、真实 3D 障碍/舱顶/镜头防穿帮，以及全部 peak_move / peak_emote / peak_say 互动！
                if (CutsceneCompanionDirector.Instance != null &&
                    CutsceneCompanionDirector.Instance.IsCutsceneActive)
                {
                    if (CutsceneCompanionDirector.Instance.TryResolveLocalScoutAnchor(
                            local,
                            MergedWithPlayer,
                            out bool cutsceneShowCompanion,
                            out CutsceneScoutAnchor anchor))
                    {
                        bool firstCutsceneFrame = !_isInCutsceneFollow;
                        _isInCutsceneFollow = true;
                        DeactivateStunPhysicsBody();
                        _isFirstPersonAttached = false;
                        _attachedMainCam = null;
                        if (_interactionState == CompanionInteractionState.Attached ||
                            _interactionState == CompanionInteractionState.StunnedPhysics)
                        {
                            _interactionState = CompanionInteractionState.Hovering;
                        }
                        HideNativeThrowBar();
                        _inventory?.CloseBagMenu();
                        _inventory?.TickHugAbilityShare(local, false, dt);
                        _hugScreenVfx.Tick(0f, 0f, dt);
                        _visualManager?.SetGhostMode(false);
                        SetVisible(cutsceneShowCompanion);

                        if (cutsceneShowCompanion)
                        {
                            if (firstCutsceneFrame)
                            {
                                _cutsceneSideSign = _preferredSide < 0 ? -1f : 1f;
                                _cutsceneSideFlipLockUntil = 0f;
                            }

                            UpdateCutsceneNaturalHover(anchor, mainCam, dt, out Vector3 relVel, out Camera activeCutsceneCam);

                            // 与正常局内一致的限时表情自动回归（绝不每帧强行覆写）
                            if (_expressionExpiresAt > 0f &&
                                Time.unscaledTime >= _expressionExpiresAt &&
                                _visualManager != null &&
                                !string.Equals(_visualManager.CurrentExpression, "neutral", StringComparison.OrdinalIgnoreCase))
                            {
                                _expressionExpiresAt = 0f;
                                _visualManager.SetExpression("neutral");
                            }

                            if (_visualAnchor != null)
                            {
                                CutsceneCompanionDirector.EnsureVisibleToCutsceneCamera(_visualAnchor, activeCutsceneCam, _log);
                            }
                            _visualManager?.Tick(dt, relVel, activeCutsceneCam);
                            TickFlatOverlayAndBubble(
                                activeCutsceneCam,
                                relVel,
                                ghostMode: false,
                                isAttachedMode: false,
                                isCutscene: true,
                                skipFallbackOcclusion: false,
                                dt: dt);
                        }
                        else
                        {
                            _flatDepthPass?.ClearPending();
                            _screenOverlay?.Hide();
                            _bubbleUI?.HideImmediately();
                        }
                        return;
                    }
                }

                if (_isInCutsceneFollow)
                {
                    _isInCutsceneFollow = false;
                    _cutsceneLastScoutRef = null;
                    _cutsceneSmoothVel = Vector3.zero;
                    if (_visualAnchor != null) _visualAnchor.localScale = Vector3.one;
                    _hasSnappedToPlayer = false;
                }

                // 驱动双叙事兜底机制（攀爬绝境抓手 + 真性死亡牺牲复活/篝火重聚）
                _rescueDirector?.Tick(local, mainCam, bridgeOnline, dt);

                if (MergedWithPlayer)
                {
                    // 已牺牲与玩家融为一体：彻底隐藏伴侣游戏内实体、背包与按键交互；仪式进行期间允许告别气泡正常打完淡出
                    HideNativeThrowBar();
                    _inventory?.CloseBagMenu();
                    _inventory?.TickHugAbilityShare(local, false, dt);
                    _hugScreenVfx.Tick(0f, 0f, dt);
                    _visualManager?.SetGhostMode(false);
                    SetVisible(false);
                    _interactionState = CompanionInteractionState.Merged;
                    if (_rescueDirector != null && _rescueDirector.IsSacrificeSequenceRunning)
                    {
                        _bubbleUI?.Tick(mainCam);
                    }
                    else
                    {
                        _bubbleUI?.HideImmediately();
                    }
                    return;
                }

                // 当使用 2D 真身抓手立绘 PNG 时临时隐藏默认小鱼本体，避免两层叠加；否则保持可见
                bool shouldShowBody = _rescueDirector == null || !_rescueDirector.ShouldHideCompanionBody;
                SetVisible(shouldShowBody);

                if (_rescueDirector != null && _rescueDirector.IsSacrificeSequenceRunning)
                {
                    _visualManager?.SetGhostMode(false);
                    _visualManager?.Tick(dt, Vector3.zero, mainCam);
                    TickFlatOverlayAndBubble(
                        mainCam,
                        Vector3.zero,
                        ghostMode: false,
                        isAttachedMode: false,
                        isCutscene: false,
                        skipFallbackOcclusion: true,
                        dt: dt);
                    return;
                }

                // 定期同步默认伴侣颜色（跟随玩家角色肤色模式在机场换肤色时自动刷新）
                if (Time.unscaledTime >= _nextColorPollTime)
                {
                    _nextColorPollTime = Time.unscaledTime + 0.55f;
                    RefreshBaseColor(force: false);
                }

                // 灵魂相随：玩家死亡化作 PlayerGhost 观战（或开启调试幽灵预览）时，小鱼切换为半透明微光小幽灵
                bool realDeadGhost = local.data.dead;
                bool ghostVisualActive = realDeadGhost || _debugGhostPreview;
                _visualManager?.SetGhostMode(ghostVisualActive);

                if (realDeadGhost)
                {
                    DeactivateStunPhysicsBody();
                    _isFirstPersonAttached = false;
                    _attachedMainCam = null;
                    HideNativeThrowBar();
                    _inventory?.CloseBagMenu();
                    _inventory?.TickHugAbilityShare(local, false, dt);
                    _hugScreenVfx.Tick(0f, 0f, dt);
                    _interactionState = CompanionInteractionState.Hovering;

                    UpdateDeadGhostFollowing(local, mainCam, dt);
                    Vector3 gVel = (transform.position - _lastPosition) / dt;
                    _lastPosition = transform.position;
                    _visualManager?.Tick(dt, gVel * 0.45f, mainCam);
                    TickFlatOverlayAndBubble(
                        mainCam,
                        gVel * 0.45f,
                        ghostMode: true,
                        isAttachedMode: false,
                        isCutscene: false,
                        skipFallbackOcclusion: false,
                        dt: dt);
                    return;
                }

                // 驱动损友双向受击脉冲、异常状态恢复、实时使坏备忘监听与离线打闹反击
                _prankController?.Tick(dt);
                _prankController?.TickPrankWatch(local, bridgeOnline);
                _prankController?.TickOfflineMischief(local, bridgeOnline, dt);

                // 驱动日常「拉一把」攀爬协助与蛛网/捕蝇草脱困（在线模式默认不作为）
                _helpingHand?.Tick(local, mainCam, bridgeOnline, dt);

                // 处理专属按键（默认 C）：贴附屏幕角 / 解除 / 长按蓄力丢出 / 面向长按开背包
                ProcessDedicatedActionKey(local, mainCam);

                // 离线模式智能辅助（零浪费自动喂食 / 医疗 / 攀爬体力 / 自动拔刺 / 自动开关提灯）
                _inventory?.TickOfflineAutoAid(local, bridgeOnline, _config.EnableOfflineAutoAid.Value, _config.EnableOfflineBubbles.Value);

                // 离线模式：玩家非真死晕倒且含可消退寒/热/昏睡时，伴侣自动主动贴贴协助苏醒（在线模式选择权完全交给桌宠！）
                if (!local.data.passedOut && !local.data.fullyPassedOut)
                {
                    _offlineCollapseHugAttempted = false;
                }
                else if (!bridgeOnline &&
                         _config.EnableOfflineAutoAid.Value &&
                         !local.inAirport &&
                         !local.data.dead &&
                         !_offlineCollapseHugAttempted &&
                         _interactionState == CompanionInteractionState.Hovering)
                {
                    if (CanHugRelieveCollapsedPlayer(local, out string relievable))
                    {
                        _offlineCollapseHugAttempted = true;
                        if (TryStartHug(byAi: false, forCollapseRescue: true, out _) && _config.EnableOfflineBubbles.Value)
                        {
                            _bubbleUI?.ShowMessage(
                                Loc.F("别睡过去呀，我贴着你把{0}缓一缓！", "Hang on! Hugging you to ease the {0}!", relievable),
                                4.5f,
                                "worried");
                        }
                    }
                }

                // 统一「C 键贴贴」能力与原版 CarryWeight 负重对称共享（阳伞滑翔/防晒、古老雕像无敌护盾、全部护符、提灯保暖）
                bool isHuggingNow = _interactionState == CompanionInteractionState.Attached;
                _inventory?.TickHugAbilityShare(local, isHuggingNow, dt);

                // 按 C 抱住伴侣时的 1.25x 提灯聚暖与小鱼本体恒温机制
                TickThermalComfort(local, dt);

                // 克隆版《PEAK》原版 ScreenVFX 轻度边晕（暖金 / 清凉白雾，零文字且与玩家自带真道具零冲突）
                TickHugScreenVfx(local, isHuggingNow, dt);

                _isFirstPersonAttached = false;
                _attachedMainCam = null;

                if (_interactionState == CompanionInteractionState.StunnedPhysics)
                {
                    // 受击眩晕真实物理引擎接管期间：跟随 Unity Rigidbody 沿动量飞出/碰撞/翻滚，不主动飞回，直到计时结束或按互动键召回
                    UpdateStunnedPhysicsState(local, dt);
                }
                else if (_inventory != null && _inventory.IsParasolEmergencyHover)
                {
                    Vector3 overhead = local.Head + Vector3.up * 0.92f;
                    transform.position = Vector3.Lerp(transform.position, overhead, 1f - Mathf.Exp(-14f * dt));
                    Vector3 flatFwd = local.data.lookDirection_Flat.sqrMagnitude > 0.001f
                        ? local.data.lookDirection_Flat.normalized
                        : Vector3.forward;
                    transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.LookRotation(flatFwd, Vector3.up), Mathf.Clamp01(dt * 8f));
                    _visualAnchor.localPosition = new Vector3(0f, Mathf.Sin(_bobTime * 3.5f) * 0.03f, 0f);
                    _visualAnchor.localRotation = Quaternion.identity;
                }
                else if (_prankController != null && _prankController.IsExecutingPrank)
                {
                    // 伴侣正在飞去捡真实地面道具并瞄准目标丢出
                    Vector3 dest = _prankController.PrankFlyTargetPos;
                    MoveDistanceProportional(dest, dt, 2.2f, 2.0f, 11.5f);
                    if (_prankController.HasPrankLookTarget)
                    {
                        Vector3 look = _prankController.PrankLookTargetPos - transform.position;
                        look.y *= 0.35f;
                        if (look.sqrMagnitude > 0.001f)
                        {
                            transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.LookRotation(look.normalized, Vector3.up), Mathf.Clamp01(dt * 10f));
                        }
                    }
                    _visualAnchor.localPosition = new Vector3(0f, Mathf.Sin(_bobTime * 8.5f) * 0.035f, 0f);
                    _visualAnchor.localRotation = Quaternion.identity;
                }
                else
                {
                    switch (_interactionState)
                    {
                        case CompanionInteractionState.Attached:
                            UpdateAttachedState(local, mainCam, dt);
                            break;
                        case CompanionInteractionState.Thrown:
                            UpdateThrownState(local, dt);
                            break;
                        case CompanionInteractionState.Returning:
                            UpdateReturningState(local, mainCam, dt);
                            break;
                        case CompanionInteractionState.PingInspecting:
                            UpdatePingInspectingState(local, dt);
                            break;
                        case CompanionInteractionState.Guiding:
                            UpdateGuidingState(local, dt);
                            break;
                        case CompanionInteractionState.HelpingHand:
                            UpdateHelpingHandState(local, dt);
                            break;
                        case CompanionInteractionState.GripRescue:
                            // 位置与发力抖动由 CompanionRescueDirector 精确驱动
                            break;
                        default:
                            UpdateHoveringState(local, mainCam, dt);
                            break;
                    }
                }

                // 叠加被雪球/仙人球/毒蝎/重物砸中时的弹飞位移与发抖/歪飞表现（StunnedPhysics 期间位置和翻滚已由真实物理接管，避免双重叠加）
                if (_prankController != null &&
                    _interactionState != CompanionInteractionState.Attached &&
                    _interactionState != CompanionInteractionState.GripRescue &&
                    _interactionState != CompanionInteractionState.StunnedPhysics)
                {
                    _prankController.EvaluateVisualModifiers(out Vector3 knockWorld, out Vector3 ailmentJitter, out float hitRoll, out _);
                    if (knockWorld.sqrMagnitude > 0.00001f || ailmentJitter.sqrMagnitude > 0.00001f)
                    {
                        Vector3 localKnock = transform.InverseTransformVector(knockWorld);
                        _visualAnchor.localPosition += localKnock + ailmentJitter;
                    }
                    if (Mathf.Abs(hitRoll) > 0.1f)
                    {
                        _visualAnchor.localRotation = _visualAnchor.localRotation * Quaternion.Euler(0f, 0f, hitRoll);
                    }
                }

                if (_interactionState != CompanionInteractionState.Guiding && _guideBeaconVfx != null && _guideBeaconVfx.IsActive)
                {
                    _guideBeaconVfx.Hide();
                }

                Vector3 velocity = (transform.position - _lastPosition) / dt;
                _lastPosition = transform.position;
                // 贴屏态视为伴侣稳稳贴在玩家身旁，屏蔽玩家奔跑速度以免模型歪斜/加速抖鳍
                Vector3 visualVelocity = _interactionState == CompanionInteractionState.Attached ? Vector3.zero : velocity;

                // 表情自动衰减回归 neutral，彻底杜绝某表情卡死很久不切回
                if (_expressionExpiresAt > 0f &&
                    Time.unscaledTime >= _expressionExpiresAt &&
                    _interactionState != CompanionInteractionState.GripRescue &&
                    _visualManager != null &&
                    !string.Equals(_visualManager.CurrentExpression, "neutral", StringComparison.OrdinalIgnoreCase))
                {
                    _expressionExpiresAt = 0f;
                    _visualManager.SetExpression("neutral");
                }

                // 对齐《PEAK》玩家渲染层、原生风格化着色器与真实阴影（第一人称贴屏时关闭投射阴影防止挡眼）
                _visualManager?.SyncPeakWorldRendering(local, allowCastShadows: !_isFirstPersonAttached);
                _visualManager?.Tick(dt, visualVelocity, mainCam);

                // 伴侣阳伞位姿在 LateUpdate 与相机同步钩子中更新，彻底消除 50Hz FixedUpdate 错帧抖动
                _inventory?.SyncLiveParasolPose(local, mainCam, _isFirstPersonAttached, _preferredSide);

                TickFlatOverlayAndBubble(
                    mainCam,
                    visualVelocity,
                    ghostMode: ghostVisualActive,
                    isAttachedMode: _interactionState == CompanionInteractionState.Attached,
                    isCutscene: false,
                    skipFallbackOcclusion: _interactionState == CompanionInteractionState.GripRescue ||
                                           (_inventory != null && _inventory.IsParasolEmergencyHover),
                    dt: dt);
            }
            catch (Exception ex)
            {
                if (_config.VerboseLogging.Value)
                {
                    _log?.LogWarning($"[CompanionController] LateUpdate 异常（已捕获保护主循环）: {ex.Message}");
                }
            }
        }

        private void ProcessDedicatedActionKey(Character local, Camera mainCam)
        {
            if (CompanionSettingsUI.IsAnyPanelOpen || local.data.dead || local.data.passedOut || local.data.fullyPassedOut)
            {
                _actionKeyDown = false;
                HideNativeThrowBar();
                return;
            }

            KeyCode key = InputKeyHelper.ParseKey(_config.CompanionActionKey.Value, KeyCode.C);
            HotkeyBinding panelHotkey = InputKeyHelper.ParseHotkey(
                _config.PanelToggleHotkey.Value,
                new HotkeyBinding { Alt = true, Key = KeyCode.C });

            // 若当前正按住面板快捷键的修饰键（例如按住 Alt 准备按 Alt+C 开面板），绝不误触单键 C 的贴脸交互！
            if (InputKeyHelper.IsHotkeyModifierSuppressingPlainKey(key, panelHotkey))
            {
                return;
            }

            // 若伴侣背包轮盘/弹窗正打开，把按键释放与关闭逻辑交给背包轮盘接管
            if (_inventory != null && _inventory.IsBagMenuOpen)
            {
                _actionKeyDown = false;
                _actionKeyConsumedByHold = false;
                return;
            }

            if (InputKeyHelper.GetKeyDown(key))
            {
                _actionKeyDown = true;
                _actionKeyPressTime = Time.unscaledTime;
                _actionKeyConsumedByHold = false;
                _isChargingThrow = false;
                _throwCharge = 0f;
            }

            if (_actionKeyDown && InputKeyHelper.GetKey(key))
            {
                float heldSec = Time.unscaledTime - _actionKeyPressTime;

                if (_interactionState == CompanionInteractionState.Attached)
                {
                    // 已附着在屏幕一角：长按超过阈值 -> 蓄力丢出
                    float throwThreshold = Mathf.Clamp(_config.ThrowHoldThresholdSec.Value, 0.15f, 0.8f);
                    if (heldSec >= throwThreshold)
                    {
                        _actionKeyConsumedByHold = true;
                        _isChargingThrow = true;
                        float chargeDuration = 0.95f;
                        try
                        {
                            if (local.refs != null && local.refs.items != null)
                                chargeDuration = Mathf.Clamp(local.refs.items.throwChargeTime, 0.4f, 2.2f);
                        }
                        catch { }

                        _throwCharge = Mathf.Clamp01((heldSec - throwThreshold) / chargeDuration);
                        ShowNativeThrowBar(_throwCharge);
                    }
                }
                else if (_interactionState != CompanionInteractionState.Thrown &&
                         _interactionState != CompanionInteractionState.GripRescue &&
                         _interactionState != CompanionInteractionState.StunnedPhysics &&
                         !_actionKeyConsumedByHold)
                {
                    // 未附着且准星确实瞄向伴侣轮廓附近：长按超过阈值 -> 打开仿原生《PEAK》伴侣 1 格背包轮盘
                    float bagThreshold = Mathf.Clamp(_config.BagHoldThresholdSec.Value, 0.22f, 1.0f);
                    if (heldSec >= bagThreshold && IsPlayerAimingCompanionForBag(mainCam, 4.2f))
                    {
                        _actionKeyConsumedByHold = true;
                        HandleBagLongPress(local, key);
                    }
                }
            }

            if (_actionKeyDown && (InputKeyHelper.GetKeyUp(key) || !InputKeyHelper.GetKey(key)))
            {
                _actionKeyDown = false;

                if (_interactionState == CompanionInteractionState.StunnedPhysics)
                {
                    // 伴侣处于受击物理眩晕期间：玩家按下专属互动键（默认 C）立即主动把她召回身边！
                    RecallFromStun(local);
                }
                else if (_interactionState == CompanionInteractionState.Attached)
                {
                    if (_isChargingThrow)
                    {
                        LaunchThrow(local, mainCam, _throwCharge);
                    }
                    else if (!_actionKeyConsumedByHold)
                    {
                        // 短按专属键：温柔解除贴脸附着，不丢弃，回到左/右侧待命
                        DetachToFloating(local);
                    }
                }
                else if (!_actionKeyConsumedByHold && _interactionState != CompanionInteractionState.GripRescue)
                {
                    // 未附着时短按专属键：伴侣立刻贴附到屏幕一角（别人看就像贴在脸上）
                    AttachToScreenCorner(local, mainCam);
                }

                _actionKeyConsumedByHold = false;
                _isChargingThrow = false;
                _throwCharge = 0f;
                HideNativeThrowBar();
            }
        }

        private void HandleBagLongPress(Character local, KeyCode holdKey)
        {
            if (_inventory == null) return;

            // 与原版背包一致：面向伴侣长按交互键呼出原生风格 1 格背包轮盘（支持按住滑选松手 / 点击）
            _inventory.OpenBagMenu(holdKey);
        }

        private void AttachToScreenCorner(Character local, Camera mainCam, bool emitProactive = true)
        {
            _helpingHand?.AbortForHigherPriority("玩家按交互键贴贴召回");
            StopGuidingBeacon();
            HideNativeThrowBar();
            UpdatePreferredSideFromPosition(local, mainCam, force: true);
            _interactionState = CompanionInteractionState.Attached;
            _attachedByAi = false;
            _attachedForCollapseRescue = false;
            _moveMode = "follow";
            _moveModeUntil = 0f;
            _isChargingThrow = false;
            _throwCharge = 0f;
            _attachStartTime = Time.unscaledTime;
            _hasCheekYaw = false;
            _hasCachedCheekPose = false;
            // 玩家把伴侣抱在身边贴贴时顺便安抚/暖和过来，立即结束残余的沾霜发抖或砸晕抖动
            _prankController?.ClearAilment();

            if (mainCam != null)
            {
                Vector3 localStart = mainCam.transform.InverseTransformPoint(transform.position);
                if (localStart.magnitude > 1.6f) localStart = localStart.normalized * 1.6f;
                if (localStart.z < 0.36f) localStart.z = 0.45f;
                _attachStartLocalPos = localStart;
            }
            else
            {
                _attachStartLocalPos = GetFirstPersonCornerLocalPos();
            }

            SetExpressionTimed("happy", 3.5f, playVfx: true);
            TriggerEmote("hop", 0.32f, 0.20f);
            _log?.LogInfo($"[CompanionController] 伴侣已贴附到屏幕{(_preferredSide < 0 ? "左下" : "右下")}角（短按解除，长按蓄力丢出）。");

            // 抱住伴侣取暖/降温/提神时发一条轻量的互动边沿，给桌宠一个自然开口契机（受全局冷静期节流）
            if (emitProactive && local != null && !local.inAirport && local.refs != null && local.refs.afflictions != null)
            {
                try
                {
                    float cold = local.refs.afflictions.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Cold);
                    float hot = local.refs.afflictions.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Hot);
                    float drowsy = local.refs.afflictions.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Drowsy);
                    if (cold >= 0.22f)
                    {
                        EmitProactiveEvent("companion_interacted", "normal",
                            $"玩家在寒冷中把{Loc.Name}抱进了怀里取暖（当前寒冷 {cold:P0}）");
                    }
                    else if (hot >= 0.22f)
                    {
                        EmitProactiveEvent("companion_interacted", "normal",
                            $"玩家在炎热中抱住{Loc.Name}乘凉（当前灼热 {hot:P0}）");
                    }
                    else if (drowsy >= 0.22f)
                    {
                        EmitProactiveEvent("companion_interacted", "normal",
                            $"玩家犯困时把{Loc.Name}抱在怀里提神（当前昏睡 {drowsy:P0}）");
                    }
                }
                catch { }
            }
        }

        private void DetachToFloating(Character local)
        {
            HideNativeThrowBar();
            _isFirstPersonAttached = false;
            _attachedMainCam = null;
            _attachedByAi = false;
            _attachedForCollapseRescue = false;
            _hasCheekYaw = false;
            _hasCachedCheekPose = false;
            _interactionState = CompanionInteractionState.Hovering;
            _isChargingThrow = false;
            _throwCharge = 0f;
            _currentMoveSpeed = 0f;
            _isGazeLocked = false;
            _gazeInDuration = 0f;
            _gazeOutDuration = 0f;
            if (local != null)
            {
                Camera cam = ScoutCamera.ResolveMainCamera();
                _anchorYaw = GetPlayerFlatYaw(local, cam);
                _anchorYawVel = 0f;

                // 平面伴侣从屏幕一侧贴贴解除时，将 3D 起点柔和放到对应镜头前侧方（与侧边停靠尺寸几乎等大），
                // 使松开贴贴时直接从屏幕侧边丝滑飘回 3D 悬浮态，不闪烁不瞬移
                if (_visualManager != null && _visualManager.UsesScreenSideAttach && cam != null)
                {
                    float sideSign = _preferredSide < 0 ? -1f : 1f;
                    Vector3 startPos = cam.transform.TransformPoint(new Vector3(sideSign * 0.62f, -0.04f, 1.15f));
                    startPos = ClampAgainstTerrain(local.Head, startPos, isFlatVisual: true);
                    transform.position = startPos;
                    _lastPosition = startPos;
                }
            }
            SetExpressionTimed("neutral", 0f, playVfx: false);
            _log?.LogInfo($"[CompanionController] 伴侣已温柔解除附着，返回玩家{(_preferredSide < 0 ? "左" : "右")}侧待命。");
        }

        private void UpdateCutsceneNaturalHover(
            CutsceneScoutAnchor anchor,
            Camera fallbackCam,
            float dt,
            out Vector3 relativeVelocity,
            out Camera activeCam)
        {
            activeCam = anchor.CutsceneCam ?? fallbackCam;

            if (_moveMode != "follow" && _moveModeUntil > 0f && Time.unscaledTime >= _moveModeUntil)
            {
                _moveMode = "follow";
                _moveModeUntil = 0f;
            }

            // 1) 判断是否发生真正的镜头/替身切换（跳变 > 3.5m 或换了不同替身）：仅在切镜瞬间无拖影对齐，其余全程平滑惯性伴飞
            bool isShotCut =
                _cutsceneLastScoutRef == null ||
                !ReferenceEquals(_cutsceneLastScoutRef, anchor.ActiveRef) ||
                Vector3.Distance(anchor.BodyCenter, _cutsceneLastRawAnchor) > 3.5f;

            Vector3 frameCarry = Vector3.zero;
            if (!isShotCut)
            {
                frameCarry = anchor.BodyCenter - _cutsceneLastRawAnchor;
                // 参考系随行：无论角色奔跑、攀登还是直升机起飞加速，小鱼自然共乘同一参考系永不掉队
                transform.position += frameCarry;
            }
            _cutsceneLastScoutRef = anchor.ActiveRef;
            _cutsceneLastRawAnchor = anchor.BodyCenter;

            // 2) 按正常局内 FollowOffset 在真实 3D 世界空间（Vector3.up）计算身侧目标位，绝不锁头顶也不随相机歪斜
            Vector3 baseOff = _config != null ? _config.FollowOffset : new Vector3(0.85f, 0.25f, 0.35f);
            float tightScale = anchor.IsCabinSeat ? 0.68f : 0.88f;
            float sideMag = Mathf.Clamp(Mathf.Abs(baseOff.x) * tightScale, 0.50f, 1.05f);
            float upOff = anchor.IsCabinSeat
                ? Mathf.Clamp(baseOff.y * 0.65f, 0.12f, 0.30f)
                : Mathf.Clamp(baseOff.y + 0.08f, 0.18f, 0.48f);
            float fwdOff = anchor.IsCabinSeat
                ? Mathf.Clamp(baseOff.z * 0.65f, 0.14f, 0.34f)
                : Mathf.Clamp(baseOff.z * 0.80f, 0.15f, 0.45f);

            bool isFlatVisual = _visualManager != null && _visualManager.UsesScreenSideAttach;
            float probeRadius = isFlatVisual ? 0.28f : 0.21f;

            Vector3 desiredTarget;
            Vector3 lookDir;
            switch (_moveMode)
            {
                case "ahead":
                {
                    float aheadDist = Mathf.Clamp(_moveModeOffset * (anchor.IsCabinSeat ? 0.45f : 0.72f), 0.75f, 2.2f);
                    desiredTarget = anchor.BodyCenter
                        + anchor.WorldForward * aheadDist
                        + anchor.WorldRight * (0.28f * _cutsceneSideSign)
                        + Vector3.up * (upOff + 0.14f);
                    desiredTarget = ClampCutsceneTargetObstacles(anchor, desiredTarget, activeCam, probeRadius, out _);
                    lookDir = anchor.BodyCenter + Vector3.up * 0.25f - desiredTarget;
                    lookDir.y *= 0.25f;
                    break;
                }
                case "high":
                {
                    float highDist = Mathf.Clamp(_moveModeOffset * 0.45f, 0.70f, 1.8f);
                    desiredTarget = anchor.BodyCenter
                        + Vector3.up * (upOff + highDist)
                        + anchor.WorldRight * (sideMag * 0.65f * _cutsceneSideSign)
                        + anchor.WorldForward * 0.30f;
                    desiredTarget = ClampCutsceneTargetObstacles(anchor, desiredTarget, activeCam, probeRadius, out _);
                    lookDir = anchor.WorldForward;
                    break;
                }
                case "orbit":
                {
                    _orbitAngle += dt * 1.65f;
                    float r = anchor.IsCabinSeat ? 0.68f : Mathf.Clamp(_moveModeOffset * 0.48f, 0.85f, 1.75f);
                    Vector3 orb = (anchor.WorldRight * Mathf.Cos(_orbitAngle) + anchor.WorldForward * Mathf.Sin(_orbitAngle)) * r;
                    desiredTarget = anchor.BodyCenter + orb + Vector3.up * (upOff + 0.15f);
                    desiredTarget = ClampCutsceneTargetObstacles(anchor, desiredTarget, activeCam, probeRadius, out _);
                    lookDir = anchor.BodyCenter + Vector3.up * 0.20f - desiredTarget;
                    lookDir.y = 0f;
                    break;
                }
                default:
                {
                    // 默认自然身侧悬停：对比首选侧与另一侧的真实 3D 障碍物净空，若一侧贴墙/撞舱壁则自动自然换到空旷一侧（带冷却防抖）
                    Vector3 primaryRaw = anchor.BodyCenter
                        + anchor.WorldRight * (sideMag * _cutsceneSideSign)
                        + anchor.WorldForward * fwdOff
                        + Vector3.up * upOff;
                    Vector3 primarySafe = ClampCutsceneTargetObstacles(anchor, primaryRaw, activeCam, probeRadius, out float primaryClearRatio);

                    if (primaryClearRatio < 0.62f && Time.unscaledTime >= _cutsceneSideFlipLockUntil)
                    {
                        Vector3 altRaw = anchor.BodyCenter
                            + anchor.WorldRight * (-sideMag * _cutsceneSideSign)
                            + anchor.WorldForward * fwdOff
                            + Vector3.up * upOff;
                        Vector3 altSafe = ClampCutsceneTargetObstacles(anchor, altRaw, activeCam, probeRadius, out float altClearRatio);
                        if (altClearRatio > primaryClearRatio + 0.22f)
                        {
                            _cutsceneSideSign = -_cutsceneSideSign;
                            _cutsceneSideFlipLockUntil = Time.unscaledTime + 1.6f;
                            desiredTarget = altSafe;
                        }
                        else
                        {
                            desiredTarget = primarySafe;
                        }
                    }
                    else
                    {
                        desiredTarget = primarySafe;
                    }

                    // 正常局内同款自然朝向：以角色朝向为主，说话或入镜时柔和侧头微朝镜头/主角
                    lookDir = anchor.WorldForward;
                    if (activeCam != null && anchor.ScoutVisibleInCam)
                    {
                        Vector3 toCam = Vector3.ProjectOnPlane(activeCam.transform.position - desiredTarget, Vector3.up);
                        if (toCam.sqrMagnitude > 0.001f)
                        {
                            float blend = (_bubbleUI != null && _bubbleUI.IsShowing) ? 0.60f : 0.28f;
                            lookDir = Vector3.Slerp(anchor.WorldForward, toCam.normalized, blend);
                        }
                    }
                    break;
                }
            }

            if (lookDir.sqrMagnitude < 0.001f) lookDir = anchor.WorldForward;
            Quaternion targetRot = Quaternion.LookRotation(lookDir.normalized, Vector3.up);

            Vector3 prevCarriedPos = transform.position;
            if (isShotCut)
            {
                transform.position = desiredTarget;
                transform.rotation = targetRot;
                _cutsceneSmoothVel = Vector3.zero;
                prevCarriedPos = desiredTarget;
            }
            else
            {
                transform.position = Vector3.SmoothDamp(
                    transform.position,
                    desiredTarget,
                    ref _cutsceneSmoothVel,
                    0.22f,
                    12.0f,
                    dt);
                transform.rotation = Quaternion.Slerp(
                    transform.rotation,
                    targetRot,
                    1f - Mathf.Exp(-5.5f * dt));
            }

            // 3) 叠加正常局内同款自然漂浮呼吸 + 自由动作（spin/hop/wiggle/nod/cheer），保持原本自然大小
            float bobFreq = _config != null ? _config.BobFrequency.Value : 2.1f;
            float bobAmp = _config != null ? _config.BobAmplitude.Value : 0.055f;
            float bobY = Mathf.Sin(_bobTime * bobFreq) * bobAmp;
            EvaluateEmote(out Vector3 emotePos, out Quaternion emoteRot);
            _visualAnchor.localPosition = new Vector3(0f, bobY, 0f) + emotePos;
            _visualAnchor.localRotation = emoteRot;
            _visualAnchor.localScale = Vector3.one;

            relativeVelocity = (transform.position - prevCarriedPos) / Mathf.Max(0.0001f, dt);
            _lastPosition = transform.position;
        }

        private Vector3 ClampCutsceneTargetObstacles(
            CutsceneScoutAnchor anchor,
            Vector3 desired,
            Camera cam,
            float probeRadius,
            out float clearRatio)
        {
            clearRatio = 1f;
            Vector3 result = desired;
            Vector3 origin = anchor.BodyCenter + Vector3.up * 0.14f;
            int solidMask = ~(1 << 2); // 全部实体物理层（含地形、直升机机身/舱顶/座椅），排除 Ignore Raycast
            Transform scoutRoot = anchor.ActiveRef != null ? anchor.ActiveRef.transform : null;

            try
            {
                Vector3 delta = desired - origin;
                float dist = delta.magnitude;
                if (dist >= 0.20f)
                {
                    Vector3 dir = delta / dist;
                    RaycastHit[] hits = Physics.SphereCastAll(origin, probeRadius, dir, dist, solidMask, QueryTriggerInteraction.Ignore);
                    float nearest = float.PositiveInfinity;
                    Vector3 nearestNormal = Vector3.zero;
                    for (int i = 0; i < hits.Length; i++)
                    {
                        Collider col = hits[i].collider;
                        if (col == null) continue;
                        if (col.transform.IsChildOf(transform)) continue;
                        if (scoutRoot != null && col.transform.IsChildOf(scoutRoot)) continue;
                        if (hits[i].distance < nearest)
                        {
                            nearest = hits[i].distance;
                            nearestNormal = hits[i].normal;
                        }
                    }

                    if (!float.IsPositiveInfinity(nearest))
                    {
                        float safeDist = Mathf.Max(0.36f, nearest - 0.10f);
                        clearRatio = Mathf.Clamp01(safeDist / dist);
                        result = origin + dir * safeDist;
                        if (nearestNormal.sqrMagnitude > 0.01f)
                        {
                            result += nearestNormal.normalized * 0.06f;
                        }
                    }
                }

                // 舱顶/屋顶防顶穿与地面/座椅防陷入
                if (Physics.Raycast(result, Vector3.up, out RaycastHit ceilHit, 0.36f, solidMask, QueryTriggerInteraction.Ignore))
                {
                    if (ceilHit.collider != null &&
                        !ceilHit.collider.transform.IsChildOf(transform) &&
                        (scoutRoot == null || !ceilHit.collider.transform.IsChildOf(scoutRoot)))
                    {
                        float maxY = ceilHit.point.y - 0.24f;
                        if (result.y > maxY) result.y = maxY;
                    }
                }

                if (Physics.Raycast(result + Vector3.up * 0.18f, Vector3.down, out RaycastHit floorHit, 0.44f, solidMask, QueryTriggerInteraction.Ignore))
                {
                    if (floorHit.collider != null &&
                        !floorHit.collider.transform.IsChildOf(transform) &&
                        (scoutRoot == null || !floorHit.collider.transform.IsChildOf(scoutRoot)))
                    {
                        float minY = floorHit.point.y + 0.24f;
                        if (result.y < minY) result.y = minY;
                    }
                }
            }
            catch { }

            // 过场镜头防穿帮：既不贴近相机近裁剪面穿模，也不挡在相机与主角脸部正中连线上
            if (cam != null)
            {
                Vector3 camPos = cam.transform.position;
                Vector3 toResult = result - camPos;
                float camDist = toResult.magnitude;
                if (camDist < 0.85f && camDist > 0.01f)
                {
                    Vector3 pushDir = Vector3.ProjectOnPlane(cam.transform.right * _cutsceneSideSign + cam.transform.forward * 0.45f, Vector3.up);
                    if (pushDir.sqrMagnitude < 0.001f) pushDir = toResult;
                    result += pushDir.normalized * (0.85f - camDist);
                }

                if (anchor.ScoutVisibleInCam)
                {
                    Vector3 facePos = anchor.BodyCenter + Vector3.up * 0.36f;
                    Vector3 camToFace = facePos - camPos;
                    float faceDist = camToFace.magnitude;
                    if (faceDist > 0.8f)
                    {
                        Vector3 rayDir = camToFace / faceDist;
                        float along = Vector3.Dot(result - camPos, rayDir);
                        if (along > 0.25f && along < faceDist - 0.15f)
                        {
                            Vector3 closestOnRay = camPos + rayDir * along;
                            Vector3 perp = result - closestOnRay;
                            float perpDist = perp.magnitude;
                            if (perpDist < 0.38f)
                            {
                                Vector3 slideDir = perpDist > 0.01f
                                    ? Vector3.ProjectOnPlane(perp, Vector3.up)
                                    : Vector3.ProjectOnPlane(cam.transform.right * _cutsceneSideSign, Vector3.up);
                                if (slideDir.sqrMagnitude < 0.001f) slideDir = anchor.WorldRight * _cutsceneSideSign;
                                result += slideDir.normalized * (0.40f - perpDist);
                            }
                        }
                    }
                }
            }

            return result;
        }

        private void UpdateHoveringState(Character local, Camera mainCam, float dt)
        {
            if (_moveMode != "follow" && _moveModeUntil > 0f && Time.unscaledTime >= _moveModeUntil)
            {
                _moveMode = "follow";
                _moveModeUntil = 0f;
            }

            Vector3 flatVel = local.data.avarageVelocity;
            flatVel.y = 0f;
            bool isPlayerMoving = flatVel.magnitude > 0.45f || local.data.isClimbingAnything;
            Vector3 headPos = UpdateFilteredHeadPosition(local, isPlayerMoving, dt);
            float playerYaw = GetPlayerFlatYaw(local, mainCam);

            if (!_hasSnappedToPlayer)
            {
                _anchorYaw = playerYaw;
                _anchorYawVel = 0f;
            }

            // 动态判定左右侧（有防抖滞回，不会左右横跳）
            UpdatePreferredSideFromPosition(local, mainCam, force: false);

            bool playerLookingAtMe = UpdateGazeLockState(mainCam, dt);
            bool anchorPausedByGaze = !isPlayerMoving && (playerLookingAtMe || Time.unscaledTime < _gazeAnchorFreezeUntil);

            float yawDiff = Mathf.Abs(Mathf.DeltaAngle(_anchorYaw, playerYaw));
            float deadzone = Mathf.Clamp(_config.LazyYawDeadzoneDeg.Value, 15f, 130f);
            float yawSmooth = Mathf.Clamp(_config.LazyYawSmoothSec.Value, 0.5f, 6.0f);
            float maxDegPerSec = Mathf.Clamp(_config.LazyYawMaxDegPerSec.Value, 15f, 160f);

            if (anchorPausedByGaze)
            {
                _anchorYawVel = Mathf.Lerp(_anchorYawVel, 0f, 1f - Mathf.Exp(-6f * dt));
            }
            else if (isPlayerMoving)
            {
                _anchorYaw = Mathf.SmoothDampAngle(_anchorYaw, playerYaw, ref _anchorYawVel, yawSmooth * 0.85f, maxDegPerSec * 1.4f, dt);
            }
            else if (yawDiff > deadzone || _moveMode != "follow")
            {
                _anchorYaw = Mathf.SmoothDampAngle(_anchorYaw, playerYaw, ref _anchorYawVel, yawSmooth, maxDegPerSec, dt);
            }
            else
            {
                _anchorYaw = Mathf.SmoothDampAngle(_anchorYaw, playerYaw, ref _anchorYawVel, yawSmooth * 4.0f, 9f, dt);
            }

            Vector3 targetPos = ComputeHoverTargetPosition(local, headPos, dt, out Vector3 desiredLookDir, playerLookingAtMe);

            if (!_hasSnappedToPlayer || Vector3.Distance(transform.position, targetPos) > 24f)
            {
                transform.position = targetPos;
                _currentMoveSpeed = 0f;
                _lastPosition = targetPos;
                _hasSnappedToPlayer = true;
            }
            else
            {
                float speedMul = _prankController != null ? _prankController.SpeedMultiplier : 1f;
                MoveDistanceProportional(
                    targetPos,
                    dt,
                    Mathf.Clamp(_config.LazyPosBaseSpeed.Value, 0.15f, 3.0f) * speedMul,
                    Mathf.Clamp(_config.LazyPosDistanceFactor.Value, 0.2f, 2.5f) * speedMul,
                    Mathf.Clamp(_config.LazyPosMaxSpeed.Value, 4.0f, 30.0f) * speedMul);
            }

            float bobY = Mathf.Sin(_bobTime * _config.BobFrequency.Value) * _config.BobAmplitude.Value;
            EvaluateEmote(out Vector3 emotePos, out Quaternion emoteRot);

            _visualAnchor.localPosition = new Vector3(0f, bobY, 0f) + emotePos;
            _visualAnchor.localRotation = emoteRot;

            if (desiredLookDir.sqrMagnitude > 0.001f)
            {
                Quaternion targetRot = Quaternion.LookRotation(desiredLookDir.normalized, Vector3.up);
                transform.rotation = Quaternion.Slerp(transform.rotation, targetRot, 1f - Mathf.Exp(-4.2f * dt));
            }
        }

        private void UpdateDeadGhostFollowing(Character local, Camera mainCam, float dt)
        {
            Vector3 targetPos;
            Vector3 desiredLookDir;

            PlayerGhost ghost = null;
            try { ghost = local != null ? local.Ghost : null; } catch { }

            if (ghost != null && ghost.gameObject != null && ghost.gameObject.activeInHierarchy)
            {
                Transform gtf = ghost.transform;
                Vector3 right = gtf.right;
                right.y = 0f;
                if (right.sqrMagnitude < 0.001f) right = Vector3.right;
                right.Normalize();

                float sideSign = _preferredSide < 0 ? -1f : 1f;
                targetPos = gtf.position + right * (0.58f * sideSign) + Vector3.up * 0.22f;

                Vector3 lookFwd = gtf.forward;
                lookFwd.y = 0f;
                if (lookFwd.sqrMagnitude < 0.001f && mainCam != null) lookFwd = mainCam.transform.forward;
                desiredLookDir = lookFwd.sqrMagnitude > 0.001f ? lookFwd.normalized : Vector3.forward;
            }
            else if (mainCam != null)
            {
                Transform ctf = mainCam.transform;
                float sideSign = _preferredSide < 0 ? -1f : 1f;
                targetPos = ctf.position + ctf.forward * 1.40f + ctf.right * (0.56f * sideSign) + Vector3.up * 0.12f;
                desiredLookDir = (ctf.position - targetPos);
                desiredLookDir.y = 0f;
                if (desiredLookDir.sqrMagnitude < 0.001f) desiredLookDir = -ctf.forward;
            }
            else
            {
                targetPos = transform.position;
                desiredLookDir = transform.forward;
            }

            if (Vector3.Distance(transform.position, targetPos) > 16f)
            {
                transform.position = targetPos;
            }
            else
            {
                transform.position = Vector3.Lerp(transform.position, targetPos, 1f - Mathf.Exp(-5.5f * dt));
            }

            if (desiredLookDir.sqrMagnitude > 0.001f)
            {
                Quaternion targetRot = Quaternion.LookRotation(desiredLookDir.normalized, Vector3.up);
                transform.rotation = Quaternion.Slerp(transform.rotation, targetRot, 1f - Mathf.Exp(-4.5f * dt));
            }

            float dreamyBobY = Mathf.Sin(_bobTime * 1.45f) * 0.065f;
            float dreamySwayX = Mathf.Cos(_bobTime * 0.95f) * 0.035f;
            _visualAnchor.localPosition = new Vector3(dreamySwayX, dreamyBobY, 0f);
            _visualAnchor.localRotation = Quaternion.Euler(0f, 0f, Mathf.Sin(_bobTime * 1.1f) * 4.5f);
        }

        private void UpdateAttachedState(Character local, Camera mainCam, float dt)
        {
            // 阵亡时自动解除附着（允许在非真死晕倒态由伴侣主动贴贴救助，玩家苏醒后自动轻放回悬浮）
            if (local.data.dead)
            {
                DetachToFloating(local);
                return;
            }

            if (ReleaseCollapseHugIfPlayerAwake(local))
            {
                return;
            }
            bool isCollapsed = local.data.passedOut || local.data.fullyPassedOut;

            if (isCollapsed)
            {
                // 玩家晕倒态贴贴救助：以 3D 世界坐标温柔贴靠在倒地玩家的脸颊侧方并面向玩家，不锁第一人称角避免遮挡布娃娃视角
                _isFirstPersonAttached = false;
                _attachedMainCam = null;
                Vector3 headPos = local.Head;
                Vector3 sideAxis = mainCam != null
                    ? Vector3.ProjectOnPlane(mainCam.transform.right, Vector3.up)
                    : Vector3.right;
                if (sideAxis.sqrMagnitude < 0.001f) sideAxis = Vector3.right;
                sideAxis.Normalize();
                float sideSign = _preferredSide < 0 ? -1f : 1f;
                Vector3 nuzzlePos = headPos + sideAxis * (sideSign * 0.34f) + Vector3.up * 0.16f;
                transform.position = Vector3.Lerp(transform.position, nuzzlePos, 1f - Mathf.Exp(-10f * dt));
                Vector3 lookDir = headPos - transform.position;
                lookDir.y *= 0.35f;
                if (lookDir.sqrMagnitude > 0.001f)
                {
                    transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.LookRotation(lookDir.normalized, Vector3.up), 1f - Mathf.Exp(-8f * dt));
                }
                float nuzzleBob = Mathf.Sin(_bobTime * 2.1f) * 0.014f;
                _visualAnchor.localPosition = new Vector3(0f, nuzzleBob, 0f);
                _visualAnchor.localRotation = Quaternion.identity;
                return;
            }

            // 始终维护一套平滑、防穿模的「脸颊外侧」位姿供联机队友与第三人称使用
            UpdateCheekSidePose(local, mainCam, dt);

            bool isFirstPerson = mainCam != null && Vector3.Distance(mainCam.transform.position, local.Head) < 0.78f;
            bool useFlatSideDock = _visualManager != null && _visualManager.UsesScreenSideAttach;

            if (useFlatSideDock)
            {
                // 平面伴侣（Live2D / 2D 纸片人）专属贴贴特化：
                // 画面由 CompanionScreenOverlay 固定停靠在屏幕左/右一侧，绝不随镜头转动；
                // 3D 锚点温和保持在玩家脸颊外侧供联机同步、取暖舒缓与提灯光源使用。
                _isFirstPersonAttached = false;
                _attachedMainCam = null;
                transform.position = Vector3.Lerp(transform.position, _cachedCheekWorldPos, 1f - Mathf.Exp(-14f * dt));
                transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.Euler(0f, _cachedCheekYaw, 0f), 1f - Mathf.Exp(-12f * dt));
            }
            else if (isFirstPerson)
            {
                // 第一人称刚性粘在屏幕左下/右下角（内置小鱼与 3D .glb 保持原版默认逻辑）：
                // 在 MainCameraMovement.LateUpdate 后、引擎蒙皮前统一锁位，脸与身体 0 错帧、0 抖动
                _isFirstPersonAttached = true;
                _attachedMainCam = mainCam;
                ApplyFirstPersonAttachTransform(mainCam);
            }
            else
            {
                // 第三人称视角：稳稳贴在玩家脸颊外侧（与联机队友所见完全一致，留足帽子/装扮防穿模距离）
                _isFirstPersonAttached = false;
                _attachedMainCam = null;
                transform.position = Vector3.Lerp(transform.position, _cachedCheekWorldPos, 1f - Mathf.Exp(-14f * dt));
                transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.Euler(0f, _cachedCheekYaw, 0f), 1f - Mathf.Exp(-12f * dt));
            }

            Vector3 jitter = Vector3.zero;
            if (_isChargingThrow && _throwCharge > 0.02f)
            {
                float mag = _throwCharge * 0.018f;
                jitter = new Vector3(Mathf.Sin(_bobTime * 46f) * mag, Mathf.Cos(_bobTime * 52f) * mag, 0f);
            }
            float holdBob = Mathf.Sin(_bobTime * 1.85f) * 0.0055f;
            EvaluateEmote(out Vector3 emotePos, out Quaternion emoteRot);
            _visualAnchor.localPosition = new Vector3(0f, holdBob, 0f) + jitter + emotePos;
            _visualAnchor.localRotation = emoteRot;

            _anchorYaw = GetPlayerFlatYaw(local, mainCam);
            _anchorYawVel = 0f;
        }

        /// <summary>
        /// 由 MainCameraMovement.LateUpdate 的 Harmony Postfix 立即触发：
        /// 仍在 Unity LateUpdate 阶段内（严格早于 SkinnedMeshRenderer 蒙皮与 URP 渲染提交），
        /// 保证脸部 SkinnedMeshRenderer 与身体/帽子/鱼鳍 MeshRenderer 100% 共享同一帧最终相机矩阵，彻底消除错位撕裂。
        /// </summary>
        internal static void SyncFirstPersonAttachmentAfterCamera()
        {
            CompanionController inst = _activeInstance;
            if (inst == null || !inst.IsVisible) return;
            Camera cam = inst._attachedMainCam != null ? inst._attachedMainCam : ScoutCamera.ResolveMainCamera();
            if (cam == null) return;

            bool isAttached = inst._interactionState == CompanionInteractionState.Attached;
            if (inst._isFirstPersonAttached && isAttached)
            {
                inst.ApplyFirstPersonAttachTransform(cam);
            }

            // 同步把展开中的阳伞锁到同一帧最终相机位置，彻底消除第一人称贴贴时的画面抖动（3D/2D/Live2D 通用）
            if (inst._inventory != null && inst._inventory.IsParasolGliding)
            {
                Character local = StateSampler.TryGetLocalCharacter();
                inst._inventory.SyncLiveParasolPose(
                    local,
                    cam,
                    isFirstPersonAttached: inst._isFirstPersonAttached || isAttached,
                    preferredSide: inst._preferredSide);
            }
        }

        private Vector3 GetFirstPersonCornerLocalPos()
        {
            float sideSign = _preferredSide < 0 ? -1f : 1f;
            float scale = _config != null ? Mathf.Clamp(_config.CompanionScale.Value, 0.2f, 0.9f) : 0.34f;
            float scaleExtra = Mathf.Max(0f, (scale - 0.36f) * 0.52f);
            float pullBack = _isChargingThrow ? _throwCharge * 0.12f : 0f;
            float liftCharge = _isChargingThrow ? _throwCharge * 0.07f : 0f;
            return new Vector3(
                sideSign * (0.31f + scaleExtra * 0.45f),
                -(0.21f + scaleExtra * 0.25f - liftCharge),
                0.58f + scaleExtra - pullBack);
        }

        private void ApplyFirstPersonAttachTransform(Camera cam)
        {
            if (cam == null) return;
            Transform ct = cam.transform;
            float sideSign = _preferredSide < 0 ? -1f : 1f;
            Vector3 targetLocalPos = GetFirstPersonCornerLocalPos();

            float blendT = Mathf.Clamp01((Time.unscaledTime - _attachStartTime) / 0.15f);
            float eased = blendT * blendT * (3f - 2f * blendT);
            Vector3 localPos = eased >= 0.999f
                ? targetLocalPos
                : Vector3.Lerp(_attachStartLocalPos, targetLocalPos, eased);

            // 全程在相机局部空间刚性计算朝向：低头/仰望悬崖或奔跑颠簸时零翻转、零滞后
            Vector3 localLook = new Vector3(-sideSign * 0.34f, 0.05f, -0.94f).normalized;
            Quaternion localRot = Quaternion.LookRotation(localLook, Vector3.up);

            transform.position = ct.TransformPoint(localPos);
            transform.rotation = ct.rotation * localRot;
        }

        private Vector2 ComputeAttachedBubbleNormalizedPos(Camera cam)
        {
            float sideSign = _preferredSide < 0 ? -1f : 1f;
            if (cam == null)
                return new Vector2(sideSign < 0 ? 0.24f : 0.76f, 0.40f);

            Vector3 cornerLocal = GetFirstPersonCornerLocalPos();
            float scale = _config != null ? Mathf.Clamp(_config.CompanionScale.Value, 0.2f, 0.9f) : 0.34f;
            float headTopOffset = Mathf.Clamp(scale * 0.52f, 0.14f, 0.28f) + 0.03f;
            float lx = cornerLocal.x;
            float ly = cornerLocal.y + headTopOffset;
            float lz = Mathf.Max(0.32f, cornerLocal.z);

            float halfTanY = Mathf.Tan(Mathf.Clamp(cam.fieldOfView, 35f, 120f) * 0.5f * Mathf.Deg2Rad);
            float halfTanX = halfTanY * Mathf.Max(0.5f, cam.aspect);
            float vx = 0.5f + 0.5f * (lx / (lz * halfTanX));
            float vy = 0.5f + 0.5f * (ly / (lz * halfTanY));
            return new Vector2(Mathf.Clamp(vx, 0.14f, 0.86f), Mathf.Clamp(vy, 0.24f, 0.68f));
        }

        private void UpdateCheekSidePose(Character local, Camera mainCam, float dt)
        {
            Vector3 flatVel = local.data.avarageVelocity;
            flatVel.y = 0f;
            bool isPlayerMoving = flatVel.magnitude > 0.45f || local.data.isClimbingAnything;
            Vector3 smoothHead = UpdateFilteredHeadPosition(local, isPlayerMoving, dt);

            float rawYaw = GetPlayerFlatYaw(local, mainCam);
            if (!_hasCheekYaw)
            {
                _cheekYawSmooth = rawYaw;
                _cheekYawVel = 0f;
                _hasCheekYaw = true;
            }
            else
            {
                _cheekYawSmooth = Mathf.SmoothDampAngle(_cheekYawSmooth, rawYaw, ref _cheekYawVel, 0.14f, 360f, dt);
            }

            Quaternion yawRot = Quaternion.Euler(0f, _cheekYawSmooth, 0f);
            Vector3 flatFwd = yawRot * Vector3.forward;
            Vector3 flatRight = yawRot * Vector3.right;

            float sideSign = _preferredSide < 0 ? -1f : 1f;
            float scale = _config != null ? Mathf.Clamp(_config.CompanionScale.Value, 0.2f, 0.9f) : 0.34f;
            float scaleClearance = Mathf.Max(0f, (scale - 0.34f) * 0.55f);
            float pullBack = _isChargingThrow ? _throwCharge * 0.12f : 0f;
            float liftCharge = _isChargingThrow ? _throwCharge * 0.08f : 0f;

            // 脸颊外侧约 0.44m、微靠前 0.24m、与脸颊齐平（+0.02m）：
            // 中心距头部 >= 0.50m，看起来像乖乖贴着玩家脸蛋，同时避开各类头饰/帽子/头盔/面具不穿模。
            _cachedCheekWorldPos = smoothHead
                + flatRight * (sideSign * (0.44f + scaleClearance))
                + flatFwd * (0.24f + scaleClearance * 0.35f - pullBack)
                + Vector3.up * (0.02f + liftCharge);

            // 轻微朝向玩家脸颊偏转 16°，旁人视角下呈现亲昵的贴贴感
            _cachedCheekYaw = _cheekYawSmooth - sideSign * 16f;
            _hasCachedCheekPose = true;
        }

        public Vector3 GetNetworkBroadcastPose(out Quaternion worldRotation, out bool isStunnedPhysics)
        {
            isStunnedPhysics = _interactionState == CompanionInteractionState.StunnedPhysics;
            if (_interactionState == CompanionInteractionState.Attached && _hasCachedCheekPose)
            {
                worldRotation = Quaternion.Euler(0f, _cachedCheekYaw, 0f);
                return _cachedCheekWorldPos;
            }
            worldRotation = transform.rotation;
            return transform.position;
        }

        public void GetNetworkLightSyncState(out bool lightLit, out ushort lightItemId)
        {
            if (_masterDisabled || MergedWithPlayer || !IsVisible || _inventory == null || !_inventory.IsLightCurrentlyLit)
            {
                lightLit = false;
                lightItemId = 0;
                return;
            }
            lightLit = true;
            lightItemId = _inventory.ActiveLightItemId;
        }

        /// <summary>
        /// 抱住小鱼（C 键贴附态）温控舒缓机制：
        /// - 默认空手抱小鱼：微弱降低寒冷（-0.0022/s，低于夜晚寒潮 +0.0050/s 的一半，只延长生存不免死）与灼热（-0.0032/s）；
        /// - 若小鱼包内点亮提灯/仙子提灯或携带阳伞/暖宝宝/降温道具，则获得适度增强（提灯类消耗真实燃料，绝不超模）；
        /// - 未抱住但点亮提灯悬浮在玩家 2.6m 内时，仅提供更弱的近身余温（-0.0028~0.0034/s），鼓励寒冷时按 C 抱紧小鱼！
        /// </summary>
        private void TickThermalComfort(Character local, float dt)
        {
            // 允许在非真死晕倒态（passedOut / fullyPassedOut）贴贴协助消退寒冷/炎热/昏睡，仅在阵亡或机场停用
            if (local == null || local.data == null || local.inAirport ||
                local.data.dead ||
                local.refs == null || local.refs.afflictions == null || _inventory == null)
            {
                _thermalComfortActive = false;
                _thermalComfortMode = "none";
                _thermalAccumDt = 0f;
                return;
            }

            bool isHugging = _interactionState == CompanionInteractionState.Attached;
            if (!isHugging)
            {
                _thermalComfortActive = false;
                _thermalComfortMode = "none";
            }

            _thermalAccumDt += dt;
            if (_thermalAccumDt < 0.25f)
            {
                return;
            }

            float stepDt = _thermalAccumDt;
            _thermalAccumDt = 0f;

            _thermalComfortActive = false;
            _thermalComfortMode = "none";

            CharacterAfflictions aff = local.refs.afflictions;
            HugAssistRules hugRules = _inventory.CurrentHugAssistRules;

            // 1) 点亮中的提灯 / 仙子提灯 / 火把 / 蜡烛：
            //    未贴贴时仅提供环境照明与驱雾并按原版 1.0x 消耗燃料，不直接给玩家上个人状态 Buff；
            //    按 C 贴贴时同步共享原版 StatusFieldBase（含 additionalStatuses）全部疗效并按当前档位倍率（1.00x / 1.12x / 1.25x）放大，
            //    燃耗始终保持严格 1.0x，负重按当前档位（100% / 88% / 75%）共担！
            var lanternEffects = _inventory.CollectActiveLanternEffects(out _, out bool isFaerieLantern);
            if (lanternEffects.Count > 0 || _inventory.IsLightCurrentlyLit)
            {
                bool relievedAny = false;
                bool relievedCold = false;
                bool relievedHot = false;

                if (isHugging && lanternEffects.Count > 0)
                {
                    float lanternMul = hugRules.LanternEffectMultiplier;
                    for (int i = 0; i < lanternEffects.Count; i++)
                    {
                        LanternStatusEffect eff = lanternEffects[i];
                        try
                        {
                            float cur = Mathf.Max(0f, aff.GetCurrentStatus(eff.StatusType));
                            if (cur > 0.001f && eff.ReducePerSec > 0f)
                            {
                                float boostedRate = eff.ReducePerSec * lanternMul;
                                float delta = Mathf.Min(cur, boostedRate * stepDt);
                                aff.SubtractStatus(eff.StatusType, delta, false, true);
                                relievedAny = true;
                                if (eff.StatusType == CharacterAfflictions.STATUSTYPE.Cold) relievedCold = true;
                                if (eff.StatusType == CharacterAfflictions.STATUSTYPE.Hot) relievedHot = true;
                            }
                        }
                        catch { }
                    }
                }

                // 严格按原版 Lantern.UpdateFuel() / Candle.UpdateFuel() 以 1.0x 实时流逝消耗燃料
                _inventory.ConsumeLanternFuel(stepDt);

                if (relievedAny)
                {
                    _thermalComfortActive = true;
                    string src = isFaerieLantern ? "faerie_lantern" : "lantern";
                    _thermalComfortMode = $"{src}:hug_{hugRules.TierId}";
                    if (Time.unscaledTime >= _nextThermalVfxTime)
                    {
                        _nextThermalVfxTime = Time.unscaledTime + 1.05f;
                        _expressionVfx?.PlayThermalPulse(warming: relievedCold || !relievedHot, enhanced: true);
                    }
                }
                else if (isHugging && CompanionInventory.IsGroundedRegenBoostingNow && Time.unscaledTime >= _nextRegenVfxTime)
                {
                    _nextRegenVfxTime = Time.unscaledTime + 1.20f;
                    _expressionVfx?.PlayHugRegenPulse();
                }
                return;
            }

            // 2) 小鱼本体恒温与解困抱抱（vanilla=0%，balanced=寒0.36%/热0.55%/睡0.35%[雾内0.18%]，casual=寒1.2%/热1.5%/睡0.75%[雾内0.35%]，0 燃料消耗）
            CompanionThermalCarryBonus bonus = _inventory.EvaluateThermalCarryBonus();
            float curCold = 0f;
            float curHot = 0f;
            float curDrowsy = 0f;
            bool inActiveDrowsyHazard = false;
            try
            {
                curCold = Mathf.Max(0f, aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Cold));
                curHot = Mathf.Max(0f, aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Hot));
                curDrowsy = Mathf.Max(0f, aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Drowsy));
                inActiveDrowsyHazard = (Time.time - aff.LastAddedStatus(CharacterAfflictions.STATUSTYPE.Drowsy)) < 1.2f;
            }
            catch { return; }

            bool didCold = false;
            bool didHot = false;
            bool didDrowsy = false;

            if (isHugging)
            {
                if (curCold > 0.001f && bonus.HeldColdReliefPerSec > 0f)
                {
                    float delta = Mathf.Min(curCold, bonus.HeldColdReliefPerSec * stepDt);
                    aff.SubtractStatus(CharacterAfflictions.STATUSTYPE.Cold, delta, false, true);
                    didCold = true;
                }

                if (curHot > 0.001f && bonus.HeldHotReliefPerSec > 0f)
                {
                    float delta = Mathf.Min(curHot, bonus.HeldHotReliefPerSec * stepDt);
                    aff.SubtractStatus(CharacterAfflictions.STATUSTYPE.Hot, delta, false, true);
                    didHot = true;
                }

                float drowsyRate = inActiveDrowsyHazard ? bonus.HeldDrowsyInMistReliefPerSec : bonus.HeldDrowsyReliefPerSec;
                if (curDrowsy > 0.001f && drowsyRate > 0f)
                {
                    float delta = Mathf.Min(curDrowsy, drowsyRate * stepDt);
                    aff.SubtractStatus(CharacterAfflictions.STATUSTYPE.Drowsy, delta, false, true);
                    didDrowsy = true;
                }

                if (didCold || didHot || didDrowsy)
                {
                    _thermalComfortActive = true;
                    string suffix = didCold ? ":warm" : (didHot ? ":cool" : ":wake");
                    _thermalComfortMode = bonus.SourceLabel + suffix;

                    if (Time.unscaledTime >= _nextThermalVfxTime)
                    {
                        _nextThermalVfxTime = Time.unscaledTime + (bonus.IsEnhanced ? 1.05f : 1.30f);
                        if (didCold || didHot)
                        {
                            _expressionVfx?.PlayThermalPulse(warming: didCold || !didHot, enhanced: bonus.IsEnhanced);
                        }
                        else
                        {
                            _expressionVfx?.PlayHugRegenPulse();
                        }
                    }
                }
                else if (CompanionInventory.IsLocalSharingOpenParasol && Time.unscaledTime >= _nextThermalVfxTime)
                {
                    // 阳伞贴贴遮阳防晒中，即使当前灼烧为 0 也定期飘起柔和清凉微粒提醒防晒生效
                    _nextThermalVfxTime = Time.unscaledTime + 1.45f;
                    _expressionVfx?.PlayThermalPulse(warming: false, enhanced: false);
                }
                else if (CompanionInventory.IsGroundedRegenBoostingNow && Time.unscaledTime >= _nextRegenVfxTime)
                {
                    _nextRegenVfxTime = Time.unscaledTime + 1.20f;
                    _expressionVfx?.PlayHugRegenPulse();
                }
            }
        }

        private void TickHugScreenVfx(Character local, bool isHugging, float dt)
        {
            float warmTarget = 0f;
            float coolTarget = 0f;

            if (isHugging && local != null && local.data != null && !local.inAirport &&
                !local.data.dead &&
                local.refs != null && local.refs.afflictions != null)
            {
                float curCold = 0f;
                float curHot = 0f;
                float curDrowsy = 0f;
                try
                {
                    curCold = Mathf.Max(0f, local.refs.afflictions.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Cold));
                    curHot = Mathf.Max(0f, local.refs.afflictions.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Hot));
                    curDrowsy = Mathf.Max(0f, local.refs.afflictions.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Drowsy));
                }
                catch { }

                HugAssistRules hugRules = _inventory != null ? _inventory.CurrentHugAssistRules : CompanionBalancePolicy.ResolveHugAssist(_config);
                bool litLight = _inventory != null && _inventory.IsLightCurrentlyLit;
                bool parasolShade = CompanionInventory.IsLocalSharingOpenParasol;
                bool regenBoosting = CompanionInventory.IsGroundedRegenBoostingNow;

                if (litLight)
                {
                    // 提灯 / 仙子提灯贴贴聚暖：生效疗愈时 0.62 柔暖金光，满状态贴贴待机时 0.34 柔和暖意
                    warmTarget = _thermalComfortActive ? 0.62f : 0.34f;
                }
                else if (hugRules.ColdReliefPerSec > 0.0001f && curCold > 0.005f)
                {
                    // 小鱼恒温驱寒（均衡/休闲档）：0.48 柔暖金光
                    warmTarget = 0.48f;
                }
                else if (regenBoosting && !(hugRules.HotReliefPerSec > 0.0001f && curHot > 0.005f) && !(hugRules.DrowsyReliefPerSec > 0.0001f && curDrowsy > 0.005f) && !parasolShade)
                {
                    // 站稳喘气回气加速中（均衡/休闲档）：0.28 柔和暖光提示
                    warmTarget = 0.28f;
                }

                if (parasolShade)
                {
                    // 阳伞贴贴滑翔/遮阳防晒：清晰清凉白雾边晕
                    coolTarget = curHot > 0.005f ? 0.64f : 0.56f;
                }
                else if (!litLight && hugRules.HotReliefPerSec > 0.0001f && curHot > 0.005f)
                {
                    // 小鱼恒温降温（均衡/休闲档）：0.48 清凉白雾
                    coolTarget = 0.48f;
                }
                else if (!litLight && hugRules.DrowsyReliefPerSec > 0.0001f && curDrowsy > 0.005f)
                {
                    // 小鱼解困提神（均衡/休闲档）：0.38 清爽提神白雾边晕
                    coolTarget = 0.38f;
                }
            }

            _hugScreenVfx.Tick(warmTarget, coolTarget, dt);
        }

        private void LaunchThrow(Character local, Camera mainCam, float charge)
        {
            HideNativeThrowBar();
            _isChargingThrow = false;
            _throwCharge = 0f;

            Vector3 aimDir = mainCam != null
                ? mainCam.transform.forward.normalized
                : (local.data.lookDirection.sqrMagnitude > 0.001f ? local.data.lookDirection.normalized : Vector3.forward);

            float minSpd = Mathf.Clamp(_config.MinThrowSpeed.Value, 3.0f, 16f);
            float maxSpd = Mathf.Clamp(_config.MaxThrowSpeed.Value, minSpd + 1f, 35f);
            float speed = Mathf.Lerp(minSpd, maxSpd, charge);
            float loft = Mathf.Lerp(1.8f, 4.2f, charge);

            // 平面伴侣侧边贴贴时 3D 锚点停在脸颊侧，丢出瞬间将起点对齐镜头前侧方，保证从停靠侧自然向前飞出
            if (_visualManager != null && _visualManager.UsesScreenSideAttach && mainCam != null)
            {
                float sideSign = _preferredSide < 0 ? -1f : 1f;
                transform.position = mainCam.transform.TransformPoint(new Vector3(sideSign * 0.34f, -0.12f, 0.74f));
                _lastPosition = transform.position;
            }

            _throwVelocity = aimDir * speed + Vector3.up * loft + local.data.avarageVelocity * 0.35f;
            _throwStartTime = Time.unscaledTime;
            _throwHasBounced = false;
            _throwSpinAngle = 0f;
            _thrownStandeeRot = ComputeInitialStandeeRotation(mainCam, transform.position, transform.rotation);
            Vector3 tumbleAxis = Vector3.Cross(Vector3.up, aimDir);
            _thrownTumbleAxis = tumbleAxis.sqrMagnitude > 0.01f ? tumbleAxis.normalized : Vector3.right;
            _interactionState = CompanionInteractionState.Thrown;

            SetExpressionTimed(charge >= 0.45f ? "surprised" : "excited", 4.5f, playVfx: true);
            _log?.LogInfo($"[CompanionController] 伴侣已蓄力丢出（蓄力={charge:P0}，速度={speed:F1} m/s）。");
            if (charge >= 0.45f && local != null && !local.inAirport)
            {
                EmitProactiveEvent("companion_interacted", "normal",
                    $"玩家蓄力把{Loc.Name}远远抛了出去（蓄力 {charge:P0}，初速 {speed:F1} m/s）");
            }
        }

        private void EmitProactiveEvent(string edgeType, string severity, string summary)
        {
            if (Time.unscaledTime < _nextProactiveInteractAt) return;
            _nextProactiveInteractAt = Time.unscaledTime + 45f;
            OnProactiveEvent?.Invoke(edgeType, severity, summary);
        }

        private void UpdateThrownState(Character local, float dt)
        {
            float elapsed = Time.unscaledTime - _throwStartTime;
            float returnDelay = Mathf.Clamp(_config.ThrowReturnDelaySec.Value, 0.8f, 6.0f);

            _throwVelocity += Vector3.down * 14.5f * dt;
            _throwVelocity *= Mathf.Clamp01(1f - 0.16f * dt);

            Vector3 step = _throwVelocity * dt;
            float stepDist = step.magnitude;
            if (stepDist > 0.0005f)
            {
                int terrainMask = GetTerrainMask();
                if (Physics.SphereCast(transform.position, 0.22f, step / stepDist, out RaycastHit hit, stepDist, terrainMask, QueryTriggerInteraction.Ignore))
                {
                    transform.position = hit.point + hit.normal * 0.24f;
                    _throwVelocity = Vector3.Reflect(_throwVelocity, hit.normal) * 0.42f;
                    if (_throwVelocity.magnitude < 1.2f)
                        _throwVelocity *= 0.35f;
                    _throwHasBounced = true;
                }
                else
                {
                    transform.position += step;
                }
            }

            float spinDeg = dt * (_throwHasBounced ? 185f : 420f);
            _throwSpinAngle += spinDeg;
            _thrownStandeeRot = Quaternion.AngleAxis(spinDeg, _thrownTumbleAxis) * _thrownStandeeRot;
            _visualAnchor.localPosition = Vector3.zero;
            _visualAnchor.localRotation = Quaternion.Euler(_throwSpinAngle * 0.45f, _throwSpinAngle, 0f);

            float distToPlayer = Vector3.Distance(transform.position, local.Head);
            bool settled = _throwHasBounced && elapsed >= Mathf.Min(returnDelay, 1.15f) && _throwVelocity.magnitude < 1.6f;
            if (elapsed >= returnDelay || settled || distToPlayer > 32f || elapsed >= 3.8f)
            {
                _interactionState = CompanionInteractionState.Returning;
                _returnStartTime = Time.unscaledTime;
                _currentMoveSpeed = Mathf.Min(3.0f, _throwVelocity.magnitude * 0.25f);
                UpdatePreferredSideFromPosition(local, ScoutCamera.ResolveMainCamera(), force: true);
                SetExpressionTimed("happy", 3.5f, playVfx: true);
            }
        }

        // ======================== 受击眩晕真实 Unity 物理引擎接管 & 手动召回 ========================

        private void EnsureStunPhysicsBody()
        {
            if (_stunBodyGo != null && _stunRb != null && _stunCollider != null) return;

            _stunBodyGo = new GameObject("PeakCompanion_StunPhysicsBody");
            UnityEngine.Object.DontDestroyOnLoad(_stunBodyGo);
            _stunBodyGo.layer = 0; // Default 层：可与地形、岩石、绳索、飞行道具与玩家物理引擎真实碰撞交互

            _stunPhysMat = new PhysicsMaterial("PeakCompanion_StunBounce")
            {
                bounciness = 0.46f,
                dynamicFriction = 0.38f,
                staticFriction = 0.50f,
                bounceCombine = PhysicsMaterialCombine.Maximum,
                frictionCombine = PhysicsMaterialCombine.Average
            };

            _stunCollider = _stunBodyGo.AddComponent<SphereCollider>();
            _stunCollider.isTrigger = false;
            _stunCollider.radius = Mathf.Clamp(_config != null ? _config.CompanionScale.Value * 0.58f : 0.22f, 0.17f, 0.38f);
            _stunCollider.sharedMaterial = _stunPhysMat;

            _stunRb = _stunBodyGo.AddComponent<Rigidbody>();
            _stunRb.mass = 0.45f;
            _stunRb.linearDamping = 0.18f;
            _stunRb.angularDamping = 0.35f;
            _stunRb.useGravity = true;
            _stunRb.isKinematic = false;
            _stunRb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            _stunRb.interpolation = RigidbodyInterpolation.Interpolate;

            var fwd = _stunBodyGo.AddComponent<StunCollisionForwarder>();
            fwd.Owner = this;

            _stunBodyGo.SetActive(false);
        }

        public void EnterStunnedPhysics(Vector3 launchVelocity, Vector3 angularVelocity, float durationSec, string ailmentKind)
        {
            if (MergedWithPlayer ||
                _interactionState == CompanionInteractionState.GripRescue ||
                _interactionState == CompanionInteractionState.Attached ||
                !IsVisible)
            {
                return;
            }

            StopGuidingBeacon();
            HideNativeThrowBar();
            _isChargingThrow = false;
            _throwCharge = 0f;
            _inventory?.CloseBagMenu();
            _moveMode = "follow";
            _moveModeUntil = 0f;

            EnsureStunPhysicsBody();
            _stunCollider.radius = Mathf.Clamp(_config != null ? _config.CompanionScale.Value * 0.58f : 0.22f, 0.17f, 0.38f);

            Camera activeCam = ScoutCamera.ResolveMainCamera();
            Quaternion initialRot = ComputeInitialStandeeRotation(activeCam, transform.position, transform.rotation);
            _stunBodyGo.transform.position = transform.position;
            _stunBodyGo.transform.rotation = initialRot;
            _stunBodyGo.SetActive(true);

            _stunRollSign = UnityEngine.Random.value < 0.5f ? -1f : 1f;
            Vector3 effectiveSpin = angularVelocity;
            if (effectiveSpin.sqrMagnitude < 6.0f)
            {
                Vector3 dir = launchVelocity.sqrMagnitude > 0.01f ? launchVelocity.normalized : Vector3.forward;
                Vector3 pitchAxis = Vector3.Cross(Vector3.up, dir);
                if (pitchAxis.sqrMagnitude < 0.01f) pitchAxis = Vector3.right;
                effectiveSpin = pitchAxis.normalized * 6.8f + Vector3.up * (_stunRollSign * 3.4f);
            }

            _stunRb.isKinematic = false;
            _stunRb.linearVelocity = launchVelocity;
            _stunRb.angularVelocity = effectiveSpin;

            _stunEndsAt = Time.unscaledTime + Mathf.Clamp(durationSec, 2.0f, 14.0f);
            _stunFlatRollDeg = 0f;
            _stunStandeeRot = initialRot;
            _stunRestGroundPoint = transform.position;
            _stunRestGroundNormal = Vector3.up;
            _stunIsLyingOnGround = false;
            _interactionState = CompanionInteractionState.StunnedPhysics;

            if (_visualAnchor != null)
            {
                _visualAnchor.localPosition = Vector3.zero;
                _visualAnchor.localRotation = Quaternion.identity;
            }

            _log?.LogInfo($"[CompanionController] 伴侣进入真实物理眩晕态（ailment={ailmentKind}, 初速={launchVelocity.magnitude:F1}m/s, 持续={durationSec:F1}s，期间不主动飞回，可按互动键召回）。");
            OnStunnedPhysicsTriggered?.Invoke(transform.position, launchVelocity, effectiveSpin, Mathf.Clamp(durationSec, 2.0f, 14.0f), ailmentKind ?? "bonked");
        }

        public void ApplyStunnedPhysicsImpulse(Vector3 impulseVelocity, Vector3 extraSpin, float extendDurationSec)
        {
            if (_interactionState != CompanionInteractionState.StunnedPhysics || _stunBodyGo == null || !_stunBodyGo.activeSelf || _stunRb == null)
            {
                EnterStunnedPhysics(impulseVelocity, extraSpin, extendDurationSec, "bonked");
                return;
            }

            _stunRb.AddForce(impulseVelocity, ForceMode.VelocityChange);
            _stunRb.angularVelocity += extraSpin;
            _stunEndsAt = Mathf.Max(_stunEndsAt, Time.unscaledTime + Mathf.Clamp(extendDurationSec, 1.5f, 12.0f));
            _stunRollSign = -_stunRollSign;
            OnStunnedPhysicsTriggered?.Invoke(transform.position, _stunRb.linearVelocity, _stunRb.angularVelocity, Mathf.Max(1.5f, _stunEndsAt - Time.unscaledTime), "bonked");
        }

        private static Quaternion ComputeInitialStandeeRotation(Camera cam, Vector3 worldPos, Quaternion fallback)
        {
            if (cam == null) return fallback;
            Vector3 toComp = worldPos - cam.transform.position;
            Vector3 flat = new Vector3(toComp.x, 0f, toComp.z);
            if (flat.sqrMagnitude > 0.001f)
            {
                return Quaternion.LookRotation(flat.normalized, Vector3.up);
            }
            if (toComp.sqrMagnitude > 0.001f)
            {
                return Quaternion.LookRotation(toComp.normalized, cam.transform.up);
            }
            return fallback;
        }

        private void RecallFromStun(Character local)
        {
            DeactivateStunPhysicsBody();
            _stunEndsAt = 0f;
            _stunFlatRollDeg = 0f;
            _stunIsLyingOnGround = false;
            _interactionState = CompanionInteractionState.Returning;
            _returnStartTime = Time.unscaledTime;
            _currentMoveSpeed = 3.2f;
            UpdatePreferredSideFromPosition(local, ScoutCamera.ResolveMainCamera(), force: true);

            SetExpressionTimed("happy", 3.5f, playVfx: true);
            TriggerEmote("hop", 0.55f, 0.55f);
            _sfxSynth?.PlayBubblePop();
            _log?.LogInfo($"[CompanionController] 玩家按互动键主动召回了眩晕倒地中的{Loc.Name}，正在飞回身边！");

            bool bridgeOnline = _isBridgeConnectedFn != null && _isBridgeConnectedFn();
            if (!bridgeOnline && _config != null && _config.EnableOfflineBubbles.Value)
            {
                ShowRescueBubble(Loc.T("呜呜头好晕…谢谢叫我，这就飞回来！", "Oof I'm dizzy... thanks for calling me back!"), "happy");
            }
        }

        private void HandleStunCollision(Collision collision)
        {
            if (_interactionState != CompanionInteractionState.StunnedPhysics || collision == null) return;
            float impactSpeed = collision.relativeVelocity.magnitude;
            if (impactSpeed < 2.2f || Time.unscaledTime < _nextStunBounceSfxAt) return;

            _nextStunBounceSfxAt = Time.unscaledTime + 0.22f;
            _prankController?.EmitHitBurst(new Color(0.95f, 0.90f, 0.72f, 1f), impactSpeed > 6f ? 14 : 8);
            _sfxSynth?.PlayBubblePop();
            if (impactSpeed > 4.5f)
            {
                _stunRollSign = -_stunRollSign;
            }
        }

        private void UpdateStunnedPhysicsState(Character local, float dt)
        {
            if (_stunBodyGo == null || !_stunBodyGo.activeSelf || _stunRb == null)
            {
                _interactionState = CompanionInteractionState.Returning;
                _returnStartTime = Time.unscaledTime;
                return;
            }

            // 完全由 Unity 真实物理刚体驱动位置与 3D 翻滚旋转（支持坡面滚动、岩壁弹射、玩家撞击与二次物品冲击）
            transform.position = _stunBodyGo.transform.position;
            transform.rotation = _stunBodyGo.transform.rotation;
            _visualAnchor.localPosition = Vector3.zero;
            _visualAnchor.localRotation = Quaternion.identity;

            // 为 Live2D / 2D 纸片人驱动真实 3D 空间物理翻滚与落地贴坡倒伏姿态（不再隔着老远还死盯玩家镜头！）
            float linSpeed = _stunRb.linearVelocity.magnitude;
            float angSpeed = _stunRb.angularVelocity.magnitude;
            if (linSpeed > 0.65f || angSpeed > 0.55f)
            {
                _stunStandeeRot = _stunBodyGo.transform.rotation;
                _stunIsLyingOnGround = false;
                float degPerSec = Mathf.Clamp(angSpeed * Mathf.Rad2Deg * 0.65f, 45f, 480f);
                _stunFlatRollDeg += _stunRollSign * degPerSec * dt;
            }
            else
            {
                // 滚停后顺势倒伏在当前地形坡面上（保持落地时的世界朝向，绝不自动转头盯镜头），微微发晕轻晃
                float restedTilt = _stunRollSign * 34f + Mathf.Sin(_bobTime * 4.2f) * 6.5f;
                float curNorm = Mathf.DeltaAngle(0f, _stunFlatRollDeg);
                _stunFlatRollDeg = Mathf.Lerp(curNorm, restedTilt, 1f - Mathf.Exp(-6.0f * dt));

                int terrainMask = GetTerrainMask();
                if (Physics.Raycast(transform.position + Vector3.up * 0.25f, Vector3.down, out RaycastHit groundHit, 0.95f, terrainMask, QueryTriggerInteraction.Ignore))
                {
                    _stunRestGroundPoint = groundHit.point;
                    _stunRestGroundNormal = groundHit.normal.sqrMagnitude > 0.01f ? groundHit.normal.normalized : Vector3.up;
                    _stunIsLyingOnGround = true;

                    Vector3 curHead = _stunStandeeRot * Vector3.up;
                    Vector3 headOnSlope = Vector3.ProjectOnPlane(curHead, _stunRestGroundNormal);
                    if (headOnSlope.sqrMagnitude < 0.01f)
                    {
                        headOnSlope = Vector3.ProjectOnPlane(_stunStandeeRot * Vector3.right, _stunRestGroundNormal);
                    }
                    if (headOnSlope.sqrMagnitude < 0.01f)
                    {
                        headOnSlope = Vector3.Cross(_stunRestGroundNormal, Vector3.right);
                        if (headOnSlope.sqrMagnitude < 0.01f) headOnSlope = Vector3.forward;
                    }
                    headOnSlope.Normalize();

                    // -Z 面朝天顺坡倒卧，头部略抬 11° 贴合自然坡面且防止与地形三角面共面 Z-fighting
                    Quaternion flatPose = Quaternion.LookRotation(-_stunRestGroundNormal, headOnSlope);
                    Quaternion proppedPose = flatPose * Quaternion.Euler(-11f, 0f, Mathf.Sin(_bobTime * 3.8f) * 3.2f);
                    _stunStandeeRot = Quaternion.Slerp(_stunStandeeRot, proppedPose, 1f - Mathf.Exp(-6.5f * dt));
                }
                else
                {
                    _stunStandeeRot = _stunBodyGo.transform.rotation;
                    _stunIsLyingOnGround = false;
                }
            }

            // 眩晕时间内绝不主动飞回；仅当眩晕时间自然结束，或掉进深渊超出 68m 兜底保护时才自动脱离物理态飞回
            float distToPlayer = local != null ? Vector3.Distance(transform.position, local.Head) : 0f;
            bool fellIntoAbyss = local != null && (distToPlayer > 68f || transform.position.y < local.Head.y - 45f);
            if (Time.unscaledTime >= _stunEndsAt || fellIntoAbyss)
            {
                DeactivateStunPhysicsBody();
                _stunFlatRollDeg = 0f;
                _stunIsLyingOnGround = false;
                _interactionState = CompanionInteractionState.Returning;
                _returnStartTime = Time.unscaledTime;
                _currentMoveSpeed = 2.0f;
                UpdatePreferredSideFromPosition(local, ScoutCamera.ResolveMainCamera(), force: true);
                SetExpressionTimed("worried", 2.8f, playVfx: false);
            }
        }

        private void DeactivateStunPhysicsBody()
        {
            if (_stunBodyGo == null) return;
            try
            {
                if (_stunRb != null && !_stunRb.isKinematic)
                {
                    _stunRb.linearVelocity = Vector3.zero;
                    _stunRb.angularVelocity = Vector3.zero;
                }
                if (_stunBodyGo.activeSelf)
                {
                    _stunBodyGo.SetActive(false);
                }
            }
            catch { }
        }

        private void UpdateReturningState(Character local, Camera mainCam, float dt)
        {
            Vector3 headPos = UpdateFilteredHeadPosition(local, true, dt);
            float playerYaw = GetPlayerFlatYaw(local, mainCam);
            _anchorYaw = Mathf.SmoothDampAngle(_anchorYaw, playerYaw, ref _anchorYawVel, 1.6f, 65f, dt);

            // 飞回时根据当前所在方位就近决定停在左侧还是右侧！
            UpdatePreferredSideFromPosition(local, mainCam, force: false);

            Vector3 targetPos = ComputeHoverTargetPosition(local, headPos, dt, out _, false);
            Vector3 toTarget = targetPos - transform.position;
            float dist = toTarget.magnitude;

            float arcLift = Mathf.Clamp01((dist - 2.2f) / 10f) * 1.45f;
            Vector3 aimPoint = targetPos + Vector3.up * arcLift;
            Vector3 steerPoint = local != null
                ? TerrainClearanceHelper.ComputeObstacleAvoidanceTarget(transform.position, aimPoint, local.Head, bodyRadius: 0.24f)
                : aimPoint;

            MoveDistanceProportional(
                steerPoint,
                dt,
                Mathf.Clamp(_config.ReturnBaseSpeed.Value, 0.25f, 3.0f),
                Mathf.Clamp(_config.ReturnDistanceFactor.Value, 0.15f, 1.5f),
                Mathf.Clamp(_config.ReturnMaxSpeed.Value, 3.5f, 25.0f));

            Vector3 flatFace = toTarget;
            flatFace.y *= 0.35f;
            if (flatFace.sqrMagnitude > 0.001f)
            {
                Quaternion faceRot = Quaternion.LookRotation(flatFace.normalized, Vector3.up);
                transform.rotation = Quaternion.Slerp(transform.rotation, faceRot, Mathf.Clamp01(dt * 4.5f));
            }

            float bobY = Mathf.Sin(_bobTime * 2.8f) * 0.05f;
            _visualAnchor.localPosition = new Vector3(0f, bobY, 0f);
            _visualAnchor.localRotation = Quaternion.Slerp(_visualAnchor.localRotation, Quaternion.identity, Mathf.Clamp01(dt * 5.0f));

            float returnElapsed = Time.unscaledTime - _returnStartTime;
            if (dist < 0.65f || returnElapsed > 16.0f)
            {
                _interactionState = CompanionInteractionState.Hovering;
                _currentMoveSpeed = 0f;
                SetExpressionTimed("happy", 3.2f, playVfx: true);
                TriggerEmote("hop", 0.65f, 0.8f);
            }
        }

        private static bool TryComputeClampedLookRotation(Vector3 rawDir, float maxPitchDeg, out Quaternion rot)
        {
            rot = Quaternion.identity;
            if (rawDir.sqrMagnitude < 0.0025f) return false;

            float horizSq = rawDir.x * rawDir.x + rawDir.z * rawDir.z;
            if (horizSq < 0.0025f) return false;

            float horiz = Mathf.Sqrt(horizSq);
            float maxY = horiz * Mathf.Tan(Mathf.Clamp(maxPitchDeg, 5f, 60f) * Mathf.Deg2Rad);
            Vector3 clamped = new Vector3(rawDir.x, Mathf.Clamp(rawDir.y, -maxY, maxY), rawDir.z);
            if (clamped.sqrMagnitude < 0.0001f) return false;

            rot = Quaternion.LookRotation(clamped.normalized, Vector3.up);
            return true;
        }

        private void UpdatePingInspectingState(Character local, float dt)
        {
            bool isBrief = _isBriefSpotVisit;
            Vector3 hoverPoint = isBrief ? _briefSpotHoverPoint : _pingHoverPoint;
            float distToTarget = Vector3.Distance(transform.position, hoverPoint);
            float distFromPlayer = Vector3.Distance(transform.position, local.Head);

            if (!_pingArrived)
            {
                float arcLift = Mathf.Clamp01((distToTarget - 2.0f) / 10f) * 1.35f;
                Vector3 aimPoint = hoverPoint + Vector3.up * arcLift;
                Vector3 steerPoint = local != null
                    ? TerrainClearanceHelper.ComputeObstacleAvoidanceTarget(transform.position, aimPoint, local.Head, bodyRadius: 0.24f)
                    : aimPoint;

                MoveDistanceProportional(
                    steerPoint,
                    dt,
                    Mathf.Clamp(_config.ReturnBaseSpeed.Value * 1.15f, 0.4f, 3.0f),
                    Mathf.Clamp(_config.ReturnDistanceFactor.Value * 1.35f, 0.25f, 2.0f),
                    Mathf.Clamp(_config.ReturnMaxSpeed.Value * 1.25f, 5.0f, 28.0f));

                Vector3 moveDir = hoverPoint - transform.position;
                if (TryComputeClampedLookRotation(moveDir, 24f, out Quaternion moveRot))
                {
                    transform.rotation = Quaternion.Slerp(
                        transform.rotation,
                        moveRot,
                        Mathf.Clamp01(dt * 5.5f));
                }

                float flightTimeout = isBrief ? 4.5f : 12.0f;
                if (distToTarget < 0.45f || (Time.unscaledTime - _pingStartTime) > flightTimeout)
                {
                    _pingArrived = true;
                    _pingArrivedTime = Time.unscaledTime;
                    if (!isBrief)
                    {
                        TriggerEmote("nod", 0.9f, 1.0f);
                    }
                    else if (string.IsNullOrEmpty(_activeEmote))
                    {
                        TriggerEmote("nod", 0.65f, 0.72f);
                    }
                }
            }
            else
            {
                MoveDistanceProportional(hoverPoint, dt, 0.35f, 0.5f, 4.0f);

                // 注视朝向退化保护 + 俯仰限幅：
                // - 动作短暂前飞：优先注视显式远端目标（距离 >= 0.35m），否则自然面向玩家眼睛，绝不再把悬停点本身当注视点导致仰头卡死；
                // - 真实中键标点：注视标点表面并限幅俯仰角 ±32°；若标在头顶正上方/重合退化，则柔和回退为面向玩家。
                Quaternion desiredRot;
                bool hasDesiredRot = false;
                if (isBrief)
                {
                    if (_briefSpotHasExplicitLookTarget)
                    {
                        Vector3 toExplicit = _briefSpotLookTarget - transform.position;
                        if (toExplicit.sqrMagnitude >= 0.12f)
                        {
                            hasDesiredRot = TryComputeClampedLookRotation(toExplicit, 26f, out desiredRot);
                        }
                        else
                        {
                            desiredRot = Quaternion.identity;
                        }
                    }
                    else
                    {
                        desiredRot = Quaternion.identity;
                    }

                    if (!hasDesiredRot)
                    {
                        hasDesiredRot = TryComputeClampedLookRotation(local.Head - transform.position, 26f, out desiredRot);
                    }
                }
                else
                {
                    Vector3 lookAtMark = _pingSurfacePoint - transform.position;
                    if (lookAtMark.sqrMagnitude >= 0.09f)
                    {
                        hasDesiredRot = TryComputeClampedLookRotation(lookAtMark, 32f, out desiredRot);
                    }
                    else
                    {
                        desiredRot = Quaternion.identity;
                    }

                    if (!hasDesiredRot)
                    {
                        hasDesiredRot = TryComputeClampedLookRotation(local.Head - transform.position, 26f, out desiredRot);
                    }
                }

                if (hasDesiredRot)
                {
                    transform.rotation = Quaternion.Slerp(
                        transform.rotation,
                        desiredRot,
                        Mathf.Clamp01(dt * 4.5f));
                }

                float holdSec = isBrief
                    ? Mathf.Clamp(_briefSpotHoldSec, 0.45f, 3.0f)
                    : Mathf.Clamp(_config.PingHoldDurationSec.Value, 2.0f, 30.0f);
                float maxLeash = Mathf.Clamp(_config.PingMaxDistance.Value, 8f, 45f) + 7.0f;
                bool holdExpired = (Time.unscaledTime - _pingArrivedTime) >= holdSec;
                bool playerTooFar = distFromPlayer > maxLeash;
                if (holdExpired || playerTooFar)
                {
                    _isBriefSpotVisit = false;
                    _briefSpotHasExplicitLookTarget = false;
                    _interactionState = CompanionInteractionState.Returning;
                    _returnStartTime = Time.unscaledTime;
                    UpdatePreferredSideFromPosition(local, ScoutCamera.ResolveMainCamera(), force: true);
                    SetExpressionTimed("neutral", 0f, playVfx: false);
                }
            }

            float bobY = Mathf.Sin(_bobTime * _config.BobFrequency.Value) * _config.BobAmplitude.Value;
            EvaluateEmote(out Vector3 emotePos, out Quaternion emoteRot);
            _visualAnchor.localPosition = new Vector3(0f, bobY, 0f) + emotePos;
            _visualAnchor.localRotation = emoteRot;
        }

        private void UpdateHelpingHandState(Character local, float dt)
        {
            if (_helpingHand == null || !_helpingHand.IsControllingBody)
            {
                _interactionState = CompanionInteractionState.Hovering;
                return;
            }

            Vector3 targetPos = _helpingHand.BodyTargetPos;
            bool pulling = _helpingHand.IsActivelyPulling;
            // 飞行前往岩台时启用贴壁外侧弧线避障，彻底防止小鱼直线穿进山体或凸岩！
            Vector3 steerPos = (!pulling && local != null)
                ? TerrainClearanceHelper.ComputeObstacleAvoidanceTarget(transform.position, targetPos, local.Head, bodyRadius: 0.24f)
                : targetPos;
            MoveDistanceProportional(
                steerPos,
                dt,
                baseSpeed: pulling ? 3.2f : 2.8f,
                distanceFactor: pulling ? 2.4f : 2.0f,
                maxSpeed: 15.0f);

            Vector3 look = _helpingHand.BodyLookTargetPos - transform.position;
            if (look.sqrMagnitude > 0.001f)
            {
                // 俯身面向玩家（保留温和俯仰角，不极端翻倒）
                Vector3 clampedLook = look.normalized;
                clampedLook.y = Mathf.Clamp(clampedLook.y, -0.62f, 0.35f);
                if (clampedLook.sqrMagnitude > 0.001f)
                {
                    transform.rotation = Quaternion.Slerp(
                        transform.rotation,
                        Quaternion.LookRotation(clampedLook.normalized, Vector3.up),
                        Mathf.Clamp01(dt * 9.5f));
                }
            }

            EvaluateEmote(out Vector3 emotePos, out Quaternion emoteRot);
            float leanPitch = pulling ? (12f + Mathf.Sin(_bobTime * 16f) * 4.5f) : (8f + Mathf.Sin(_bobTime * 4.5f) * 3.0f);
            float bobY = pulling
                ? Mathf.Sin(_bobTime * 11f) * 0.045f + 0.04f
                : Mathf.Sin(_bobTime * 4.2f) * 0.035f;
            _visualAnchor.localPosition = new Vector3(0f, bobY, 0f) + emotePos;
            _visualAnchor.localRotation = Quaternion.Euler(leanPitch, 0f, 0f) * emoteRot;
        }

        private void UpdateGuidingState(Character local, float dt)
        {
            if (_guideQueue.Count == 0 || _guideIndex < 0 || _guideIndex >= _guideQueue.Count)
            {
                StopGuidingBeacon();
                _interactionState = CompanionInteractionState.Returning;
                _returnStartTime = Time.unscaledTime;
                return;
            }

            GuideWaypointEntry cur = _guideQueue[_guideIndex];
            float now = Time.unscaledTime;
            float distToTarget = Vector3.Distance(transform.position, cur.HoverPos);
            float playerToSurface = Vector3.Distance(local.Center, cur.SurfacePos);
            float playerToCompanion = Vector3.Distance(local.Head, transform.position);

            _guideBeaconVfx?.Tick(dt, _guideArrived);

            if (!_guideArrived)
            {
                float arcLift = Mathf.Clamp01((distToTarget - 1.5f) / 8.0f) * 1.15f;
                Vector3 aimPoint = cur.HoverPos + Vector3.up * arcLift;
                // 接入统一贴壁外侧弧线绕障，避免带路飞往 P1/L1 时直线穿进实心岩壁消失
                Vector3 steerPoint = local != null
                    ? TerrainClearanceHelper.ComputeObstacleAvoidanceTarget(transform.position, aimPoint, local.Head, bodyRadius: 0.26f)
                    : aimPoint;

                MoveDistanceProportional(
                    steerPoint,
                    dt,
                    baseSpeed: 1.4f,
                    distanceFactor: 1.35f,
                    maxSpeed: 13.5f);

                Vector3 moveDir = cur.HoverPos - transform.position;
                moveDir.y *= 0.35f;
                if (moveDir.sqrMagnitude > 0.001f)
                {
                    transform.rotation = Quaternion.Slerp(
                        transform.rotation,
                        Quaternion.LookRotation(moveDir.normalized, Vector3.up),
                        Mathf.Clamp01(dt * 6.5f));
                }

                if (now >= _guideNextTrailAt)
                {
                    _guideNextTrailAt = now + 0.048f;
                    _guideBeaconVfx?.EmitFlightTrail(transform.position, count: 2);
                }

                if (distToTarget < 0.52f || (now - _guideStartTime) > 7.5f)
                {
                    _guideArrived = true;
                    _guideArrivedTime = now;
                    _guideNextPulseAt = now + 3.2f;
                    _guideBeaconVfx?.EmitArrivalBurst(cur.SurfacePos);
                    TriggerEmote("hop", 0.85f, 0.85f);
                    SetExpressionTimed("happy", 6.0f, playVfx: true);
                }
            }
            else
            {
                MoveDistanceProportional(cur.HoverPos, dt, 0.4f, 0.6f, 4.5f);

                // 到位后主动转身面向玩家招手等待
                Vector3 lookAtPlayer = local.Head - transform.position;
                lookAtPlayer.y *= 0.45f;
                if (lookAtPlayer.sqrMagnitude > 0.001f)
                {
                    transform.rotation = Quaternion.Slerp(
                        transform.rotation,
                        Quaternion.LookRotation(lookAtPlayer.normalized, Vector3.up),
                        Mathf.Clamp01(dt * 5.0f));
                }

                if (now >= _guideNextPulseAt)
                {
                    _guideNextPulseAt = now + 3.2f;
                    TriggerEmote("nod", 0.72f, 0.75f);
                }

                // 玩家正在靠近时（6.5m 内）温和顺延一点等待，防止差两步就踩上台子时伴侣突然飞走
                if (playerToSurface <= 6.5f && (now - _guideArrivedTime) > (_guideHoldSec - 4.5f))
                {
                    _guideArrivedTime = Mathf.Max(_guideArrivedTime, now - (_guideHoldSec - 4.5f));
                }

                float maxLeash = Mathf.Clamp(_config != null ? _config.PingMaxDistance.Value + 4f : 26f, 16f, 42f) + 12f;
                bool holdExpired = (now - _guideArrivedTime) >= _guideHoldSec;
                bool playerTooFar = Vector3.Distance(local.Head, cur.HoverPos) > maxLeash;
                if (holdExpired || playerTooFar)
                {
                    StopGuidingBeacon();
                    _interactionState = CompanionInteractionState.Returning;
                    _returnStartTime = now;
                    UpdatePreferredSideFromPosition(local, ScoutCamera.ResolveMainCamera(), force: true);
                    SetExpressionTimed("neutral", 0f, playVfx: false);
                    return;
                }
            }

            // 玩家真正走近/爬抵当前落脚点：接力模式下自动起飞领去下一站；终点则开心庆祝后回归跟随
            bool playerReachedSpot =
                (playerToSurface <= 2.65f || playerToCompanion <= 2.15f) &&
                (_guideArrived || (now - _guideStartTime) >= 0.9f);
            if (playerReachedSpot)
            {
                if (_guideIndex + 1 < _guideQueue.Count)
                {
                    _guideIndex++;
                    GuideWaypointEntry next = _guideQueue[_guideIndex];
                    _guideArrived = false;
                    _guideStartTime = now;
                    _guideNextTrailAt = now;
                    _guideBeaconVfx?.ShowAt(next.SurfacePos, next.SurfaceNormal);
                    _sfxSynth?.PlayBubblePop();
                    SetExpressionTimed("excited", 5.5f, playVfx: true);
                    TriggerEmote("hop", 0.75f, 0.65f);
                    _log?.LogInfo($"[Guide] 玩家已抵达上一站，接力领往下一路点 {next.Id}({next.Label}·{next.Direction})。");
                    return;
                }

                StopGuidingBeacon();
                _interactionState = CompanionInteractionState.Returning;
                _returnStartTime = now;
                UpdatePreferredSideFromPosition(local, ScoutCamera.ResolveMainCamera(), force: true);
                SetExpressionTimed("happy", 4.0f, playVfx: true);
                TriggerEmote("cheer", 0.75f, 0.9f);
                _log?.LogInfo($"[Guide] 玩家已抵达终点路点 {cur.Id}，带路完成并回归跟随。");
                return;
            }

            float bobY = Mathf.Sin(_bobTime * (_guideArrived ? _config.BobFrequency.Value * 1.25f : _config.BobFrequency.Value)) * (_config.BobAmplitude.Value * 1.15f);
            EvaluateEmote(out Vector3 emotePos, out Quaternion emoteRot);
            _visualAnchor.localPosition = new Vector3(0f, bobY, 0f) + emotePos;
            _visualAnchor.localRotation = emoteRot;
        }

        // ======================== 位置与动态左右侧工具方法 ========================

        private void UpdatePreferredSideFromPosition(Character local, Camera mainCam, bool force)
        {
            if (!_config.DynamicSide.Value)
            {
                _preferredSide = 1;
                return;
            }
            if (local == null || !_hasSnappedToPlayer) return;

            float yaw = GetPlayerFlatYaw(local, mainCam);
            Vector3 playerRight = Quaternion.Euler(0f, yaw, 0f) * Vector3.right;
            Vector3 rel = transform.position - local.Head;
            rel.y = 0f;

            float sideDot = Vector3.Dot(rel, playerRight);
            float hyst = force ? 0.05f : Mathf.Clamp(_config.SideSwitchHysteresis.Value, 0.1f, 2.0f);

            if (_preferredSide >= 0 && sideDot < -hyst)
            {
                _preferredSide = -1;
            }
            else if (_preferredSide < 0 && sideDot > hyst)
            {
                _preferredSide = 1;
            }
        }

        private bool UpdateGazeLockState(Camera mainCam, float dt)
        {
            if (_isPttListening)
            {
                if (!_isGazeLocked)
                {
                    _isGazeLocked = true;
                    _gazeStateChangedAt = Time.unscaledTime;
                }
                _gazeInDuration = 0f;
                _gazeOutDuration = 0f;
                return true;
            }

            if (!_hasSnappedToPlayer || mainCam == null)
            {
                _isGazeLocked = false;
                _gazeInDuration = 0f;
                _gazeOutDuration = 0f;
                return false;
            }

            float enterDeg = Mathf.Clamp(_config.GazePauseAngleDeg.Value, 10f, 30f);
            // 退出迟滞比进入角宽 9°（默认 20° 进 / 29° 出，仍低于默认悬停侧偏角 30.25°），
            // 配合最小驻留与退出后短暂锚点冻结，彻底根除临界角来回扭头鬼畜
            float exitDeg = Mathf.Clamp(enterDeg + 9.0f, 19f, 40f);
            float now = Time.unscaledTime;
            float dwell = now - _gazeStateChangedAt;

            Vector3 toComp = transform.position - mainCam.transform.position;
            float dist = toComp.magnitude;
            float angleDeg = dist >= 0.15f ? Vector3.Angle(mainCam.transform.forward, toComp) : 180f;

            if (!_isGazeLocked)
            {
                bool insideEnter = dist >= 0.15f && dist <= 5.5f && angleDeg <= enterDeg;
                if (insideEnter)
                {
                    _gazeInDuration += dt;
                    if (_gazeInDuration >= 0.10f && dwell >= 0.35f)
                    {
                        _isGazeLocked = true;
                        _gazeStateChangedAt = now;
                        _gazeInDuration = 0f;
                        _gazeOutDuration = 0f;
                    }
                }
                else
                {
                    _gazeInDuration = 0f;
                }
            }
            else
            {
                bool outsideExit = dist < 0.15f || dist > 6.2f || angleDeg > exitDeg;
                if (outsideExit)
                {
                    _gazeOutDuration += dt;
                    if (_gazeOutDuration >= 0.22f && dwell >= 0.45f)
                    {
                        _isGazeLocked = false;
                        _gazeStateChangedAt = now;
                        _gazeAnchorFreezeUntil = now + 0.65f;
                        _gazeInDuration = 0f;
                        _gazeOutDuration = 0f;
                    }
                }
                else
                {
                    _gazeOutDuration = 0f;
                }
            }

            return _isGazeLocked;
        }

        private bool IsPlayerAimingCompanionForBag(Camera mainCam, float maxDist)
        {
            if (mainCam == null) return false;
            Vector3 toComp = transform.position - mainCam.transform.position;
            float dist = toComp.magnitude;
            if (dist < 0.18f || dist > maxDist) return false;

            float scale = _config != null ? Mathf.Clamp(_config.CompanionScale.Value, 0.2f, 0.9f) : 0.34f;
            bool isFlat = _visualManager != null && _visualManager.UsesScreenSideAttach;
            // 按当前实际距离换算略大于模型轮廓的包容球半角（默认 0.34 缩放、1.11m 距离下约 20.7°，约为模型轮廓 1.65 倍）：
            // 小于默认直视偏角 30.25° 不易误触，同时留出顺手容错边距
            float hitRadius = isFlat
                ? Mathf.Clamp(scale * 1.15f + 0.10f, 0.36f, 0.72f)
                : Mathf.Clamp(scale * 0.92f + 0.08f, 0.28f, 0.62f);

            float angularHalfDeg = Mathf.Asin(Mathf.Clamp01(hitRadius / dist)) * Mathf.Rad2Deg;
            float allowedDeg = Mathf.Clamp(angularHalfDeg, 11.5f, 22.5f);
            return Vector3.Angle(mainCam.transform.forward, toComp) <= allowedDeg;
        }

        private void HandleInventoryFeedback(string text, string expression)
        {
            ShowLocalFeedbackBubble(text, expression);
        }

        private void HandleInventoryNarrativeEvent(string edgeType, string severity, string summary)
        {
            if (string.IsNullOrWhiteSpace(summary)) return;
            OnProactiveEvent?.Invoke(edgeType, severity, summary);
        }

        private void ShowLocalFeedbackBubble(string text, string expression)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            bool bridgeOnline = _isBridgeConnectedFn != null && _isBridgeConnectedFn();
            // 在线模式下伴侣气泡 100% 归属桌宠人格：彻底禁止游戏侧系统提示冒充伴侣发气泡（防 OOC）！
            if (bridgeOnline) return;
            if (_config != null && !_config.EnableOfflineBubbles.Value)
                return;
            Say(text, expression, null, null, null, out _);
        }

        private Vector3 UpdateFilteredHeadPosition(Character local, bool isPlayerMoving, float dt)
        {
            Vector3 rawHead = local.Head;
            if (!_hasFilteredHead || Vector3.Distance(_filteredHeadPos, rawHead) > 6.0f)
            {
                _filteredHeadPos = rawHead;
                _hasFilteredHead = true;
                return _filteredHeadPos;
            }

            bool standingStill = !isPlayerMoving && local.data.isGrounded && !local.data.isClimbingAnything;
            if (!standingStill)
            {
                float k = 1f - Mathf.Exp(-14f * dt);
                _filteredHeadPos = Vector3.Lerp(_filteredHeadPos, rawHead, k);
                return _filteredHeadPos;
            }

            Vector2 rawXZ = new Vector2(rawHead.x, rawHead.z);
            Vector2 curXZ = new Vector2(_filteredHeadPos.x, _filteredHeadPos.z);
            if (Vector2.Distance(curXZ, rawXZ) > 0.08f)
            {
                float k = 1f - Mathf.Exp(-6f * dt);
                Vector2 nextXZ = Vector2.Lerp(curXZ, rawXZ, k);
                _filteredHeadPos.x = nextXZ.x;
                _filteredHeadPos.z = nextXZ.y;
            }

            float dy = rawHead.y - _filteredHeadPos.y;
            if (Mathf.Abs(dy) > 0.09f)
            {
                float k = 1f - Mathf.Exp(-6f * dt);
                _filteredHeadPos.y = Mathf.Lerp(_filteredHeadPos.y, rawHead.y, k);
            }

            return _filteredHeadPos;
        }

        private void MoveDistanceProportional(Vector3 targetPos, float dt, float baseSpeed, float distanceFactor, float maxSpeed)
        {
            Vector3 toTarget = targetPos - transform.position;
            float dist = toTarget.magnitude;
            if (dist < 0.0005f)
            {
                _currentMoveSpeed = Mathf.Lerp(_currentMoveSpeed, 0f, 1f - Mathf.Exp(-8f * dt));
                return;
            }

            float linearSpeed = Mathf.Clamp(baseSpeed + dist * distanceFactor, 0.05f, maxSpeed);
            float nearT = Mathf.Clamp01(dist / 0.55f);
            float nearScale = nearT * nearT * (3f - 2f * nearT);
            float targetSpeed = linearSpeed * Mathf.Lerp(0.16f, 1.0f, nearScale);

            _currentMoveSpeed = Mathf.Lerp(_currentMoveSpeed, targetSpeed, 1f - Mathf.Exp(-6f * dt));
            float step = Mathf.Min(dist, _currentMoveSpeed * dt);
            transform.position += (toTarget / dist) * step;
        }

        private Vector3 ComputeHoverTargetPosition(Character local, Vector3 headPos, float dt, out Vector3 lookDir, bool facePlayer)
        {
            Quaternion anchorRot = Quaternion.Euler(0f, _anchorYaw, 0f);
            Vector3 anchorForward = anchorRot * Vector3.forward;
            Vector3 anchorRight = anchorRot * Vector3.right;

            float sideSign = _preferredSide < 0 ? -1f : 1f;
            Vector3 baseOffset = _config.FollowOffset;
            Vector3 rawTarget = headPos
                + anchorRight * (Mathf.Abs(baseOffset.x) * sideSign)
                + Vector3.up * baseOffset.y
                + anchorForward * baseOffset.z;

            if (facePlayer)
            {
                Vector3 toHead = headPos - transform.position;
                toHead.y *= 0.35f;
                lookDir = toHead.sqrMagnitude > 0.001f ? toHead.normalized : anchorForward;
            }
            else
            {
                lookDir = anchorForward;
            }

            bool isFlatVisual = _visualManager != null && _visualManager.UsesScreenSideAttach;
            switch (_moveMode)
            {
                case "ahead":
                {
                    Vector3 flatFwd = local.data.lookDirection_Flat.sqrMagnitude > 0.001f
                        ? local.data.lookDirection_Flat.normalized
                        : anchorForward;
                    Vector3 pos = headPos + flatFwd * _moveModeOffset + Vector3.up * (baseOffset.y + 0.35f) + anchorRight * (0.25f * sideSign);
                    lookDir = headPos - pos;
                    lookDir.y *= 0.3f;
                    return ClampAgainstTerrain(headPos, pos, isFlatVisual);
                }
                case "high":
                {
                    Vector3 pos = headPos + Vector3.up * (baseOffset.y + _moveModeOffset) + anchorForward * 0.65f + anchorRight * (0.35f * sideSign);
                    return ClampAgainstTerrain(headPos, pos, isFlatVisual);
                }
                case "orbit":
                {
                    _orbitAngle += dt * 1.7f;
                    float r = Mathf.Clamp(_moveModeOffset * 0.65f, 1.0f, 3.0f);
                    Vector3 orbitVec = (anchorRight * Mathf.Cos(_orbitAngle) + anchorForward * Mathf.Sin(_orbitAngle)) * r;
                    Vector3 orbitPos = headPos + orbitVec + Vector3.up * (baseOffset.y + 0.35f);
                    lookDir = headPos - orbitPos;
                    lookDir.y = 0f;
                    return ClampAgainstTerrain(headPos, orbitPos, isFlatVisual);
                }
                default:
                    return ClampAgainstTerrain(headPos, rawTarget, isFlatVisual);
            }
        }

        private static Vector3 ClampAgainstTerrain(Vector3 origin, Vector3 desired, bool isFlatVisual = false)
        {
            Vector3 clamped = desired;
            Vector3 delta = desired - origin;
            float dist = delta.magnitude;
            int mask = GetTerrainMask();

            try
            {
                // 1) 球体防穿墙：按伴侣实际包络半径贴壁绕开岩壁与障碍物，避免 2D 立牌半边插进石头里
                float probeRadius = isFlatVisual ? 0.30f : 0.22f;
                if (dist >= 0.25f)
                {
                    Vector3 dir = delta / dist;
                    if (Physics.SphereCast(origin, probeRadius, dir, out RaycastHit wallHit, dist, mask, QueryTriggerInteraction.Ignore))
                    {
                        float safeDist = Mathf.Max(0.32f, wallHit.distance - 0.08f);
                        clamped = origin + dir * safeDist;
                        if (wallHit.normal.sqrMagnitude > 0.01f)
                        {
                            clamped += wallHit.normal.normalized * 0.06f;
                        }
                    }
                }

                // 1.5) 凸壁二次解穿：当玩家紧贴暗岩/峭壁站立时，确保悬停目标点绝不卡进凹凸山岩表面
                Vector3 outDir = (origin - clamped).sqrMagnitude > 0.001f ? (origin - clamped).normalized : Vector3.up;
                clamped = TerrainClearanceHelper.PushOutOfTerrain(clamped, origin, outDir, probeRadius, mask);

                // 2) 地形坡面离地净空：悬停在草坡/岩石上方时保证下半身自然托起，不半截嵌进斜坡地形
                float minFloorClearance = isFlatVisual ? 0.34f : 0.22f;
                if (Physics.Raycast(clamped + Vector3.up * 0.24f, Vector3.down, out RaycastHit floorHit, minFloorClearance + 0.24f, mask, QueryTriggerInteraction.Ignore))
                {
                    float wantY = floorHit.point.y + minFloorClearance;
                    if (wantY > clamped.y)
                    {
                        float lift = Mathf.Min(wantY - clamped.y, 0.45f);
                        if (!Physics.Raycast(clamped, Vector3.up, lift + 0.15f, mask, QueryTriggerInteraction.Ignore))
                        {
                            clamped.y += lift;
                        }
                    }
                }
            }
            catch { }

            return clamped;
        }

        internal static int ResolveTerrainMask() => GetTerrainMask();

        private static int GetTerrainMask()
        {
            try { return HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap); }
            catch { return Physics.DefaultRaycastLayers; }
        }

        private static float GetPlayerFlatYaw(Character local, Camera mainCam)
        {
            Vector3 fwd = Vector3.zero;
            if (mainCam != null)
            {
                fwd = mainCam.transform.forward;
                fwd.y = 0f;
            }
            if (fwd.sqrMagnitude < 0.001f && local != null && local.data != null)
            {
                fwd = local.data.lookDirection_Flat;
                fwd.y = 0f;
            }
            if (fwd.sqrMagnitude < 0.001f) return 0f;
            return Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg;
        }

        private void ShowNativeThrowBar(float charge)
        {
            try
            {
                if (GUIManager.instance == null) return;
                float clamped = Mathf.Clamp01(charge);
                if (GUIManager.instance.throwGO != null)
                    GUIManager.instance.throwGO.SetActive(true);
                if (GUIManager.instance.throwBar != null)
                {
                    // 1:1 对齐 PEAK 原版 GUIManager.UpdateThrow()：蓄力环有效弧段为 [0.692, 0.808]，绝不写入 0..1 造成整圈 360° 溢满
                    GUIManager.instance.throwBar.fillAmount = Mathf.Lerp(0.692f, 0.808f, clamped);
                    if (GUIManager.instance.throwGradient != null)
                        GUIManager.instance.throwBar.color = GUIManager.instance.throwGradient.Evaluate(clamped);
                }
                _droveNativeThrowBar = true;
            }
            catch { }
        }

        private void HideNativeThrowBar()
        {
            if (!_droveNativeThrowBar) return;
            _droveNativeThrowBar = false;
            try
            {
                if (GUIManager.instance != null && GUIManager.instance.throwGO != null)
                {
                    Character local = StateSampler.TryGetLocalCharacter();
                    bool vanillaChargingThrow =
                        local != null &&
                        local.refs != null &&
                        local.refs.items != null &&
                        local.refs.items.throwChargeLevel > 0f;
                    if (!vanillaChargingThrow)
                    {
                        GUIManager.instance.throwGO.SetActive(false);
                    }
                }
            }
            catch { }
        }

        private void EvaluateEmote(out Vector3 posOffset, out Quaternion rotOffset)
        {
            posOffset = Vector3.zero;
            rotOffset = Quaternion.identity;

            if (string.IsNullOrEmpty(_activeEmote)) return;

            float elapsed = Time.unscaledTime - _emoteStartTime;
            if (elapsed >= _emoteDuration)
            {
                _activeEmote = null;
                return;
            }

            float t = Mathf.Clamp01(elapsed / Mathf.Max(0.05f, _emoteDuration));
            float env = Mathf.Sin(t * Mathf.PI);

            switch (_activeEmote)
            {
                case "spin":
                    rotOffset = Quaternion.Euler(0f, t * 360f * Mathf.Round(Mathf.Max(1f, _emoteIntensity)), 0f);
                    posOffset = new Vector3(0f, env * 0.14f, 0f);
                    break;
                case "hop":
                    float hops = Mathf.Abs(Mathf.Sin(t * Mathf.PI * 3f));
                    posOffset = new Vector3(0f, hops * 0.24f * _emoteIntensity, 0f);
                    break;
                case "wiggle":
                    float z = Mathf.Sin(t * Mathf.PI * 6f) * 22f * env * _emoteIntensity;
                    rotOffset = Quaternion.Euler(0f, 0f, z);
                    break;
                case "nod":
                    float x = Mathf.Sin(t * Mathf.PI * 4f) * 24f * env * _emoteIntensity;
                    rotOffset = Quaternion.Euler(x, 0f, 0f);
                    break;
                case "cheer":
                    float jump = Mathf.Abs(Mathf.Sin(t * Mathf.PI * 4f)) * 0.26f * _emoteIntensity;
                    posOffset = new Vector3(0f, jump, 0f);
                    rotOffset = Quaternion.Euler(0f, t * 360f, Mathf.Sin(t * Mathf.PI * 8f) * 14f * env);
                    break;
            }
        }

        private void TickFlatOverlayAndBubble(
            Camera activeCam,
            Vector3 velocity,
            bool ghostMode,
            bool isAttachedMode,
            bool isCutscene,
            bool skipFallbackOcclusion,
            float dt)
        {
            Texture flatTex = null;
            float flatAspect = 1f;
            float flatWorldHeight = 0.5f;
            bool useFlatOverlay = IsVisible &&
                _visualManager != null &&
                _visualManager.TryGetActiveFlatFeed(out flatTex, out flatAspect, out flatWorldHeight);

            Vector3 worldCenter = _visualAnchor != null ? _visualAnchor.position : transform.position;
            int terrainMask = GetTerrainMask();
            bool wantWorldDepthBubble = _config == null || _config.BubbleWorldDepthMode.Value;
            Color sampledEnvTint = _flatDepthPass != null
                ? _flatDepthPass.LightingSampler.SampleLightingTint(worldCenter, terrainMask, isCutscene, dt)
                : Color.white;

            if (!useFlatOverlay)
            {
                _visualManager?.SetFlatWorldQuadSuppressed(false, false);
                _flatDepthPass?.ClearCompanionPending();
                _screenOverlay?.Hide();
                _inventory?.TickVisuals(activeCam, suppressWorldBadge: isAttachedMode || isCutscene);

                Vector2? pinned3D = _isFirstPersonAttached ? (Vector2?)ComputeAttachedBubbleNormalizedPos(activeCam) : null;
                bool useDepthBubble3D = wantWorldDepthBubble && !pinned3D.HasValue && IsVisible;
                Vector3 bubbleAnchor3D = worldCenter + Vector3.up * ComputeBubbleHeightOffset();
                _bubbleUI?.Tick(
                    activeCam,
                    pinnedNormalizedScreenPos: pinned3D,
                    depthPass: _flatDepthPass,
                    useWorldDepthMode: useDepthBubble3D,
                    worldBubbleAnchorOverride: bubbleAnchor3D,
                    hudEnvTint: sampledEnvTint,
                    isCutscene: isCutscene,
                    shadowOccludeMask: terrainMask,
                    dt: dt);
                return;
            }

            // 隐藏普通 3D 透明 Quad（会触发 URP TAA 拖影），改由后处理后硬件深度通道或侧边贴贴覆盖层呈现
            _visualManager.SetFlatWorldQuadSuppressed(true, true);

            Vector2? pinnedFlat = null;
            bool useDepthBubbleFlat = false;
            Vector3 bubbleAnchorFlat = worldCenter + Vector3.up * (flatWorldHeight * 0.54f);

            if (isAttachedMode)
            {
                // 平面伴侣专属屏幕侧边固定贴贴：不随镜头转动，并柔和融入实时环境光/夜色/篝火暖光
                _flatDepthPass?.ClearCompanionPending();

                bool avoidBottomLeftCard =
                    _visualManager.LivePortraitTexture != null &&
                    _config != null &&
                    string.Equals(_config.Live2DBubblePlacement.Value, "hud_corner", StringComparison.OrdinalIgnoreCase);

                _screenOverlay?.RenderSideDocked(
                    flatTex,
                    flatAspect,
                    _preferredSide,
                    _config != null ? _config.CompanionScale.Value : 0.34f,
                    Time.unscaledTime - _attachStartTime,
                    _isChargingThrow,
                    _throwCharge,
                    avoidBottomLeftCard,
                    ghostMode,
                    _visualManager.CurrentBaseColor,
                    sampledEnvTint,
                    dt);
                _inventory?.TickVisuals(activeCam, suppressWorldBadge: true);
                if (_screenOverlay != null && _screenOverlay.HasBubbleAnchor)
                {
                    pinnedFlat = _screenOverlay.BubbleAnchorNormalizedPos;
                }
            }
            else
            {
                float scaleMul = _visualAnchor != null ? _visualAnchor.localScale.y : 1f;
                float scaledHeight = flatWorldHeight * scaleMul;
                float extraRoll = _interactionState == CompanionInteractionState.StunnedPhysics
                    ? _stunFlatRollDeg
                    : (_interactionState == CompanionInteractionState.Thrown
                        ? _throwSpinAngle * 0.65f
                        : ComputeFlatEmoteRollDeg());

                Color ailmentTint = Color.white;
                if (_prankController != null)
                {
                    _prankController.EvaluateVisualModifiers(out _, out _, out float prankRoll, out ailmentTint);
                    if (_interactionState != CompanionInteractionState.StunnedPhysics)
                    {
                        extraRoll += prankRoll;
                    }
                }

                bubbleAnchorFlat = worldCenter + Vector3.up * (scaledHeight * 0.54f + 0.04f);

                // 优先走 URP 后处理后原生高清 + 原生硬件深度遮罩合成通道：
                // 0 TAA / 0 运动模糊、5x6 曲面方向受光、腰部羽化与真实地面接触影，且草丛/岩石/山体/墙面/手持物/直升机甲板全部真硬件 Z-Buffer 遮挡！
                // 当伴侣被砸飞翻滚（StunnedPhysics）或被玩家抛掷（Thrown）时，传入真实 3D 空间物理旋转，彻底告别隔老远仍死盯镜头！
                bool featherWaist = _visualManager != null && _visualManager.IsLive2DFeedActive;
                Vector3 renderWorldCenter = worldCenter;
                Quaternion? standeeRotOverride = null;
                bool suppressGroundShadow = false;
                if (_interactionState == CompanionInteractionState.StunnedPhysics)
                {
                    standeeRotOverride = _stunStandeeRot;
                    if (_stunIsLyingOnGround)
                    {
                        suppressGroundShadow = true;
                        float abovePlane = Vector3.Dot(renderWorldCenter - _stunRestGroundPoint, _stunRestGroundNormal);
                        if (abovePlane < 0.065f)
                        {
                            renderWorldCenter += _stunRestGroundNormal * (0.065f - abovePlane);
                        }
                    }
                }
                else if (_interactionState == CompanionInteractionState.Thrown)
                {
                    standeeRotOverride = _thrownStandeeRot;
                }

                if (_flatDepthPass != null)
                {
                    _flatDepthPass.PrepareWorldQuad(
                        flatTex,
                        flatAspect,
                        renderWorldCenter,
                        scaledHeight,
                        activeCam,
                        velocity,
                        extraRoll,
                        ghostMode,
                        _visualManager.CurrentBaseColor,
                        isCutscene,
                        terrainMask,
                        dt,
                        ailmentTint,
                        featherBottomEdge: featherWaist,
                        worldRotationOverride: standeeRotOverride,
                        suppressGroundShadow: suppressGroundShadow);
                }

                if (_flatDepthPass != null && !_flatDepthPass.ShouldUseOverlayFallback)
                {
                    _screenOverlay?.Hide();
                    useDepthBubbleFlat = wantWorldDepthBubble;
                    if (!useDepthBubbleFlat && activeCam != null && Screen.width > 0 && Screen.height > 0)
                    {
                        Vector3 sp = activeCam.WorldToScreenPoint(bubbleAnchorFlat);
                        if (sp.z > 0.14f && sp.z <= 28f &&
                            sp.x >= -20f && sp.x <= Screen.width + 20f &&
                            sp.y >= -20f && sp.y <= Screen.height + 20f)
                        {
                            pinnedFlat = new Vector2(Mathf.Clamp01(sp.x / Screen.width), Mathf.Clamp01(sp.y / Screen.height));
                        }
                    }
                }
                else
                {
                    // 极端硬件配置兜底：过滤第一人称玩家本体、玩家当前手持物与伴侣自身，绝不再因手持物品触发遮挡闪烁
                    int allSolidMask = ~(1 << 2);
                    Character localForFallback = StateSampler.TryGetLocalCharacter();
                    bool isFpFallback = localForFallback != null && activeCam != null &&
                                        Vector3.Distance(activeCam.transform.position, localForFallback.Head) < 0.78f;
                    Transform ignorePlayerFp = isFpFallback ? localForFallback.transform : null;
                    Transform ignoreHeldItem = (localForFallback != null && localForFallback.data != null && localForFallback.data.currentItem != null)
                        ? localForFallback.data.currentItem.transform
                        : null;

                    _screenOverlay?.RenderWorldProjected(
                        flatTex,
                        flatAspect,
                        worldCenter,
                        scaledHeight,
                        activeCam,
                        velocity,
                        extraRoll,
                        ghostMode,
                        _visualManager.CurrentBaseColor,
                        sampledEnvTint * ailmentTint,
                        skipFallbackOcclusion,
                        allSolidMask,
                        dt,
                        ignoreRootA: ignorePlayerFp,
                        ignoreRootB: ignoreHeldItem,
                        ignoreRootC: transform);
                    if (_screenOverlay != null && _screenOverlay.HasBubbleAnchor)
                    {
                        pinnedFlat = _screenOverlay.BubbleAnchorNormalizedPos;
                    }
                }

                _inventory?.TickVisuals(activeCam, suppressWorldBadge: false);
            }

            _bubbleUI?.Tick(
                activeCam,
                pinnedNormalizedScreenPos: pinnedFlat,
                depthPass: _flatDepthPass,
                useWorldDepthMode: useDepthBubbleFlat,
                worldBubbleAnchorOverride: bubbleAnchorFlat,
                hudEnvTint: sampledEnvTint,
                isCutscene: isCutscene,
                shadowOccludeMask: terrainMask,
                dt: dt);
        }

        private float ComputeFlatEmoteRollDeg()
        {
            if (string.IsNullOrEmpty(_activeEmote)) return 0f;
            float elapsed = Time.unscaledTime - _emoteStartTime;
            if (elapsed >= _emoteDuration) return 0f;
            float t = Mathf.Clamp01(elapsed / Mathf.Max(0.05f, _emoteDuration));
            float env = Mathf.Sin(t * Mathf.PI);
            switch (_activeEmote)
            {
                case "wiggle":
                    return Mathf.Sin(t * Mathf.PI * 6f) * 14f * env * _emoteIntensity;
                case "cheer":
                    return Mathf.Sin(t * Mathf.PI * 8f) * 10f * env * _emoteIntensity;
                case "nod":
                    return Mathf.Sin(t * Mathf.PI * 4f) * 6f * env * _emoteIntensity;
                default:
                    return 0f;
            }
        }

        private void SetVisible(bool visible)
        {
            if (_visualAnchor != null && _visualAnchor.gameObject.activeSelf != visible)
            {
                _visualAnchor.gameObject.SetActive(visible);
            }
            if (!visible)
            {
                _flatDepthPass?.ClearPending();
                _screenOverlay?.Hide();
            }
        }

        private void OnDestroy()
        {
            if (_activeInstance == this) _activeInstance = null;
            StopGuidingBeacon();
            _isFirstPersonAttached = false;
            _attachedMainCam = null;
            HideNativeThrowBar();
            if (_inventory != null)
            {
                _inventory.OnCompanionFeedback -= HandleInventoryFeedback;
                _inventory.OnNarrativeEvent -= HandleInventoryNarrativeEvent;
            }
            if (_prankController != null)
            {
                _prankController.OnPrankNarrativeEdge -= HandlePrankNarrativeEdge;
            }
            _flatDepthPass?.Dispose();
            _flatDepthPass = null;
            _screenOverlay?.Dispose();
            _screenOverlay = null;
            _hugScreenVfx.Dispose();
            _visualManager?.Dispose();
            if (_stunBodyGo != null)
            {
                UnityEngine.Object.Destroy(_stunBodyGo);
                _stunBodyGo = null;
                _stunRb = null;
                _stunCollider = null;
            }
            if (_stunPhysMat != null)
            {
                UnityEngine.Object.Destroy(_stunPhysMat);
                _stunPhysMat = null;
            }
        }
    }
}
