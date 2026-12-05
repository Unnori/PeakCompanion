using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace PeakCompanion.Core
{
    /// <summary>
    /// 《PEAK》玩家状态趋势与晕倒诊断单一真相分析器（供 StateSampler 与 CompanionRescueDirector 共享）：
    /// 1) 读透原版 0.025 (2.5%) 阶梯量化：合并 currentStatuses + currentIncrementalStatuses - currentDecrementalStatuses
    ///    得到连续有效状态，彻底消除阶梯间隙的 0%/s 假停滞与瞬时毛刺；
    /// 2) 零滞后短窗导数 + 晕倒瞬间硬清零窗口：彻底根治“踩火晕倒后立刻离开，旧 EMA 惯性仍误报 ↑+0.4%/s 恶化”的核心 Bug；
    /// 3) 直接对齐原版 CharacterAfflictions.LastAddedIncrementalStatus / LastAddedStatus 与 hot/poison/drowsy/sporesReductionCooldown
    ///    以及 CharacterHeatEmission (sinceAddedCold >= 3s) 冷却规则：
    ///    - 即使状态顶格（如 Hot=100% 仍在火堆上），只要 LastAddedIncrementalStatus 持续刷新就能识别真实恶化；
    ///    - 一旦离开伤害源进入原版冷却期，立即识别为 cooldown_pending（已离源·待自然回落）并给出准确的冷却倒计时与预计苏醒秒数。
    /// </summary>
    public sealed class StatusTrendAnalyzer
    {
        public static readonly StatusTrendAnalyzer Shared = new StatusTrendAnalyzer();

        private static readonly FieldInfo DecrementalStatusesField =
            typeof(CharacterAfflictions).GetField("currentDecrementalStatuses", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo ThornPopOutTimeField =
            typeof(ThornOnMe).GetField("popOutTime", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private struct ContinuousSample
        {
            public float GameTime;
            public float NonWeightStatusSum;
            public float TempSum;
            public float Cold;
            public float Hot;
            public float Poison;
            public float Drowsy;
            public float Thorns;
            public float Spores;
        }

        public struct SnapshotResult
        {
            public float StatusRatePerSec;
            public float TempRatePerSec;
            public float ColdRatePerSec;
            public float HotRatePerSec;
            public float PoisonRatePerSec;
            public float DrowsyRatePerSec;
            public float ThornsRatePerSec;
            public float SporesRatePerSec;
            public float WindowSpanSec;

            public bool AnyActiveHazard;
            public string RisingHazardText;
            public bool HasPendingCooldown;
            public float? CooldownRemainingSec;
            public float ExpectedAutoDecayRatePerSec;
            public float AutoDecayablePool;
        }

        private const int BufferCapacity = 24;
        private const float MinSampleIntervalSec = 0.16f;
        private const float TargetWindowSec = 0.95f;
        private const float MaxWindowSec = 1.65f;
        private const float ActiveHazardRecencySec = 0.85f;
        private const float PostCollapseGraceSec = 0.30f;

        private readonly ContinuousSample[] _ring = new ContinuousSample[BufferCapacity];
        private int _ringCount;
        private int _ringHead;

        private Character _trackedChar;
        private bool _wasCollapsed;
        private float _collapseStartedGameTime = -999f;
        private float _lastSampleGameTime = -999f;
        private int _lastSampledFrame = -1;
        private SnapshotResult _lastResult;

        public SnapshotResult LastResult => _lastResult;
        public float CollapseStartedGameTime => _collapseStartedGameTime;

        public void Reset()
        {
            _ringCount = 0;
            _ringHead = 0;
            _trackedChar = null;
            _wasCollapsed = false;
            _collapseStartedGameTime = -999f;
            _lastSampleGameTime = -999f;
            _lastSampledFrame = -1;
            _lastResult = default;
        }

        public SnapshotResult Sample(Character local)
        {
            if (local == null || local.data == null || local.refs == null || local.refs.afflictions == null)
            {
                Reset();
                return default;
            }

            int frame = Time.frameCount;
            if (frame == _lastSampledFrame && _trackedChar == local)
            {
                return _lastResult;
            }
            _lastSampledFrame = frame;

            float now = Time.time;
            if (_trackedChar != local || now < _lastSampleGameTime - 0.5f || local.inAirport || local.data.dead)
            {
                _ringCount = 0;
                _ringHead = 0;
                _trackedChar = local;
                _lastSampleGameTime = now;
                _wasCollapsed = false;
                _collapseStartedGameTime = -999f;
            }

            bool isCollapsed = (local.data.passedOut || local.data.fullyPassedOut || local.data.shouldPetrify) && !local.data.dead;
            if (isCollapsed && !_wasCollapsed)
            {
                // 晕倒瞬间硬清零采样窗口，严禁将倒地前踩火/坠落/中毒的上升惯性污染到倒地后的趋势判断！
                _ringCount = 0;
                _ringHead = 0;
                _collapseStartedGameTime = local.data.lastPassedOut > 0.01f && (now - local.data.lastPassedOut) <= 2.0f
                    ? local.data.lastPassedOut
                    : now;
            }
            else if (!isCollapsed && _wasCollapsed)
            {
                _ringCount = 0;
                _ringHead = 0;
                _collapseStartedGameTime = -999f;
            }
            _wasCollapsed = isCollapsed;

            CharacterAfflictions aff = local.refs.afflictions;
            float[] decArr = ReadDecrementalArray(aff);

            float effCold = SafeGetContinuous(aff, CharacterAfflictions.STATUSTYPE.Cold, decArr);
            float effHot = SafeGetContinuous(aff, CharacterAfflictions.STATUSTYPE.Hot, decArr);
            float effPoison = SafeGetContinuous(aff, CharacterAfflictions.STATUSTYPE.Poison, decArr);
            float effDrowsy = SafeGetContinuous(aff, CharacterAfflictions.STATUSTYPE.Drowsy, decArr);
            float effThorns = SafeGetContinuous(aff, CharacterAfflictions.STATUSTYPE.Thorns, decArr);
            float effSpores = SafeGetContinuous(aff, CharacterAfflictions.STATUSTYPE.Spores, decArr);
            float weightCur = SafeGetStatus(aff, CharacterAfflictions.STATUSTYPE.Weight);

            bool inFog = local.data.isInFog;
            bool willZombify = false;
            try { willZombify = aff.willZombify; } catch { }

            // 连续临时项总和（与原版可自愈集合对齐：Drowsy / Hot / Poison / Thorns / 非雾 Cold / 非尸变 Spores）
            float effTempSum = effDrowsy + effHot + effPoison + effThorns +
                               (inFog ? 0f : effCold) +
                               (!willZombify ? effSpores : 0f);

            // 连续非负重总负面状态和（剥离 Weight，避免 PassOutDone 丢背包瞬间的 -Weight 被误算为临时状态高速回落）
            float effNonWeightSum = Mathf.Max(0f, ComputeContinuousNonWeightSum(aff, decArr, weightCur));

            var curSample = new ContinuousSample
            {
                GameTime = now,
                NonWeightStatusSum = effNonWeightSum,
                TempSum = effTempSum,
                Cold = effCold,
                Hot = effHot,
                Poison = effPoison,
                Drowsy = effDrowsy,
                Thorns = effThorns,
                Spores = effSpores
            };

            if (_ringCount == 0 || (now - _lastSampleGameTime) >= MinSampleIntervalSec)
            {
                PushSample(curSample);
                _lastSampleGameTime = now;
            }

            // 选取 [0.35s, TargetWindowSec..MaxWindowSec] 内的最近锚点求无滞后真实斜率
            float statusRate = 0f;
            float tempRate = 0f;
            float coldRate = 0f;
            float hotRate = 0f;
            float poisonRate = 0f;
            float drowsyRate = 0f;
            float thornsRate = 0f;
            float sporesRate = 0f;
            float span = 0f;

            if (TryFindWindowAnchor(now, out ContinuousSample anchor, out span))
            {
                statusRate = (curSample.NonWeightStatusSum - anchor.NonWeightStatusSum) / span;
                tempRate = (curSample.TempSum - anchor.TempSum) / span;
                coldRate = (curSample.Cold - anchor.Cold) / span;
                hotRate = (curSample.Hot - anchor.Hot) / span;
                poisonRate = (curSample.Poison - anchor.Poison) / span;
                drowsyRate = (curSample.Drowsy - anchor.Drowsy) / span;
                thornsRate = (curSample.Thorns - anchor.Thorns) / span;
                sporesRate = (curSample.Spores - anchor.Spores) / span;
            }

            var risingParts = new List<string>(3);
            bool anyActiveHazard = false;

            EvaluateHazardChannel(
                aff, CharacterAfflictions.STATUSTYPE.Drowsy, "困倦", drowsyRate, span, now, isCollapsed,
                risingParts, ref anyActiveHazard, out bool drowsyActive);
            EvaluateHazardChannel(
                aff, CharacterAfflictions.STATUSTYPE.Cold, "冻伤", coldRate, span, now, isCollapsed,
                risingParts, ref anyActiveHazard, out bool coldActive);
            EvaluateHazardChannel(
                aff, CharacterAfflictions.STATUSTYPE.Hot, "过热", hotRate, span, now, isCollapsed,
                risingParts, ref anyActiveHazard, out bool hotActive);
            EvaluateHazardChannel(
                aff, CharacterAfflictions.STATUSTYPE.Poison, "中毒", poisonRate, span, now, isCollapsed,
                risingParts, ref anyActiveHazard, out bool poisonActive);
            EvaluateHazardChannel(
                aff, CharacterAfflictions.STATUSTYPE.Thorns, "荆棘", thornsRate, span, now, isCollapsed,
                risingParts, ref anyActiveHazard, out bool thornsActive);
            EvaluateHazardChannel(
                aff, CharacterAfflictions.STATUSTYPE.Spores, "孢子", sporesRate, span, now, isCollapsed,
                risingParts, ref anyActiveHazard, out bool sporesActive);

            // 检查原版自动消退冷却与可自动消退池（热/毒/困/非尸变孢子/非雾冷/自动脱落荆棘）
            float minCooldownLeft = float.MaxValue;
            bool hasPendingCooldown = false;
            float expectedDecayRate = 0f;
            float autoDecayablePool = 0f;

            InspectAutoDecayChannel(
                aff, CharacterAfflictions.STATUSTYPE.Hot, hotActive,
                aff.hotReductionCooldown, aff.hotReductionPerSecond, now,
                ref hasPendingCooldown, ref minCooldownLeft, ref expectedDecayRate, ref autoDecayablePool);

            InspectAutoDecayChannel(
                aff, CharacterAfflictions.STATUSTYPE.Poison, poisonActive,
                aff.poisonReductionCooldown, aff.poisonReductionPerSecond, now,
                ref hasPendingCooldown, ref minCooldownLeft, ref expectedDecayRate, ref autoDecayablePool);

            InspectAutoDecayChannel(
                aff, CharacterAfflictions.STATUSTYPE.Drowsy, drowsyActive,
                aff.drowsyReductionCooldown, aff.drowsyReductionPerSecond, now,
                ref hasPendingCooldown, ref minCooldownLeft, ref expectedDecayRate, ref autoDecayablePool);

            if (!willZombify)
            {
                InspectAutoDecayChannel(
                    aff, CharacterAfflictions.STATUSTYPE.Spores, sporesActive,
                    aff.sporesReductionCooldown, aff.sporesReductionPerSecond, now,
                    ref hasPendingCooldown, ref minCooldownLeft, ref expectedDecayRate, ref autoDecayablePool);
            }

            // 寒冷（非雾中）：原版 CharacterHeatEmission 在 sinceAddedCold >= 3.0s 后自动缓慢回暖
            float coldCur = SafeGetStatus(aff, CharacterAfflictions.STATUSTYPE.Cold);
            if (!inFog && !coldActive && coldCur > 0.004f)
            {
                float selfWarmRate = ResolveSelfWarmRatePerSec(local);
                if (selfWarmRate > 0.0001f)
                {
                    autoDecayablePool += coldCur;
                    expectedDecayRate += selfWarmRate;
                    float coldCdLeft = Mathf.Max(0f, 3.0f - Mathf.Max(0f, local.data.sinceAddedCold));
                    if (coldCdLeft > 0.08f)
                    {
                        hasPendingCooldown = true;
                        if (coldCdLeft < minCooldownLeft) minCooldownLeft = coldCdLeft;
                    }
                }
            }

            // 荆棘：原版 ThornOnMe.ShouldPopOut() 按 popOutTime 定时自动弹出
            float thornsCur = SafeGetStatus(aff, CharacterAfflictions.STATUSTYPE.Thorns);
            if (!thornsActive && thornsCur > 0.004f && aff.physicalThorns != null && aff.physicalThorns.Count > 0)
            {
                float soonestPop = float.MaxValue;
                bool anyAutoPop = false;
                for (int i = 0; i < aff.physicalThorns.Count; i++)
                {
                    ThornOnMe thorn = aff.physicalThorns[i];
                    if (thorn != null && thorn.stuckIn && thorn.popsOutAutomatically)
                    {
                        anyAutoPop = true;
                        float popOutTime = ReadThornPopOutTime(thorn);
                        if (popOutTime > 0f)
                        {
                            float rem = Mathf.Max(0f, popOutTime - now);
                            if (rem < soonestPop) soonestPop = rem;
                        }
                    }
                }
                if (anyAutoPop)
                {
                    autoDecayablePool += thornsCur;
                    if (soonestPop > 0.08f && soonestPop < 90f)
                    {
                        hasPendingCooldown = true;
                        if (soonestPop < minCooldownLeft) minCooldownLeft = soonestPop;
                    }
                }
            }

            _lastResult = new SnapshotResult
            {
                StatusRatePerSec = statusRate,
                TempRatePerSec = tempRate,
                ColdRatePerSec = coldRate,
                HotRatePerSec = hotRate,
                PoisonRatePerSec = poisonRate,
                DrowsyRatePerSec = drowsyRate,
                ThornsRatePerSec = thornsRate,
                SporesRatePerSec = sporesRate,
                WindowSpanSec = span,
                AnyActiveHazard = anyActiveHazard,
                RisingHazardText = risingParts.Count > 0 ? string.Join("、", risingParts) : string.Empty,
                HasPendingCooldown = hasPendingCooldown,
                CooldownRemainingSec = hasPendingCooldown && minCooldownLeft < 90f
                    ? (float?)Mathf.Max(0.1f, minCooldownLeft)
                    : null,
                ExpectedAutoDecayRatePerSec = expectedDecayRate,
                AutoDecayablePool = autoDecayablePool
            };
            return _lastResult;
        }

        public CollapseDiagnosisDto BuildCollapseDiagnosis(
            Character local,
            AfflictionSnapshot affSnap,
            float permanentSum,
            float tempSum)
        {
            SnapshotResult tr = Sample(local);

            bool hasMeaningfulTemp = FallLethalityEstimator.HasMeaningfulTempStatuses(local, true);
            bool nobodyAlive = FallLethalityEstimator.NobodyIsAlive(local, true);
            bool willZombify = local != null && local.refs != null && local.refs.afflictions != null && local.refs.afflictions.willZombify;
            bool shouldPetrify = local != null && local.data != null && local.data.shouldPetrify;
            bool fullyPassedOut = local != null && local.data != null && local.data.fullyPassedOut;
            float deathTimer = local != null && local.data != null ? Mathf.Clamp01(local.data.deathTimer) : 0f;
            float statusSum = affSnap != null
                ? affSnap.StatusSum
                : (local != null && local.refs != null && local.refs.afflictions != null ? local.refs.afflictions.statusSum : 0f);
            float weightVal = affSnap != null
                ? affSnap.Weight
                : (local != null && local.refs != null && local.refs.afflictions != null
                    ? SafeGetStatus(local.refs.afflictions, CharacterAfflictions.STATUSTYPE.Weight)
                    : 0f);
            float permWithoutWeight = Mathf.Max(0f, permanentSum - weightVal);

            // 防止 PassOutDone（1秒过渡后才执行 DropAllItems 丢弃背包负重）前的瞬间将“重伤+重负重”误判为永久真死
            bool isPermanentFatal =
                shouldPetrify ||
                willZombify ||
                (!hasMeaningfulTemp && (fullyPassedOut || permWithoutWeight >= 1.0f));

            float fullDurationSec = (isPermanentFatal && nobodyAlive) ? 10f : 60f;
            float remainingSec = Mathf.Max(0f, (1f - deathTimer) * fullDurationSec);

            // 晕倒后非恶化时，绝不把残余噪声正斜率标成上涨
            bool activelyWorsening = !isPermanentFatal && tr.AnyActiveHazard;
            bool activelyRecovering =
                !isPermanentFatal &&
                !activelyWorsening &&
                (statusSum < 1.0f || tr.TempRatePerSec <= -0.002f || (tr.StatusRatePerSec <= -0.0025f && tr.TempRatePerSec <= -0.0008f));
            bool cooldownPending =
                !isPermanentFatal &&
                !activelyWorsening &&
                !activelyRecovering &&
                tr.HasPendingCooldown &&
                (statusSum - tr.AutoDecayablePool) < 0.999f;

            string tempTrend;
            string statusTrend;
            string kind;
            if (isPermanentFatal)
            {
                kind = "permanent_fatal";
                tempTrend = tr.TempRatePerSec <= -0.0025f ? "falling" : (tr.AnyActiveHazard ? "rising" : "stable");
                statusTrend = tr.StatusRatePerSec <= -0.0025f ? "falling" : (tr.AnyActiveHazard ? "rising" : "stable");
            }
            else if (activelyWorsening)
            {
                kind = "hazard_worsening";
                tempTrend = "rising";
                statusTrend = "rising";
            }
            else if (activelyRecovering)
            {
                kind = "recovering";
                tempTrend = "falling";
                statusTrend = "falling";
            }
            else if (cooldownPending)
            {
                kind = "cooldown_pending";
                tempTrend = "stable";
                statusTrend = "stable";
            }
            else
            {
                kind = "stalled";
                tempTrend = "stable";
                statusTrend = "stable";
            }

            float unpassoutFloorSec = 0f;
            if (local != null && local.data != null && local.data.lastPassedOut > 0.01f)
            {
                unpassoutFloorSec = Mathf.Max(0f, 3.0f - Mathf.Max(0f, Time.time - local.data.lastPassedOut));
            }

            float? estRecoverSec = null;
            if (kind == "recovering")
            {
                if (statusSum < 1.0f)
                {
                    estRecoverSec = Round1(unpassoutFloorSec);
                }
                else
                {
                    float dropRate = Mathf.Max(-tr.TempRatePerSec, -tr.StatusRatePerSec);
                    if (dropRate < 0.002f && tr.ExpectedAutoDecayRatePerSec > 0.002f)
                        dropRate = tr.ExpectedAutoDecayRatePerSec;
                    if (dropRate >= 0.002f)
                    {
                        float rawSec = (statusSum - 0.995f) / dropRate;
                        float totalSec = Mathf.Max(unpassoutFloorSec, rawSec);
                        if (totalSec >= 0f && totalSec <= 180f)
                            estRecoverSec = Round1(totalSec);
                    }
                }
            }
            else if (kind == "cooldown_pending" && tr.CooldownRemainingSec.HasValue && tr.ExpectedAutoDecayRatePerSec >= 0.002f)
            {
                float rawSec = tr.CooldownRemainingSec.Value + Mathf.Max(0f, statusSum - 0.995f) / tr.ExpectedAutoDecayRatePerSec;
                float totalSec = Mathf.Max(unpassoutFloorSec, rawSec);
                if (totalSec >= 0f && totalSec <= 180f)
                    estRecoverSec = Round1(totalSec);
            }

            // 仅在非真性死亡时检查伴侣是否可通过主动贴贴协助消退寒冷/炎热/昏睡（选择权仍交由桌宠决定）
            string hugRescuable = string.Empty;
            if (kind != "permanent_fatal" && CompanionController.ActiveInstance != null &&
                CompanionController.ActiveInstance.CanHugRelieveCollapsedPlayer(local, out string relievable))
            {
                hugRescuable = relievable;
            }

            // 若当前并未持续受创（如已离火冷却中），速率报告中钳制微弱正噪声为 0，绝不再出现“已离火却报 +0.4%/s”
            float reportedStatusDelta = (!activelyWorsening && tr.StatusRatePerSec > 0f) ? 0f : tr.StatusRatePerSec;
            float reportedTempDelta = (!activelyWorsening && tr.TempRatePerSec > 0f) ? 0f : tr.TempRatePerSec;

            return new CollapseDiagnosisDto
            {
                Kind = kind,
                DeathTimer = Round3(deathTimer),
                RemainingSeconds = Round1(remainingSec),
                HasMeaningfulTempStatuses = hasMeaningfulTemp,
                PermanentStatusSum = Round3(permanentSum),
                TempStatusSum = Round3(tempSum),
                StatusSumDeltaPerSec = (float)Math.Round(reportedStatusDelta, 4),
                StatusTrend = statusTrend,
                TempStatusDeltaPerSec = (float)Math.Round(reportedTempDelta, 4),
                TempStatusTrend = tempTrend,
                RisingHazard = activelyWorsening ? tr.RisingHazardText : string.Empty,
                CooldownRemainingSeconds = kind == "cooldown_pending" && tr.CooldownRemainingSec.HasValue
                    ? (float?)Round1(tr.CooldownRemainingSec.Value)
                    : null,
                EstimatedRecoverSeconds = estRecoverSec,
                HugRescuableLabels = hugRescuable
            };
        }

        private void EvaluateHazardChannel(
            CharacterAfflictions aff,
            CharacterAfflictions.STATUSTYPE st,
            string labelZh,
            float rate,
            float span,
            float now,
            bool isCollapsed,
            List<string> risingParts,
            ref bool anyActiveHazard,
            out bool isChannelActive)
        {
            isChannelActive = false;

            float cur = SafeGetStatus(aff, st);
            float inc = SafeGetIncremental(aff, st);
            float lastAdd = Mathf.Max(SafeLastAddedIncremental(aff, st), SafeLastAdded(aff, st));
            float ageSinceAdd = lastAdd > 0.01f ? Mathf.Max(0f, now - lastAdd) : 999f;
            bool addedAfterCollapse = !isCollapsed || lastAdd > (_collapseStartedGameTime + PostCollapseGraceSec);
            bool recentHit = addedAfterCollapse && ageSinceAdd <= ActiveHazardRecencySec;

            // 若治疗/降温/伴侣贴贴已压过弱环境源，使该状态净斜率明确处于下降，则绝不判为“恶化”！
            bool netFalling = span >= 0.35f && rate <= -0.0025f;
            if (netFalling) return;

            float cap = SafeGetStatusCap(aff, st);
            bool isCapped = cur > 0.05f && (cur >= cap - 0.025f || aff.statusSum >= 1.97f);

            bool active;
            if (st == CharacterAfflictions.STATUSTYPE.Thorns)
            {
                active = (recentHit && (rate >= 0.002f || isCapped)) ||
                         (addedAfterCollapse && span >= 0.35f && rate >= 0.005f);
            }
            else
            {
                active = recentHit && (
                    rate >= 0.002f ||
                    (isCapped && rate >= -0.001f) ||
                    (span < 0.45f && inc >= 0.002f));
            }

            if (!active) return;

            isChannelActive = true;
            anyActiveHazard = true;

            if (rate >= 0.0025f)
            {
                risingParts.Add($"{labelZh}(+{rate * 100f:F1}%/s)");
            }
            else if (isCapped)
            {
                risingParts.Add($"{labelZh}(持续受创/已满)");
            }
            else
            {
                risingParts.Add($"{labelZh}(持续施加)");
            }
        }

        private static void InspectAutoDecayChannel(
            CharacterAfflictions aff,
            CharacterAfflictions.STATUSTYPE st,
            bool isActiveHazard,
            float reductionCooldown,
            float reductionPerSecond,
            float now,
            ref bool hasPendingCooldown,
            ref float minCooldownLeft,
            ref float expectedDecayRate,
            ref float autoDecayablePool)
        {
            if (isActiveHazard || reductionPerSecond <= 0.0001f) return;
            float cur = SafeGetStatus(aff, st);
            if (cur <= 0.004f) return;

            autoDecayablePool += cur;
            expectedDecayRate += reductionPerSecond;

            float lastCommitted = SafeLastAdded(aff, st);
            if (lastCommitted > 0.01f && reductionCooldown > 0.05f)
            {
                float elapsed = Mathf.Max(0f, now - lastCommitted);
                float cdLeft = reductionCooldown - elapsed;
                if (cdLeft > 0.08f)
                {
                    hasPendingCooldown = true;
                    if (cdLeft < minCooldownLeft) minCooldownLeft = cdLeft;
                }
            }
        }

        private static float ResolveSelfWarmRatePerSec(Character local)
        {
            if (local == null) return 0f;
            try
            {
                CharacterHeatEmission he = local.GetComponentInChildren<CharacterHeatEmission>(true);
                if (he != null && he.rate > 0.01f && he.heatAmount > 0.0001f)
                {
                    return he.heatAmount / he.rate;
                }
            }
            catch { }
            return 0f;
        }

        private void PushSample(ContinuousSample s)
        {
            int idx = (_ringHead + _ringCount) % BufferCapacity;
            if (_ringCount == BufferCapacity)
            {
                _ringHead = (_ringHead + 1) % BufferCapacity;
            }
            else
            {
                _ringCount++;
            }
            _ring[idx] = s;
        }

        private bool TryFindWindowAnchor(float now, out ContinuousSample anchor, out float span)
        {
            anchor = default;
            span = 0f;
            if (_ringCount < 2) return false;

            int bestIdx = -1;
            float bestDiff = float.MaxValue;
            float bestSpan = 0f;

            for (int i = 0; i < _ringCount; i++)
            {
                int idx = (_ringHead + i) % BufferCapacity;
                float dt = now - _ring[idx].GameTime;
                if (dt < 0.30f || dt > MaxWindowSec) continue;
                float diff = Mathf.Abs(dt - TargetWindowSec);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestIdx = idx;
                    bestSpan = dt;
                }
            }

            if (bestIdx < 0)
            {
                // 退回窗口内最老的合法点（只要跨度 >= 0.25s）
                int oldestIdx = _ringHead;
                float oldestSpan = now - _ring[oldestIdx].GameTime;
                if (oldestSpan >= 0.25f && oldestSpan <= MaxWindowSec + 0.5f)
                {
                    anchor = _ring[oldestIdx];
                    span = oldestSpan;
                    return true;
                }
                return false;
            }

            anchor = _ring[bestIdx];
            span = bestSpan;
            return span >= 0.25f;
        }

        private static float[] ReadDecrementalArray(CharacterAfflictions aff)
        {
            if (aff == null || DecrementalStatusesField == null) return null;
            try { return DecrementalStatusesField.GetValue(aff) as float[]; }
            catch { return null; }
        }

        private static float ReadThornPopOutTime(ThornOnMe thorn)
        {
            if (thorn == null || ThornPopOutTimeField == null) return 0f;
            try { return ThornPopOutTimeField.GetValue(thorn) is float t ? t : 0f; }
            catch { return 0f; }
        }

        private static float ComputeContinuousNonWeightSum(CharacterAfflictions aff, float[] decArr, float weightCur)
        {
            float baseSum = Mathf.Max(0f, aff.statusSum - weightCur);
            float subStepDelta = 0f;
            for (int i = 0; i <= (int)CharacterAfflictions.STATUSTYPE.FlyTrap; i++)
            {
                if (i == (int)CharacterAfflictions.STATUSTYPE.Weight) continue;
                var st = (CharacterAfflictions.STATUSTYPE)i;
                float inc = SafeGetIncremental(aff, st);
                float dec = (decArr != null && i < decArr.Length) ? Mathf.Max(0f, decArr[i]) : 0f;
                subStepDelta += (inc - dec);
            }
            return Mathf.Max(0f, baseSum + subStepDelta);
        }

        private static float SafeGetContinuous(CharacterAfflictions aff, CharacterAfflictions.STATUSTYPE type, float[] decArr)
        {
            float cur = SafeGetStatus(aff, type);
            float inc = SafeGetIncremental(aff, type);
            int idx = (int)type;
            float dec = (decArr != null && idx >= 0 && idx < decArr.Length) ? Mathf.Max(0f, decArr[idx]) : 0f;
            return Mathf.Max(0f, cur + inc - dec);
        }

        private static float SafeGetStatus(CharacterAfflictions aff, CharacterAfflictions.STATUSTYPE type)
        {
            try { return Mathf.Max(0f, aff.GetCurrentStatus(type)); }
            catch { return 0f; }
        }

        private static float SafeGetIncremental(CharacterAfflictions aff, CharacterAfflictions.STATUSTYPE type)
        {
            try { return Mathf.Max(0f, aff.GetIncrementalStatus(type)); }
            catch { return 0f; }
        }

        private static float SafeLastAdded(CharacterAfflictions aff, CharacterAfflictions.STATUSTYPE type)
        {
            try { return aff.LastAddedStatus(type); }
            catch { return 0f; }
        }

        private static float SafeLastAddedIncremental(CharacterAfflictions aff, CharacterAfflictions.STATUSTYPE type)
        {
            try { return aff.LastAddedIncrementalStatus(type); }
            catch { return 0f; }
        }

        private static float SafeGetStatusCap(CharacterAfflictions aff, CharacterAfflictions.STATUSTYPE type)
        {
            try { return Mathf.Max(0.1f, aff.GetStatusCap(type)); }
            catch { return 2.0f; }
        }

        private static float Round1(float v) => (float)Math.Round(v, 1);
        private static float Round3(float v) => (float)Math.Round(v, 3);
    }
}
