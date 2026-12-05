using System;
using UnityEngine;

namespace PeakCompanion.Core
{
    public struct ClimbReachAssessment
    {
        public float AvailableStamina;
        public float MaxStaminaCap;
        public bool HasInfiniteStamina;
        public bool IsGrounded;
        public float ClimbSpeed;
        public float ClimbSpeedMod;
        public float MaxStaminaUsage;
        public float AscentClimbStaminaMultiplier;
        public float AngleUsage;
        public float SurfaceSpeedMultiplier;
        public float SurfaceStaminaMultiplier;
        public float MetersPerFullStamina;

        /// <summary>仅凭常规体力（不动用额外体力条）预计能独立爬升的垂直高度（米，相对 Center）。</summary>
        public float RegularSoloClimbHeightMeters;

        /// <summary>玩家凭当前全部可用体力（含额外体力）预计能独立爬升的垂直高度（米，相对 Center）。</summary>
        public float SoloClimbHeightMeters;

        /// <summary>伴侣站在岩台边缘伸手（原版 4m 抓取半径 + 台面上方 1.05m 锚点）提供的实际临门一脚抬升增幅（米）。</summary>
        public float PullAssistHeightGainMeters;

        /// <summary>玩家先爬进 4m 拉手触发圈再由伴侣拉上台的物理可达高度上限（米，严格等于独立可爬 + 拉一把增幅）。</summary>
        public float MaxAssistedHeightMeters;

        /// <summary>伴侣单次提前上台守候的实际高度封顶（防止满体时飞到十几米高空太远，取 min(MaxAssisted, 9.5m)）。</summary>
        public float EffectiveLedgeCapMeters;

        /// <summary>低于此高度且状态充裕时，玩家自己一跳或轻爬就能上，避免浪费拉一把冷却。</summary>
        public float PreferredMinHeightMeters;

        /// <summary>最值得出手拉一把的黄金目标高度（靠近独立极限 + 临门一脚增幅，既拉得着又不浪费）。</summary>
        public float SweetSpotHeightMeters;

        /// <summary>探测可上台守候岩台时的最大水平半径（米）。</summary>
        public float MaxHorizontalReachMeters;
    }

    /// <summary>
    /// 基于《PEAK》原生 CharacterClimbing / Character / Ascents 活体物理参数的实时可攀爬高度解算器：
    /// - 原生速度公式：v_climb = climbSpeed * climbSpeedMod * surfaceSpeedMul * staminaMod (- 0.5 * slippy 折损)；
    /// - 原生耗体公式：r_stam  = maxStaminaUsage * angleUsage * staminaMod * surfaceStamMul * Ascents.climbStaminaMultiplier；
    /// - 两式相除 staminaMod 精确约去，直接得出当前角色每 1.0 体力对应的真实垂直爬升米数，
    ///   再叠加当前可用体力（含负重/伤病上限与额外体力）与原版 4.0m 抓取触发圈带来的「临门一脚」增幅，
    ///   确保伴侣只在「玩家能爬进 4m 拉手圈且真正值得拉一把」的岩台伸手，既不抠门也不做空中电梯。
    /// </summary>
    public static class ClimbReachEstimator
    {
        private const float DefaultClimbSpeedFallback = 1.6f;
        private const float DefaultMaxStaminaUsageFallback = 0.2f;
        // 实机校准：考虑起跳耗体、凹凸岩壁绕行、换抓折损，真实有效效率约 0.78（每满 1.0 体力在真实岩壁稳爬约 7.0m）
        private const float RealClimbPathEfficiency = 0.78f;
        private const float GroundedJumpGrabBonusMeters = 1.35f;
        private const float DefaultPullAssistGainMeters = 2.70f;
        private const float MinAssistedCapMeters = 3.50f;
        private const float MaxAssistedCapMeters = 9.50f;
        private const float MinHorizReachMeters = 4.20f;
        private const float MaxHorizReachMeters = 7.40f;

        public static ClimbReachAssessment Evaluate(Character ch, float pullAssistGainMeters = DefaultPullAssistGainMeters)
        {
            float clampedAssistGain = Mathf.Clamp(
                float.IsNaN(pullAssistGainMeters) || float.IsInfinity(pullAssistGainMeters)
                    ? DefaultPullAssistGainMeters
                    : pullAssistGainMeters,
                1.80f,
                3.50f);

            var res = new ClimbReachAssessment
            {
                ClimbSpeed = DefaultClimbSpeedFallback,
                ClimbSpeedMod = 1f,
                MaxStaminaUsage = DefaultMaxStaminaUsageFallback,
                AscentClimbStaminaMultiplier = 1f,
                AngleUsage = 1f,
                SurfaceSpeedMultiplier = 1f,
                SurfaceStaminaMultiplier = 1f,
                PullAssistHeightGainMeters = clampedAssistGain,
                MaxAssistedHeightMeters = 6.2f,
                EffectiveLedgeCapMeters = 6.2f,
                PreferredMinHeightMeters = 1.6f,
                SweetSpotHeightMeters = 4.2f,
                MaxHorizontalReachMeters = 5.2f
            };

            if (ch == null || ch.data == null)
                return res;

            res.IsGrounded = ch.data.isGrounded;
            bool isClimbing = ch.data.isClimbing && !ch.data.isGrounded;

            // 1) 读取当前原生攀爬组件活体参数
            CharacterClimbing climbing = ch.refs != null ? ch.refs.climbing : null;
            if (climbing != null)
            {
                if (climbing.climbSpeed > 0.05f) res.ClimbSpeed = climbing.climbSpeed;
                if (climbing.climbSpeedMod > 0.05f) res.ClimbSpeedMod = climbing.climbSpeedMod;
                if (climbing.maxStaminaUsage > 0.005f) res.MaxStaminaUsage = climbing.maxStaminaUsage;
            }

            // 2) 读取当前天阶 / 自定义房攀爬耗体倍率与无限体力开关
            try { res.AscentClimbStaminaMultiplier = Mathf.Max(0f, Ascents.climbStaminaMultiplier); }
            catch { res.AscentClimbStaminaMultiplier = 1f; }

            bool infiniteStam = false;
            try { infiniteStam = ch.infiniteStam || res.AscentClimbStaminaMultiplier <= 0.001f; }
            catch { }
            res.HasInfiniteStamina = infiniteStam;

            // 3) 读取当前岩壁表面修正（冰壁/滑壁/特殊 ClimbModifierSurface）与打滑折损
            float slippyPenalty = 1f;
            try
            {
                ClimbModifierSurface climbMod = ch.data.climbMod;
                if (climbMod != null)
                {
                    if (climbMod.onlySlideDown)
                    {
                        res.SurfaceSpeedMultiplier = 0.25f;
                    }
                    else if (climbMod.speedMultiplier > 0.05f)
                    {
                        res.SurfaceSpeedMultiplier = climbMod.speedMultiplier;
                    }
                    if (climbMod.staminaUsageMultiplier > 0.05f)
                    {
                        res.SurfaceStaminaMultiplier = climbMod.staminaUsageMultiplier;
                    }
                }
                float slippy = Mathf.Clamp01(ch.data.slippy);
                if (slippy > 0.02f)
                {
                    // 对齐 CharacterClimbing.GetRequestedPostition: vector += normalized * -0.5f * Clamp01(slippy)
                    slippyPenalty = Mathf.Clamp(1f - 0.5f * slippy, 0.35f, 1f);
                }
            }
            catch { }

            // 4) 对齐 CharacterClimbing.GetAngleUsage()：正在爬墙时用实际墙面法线，地面起爬按陡壁 1.0 保守估算
            if (isClimbing && ch.data.climbNormal.sqrMagnitude > 0.01f && !ch.data.staticClimbCost)
            {
                float wallAngle = Vector3.Angle(Vector3.up, ch.data.climbNormal);
                float t = Mathf.InverseLerp(40f, 60f, wallAngle);
                res.AngleUsage = Mathf.Lerp(0.2f, 1f, t);
            }
            else
            {
                res.AngleUsage = 1f;
            }

            // 5) 读取实时可用体力（受负重/受伤/寒冷等 statusSum 上限与额外体力 extraStamina 精确约束）
            float maxCap = 1f;
            try { maxCap = Mathf.Clamp01(ch.GetMaxStamina()); }
            catch
            {
                float sum = ch.refs != null && ch.refs.afflictions != null ? ch.refs.afflictions.statusSum : 0f;
                maxCap = Mathf.Clamp01(1f - sum);
            }
            res.MaxStaminaCap = maxCap;

            float liveTotal = Mathf.Max(0f, ch.data.TotalStamina);
            float liveRegular = Mathf.Max(0f, ch.data.currentStamina);
            float extra = Mathf.Max(0f, ch.data.extraStamina);
            // 站在地面时常规体力会自然回满至 maxCap；攀爬中则严格按此刻真实剩余体力算
            float availableRegular = isClimbing ? liveRegular : Mathf.Max(liveRegular, maxCap);
            res.AvailableStamina = isClimbing ? liveTotal : Mathf.Max(liveTotal, maxCap + extra);

            // 6) 闭合公式解算每 1.0 体力对应的垂直爬升米数（staminaMod 分子分母精确约去）
            //    实机校准封顶 9.0m/满体（扣除崎岖岩壁绕行与起跳换抓后，实效约 7.0m/满体，与 50% 常规体力爬 5~6m 坡子高度吻合）
            float metersPerStam;
            if (infiniteStam)
            {
                metersPerStam = 9.0f;
            }
            else
            {
                float effectiveSpeed = res.ClimbSpeed * res.ClimbSpeedMod * res.SurfaceSpeedMultiplier * slippyPenalty;
                float effectiveDrain = Mathf.Max(0.01f, res.MaxStaminaUsage * res.AngleUsage * res.SurfaceStaminaMultiplier * res.AscentClimbStaminaMultiplier);
                metersPerStam = Mathf.Clamp(effectiveSpeed / effectiveDrain, 2.2f, 9.0f);
            }
            res.MetersPerFullStamina = (float)Math.Round(metersPerStam, 2);

            float jumpGrabBonus = res.IsGrounded ? GroundedJumpGrabBonusMeters : 0f;
            float regularSolo = infiniteStam
                ? 7.5f
                : (jumpGrabBonus + availableRegular * metersPerStam * RealClimbPathEfficiency);
            float totalSolo = infiniteStam
                ? 9.5f
                : (jumpGrabBonus + res.AvailableStamina * metersPerStam * RealClimbPathEfficiency);

            res.RegularSoloClimbHeightMeters = (float)Math.Round(Mathf.Clamp(regularSolo, 0f, 10.0f), 2);
            res.SoloClimbHeightMeters = (float)Math.Round(Mathf.Clamp(totalSolo, 0f, 12.0f), 2);

            // 7) 物理可达总极限严格满足 MaxAssisted = Solo + PullAssistGain（永不倒挂）；
            //    伴侣单次提前上台守候上限单独按 EffectiveLedgeCap = Clamp(MaxAssisted, 3.85m, 9.5m) 约束，防止飞太远。
            float rawAssisted = res.SoloClimbHeightMeters + res.PullAssistHeightGainMeters;
            res.MaxAssistedHeightMeters = (float)Math.Round(Mathf.Max(MinAssistedCapMeters, rawAssisted), 2);
            res.EffectiveLedgeCapMeters = (float)Math.Round(Mathf.Clamp(rawAssisted, MinAssistedCapMeters, MaxAssistedCapMeters), 2);

            // 站地且常规体力充裕时，低于 2.45m 的小坎自己一跳就上去了；爬墙残体时放宽到 0.65m 救命翻坎
            res.PreferredMinHeightMeters = (res.IsGrounded && availableRegular >= 0.40f)
                ? 2.45f
                : (res.AvailableStamina >= 0.55f ? 1.85f : 0.65f);

            // 黄金甜点区：优先瞄准「刚好要耗尽常规体力、拉一把能帮你省下额外体力」的崖顶高度！
            float idealNoExtra = res.RegularSoloClimbHeightMeters + 1.35f;
            float sweetSpot = Mathf.Clamp(
                Mathf.Min(idealNoExtra, res.EffectiveLedgeCapMeters - 0.45f),
                Mathf.Max(2.5f, res.PreferredMinHeightMeters + 0.6f),
                Mathf.Max(2.8f, res.EffectiveLedgeCapMeters - 0.30f));
            res.SweetSpotHeightMeters = (float)Math.Round(sweetSpot, 2);

            res.MaxHorizontalReachMeters = (float)Math.Round(
                Mathf.Clamp(res.EffectiveLedgeCapMeters * 0.85f, MinHorizReachMeters, MaxHorizReachMeters),
                2);

            return res;
        }
    }
}
