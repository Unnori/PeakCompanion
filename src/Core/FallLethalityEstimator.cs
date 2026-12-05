using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PeakCompanion.Core
{
    public struct FallRiskAssessment
    {
        public float GroundClearanceMeters;
        public bool HitGround;
        public float EstimatedFallSeconds;
        public float EstimatedImpactSpeed;
        public float FallDamageMultiplier;
        public int Ascent;
        public float PermanentStatusSum;
        public float PredictedFallInjury;
        public float ProjectedPermanentSum;
        public bool HasParachute;
        public bool IsLethal;
    }

    /// <summary>
    /// 基于《PEAK》原生 CharacterMovement.CheckFallDamage / FallFactor / MaxVelDmg / GetGravityForce /
    /// Bodypart.Drag 与 Ascents.fallDamageMultiplier 的实时精确摔落致死解算器。
    /// 不拍脑袋写死米数，直接读取角色身上活体物理参数、当前天阶倍率、自动降落伞与剥离临时状态后的真实永久状态和。
    /// </summary>
    public static class FallLethalityEstimator
    {
        private const float MaxRayDistance = 150f;
        private const float DefaultFallDamageTime = 1.5f;
        private const float NonJumpFallTimeOffset = 0.125f;

        private static readonly FieldInfo FallDamageTimeField =
            typeof(CharacterMovement).GetField("fallDamageTime", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo FallDamageCapField =
            typeof(CharacterMovement).GetField("fallDamageCap", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo FallDamageCapEndTimeField =
            typeof(CharacterMovement).GetField("fallDamageCapEndTime", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo IsInvincibleField =
            typeof(CharacterData).GetField("isInvincible", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        public static FallRiskAssessment Evaluate(Character ch, bool companionHasGlider = false)
        {
            var res = new FallRiskAssessment
            {
                FallDamageMultiplier = 1f
            };

            if (ch == null || ch.data == null) return res;

            try { res.Ascent = Ascents.currentAscent; } catch { }
            float etcDamageMul = 1f;
            try
            {
                res.FallDamageMultiplier = Mathf.Max(0f, Ascents.fallDamageMultiplier);
                etcDamageMul = Mathf.Max(0f, Ascents.etcDamageMultiplier);
            }
            catch { res.FallDamageMultiplier = 1f; }
            try { res.HasParachute = ch.data.hasParachute || companionHasGlider; } catch { res.HasParachute = companionHasGlider; }

            bool isInvincible = false;
            try
            {
                if (IsInvincibleField != null && IsInvincibleField.GetValue(ch.data) is bool inv)
                    isInvincible = inv;
            }
            catch { }

            res.PermanentStatusSum = ComputePermanentStatusSum(ch);
            res.GroundClearanceMeters = MeasureGroundClearance(ch, out bool hitGround);
            res.HitGround = hitGround;

            // 若处于原版无敌态、装备自动降落伞、或当前难度关闭掉落伤害，直接判定非摔死风险（避免浪费每局 1 次的绝境抓手）
            if (isInvincible || res.HasParachute || res.FallDamageMultiplier <= 0.001f || etcDamageMul <= 0.001f || res.GroundClearanceMeters <= 1.2f)
            {
                res.ProjectedPermanentSum = res.PermanentStatusSum;
                res.IsLethal = false;
                return res;
            }

            SimulateFallPhysics(ch, res.GroundClearanceMeters, out float fallSec, out float impactSpeed, out float fallDamageTime);
            res.EstimatedFallSeconds = fallSec;
            res.EstimatedImpactSpeed = impactSpeed;

            float effectiveFallTime = Mathf.Max(0f, fallSec - NonJumpFallTimeOffset);
            float predictedInjury = 0f;
            if (effectiveFallTime > fallDamageTime)
            {
                float dTime = Mathf.Max(0.05f, Mathf.Pow(Mathf.InverseLerp(fallDamageTime, 3.0f, effectiveFallTime), 1.5f));
                float dVel = Mathf.Pow(Mathf.InverseLerp(10f, 20f, impactSpeed), 1.5f);
                float dBase = Mathf.Min(dTime, dVel);
                if (dBase >= CharacterAfflictions.STATUS_INCREMENT)
                {
                    // 对齐原版 CharacterMovement.CheckFallDamage 的 fallDamageCap 上限
                    try
                    {
                        CharacterMovement mv = ch.refs != null ? ch.refs.movement : null;
                        if (mv != null &&
                            FallDamageCapEndTimeField != null && FallDamageCapField != null &&
                            FallDamageCapEndTimeField.GetValue(mv) is float capEnd &&
                            Time.time < capEnd &&
                            FallDamageCapField.GetValue(mv) is float capVal)
                        {
                            dBase = Mathf.Min(dBase, capVal);
                        }
                    }
                    catch { }

                    float skeletonMul = 1f;
                    try
                    {
                        if (ch.data.isSkeleton) skeletonMul = CharacterAfflictions.SKELETON_INJURY_MULTIPLIER;
                    }
                    catch { }

                    predictedInjury = dBase * res.FallDamageMultiplier * etcDamageMul * skeletonMul;
                }
            }

            res.PredictedFallInjury = predictedInjury;
            res.ProjectedPermanentSum = res.PermanentStatusSum + predictedInjury;
            res.IsLethal = predictedInjury >= CharacterAfflictions.STATUS_INCREMENT && res.ProjectedPermanentSum >= 1.0f;
            return res;
        }

        private static readonly Func<Character, bool> HasMeaningfulTempStatusesInvoker = BuildCharBoolInvoker("HasMeaningfulTempStatuses");
        private static readonly Func<Character, bool> NobodyIsAliveInvoker = BuildCharBoolInvoker("NobodyIsAlive");

        private static Func<Character, bool> BuildCharBoolInvoker(string methodName)
        {
            var mi = AccessTools.Method(typeof(Character), methodName);
            return mi != null ? AccessTools.MethodDelegate<Func<Character, bool>>(mi) : null;
        }

        /// <summary>直接调用《PEAK》原版 Character.HasMeaningfulTempStatuses()（编译委托，零重复反射）。</summary>
        public static bool HasMeaningfulTempStatuses(Character ch, bool fallback = true)
        {
            if (ch == null || HasMeaningfulTempStatusesInvoker == null) return fallback;
            try { return HasMeaningfulTempStatusesInvoker(ch); } catch { return fallback; }
        }

        /// <summary>直接调用《PEAK》原版 Character.NobodyIsAlive()（编译委托，零重复反射）。</summary>
        public static bool NobodyIsAlive(Character ch, bool fallback = true)
        {
            if (ch == null || NobodyIsAliveInvoker == null) return fallback;
            try { return NobodyIsAliveInvoker(ch); } catch { return fallback; }
        }

        /// <summary>
        /// 计算剥离会自动消退的临时状态后的“真实永久状态和”。
        /// 1:1 对齐 PEAK 原版 Character.HasMeaningfulTempStatuses()：
        /// 仅减去 Drowsy / Hot / Poison / Thorns / 非雾中 Cold（不减去 Spores）。
        /// </summary>
        public static float ComputePermanentStatusSum(Character ch)
        {
            if (ch == null || ch.data == null || ch.refs == null || ch.refs.afflictions == null)
                return 0f;

            try
            {
                CharacterAfflictions aff = ch.refs.afflictions;
                float tempSum =
                    aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Drowsy) +
                    aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Hot) +
                    aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Poison) +
                    aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Thorns);

                if (!ch.data.isInFog)
                {
                    tempSum += aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Cold);
                }

                return Mathf.Max(0f, aff.statusSum - tempSum);
            }
            catch
            {
                return 0f;
            }
        }

        /// <summary>
        /// 沿岩壁法线微微外移后垂直向下投射地形射线，避免贴岩壁攀爬时误打到脚边 0.3m 处的凸起岩石。
        /// </summary>
        public static float MeasureGroundClearance(Character ch, out bool hitGround)
        {
            hitGround = false;
            if (ch == null || ch.data == null) return 0f;

            Vector3 footBase = ch.Center - Vector3.up * 0.45f;
            Vector3 outward = Vector3.zero;
            if (ch.data.climbNormal.sqrMagnitude > 0.01f)
            {
                outward = ch.data.climbNormal;
                outward.y = 0f;
                if (outward.sqrMagnitude > 0.001f) outward.Normalize();
            }

            int mask = GetTerrainMask();
            Vector3 origin1 = footBase + outward * 0.45f;
            bool hit1 = Physics.Raycast(origin1, Vector3.down, out RaycastHit h1, MaxRayDistance, mask, QueryTriggerInteraction.Ignore);

            // 若离岩壁极近打到凸石（< 1.0m），再向外半步做一次复核，取较真实净空
            if (hit1 && h1.distance < 1.0f && outward.sqrMagnitude > 0.001f)
            {
                Vector3 origin2 = footBase + outward * 0.85f;
                if (Physics.Raycast(origin2, Vector3.down, out RaycastHit h2, MaxRayDistance, mask, QueryTriggerInteraction.Ignore))
                {
                    hitGround = true;
                    return Mathf.Max(h1.distance, h2.distance);
                }
                hitGround = false;
                return MaxRayDistance;
            }

            if (hit1)
            {
                hitGround = true;
                return h1.distance;
            }

            hitGround = false;
            return MaxRayDistance;
        }

        private static void SimulateFallPhysics(Character ch, float dropMeters, out float totalSeconds, out float impactSpeed, out float fallDamageTime)
        {
            totalSeconds = 0f;
            impactSpeed = 0f;
            fallDamageTime = DefaultFallDamageTime;

            float maxGravity = -20f;
            float drag = 0.85f;
            float gravityCurveSpeed = 1f;
            float balloonFloat = 1f;
            AnimationCurve gravityCurve = null;

            try
            {
                CharacterMovement mv = ch.refs != null ? ch.refs.movement : null;
                if (mv != null)
                {
                    maxGravity = mv.maxGravity;
                    drag = Mathf.Clamp(mv.drag, 0.5f, 1.0f);
                    gravityCurve = mv.jumpGravityCurve;
                    gravityCurveSpeed = mv.gravityCurveSpeed;
                    balloonFloat = mv.balloonFloatMultiplier;

                    if (FallDamageTimeField != null && FallDamageTimeField.GetValue(mv) is float fdt && fdt > 0.1f)
                    {
                        fallDamageTime = fdt;
                    }
                }
            }
            catch { }

            // 保护异常配置（确保重力方向向下）
            if (maxGravity >= -0.5f) maxGravity = -20f;
            float dt = Mathf.Clamp(Time.fixedDeltaTime, 0.005f, 0.05f);

            float yFallen = 0f;
            float vy = (ch.data != null && !ch.data.isClimbingAnything)
                ? Mathf.Min(0f, ch.data.avarageVelocity.y)
                : 0f;
            float t = 0f;

            // 严格对齐原版 CharacterMovement.FixedUpdate 结算顺序：先 Bodypart.Drag(drag)，再 Bodypart.ApplyForces(gravity)
            int maxSteps = Mathf.CeilToInt(5.5f / dt);
            for (int i = 0; i < maxSteps && yFallen < dropMeters; i++)
            {
                float curveVal = gravityCurve != null ? gravityCurve.Evaluate(t * gravityCurveSpeed) : 1f;
                float accelY = Mathf.Lerp(0f, maxGravity, curveVal) * balloonFloat;
                vy = vy * drag + accelY * dt;
                float stepDist = Mathf.Abs(vy) * dt;
                yFallen += stepDist;
                t += dt;

                // 若因气球浮力等原因几乎不下落，提前退出避免空转
                if (i > 40 && Mathf.Abs(vy) < 0.05f) break;
            }

            totalSeconds = t;
            impactSpeed = Mathf.Abs(vy);
        }

        private static int GetTerrainMask()
        {
            try { return HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap); }
            catch { return Physics.DefaultRaycastLayers; }
        }
    }
}
