using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using PeakCompanion.Config;
using PeakCompanion.UI;
using PeakCompanion.Visual;
using UnityEngine;

namespace PeakCompanion.Core
{
    public enum HelpingHandPhase
    {
        Idle = 0,
        FlyingToLedge = 1,
        WaitingAtLedge = 2,
        PullingPlayer = 3,
        UnstickRescue = 4
    }

    /// <summary>
    /// 日常高频协作「拉一把（Helping Hand）」控制器：
    /// 1) 严格对齐 PEAK 原生抓取机制（CharacterGrabbing.EnviroGrab / TargetCanBeHelped / GUIManager.Grasp / UnStick / Web &amp; FlyTrap 清除）；
    /// 2) 严格对齐 Cortico 哲学（在线模式默认不作为！）：
    ///    - 单次伸手（lend_hand）：伴侣自主决定飞上玩家上方真实安全岩台边缘探身伸手（或俯冲拽脱困），完成 1 次或超时即回落默认不作为；
    ///    - 短时护航（escort_climb）：伴侣自主开启限次/限时协防窗口，期间本地 0ms 守台与脱困，耗尽自动回落默认不作为；
    ///    - 随时收手（cancel_hand）：伴侣可立即撤销守台与护航；
    ///    - 离线模式（OfflineAutoHelpingHand）：纯离线无桥接时按当前平衡档自动协助；
    /// 3) 平衡与防超模红线：基于 ClimbReachEstimator 实时解算玩家当前状态可爬高度（读取原生 climbSpeed / maxStaminaUsage / Ascents / 负重伤病上限），
    ///    仅认玩家能爬进原生 4.0m 拉手触发圈内的真实安全岩台（坡度 &lt;= 50°、头顶净空、避开危险源），优先「差临门一脚」岩台防浪费，多人平衡档 7m 内自动礼让存活真人队友。
    /// </summary>
    public sealed class CompanionHelpingHandController : MonoBehaviour
    {
        private const float DefaultPullRangeMeters = 3.6f;
        private const float PullArrivalDistanceMeters = 0.55f;
        private const float DefaultMaxSinglePullDurationSec = 2.4f;
        private const float UnstickPullDurationSec = 0.48f;
        private const float PlayerEscapeRegrabBlockSec = 1.8f;
        private const float OpportunityStaminaRatioThreshold = 0.50f;
        private const float EscortAutoStaminaRatioThreshold = 0.60f;
        private const float OpportunityDebounceSec = 18.0f;
        private const float TrappedAlertDebounceSec = 10.0f;
        private const float ScanIntervalSec = 0.25f;

        private static readonly MethodInfo UnStickMethod =
            typeof(Character).GetMethod("UnStick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private CompanionConfig _config;
        private CompanionController _controller;
        private ManualLogSource _log;

        private Guid _trackedRunId = Guid.Empty;
        private bool _wasInAirport = true;
        private int _trackedSegmentIndex = -1;
        private int _lastCampfireRefreshedId;
        private bool _loggedLiveClimbPhysicsOnce;

        private HelpingHandPhase _phase = HelpingHandPhase.Idle;
        private bool _currentSessionByAi;
        private bool _currentSessionConsumesEscort;
        private TerrainScanner.HelpingLedgeCandidate _activeLedge;
        private float _phaseStartedAt;
        private float _waitExpiresAt;
        private float _pullStartedAt;
        private float _activePullForce = 65f;
        private float _activePullRangeMeters = DefaultPullRangeMeters;
        private float _activeMaxPullDurationSec = DefaultMaxSinglePullDurationSec;
        private string _activeTrapKind = string.Empty;
        private bool _unstickApplied;
        private Vector3 _unstickPullAnchor;

        private int _ledgeUsesInSegment;
        private bool _escortActive;
        private int _escortRemainingUses;
        private float _escortExpiresAt;

        private float _ledgeCooldownUntil;
        private float _unstickCooldownUntil;
        private float _playerEscapeBlockUntil;
        private float _lastScanAt = -99f;
        private float _lastOpportunityAlertAt = -99f;
        private float _lastTrappedAlertAt = -99f;
        private bool _wasPlayerTrapped;

        private Character _cachedLocal;
        private GameObject _grabPointGo;
        private GameObject _handRootGo;
        private NativeGoldenGripVisual _handVisual;

        public event Action<string, string, string, Dictionary<string, object>> OnHelpingHandEvent;

        public HelpingHandPhase Phase => _phase;
        public bool IsControllingBody => _phase != HelpingHandPhase.Idle;
        public bool IsActivelyPulling => _phase == HelpingHandPhase.PullingPlayer || _phase == HelpingHandPhase.UnstickRescue;
        public bool IsEscortActive => _escortActive && _escortRemainingUses > 0 && Time.unscaledTime < _escortExpiresAt;
        public int EscortRemainingUses => IsEscortActive ? _escortRemainingUses : 0;
        public float EscortRemainingSec => IsEscortActive ? Mathf.Max(0f, _escortExpiresAt - Time.unscaledTime) : 0f;
        public float WaitRemainingSec => (_phase == HelpingHandPhase.FlyingToLedge || _phase == HelpingHandPhase.WaitingAtLedge)
            ? Mathf.Max(0f, _waitExpiresAt - Time.unscaledTime)
            : 0f;
        public float CooldownRemainingSec => Mathf.Max(0f, _ledgeCooldownUntil - Time.unscaledTime);
        public float UnstickCooldownRemainingSec => Mathf.Max(0f, _unstickCooldownUntil - Time.unscaledTime);

        public int LedgeQuotaMax
        {
            get
            {
                if (_config == null || !_config.EnableHelpingHand.Value) return 0;
                CompanionBalanceRules rules = CompanionBalancePolicy.Resolve(_config);
                return rules.AllowHelpingHandLedge ? rules.HelpingHandLedgeQuotaPerSegment : 0;
            }
        }

        public int LedgeQuotaRemaining
        {
            get
            {
                if (_config == null || !_config.EnableHelpingHand.Value) return 0;
                CompanionBalanceRules rules = CompanionBalancePolicy.Resolve(_config);
                return GetRemainingLedgeQuota(rules);
            }
        }

        public string PhaseName
        {
            get
            {
                switch (_phase)
                {
                    case HelpingHandPhase.FlyingToLedge: return "flying";
                    case HelpingHandPhase.WaitingAtLedge: return "waiting";
                    case HelpingHandPhase.PullingPlayer: return "pulling";
                    case HelpingHandPhase.UnstickRescue: return "unsticking";
                    default: return "idle";
                }
            }
        }

        public Vector3 BodyTargetPos
        {
            get
            {
                if (_phase == HelpingHandPhase.UnstickRescue && _cachedLocal != null)
                {
                    Vector3 fwd = _cachedLocal.data != null && _cachedLocal.data.lookDirection_Flat.sqrMagnitude > 0.001f
                        ? _cachedLocal.data.lookDirection_Flat.normalized
                        : Vector3.forward;
                    return _cachedLocal.Head + fwd * 0.95f + Vector3.up * 0.25f;
                }
                return _activeLedge.CompanionHoverPos;
            }
        }

        public Vector3 BodyLookTargetPos => _cachedLocal != null ? _cachedLocal.Head : (_activeLedge.SurfacePos + Vector3.down * 1.2f);

        public void Initialize(CompanionConfig config, CompanionController controller, ManualLogSource log)
        {
            _config = config;
            _controller = controller;
            _log = log;
        }

        private void OnDestroy()
        {
            CleanupVisualsAndAnchor();
        }

        public void AbortForHigherPriority(string reason)
        {
            if (_phase != HelpingHandPhase.Idle)
            {
                _phase = HelpingHandPhase.Idle;
                CleanupVisualsAndAnchor();
                _log?.LogInfo($"[HelpingHand] 已中止当前拉手状态（原因：{reason}）。");
            }
        }

        public void OnCampfireLit(Campfire campfire)
        {
            if (campfire == null || campfire.forceLit) return;
            int id = campfire.GetInstanceID();
            if (id == _lastCampfireRefreshedId) return;
            _lastCampfireRefreshedId = id;
            RefreshSegmentQuota(fromCampfire: true);
        }

        private void RefreshSegmentQuota(bool fromCampfire)
        {
            bool hadUsed = _ledgeUsesInSegment > 0;
            _ledgeUsesInSegment = 0;
            _ledgeCooldownUntil = 0f;
            int seg = TryReadCurrentSegmentIndex();
            if (seg >= 0) _trackedSegmentIndex = seg;

            if (!hadUsed || _config == null || !_config.EnableHelpingHand.Value)
                return;

            CompanionBalanceRules rules = CompanionBalancePolicy.Resolve(_config);
            if (!rules.AllowHelpingHandLedge || rules.HelpingHandLedgeQuotaPerSegment <= 0)
                return;

            int max = rules.HelpingHandLedgeQuotaPerSegment;
            if (fromCampfire)
            {
                _controller?.RescueDirector?.ShowSubtleBanner(
                    Loc.F("拉一把次数已恢复 ({0}/{0})", "Helping Hand restored ({0}/{0})", max),
                    2.5f);
            }
            string summary = fromCampfire
                ? $"营地篝火已点亮，拉一把配额已刷新（{max}/{max}）。"
                : $"已进入新区域，拉一把配额已刷新（{max}/{max}）。";
            EmitOutcome("quota_refreshed", summary);
            _log?.LogInfo($"[HelpingHand] {summary}");
        }

        private int GetRemainingLedgeQuota(CompanionBalanceRules rules)
        {
            if (!rules.AllowHelpingHandLedge) return 0;
            if (rules.HelpingHandLedgeQuotaPerSegment < 0) return -1;
            return Mathf.Max(0, rules.HelpingHandLedgeQuotaPerSegment - _ledgeUsesInSegment);
        }

        private bool HasLedgeQuotaAvailable(CompanionBalanceRules rules)
        {
            if (!rules.AllowHelpingHandLedge) return false;
            return rules.HelpingHandLedgeQuotaPerSegment < 0 || _ledgeUsesInSegment < rules.HelpingHandLedgeQuotaPerSegment;
        }

        private string FormatQuotaSuffix(CompanionBalanceRules rules)
        {
            if (!rules.AllowHelpingHandLedge || rules.HelpingHandLedgeQuotaPerSegment <= 0)
                return string.Empty;
            int rem = GetRemainingLedgeQuota(rules);
            return $"本段余 {rem}/{rules.HelpingHandLedgeQuotaPerSegment} 次";
        }

        public bool TryStartSingleLendHand(
            Character local,
            Vector3? preferredLedgePos,
            float durationSec,
            bool byAi,
            out string feedback)
        {
            if (!ValidateCommonEntry(local, out CompanionBalanceRules rules, out feedback))
                return false;

            // 1) 优先处理玩家被蛛网 / 捕蝇草困住（独立冷却、不扣翻坎配额）
            if (IsPlayerTrapped(local, out string trapKind))
            {
                if (!rules.AllowHelpingHandUnstick)
                {
                    feedback = "当前模式已关闭陷阱脱困。";
                    return false;
                }
                if (UnstickCooldownRemainingSec > 0.1f)
                {
                    feedback = $"脱困冷却中（余 {UnstickCooldownRemainingSec:F0}s）。";
                    return false;
                }
                if (ShouldYieldToNearbyTeammate(local, rules, forUnstick: true, out string trapMateName, out float trapMateDist))
                {
                    feedback = $"多人平衡档已礼让：存活队友「{trapMateName}」距玩家 {trapMateDist:F1}m（脱困礼让半径 {rules.HelpingHandUnstickTeammateYieldMeters:F0}m）。";
                    return false;
                }

                BeginUnstickRescue(local, rules, trapKind, byAi, consumesEscort: false);
                feedback = $"玩家被{trapKind}束缚，已飞近执行脱困拉拽（冷却 {rules.HelpingHandUnstickCooldownSec:F0}s）。";
                return true;
            }

            // 2) 岩台翻坎门禁：策略、篝火配额、翻坎冷却、多人落单礼让
            if (!rules.AllowHelpingHandLedge)
            {
                feedback = "多人拉一把模式为「仅陷阱脱困」，当前不可执行岩台翻坎。";
                return false;
            }

            if (!HasLedgeQuotaAvailable(rules))
            {
                feedback = $"本段岩台拉一把配额已用尽（0/{rules.HelpingHandLedgeQuotaPerSegment}），需点亮下一处营地篝火刷新（被蛛网或捕蝇草困住仍可执行脱困）。";
                return false;
            }

            if (CooldownRemainingSec > 0.1f)
            {
                feedback = $"拉一把冷却中（余 {CooldownRemainingSec:F0}s）。";
                return false;
            }

            if (ShouldYieldToNearbyTeammate(local, rules, forUnstick: false, out string mateName, out float mateDist))
            {
                feedback = $"多人平衡档已礼让：存活队友「{mateName}」距玩家 {mateDist:F1}m（落单礼让半径 {rules.HelpingHandTeammateYieldMeters:F0}m）。";
                return false;
            }

            // 3) 基于实时原生攀爬物理极限探测真实可站立岩台
            ClimbReachAssessment reach = EvaluateReachWithCalibLog(local, rules);
            if (!TerrainScanner.TryFindNearbyHelpingLedge(
                    local,
                    preferredLedgePos,
                    reach,
                    strictAntiWaste: false,
                    out TerrainScanner.HelpingLedgeCandidate ledge,
                    out string rejectReason))
            {
                feedback = string.IsNullOrWhiteSpace(rejectReason)
                    ? $"单次守台上限内未探测到可见可站立岩台（玩家当前常规可爬约 {reach.RegularSoloClimbHeightMeters:F1}m、总可爬约 {reach.SoloClimbHeightMeters:F1}m，含拉一把可达约 {reach.MaxAssistedHeightMeters:F1}m，单次守台上限 {reach.EffectiveLedgeCapMeters:F1}m）。"
                    : rejectReason;
                return false;
            }

            float waitSec = Mathf.Clamp(durationSec <= 0.1f ? 22f : durationSec, 8f, 35f);
            BeginLedgeHelpingHand(local, rules, ledge, waitSec, byAi, consumesEscort: false);
            string quotaPart = FormatQuotaSuffix(rules);
            string quotaClause = string.IsNullOrEmpty(quotaPart) ? string.Empty : $"；{quotaPart}";
            feedback = $"已飞往玩家{ledge.Direction}上方岩台（高出约 {ledge.HeightAboveCenter:F1}m，坡度 {ledge.SlopeDeg:F0}°；玩家当前常规可爬约 {reach.RegularSoloClimbHeightMeters:F1}m、总可爬约 {reach.SoloClimbHeightMeters:F1}m，含拉一把可达约 {reach.MaxAssistedHeightMeters:F1}m，单次守台上限 {reach.EffectiveLedgeCapMeters:F1}m{quotaClause}），伸手守台 {waitSec:F0}s（触发半径 {rules.HelpingHandPullRangeMeters:F1}m）。";
            return true;
        }

        public bool TryStartEscortClimb(
            Character local,
            float? requestedDurationSec,
            bool byAi,
            out string feedback)
        {
            if (!ValidateCommonEntry(local, out CompanionBalanceRules rules, out feedback))
                return false;

            if (!rules.AllowHelpingHandLedge || rules.HelpingHandEscortMaxUses <= 0)
            {
                feedback = "当前模式不可开启岩台攀爬护航（多人模式为仅陷阱脱困或已关闭）。";
                return false;
            }

            int remainingQuota = GetRemainingLedgeQuota(rules);
            if (rules.HelpingHandLedgeQuotaPerSegment > 0 && remainingQuota <= 0)
            {
                feedback = $"本段岩台拉一把配额已用尽（0/{rules.HelpingHandLedgeQuotaPerSegment}），需点亮下一处营地篝火刷新。";
                return false;
            }

            float maxSec = rules.HelpingHandEscortMaxSec;
            int maxUses = rules.HelpingHandLedgeQuotaPerSegment > 0
                ? Mathf.Min(rules.HelpingHandEscortMaxUses, remainingQuota)
                : rules.HelpingHandEscortMaxUses;
            float sec = requestedDurationSec.HasValue && requestedDurationSec.Value > 0.5f
                ? Mathf.Clamp(requestedDurationSec.Value, 15f, maxSec)
                : maxSec;

            _escortActive = true;
            _escortRemainingUses = maxUses;
            _escortExpiresAt = Time.unscaledTime + sec;

            // 若开启瞬间玩家已处于被困或攀爬接近物理极限且上方有岩台，立即启动第一拉
            bool immediateStarted = false;
            if (_phase == HelpingHandPhase.Idle)
            {
                if (IsPlayerTrapped(local, out string trapKind) &&
                    rules.AllowHelpingHandUnstick &&
                    UnstickCooldownRemainingSec <= 0.1f &&
                    !ShouldYieldToNearbyTeammate(local, rules, forUnstick: true, out _, out _))
                {
                    BeginUnstickRescue(local, rules, trapKind, byAi, consumesEscort: false);
                    immediateStarted = true;
                }
                else if (local.data.isClimbing && !local.data.isGrounded &&
                         CooldownRemainingSec <= 0.1f &&
                         HasLedgeQuotaAvailable(rules) &&
                         !ShouldYieldToNearbyTeammate(local, rules, forUnstick: false, out _, out _))
                {
                    ClimbReachAssessment reach = EvaluateReachWithCalibLog(local, rules);
                    if (TerrainScanner.TryFindNearbyHelpingLedge(local, null, reach, strictAntiWaste: true, out var ledge, out _) &&
                        ShouldOfferAssistForLedge(local, reach, ledge, isAutoEscort: true))
                    {
                        BeginLedgeHelpingHand(local, rules, ledge, 20f, byAi, consumesEscort: true);
                        immediateStarted = true;
                    }
                }
            }

            string quotaPart = FormatQuotaSuffix(rules);
            string quotaClause = string.IsNullOrEmpty(quotaPart) ? string.Empty : $"，{quotaPart}";
            feedback = immediateStarted
                ? $"已开启攀爬护航（限时 {sec:F0}s，本轮上限 {maxUses} 次，冷却 {rules.HelpingHandCooldownSec:F0}s/次{quotaClause}），已就位。"
                : $"已开启攀爬护航（限时 {sec:F0}s，本轮上限 {maxUses} 次，冷却 {rules.HelpingHandCooldownSec:F0}s/次{quotaClause}）。";
            return true;
        }

        public bool TryCancelHelpingHand(bool byAi, out string feedback)
        {
            bool hadActive = _phase != HelpingHandPhase.Idle || IsEscortActive;
            _escortActive = false;
            _escortRemainingUses = 0;
            _escortExpiresAt = 0f;

            if (_phase != HelpingHandPhase.Idle)
            {
                _phase = HelpingHandPhase.Idle;
                CleanupVisualsAndAnchor();
                _controller?.OnHelpingHandFinished();
            }

            if (hadActive)
            {
                EmitOutcome("cancelled", "已收手并关闭攀爬护航。");
                feedback = "已收手并关闭攀爬护航。";
                return true;
            }

            feedback = "当前未处于伸手或护航状态。";
            return true;
        }

        public void Tick(Character local, Camera mainCam, bool bridgeOnline, float dt)
        {
            _cachedLocal = local;
            if (_config == null || local == null || local.data == null)
            {
                AbortForHigherPriority("角色不可用");
                return;
            }

            SyncRunReset(local);

            if (!_config.EnableHelpingHand.Value ||
                local.inAirport ||
                local.data.dead ||
                local.data.passedOut ||
                local.data.fullyPassedOut ||
                (_controller != null && (_controller.MergedWithPlayer || _controller.IsMasterDisabled)))
            {
                if (_phase != HelpingHandPhase.Idle)
                {
                    _phase = HelpingHandPhase.Idle;
                    CleanupVisualsAndAnchor();
                    _controller?.OnHelpingHandFinished();
                }
                if (local.inAirport || local.data.dead)
                {
                    _escortActive = false;
                    _escortRemainingUses = 0;
                }
                return;
            }

            if (_controller != null &&
                (_controller.InteractionState == CompanionInteractionState.GripRescue ||
                 _controller.InteractionState == CompanionInteractionState.StunnedPhysics))
            {
                AbortForHigherPriority("更高优先级状态接管");
                return;
            }

            float now = Time.unscaledTime;

            // 护航到期自动回落
            if (_escortActive && (now >= _escortExpiresAt || _escortRemainingUses <= 0))
            {
                _escortActive = false;
                _escortRemainingUses = 0;
                _escortExpiresAt = 0f;
                EmitOutcome("escort_expired", "攀爬护航已到期关闭。");
            }

            CompanionBalanceRules rules = CompanionBalancePolicy.Resolve(_config);
            if (!rules.AllowHelpingHand)
            {
                _escortActive = false;
                _escortRemainingUses = 0;
                if (_phase != HelpingHandPhase.Idle)
                {
                    _phase = HelpingHandPhase.Idle;
                    CleanupVisualsAndAnchor();
                    _controller?.OnHelpingHandFinished();
                }
                return;
            }

            if (!rules.AllowHelpingHandLedge)
            {
                if (_escortActive)
                {
                    _escortActive = false;
                    _escortRemainingUses = 0;
                }
                if (_phase == HelpingHandPhase.FlyingToLedge || _phase == HelpingHandPhase.WaitingAtLedge)
                {
                    _phase = HelpingHandPhase.Idle;
                    CleanupVisualsAndAnchor();
                    _controller?.OnHelpingHandFinished();
                }
            }
            else if (_escortActive && rules.HelpingHandLedgeQuotaPerSegment > 0)
            {
                int rem = GetRemainingLedgeQuota(rules);
                if (rem <= 0)
                {
                    _escortActive = false;
                    _escortRemainingUses = 0;
                    _escortExpiresAt = 0f;
                    EmitOutcome("escort_expired", "本段拉一把配额已耗尽，攀爬护航已关闭。");
                }
                else if (_escortRemainingUses > rem)
                {
                    _escortRemainingUses = rem;
                }
            }

            // 1) 监测被困（蛛网 / 捕蝇草）与岩台机会
            TickOpportunityAndAutoTriggers(local, rules, bridgeOnline, now);

            // 2) 驱动活跃态视觉与超时管理
            if (_phase != HelpingHandPhase.Idle)
            {
                TickActivePhaseVisuals(local, mainCam, now, dt);
            }
        }

        private void FixedUpdate()
        {
            if (_phase == HelpingHandPhase.Idle) return;
            Character local = _cachedLocal;
            if (local == null || local.data == null || local.inAirport || local.data.dead || local.data.passedOut || local.data.fullyPassedOut)
                return;
            if (_controller == null || _controller.MergedWithPlayer || _controller.IsMasterDisabled)
                return;

            float now = Time.unscaledTime;

            if (_phase == HelpingHandPhase.UnstickRescue)
            {
                FixedTickUnstickRescue(local, now);
                return;
            }

            if (_phase == HelpingHandPhase.WaitingAtLedge || _phase == HelpingHandPhase.PullingPlayer)
            {
                FixedTickLedgeGrab(local, now);
            }
        }

        private void TickOpportunityAndAutoTriggers(Character local, CompanionBalanceRules rules, bool bridgeOnline, float now)
        {
            bool trapped = IsPlayerTrapped(local, out string trapKind);
            bool newlyTrapped = trapped && !_wasPlayerTrapped;
            _wasPlayerTrapped = trapped;

            bool allowLocalAuto = bridgeOnline
                ? IsEscortActive
                : (_config.OfflineAutoHelpingHand.Value && rules.AllowHelpingHand);

            // A) 蛛网 / 捕蝇草被困监测（独立冷却、不扣翻坎配额）
            if (trapped && rules.AllowHelpingHandUnstick && _phase == HelpingHandPhase.Idle && UnstickCooldownRemainingSec <= 0.1f)
            {
                bool yieldMate = ShouldYieldToNearbyTeammate(local, rules, forUnstick: true, out _, out _);
                if (!yieldMate)
                {
                    if (allowLocalAuto)
                    {
                        BeginUnstickRescue(local, rules, trapKind, byAi: false, consumesEscort: false);
                        return;
                    }
                    else if (bridgeOnline && (newlyTrapped || (now - _lastTrappedAlertAt) >= TrappedAlertDebounceSec))
                    {
                        _lastTrappedAlertAt = now;
                        string msg = $"玩家被{trapKind}束缚（海拔 {local.Center.y:F1}m；未开启护航，当前未出手）。";
                        OnHelpingHandEvent?.Invoke("player_trapped", "high", msg, new Dictionary<string, object>
                        {
                            { "trapKind", trapKind },
                            { "altitudeMeters", Math.Round(local.Center.y, 1) },
                            { "canLendHand", true }
                        });
                    }
                }
            }

            // B) 攀爬近岩台机会探测（0.25s 周期；若模式禁用或本段翻坎配额已耗尽则直接停扫省流）
            if (_phase != HelpingHandPhase.Idle) return;
            if (!rules.AllowHelpingHandLedge || !HasLedgeQuotaAvailable(rules)) return;
            if (now - _lastScanAt < ScanIntervalSec) return;
            _lastScanAt = now;

            if (CooldownRemainingSec > 0.1f || now < _playerEscapeBlockUntil) return;

            bool isWallClimbing = local.data.isClimbing && !local.data.isGrounded && local.data.currentClimbHandle == null;
            if (!isWallClimbing) return;

            if (ShouldYieldToNearbyTeammate(local, rules, forUnstick: false, out _, out _)) return;

            ClimbReachAssessment reach = EvaluateReachWithCalibLog(local, rules);
            if (!TerrainScanner.TryFindNearbyHelpingLedge(
                    local,
                    null,
                    reach,
                    strictAntiWaste: true,
                    out TerrainScanner.HelpingLedgeCandidate ledge,
                    out _))
            {
                return;
            }

            if (!ShouldOfferAssistForLedge(local, reach, ledge, isAutoEscort: allowLocalAuto))
            {
                return;
            }

            if (allowLocalAuto)
            {
                BeginLedgeHelpingHand(local, rules, ledge, 18f, byAi: false, consumesEscort: bridgeOnline && IsEscortActive);
                return;
            }

            // 在线且未开启护航：仅报客观事实，不主动出手
            if (bridgeOnline && (now - _lastOpportunityAlertAt) >= OpportunityDebounceSec)
            {
                _lastOpportunityAlertAt = now;
                int stamPct = Mathf.RoundToInt(Mathf.Clamp01(local.data.TotalStamina) * 100f);
                string quotaPart = FormatQuotaSuffix(rules);
                string quotaClause = string.IsNullOrEmpty(quotaPart) ? string.Empty : $"；{quotaPart}";
                string msg = $"玩家攀爬中余体 {stamPct}%（常规可爬约 {reach.RegularSoloClimbHeightMeters:F1}m、总可爬约 {reach.SoloClimbHeightMeters:F1}m，含拉一把可达约 {reach.MaxAssistedHeightMeters:F1}m），{ledge.Direction}上方 {ledge.HeightAboveCenter:F1}m 有可见可站立岩台（坡度 {ledge.SlopeDeg:F0}°{quotaClause}；未开启护航，当前未出手）。";
                var payload = new Dictionary<string, object>
                {
                    { "staminaPct", stamPct },
                    { "regularSoloClimbHeightMeters", reach.RegularSoloClimbHeightMeters },
                    { "soloClimbHeightMeters", reach.SoloClimbHeightMeters },
                    { "maxAssistedHeightMeters", reach.MaxAssistedHeightMeters },
                    { "heightGainMeters", ledge.HeightAboveCenter },
                    { "horizontalMeters", ledge.HorizontalMeters },
                    { "slopeDeg", ledge.SlopeDeg },
                    { "direction", ledge.Direction }
                };
                if (rules.HelpingHandLedgeQuotaPerSegment > 0)
                {
                    payload["quotaRemaining"] = GetRemainingLedgeQuota(rules);
                    payload["quotaMax"] = rules.HelpingHandLedgeQuotaPerSegment;
                }
                OnHelpingHandEvent?.Invoke("ledge_hand_opportunity", "normal", msg, payload);
            }
        }

        private ClimbReachAssessment EvaluateReachWithCalibLog(Character local, CompanionBalanceRules rules)
        {
            ClimbReachAssessment reach = ClimbReachEstimator.Evaluate(local, rules.HelpingHandAssistGainMeters);
            if (!_loggedLiveClimbPhysicsOnce && local != null && local.refs != null && local.refs.climbing != null)
            {
                _loggedLiveClimbPhysicsOnce = true;
                _log?.LogInfo(
                    $"[ClimbReach] 活体原生攀爬参数已校准：climbSpeed={reach.ClimbSpeed:F2}, speedMod={reach.ClimbSpeedMod:F2}, maxStamUsage={reach.MaxStaminaUsage:F3}, ascentMul={reach.AscentClimbStaminaMultiplier:F2}x -> metersPerFullStam={reach.MetersPerFullStamina:F2}m, assistGain={reach.PullAssistHeightGainMeters:F2}m, regSolo={reach.RegularSoloClimbHeightMeters:F1}m, totalSolo={reach.SoloClimbHeightMeters:F1}m, maxAssisted={reach.MaxAssistedHeightMeters:F1}m, scoutCap={reach.EffectiveLedgeCapMeters:F1}m");
            }
            return reach;
        }

        private static bool ShouldOfferAssistForLedge(
            Character local,
            ClimbReachAssessment reach,
            TerrainScanner.HelpingLedgeCandidate ledge,
            bool isAutoEscort)
        {
            // 1) 岩台逼近或超出玩家常规体力极限（拉一把可刚好省下额外体力，或救急翻过最后一段坎）
            float regSolo = reach.RegularSoloClimbHeightMeters > 0.1f ? reach.RegularSoloClimbHeightMeters : reach.SoloClimbHeightMeters;
            bool nearSoloLimit = ledge.HeightAboveCenter >= regSolo * (isAutoEscort ? 0.65f : 0.75f);

            // 2) 或者玩家剩余体力相对自身当前体力上限（扣除伤病/负重）已经过半以下，且上方岩台值得拉一把
            float cap = Mathf.Max(0.22f, reach.MaxStaminaCap);
            float stamRatio = local.data.TotalStamina / cap;
            float ratioLimit = isAutoEscort ? EscortAutoStaminaRatioThreshold : OpportunityStaminaRatioThreshold;
            bool lowRelativeStam = stamRatio <= ratioLimit && ledge.HeightAboveCenter >= reach.PreferredMinHeightMeters * 0.75f;

            return nearSoloLimit || lowRelativeStam;
        }

        private void BeginLedgeHelpingHand(
            Character local,
            CompanionBalanceRules rules,
            TerrainScanner.HelpingLedgeCandidate ledge,
            float waitDurationSec,
            bool byAi,
            bool consumesEscort)
        {
            _activeLedge = ledge;
            _activePullForce = rules.HelpingHandPullForce;
            _activePullRangeMeters = Mathf.Clamp(rules.HelpingHandPullRangeMeters, 2.6f, 4.0f);
            _activeMaxPullDurationSec = Mathf.Clamp(rules.HelpingHandMaxPullDurationSec, 1.4f, 3.0f);
            _currentSessionByAi = byAi;
            _currentSessionConsumesEscort = consumesEscort;
            _phaseStartedAt = Time.unscaledTime;
            _waitExpiresAt = Time.unscaledTime + Mathf.Clamp(waitDurationSec, 6f, 35f);
            _pullStartedAt = 0f;
            _phase = HelpingHandPhase.FlyingToLedge;

            EnsureGrabPointAndVisual(local);
            _controller?.EnterHelpingHandState();
            _controller?.SetExpressionTimed("happy", Mathf.Min(6f, waitDurationSec), playVfx: false);

            if (!byAi && _controller != null && !_controller.IsBridgeOnline && _config.EnableOfflineBubbles.Value)
            {
                _controller.ShowRescueBubble(Loc.T("我上台拉你一把！", "I've got you from up here!"), "happy");
            }
            _log?.LogInfo($"[HelpingHand] 飞往真实岩台伸手：dir={ledge.Direction}, dy={ledge.HeightAboveCenter:F2}m, slope={ledge.SlopeDeg:F0}°, force={_activePullForce:F0}, range={_activePullRangeMeters:F1}m, escort={consumesEscort}");
        }

        private void BeginUnstickRescue(
            Character local,
            CompanionBalanceRules rules,
            string trapKind,
            bool byAi,
            bool consumesEscort)
        {
            _activeTrapKind = trapKind;
            _activePullForce = Mathf.Max(55f, rules.HelpingHandPullForce * 0.9f);
            _currentSessionByAi = byAi;
            _currentSessionConsumesEscort = consumesEscort;
            _phaseStartedAt = Time.unscaledTime;
            _pullStartedAt = 0f;
            _unstickApplied = false;
            Vector3 flatFwd = local.data != null && local.data.lookDirection_Flat.sqrMagnitude > 0.001f
                ? local.data.lookDirection_Flat.normalized
                : Vector3.forward;
            _unstickPullAnchor = local.Center + Vector3.up * 0.85f + flatFwd * 0.65f;
            _activeLedge = new TerrainScanner.HelpingLedgeCandidate
            {
                SurfacePos = local.Center,
                SurfaceNormal = Vector3.up,
                CompanionHoverPos = local.Head + flatFwd * 0.95f + Vector3.up * 0.25f,
                GrabPointPos = _unstickPullAnchor,
                HandVisualPos = local.Head + flatFwd * 0.65f
            };
            _phase = HelpingHandPhase.UnstickRescue;

            EnsureGrabPointAndVisual(local);
            _controller?.EnterHelpingHandState();
            _controller?.SetExpressionTimed("worried", 3.5f, playVfx: true);

            if (!byAi && _controller != null && !_controller.IsBridgeOnline && _config.EnableOfflineBubbles.Value)
            {
                _controller.ShowRescueBubble(
                    Loc.F("别慌，我把你从{0}里拽出来！", "Hold on, pulling you out of the {0}!", LocalizeTrapKind(trapKind)),
                    "worried");
            }
            _log?.LogInfo($"[HelpingHand] 启动脱困救援：trap={trapKind}, escort={consumesEscort}");
        }

        private void TickActivePhaseVisuals(Character local, Camera mainCam, float now, float dt)
        {
            if (_phase == HelpingHandPhase.FlyingToLedge)
            {
                float distToLedge = _controller != null
                    ? Vector3.Distance(_controller.transform.position, _activeLedge.CompanionHoverPos)
                    : 0f;
                if (distToLedge <= 0.72f || (now - _phaseStartedAt) >= 1.35f)
                {
                    _phase = HelpingHandPhase.WaitingAtLedge;
                }
            }

            if ((_phase == HelpingHandPhase.FlyingToLedge || _phase == HelpingHandPhase.WaitingAtLedge) && now >= _waitExpiresAt)
            {
                FinishWithoutPull("timeout", "岩台守台超时，已收手。");
                return;
            }

            // 玩家已经彻底远离或高出该岩台 2.5m 以上时自动收手
            if ((_phase == HelpingHandPhase.FlyingToLedge || _phase == HelpingHandPhase.WaitingAtLedge))
            {
                float distPlayerToLedge = Vector3.Distance(local.Center, _activeLedge.GrabPointPos);
                bool playerClimbedPast = local.data.isGrounded && local.Center.y >= _activeLedge.SurfacePos.y + 0.55f && distPlayerToLedge <= 2.4f;
                if (playerClimbedPast)
                {
                    FinishWithoutPull("player_self_topped", "玩家已自行上台，已收手。");
                    return;
                }
                if (distPlayerToLedge > 16.0f)
                {
                    FinishWithoutPull("player_moved_away", "玩家离开岩台区域，已收手。");
                    return;
                }
            }

            // 更新原生柔和光手姿态与颜色
            if (_handRootGo != null)
            {
                bool showHand = _phase != HelpingHandPhase.FlyingToLedge || (now - _phaseStartedAt) >= 0.25f;
                if (_handRootGo.activeSelf != showHand) _handRootGo.SetActive(showHand);

                if (showHand)
                {
                    Vector3 handPos = _phase == HelpingHandPhase.UnstickRescue
                        ? Vector3.Lerp(_controller.transform.position, local.Head, 0.45f)
                        : _activeLedge.HandVisualPos;
                    _handRootGo.transform.position = handPos;

                    // +Z 远离玩家，-Z 掌心朝向玩家（对齐 NativeGoldenGripVisual 原生朝向）
                    Vector3 away = handPos - local.Center;
                    away.y = 0f;
                    if (away.sqrMagnitude < 0.001f) away = Vector3.forward;
                    _handRootGo.transform.rotation = Quaternion.LookRotation(away.normalized, Vector3.up);

                    Color tint = _controller != null ? _controller.CurrentBaseColor : new Color(0.55f, 0.84f, 0.98f, 1f);
                    _handVisual?.UpdateFriendlyVisual(tint, IsActivelyPulling, now, dt);
                }
            }
        }

        private void FixedTickLedgeGrab(Character local, float now)
        {
            if (_grabPointGo == null || local.refs == null || local.refs.grabbing == null)
                return;

            _grabPointGo.transform.position = _activeLedge.GrabPointPos;

            // 1) 玩家主动按跳或拉起中途松开攀爬键：立即挣脱放行，绝不强拽偏线！
            bool jumpPressed = local.input != null && local.input.jumpWasPressed;
            if (_phase == HelpingHandPhase.PullingPlayer)
            {
                if (jumpPressed)
                {
                    _playerEscapeBlockUntil = now + PlayerEscapeRegrabBlockSec;
                    FinishWithoutPull("player_escaped", "玩家起跳脱离，已松手。");
                    return;
                }

                float elapsed = now - _pullStartedAt;
                float distToGrab = Vector3.Distance(local.Center, _activeLedge.GrabPointPos);
                if (local.data.isGrounded || distToGrab <= PullArrivalDistanceMeters || elapsed >= _activeMaxPullDurationSec)
                {
                    CompleteSuccessfulPull(local, isUnstick: false);
                    return;
                }

                // 注意：拉过岩台顶沿瞬间原版 CharacterClimbing.SampleWall 会因上方无墙体而自动调用 StopClimbingRpc 离壁翻坎，
                // 绝不能仅因 !isClimbing 就误判玩家放弃而中途撒手！仅在玩家显式按下跳跃键时主动挣脱，其余情况拉上台面落地为止。
                // 严格对齐原版 Peak.EnviroHelpingHand：每物理帧调用 EnviroGrab
                local.refs.grabbing.EnviroGrab(_grabPointGo, _activePullForce);
                return;
            }

            // 2) WaitingAtLedge：免按键原版同款接手检测
            if (now < _playerEscapeBlockUntil || jumpPressed) return;
            if (!local.data.isClimbing || local.data.isGrounded) return;

            float dist = Vector3.Distance(local.Center, _activeLedge.GrabPointPos);
            if (dist > _activePullRangeMeters) return;

            if (!CharacterGrabbing.TargetCanBeHelped(local, _activeLedge.GrabPointPos - Vector3.up * 1.1f))
                return;

            // 方向校验：确保玩家不是背对着这个岩台在爬另一面墙（近距离正下方 <= 2.1m 时豁免）
            if (dist > 2.1f)
            {
                Vector3 toLedgeFlat = _activeLedge.SurfacePos - local.Center;
                toLedgeFlat.y = 0f;
                Vector3 lookFlat = local.data.lookDirection_Flat;
                lookFlat.y = 0f;
                if (toLedgeFlat.sqrMagnitude > 0.01f && lookFlat.sqrMagnitude > 0.01f)
                {
                    if (Vector3.Dot(toLedgeFlat.normalized, lookFlat.normalized) < -0.15f)
                        return;
                }
            }

            _phase = HelpingHandPhase.PullingPlayer;
            _pullStartedAt = now;
            _controller?.TriggerEmote("hop", 0.55f, 0.5f);
            local.refs.grabbing.EnviroGrab(_grabPointGo, _activePullForce);
        }

        private void FixedTickUnstickRescue(Character local, float now)
        {
            if (_grabPointGo == null || local.refs == null || local.refs.grabbing == null)
            {
                FinishWithoutPull("missing_refs", "脱困救援引用不可用，已中止。");
                return;
            }

            float distToPlayer = _controller != null
                ? Vector3.Distance(_controller.transform.position, local.Head)
                : 0f;

            if (!_unstickApplied)
            {
                if (distToPlayer > 2.0f && (now - _phaseStartedAt) < 0.85f)
                    return;

                _unstickApplied = true;
                _pullStartedAt = now;

                try
                {
                    if (local.IsStuck())
                    {
                        UnStickMethod?.Invoke(local, null);
                    }
                }
                catch { }

                try
                {
                    if (local.refs.afflictions != null)
                    {
                        local.refs.afflictions.SubtractStatus(CharacterAfflictions.STATUSTYPE.Web, 1f);
                        local.refs.afflictions.SubtractStatus(CharacterAfflictions.STATUSTYPE.FlyTrap, 1f);
                    }
                }
                catch { }

                _controller?.TriggerEmote("cheer", 0.65f, 0.6f);
            }

            _grabPointGo.transform.position = _unstickPullAnchor;
            local.refs.grabbing.EnviroGrab(_grabPointGo, _activePullForce);

            if ((now - _pullStartedAt) >= UnstickPullDurationSec)
            {
                CompleteSuccessfulPull(local, isUnstick: true);
            }
        }

        private void CompleteSuccessfulPull(Character local, bool isUnstick)
        {
            CompanionBalanceRules rules = CompanionBalancePolicy.Resolve(_config);
            _phase = HelpingHandPhase.Idle;
            CleanupVisualsAndAnchor();
            _controller?.OnHelpingHandFinished();
            _controller?.SetExpressionTimed("happy", 3.2f, playVfx: true);

            if (isUnstick)
            {
                _unstickCooldownUntil = Time.unscaledTime + rules.HelpingHandUnstickCooldownSec;
                string unstickSummary = $"已将玩家从{_activeTrapKind}拉出（脱困冷却 {rules.HelpingHandUnstickCooldownSec:F0}s）。";
                EmitOutcome("unstick_success", unstickSummary);
                _log?.LogInfo($"[HelpingHand] {unstickSummary}");
                return;
            }

            _ledgeUsesInSegment++;
            _ledgeCooldownUntil = Time.unscaledTime + rules.HelpingHandCooldownSec;

            string escortNote = string.Empty;
            if (_escortActive)
            {
                if (_currentSessionConsumesEscort)
                {
                    _escortRemainingUses = Mathf.Max(0, _escortRemainingUses - 1);
                }
                if (rules.HelpingHandLedgeQuotaPerSegment > 0)
                {
                    _escortRemainingUses = Mathf.Min(_escortRemainingUses, GetRemainingLedgeQuota(rules));
                }

                if (_escortRemainingUses <= 0)
                {
                    _escortActive = false;
                    _escortExpiresAt = 0f;
                    escortNote = "，护航次数已用尽并关闭";
                }
                else
                {
                    escortNote = $"，护航余 {_escortRemainingUses} 次";
                }
            }

            string quotaPart = FormatQuotaSuffix(rules);
            string quotaNote = string.IsNullOrEmpty(quotaPart) ? string.Empty : $"，{quotaPart}";
            string outcomeSummary =
                $"已将玩家拉上{_activeLedge.Direction}岩台（海拔 {local.Center.y:F1}m{quotaNote}，冷却 {rules.HelpingHandCooldownSec:F0}s{escortNote}）。";

            EmitOutcome("ledge_pull_success", outcomeSummary);
            _log?.LogInfo($"[HelpingHand] {outcomeSummary}");
        }

        private void FinishWithoutPull(string reasonCode, string summary)
        {
            _phase = HelpingHandPhase.Idle;
            CleanupVisualsAndAnchor();
            _controller?.OnHelpingHandFinished();
            EmitOutcome(reasonCode, summary);
            _log?.LogInfo($"[HelpingHand] {reasonCode}: {summary}");
        }

        private void EmitOutcome(string outcome, string summary)
        {
            if (_controller == null || !_controller.IsBridgeOnline) return;
            var payload = new Dictionary<string, object>
            {
                { "outcome", outcome },
                { "escortActive", IsEscortActive },
                { "escortRemainingUses", EscortRemainingUses },
                { "cooldownRemainingSec", Math.Round(CooldownRemainingSec, 1) }
            };
            int qMax = LedgeQuotaMax;
            if (qMax > 0)
            {
                payload["quotaRemaining"] = LedgeQuotaRemaining;
                payload["quotaMax"] = qMax;
            }
            OnHelpingHandEvent?.Invoke("helping_hand_outcome", "normal", summary, payload);
        }

        private bool ValidateCommonEntry(Character local, out CompanionBalanceRules rules, out string feedback)
        {
            rules = CompanionBalancePolicy.Resolve(_config);
            if (_config == null || !_config.EnableHelpingHand.Value)
            {
                feedback = "游戏内伴侣设置已关闭「拉一把」。";
                return false;
            }
            if (!rules.AllowHelpingHand)
            {
                feedback = $"当前处于「{CompanionBalancePolicy.FormatProfileDisplayName(rules.Profile)}」，拉一把不可用。";
                return false;
            }
            if (local == null || local.data == null || local.inAirport)
            {
                feedback = "当前在机场或未在局内，不可执行拉一把。";
                return false;
            }
            if (local.data.dead || local.data.passedOut || local.data.fullyPassedOut)
            {
                feedback = "玩家当前处于昏迷或阵亡状态，不可执行拉一把。";
                return false;
            }
            if (_controller != null && (_controller.MergedWithPlayer || _controller.IsMasterDisabled))
            {
                feedback = "当前处于融合隐身或禁用状态，不可执行拉一把。";
                return false;
            }
            if (_controller != null &&
                (_controller.InteractionState == CompanionInteractionState.GripRescue ||
                 _controller.InteractionState == CompanionInteractionState.StunnedPhysics))
            {
                feedback = "当前正在执行绝境抓手或处于眩晕状态，不可执行拉一把。";
                return false;
            }
            feedback = string.Empty;
            return true;
        }

        private static bool IsPlayerTrapped(Character local, out string trapKind)
        {
            trapKind = string.Empty;
            if (local == null || local.refs == null) return false;
            try
            {
                CharacterAfflictions aff = local.refs.afflictions;
                if (aff != null)
                {
                    if (aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.FlyTrap) > 0.05f)
                    {
                        trapKind = "捕蝇草";
                        return true;
                    }
                    if (aff.isWebbed || aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Web) > 0.05f)
                    {
                        trapKind = "蛛网";
                        return true;
                    }
                    if (aff.isStruggling)
                    {
                        trapKind = "束缚陷阱";
                        return true;
                    }
                }
                if (local.IsStuck())
                {
                    trapKind = "黏附束缚";
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static string LocalizeTrapKind(string trapKind)
        {
            switch (trapKind)
            {
                case "捕蝇草": return Loc.T("捕蝇草", "Fly Trap");
                case "蛛网": return Loc.T("蛛网", "Web");
                case "束缚陷阱": return Loc.T("束缚陷阱", "trap");
                case "黏附束缚": return Loc.T("黏附束缚", "sticky trap");
                default: return string.IsNullOrWhiteSpace(trapKind) ? Loc.T("陷阱", "trap") : trapKind;
            }
        }

        private static bool ShouldYieldToNearbyTeammate(
            Character local,
            CompanionBalanceRules rules,
            bool forUnstick,
            out string nearestName,
            out float nearestDist)
        {
            nearestName = string.Empty;
            nearestDist = float.MaxValue;
            float yieldLimit = forUnstick
                ? rules.HelpingHandUnstickTeammateYieldMeters
                : rules.HelpingHandTeammateYieldMeters;
            if (local == null || yieldLimit <= 0.1f)
                return false;

            float reachingBonus = forUnstick ? 2.0f : rules.HelpingHandReachingYieldBonusMeters;
            try
            {
                List<Character> chars = PlayerHandler.GetAllPlayerCharacters();
                if (chars == null || chars.Count <= 1) return false;

                for (int i = 0; i < chars.Count; i++)
                {
                    Character other = chars[i];
                    if (other == null || other == local || other.isBot || other.isScoutmaster || other.data == null)
                        continue;
                    if (other.data.dead || other.data.passedOut || other.data.fullyPassedOut)
                        continue;

                    float d = Vector3.Distance(local.Center, other.Center);
                    bool mateReaching = other.data.isReaching && d <= yieldLimit + reachingBonus;
                    if (d <= yieldLimit || mateReaching)
                    {
                        if (d < nearestDist)
                        {
                            nearestDist = d;
                            nearestName = !string.IsNullOrWhiteSpace(other.characterName) ? other.characterName : "队友";
                        }
                    }
                }
            }
            catch { }

            return !string.IsNullOrEmpty(nearestName);
        }

        private void EnsureGrabPointAndVisual(Character local)
        {
            if (_grabPointGo == null)
            {
                _grabPointGo = new GameObject("PeakCompanion_HelpingHandGrabPoint");
                DontDestroyOnLoad(_grabPointGo);
            }
            _grabPointGo.transform.position = _activeLedge.GrabPointPos;

            if (_handRootGo == null)
            {
                _handRootGo = new GameObject("PeakCompanion_HelpingHandVisualRoot");
                DontDestroyOnLoad(_handRootGo);
                _handVisual = new NativeGoldenGripVisual(_log);
                _handVisual.Build(_handRootGo.transform, local);
            }
            _handRootGo.transform.position = _activeLedge.HandVisualPos;
            _handRootGo.SetActive(true);
        }

        private void CleanupVisualsAndAnchor()
        {
            if (_handVisual != null)
            {
                _handVisual.Dispose();
                _handVisual = null;
            }
            if (_handRootGo != null)
            {
                Destroy(_handRootGo);
                _handRootGo = null;
            }
            if (_grabPointGo != null)
            {
                Destroy(_grabPointGo);
                _grabPointGo = null;
            }
        }

        private static int TryReadCurrentSegmentIndex()
        {
            try
            {
                if (MapHandler.Exists)
                {
                    return (int)MapHandler.CurrentSegmentNumber;
                }
            }
            catch { }
            return -1;
        }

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
                _phase = HelpingHandPhase.Idle;
                _escortActive = false;
                _escortRemainingUses = 0;
                _escortExpiresAt = 0f;
                _ledgeUsesInSegment = 0;
                _ledgeCooldownUntil = 0f;
                _unstickCooldownUntil = 0f;
                _playerEscapeBlockUntil = 0f;
                _lastCampfireRefreshedId = 0;
                _trackedSegmentIndex = inAirport ? -1 : TryReadCurrentSegmentIndex();
                _wasPlayerTrapped = false;
                CleanupVisualsAndAnchor();
            }
            else if (!inAirport)
            {
                int curSeg = TryReadCurrentSegmentIndex();
                if (curSeg >= 0)
                {
                    if (_trackedSegmentIndex < 0)
                    {
                        _trackedSegmentIndex = curSeg;
                    }
                    else if (curSeg > _trackedSegmentIndex)
                    {
                        // 兜底：跨入新地形段但未触发篝火回调时自动刷新翻坎配额
                        RefreshSegmentQuota(fromCampfire: false);
                    }
                }
            }
            _wasInAirport = inAirport;
        }
    }
}
