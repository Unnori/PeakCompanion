using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using PeakCompanion.Config;
using PeakCompanion.Network;
using PeakCompanion.UI;
using Photon.Pun;
using UnityEngine;

namespace PeakCompanion.Core
{
    /// <summary>
    /// 伴侣损友双向互动控制器（v0.11.0）：
    /// 1) 双向物理受击与伴侣异常反应（默认开启）：
    ///    - 通过无碰撞纯触发器感应球（isTrigger=true，绝不阻挡玩家/攀爬）识别玩家或队友丢出的雪球、仙人球、
    ///      毒蝎子、蜂巢、椰子等高速飞来物品；
    ///    - 触发真实物理弹飞翻滚、粒子与音效，以及按道具分化的伴侣异常状态（冻僵发抖 / 扎刺慌乱 / 晕眩歪飞 / 砸懵），
    ///      并向桌宠推送客观事实事件 companion_hit_by_item（精准归因投掷者）。
    /// 2) 伴侣自主搜寻附近地面真实道具并抛向任意玩家（三档可配 MischiefMode：off / playful / chaotic）：
    ///    - 零刷物、全联机原生可见：仅捡取真实 ItemState.Ground 散落物品，伴侣飞过去通过 Photon 接管物品，
    ///      停留 0.35s 转向蓄力瞄准，再按重力补偿真实抛物线丢出（chaotic 档炸药会在脱手前点燃引信）；
    ///    - playful（默认）：仅限雪球/椰子/香蕉皮等低致命整活物，且目标必须站稳安全地面、非攀爬、非重伤晕倒；
    ///      支持机场大厅 15s 短冷却打雪仗！
    ///    - chaotic（混乱损友档）：解禁仙人球、毒蝎子、蜂巢、炸药等全部道具，由伴侣性格自主拿捏是否出手。
    /// </summary>
    public sealed class CompanionPrankController : MonoBehaviour
    {
        private const float ScanRadiusMeters = 18.5f;
        private const float MaxTargetRangeMeters = 24.0f;
        private const float MaxPlausibleHitSpeed = 42.0f;
        private const float MinChargedThrowHitSpeed = 6.5f;
        private const float MinChargedThrowAmount = 0.10f;
        private const float MinUnchargedRecentDropHitSpeed = 12.5f;
        private const float MinUnchargedDropHitSpeed = 10.5f;
        private const float MinAmbientHitSpeed = 9.5f;
        private const float PrankOpportunityMinDebounceSec = 15.0f;
        private const float WatchEvalIntervalSec = 1.0f;

        private static readonly BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo LastThrownTimeField = typeof(Item).GetField("lastThrownTime", AnyInstance);
        private static readonly FieldInfo LastThrownAmountField = typeof(Item).GetField("lastThrownAmount", AnyInstance);
        private static readonly FieldInfo LastThrownCharacterField = typeof(Item).GetField("lastThrownCharacter", AnyInstance);
        private static readonly FieldInfo ItemTagsField = typeof(Item).GetField("itemTags", AnyInstance);
        private static readonly FieldInfo StickyStuckField = typeof(StickyItemComponent).GetField("stuck", AnyInstance);
        private static readonly FieldInfo StickyTransformField = typeof(StickyItemComponent).GetField("stuckToTransform", AnyInstance);
        private static readonly FieldInfo StickyAddWeightField = typeof(StickyItemComponent).GetField("addWeightToStuckPlayer", AnyInstance);
        private static readonly FieldInfo StickyAddThornsField = typeof(StickyItemComponent).GetField("addThornsToStuckPlayer", AnyInstance);
        private static readonly FieldInfo BonkableThrownField = typeof(Bonkable).GetField("thrown", AnyInstance);
        private static readonly FieldInfo BonkableMinVelField = typeof(Bonkable).GetField("minBonkVelocity", AnyInstance);
        private static readonly FieldInfo BonkableMinVelThrownField = typeof(Bonkable).GetField("minBonkVelocityThrown", AnyInstance);
        private static readonly FieldInfo BonkableDecreaseMinField = typeof(Bonkable).GetField("decreaseMinVelocityIfRecentlyThrown", AnyInstance);
        private static readonly FieldInfo BonkableRagdollTimeField = typeof(Bonkable).GetField("ragdollTime", AnyInstance);
        private static readonly FieldInfo BonkableForceField = typeof(Bonkable).GetField("bonkForce", AnyInstance);
        private static readonly FieldInfo BreakableOnCollisionField = typeof(Breakable).GetField("breakOnCollision", AnyInstance);
        private static readonly FieldInfo BreakableRagdollField = typeof(Breakable).GetField("ragdollCharacterOnBreak", AnyInstance);
        private static readonly FieldInfo BreakableMinVelField = typeof(Breakable).GetField("minBreakVelocity", AnyInstance);
        private static readonly FieldInfo BreakableAlreadyBrokeField = typeof(Breakable).GetField("alreadyBroke", AnyInstance);
        private static readonly FieldInfo DynamiteSparksField = typeof(Dynamite).GetField("sparks", AnyInstance);
        private static readonly FieldInfo DynamiteFuseTimeField = typeof(Dynamite).GetField("fuseTime", AnyInstance);
        private static readonly FieldInfo DynamiteStartFuseField = typeof(Dynamite).GetField("startingFuseTime", AnyInstance);
        private static readonly FieldInfo DynamiteHasExplodedField = typeof(Dynamite).GetField("_hasExploded", AnyInstance);
        private static readonly FieldInfo BeehiveCurrentBeesField = typeof(Beehive).GetField("currentBees", AnyInstance);
        private static readonly PropertyInfo MobStateProp = typeof(Mob).GetProperty("mobState", AnyInstance);
        private static readonly FieldInfo MobStateField = typeof(Mob).GetField("_mobState", AnyInstance);
        private static readonly FieldInfo MobLastFellField = typeof(Mob).GetField("lastFell", AnyInstance);
        private static readonly FieldInfo MobStartFlippingTickField = typeof(Mob).GetField("startFlippingTick", AnyInstance);
        private static readonly FieldInfo MobFallTickField = typeof(Mob).GetField("fallTick", AnyInstance);

        /// <summary>
        /// 将活体生物型道具（如沙漠毒蝎 Scorpion / Mob）切至原版 RigidbodyControlled(0) 自由物理态，
        /// 防止 Mob.FixedUpdate() 在 MobState.Walking 下每帧清零 rig.linearVelocity 并执行 GroundSnapping 把蝎子吸回原地。
        /// 脱手落地停稳后，原版 Mob.TestStartFlippingMyself() 会自动将其翻回 Walking 状态并继续追击目标！
        /// </summary>
        internal static void PrepareMobForBallisticFlight(Item item, bool syncNetwork = true)
        {
            if (item == null) return;
            try
            {
                Mob mob = item.GetComponentInChildren<Mob>(true);
                if (mob == null) return;

                if (mob.sleeping)
                {
                    mob.sleeping = false;
                    mob.UpdateSleeping();
                }

                int curState = 0;
                if (MobStateField != null)
                {
                    object raw = MobStateField.GetValue(mob);
                    if (raw != null) curState = Convert.ToInt32(raw);
                }

                // 跳过已烤熟的 Dead(3) 蝎子（原版死态本就不会清零速度或吸地）
                if (curState != 3)
                {
                    if (MobStateProp != null && MobStateProp.CanWrite)
                    {
                        object rbStateVal = Enum.ToObject(MobStateProp.PropertyType, 0);
                        MobStateProp.SetValue(mob, rbStateVal);
                    }
                    else if (MobStateField != null)
                    {
                        object rbStateVal = Enum.ToObject(MobStateField.FieldType, 0);
                        MobStateField.SetValue(mob, rbStateVal);
                    }

                    if (syncNetwork && mob.photonView != null && mob.photonView.IsMine && curState != 0)
                    {
                        try { mob.photonView.RPC("RPC_SyncMobState", RpcTarget.Others, 0); } catch { }
                    }
                }

                MobLastFellField?.SetValue(mob, Time.time);
                MobStartFlippingTickField?.SetValue(mob, 0f);
                MobFallTickField?.SetValue(mob, 0f);

                if (mob.visuals != null)
                {
                    mob.visuals.localPosition = Vector3.zero;
                }
                if (item.rig != null)
                {
                    item.rig.constraints = RigidbodyConstraints.None;
                }
            }
            catch { }
        }

        internal static float GetLastThrownTime(Item item)
        {
            if (item == null || LastThrownTimeField == null) return 0f;
            try { return LastThrownTimeField.GetValue(item) is float v ? v : 0f; } catch { return 0f; }
        }

        internal static float GetLastThrownAmount(Item item)
        {
            if (item == null || LastThrownAmountField == null) return 0f;
            try { return LastThrownAmountField.GetValue(item) is float v ? v : 0f; } catch { return 0f; }
        }

        internal static Character GetLastThrownCharacter(Item item)
        {
            if (item == null || LastThrownCharacterField == null) return null;
            try { return LastThrownCharacterField.GetValue(item) as Character; } catch { return null; }
        }

        private static bool HasEffectiveBonkable(Item item)
        {
            if (item == null) return false;
            try
            {
                Bonkable[] bonks = item.GetComponentsInChildren<Bonkable>(true);
                for (int i = 0; i < bonks.Length; i++)
                {
                    Bonkable b = bonks[i];
                    if (b == null || !b.enabled) continue;
                    float ragdoll = BonkableRagdollTimeField != null && BonkableRagdollTimeField.GetValue(b) is float rt ? rt : 0f;
                    float force = BonkableForceField != null && BonkableForceField.GetValue(b) is float bf ? bf : 0f;
                    if (ragdoll > 0.05f || force > 1.0f) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool HasRagdollBreakable(Item item)
        {
            if (item == null) return false;
            try
            {
                Breakable[] breaks = item.GetComponentsInChildren<Breakable>(true);
                for (int i = 0; i < breaks.Length; i++)
                {
                    Breakable br = breaks[i];
                    if (br == null || !br.enabled) continue;
                    bool onCol = BreakableOnCollisionField != null && BreakableOnCollisionField.GetValue(br) is bool oc && oc;
                    bool ragdoll = BreakableRagdollField != null && BreakableRagdollField.GetValue(br) is bool rc && rc;
                    bool broke = BreakableAlreadyBrokeField != null && BreakableAlreadyBrokeField.GetValue(br) is bool ab && ab;
                    if (onCol && ragdoll && !broke) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool HasHarmfulStickyItem(Item item)
        {
            if (item == null) return false;
            try
            {
                StickyItemComponent[] stickies = item.GetComponentsInChildren<StickyItemComponent>(true);
                for (int i = 0; i < stickies.Length; i++)
                {
                    StickyItemComponent s = stickies[i];
                    if (s == null || !s.enabled) continue;
                    int thorns = StickyAddThornsField != null && StickyAddThornsField.GetValue(s) is int t ? t : 0;
                    int weight = StickyAddWeightField != null && StickyAddWeightField.GetValue(s) is int w ? w : 0;
                    if (thorns > 0 || weight > 0) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool IsDynamiteExploded(Dynamite dyn)
        {
            if (dyn == null) return true;
            try
            {
                return DynamiteHasExplodedField != null && DynamiteHasExplodedField.GetValue(dyn) is bool e && e;
            }
            catch { return false; }
        }

        private static bool IsProtectedSpecialItem(Item item, string lowName)
        {
            if (lowName.Contains("backpack") || lowName.Contains("scout_effigy") || lowName.Contains("effigy") ||
                lowName.Contains("flare") || lowName.Contains("rope") || lowName.Contains("piton") ||
                lowName.Contains("luggage") || lowName.Contains("cursed") || lowName.Contains("skull") ||
                lowName.Contains("idol") || lowName.Contains("bugle") || lowName.Contains("bingbong") ||
                lowName.Contains("bing_bong") || lowName.Contains("bing bong") || lowName.Contains("lantern") ||
                lowName.Contains("torch") || lowName.Contains("medkit"))
            {
                return true;
            }

            if (item != null && ItemTagsField != null)
            {
                try
                {
                    object raw = ItemTagsField.GetValue(item);
                    if (raw != null)
                    {
                        int flags = Convert.ToInt32(raw);
                        // Mystical(1) | BingBong(16) | GoldenIdol(64) | BookOfBones(256) | ScoutAmulet(512)
                        const int ProtectedTagMask = 1 | 16 | 64 | 256 | 512;
                        if ((flags & ProtectedTagMask) != 0) return true;
                    }
                }
                catch { }
            }

            return false;
        }

        private static void SetThrownFields(Item item, float time, float amount, Character thrower)
        {
            if (item == null) return;
            try { LastThrownTimeField?.SetValue(item, time); } catch { }
            try { LastThrownAmountField?.SetValue(item, amount); } catch { }
            try { LastThrownCharacterField?.SetValue(item, thrower); } catch { }
        }

        private static void MarkBonkableAndGlobalThrown(Item item)
        {
            if (item == null) return;
            try
            {
                Bonkable[] bonkables = item.GetComponentsInChildren<Bonkable>(true);
                for (int i = 0; i < bonkables.Length; i++)
                {
                    if (bonkables[i] != null)
                    {
                        BonkableThrownField?.SetValue(bonkables[i], true);
                    }
                }
            }
            catch { }

            try
            {
                GlobalEvents.TriggerItemThrown(item);
            }
            catch { }
        }

        private static float ResolveMinKnockdownSpeed(Item item, string kind)
        {
            float floor = 11.8f;
            switch (kind)
            {
                case "frisbee":
                    floor = 15.2f;
                    break;
                case "basketball":
                case "coconut":
                    floor = 13.8f;
                    break;
                case "snowball":
                    floor = 12.6f;
                    break;
                case "banana":
                    floor = 9.5f;
                    break;
                case "cactus":
                case "scorpion":
                case "beehive":
                case "dynamite":
                    floor = 11.8f;
                    break;
            }

            if (item != null)
            {
                try
                {
                    Bonkable bonk = item.GetComponentInChildren<Bonkable>(true);
                    if (bonk != null)
                    {
                        float minV = BonkableMinVelField != null && BonkableMinVelField.GetValue(bonk) is float mv ? mv : 0f;
                        float minThrown = BonkableMinVelThrownField != null && BonkableMinVelThrownField.GetValue(bonk) is float mt ? mt : 0f;
                        bool dec = BonkableDecreaseMinField != null && BonkableDecreaseMinField.GetValue(bonk) is bool b && b;
                        float req = dec && minThrown > 0.1f ? Mathf.Min(minV > 0.1f ? minV : minThrown, minThrown) : minV;
                        if (req > 0.5f)
                        {
                            // 篮球/飞盘等原版 minBonkVelocity=20.0（且 decreaseMinVelocityIfRecentlyThrown=false），
                            // 需预留空气阻尼余量确保到达目标时仍高于 20.0 m/s 才能稳定击倒。
                            float margin = req >= 18.0f ? 2.4f : 3.6f;
                            floor = Mathf.Max(floor, req + margin);
                        }
                    }

                    Breakable brk = item.GetComponentInChildren<Breakable>(true);
                    if (brk != null && brk.enabled)
                    {
                        bool onCol = BreakableOnCollisionField != null && BreakableOnCollisionField.GetValue(brk) is bool oc && oc;
                        bool ragdoll = BreakableRagdollField != null && BreakableRagdollField.GetValue(brk) is bool rc && rc;
                        if (onCol && ragdoll)
                        {
                            float minBreak = BreakableMinVelField != null && BreakableMinVelField.GetValue(brk) is float mb ? mb : 0f;
                            if (minBreak > 0.5f)
                            {
                                floor = Mathf.Max(floor, minBreak + 3.2f);
                            }
                        }
                    }
                }
                catch { }
            }

            return Mathf.Clamp(floor, 8.5f, 23.8f);
        }

        private static float ResolveMinEffectiveThrowDistance(Item item, string kind)
        {
            if (kind == "banana") return 2.8f;
            if (kind == "frisbee") return 4.6f;
            if (kind == "basketball" || kind == "coconut" || kind == "snowball" || kind == "bonkable") return 4.2f;
            if (HasEffectiveBonkable(item) || HasRagdollBreakable(item)) return 4.2f;
            return 3.6f;
        }

        private sealed class RecentCompanionThrow
        {
            public int ItemInstanceId;
            public Item Item;
            public string ItemName;
            public string ItemKind;
            public Character IntendedTarget;
            public string TargetLabel;
            public Vector3 LaunchPos;
            public Vector3 LaunchDir;
            public Vector3 TargetStartPos;
            public float ExpectedFlightTime;
            public float LaunchedAt;
            public float ExpiresAt;
            public float ClosestApproachDist = float.MaxValue;
            public bool OutcomeReported;
        }

        private sealed class PrankItemCandidate
        {
            public Item Item;
            public FakeItem SourceFakeItem;
            public string DisplayName;
            public string Kind;   // "snowball" | "frisbee" | "basketball" | "cactus" | "scorpion" | "beehive" | "dynamite" | "banana" | "coconut" | "throwable"
            public string Tier;   // "playful" | "chaotic"
            public float Distance;
            public int Priority;

            public bool IsSourcePile => SourceFakeItem != null;
            public Item PrototypeItem => Item != null ? Item : (SourceFakeItem != null ? SourceFakeItem.realItemPrefab : null);
            public Vector3 SourcePosition => Item != null
                ? Item.transform.position
                : (SourceFakeItem != null ? SourceFakeItem.transform.position : Vector3.zero);

            public bool IsStillAvailable()
            {
                if (Item != null)
                {
                    return Item.gameObject != null && Item.gameObject.activeInHierarchy && Item.itemState == ItemState.Ground && !Item.blockInteraction;
                }
                if (SourceFakeItem != null)
                {
                    return SourceFakeItem.gameObject != null &&
                           SourceFakeItem.gameObject.activeInHierarchy &&
                           !SourceFakeItem.pickedUp &&
                           SourceFakeItem.realItemPrefab != null;
                }
                return false;
            }
        }

        private sealed class TriggerForwarder : MonoBehaviour
        {
            public CompanionPrankController Owner;

            private void OnTriggerEnter(Collider other)
            {
                Owner?.HandleTriggerEnter(other);
            }
        }

        private CompanionConfig _config;
        private CompanionController _controller;
        private ManualLogSource _log;

        private GameObject _hitTriggerGo;
        private SphereCollider _hitTriggerCol;
        private ParticleSystem _hitVfx;
        private Material _hitVfxMat;

        // 伴侣受击物理弹飞 + 异常状态
        private float _nextHitReactAt = -999f;
        private readonly Dictionary<int, float> _ignoredItemIdsUntil = new Dictionary<int, float>();
        private readonly Dictionary<int, Vector3> _prevActiveItemPos = new Dictionary<int, Vector3>();
        private Transform _ignoredSourceFakeTf;
        private Vector3 _knockbackVel;
        private Vector3 _knockbackOffset;
        private float _knockbackSpinDeg;
        private float _knockbackSpinVel;

        private string _activeAilment = "none"; // "none" | "frosted" | "prickled" | "dizzy" | "bonked"
        private float _ailmentEndsAt;

        // 伴侣主动整活执行态
        private bool _isExecutingPrank;
        private Vector3 _prankFlyTargetPos;
        private Vector3 _prankLookTargetPos;
        private bool _hasPrankLookTarget;
        private Item _carriedPrankItem;
        private Item _recentlyThrownPrankItem;
        private float _recentlyThrownPrankUntil;
        private float _prankCooldownUntil;
        private readonly List<RecentCompanionThrow> _recentCompanionThrows = new List<RecentCompanionThrow>();

        // 伴侣自主挂起的“使坏备忘”状态与游戏端实时安全时机监听
        private bool _prankWatchActive;
        private string _prankWatchTargetSpec = "player";
        private string _prankWatchTargetLabel = "玩家";
        private string _prankWatchItemPref = string.Empty;
        private string _prankWatchArmedClock = string.Empty;
        private long _prankWatchArmedAtUnixMs;
        private int _prankWatchThrowsSinceArmed;
        private bool _prankWatchTargetSafe;
        private string _prankWatchUnsafeReason = string.Empty;
        private bool _prankWatchOpportunityReady;
        private readonly List<NearbyPrankItemDto> _prankWatchReadyItems = new List<NearbyPrankItemDto>();
        private float _nextPrankWatchEvalAt = -999f;
        private float _prankOpportunityCooldownUntil = -999f;
        private bool _wasOpportunityReadyLastTick;

        // 定期缓存附近可用整活道具（用于快照摘要，避免高频全场景扫描）
        private float _nextScanCacheAt = -999f;
        private readonly List<NearbyPrankItemDto> _cachedNearbyDtos = new List<NearbyPrankItemDto>();

        // 离线模式安全打闹反击 / 定时玩闹状态（受 OfflinePrankRetaliate 配置项控制）
        private bool _hasPendingOfflineRetaliation;
        private Character _pendingRetaliateTarget;
        private float _pendingRetaliateAt;
        private float _nextOfflineAutoPrankAt;

        public bool IsExecutingPrank => _isExecutingPrank;
        public Vector3 PrankFlyTargetPos => _prankFlyTargetPos;
        public bool HasPrankLookTarget => _hasPrankLookTarget;
        public Vector3 PrankLookTargetPos => _prankLookTargetPos;
        public bool IsPrankWatchActive => _prankWatchActive;

        public string ActiveAilment => Time.unscaledTime < _ailmentEndsAt ? _activeAilment : "none";
        public float AilmentRemainingSec => Mathf.Max(0f, _ailmentEndsAt - Time.unscaledTime);
        public float PrankCooldownRemainingSec => Mathf.Max(0f, _prankCooldownUntil - Time.unscaledTime);
        public float SpeedMultiplier => ActiveAilment == "frosted" ? 0.68f : (ActiveAilment == "dizzy" ? 0.82f : 1.0f);

        public void ClearAilment()
        {
            _activeAilment = "none";
            _ailmentEndsAt = 0f;
            _knockbackVel = Vector3.zero;
            _knockbackOffset = Vector3.zero;
            _knockbackSpinDeg = 0f;
            _knockbackSpinVel = 0f;
        }

        public float ResolveOnlinePrankCooldownSec()
        {
            if (_config == null || _config.PrankThrowCooldownSec == null) return 0f;
            float raw = _config.PrankThrowCooldownSec.Value;
            if (float.IsNaN(raw) || float.IsInfinity(raw) || raw <= 0.05f) return 0f;
            return Mathf.Clamp(raw, 0f, 300f);
        }

        private bool ShouldAutoClearPrankWatchOnThrow()
        {
            return _config != null && _config.AutoClearPrankWatchOnThrow != null && _config.AutoClearPrankWatchOnThrow.Value;
        }

        public void ClearPrankWatch(bool notify = true)
        {
            bool wasActive = _prankWatchActive;
            _prankWatchActive = false;
            _prankWatchTargetSpec = "player";
            _prankWatchTargetLabel = "玩家";
            _prankWatchItemPref = string.Empty;
            _prankWatchArmedClock = string.Empty;
            _prankWatchArmedAtUnixMs = 0L;
            _prankWatchThrowsSinceArmed = 0;
            _prankWatchTargetSafe = false;
            _prankWatchUnsafeReason = string.Empty;
            _prankWatchOpportunityReady = false;
            _wasOpportunityReadyLastTick = false;
            _prankWatchReadyItems.Clear();

            if (wasActive && notify)
            {
                OnPrankWatchChanged?.Invoke();
            }
        }

        public PrankWatchDto BuildPrankWatchDto()
        {
            if (!_prankWatchActive) return null;
            if (ResolveNormalizedMischiefMode() == "off") return null;

            return new PrankWatchDto
            {
                Active = true,
                Target = string.IsNullOrWhiteSpace(_prankWatchTargetSpec) ? "player" : _prankWatchTargetSpec,
                TargetLabel = string.IsNullOrWhiteSpace(_prankWatchTargetLabel) ? "玩家" : _prankWatchTargetLabel,
                ItemPreference = string.IsNullOrWhiteSpace(_prankWatchItemPref) ? null : _prankWatchItemPref,
                ArmedAtClock = _prankWatchArmedClock ?? string.Empty,
                ArmedAtMs = _prankWatchArmedAtUnixMs > 0L ? (long?)_prankWatchArmedAtUnixMs : null,
                ThrowsSinceArmed = _prankWatchThrowsSinceArmed > 0 ? (int?)_prankWatchThrowsSinceArmed : null,
                TargetSafe = _prankWatchTargetSafe,
                UnsafeReason = !_prankWatchTargetSafe && !string.IsNullOrWhiteSpace(_prankWatchUnsafeReason)
                    ? _prankWatchUnsafeReason
                    : null,
                OpportunityReady = _prankWatchOpportunityReady,
                ReadyItems = _prankWatchReadyItems.Count > 0 ? new List<NearbyPrankItemDto>(_prankWatchReadyItems) : null
            };
        }

        private RecentCompanionThrow RecordRecentCompanionThrow(
            Item item,
            string displayName,
            string kind,
            Character target,
            string targetLabel,
            Vector3 launchPos,
            Vector3 launchDir,
            float expectedFlightTime)
        {
            if (item == null) return null;
            float now = Time.unscaledTime;
            PruneRecentCompanionThrows(now);
            float ttl = kind == "banana" ? 22.0f : 5.5f;
            var rec = new RecentCompanionThrow
            {
                ItemInstanceId = item.GetInstanceID(),
                Item = item,
                ItemName = string.IsNullOrWhiteSpace(displayName) ? item.name : displayName,
                ItemKind = string.IsNullOrWhiteSpace(kind) ? "throwable" : kind,
                IntendedTarget = target,
                TargetLabel = string.IsNullOrWhiteSpace(targetLabel) ? "玩家" : targetLabel,
                LaunchPos = launchPos,
                LaunchDir = launchDir.sqrMagnitude > 0.001f ? launchDir.normalized : Vector3.forward,
                TargetStartPos = target != null ? target.Center : launchPos,
                ExpectedFlightTime = Mathf.Clamp(expectedFlightTime, 0.12f, 2.2f),
                LaunchedAt = now,
                ExpiresAt = now + ttl,
                ClosestApproachDist = float.MaxValue,
                OutcomeReported = false
            };
            _recentCompanionThrows.Add(rec);
            while (_recentCompanionThrows.Count > 8)
            {
                _recentCompanionThrows.RemoveAt(0);
            }
            return rec;
        }

        private void PruneRecentCompanionThrows(float now)
        {
            for (int i = _recentCompanionThrows.Count - 1; i >= 0; i--)
            {
                RecentCompanionThrow rec = _recentCompanionThrows[i];
                if (rec == null || now >= rec.ExpiresAt || rec.Item == null)
                {
                    _recentCompanionThrows.RemoveAt(i);
                }
            }
        }

        internal bool TryMatchRecentCompanionThrow(Item item, Character victim, out string itemName, out string itemKind)
        {
            itemName = string.Empty;
            itemKind = string.Empty;
            RecentCompanionThrow rec = FindRecentCompanionThrow(item, victim);
            if (rec == null) return false;
            itemName = rec.ItemName;
            itemKind = rec.ItemKind;
            return true;
        }

        internal void MarkRecentCompanionThrowOutcomeReported(Item item, Character victim)
        {
            RecentCompanionThrow rec = FindRecentCompanionThrow(item, victim);
            if (rec != null)
            {
                rec.OutcomeReported = true;
            }
        }

        private RecentCompanionThrow FindRecentCompanionThrow(Item item, Character victim)
        {
            float now = Time.unscaledTime;
            PruneRecentCompanionThrows(now);
            if (_recentCompanionThrows.Count == 0) return null;

            if (item != null)
            {
                int id = item.GetInstanceID();
                for (int i = _recentCompanionThrows.Count - 1; i >= 0; i--)
                {
                    RecentCompanionThrow rec = _recentCompanionThrows[i];
                    if (rec.Item == item || rec.ItemInstanceId == id)
                    {
                        return rec;
                    }
                }
            }

            if (victim != null)
            {
                Vector3 vPos = victim.Center;
                for (int i = _recentCompanionThrows.Count - 1; i >= 0; i--)
                {
                    RecentCompanionThrow rec = _recentCompanionThrows[i];
                    if (rec.Item == null) continue;
                    float dist = Vector3.Distance(rec.Item.transform.position, vPos);
                    if (dist <= 3.6f || (rec.IntendedTarget == victim && dist <= 5.2f && now - rec.LaunchedAt <= 3.5f))
                    {
                        return rec;
                    }
                }
            }

            return null;
        }

        private static bool IsItemStuckToCharacter(Item item, Character ch)
        {
            if (item == null || ch == null) return false;
            try
            {
                StickyItemComponent sticky = item.GetComponentInChildren<StickyItemComponent>(true);
                if (sticky != null && sticky.stuckToCharacter == ch) return true;
            }
            catch { }
            return false;
        }

        private static float DistanceToCharacterBody(Vector3 point, Character target)
        {
            if (target == null) return float.MaxValue;
            Vector3 segA = target.Center - Vector3.up * 0.55f;
            Vector3 segB = target.Head + Vector3.up * 0.16f;
            Vector3 ab = segB - segA;
            float lenSq = ab.sqrMagnitude;
            if (lenSq < 0.0001f) return Vector3.Distance(point, target.Center);
            float t = Mathf.Clamp01(Vector3.Dot(point - segA, ab) / lenSq);
            Vector3 closest = segA + ab * t;
            return Vector3.Distance(point, closest);
        }

        private static string FormatTargetDesc(Character target, string fallbackLabel)
        {
            if (target == null) return string.IsNullOrWhiteSpace(fallbackLabel) ? "目标" : fallbackLabel;
            string rawName = !string.IsNullOrWhiteSpace(target.characterName) ? target.characterName.Trim() : string.Empty;
            if (target.IsLocal)
            {
                return string.IsNullOrEmpty(rawName) ? "玩家" : $"玩家「{rawName}」";
            }
            return string.IsNullOrEmpty(rawName) ? (string.IsNullOrWhiteSpace(fallbackLabel) ? "队友" : fallbackLabel) : $"队友「{rawName}」";
        }

        /// <summary>
        /// 投掷后即时结果追踪（Flush 级别）：
        /// - 若触发布娃娃，由 RagdollEventPatch 标记 OutcomeReported=true 并负责即时推送，绝不重复；
        /// - 若出现非倒地直击、粘附、被玩家徒手接住、走位躲开或偏出未中，立刻以 high(Flush) 推送清晰客观结果给桌宠。
        /// </summary>
        private IEnumerator MonitorThrownPrankOutcomeRoutine(RecentCompanionThrow rec)
        {
            if (rec == null || rec.Item == null || rec.IntendedTarget == null) yield break;

            Item item = rec.Item;
            Character target = rec.IntendedTarget;
            string targetDesc = FormatTargetDesc(target, rec.TargetLabel);
            float maxWatchTime = Mathf.Clamp(rec.ExpectedFlightTime + 1.45f, 1.35f, 2.75f);

            Vector3 prevVel = item.rig != null ? item.rig.linearVelocity : Vector3.zero;
            float prevSpeed = prevVel.magnitude;
            float maxTargetHorizMove = 0f;
            bool suspectedDirectHit = false;
            float directHitDetectedAt = -1f;
            bool wasCaughtByTarget = false;
            bool wasStuckToTarget = false;

            while (!rec.OutcomeReported && (Time.unscaledTime - rec.LaunchedAt) < maxWatchTime)
            {
                yield return new WaitForFixedUpdate();
                if (rec.OutcomeReported) yield break;

                float now = Time.unscaledTime;
                float elapsed = now - rec.LaunchedAt;

                if (target == null || target.data == null || item == null || !item.gameObject.activeInHierarchy)
                {
                    break;
                }

                // 1) 目标直接徒手接住/捡起了道具
                if (target.data.currentItem == item)
                {
                    wasCaughtByTarget = true;
                    break;
                }

                // 2) 粘附类道具（仙人球等）已直接粘在目标身上
                if (IsItemStuckToCharacter(item, target))
                {
                    wasStuckToTarget = true;
                    // 等一小拍给 RPCA_Fall 优先上报倒地；未倒地再报粘附命中
                    yield return new WaitForSecondsRealtime(0.16f);
                    break;
                }

                Vector3 itemPos = item.transform.position;
                Vector3 curVel = item.rig != null ? item.rig.linearVelocity : Vector3.zero;
                float curSpeed = curVel.magnitude;

                float bodyDist = DistanceToCharacterBody(itemPos, target);
                if (bodyDist < rec.ClosestApproachDist)
                {
                    rec.ClosestApproachDist = bodyDist;
                }

                Vector3 moveDelta = target.Center - rec.TargetStartPos;
                moveDelta.y = 0f;
                float horizMove = moveDelta.magnitude;
                if (horizMove > maxTargetHorizMove) maxTargetHorizMove = horizMove;

                // 3) 检测未触发布娃娃的直接击中（靠近躯干/头部且发生明显减速或反弹偏折）
                if (!suspectedDirectHit && elapsed >= 0.06f && bodyDist <= 0.60f && prevSpeed >= 4.0f)
                {
                    bool speedDropped = curSpeed < prevSpeed * 0.68f;
                    bool deflected = curSpeed > 0.3f && Vector3.Dot(curVel / curSpeed, prevVel / prevSpeed) < 0.52f;
                    if (speedDropped || deflected)
                    {
                        suspectedDirectHit = true;
                        directHitDetectedAt = now;
                    }
                }

                if (suspectedDirectHit && now - directHitDetectedAt >= 0.24f)
                {
                    break;
                }

                // 4) 提前判定已飞过/落地停稳/弹远未中，尽早给出 Flush 反馈（通常 0.6~1.2 秒内）
                if (!suspectedDirectHit && elapsed >= Mathf.Max(0.45f, rec.ExpectedFlightTime + 0.24f))
                {
                    Vector3 relFromTarget = itemPos - target.Center;
                    bool passedBehind = Vector3.Dot(relFromTarget, rec.LaunchDir) > 1.35f &&
                                        Vector3.Dot(curVel, -relFromTarget) < -0.4f;
                    bool stoppedFar = elapsed >= rec.ExpectedFlightTime + 0.35f && curSpeed < 1.6f && bodyDist > 0.78f;
                    bool bouncedAway = elapsed >= rec.ExpectedFlightTime + 0.30f &&
                                       rec.ClosestApproachDist < 2.8f &&
                                       bodyDist > rec.ClosestApproachDist + 1.45f &&
                                       bodyDist > 1.35f;
                    if (passedBehind || stoppedFar || bouncedAway)
                    {
                        break;
                    }
                }

                prevVel = curVel;
                prevSpeed = curSpeed;
            }

            if (rec.OutcomeReported) yield break;
            rec.OutcomeReported = true;

            string summary;
            if (wasCaughtByTarget)
            {
                summary = $"{targetDesc}接住了{Loc.Name}丢出的「{rec.ItemName}」！";
            }
            else if (wasStuckToTarget)
            {
                summary = $"{Loc.Name}丢出的「{rec.ItemName}」命中并粘在了{targetDesc}身上。";
            }
            else if (suspectedDirectHit)
            {
                summary = $"{Loc.Name}丢出的「{rec.ItemName}」砸中了{targetDesc}，对方没有倒地。";
            }
            else if (rec.ItemKind == "banana")
            {
                float curDist = (item != null && target != null)
                    ? Vector3.Distance(item.transform.position, target.Center)
                    : rec.ClosestApproachDist;
                summary = $"{Loc.Name}丢出的「{rec.ItemName}」落在了{targetDesc}附近（距 {curDist:F1}m），暂时还没踩到。";
            }
            else
            {
                float nearDist = rec.ClosestApproachDist < 99f ? rec.ClosestApproachDist : 0f;
                if (maxTargetHorizMove >= 0.65f || nearDist <= 1.85f)
                {
                    summary = $"{Loc.Name}丢出的「{rec.ItemName}」擦身飞过，被{targetDesc}走位躲开了（最近距 {nearDist:F1}m）。";
                }
                else
                {
                    summary = $"{Loc.Name}丢出的「{rec.ItemName}」没有砸中{targetDesc}（最近距 {nearDist:F1}m）。";
                }
            }

            _log?.LogInfo($"[Prank:Outcome] {summary}");
            OnPrankNarrativeEdge?.Invoke("prank_throw_outcome", "high", summary);
        }

        public void SetHitTriggerEnabled(bool enabled)
        {
            if (_hitTriggerGo != null && _hitTriggerGo.activeSelf != enabled)
            {
                _hitTriggerGo.SetActive(enabled);
            }
            if (!enabled)
            {
                _hasPendingOfflineRetaliation = false;
                _pendingRetaliateTarget = null;
            }
        }

        public string ResolveNormalizedOfflinePrankMode()
        {
            string raw = _config != null ? (_config.OfflinePrankRetaliate.Value ?? "retaliate_only").Trim().ToLowerInvariant() : "retaliate_only";
            if (raw == "off" || raw == "disabled" || raw == "none") return "off";
            if (raw == "playful_auto" || raw == "auto") return "playful_auto";
            return "retaliate_only";
        }

        public event Action<string, string, string> OnPrankNarrativeEdge;
        public event Action OnPrankWatchChanged;

        public void Initialize(CompanionConfig config, CompanionController controller, ManualLogSource log)
        {
            _config = config;
            _controller = controller;
            _log = log;

            BuildHitTriggerAndVfx();
        }

        private void BuildHitTriggerAndVfx()
        {
            if (_hitTriggerGo != null) return;

            _hitTriggerGo = new GameObject("CompanionHitTrigger");
            _hitTriggerGo.transform.SetParent(transform, false);
            _hitTriggerGo.transform.localPosition = Vector3.zero;
            // Ignore Raycast 层（Layer 2）：彻底移出《PEAK》原版 Interaction.DoInteractableRaycasts 所用的
            // HelperFunctions.AllPhysical (Terrain|Map|Default|Character|Rope) + QueryTriggerInteraction.Collide 掩码，
            // 根治伴侣悬停/贴贴在镜头前时截断玩家物品交互射线导致交互角度刁钻的问题！
            int ignoreRaycastLayer = LayerMask.NameToLayer("Ignore Raycast");
            _hitTriggerGo.layer = ignoreRaycastLayer >= 0 ? ignoreRaycastLayer : 2;

            _hitTriggerCol = _hitTriggerGo.AddComponent<SphereCollider>();
            _hitTriggerCol.isTrigger = true;
            _hitTriggerCol.radius = 0.40f;

            var rb = _hitTriggerGo.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;
            rb.detectCollisions = true;

            var fwd = _hitTriggerGo.AddComponent<TriggerForwarder>();
            fwd.Owner = this;

            // 轻量受击爆散粒子（冰晶/刺火花/紫晕星）
            var vfxGo = new GameObject("CompanionHitBurstVfx");
            vfxGo.transform.SetParent(transform, false);
            _hitVfx = vfxGo.AddComponent<ParticleSystem>();
            var main = _hitVfx.main;
            main.playOnAwake = false;
            main.loop = false;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.35f, 0.72f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(1.4f, 3.6f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.055f, 0.115f);
            main.gravityModifier = 0.65f;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = 48;

            var emission = _hitVfx.emission;
            emission.enabled = false;

            var shape = _hitVfx.shape;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.14f;

            var sizeOverLife = _hitVfx.sizeOverLifetime;
            sizeOverLife.enabled = true;
            sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(
                new Keyframe(0f, 1f),
                new Keyframe(1f, 0f)));

            var rend = _hitVfx.GetComponent<ParticleSystemRenderer>();
            if (rend != null)
            {
                Shader sh = Shader.Find("Universal Render Pipeline/Particles/Unlit") ??
                            Shader.Find("Particles/Standard Unlit") ??
                            Shader.Find("Sprites/Default");
                if (sh != null)
                {
                    _hitVfxMat = new Material(sh) { hideFlags = HideFlags.DontUnloadUnusedAsset };
                    rend.sharedMaterial = _hitVfxMat;
                }
                rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                rend.receiveShadows = false;
            }
        }

        public string ResolveNormalizedMischiefMode()
        {
            string raw = _config != null ? (_config.MischiefMode.Value ?? "playful").Trim().ToLowerInvariant() : "playful";
            if (raw == "off" || raw == "disabled" || raw == "none") return "off";
            if (raw == "chaotic" || raw == "chaos" || raw == "full") return "chaotic";
            return "playful";
        }

        public void Tick(float dt)
        {
            float safeDt = Mathf.Clamp(dt, 0.0001f, 0.1f);

            if (_activeAilment != "none" && Time.unscaledTime >= _ailmentEndsAt)
            {
                _activeAilment = "none";
            }

            // 阻尼受击弹飞与翻滚恢复
            if (_knockbackVel.sqrMagnitude > 0.0001f || _knockbackOffset.sqrMagnitude > 0.0001f)
            {
                _knockbackOffset += _knockbackVel * safeDt;
                _knockbackVel = Vector3.Lerp(_knockbackVel, Vector3.zero, 1f - Mathf.Exp(-7.5f * safeDt));
                _knockbackOffset = Vector3.Lerp(_knockbackOffset, Vector3.zero, 1f - Mathf.Exp(-5.2f * safeDt));
                if (_knockbackOffset.magnitude > 1.35f)
                {
                    _knockbackOffset = _knockbackOffset.normalized * 1.35f;
                }
                if (_knockbackVel.sqrMagnitude < 0.0005f && _knockbackOffset.sqrMagnitude < 0.0005f)
                {
                    _knockbackVel = Vector3.zero;
                    _knockbackOffset = Vector3.zero;
                }
            }

            if (Mathf.Abs(_knockbackSpinDeg) > 0.1f || Mathf.Abs(_knockbackSpinVel) > 0.5f)
            {
                _knockbackSpinDeg += _knockbackSpinVel * safeDt;
                _knockbackSpinVel = Mathf.Lerp(_knockbackSpinVel, 0f, 1f - Mathf.Exp(-6.5f * safeDt));
                _knockbackSpinDeg = Mathf.Lerp(_knockbackSpinDeg, 0f, 1f - Mathf.Exp(-5.5f * safeDt));
            }
            else
            {
                _knockbackSpinDeg = 0f;
                _knockbackSpinVel = 0f;
            }

            if (_hitTriggerCol != null)
            {
                bool triggerShouldBeActive =
                    _config != null &&
                    _config.EnableCompanionHitReaction.Value &&
                    _controller != null &&
                    _controller.IsVisible &&
                    !_controller.MergedWithPlayer &&
                    _controller.InteractionState != CompanionInteractionState.Attached &&
                    _controller.InteractionState != CompanionInteractionState.GripRescue &&
                    _controller.InteractionState != CompanionInteractionState.Merged;
                if (_hitTriggerCol.enabled != triggerShouldBeActive)
                {
                    _hitTriggerCol.enabled = triggerShouldBeActive;
                }
                if (_config != null)
                {
                    _hitTriggerCol.radius = Mathf.Clamp(_config.CompanionScale.Value * 1.15f, 0.34f, 0.72f);
                }
            }
        }

        /// <summary>
        /// 物理帧连续扫描高速活跃飞行物（如 throwForceMultiplier=1.5、单帧位移达 0.5m+ 的雪球）：
        /// 彻底解决 Unity PhysX 不对 isTrigger 球体做 CCD 防穿透导致的雪球高速穿模砸不到问题。
        /// </summary>
        private void FixedUpdate()
        {
            SweepActiveProjectilesForHit();
        }

        private void SweepActiveProjectilesForHit()
        {
            List<Item> activeItems = Item.ALL_ACTIVE_ITEMS;
            if (activeItems == null || activeItems.Count == 0)
            {
                if (_prevActiveItemPos.Count > 0) _prevActiveItemPos.Clear();
                return;
            }

            bool canReact =
                _config != null &&
                _config.EnableCompanionHitReaction.Value &&
                _controller != null &&
                _controller.IsVisible &&
                !_controller.MergedWithPlayer &&
                _controller.InteractionState != CompanionInteractionState.Attached &&
                _controller.InteractionState != CompanionInteractionState.GripRescue &&
                _controller.InteractionState != CompanionInteractionState.Merged &&
                (CutsceneCompanionDirector.Instance == null || !CutsceneCompanionDirector.Instance.IsCutsceneActive) &&
                Time.unscaledTime >= _nextHitReactAt;

            Vector3 compPos = transform.position;
            float triggerRadius = _hitTriggerCol != null ? Mathf.Max(_hitTriggerCol.radius, 0.40f) : 0.42f;

            for (int i = activeItems.Count - 1; i >= 0; i--)
            {
                Item it = activeItems[i];
                if (it == null || it.gameObject == null || !it.gameObject.activeInHierarchy) continue;

                int id = it.GetInstanceID();
                Vector3 curPos = it.transform.position;
                bool hasPrev = _prevActiveItemPos.TryGetValue(id, out Vector3 prevPos);
                _prevActiveItemPos[id] = curPos;

                if (!canReact) continue;
                if (it.itemState != ItemState.Ground) continue;
                Rigidbody rig = it.rig;
                if (rig == null || rig.isKinematic) continue;

                Vector3 vel = rig.linearVelocity;
                float speed = vel.magnitude;
                if (speed < MinChargedThrowHitSpeed || speed > MaxPlausibleHitSpeed) continue;

                if (!hasPrev || (curPos - prevPos).sqrMagnitude > 16.0f)
                {
                    prevPos = curPos - vel * Mathf.Clamp(Time.fixedDeltaTime, 0.01f, 0.05f);
                }

                float itemRadius = MeasureProjectileHitRadius(it);
                float hitRadius = triggerRadius + itemRadius;
                float segDist = DistancePointToSegment(compPos, prevPos, curPos);
                if (segDist <= hitRadius)
                {
                    if (TryProcessHitFromItem(it, prevPos))
                    {
                        canReact = false;
                    }
                }
            }

            if (_prevActiveItemPos.Count > 48)
            {
                _prevActiveItemPos.Clear();
            }
        }

        internal static float DistancePointToSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float lenSq = ab.sqrMagnitude;
            if (lenSq < 0.00001f) return Vector3.Distance(p, a);
            float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / lenSq);
            return Vector3.Distance(p, a + ab * t);
        }

        internal static float MeasureProjectileHitRadius(Item item)
        {
            if (item == null) return 0.16f;
            if (item.GetComponentInChildren<Basketball>(true) != null) return 0.25f;
            if (item.GetComponentInChildren<Frisbee>(true) != null) return 0.22f;
            if (item.GetComponentInChildren<Snowball>(true) != null) return 0.18f;
            return 0.17f;
        }

        /// <summary>
        /// 返回叠加在 VisualAnchor 上的受击弹飞位移、异常发抖/歪飞偏移、额外滚转角及视觉染色。
        /// </summary>
        public void EvaluateVisualModifiers(
            out Vector3 worldOffset,
            out Vector3 localJitter,
            out float extraRollDeg,
            out Color ailmentTint)
        {
            worldOffset = _knockbackOffset;
            localJitter = Vector3.zero;
            extraRollDeg = _knockbackSpinDeg;
            ailmentTint = Color.white;

            string ailment = ActiveAilment;
            if (ailment == "none") return;

            float t = Time.unscaledTime;
            float remain = AilmentRemainingSec;
            float fade = Mathf.Clamp01(remain / 1.2f);

            switch (ailment)
            {
                case "frosted":
                    // 沾霜打哆嗦：轻柔短颤 + 冷冰蓝微晕（控制振幅，避免高频剧烈抖屏）
                    localJitter = new Vector3(Mathf.Sin(t * 28f) * 0.008f, Mathf.Cos(t * 22f) * 0.005f, 0f) * fade;
                    extraRollDeg += Mathf.Sin(t * 24f) * 1.8f * fade;
                    ailmentTint = Color.Lerp(Color.white, new Color(0.74f, 0.90f, 1.0f, 1f), 0.58f * fade);
                    break;
                case "prickled":
                    // 被仙人球扎中：间歇甩刺慌张抖动 + 暖红痛感
                    float burst = Mathf.Clamp01(Mathf.Sin(t * 6.5f) * 1.6f);
                    localJitter = new Vector3(Mathf.Sin(t * 58f) * 0.024f, Mathf.Abs(Mathf.Cos(t * 42f)) * 0.018f, 0f) * burst * fade;
                    extraRollDeg += Mathf.Sin(t * 46f) * 9.0f * burst * fade;
                    ailmentTint = Color.Lerp(Color.white, new Color(1.0f, 0.80f, 0.74f, 1f), 0.42f * fade);
                    break;
                case "dizzy":
                    // 毒蝎/蜂巢晕眩：歪斜画圈摇晃 + 淡紫毒晕
                    localJitter = new Vector3(Mathf.Sin(t * 4.2f) * 0.045f, Mathf.Cos(t * 3.1f) * 0.032f, 0f) * fade;
                    extraRollDeg += Mathf.Sin(t * 3.6f) * 14f * fade;
                    ailmentTint = Color.Lerp(Color.white, new Color(0.86f, 0.74f, 1.0f, 1f), 0.52f * fade);
                    break;
                case "bonked":
                    // 砸懵短暂晕晃
                    extraRollDeg += Mathf.Sin(t * 14f) * 8.5f * fade;
                    break;
            }
        }

        public List<NearbyPrankItemDto> GetNearbyPrankItemsSnapshot(bool forceRefresh = false)
        {
            string mode = ResolveNormalizedMischiefMode();
            if (mode == "off")
            {
                _cachedNearbyDtos.Clear();
                return new List<NearbyPrankItemDto>();
            }

            if (forceRefresh || Time.unscaledTime >= _nextScanCacheAt)
            {
                _nextScanCacheAt = Time.unscaledTime + 1.8f;
                _cachedNearbyDtos.Clear();
                List<PrankItemCandidate> found = ScanNearbyGroundCandidates(mode == "chaotic");

                // 按「物品种类 + 展示名 + 是否雪堆/野生源」分组聚合：
                // 彻底避免成堆雪球（如 20+ 个）占满前 5 槽导致篮球、飞盘、香蕉皮等被截断不可见！
                var groupIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                const int MaxDistinctTypes = 12;
                for (int i = 0; i < found.Count; i++)
                {
                    PrankItemCandidate c = found[i];
                    string key = $"{c.Kind}|{c.DisplayName}|{(c.IsSourcePile ? 1 : 0)}";
                    if (groupIndex.TryGetValue(key, out int existingIdx))
                    {
                        NearbyPrankItemDto dto = _cachedNearbyDtos[existingIdx];
                        dto.Count = (dto.Count ?? 1) + 1;
                        float d = (float)Math.Round(c.Distance, 1);
                        if (d < dto.DistanceMeters) dto.DistanceMeters = d;
                    }
                    else if (_cachedNearbyDtos.Count < MaxDistinctTypes)
                    {
                        groupIndex[key] = _cachedNearbyDtos.Count;
                        _cachedNearbyDtos.Add(new NearbyPrankItemDto
                        {
                            Name = c.DisplayName,
                            Kind = c.Kind,
                            Tier = c.Tier,
                            DistanceMeters = (float)Math.Round(c.Distance, 1),
                            Count = 1,
                            IsSourcePile = c.IsSourcePile ? (bool?)true : null
                        });
                    }
                }
            }

            return new List<NearbyPrankItemDto>(_cachedNearbyDtos);
        }

        private static List<PrankItemCandidate> BuildDiverseProbeList(List<PrankItemCandidate> candidates, int maxProbes = 12)
        {
            var result = new List<PrankItemCandidate>();
            if (candidates == null || candidates.Count == 0) return result;

            var buckets = new List<List<PrankItemCandidate>>();
            var bucketMap = new Dictionary<string, List<PrankItemCandidate>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < candidates.Count; i++)
            {
                PrankItemCandidate c = candidates[i];
                if (c == null) continue;
                string key = $"{c.Kind}|{(c.IsSourcePile ? 1 : 0)}";
                if (!bucketMap.TryGetValue(key, out List<PrankItemCandidate> list))
                {
                    list = new List<PrankItemCandidate>();
                    bucketMap[key] = list;
                    buckets.Add(list);
                }
                list.Add(c);
            }

            int depth = 0;
            while (result.Count < maxProbes)
            {
                bool addedAny = false;
                for (int b = 0; b < buckets.Count && result.Count < maxProbes; b++)
                {
                    if (depth < buckets[b].Count)
                    {
                        result.Add(buckets[b][depth]);
                        addedAny = true;
                    }
                }
                if (!addedAny) break;
                depth++;
            }

            return result;
        }

        // ======================== 第一层：双向受击检测与异常反应 ========================

        public static void ApplyThrownDataForCompanion(Item item, Character local, bool aimedAtLocalPlayer)
        {
            if (item == null) return;
            // 砸向本地玩家时置空 lastThrownCharacter 避免被原版“不砸自己”过滤，同时写满 lastThrownAmount=1.0 使仙人球等可正常粘附生效
            SetThrownFields(item, Time.time, 1.0f, aimedAtLocalPlayer ? null : local);
            if (!aimedAtLocalPlayer && item.photonView != null && local != null && local.photonView != null)
            {
                try
                {
                    item.photonView.RPC("RPC_SetThrownData", RpcTarget.All, local.photonView.ViewID, 1.0f);
                }
                catch { }
            }
        }

        internal static void ApplyMasterAuthoritativeThrowMetadata(Item item, Character thrower, int throwerViewId, bool aimedAtOwnerNullThrower)
        {
            if (item == null) return;
            SetThrownFields(item, Time.time, 1.0f, aimedAtOwnerNullThrower ? null : thrower);
            if (!aimedAtOwnerNullThrower && item.photonView != null && throwerViewId > 0)
            {
                try
                {
                    item.photonView.RPC("RPC_SetThrownData", RpcTarget.All, throwerViewId, 1.0f);
                }
                catch { }
            }
            MarkBonkableAndGlobalThrown(item);
        }

        public void RegisterCompanionIgnoredItem(Item item, float durationSec = 3.2f)
        {
            if (item == null) return;
            float now = Time.unscaledTime;
            _ignoredItemIdsUntil[item.GetInstanceID()] = now + Mathf.Clamp(durationSec, 0.5f, 15f);
            if (_ignoredItemIdsUntil.Count > 24)
            {
                List<int> expired = null;
                foreach (var kv in _ignoredItemIdsUntil)
                {
                    if (now >= kv.Value)
                    {
                        if (expired == null) expired = new List<int>();
                        expired.Add(kv.Key);
                    }
                }
                if (expired != null)
                {
                    for (int i = 0; i < expired.Count; i++) _ignoredItemIdsUntil.Remove(expired[i]);
                }
            }
        }

        private bool IsIgnoredOwnItem(Item item)
        {
            if (item == null) return false;
            int id = item.GetInstanceID();
            if (_ignoredItemIdsUntil.TryGetValue(id, out float until))
            {
                if (Time.unscaledTime < until) return true;
                _ignoredItemIdsUntil.Remove(id);
            }
            return false;
        }

        private static bool IsItemStuckToBody(Item item)
        {
            if (item == null) return false;
            try
            {
                StickyItemComponent sticky = item.GetComponentInChildren<StickyItemComponent>(true);
                if (sticky != null)
                {
                    if (sticky.stuckToCharacter != null) return true;
                    if (StickyStuckField != null && StickyStuckField.GetValue(sticky) is bool isStuck && isStuck) return true;
                    if (StickyTransformField != null && StickyTransformField.GetValue(sticky) is Transform tf && tf != null) return true;
                }
            }
            catch { }
            return false;
        }

        private void HandleTriggerEnter(Collider other)
        {
            if (other == null) return;
            Item hitItem = null;
            try
            {
                if (!Item.TryGetItemFromCollider(other, out hitItem) || hitItem == null)
                {
                    hitItem = other.GetComponentInParent<Item>();
                }
            }
            catch
            {
                hitItem = other.GetComponentInParent<Item>();
            }
            if (hitItem == null) return;

            Vector3? prevPos = _prevActiveItemPos.TryGetValue(hitItem.GetInstanceID(), out Vector3 p) ? (Vector3?)p : null;
            TryProcessHitFromItem(hitItem, prevPos);
        }

        private bool TryProcessHitFromItem(Item hitItem, Vector3? prevPosOverride)
        {
            if (hitItem == null || _config == null || !_config.EnableCompanionHitReaction.Value) return false;
            if (_controller == null || !_controller.IsVisible || _controller.MergedWithPlayer) return false;
            if (_controller.InteractionState == CompanionInteractionState.Attached ||
                _controller.InteractionState == CompanionInteractionState.GripRescue ||
                _controller.InteractionState == CompanionInteractionState.Merged)
                return false;
            if (CutsceneCompanionDirector.Instance != null && CutsceneCompanionDirector.Instance.IsCutsceneActive)
                return false;
            if (Time.unscaledTime < _nextHitReactAt) return false;

            if (hitItem == _carriedPrankItem) return false;
            if (hitItem == _recentlyThrownPrankItem && Time.unscaledTime < _recentlyThrownPrankUntil) return false;
            if (IsIgnoredOwnItem(hitItem)) return false;
            if (hitItem.itemState != ItemState.Ground) return false;
            // 忽略已经粘附在玩家/队友身上的仙人球/黏附物（防止身体随动产生的 90~150 m/s 物理瞬移假速度误判！）
            if (IsItemStuckToBody(hitItem)) return false;

            Rigidbody rig = hitItem.rig;
            if (rig == null || rig.isKinematic) return false;
            Vector3 vel = rig.linearVelocity;
            float speed = vel.magnitude;
            // 过滤不可能的物理穿模/生成瞬移假速度尖峰（正常投掷极限不超过 ~38 m/s）
            if (speed > MaxPlausibleHitSpeed || speed < MinChargedThrowHitSpeed) return false;

            // 结合上一物理帧位置校验接近方向：
            // 高速雪球（20-30 m/s）进入触发球时可能已越过伴侣球心，仅在「上一帧和当前帧均背离伴侣」时才判定为背向远离！
            Vector3 curPos = hitItem.transform.position;
            Vector3 prevPos = prevPosOverride ?? (curPos - vel * Mathf.Clamp(Time.fixedDeltaTime, 0.01f, 0.05f));
            Vector3 velDir = vel / speed;
            Vector3 toCompCur = transform.position - curPos;
            Vector3 toCompPrev = transform.position - prevPos;
            bool movingAwayCur = toCompCur.sqrMagnitude > 0.04f && Vector3.Dot(velDir, toCompCur.normalized) < -0.05f;
            bool movingAwayPrev = toCompPrev.sqrMagnitude > 0.04f && Vector3.Dot(velDir, toCompPrev.normalized) < -0.10f;
            if (movingAwayCur && movingAwayPrev)
            {
                return false;
            }

            float thrownAt = GetLastThrownTime(hitItem);
            float thrownAge = thrownAt > 0f ? (Time.time - thrownAt) : float.MaxValue;
            bool recentlyThrown = thrownAt > 0f && thrownAge <= 3.8f;
            float thrownAmount = GetLastThrownAmount(hitItem);
            Character thrower = GetLastThrownCharacter(hitItem);

            // 严格区分「蓄力整蛊投掷」与「拿起/短按 Q 轻放」：
            // PEAK 原版轻放（Q 短按）也会调用 RPC_SetThrownData(viewID, 0f)，其 lastThrownAmount == 0f；
            // 仅当存在明确蓄力投掷（lastThrownAmount >= 0.10 且速度 >= 6.5 m/s），
            // 或未蓄力但真正高速砸落（刚放下 1.2s 内 >= 12.5 m/s / 其余 >= 10.5 m/s / 环境飞来 >= 9.5 m/s）才判定被砸中。
            bool isChargedThrow = recentlyThrown && thrownAmount >= MinChargedThrowAmount;
            if (isChargedThrow)
            {
                if (speed < MinChargedThrowHitSpeed)
                    return false;
            }
            else if (thrower != null && recentlyThrown)
            {
                float minDropSpeed = thrownAge <= 1.2f ? MinUnchargedRecentDropHitSpeed : MinUnchargedDropHitSpeed;
                if (speed < minDropSpeed)
                    return false;
            }
            else
            {
                if (speed < MinAmbientHitSpeed)
                    return false;
            }

            bool alreadyStunned = _controller.InteractionState == CompanionInteractionState.StunnedPhysics;

            ClassifyItem(hitItem, out string displayName, out string kind, out _, out _);
            string actorActionText;
            if (thrower == null)
            {
                actorActionText = $"飞来的「{displayName}」";
            }
            else if (thrower.IsLocal)
            {
                string localName = !string.IsNullOrWhiteSpace(thrower.characterName) ? thrower.characterName.Trim() : string.Empty;
                actorActionText = string.IsNullOrEmpty(localName)
                    ? $"玩家用「{displayName}」"
                    : $"玩家「{localName}」用「{displayName}」";
            }
            else
            {
                string tName = !string.IsNullOrWhiteSpace(thrower.characterName) ? thrower.characterName.Trim() : "队友";
                actorActionText = $"队友「{tName}」用「{displayName}」";
            }

            // 物理击退方向与动量计算
            Vector3 knockDir = speed > 0.2f ? vel.normalized : (transform.position - hitItem.transform.position).normalized;
            if (knockDir.sqrMagnitude < 0.01f) knockDir = Vector3.up;

            // 仅在单机或本机拥有该物品 Photon 所有权时给柔和弹开反馈，绝不越权改写远端属主刚体速度引发联机拉回抖动
            if (rig != null && !rig.isKinematic && (!PhotonNetwork.InRoom || hitItem.photonView == null || hitItem.photonView.IsMine))
            {
                try
                {
                    rig.linearVelocity = Vector3.Reflect(vel, -knockDir) * 0.32f + Vector3.up * 0.6f;
                }
                catch { }
            }

            // 按物品分化伴侣异常反应、粒子色与真实物理眩晕时长（事件文本仅陈述客观事实，不夹带规则说明）
            string ailmentDesc;
            Color burstColor;
            bool triggerStunPhysics = false;
            float stunPhysicsDurationSec = 0f;

            switch (kind)
            {
                case "snowball":
                    _activeAilment = "frosted";
                    _ailmentEndsAt = Time.unscaledTime + 5.5f;
                    triggerStunPhysics = speed >= 7.5f;
                    stunPhysicsDurationSec = 4.5f;
                    ailmentDesc = triggerStunPhysics
                        ? "被砸飞滚落，浑身沾霜发抖，晕眩约 4.5 秒"
                        : "浑身沾霜发抖约 5.5 秒";
                    burstColor = new Color(0.76f, 0.94f, 1.0f, 1f);
                    _controller.SetExpressionTimed("surprised", 5.5f, playVfx: true, forceVfx: true);
                    break;
                case "cactus":
                    _activeAilment = "prickled";
                    _ailmentEndsAt = Time.unscaledTime + 10.0f;
                    triggerStunPhysics = speed >= 7.5f;
                    stunPhysicsDurationSec = 5.5f;
                    ailmentDesc = triggerStunPhysics
                        ? "被砸飞滚落并扎了一身刺，晕眩约 5.5 秒"
                        : "被扎了一身刺，慌张抖动约 10 秒";
                    burstColor = new Color(1.0f, 0.56f, 0.30f, 1f);
                    _controller.SetExpressionTimed("worried", 6.5f, playVfx: true, forceVfx: true);
                    break;
                case "scorpion":
                case "beehive":
                    _activeAilment = "dizzy";
                    _ailmentEndsAt = Time.unscaledTime + 10.0f;
                    triggerStunPhysics = true;
                    stunPhysicsDurationSec = 8.5f;
                    ailmentDesc = kind == "scorpion"
                        ? "被蛰晕并飞出翻滚，晕眩约 8.5 秒"
                        : "被砸晕并飞出翻滚，晕眩约 8.5 秒";
                    burstColor = new Color(0.84f, 0.52f, 1.0f, 1f);
                    _controller.SetExpressionTimed("worried", 8.5f, playVfx: true, forceVfx: true);
                    break;
                default:
                    _activeAilment = "bonked";
                    _ailmentEndsAt = Time.unscaledTime + 5.2f;
                    triggerStunPhysics = true;
                    stunPhysicsDurationSec = 5.0f;
                    ailmentDesc = "被砸晕并飞出翻滚，晕眩约 5 秒";
                    burstColor = new Color(1.0f, 0.88f, 0.38f, 1f);
                    _controller.SetExpressionTimed("surprised", 5.2f, playVfx: true, forceVfx: true);
                    break;
            }

            // 按物理眩晕时长自适应受击冷却（晕眩结束约 0.8s 后即可再次互砸打雪仗，避免硬等 10s 出现「起身回面前却砸不到」的假免疫；
            // 模型侧 Token 节流已由 World 端 7s companion_hit_by_item 冷却独立保护）。
            _nextHitReactAt = Time.unscaledTime + (triggerStunPhysics ? (stunPhysicsDurationSec + 0.8f) : 2.0f);

            if (triggerStunPhysics)
            {
                // 若正在偷拿整活道具被玩家先下手为强打晕，立刻松手掉落道具！
                if (_carriedPrankItem != null)
                {
                    TrySetItemKinematicNetworked(_carriedPrankItem, false, _carriedPrankItem.transform.position, _carriedPrankItem.transform.rotation);
                    _carriedPrankItem = null;
                }

                // 真实动量沿来球方向飞出 + 自然抛起与旋转翻滚角速度
                float launchSpeed = Mathf.Clamp(speed * 0.68f, 4.6f, 16.5f);
                float loftUp = Mathf.Clamp(speed * 0.16f + 1.35f, 1.8f, 4.6f);
                Vector3 launchVel = knockDir * launchSpeed + Vector3.up * loftUp;
                Vector3 rollAxis = Vector3.Cross(Vector3.up, knockDir);
                if (rollAxis.sqrMagnitude < 0.01f) rollAxis = Vector3.right;
                Vector3 angularVel = rollAxis.normalized * Mathf.Clamp(speed * 0.95f, 5.5f, 16.0f)
                    + UnityEngine.Random.insideUnitSphere * 3.8f;

                _knockbackVel = Vector3.zero;
                _knockbackOffset = Vector3.zero;
                _knockbackSpinDeg = 0f;
                _knockbackSpinVel = 0f;

                if (alreadyStunned)
                {
                    _controller.ApplyStunnedPhysicsImpulse(launchVel * 0.72f, angularVel * 0.75f, stunPhysicsDurationSec);
                }
                else
                {
                    _controller.EnterStunnedPhysics(launchVel, angularVel, stunPhysicsDurationSec, _activeAilment);
                }
            }
            else
            {
                float impulse = Mathf.Clamp(speed * 0.42f, 2.2f, 6.2f);
                _knockbackVel = knockDir * impulse + Vector3.up * 0.9f;
                _knockbackSpinVel = (UnityEngine.Random.value < 0.5f ? -1f : 1f) * Mathf.Clamp(speed * 65f, 320f, 780f);
            }

            EmitHitBurst(burstColor, kind == "snowball" ? 26 : 18);
            _controller.SfxSynth?.PlayBubblePop();

            string summary =
                $"{actorActionText}砸中了{Loc.Name}（{speed:F1} m/s），{Loc.Name}{ailmentDesc}。";
            _log?.LogInfo($"[Prank:Hit] {summary}");

            // 若离线无桌宠时给一条可爱气泡反馈，并在开启离线反击模式时记下反击对象；在线模式不代写台词，直接高优推送事实事件！
            if (!_controller.IsBridgeOnline)
            {
                if (_config.EnableOfflineBubbles.Value)
                {
                    string actionKeyName = _config != null && !string.IsNullOrWhiteSpace(_config.CompanionActionKey.Value)
                        ? _config.CompanionActionKey.Value.Trim()
                        : "C";
                    string offlineText = kind == "snowball"
                        ? Loc.T("呜哇好冰！！谁拿雪球砸我！", "Brrr so cold!! Who threw that snowball?!")
                        : (kind == "cactus"
                            ? Loc.T("好痛好痛！别拿仙人球扔我呀！", "Ow ow ow! Don't throw a cactus at me!")
                            : Loc.F("哎哟喂——飞出去了！快按 {0} 叫我回来！", "Whoa— I'm flying! Press {0} to call me back!", actionKeyName));
                    _controller.ShowRescueBubble(offlineText, "surprised");
                }

                if (ResolveNormalizedMischiefMode() != "off" &&
                    ResolveNormalizedOfflinePrankMode() != "off" &&
                    thrower != null)
                {
                    _hasPendingOfflineRetaliation = true;
                    _pendingRetaliateTarget = thrower;
                    _pendingRetaliateAt = Time.unscaledTime + (triggerStunPhysics ? stunPhysicsDurationSec + 1.5f : 1.8f);
                }
            }

            OnPrankNarrativeEdge?.Invoke("companion_hit_by_item", "high", summary);
            return true;
        }

        internal static Color ResolveHitBurstColor(string kind)
        {
            switch ((kind ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "snowball":
                case "frosted":
                    return new Color(0.76f, 0.94f, 1.0f, 1f);
                case "cactus":
                case "prickled":
                    return new Color(1.0f, 0.56f, 0.30f, 1f);
                case "scorpion":
                case "beehive":
                case "dizzy":
                    return new Color(0.84f, 0.52f, 1.0f, 1f);
                default:
                    return new Color(1.0f, 0.88f, 0.38f, 1f);
            }
        }

        /// <summary>
        /// 供联机远端伴侣（RemoteCompanionProxy）使用：仅当【本地玩家刚刚高速丢出】的道具在本地画面中命中队友伴侣时，
        /// 立即计算出与本地一致的弹飞初速/角速度/粒子色，供投掷端 0ms 本地预判并发送可靠受击同步请求给队友端。
        /// </summary>
        internal static bool TryEvaluateLocalPlayerThrowHitItem(
            Item hitItem,
            Vector3 targetPos,
            Vector3? prevPosOverride,
            out Vector3 launchVel,
            out Vector3 angularVel,
            out string itemName,
            out string itemKind,
            out float impactSpeed,
            out string throwerName,
            out Color burstColor)
        {
            launchVel = Vector3.zero;
            angularVel = Vector3.zero;
            itemName = string.Empty;
            itemKind = "bonked";
            impactSpeed = 0f;
            throwerName = string.Empty;
            burstColor = ResolveHitBurstColor("bonked");

            if (hitItem == null || hitItem.itemState != ItemState.Ground || IsItemStuckToBody(hitItem))
                return false;

            Rigidbody rig = hitItem.rig;
            if (rig == null || rig.isKinematic) return false;

            Vector3 vel = rig.linearVelocity;
            float speed = vel.magnitude;
            if (speed > MaxPlausibleHitSpeed || speed < MinChargedThrowHitSpeed) return false;

            Vector3 curPos = hitItem.transform.position;
            Vector3 prevPos = prevPosOverride ?? (curPos - vel * Mathf.Clamp(Time.fixedDeltaTime, 0.01f, 0.05f));
            Vector3 velDir = vel / speed;
            Vector3 toTargetCur = targetPos - curPos;
            Vector3 toTargetPrev = targetPos - prevPos;
            bool movingAwayCur = toTargetCur.sqrMagnitude > 0.04f && Vector3.Dot(velDir, toTargetCur.normalized) < -0.05f;
            bool movingAwayPrev = toTargetPrev.sqrMagnitude > 0.04f && Vector3.Dot(velDir, toTargetPrev.normalized) < -0.10f;
            if (movingAwayCur && movingAwayPrev)
                return false;

            float thrownAt = GetLastThrownTime(hitItem);
            float thrownAge = thrownAt > 0f ? (Time.time - thrownAt) : float.MaxValue;
            if (thrownAt <= 0f || thrownAge > 3.8f) return false;

            Character thrower = GetLastThrownCharacter(hitItem);
            if (thrower == null || !thrower.IsLocal) return false;

            float thrownAmount = GetLastThrownAmount(hitItem);
            bool isChargedThrow = thrownAmount >= MinChargedThrowAmount;
            if (isChargedThrow)
            {
                if (speed < MinChargedThrowHitSpeed) return false;
            }
            else
            {
                float minDropSpeed = thrownAge <= 1.2f ? MinUnchargedRecentDropHitSpeed : MinUnchargedDropHitSpeed;
                if (speed < minDropSpeed) return false;
            }

            ClassifyItem(hitItem, out itemName, out itemKind, out _, out _);
            throwerName = !string.IsNullOrWhiteSpace(thrower.characterName) ? thrower.characterName.Trim() : "队友";
            impactSpeed = speed;
            burstColor = ResolveHitBurstColor(itemKind);

            Vector3 knockDir = speed > 0.2f ? vel.normalized : (targetPos - hitItem.transform.position).normalized;
            if (knockDir.sqrMagnitude < 0.01f) knockDir = Vector3.up;

            // 仅在本机拥有该物品 Photon 所有权时给柔和弹开反馈，绝不越权改写远端属主刚体速度
            if (!PhotonNetwork.InRoom || hitItem.photonView == null || hitItem.photonView.IsMine)
            {
                try
                {
                    rig.linearVelocity = Vector3.Reflect(vel, -knockDir) * 0.32f + Vector3.up * 0.6f;
                }
                catch { }
            }

            float launchSpeed = Mathf.Clamp(speed * 0.68f, 4.6f, 16.5f);
            float loftUp = Mathf.Clamp(speed * 0.16f + 1.35f, 1.8f, 4.6f);
            launchVel = knockDir * launchSpeed + Vector3.up * loftUp;
            Vector3 rollAxis = Vector3.Cross(Vector3.up, knockDir);
            if (rollAxis.sqrMagnitude < 0.01f) rollAxis = Vector3.right;
            angularVel = rollAxis.normalized * Mathf.Clamp(speed * 0.95f, 5.5f, 16.0f) + UnityEngine.Random.insideUnitSphere * 3.2f;
            return true;
        }

        /// <summary>
        /// 接收队友端发来的可靠受击预判同步请求（SubTypeRemoteHitRequest）：
        /// 当队友客户端在自己画面中用道具砸中本机伴侣时，绕过道具物理回传 RTT 直接在 ½ RTT 内权威触发眩晕击飞，
        /// 若本地物理已抢先触发则因 _nextHitReactAt 自动去重，不会重复触发。
        /// </summary>
        public bool ApplyNetworkPredictedHit(
            int throwerActorNr,
            string throwerName,
            Vector3 impactPos,
            Vector3 launchVel,
            Vector3 angularVel,
            string itemName,
            string itemKind,
            float impactSpeed)
        {
            if (_config == null || !_config.EnableCompanionHitReaction.Value) return false;
            if (_controller == null || !_controller.IsVisible || _controller.MergedWithPlayer) return false;
            if (_controller.InteractionState == CompanionInteractionState.Attached ||
                _controller.InteractionState == CompanionInteractionState.GripRescue ||
                _controller.InteractionState == CompanionInteractionState.Merged)
                return false;
            if (CutsceneCompanionDirector.Instance != null && CutsceneCompanionDirector.Instance.IsCutsceneActive)
                return false;
            if (Time.unscaledTime < _nextHitReactAt) return false;

            // 防过期/错位误触发：投掷端记录的命中点与本机当前伴侣位置偏差不能过大
            if (Vector3.Distance(transform.position, impactPos) > 4.5f)
                return false;

            float safeSpeed = Mathf.Clamp(impactSpeed, MinChargedThrowHitSpeed, MaxPlausibleHitSpeed);
            if (launchVel.sqrMagnitude < 0.5f || launchVel.magnitude > 28f)
            {
                Vector3 dir = launchVel.sqrMagnitude > 0.01f ? launchVel.normalized : Vector3.up;
                launchVel = dir * Mathf.Clamp(safeSpeed * 0.68f, 4.6f, 16.5f) + Vector3.up * 2.2f;
            }
            if (angularVel.magnitude > 28f)
            {
                angularVel = angularVel.normalized * 16f;
            }

            bool alreadyStunned = _controller.InteractionState == CompanionInteractionState.StunnedPhysics;

            string safeKind = string.IsNullOrWhiteSpace(itemKind) ? "bonked" : itemKind.Trim().ToLowerInvariant();
            string safeItemName = string.IsNullOrWhiteSpace(itemName) ? "道具" : itemName.Trim();
            string safeThrower = !string.IsNullOrWhiteSpace(throwerName) ? throwerName.Trim() : $"队友#{throwerActorNr}";

            string ailmentDesc;
            float stunPhysicsDurationSec;
            Color burstColor = ResolveHitBurstColor(safeKind);
            switch (safeKind)
            {
                case "snowball":
                    _activeAilment = "frosted";
                    _ailmentEndsAt = Time.unscaledTime + 5.5f;
                    stunPhysicsDurationSec = 4.5f;
                    ailmentDesc = "被砸飞滚落，浑身沾霜发抖，晕眩约 4.5 秒";
                    _controller.SetExpressionTimed("surprised", 5.5f, playVfx: true, forceVfx: true);
                    break;
                case "cactus":
                    _activeAilment = "prickled";
                    _ailmentEndsAt = Time.unscaledTime + 10.0f;
                    stunPhysicsDurationSec = 5.5f;
                    ailmentDesc = "被砸飞滚落并扎了一身刺，晕眩约 5.5 秒";
                    _controller.SetExpressionTimed("worried", 6.5f, playVfx: true, forceVfx: true);
                    break;
                case "scorpion":
                case "beehive":
                    _activeAilment = "dizzy";
                    _ailmentEndsAt = Time.unscaledTime + 10.0f;
                    stunPhysicsDurationSec = 8.5f;
                    ailmentDesc = safeKind == "scorpion"
                        ? "被蛰晕并飞出翻滚，晕眩约 8.5 秒"
                        : "被砸晕并飞出翻滚，晕眩约 8.5 秒";
                    _controller.SetExpressionTimed("worried", 8.5f, playVfx: true, forceVfx: true);
                    break;
                default:
                    _activeAilment = "bonked";
                    _ailmentEndsAt = Time.unscaledTime + 5.2f;
                    stunPhysicsDurationSec = 5.0f;
                    ailmentDesc = "被砸晕并飞出翻滚，晕眩约 5 秒";
                    _controller.SetExpressionTimed("surprised", 5.2f, playVfx: true, forceVfx: true);
                    break;
            }

            _nextHitReactAt = Time.unscaledTime + stunPhysicsDurationSec + 0.8f;

            if (_carriedPrankItem != null)
            {
                TrySetItemKinematicNetworked(_carriedPrankItem, false, _carriedPrankItem.transform.position, _carriedPrankItem.transform.rotation);
                _carriedPrankItem = null;
            }

            _knockbackVel = Vector3.zero;
            _knockbackOffset = Vector3.zero;
            _knockbackSpinDeg = 0f;
            _knockbackSpinVel = 0f;

            if (alreadyStunned)
            {
                _controller.ApplyStunnedPhysicsImpulse(launchVel * 0.72f, angularVel * 0.75f, stunPhysicsDurationSec);
            }
            else
            {
                _controller.EnterStunnedPhysics(launchVel, angularVel, stunPhysicsDurationSec, _activeAilment);
            }

            EmitHitBurst(burstColor, safeKind == "snowball" ? 26 : 18);
            _controller.SfxSynth?.PlayBubblePop();

            string summary = $"队友「{safeThrower}」用「{safeItemName}」砸中了{Loc.Name}（{safeSpeed:F1} m/s），{Loc.Name}{ailmentDesc}。";
            _log?.LogInfo($"[Prank:NetHit] {summary}");
            OnPrankNarrativeEdge?.Invoke("companion_hit_by_item", "high", summary);
            return true;
        }

        internal void EmitHitBurst(Color color, int count)
        {
            if (_hitVfx == null) return;
            try
            {
                var main = _hitVfx.main;
                main.startColor = color;
                if (_hitVfxMat != null && _hitVfxMat.HasProperty("_BaseColor"))
                    _hitVfxMat.SetColor("_BaseColor", color);
                if (_hitVfxMat != null && _hitVfxMat.HasProperty("_Color"))
                    _hitVfxMat.SetColor("_Color", color);
                _hitVfx.transform.position = transform.position;
                _hitVfx.Emit(count);
            }
            catch { }
        }

        /// <summary>
        /// 离线独立模式损友打闹与反击：严格遵循 OfflinePrankRetaliate（off / retaliate_only / playful_auto）
        /// 与安全护栏（仅拾取 playful 安全道具、目标必须稳站安全地面且非重伤、且投前弹道必中验证）。
        /// </summary>
        public void TickOfflineMischief(Character local, bool isBridgeOnline, float dt)
        {
            if (isBridgeOnline || _config == null || !_config.Enabled.Value || _controller == null) return;
            if (local == null || local.data == null || local.data.dead) return;
            if (!_controller.IsVisible || _controller.MergedWithPlayer || _isExecutingPrank) return;
            if (_controller.InteractionState == CompanionInteractionState.GripRescue ||
                _controller.InteractionState == CompanionInteractionState.StunnedPhysics ||
                _controller.InteractionState == CompanionInteractionState.Attached)
                return;

            if (ResolveNormalizedMischiefMode() == "off")
            {
                _hasPendingOfflineRetaliation = false;
                return;
            }

            string offlineMode = ResolveNormalizedOfflinePrankMode();
            if (offlineMode == "off")
            {
                _hasPendingOfflineRetaliation = false;
                return;
            }

            float now = Time.unscaledTime;

            // 1) 被玩家/队友砸中后的安全反击（retaliate_only & playful_auto 均生效）
            if (_hasPendingOfflineRetaliation && now >= _pendingRetaliateAt)
            {
                _hasPendingOfflineRetaliation = false;
                Character target = _pendingRetaliateTarget != null && _pendingRetaliateTarget.data != null && !_pendingRetaliateTarget.data.dead
                    ? _pendingRetaliateTarget
                    : local;
                _pendingRetaliateTarget = null;

                if (PrankCooldownRemainingSec <= 0.1f && TryLaunchOfflineSafePrank(local, target, isRetaliation: true))
                {
                    if (_config.EnableOfflineBubbles.Value)
                    {
                        _controller.ShowRescueBubble(
                            Loc.T("哼，礼尚往来！接招吧！", "Hey! Right back at ya!"),
                            "excited");
                    }
                    return;
                }
            }

            // 2) 可选的主动轻度玩闹（仅在 playful_auto 档位且处于机场或安全地面休整时偶发）
            if (offlineMode == "playful_auto" && now >= _nextOfflineAutoPrankAt && PrankCooldownRemainingSec <= 0.1f)
            {
                _nextOfflineAutoPrankAt = now + 7.5f;
                float statusSum = local.refs != null && local.refs.afflictions != null ? local.refs.afflictions.statusSum : 0f;
                bool safeRest = local.inAirport ||
                                (local.data.isGrounded && !local.data.isClimbingAnything && !local.data.passedOut && statusSum < 0.45f);
                if (!safeRest) return;

                if (TryLaunchOfflineSafePrank(local, local, isRetaliation: false))
                {
                    _nextOfflineAutoPrankAt = now + (local.inAirport ? 22.0f : 65.0f);
                    if (_config.EnableOfflineBubbles.Value)
                    {
                        _controller.ShowRescueBubble(
                            Loc.T("嘿嘿，小心接招！", "Hehe, catch this!"),
                            "excited");
                    }
                }
            }
        }

        private bool TryLaunchOfflineSafePrank(Character local, Character target, bool isRetaliation)
        {
            if (local == null || target == null || target.data == null) return false;
            float distToTarget = Vector3.Distance(transform.position, target.Center);
            if (distToTarget > 18f) return false;

            float targetStatusSum = target.refs != null && target.refs.afflictions != null
                ? target.refs.afflictions.statusSum
                : 0f;
            bool targetUnsafe = target.data.dead || target.data.passedOut || target.data.fullyPassedOut ||
                                target.data.isClimbing || !target.data.isGrounded || targetStatusSum >= 0.65f;
            if (targetUnsafe) return false;

            // 离线模式严格只挑 playful 安全级地面物品/雪堆（雪球/香蕉皮/椰子/篮球/飞盘等），绝不离线扔炸药/蜂巢/毒蝎！
            List<PrankItemCandidate> candidates = ScanNearbyGroundCandidates(includeChaotic: false);
            if (candidates.Count == 0) return false;

            List<PrankItemCandidate> probes = BuildDiverseProbeList(candidates, maxProbes: 10);
            PrankItemCandidate picked = null;
            for (int i = 0; i < probes.Count; i++)
            {
                PrankItemCandidate cand = probes[i];
                if (cand == null || !cand.IsStillAvailable() || cand.Distance > 14.5f) continue;
                Vector3 hoverPickup = cand.SourcePosition + Vector3.up * 0.34f;
                _ignoredSourceFakeTf = cand.SourceFakeItem != null ? cand.SourceFakeItem.transform : null;
                bool clear = TryFindClearVantageAndArc(hoverPickup, target, cand.PrototypeItem, cand.Kind, out _, out _, out _, out _, out _);
                _ignoredSourceFakeTf = null;
                if (clear)
                {
                    picked = cand;
                    break;
                }
            }

            if (picked == null) return false;

            float cdSec = local.inAirport ? 15.0f : (isRetaliation ? 30.0f : 55.0f);
            string targetLabel = target.IsLocal ? Loc.T("玩家", "player") : (!string.IsNullOrWhiteSpace(target.characterName) ? target.characterName : Loc.T("队友", "teammate"));
            StartCoroutine(PrankPickupAndThrowRoutine(local, target, targetLabel, picked, allowChaotic: false, commitCooldownSec: cdSec, isOnlineToolCall: false));
            return true;
        }

        // ======================== 伴侣“使坏备忘”实时安全环境与时机监听 ========================

        public void TickPrankWatch(Character local, bool isBridgeOnline)
        {
            if (!_prankWatchActive) return;

            // 仅在桌宠显式调用 cancel_watch 时清除备忘；隐藏/融合/关闭整活/正在丢掷期间只暂停监听，不自动清除
            string mode = ResolveNormalizedMischiefMode();
            if (mode == "off" || _controller == null || !_controller.IsVisible || _controller.MergedWithPlayer || _isExecutingPrank)
            {
                return;
            }
            if (local == null || local.data == null)
            {
                return;
            }

            float now = Time.unscaledTime;
            if (now < _nextPrankWatchEvalAt) return;
            _nextPrankWatchEvalAt = now + WatchEvalIntervalSec;

            EvaluatePrankWatch(local, isBridgeOnline, emitOpportunityEdge: isBridgeOnline);
        }

        private void EvaluatePrankWatch(Character local, bool isBridgeOnline, bool emitOpportunityEdge)
        {
            if (!_prankWatchActive || local == null) return;

            string mode = ResolveNormalizedMischiefMode();
            bool allowChaotic = mode == "chaotic";

            Character target = ResolvePrankTarget(local, _prankWatchTargetSpec, out string resolvedLabel);
            if (!string.IsNullOrWhiteSpace(resolvedLabel))
            {
                _prankWatchTargetLabel = resolvedLabel;
            }

            IReadOnlyList<Item> allItems = Item.ALL_ITEMS;

            bool prevReady = _prankWatchOpportunityReady;
            bool prevSafe = _prankWatchTargetSafe;

            bool targetSafe = EvaluateTargetAbsoluteSafety(target, allItems, allowChaotic, out string unsafeReason);
            _prankWatchTargetSafe = targetSafe;
            _prankWatchUnsafeReason = targetSafe ? string.Empty : unsafeReason;
            _prankWatchReadyItems.Clear();

            bool canActNow =
                targetSafe &&
                !_isExecutingPrank &&
                PrankCooldownRemainingSec <= 0.5f &&
                _controller != null &&
                _controller.InteractionState != CompanionInteractionState.GripRescue &&
                _controller.InteractionState != CompanionInteractionState.StunnedPhysics;

            if (targetSafe && target != null)
            {
                List<PrankItemCandidate> candidates = ScanNearbyGroundCandidates(allowChaotic, allItems);
                List<PrankItemCandidate> matching = FilterCandidatesByPreference(candidates, _prankWatchItemPref);

                List<PrankItemCandidate> probes = BuildDiverseProbeList(matching, maxProbes: 10);
                var seenKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < probes.Count && _prankWatchReadyItems.Count < 4; i++)
                {
                    PrankItemCandidate cand = probes[i];
                    if (cand == null || !cand.IsStillAvailable()) continue;
                    string kindKey = $"{cand.Kind}|{(cand.IsSourcePile ? 1 : 0)}";
                    if (seenKinds.Contains(kindKey)) continue;
                    Vector3 hoverPickup = cand.SourcePosition + Vector3.up * 0.34f;
                    _ignoredSourceFakeTf = cand.SourceFakeItem != null ? cand.SourceFakeItem.transform : null;
                    bool clear = TryFindClearVantageAndArc(hoverPickup, target, cand.PrototypeItem, cand.Kind, out _, out _, out _, out _, out _);
                    _ignoredSourceFakeTf = null;
                    if (clear)
                    {
                        seenKinds.Add(kindKey);
                        _prankWatchReadyItems.Add(new NearbyPrankItemDto
                        {
                            Name = cand.DisplayName,
                            Kind = cand.Kind,
                            Tier = cand.Tier,
                            DistanceMeters = (float)Math.Round(cand.Distance, 1),
                            IsSourcePile = cand.IsSourcePile ? (bool?)true : null
                        });
                    }
                }
            }

            bool readyNow = canActNow && _prankWatchReadyItems.Count > 0;
            _prankWatchOpportunityReady = readyNow;

            if (readyNow != prevReady || targetSafe != prevSafe)
            {
                OnPrankWatchChanged?.Invoke();
            }

            float now = Time.unscaledTime;
            if (emitOpportunityEdge &&
                isBridgeOnline &&
                readyNow &&
                !_wasOpportunityReadyLastTick &&
                now >= _prankOpportunityCooldownUntil)
            {
                float oppDebounceSec = Mathf.Max(PrankOpportunityMinDebounceSec, ResolveOnlinePrankCooldownSec());
                _prankOpportunityCooldownUntil = now + oppDebounceSec;
                var itemLabels = new List<string>(_prankWatchReadyItems.Count);
                for (int i = 0; i < _prankWatchReadyItems.Count; i++)
                {
                    NearbyPrankItemDto it = _prankWatchReadyItems[i];
                    itemLabels.Add($"{it.Name}({it.DistanceMeters:F1}m{(it.Tier == "chaotic" ? ",高危" : string.Empty)})");
                }
                string prefNote = string.IsNullOrWhiteSpace(_prankWatchItemPref) ? string.Empty : $"｜偏好:{_prankWatchItemPref}";
                string summary =
                    $"使坏时机已就绪（备忘 {_prankWatchArmedClock}记｜目标:{_prankWatchTargetLabel}{prefNote}）：目标当前处于安全平地且周围无临崖与危险源，附近可用整蛊道具：{string.Join("、", itemLabels)}。";
                _log?.LogInfo($"[Prank:Watch] {summary}");
                OnPrankNarrativeEdge?.Invoke("prank_opportunity", "normal", summary);
            }

            _wasOpportunityReadyLastTick = readyNow;
        }

        private bool EvaluateTargetAbsoluteSafety(
            Character target,
            IReadOnlyList<Item> allItems,
            bool allowChaotic,
            out string unsafeReason)
        {
            unsafeReason = string.Empty;

            if (target == null || target.data == null)
            {
                unsafeReason = "目标不在范围内";
                return false;
            }
            if (target.data.dead)
            {
                unsafeReason = "目标已阵亡";
                return false;
            }
            if (target.data.passedOut || target.data.fullyPassedOut)
            {
                unsafeReason = "目标已晕倒";
                return false;
            }
            if (target.data.isClimbing || target.data.isRopeClimbing || target.data.isVineClimbing)
            {
                unsafeReason = "目标正在攀爬";
                return false;
            }
            if (!target.data.isGrounded)
            {
                unsafeReason = "目标未稳站地面";
                return false;
            }
            if (target.data.fallSeconds > 0.1f)
            {
                unsafeReason = "目标正处于倒地状态";
                return false;
            }

            float distToTarget = Vector3.Distance(transform.position, target.Center);
            if (distToTarget > MaxTargetRangeMeters)
            {
                unsafeReason = "目标距离过远";
                return false;
            }

            float statusSum = target.refs != null && target.refs.afflictions != null
                ? target.refs.afflictions.statusSum
                : 0f;
            if (statusSum >= 0.45f)
            {
                unsafeReason = "目标负面状态偏高";
                return false;
            }

            float totalStamina = target.data.currentStamina + target.data.extraStamina;
            if (!target.inAirport && totalStamina < 0.25f)
            {
                unsafeReason = "目标体力偏低";
                return false;
            }

            // 1) 非机场场景：校验坡度与 360° 周边悬崖落差
            if (!target.inAirport)
            {
                if (target.data.groundNormal.sqrMagnitude > 0.01f &&
                    Vector3.Angle(target.data.groundNormal, Vector3.up) > 36f)
                {
                    unsafeReason = "脚下坡度过陡";
                    return false;
                }

                if (HasNearbyCliffDropOff(target))
                {
                    unsafeReason = "周围临近悬崖";
                    return false;
                }
            }

            // 2) 检查目标周边活跃危险源（点燃炸药、活跃蜂群、毒蝎、紧贴脚边的仙人球及野外敌对/龙卷风）
            if (HasNearbyActiveHazard(target, allItems, allowChaotic, out string hazardReason))
            {
                unsafeReason = hazardReason;
                return false;
            }

            return true;
        }

        private bool HasNearbyCliffDropOff(Character target)
        {
            try
            {
                int mask = GetPrankObstacleMask();
                Vector3 footPos = target.data.groundPos.sqrMagnitude > 0.01f
                    ? target.data.groundPos
                    : (target.Center - Vector3.up * 0.72f);
                const float probeRadius = 3.8f;
                const float maxSafeDrop = 2.6f;

                for (int i = 0; i < 8; i++)
                {
                    float rad = i * (Mathf.PI * 0.25f);
                    Vector3 dir = new Vector3(Mathf.Cos(rad), 0f, Mathf.Sin(rad));

                    // 若该方向水平遇岩壁阻挡，属于靠墙安全侧而非临崖
                    Vector3 waistOrigin = footPos + Vector3.up * 0.85f;
                    if (Physics.Raycast(waistOrigin, dir, out RaycastHit wallHit, probeRadius, mask, QueryTriggerInteraction.Ignore))
                    {
                        if (wallHit.collider != null && wallHit.collider.GetComponentInParent<Character>() == null)
                        {
                            continue;
                        }
                    }

                    Vector3 downOrigin = footPos + dir * probeRadius + Vector3.up * 1.15f;
                    if (!Physics.Raycast(downOrigin, Vector3.down, out RaycastHit groundHit, maxSafeDrop + 2.2f, mask, QueryTriggerInteraction.Ignore))
                    {
                        return true;
                    }

                    if (groundHit.point.y < footPos.y - maxSafeDrop)
                    {
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool IsDynamiteLit(Dynamite dyn)
        {
            if (dyn == null) return false;
            try
            {
                if (DynamiteHasExplodedField != null && DynamiteHasExplodedField.GetValue(dyn) is bool exploded && exploded)
                    return false;
                if (DynamiteSparksField != null && DynamiteSparksField.GetValue(dyn) is ParticleSystem ps && ps != null && ps.isPlaying)
                    return true;
                float fuse = DynamiteFuseTimeField != null && DynamiteFuseTimeField.GetValue(dyn) is float f ? f : 0f;
                float startFuse = DynamiteStartFuseField != null && DynamiteStartFuseField.GetValue(dyn) is float sf ? sf : 0f;
                if (fuse > 0.01f && startFuse > 0.01f && fuse < startFuse - 0.05f)
                    return true;
            }
            catch { }
            return false;
        }

        private bool HasNearbyActiveHazard(Character target, IReadOnlyList<Item> allItems, bool allowChaotic, out string reason)
        {
            reason = string.Empty;
            if (target == null) return false;
            Vector3 tPos = target.Center;

            if (allItems != null)
            {
                for (int i = 0; i < allItems.Count; i++)
                {
                    Item it = allItems[i];
                    if (it == null || !it.gameObject.activeInHierarchy) continue;
                    float dist = Vector3.Distance(tPos, it.transform.position);
                    if (dist > 8.5f) continue;

                    try
                    {
                        Dynamite dyn = it.GetComponentInChildren<Dynamite>(true);
                        if (dyn != null && IsDynamiteLit(dyn))
                        {
                            reason = "附近有已点燃炸药";
                            return true;
                        }
                    }
                    catch { }

                    if (dist <= 7.5f)
                    {
                        try
                        {
                            Beehive hive = it.GetComponentInChildren<Beehive>(true);
                            if (hive != null && BeehiveCurrentBeesField != null && BeehiveCurrentBeesField.GetValue(hive) != null)
                            {
                                reason = "附近有活跃蜂群";
                                return true;
                            }
                        }
                        catch { }
                    }

                    if (dist <= 5.0f)
                    {
                        try
                        {
                            if (it.GetComponentInChildren<Scorpion>(true) != null)
                            {
                                reason = "附近有毒蝎";
                                return true;
                            }
                        }
                        catch { }
                    }

                    if (!allowChaotic && dist <= 2.1f && !IsItemStuckToBody(it))
                    {
                        try
                        {
                            if (it.GetComponentInChildren<StickyCactus>(true) != null ||
                                it.GetComponentInChildren<CactusBall>(true) != null)
                            {
                                reason = "脚边紧贴仙人球";
                                return true;
                            }
                        }
                        catch { }
                    }
                }
            }

            if (!target.inAirport)
            {
                try
                {
                    Tornado[] tornadoes = UnityEngine.Object.FindObjectsByType<Tornado>(FindObjectsSortMode.None);
                    for (int i = 0; i < tornadoes.Length; i++)
                    {
                        if (tornadoes[i] != null && tornadoes[i].gameObject.activeInHierarchy &&
                            Vector3.Distance(tPos, tornadoes[i].transform.position) <= 16.0f)
                        {
                            reason = "附近有龙卷风";
                            return true;
                        }
                    }
                }
                catch { }

                try
                {
                    MushroomZombie[] zombies = UnityEngine.Object.FindObjectsByType<MushroomZombie>(FindObjectsSortMode.None);
                    for (int i = 0; i < zombies.Length; i++)
                    {
                        if (zombies[i] != null && zombies[i].gameObject.activeInHierarchy &&
                            Vector3.Distance(tPos, zombies[i].transform.position) <= 10.0f)
                        {
                            reason = "附近有危险生物";
                            return true;
                        }
                    }
                }
                catch { }

                try
                {
                    Antlion[] antlions = UnityEngine.Object.FindObjectsByType<Antlion>(FindObjectsSortMode.None);
                    for (int i = 0; i < antlions.Length; i++)
                    {
                        if (antlions[i] != null && antlions[i].gameObject.activeInHierarchy &&
                            Vector3.Distance(tPos, antlions[i].transform.position) <= 9.0f)
                        {
                            reason = "附近有蚁狮陷阱";
                            return true;
                        }
                    }
                }
                catch { }
            }

            return false;
        }

        // ======================== 第二层：主动搜寻附近地面道具 & 抛物线避障预测整活 ========================

        public bool TryHandlePrankTool(
            string action,
            string targetSpecifier,
            string itemPreference,
            out object resultData,
            out string error)
        {
            resultData = null;
            error = null;

            string act = string.IsNullOrWhiteSpace(action) ? "throw" : action.Trim().ToLowerInvariant();
            string mode = ResolveNormalizedMischiefMode();
            Character local = StateSampler.TryGetLocalCharacter();

            // 取消使坏备忘：即使当前整活模式已关闭也允许平滑撤销并隐去状态
            if (act == "cancel_watch" || act == "cancel" || act == "disarm" || act == "unwatch" || act == "clear_watch")
            {
                bool hadWatch = _prankWatchActive;
                ClearPrankWatch(notify: true);
                resultData = new
                {
                    action = "cancel_watch",
                    cancelled = true,
                    wasActive = hadWatch,
                    prankWatch = (PrankWatchDto)null,
                    message = hadWatch
                        ? "已取消使坏备忘，后续状态推送将不再附带该状态。"
                        : "当前本来就没有挂起使坏备忘。"
                };
                return true;
            }

            if (local == null || local.data == null)
            {
                error = "当前不在游戏场景内，无法执行整活互动。";
                return false;
            }
            if (_controller == null || _controller.MergedWithPlayer)
            {
                error = "你当前已处于融合状态，点燃下一处篝火前无法触碰实体道具。";
                return false;
            }
            if (mode == "off")
            {
                error = "当前损友整活模式已关闭（MischiefMode=off），可在 Alt+C 面板切换至「轻度整活」或「混乱损友」档位。";
                return false;
            }

            // 挂起“使坏备忘”状态并启动游戏端实时安全环境监听
            if (act == "watch" || act == "arm" || act == "set_watch")
            {
                string normSpec = string.IsNullOrWhiteSpace(targetSpecifier) ? "player" : targetSpecifier.Trim();
                Character watchTarget = ResolvePrankTarget(local, normSpec, out string watchLabel);
                if (watchTarget == null)
                {
                    error = $"未找到目标「{normSpec}」，无法挂起使坏备忘。";
                    return false;
                }

                _prankWatchActive = true;
                _prankWatchTargetSpec = watchTarget.IsLocal ? "player" : normSpec;
                _prankWatchTargetLabel = watchLabel;
                _prankWatchItemPref = string.IsNullOrWhiteSpace(itemPreference) ? string.Empty : itemPreference.Trim();
                _prankWatchArmedClock = DateTime.Now.ToString("HH:mm:ss");
                _prankWatchArmedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _prankWatchThrowsSinceArmed = 0;
                _wasOpportunityReadyLastTick = false;
                _nextPrankWatchEvalAt = Time.unscaledTime + WatchEvalIntervalSec;

                EvaluatePrankWatch(local, isBridgeOnline: true, emitOpportunityEdge: false);
                _wasOpportunityReadyLastTick = _prankWatchOpportunityReady;
                OnPrankWatchChanged?.Invoke();

                PrankWatchDto dto = BuildPrankWatchDto();
                string readyNote;
                if (dto != null && dto.OpportunityReady && dto.ReadyItems != null && dto.ReadyItems.Count > 0)
                {
                    var names = new List<string>(dto.ReadyItems.Count);
                    for (int i = 0; i < dto.ReadyItems.Count; i++)
                    {
                        names.Add($"{dto.ReadyItems[i].Name}({dto.ReadyItems[i].DistanceMeters:F1}m)");
                    }
                    readyNote = $"当前目标处于安全环境，附近已有可用整蛊道具：{string.Join("、", names)}。";
                }
                else if (dto != null && !dto.TargetSafe)
                {
                    readyNote = $"当前暂不满足安全环境（{dto.UnsafeReason}），游戏端会持续监听并在进入安全平地且有有效整蛊道具时提醒。";
                }
                else if (PrankCooldownRemainingSec > 0.5f)
                {
                    readyNote = $"当前目标安全，但整活仍在冷却（余 {PrankCooldownRemainingSec:F0}s），冷却结束后如条件满足会自动提醒。";
                }
                else
                {
                    readyNote = "当前目标安全，附近暂无有效整蛊道具，游戏端会持续监听。";
                }

                string clearNote = ShouldAutoClearPrankWatchOnThrow()
                    ? string.Empty
                    : "该备忘保留记录时间且默认出手后不自动清除，不想使坏时请显式调 cancel_watch 取消。";

                resultData = new
                {
                    action = "watch",
                    mischiefMode = mode,
                    prankWatch = dto,
                    message = $"已于 {_prankWatchArmedClock} 挂起使坏备忘（目标:{_prankWatchTargetLabel}）。{readyNote}{clearNote}"
                };
                return true;
            }

            // 仅扫描周围可用真实地面道具（按种类聚合去重，覆盖雪球/雪堆/飞盘/篮球/香蕉皮/椰子/高危物）
            if (act == "scan")
            {
                List<NearbyPrankItemDto> list = GetNearbyPrankItemsSnapshot(forceRefresh: true);
                int totalItems = 0;
                for (int i = 0; i < list.Count; i++) totalItems += list[i].Count ?? 1;
                resultData = new
                {
                    action = "scan",
                    mischiefMode = mode,
                    cooldownRemainingSec = (float)Math.Round(PrankCooldownRemainingSec, 1),
                    inAirport = local.inAirport,
                    totalItems,
                    items = list,
                    message = list.Count > 0
                        ? $"周围 {ScanRadiusMeters:F0}m 内找到 {list.Count} 类共 {totalItems} 件真实可拾取整活道具（含地面散落与雪堆/野生源）。"
                        : $"周围 {ScanRadiusMeters:F0}m 内暂时没有可直接拾取的地面整活道具或雪堆。"
                };
                return true;
            }

            if (_isExecutingPrank)
            {
                error = "你正在飞去捡整活道具的路上，请稍等这一轮丢完。";
                return false;
            }
            if (_controller.InteractionState == CompanionInteractionState.GripRescue)
            {
                error = "你正在绝境拉手救援中，不能分心去整活。";
                return false;
            }
            if (_controller.InteractionState == CompanionInteractionState.StunnedPhysics)
            {
                error = "你正处于被砸晕的物理倒地状态，暂时没法起身捡道具整活（等眩晕结束或玩家按互动键召回）。";
                return false;
            }

            float cdLeft = PrankCooldownRemainingSec;
            if (cdLeft > 0.1f)
            {
                error = $"整活冷却中，还需等待 {cdLeft:F1} 秒后再调皮。";
                return false;
            }

            // 解析目标玩家（支持本地玩家或 24m 内任意联机队友）
            Character target = ResolvePrankTarget(local, targetSpecifier, out string targetLabel);
            if (target == null || target.data == null)
            {
                error = string.IsNullOrWhiteSpace(targetSpecifier)
                    ? "未找到可瞄准的目标玩家。"
                    : $"未找到可瞄准的目标「{targetSpecifier}」（请确认名字正确且在 {MaxTargetRangeMeters:F0}m 范围内）。";
                return false;
            }

            float distToTarget = Vector3.Distance(transform.position, target.Center);
            if (distToTarget > MaxTargetRangeMeters)
            {
                error = $"目标「{targetLabel}」距离过远（{distToTarget:F1}m，超出 {MaxTargetRangeMeters:F0}m 投掷范围）。";
                return false;
            }

            // playful 轻度整活档安全护栏：绝不在目标攀爬、悬空或重伤濒死时害死对方！
            float targetStatusSum = target.refs != null && target.refs.afflictions != null
                ? target.refs.afflictions.statusSum
                : 0f;
            bool targetUnsafe = target.data.dead || target.data.passedOut || target.data.fullyPassedOut ||
                                target.data.isClimbing || !target.data.isGrounded || targetStatusSum >= 0.70f;

            if (mode == "playful" && targetUnsafe)
            {
                string whyUnsafe = (target.data.dead || target.data.passedOut || target.data.fullyPassedOut)
                    ? "目标当前已晕倒或阵亡"
                    : (target.data.isClimbing || !target.data.isGrounded)
                        ? "目标当前正在攀爬或未稳站地面"
                        : $"目标当前累计负面状态已达 {targetStatusSum:P0}";
                error = $"轻度整活档（playful）安全保护：{whyUnsafe}，此时砸人风险过高，暂不允许出手（如需解禁可在 Alt+C 切至混乱损友档）。";
                return false;
            }

            // 扫描周围真实地面道具，并按偏好 + 真实抛物线避障预测筛选出确认可命中的道具！
            bool allowChaotic = mode == "chaotic";
            List<PrankItemCandidate> candidates = ScanNearbyGroundCandidates(allowChaotic);
            List<PrankItemCandidate> matching = FilterCandidatesByPreference(candidates, itemPreference);
            if (matching.Count == 0)
            {
                if (!allowChaotic)
                {
                    List<PrankItemCandidate> chaoticOnly = ScanNearbyGroundCandidates(includeChaotic: true);
                    if (chaoticOnly.Count > 0)
                    {
                        error = $"周围 {ScanRadiusMeters:F0}m 内没有适合轻度整活档（playful）的低危道具（仅发现高危物：{chaoticOnly[0].DisplayName}，可在 Alt+C 切换至混乱损友档解禁）。";
                        return false;
                    }
                }
                error = string.IsNullOrWhiteSpace(itemPreference)
                    ? $"周围 {ScanRadiusMeters:F0}m 地面上没有找到可拾取的真实整活道具（绝不凭空刷物）。"
                    : $"周围 {ScanRadiusMeters:F0}m 地面上没找到匹配「{itemPreference}」的真实可拾取道具。";
                return false;
            }

            // 投前真实抛物线弹道预测：按不同种类轮询探测，避免 5 个被遮挡的雪球挤掉旁边无障碍的飞盘/篮球/雪堆！
            PrankItemCandidate picked = null;
            string lastBlockReason = "障碍物";
            List<PrankItemCandidate> probes = BuildDiverseProbeList(matching, maxProbes: 12);
            for (int i = 0; i < probes.Count; i++)
            {
                PrankItemCandidate cand = probes[i];
                if (cand == null || !cand.IsStillAvailable()) continue;
                Vector3 hoverPickup = cand.SourcePosition + Vector3.up * 0.34f;
                _ignoredSourceFakeTf = cand.SourceFakeItem != null ? cand.SourceFakeItem.transform : null;
                bool clear = TryFindClearVantageAndArc(hoverPickup, target, cand.PrototypeItem, cand.Kind, out _, out _, out _, out _, out string block);
                _ignoredSourceFakeTf = null;
                if (clear)
                {
                    picked = cand;
                    break;
                }
                if (!string.IsNullOrEmpty(block)) lastBlockReason = block;
            }

            if (picked == null)
            {
                error = $"弹道预判失败：周围候选道具与「{targetLabel}」之间被障碍物（{lastBlockReason}）挡住了所有直射与高抛角度，为避免白扔已取消本次投掷（未消耗整活冷却）。";
                _log?.LogInfo($"[Prank:Predict] 投前弹道预判受阻（{lastBlockReason}），取消投掷并保留冷却。");
                return false;
            }

            float nextCdSec = ResolveOnlinePrankCooldownSec();
            // 注意：此处不提前扣除整活冷却！严格等到 Phase 3 最终验证命中弹道并真正出手瞬间才按配置扣除冷却（默认 0s 关闭冷却）。

            // 若当前处于贴屏态先温和脱离再飞去捡道具
            if (_controller.InteractionState == CompanionInteractionState.Attached)
            {
                _controller.DetachForPrankFlight();
            }

            StartCoroutine(PrankPickupAndThrowRoutine(local, target, targetLabel, picked, allowChaotic, nextCdSec, isOnlineToolCall: true));

            string hazardNote = allowChaotic && targetUnsafe
                ? $"（注意：目标当前处境危险——攀爬={target.data.isClimbing}、离地={!target.data.isGrounded}、状态={targetStatusSum:P0}）"
                : string.Empty;
            string msg =
                $"{Loc.Name}锁定了 {picked.Distance:F1}m 外地上的真实「{picked.DisplayName}」（弹道预判可命中），正飞过去捡起来准备砸向{targetLabel}{hazardNote}！";

            resultData = new
            {
                action = "throw",
                started = true,
                mischiefMode = mode,
                itemName = picked.DisplayName,
                itemKind = picked.Kind,
                itemTier = picked.Tier,
                target = targetLabel,
                cooldownSec = nextCdSec,
                trajectoryVerified = true,
                message = msg
            };
            return true;
        }

        private void EmitOnlineAbortOutcome(bool isOnlineToolCall, string summary)
        {
            if (!isOnlineToolCall || string.IsNullOrWhiteSpace(summary)) return;
            _log?.LogInfo($"[Prank:Outcome] {summary}");
            OnPrankNarrativeEdge?.Invoke("prank_throw_outcome", "high", summary);
        }

        private IEnumerator PrankPickupAndThrowRoutine(
            Character local,
            Character target,
            string targetLabel,
            PrankItemCandidate picked,
            bool allowChaotic,
            float commitCooldownSec,
            bool isOnlineToolCall)
        {
            _isExecutingPrank = true;
            _hasPrankLookTarget = false;
            _carriedPrankItem = null;
            Item item = picked.Item;
            FakeItem sourceFake = picked.SourceFakeItem;
            _ignoredSourceFakeTf = sourceFake != null ? sourceFake.transform : null;
            string targetDesc = FormatTargetDesc(target, targetLabel);

            bool isOnlineRoom = PhotonSync.Instance != null && PhotonSync.Instance.IsInOnlineRoom;
            bool useMasterRelay = isOnlineRoom && !PhotonNetwork.IsMasterClient && PhotonSync.Instance.IsMasterClientModded(PhotonSync.CapPrankRelay);
            int itemViewId = (item != null && item.photonView != null) ? item.photonView.ViewID : -1;
            bool masterGrabActive = false;
            bool unmoddedTookOwnership = false;
            float nextCarrySyncAt = 0f;

            try
            {
                _controller?.SetExpressionTimed("excited", 4.5f, playVfx: true, forceVfx: true);

                // Phase 1：伴侣可见地飞到真实地面道具或雪堆旁（最多 1.7s）
                float flyDeadline = Time.unscaledTime + 1.7f;
                while (Time.unscaledTime < flyDeadline)
                {
                    if (_controller != null && _controller.InteractionState == CompanionInteractionState.StunnedPhysics)
                        yield break;
                    if (!picked.IsStillAvailable())
                    {
                        _log?.LogInfo($"[Prank:Throw] 目标道具「{picked.DisplayName}」在飞去途中已被捡走或失效，取消本次整活（未消耗冷却）。");
                        EmitOnlineAbortOutcome(isOnlineToolCall, $"{Loc.Name}飞过去时地上的「{picked.DisplayName}」已被拿走，取消本次投掷。");
                        yield break;
                    }
                    if (target == null || target.data == null || target.data.dead)
                    {
                        yield break;
                    }

                    Vector3 srcPos = picked.SourcePosition;
                    Vector3 hoverPickup = srcPos + Vector3.up * 0.34f;
                    _prankFlyTargetPos = hoverPickup;
                    _prankLookTargetPos = srcPos;
                    _hasPrankLookTarget = true;

                    if (Vector3.Distance(transform.position, hoverPickup) <= 0.62f)
                        break;
                    yield return null;
                }

                if (_controller != null && _controller.InteractionState == CompanionInteractionState.StunnedPhysics)
                    yield break;
                if (!picked.IsStillAvailable())
                {
                    EmitOnlineAbortOutcome(isOnlineToolCall, $"{Loc.Name}没能捡到「{picked.DisplayName}」，取消本次投掷。");
                    yield break;
                }
                if (target == null || target.data == null)
                    yield break;

                // Phase 2：悬空叼起道具（若来源为雪堆/野生仙人球等 FakeItem，先按原版 RPC_FakeItemPickupSuccess 消耗源地物并生成真实雪球/道具，零刷物！）；
                // - 已装 Mod 房主联机：通过 MasterItemRelay 房主权威消费/搬运/抛掷，绝不抢夺房间物品所有权（根治整活后拾取刷物）！
                // - 野房非房主：短暂请求所有权并在脱手/取消后立刻自动归还房主，同样杜绝刷物！
                Vector3 aimDirInit = (target.Head - transform.position);
                if (aimDirInit.sqrMagnitude < 0.01f) aimDirInit = transform.forward;
                aimDirInit.Normalize();
                Vector3 holdPosInit = transform.position + aimDirInit * 0.36f + Vector3.up * 0.08f;
                Quaternion holdRotInit = Quaternion.LookRotation(aimDirInit, Vector3.up);

                if (item == null && sourceFake != null)
                {
                    Item realPrefab = sourceFake.realItemPrefab;
                    if (realPrefab == null)
                    {
                        EmitOnlineAbortOutcome(isOnlineToolCall, $"{Loc.Name}没能从「{picked.DisplayName}」里挖出道具，取消本次投掷。");
                        yield break;
                    }

                    if (isOnlineRoom && !PhotonNetwork.IsMasterClient && PhotonSync.Instance.IsMasterClientModded(PhotonSync.CapFakeItemConsume))
                    {
                        bool consumeDone = false;
                        bool consumeOk = false;
                        int spawnedVid = -1;
                        bool sent = PhotonSync.Instance.RequestMasterConsumeFakeItem(
                            sourceFake.index,
                            holdPosInit,
                            holdRotInit,
                            (ok, vid) =>
                            {
                                consumeDone = true;
                                consumeOk = ok;
                                spawnedVid = vid;
                            });
                        if (!sent)
                        {
                            EmitOnlineAbortOutcome(isOnlineToolCall, $"{Loc.Name}没能挖出「{picked.DisplayName}」，取消本次投掷。");
                            yield break;
                        }
                        float ackDeadline = Time.unscaledTime + 2.6f;
                        while (!consumeDone && Time.unscaledTime < ackDeadline)
                        {
                            if (_controller != null && _controller.InteractionState == CompanionInteractionState.StunnedPhysics)
                                yield break;
                            yield return null;
                        }
                        if (!consumeOk || spawnedVid <= 0)
                        {
                            EmitOnlineAbortOutcome(isOnlineToolCall, $"{Loc.Name}飞过去时「{picked.DisplayName}」已被拿走，取消本次投掷。");
                            yield break;
                        }
                        float pvDeadline = Time.unscaledTime + 0.9f;
                        while (item == null && Time.unscaledTime < pvDeadline)
                        {
                            PhotonView spv = PhotonNetwork.GetPhotonView(spawnedVid);
                            if (spv != null) item = spv.GetComponent<Item>();
                            if (item == null) yield return null;
                        }
                        if (item == null)
                        {
                            EmitOnlineAbortOutcome(isOnlineToolCall, $"{Loc.Name}挖出的「{picked.DisplayName}」同步超时，已取消投掷。");
                            yield break;
                        }
                        _carriedPrankItem = item;
                        itemViewId = spawnedVid;
                        masterGrabActive = true;
                        nextCarrySyncAt = Time.unscaledTime + 0.08f;
                        item.transform.position = holdPosInit;
                        item.transform.rotation = holdRotInit;
                    }
                    else
                    {
                        try
                        {
                            FakeItemManager mgr = FakeItemManager.Instance;
                            if (isOnlineRoom && mgr != null && mgr.photonView != null)
                            {
                                mgr.photonView.RPC("RPC_FakeItemPickupSuccess", RpcTarget.All, sourceFake.index);
                            }
                            else
                            {
                                sourceFake.PickUpVisibly();
                            }
                        }
                        catch { }

                        string cleanPrefabName = realPrefab.name.Replace("(Clone)", string.Empty).Trim();
                        item = MasterItemRelay.SpawnRoomWorldItem(cleanPrefabName, null, holdPosInit, holdRotInit, out string spawnErr);
                        if (item == null)
                        {
                            _log?.LogWarning($"[Prank:FakeItem] 从「{picked.DisplayName}」生成实体道具 {cleanPrefabName} 失败: {spawnErr}");
                            EmitOnlineAbortOutcome(isOnlineToolCall, $"{Loc.Name}没能从「{picked.DisplayName}」挖出道具，取消本次投掷。");
                            yield break;
                        }
                        _carriedPrankItem = item;
                        itemViewId = item.photonView != null ? item.photonView.ViewID : -1;
                        unmoddedTookOwnership = isOnlineRoom && !PhotonNetwork.IsMasterClient && item.photonView != null && item.photonView.IsMine;
                        PrepareMobForBallisticFlight(item, syncNetwork: true);
                        TrySetItemKinematicNetworked(item, true, holdPosInit, holdRotInit);
                        nextCarrySyncAt = Time.unscaledTime + 0.08f;
                        _log?.LogInfo($"[Prank:FakeItem] {Loc.Name}从「{picked.DisplayName}」现挖出「{cleanPrefabName}」准备投掷！");
                    }
                }
                else
                {
                    _carriedPrankItem = item;
                    itemViewId = item.photonView != null ? item.photonView.ViewID : -1;

                    if (useMasterRelay && itemViewId > 0)
                    {
                        PhotonSync.Instance.SendMasterPrankControl(
                            MasterItemRelay.PrankPhaseGrab,
                            itemViewId,
                            holdPosInit,
                            holdRotInit,
                            Vector3.zero,
                            Vector3.zero);
                        masterGrabActive = true;
                        nextCarrySyncAt = Time.unscaledTime + 0.08f;
                        item.transform.position = holdPosInit;
                        item.transform.rotation = holdRotInit;
                    }
                    else
                    {
                        if (isOnlineRoom && !PhotonNetwork.IsMasterClient && item.photonView != null && !item.photonView.IsMine)
                        {
                            try { item.photonView.RequestOwnership(); } catch { }
                            float ownDeadline = Time.unscaledTime + 0.22f;
                            while (Time.unscaledTime < ownDeadline && item != null && item.photonView != null && !item.photonView.IsMine)
                            {
                                yield return null;
                            }
                            if (item == null || item.itemState != ItemState.Ground || target == null || target.data == null)
                                yield break;
                            unmoddedTookOwnership = item.photonView != null && item.photonView.IsMine;
                        }
                        PrepareMobForBallisticFlight(item, syncNetwork: true);
                        TrySetItemKinematicNetworked(item, true, holdPosInit, holdRotInit);
                        nextCarrySyncAt = Time.unscaledTime + 0.08f;
                    }
                }

                // 寻找最佳无障碍且具备足够击倒加速距离的投掷点（过近时自动拉远至 4.6~6.8m）
                if (!TryFindClearVantageAndArc(transform.position, target, item, picked.Kind, out Vector3 vantagePos, out _, out _, out _, out string vantageBlock))
                {
                    _log?.LogInfo($"[Prank:Predict] 拾取「{picked.DisplayName}」后目标已躲入障碍（{vantageBlock}）后，放弃投掷并轻放道具。");
                    if (commitCooldownSec > 0.1f)
                    {
                        _prankCooldownUntil = Mathf.Max(_prankCooldownUntil, Time.unscaledTime + Mathf.Min(4.0f, commitCooldownSec));
                    }
                    _controller?.SetExpressionTimed("thinking", 2.5f, playVfx: false);
                    if (!_controller.IsBridgeOnline && _config.EnableOfflineBubbles.Value)
                    {
                        _controller?.ShowRescueBubble(Loc.T("被石头挡住了砸不到，先放回去啦…", "Blocked by obstacles — putting it back..."), "thinking");
                    }
                    EmitOnlineAbortOutcome(isOnlineToolCall, $"{Loc.Name}叼起「{picked.DisplayName}」后发现与{targetDesc}之间被障碍（{vantageBlock}）挡住，已收手放回。");
                    yield break;
                }

                // 若需要后撤拉距或调整到高点/侧翼，叼着道具可见地飞过去（最多 1.75s，确保充分绕开障碍）
                if (Vector3.Distance(transform.position, vantagePos) > 0.40f)
                {
                    float reposDeadline = Time.unscaledTime + 1.75f;
                    while (Time.unscaledTime < reposDeadline)
                    {
                        if (_controller != null && _controller.InteractionState == CompanionInteractionState.StunnedPhysics)
                            yield break;
                        if (item == null || item.itemState != ItemState.Ground || target == null || target.data == null)
                            yield break;

                        _prankFlyTargetPos = vantagePos;
                        _prankLookTargetPos = target.Head;
                        _hasPrankLookTarget = true;

                        Vector3 carryDir = (target.Head - transform.position);
                        if (carryDir.sqrMagnitude < 0.01f) carryDir = transform.forward;
                        carryDir.Normalize();
                        Vector3 carryPos = transform.position + carryDir * 0.36f + Vector3.up * 0.10f;
                        Quaternion carryRot = picked.Kind == "frisbee"
                            ? Quaternion.LookRotation(new Vector3(carryDir.x, 0f, carryDir.z).sqrMagnitude > 0.001f ? new Vector3(carryDir.x, 0f, carryDir.z).normalized : Vector3.forward, Vector3.up)
                            : Quaternion.LookRotation(carryDir, Vector3.up);
                        item.transform.position = carryPos;
                        item.transform.rotation = carryRot;

                        if (Time.unscaledTime >= nextCarrySyncAt)
                        {
                            nextCarrySyncAt = Time.unscaledTime + 0.08f;
                            if (masterGrabActive && itemViewId > 0)
                            {
                                PhotonSync.Instance?.SendMasterPrankControl(MasterItemRelay.PrankPhaseMove, itemViewId, carryPos, carryRot, Vector3.zero, Vector3.zero);
                            }
                            else if (isOnlineRoom && item.photonView != null && (PhotonNetwork.IsMasterClient || item.photonView.IsMine))
                            {
                                PrepareMobForBallisticFlight(item, syncNetwork: false);
                                TrySetItemKinematicNetworked(item, true, carryPos, carryRot);
                            }
                            else
                            {
                                PrepareMobForBallisticFlight(item, syncNetwork: false);
                            }
                        }

                        if (Vector3.Distance(transform.position, vantagePos) <= 0.22f)
                            break;
                        yield return null;
                    }
                }

                // 蓄力锁敌 0.48s：前 0.38s 持续锁定目标并微微后拉蓄力，最后 0.10s 定向定锚前挥脱手——
                // 站桩或没防备时极大保证命中，警觉玩家在松手前侧移走位也能惊险躲开！
                const float totalWindupSec = 0.48f;
                const float commitWindowSec = 0.10f;
                float windupStart = Time.unscaledTime;
                float windupEnd = windupStart + totalWindupSec;
                bool aimCommitted = false;
                Vector3 committedAimPos = Vector3.Lerp(target.Center, target.Head, picked.Kind == "frisbee" ? 0.42f : 0.52f);
                Vector3 committedLookPos = target.Head;

                while (Time.unscaledTime < windupEnd)
                {
                    if (_controller != null && _controller.InteractionState == CompanionInteractionState.StunnedPhysics)
                        yield break;
                    if (item == null || item.itemState != ItemState.Ground || target == null || target.data == null)
                        yield break;

                    float elapsed = Time.unscaledTime - windupStart;
                    float remaining = windupEnd - Time.unscaledTime;
                    if (!aimCommitted && remaining <= commitWindowSec)
                    {
                        aimCommitted = true;
                        committedAimPos = Vector3.Lerp(target.Center, target.Head, picked.Kind == "frisbee" ? 0.42f : 0.52f);
                        committedLookPos = target.Head;
                    }

                    Vector3 lookTarget = aimCommitted ? committedLookPos : target.Head;
                    Vector3 aimDir = (lookTarget - transform.position);
                    if (aimDir.sqrMagnitude < 0.01f) aimDir = transform.forward;
                    aimDir.Normalize();

                    float pullback = aimCommitted
                        ? Mathf.Lerp(-0.14f, 0.12f, 1f - Mathf.Clamp01(remaining / commitWindowSec))
                        : -0.14f * Mathf.Clamp01(elapsed / Mathf.Max(0.05f, totalWindupSec - commitWindowSec));
                    Vector3 holdPos = transform.position + aimDir * (0.36f + pullback) + Vector3.up * 0.12f;
                    Quaternion holdRot = picked.Kind == "frisbee"
                        ? Quaternion.LookRotation(new Vector3(aimDir.x, 0f, aimDir.z).sqrMagnitude > 0.001f ? new Vector3(aimDir.x, 0f, aimDir.z).normalized : Vector3.forward, Vector3.up)
                        : Quaternion.LookRotation(aimDir, Vector3.up);

                    _prankFlyTargetPos = transform.position;
                    _prankLookTargetPos = lookTarget;
                    _hasPrankLookTarget = true;

                    item.transform.position = holdPos;
                    item.transform.rotation = holdRot;

                    if (Time.unscaledTime >= nextCarrySyncAt)
                    {
                        nextCarrySyncAt = Time.unscaledTime + 0.08f;
                        if (masterGrabActive && itemViewId > 0)
                        {
                            PhotonSync.Instance?.SendMasterPrankControl(MasterItemRelay.PrankPhaseMove, itemViewId, holdPos, holdRot, Vector3.zero, Vector3.zero);
                        }
                        else if (isOnlineRoom && item.photonView != null && (PhotonNetwork.IsMasterClient || item.photonView.IsMine))
                        {
                            PrepareMobForBallisticFlight(item, syncNetwork: false);
                            TrySetItemKinematicNetworked(item, true, holdPos, holdRot);
                        }
                        else
                        {
                            PrepareMobForBallisticFlight(item, syncNetwork: false);
                        }
                    }

                    yield return null;
                }

                if (_controller != null && _controller.InteractionState == CompanionInteractionState.StunnedPhysics)
                    yield break;
                if (item == null || item.itemState != ItemState.Ground || target == null || target.data == null)
                    yield break;

                // Phase 3：出手前最后一次严格弹道碰撞预测！使用锁定快照点计算弹道，确认无障碍才脱手并扣除冷却！
                Vector3 aimPointFinal = aimCommitted
                    ? committedAimPos
                    : Vector3.Lerp(target.Center, target.Head, picked.Kind == "frisbee" ? 0.42f : 0.52f);
                Vector3 toTargetNow = aimPointFinal - transform.position;
                Vector3 dirFlat = toTargetNow.sqrMagnitude > 0.01f ? toTargetNow.normalized : Vector3.forward;
                Vector3 launchPos = transform.position + dirFlat * 0.44f + Vector3.up * 0.14f;

                if (!TryPredictClearHitArc(launchPos, target, item, picked.Kind, out Vector3 launchVel, out float flightTime, out string finalBlock, aimPointFinal))
                {
                    _log?.LogInfo($"[Prank:Predict] 出手瞬间目标走位被障碍（{finalBlock}）遮挡，伴侣收手放回「{picked.DisplayName}」。");
                    if (commitCooldownSec > 0.1f)
                    {
                        _prankCooldownUntil = Mathf.Max(_prankCooldownUntil, Time.unscaledTime + Mathf.Min(4.0f, commitCooldownSec));
                    }
                    _controller?.SetExpressionTimed("thinking", 2.5f, playVfx: false);
                    if (!_controller.IsBridgeOnline && _config.EnableOfflineBubbles.Value)
                    {
                        _controller?.ShowRescueBubble(Loc.T("咦被挡住了，留着下次再砸你！", "Aw, blocked — saving this for next time!"), "thinking");
                    }
                    EmitOnlineAbortOutcome(isOnlineToolCall, $"{Loc.Name}出手瞬间发现与{targetDesc}之间被障碍（{finalBlock}）挡住，已收手放回「{picked.DisplayName}」。");
                    yield break;
                }

                // 确认无障碍命中弹道 -> 仅当开启冷却时扣除冷却；使坏备忘默认保留原始时间戳，仅在显式开启自动清除时才清除！
                if (commitCooldownSec > 0.05f)
                {
                    _prankCooldownUntil = Time.unscaledTime + commitCooldownSec;
                }
                RecentCompanionThrow throwRec = RecordRecentCompanionThrow(
                    item,
                    picked.DisplayName,
                    picked.Kind,
                    target,
                    targetLabel,
                    launchPos,
                    launchVel,
                    flightTime);
                if (_prankWatchActive)
                {
                    if (ShouldAutoClearPrankWatchOnThrow())
                    {
                        ClearPrankWatch(notify: true);
                    }
                    else
                    {
                        _prankWatchThrowsSinceArmed += 1;
                        _wasOpportunityReadyLastTick = true;
                        OnPrankWatchChanged?.Invoke();
                    }
                }

                bool wantLightDynamite = allowChaotic && picked.Kind == "dynamite";
                bool litDynamite = false;

                _recentlyThrownPrankItem = item;
                _recentlyThrownPrankUntil = Time.unscaledTime + 3.5f;
                RegisterCompanionIgnoredItem(item, 3.5f);

                Quaternion releaseRot;
                if (picked.Kind == "frisbee")
                {
                    Vector3 flatVelDir = new Vector3(launchVel.x, 0f, launchVel.z);
                    releaseRot = flatVelDir.sqrMagnitude > 0.001f
                        ? Quaternion.LookRotation(flatVelDir.normalized, Vector3.up)
                        : Quaternion.identity;
                }
                else
                {
                    releaseRot = Quaternion.LookRotation(dirFlat, Vector3.up);
                }

                Vector3 angVel = picked.Kind == "frisbee"
                    ? Vector3.up * 26.0f
                    : UnityEngine.Random.insideUnitSphere * 8.5f;

                if (masterGrabActive && itemViewId > 0)
                {
                    masterGrabActive = false;
                    int localViewId = (local != null && local.photonView != null) ? local.photonView.ViewID : -1;
                    PhotonSync.Instance?.SendMasterPrankControl(
                        MasterItemRelay.PrankPhaseReleaseThrow,
                        itemViewId,
                        launchPos,
                        releaseRot,
                        launchVel,
                        angVel,
                        localViewId,
                        target.IsLocal,
                        wantLightDynamite);
                    litDynamite = wantLightDynamite;
                    // 本地同步写入抛掷元数据，保证砸向本地玩家时碰撞/粘附/结果追踪零延迟生效
                    SetThrownFields(item, Time.time, 1.0f, target.IsLocal ? null : local);
                    MarkBonkableAndGlobalThrown(item);
                }
                else
                {
                    // 若为 chaotic 档炸药，脱手瞬间点燃引信制造戏剧张力！
                    if (wantLightDynamite)
                    {
                        try
                        {
                            Dynamite dyn = item.GetComponentInChildren<Dynamite>(true);
                            if (dyn != null)
                            {
                                dyn.LightFlare();
                                litDynamite = true;
                            }
                        }
                        catch { }
                    }

                    PrepareMobForBallisticFlight(item, syncNetwork: true);
                    TrySetItemKinematicNetworked(item, false, launchPos, releaseRot);
                    try
                    {
                        if (isOnlineRoom && !PhotonNetwork.IsMasterClient && item.photonView != null && !item.photonView.IsMine)
                        {
                            // 野房未拿到所有权时兜底走原版 ApplyForceRPC（原版按 ForceMode.Acceleration 结算单物理帧，需除以 fixedDeltaTime 换算等价初速）
                            float accelScale = 1f / Mathf.Max(Time.fixedDeltaTime, 0.01f);
                            item.photonView.RPC("ApplyForceRPC", RpcTarget.All, launchVel * accelScale, angVel);
                        }
                        else
                        {
                            if (item.rig != null)
                            {
                                item.rig.isKinematic = false;
                                item.rig.constraints = RigidbodyConstraints.None;
                                item.rig.linearVelocity = launchVel;
                                item.rig.angularVelocity = angVel;
                            }
                            MasterItemRelay.ForceSyncItemPhysics(item, 16);

                            // 野房非房主接管过物品所有权：飞行落地后立刻归还房主，确保任何人拾取时房主可正常销毁（0 刷物）
                            if (isOnlineRoom && !PhotonNetwork.IsMasterClient && !litDynamite && item.photonView != null && item.photonView.IsMine)
                            {
                                PhotonSync.Instance?.ScheduleHandoverItemToMaster(item, Mathf.Clamp(flightTime + 0.45f, 0.75f, 1.45f));
                                unmoddedTookOwnership = false;
                            }
                        }

                        // 若砸向本地玩家，把 lastThrownCharacter 置空避免被原版“不砸自己”逻辑过滤；砸向队友则标记正常投掷者
                        SetThrownFields(item, Time.time, 1.0f, target.IsLocal ? null : local);
                        if (!target.IsLocal && item.photonView != null && local != null && local.photonView != null)
                        {
                            item.photonView.RPC("RPC_SetThrownData", RpcTarget.All, local.photonView.ViewID, 1.0f);
                        }
                        // 激活 PEAK 原版 Bonkable.thrown 与 Frisbee.OnItemThrown，确保飞盘/篮球/椰子等可靠触发击倒与气动滑翔！
                        MarkBonkableAndGlobalThrown(item);
                    }
                    catch (Exception ex)
                    {
                        _log?.LogWarning($"[Prank:Throw] 施加投掷初速度异常: {ex.Message}");
                    }
                }

                _carriedPrankItem = null;
                _controller?.TriggerEmote("cheer", 0.75f, 0.85f);
                _controller?.SfxSynth?.PlayBubblePop();
                float dist = Vector3.Distance(launchPos, target.Center);
                _log?.LogInfo(
                    $"[Prank:Throw] {Loc.Name}弹道校验通过，已将「{picked.DisplayName}」({picked.Kind}, litDyn={litDynamite}, masterRelay={useMasterRelay}) 以 {launchVel.magnitude:F1}m/s（预计飞行 {flightTime:F2}s）精准抛向 {targetLabel}（距 {dist:F1}m）。");

                // 启动投掷后即时结果监听协程（命中倒地由 RagdollEventPatch 立即 Flush，未倒地直击/粘附/接住/躲开/偏出由本协程立即 Flush）
                if (isOnlineToolCall && throwRec != null)
                {
                    StartCoroutine(MonitorThrownPrankOutcomeRoutine(throwRec));
                }
            }
            finally
            {
                if (masterGrabActive && itemViewId > 0)
                {
                    Vector3 dropPos = _carriedPrankItem != null ? _carriedPrankItem.transform.position : transform.position;
                    Quaternion dropRot = _carriedPrankItem != null ? _carriedPrankItem.transform.rotation : Quaternion.identity;
                    PhotonSync.Instance?.SendMasterPrankControl(
                        MasterItemRelay.PrankPhaseDropCancel,
                        itemViewId,
                        dropPos,
                        dropRot,
                        Vector3.zero,
                        Vector3.zero);
                    masterGrabActive = false;
                    _carriedPrankItem = null;
                }
                else if (_carriedPrankItem != null)
                {
                    TrySetItemKinematicNetworked(_carriedPrankItem, false, _carriedPrankItem.transform.position, _carriedPrankItem.transform.rotation);
                    try
                    {
                        if (_carriedPrankItem.rig != null)
                        {
                            _carriedPrankItem.rig.isKinematic = false;
                            _carriedPrankItem.rig.linearVelocity = Vector3.zero;
                        }
                        MasterItemRelay.ForceSyncItemPhysics(_carriedPrankItem, 8);
                        if (unmoddedTookOwnership && _carriedPrankItem.photonView != null && _carriedPrankItem.photonView.IsMine)
                        {
                            PhotonSync.Instance?.ScheduleHandoverItemToMaster(_carriedPrankItem, 0.10f);
                        }
                    }
                    catch { }
                    _carriedPrankItem = null;
                }
                _ignoredSourceFakeTf = null;
                _isExecutingPrank = false;
                _hasPrankLookTarget = false;
            }
        }

        // ======================== 真实重力抛物线避障预测与制高/侧翼寻点 ========================

        /// <summary>
        /// 按 Unity 真实物理碰撞矩阵生成道具的完整障碍层级掩码（弥补 HelperFunctions.AllPhysical 漏掉树根/木箱/装饰物层的问题）。
        /// </summary>
        private static int GetPrankObstacleMask(Item projectileItem = null)
        {
            int mask = 0;
            int itemLayer = 0;
            try
            {
                if (projectileItem != null) itemLayer = projectileItem.gameObject.layer;
            }
            catch { }

            for (int layer = 0; layer < 32; layer++)
            {
                // 排除 IgnoreRaycast(2)、UI(5) 与气泡烘焙层(31)
                if (layer == 2 || layer == 5 || layer == 31) continue;
                try
                {
                    if (!Physics.GetIgnoreLayerCollision(itemLayer, layer))
                    {
                        mask |= (1 << layer);
                    }
                }
                catch { }
            }

            try { mask |= HelperFunctions.GetMask(HelperFunctions.LayerType.AllPhysical); }
            catch { }

            return mask != 0 ? mask : Physics.DefaultRaycastLayers;
        }

        /// <summary>
        /// 读取道具实际非触发器碰撞体半径并叠加避障余量（篮球 >= 0.28m；扁平飞盘采用薄片气动净空 0.16m，避免误把躺地飞盘算成巨球擦地）。
        /// </summary>
        private static float MeasureProjectileSweepRadius(Item projectileItem, string itemKind)
        {
            if (itemKind == "frisbee") return 0.16f;

            float minRadius = 0.19f;
            if (itemKind == "basketball") minRadius = 0.28f;
            else if (itemKind == "beehive" || itemKind == "coconut") minRadius = 0.24f;
            else if (itemKind == "banana") minRadius = 0.15f;

            float measured = minRadius;
            if (projectileItem != null)
            {
                try
                {
                    Collider[] cols = projectileItem.GetComponentsInChildren<Collider>(false);
                    for (int i = 0; i < cols.Length; i++)
                    {
                        Collider c = cols[i];
                        if (c == null || !c.enabled || c.isTrigger) continue;
                        Vector3 ext = c.bounds.extents;
                        float maxExt = Mathf.Max(ext.x, Mathf.Max(ext.y, ext.z));
                        float minExt = Mathf.Min(ext.x, Mathf.Min(ext.y, ext.z));
                        // 扁平类物品（厚度极薄）用等效净空而非最大水平半径，防止垂直方向误擦地面
                        float r = (minExt < 0.06f && maxExt > 0.14f)
                            ? Mathf.Clamp(maxExt * 0.55f, 0.10f, 0.18f)
                            : maxExt;
                        if (r > 0.03f && r < 0.8f)
                        {
                            measured = Mathf.Max(measured, r + 0.05f);
                        }
                    }
                }
                catch { }
            }

            return Mathf.Clamp(measured, minRadius, 0.36f);
        }

        /// <summary>
        /// 当道具贴地平躺（如地板上的飞盘仅离地 3cm）时，先将伴侣起抛基准点平稳抬升至自然胸口高度（离地 ~1.05m，受天花板安全约束），
        /// 彻底杜绝贴地起抛或贴地寻点时立刻擦撞脚下地面 Coll。
        /// </summary>
        private Vector3 ResolveSafeThrowBaseAnchor(Vector3 rawPos, Item projectileItem, Character target)
        {
            try
            {
                int mask = GetPrankObstacleMask(projectileItem);
                float groundY = float.NaN;
                RaycastHit[] downHits = Physics.RaycastAll(
                    rawPos + Vector3.up * 0.30f,
                    Vector3.down,
                    1.45f,
                    mask,
                    QueryTriggerInteraction.Ignore);
                if (downHits != null && downHits.Length > 0)
                {
                    Array.Sort(downHits, (a, b) => a.distance.CompareTo(b.distance));
                    for (int i = 0; i < downHits.Length; i++)
                    {
                        Collider c = downHits[i].collider;
                        if (c == null || c.isTrigger) continue;
                        if (IsIgnoredPrankCollider(c, projectileItem, ignoreLooseGroundItems: true)) continue;
                        if (c.GetComponentInParent<Character>() != null) continue;
                        groundY = downHits[i].point.y;
                        break;
                    }
                }

                if (!float.IsNaN(groundY) && rawPos.y < groundY + 0.98f)
                {
                    float desiredY = groundY + 1.05f;
                    float liftDist = desiredY - rawPos.y;
                    float maxLift = liftDist;
                    RaycastHit[] upHits = Physics.RaycastAll(
                        rawPos + Vector3.up * 0.10f,
                        Vector3.up,
                        liftDist + 0.35f,
                        mask,
                        QueryTriggerInteraction.Ignore);
                    if (upHits != null && upHits.Length > 0)
                    {
                        Array.Sort(upHits, (a, b) => a.distance.CompareTo(b.distance));
                        for (int i = 0; i < upHits.Length; i++)
                        {
                            Collider c = upHits[i].collider;
                            if (c == null || c.isTrigger) continue;
                            if (IsIgnoredPrankCollider(c, projectileItem, ignoreLooseGroundItems: true)) continue;
                            if (c.GetComponentInParent<Character>() != null) continue;
                            maxLift = Mathf.Max(0f, upHits[i].distance - 0.30f);
                            break;
                        }
                    }

                    if (maxLift > 0.05f)
                    {
                        return new Vector3(rawPos.x, rawPos.y + Mathf.Min(liftDist, maxLift), rawPos.z);
                    }
                }
            }
            catch { }

            return rawPos;
        }

        /// <summary>
        /// 结合近距自动拉距点与周边可达制高/侧翼点位，寻找确认无障碍且具备击倒初速的发射位姿与初速度。
        /// </summary>
        private bool TryFindClearVantageAndArc(
            Vector3 baseAnchorPos,
            Character target,
            Item projectileItem,
            string itemKind,
            out Vector3 chosenVantagePos,
            out Vector3 bestLaunchPos,
            out Vector3 bestVel,
            out float bestFlightTime,
            out string blockReason)
        {
            chosenVantagePos = baseAnchorPos;
            bestLaunchPos = baseAnchorPos;
            bestVel = Vector3.zero;
            bestFlightTime = 0.5f;
            blockReason = "障碍物";

            if (target == null || target.data == null)
            {
                blockReason = "目标失效";
                return false;
            }

            // 先把贴地拾取位自然抬升到胸口高度（离地 ~1.05m），避免躺地飞盘等在起抛与寻点时直接擦撞脚下地面 Coll
            Vector3 liftBase = ResolveSafeThrowBaseAnchor(baseAnchorPos, projectileItem, target);

            Vector3 aimBase = Vector3.Lerp(target.Center, target.Head, itemKind == "frisbee" ? 0.42f : 0.52f);
            Vector3 toTargetFlat = aimBase - liftBase;
            toTargetFlat.y = 0f;
            float horizDist = toTargetFlat.magnitude;
            Vector3 fwd = horizDist > 0.05f ? (toTargetFlat / horizDist) : Vector3.forward;
            Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;

            float minEffectiveDist = ResolveMinEffectiveThrowDistance(projectileItem, itemKind);
            var candidateAnchors = new List<Vector3>(18);

            // 若离目标过近，优先尝试沿安全反方向/侧后方拉距至 4.8~6.6m，确保飞盘/篮球/椰子有足够加速空间并能可靠触发击倒！
            if (horizDist < minEffectiveDist)
            {
                float back1 = Mathf.Clamp(minEffectiveDist + 0.9f - horizDist, 1.4f, 5.2f);
                float back2 = Mathf.Clamp(minEffectiveDist + 2.2f - horizDist, 2.4f, 6.4f);
                candidateAnchors.Add(liftBase - fwd * back1 + Vector3.up * 0.25f);
                candidateAnchors.Add(liftBase - fwd * back1 + right * 1.65f + Vector3.up * 0.35f);
                candidateAnchors.Add(liftBase - fwd * back1 - right * 1.65f + Vector3.up * 0.35f);
                candidateAnchors.Add(liftBase - fwd * back2 + Vector3.up * 0.45f);
                candidateAnchors.Add(liftBase - fwd * back1 + Vector3.up * 1.05f);
                candidateAnchors.Add(liftBase + right * (minEffectiveDist * 0.85f) + Vector3.up * 0.35f);
                candidateAnchors.Add(liftBase - right * (minEffectiveDist * 0.85f) + Vector3.up * 0.35f);
            }

            candidateAnchors.Add(liftBase);
            candidateAnchors.Add(liftBase + Vector3.up * 0.95f);
            candidateAnchors.Add(liftBase + Vector3.up * 1.95f);
            candidateAnchors.Add(liftBase + right * 1.55f + Vector3.up * 0.55f);
            candidateAnchors.Add(liftBase - right * 1.55f + Vector3.up * 0.55f);
            candidateAnchors.Add(liftBase + fwd * 1.65f + Vector3.up * 0.75f);
            candidateAnchors.Add(liftBase + right * 2.35f + Vector3.up * 1.15f);
            candidateAnchors.Add(liftBase - right * 2.35f + Vector3.up * 1.15f);

            // 伴侣自身飞行避障检测以 liftBase（已离地）为起点并使用紧凑机身半径，避免起飞瞬间被脚下地面误拦截
            float moveCheckRadius = Mathf.Clamp(MeasureProjectileSweepRadius(projectileItem, itemKind) * 0.75f, 0.14f, 0.22f);

            // 两轮检索：第 1 轮优先保证满足击倒最低初速；第 2 轮仅在狭窄地形回退到慢速高抛
            for (int pass = 0; pass < 2; pass++)
            {
                bool enforceKnockdownSpeed = pass == 0;
                for (int i = 0; i < candidateAnchors.Count; i++)
                {
                    Vector3 anchor = candidateAnchors[i];
                    if ((anchor - liftBase).sqrMagnitude > 0.04f &&
                        HasSolidObstacleBetween(liftBase, anchor, moveCheckRadius, projectileItem, target))
                    {
                        continue;
                    }

                    Vector3 toAim = aimBase - anchor;
                    Vector3 dir = toAim.sqrMagnitude > 0.01f ? toAim.normalized : fwd;
                    Vector3 launchPos = anchor + dir * 0.44f + Vector3.up * 0.14f;

                    if (TryPredictClearHitArc(
                            launchPos,
                            target,
                            projectileItem,
                            itemKind,
                            out Vector3 vel,
                            out float ft,
                            out string reason,
                            aimPosOverride: null,
                            enforceKnockdownSpeed: enforceKnockdownSpeed))
                    {
                        chosenVantagePos = anchor;
                        bestLaunchPos = launchPos;
                        bestVel = vel;
                        bestFlightTime = ft;
                        blockReason = string.Empty;
                        return true;
                    }
                    if (!string.IsNullOrEmpty(reason)) blockReason = reason;
                }
            }

            return false;
        }

        private bool IsArcSegmentObstructed(
            Vector3 prevPos,
            Vector3 nextPos,
            float sweepRadius,
            int solidMask,
            Item projectileItem,
            Character target,
            out bool hitTarget,
            out string blockReason)
        {
            hitTarget = false;
            blockReason = string.Empty;

            Vector3 seg = nextPos - prevPos;
            float segLen = seg.magnitude;
            if (segLen > 0.001f)
            {
                Vector3 segDir = seg / segLen;

                // 1) 真实道具半径 SphereCast（捕捉树干/墙角/树根等实体障碍）
                RaycastHit[] hits = Physics.SphereCastAll(
                    prevPos,
                    sweepRadius,
                    segDir,
                    segLen,
                    solidMask,
                    QueryTriggerInteraction.Ignore);

                if (hits != null && hits.Length > 0)
                {
                    Array.Sort(hits, (x, y) => x.distance.CompareTo(y.distance));
                    for (int h = 0; h < hits.Length; h++)
                    {
                        Collider col = hits[h].collider;
                        if (col == null || col.isTrigger) continue;
                        if (IsIgnoredPrankCollider(col, projectileItem, ignoreLooseGroundItems: true)) continue;

                        Character hitChar = col.GetComponentInParent<Character>();
                        if (hitChar == target)
                        {
                            hitTarget = true;
                            return false;
                        }

                        blockReason = string.IsNullOrWhiteSpace(col.name) ? "地形障碍" : col.name;
                        return true;
                    }
                }

                // 2) 中心线 Raycast 补检（防止薄网面/凹面在球扫起止边沿漏检）
                RaycastHit[] rayHits = Physics.RaycastAll(
                    prevPos,
                    segDir,
                    segLen,
                    solidMask,
                    QueryTriggerInteraction.Ignore);
                if (rayHits != null && rayHits.Length > 0)
                {
                    Array.Sort(rayHits, (x, y) => x.distance.CompareTo(y.distance));
                    for (int h = 0; h < rayHits.Length; h++)
                    {
                        Collider col = rayHits[h].collider;
                        if (col == null || col.isTrigger) continue;
                        if (IsIgnoredPrankCollider(col, projectileItem, ignoreLooseGroundItems: true)) continue;

                        Character hitChar = col.GetComponentInParent<Character>();
                        if (hitChar == target)
                        {
                            hitTarget = true;
                            return false;
                        }

                        blockReason = string.IsNullOrWhiteSpace(col.name) ? "地形障碍" : col.name;
                        return true;
                    }
                }
            }

            // 3) 端点 OverlapSphere 消除 Unity SphereCast 对起点已重叠碰撞体的经典盲区
            //    注意：OverlapSphere 返回顺序不定，必须先确认是否已命中目标再判定为障碍，避免目标靠墙/靠椅时误报障碍！
            Collider[] endOverlaps = Physics.OverlapSphere(nextPos, sweepRadius * 0.85f, solidMask, QueryTriggerInteraction.Ignore);
            if (endOverlaps != null && endOverlaps.Length > 0)
            {
                string firstObstacle = null;
                for (int i = 0; i < endOverlaps.Length; i++)
                {
                    Collider col = endOverlaps[i];
                    if (col == null || col.isTrigger) continue;
                    if (IsIgnoredPrankCollider(col, projectileItem, ignoreLooseGroundItems: true)) continue;
                    Character hitChar = col.GetComponentInParent<Character>();
                    if (hitChar == target)
                    {
                        hitTarget = true;
                        return false;
                    }
                    if (firstObstacle == null)
                    {
                        firstObstacle = string.IsNullOrWhiteSpace(col.name) ? "地形障碍" : col.name;
                    }
                }
                if (firstObstacle != null)
                {
                    blockReason = firstObstacle;
                    return true;
                }
            }

            return false;
        }

        private static Vector3 SimulateDragArcEndpoint(Vector3 launchPos, Vector3 v0, Vector3 g, float drag, float ft, int steps)
        {
            Vector3 p = launchPos;
            Vector3 v = v0;
            float stepDt = ft / Mathf.Max(1, steps);
            for (int s = 0; s < steps; s++)
            {
                v += g * stepDt;
                if (drag > 0.001f) v *= Mathf.Clamp01(1f - drag * stepDt);
                p += v * stepDt;
            }
            return p;
        }

        /// <summary>
        /// 按真实重力、刚体空气阻尼、完整物理碰撞矩阵与真实道具半径逐段校验，严防中间有障碍物却误判可命中浪费整活机会。
        /// </summary>
        private bool TryPredictClearHitArc(
            Vector3 launchPos,
            Character target,
            Item projectileItem,
            string itemKind,
            out Vector3 bestVel,
            out float bestFlightTime,
            out string blockReason,
            Vector3? aimPosOverride = null,
            bool enforceKnockdownSpeed = true)
        {
            bestVel = Vector3.zero;
            bestFlightTime = 0.5f;
            blockReason = "障碍物";

            if (target == null || target.data == null)
            {
                blockReason = "目标无效";
                return false;
            }

            int solidMask = GetPrankObstacleMask(projectileItem);
            float sweepRadius = MeasureProjectileSweepRadius(projectileItem, itemKind);
            if (IsLaunchOriginBlocked(launchPos, sweepRadius, solidMask, projectileItem, target, out string originBlock))
            {
                blockReason = originBlock;
                return false;
            }

            Vector3 baseAim = aimPosOverride ?? Vector3.Lerp(target.Center, target.Head, itemKind == "frisbee" ? 0.42f : 0.52f);
            Vector3 rawVel = target.data.avarageVelocity;
            Vector3 targetVel = new Vector3(rawVel.x, rawVel.y * 0.18f, rawVel.z);
            if (targetVel.magnitude > 6.5f) targetVel = targetVel.normalized * 6.5f;

            float baseDist = Vector3.Distance(launchPos, baseAim);
            if (baseDist < 0.45f || baseDist > MaxTargetRangeMeters + 2f)
            {
                blockReason = baseDist < 0.45f ? "距离过近" : "超出射程";
                return false;
            }

            float minKnockdownSpeed = enforceKnockdownSpeed ? ResolveMinKnockdownSpeed(projectileItem, itemKind) : 5.0f;
            float drag = projectileItem != null && projectileItem.rig != null
                ? Mathf.Clamp(projectileItem.rig.linearDamping, 0f, 3.0f)
                : 0f;

            // 7 档抛物线速度/仰角：首档 26.5 m/s 覆盖篮球/飞盘 20 m/s 击倒阈值 + 空气阻尼余量，遇障碍自动切中高抛越障！
            float[] speedDivisors = { 26.5f, 23.0f, 19.5f, 16.0f, 12.5f, 9.2f, 6.8f };
            float[] minTimes = { 0.07f, 0.08f, 0.11f, 0.15f, 0.22f, 0.34f, 0.48f };
            float[] maxTimes = { 0.65f, 0.72f, 0.90f, 1.12f, 1.38f, 1.65f, 1.95f };
            Vector3 g = itemKind == "frisbee" ? Physics.gravity * 0.45f : Physics.gravity;
            int arcSteps = baseDist > 8.0f ? 22 : 16;

            for (int a = 0; a < speedDivisors.Length; a++)
            {
                float ft = Mathf.Clamp(baseDist / speedDivisors[a], minTimes[a], maxTimes[a]);
                // 使用锁定快照点时不再叠加额外提前量，让玩家在松手瞬间靠走位能闪开；预判阶段仅加轻微提前量
                Vector3 aimPoint = aimPosOverride.HasValue
                    ? baseAim
                    : baseAim + targetVel * Mathf.Clamp(ft * 0.18f, 0f, 0.20f);
                Vector3 v0 = (aimPoint - launchPos - 0.5f * g * ft * ft) / ft;

                // 针对有空气阻尼的道具执行一次阻尼落点迭代补偿，避免远距下坠撞障碍
                if (drag > 0.01f)
                {
                    Vector3 simEnd = SimulateDragArcEndpoint(launchPos, v0, g, drag, ft, arcSteps);
                    v0 += (aimPoint - simEnd) / Mathf.Max(0.08f, ft);
                }

                float spd = v0.magnitude;
                if (spd < minKnockdownSpeed || spd > 28.5f)
                {
                    if (spd < minKnockdownSpeed) blockReason = "初速不足";
                    continue;
                }

                bool obstructed = false;
                bool confirmedTargetHit = false;
                Vector3 prevPos = launchPos;
                Vector3 simVel = v0;
                float stepDt = ft / arcSteps;

                for (int s = 1; s <= arcSteps; s++)
                {
                    Vector3 nextPos;
                    if (drag > 0.01f)
                    {
                        simVel += g * stepDt;
                        simVel *= Mathf.Clamp01(1f - drag * stepDt);
                        nextPos = prevPos + simVel * stepDt;
                    }
                    else
                    {
                        float t = ft * ((float)s / arcSteps);
                        nextPos = launchPos + v0 * t + 0.5f * g * (t * t);
                    }

                    if (IsArcSegmentObstructed(prevPos, nextPos, sweepRadius, solidMask, projectileItem, target, out bool hitTarget, out string segBlock))
                    {
                        blockReason = segBlock;
                        obstructed = true;
                        break;
                    }

                    // 中远距（>6m）弹道中段额外校验 0.16m 下方净空，防止重球轻微下沉擦碰树根/低矮岩沿（气动滑翔飞盘不下沉，跳过）
                    if (!hitTarget && itemKind != "frisbee" && baseDist > 6.0f && s >= 2 && s <= arcSteps - 2)
                    {
                        Vector3 sagOffset = Vector3.down * 0.16f;
                        if (IsArcSegmentObstructed(prevPos + sagOffset, nextPos + sagOffset, sweepRadius * 0.78f, solidMask, projectileItem, target, out bool sagHitTarget, out string sagBlock))
                        {
                            if (!sagHitTarget)
                            {
                                blockReason = sagBlock;
                                obstructed = true;
                                break;
                            }
                        }
                    }

                    if (hitTarget)
                    {
                        confirmedTargetHit = true;
                        break;
                    }

                    prevPos = nextPos;
                }

                if (confirmedTargetHit || !obstructed)
                {
                    bestVel = v0;
                    bestFlightTime = ft;
                    blockReason = string.Empty;
                    return true;
                }
            }

            // 最终回退：若因场地极近导致未达到击倒速度，仍允许仅在非强制模式下接受低速，强制模式下返回 false 让上层继续拉距寻点
            if (enforceKnockdownSpeed && aimPosOverride.HasValue)
            {
                return TryPredictClearHitArc(
                    launchPos,
                    target,
                    projectileItem,
                    itemKind,
                    out bestVel,
                    out bestFlightTime,
                    out blockReason,
                    aimPosOverride,
                    enforceKnockdownSpeed: false);
            }

            return false;
        }

        private bool IsLaunchOriginBlocked(
            Vector3 launchPos,
            float radius,
            int solidMask,
            Item projectileItem,
            Character target,
            out string blockReason)
        {
            blockReason = string.Empty;
            try
            {
                Collider[] overlaps = Physics.OverlapSphere(launchPos, radius, solidMask, QueryTriggerInteraction.Ignore);
                if (overlaps == null) return false;
                for (int i = 0; i < overlaps.Length; i++)
                {
                    Collider col = overlaps[i];
                    if (col == null || col.isTrigger) continue;
                    if (IsIgnoredPrankCollider(col, projectileItem, ignoreLooseGroundItems: true)) continue;
                    if (target != null && col.GetComponentInParent<Character>() == target) continue;
                    blockReason = string.IsNullOrWhiteSpace(col.name) ? "近身障碍" : col.name;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private bool HasSolidObstacleBetween(Vector3 from, Vector3 to, float radius, Item projectileItem, Character target)
        {
            Vector3 delta = to - from;
            float dist = delta.magnitude;
            if (dist < 0.05f) return false;

            try
            {
                int mask = GetPrankObstacleMask(projectileItem);
                RaycastHit[] hits = Physics.SphereCastAll(from, radius, delta / dist, dist, mask, QueryTriggerInteraction.Ignore);
                if (hits == null) return false;
                for (int i = 0; i < hits.Length; i++)
                {
                    Collider col = hits[i].collider;
                    if (col == null || col.isTrigger) continue;
                    if (IsIgnoredPrankCollider(col, projectileItem, ignoreLooseGroundItems: true)) continue;
                    if (target != null && col.GetComponentInParent<Character>() == target) continue;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private bool IsIgnoredPrankCollider(Collider col, Item projectileItem, bool ignoreLooseGroundItems = false)
        {
            if (col == null) return true;
            Transform ct = col.transform;
            if (projectileItem != null && (ct == projectileItem.transform || ct.IsChildOf(projectileItem.transform)))
                return true;
            if (_controller != null && (ct == _controller.transform || ct.IsChildOf(_controller.transform)))
                return true;
            Transform stunTf = _controller != null ? _controller.StunPhysicsBodyTransform : null;
            if (stunTf != null && (ct == stunTf || ct.IsChildOf(stunTf)))
                return true;
            if (_hitTriggerGo != null && (ct == _hitTriggerGo.transform || ct.IsChildOf(_hitTriggerGo.transform)))
                return true;
            if (_ignoredSourceFakeTf != null && (ct == _ignoredSourceFakeTf || ct.IsChildOf(_ignoredSourceFakeTf)))
                return true;
            if (ignoreLooseGroundItems)
            {
                // 忽略地上散落的其他小型可拾取道具（如另一只躺地飞盘/雪球），避免成堆地物互相被当成实体墙阻挡
                try
                {
                    Item loose = col.GetComponentInParent<Item>();
                    if (loose != null && loose.itemState == ItemState.Ground && !(loose is Backpack))
                    {
                        return true;
                    }
                }
                catch { }
            }
            return false;
        }

        private static void TrySetItemKinematicNetworked(Item item, bool kinematic, Vector3 pos, Quaternion rot)
        {
            if (item == null) return;
            try
            {
                if (item.photonView != null)
                {
                    item.photonView.RPC("SetKinematicRPC", RpcTarget.All, kinematic, pos, rot);
                    return;
                }
            }
            catch { }

            try
            {
                item.SetKinematic(kinematic);
                item.transform.position = pos;
                item.transform.rotation = rot;
            }
            catch { }
        }

        private Character ResolvePrankTarget(Character local, string targetSpecifier, out string label)
        {
            string spec = (targetSpecifier ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(spec) ||
                spec.Equals("player", StringComparison.OrdinalIgnoreCase) ||
                spec.Equals("self", StringComparison.OrdinalIgnoreCase) ||
                spec.Equals("local", StringComparison.OrdinalIgnoreCase) ||
                spec == "玩家" ||
                spec == "我")
            {
                label = "玩家";
                return local;
            }

            Character resolved = ItemInspector.ResolveTargetCharacter(spec, out _);
            if (resolved != null)
            {
                string charName = !string.IsNullOrWhiteSpace(resolved.characterName)
                    ? resolved.characterName.Trim()
                    : "队友";
                label = resolved.IsLocal ? "玩家" : $"队友「{charName}」";
                return resolved;
            }

            label = spec;
            return null;
        }

        private static readonly FieldInfo FakeItemManagerAllItemsField =
            typeof(FakeItemManager).GetField("allFakeItems", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private List<PrankItemCandidate> ScanNearbyGroundCandidates(bool includeChaotic, IReadOnlyList<Item> preloadedItems = null)
        {
            var list = new List<PrankItemCandidate>();
            IReadOnlyList<Item> allItems = preloadedItems ?? Item.ALL_ITEMS;
            if (allItems == null) return list;

            Vector3 origin = transform.position;
            for (int i = 0; i < allItems.Count; i++)
            {
                Item it = allItems[i];
                if (it == null || !it.gameObject.activeInHierarchy) continue;
                if (it.itemState != ItemState.Ground) continue;
                if (it.blockInteraction) continue; // 排除滚得过大无法拾取的巨型雪球（Snowball.maxScaleToPickUp）
                if (it.photonView == null) continue;
                if (IsItemStuckToBody(it)) continue;

                float dist = Vector3.Distance(origin, it.transform.position);
                if (dist > ScanRadiusMeters) continue;

                ClassifyItem(it, out string displayName, out string kind, out string tier, out int prio);
                if (tier == "skip") continue;
                if (tier == "chaotic" && !includeChaotic) continue;

                list.Add(new PrankItemCandidate
                {
                    Item = it,
                    SourceFakeItem = null,
                    DisplayName = displayName,
                    Kind = kind,
                    Tier = tier,
                    Distance = dist,
                    Priority = prio
                });
            }

            // 优先直接读取原版 FakeItemManager.Instance 静态注册表（零全场景 FindObjectsByType 扫描）
            try
            {
                IReadOnlyList<FakeItem> fakeItems = null;
                FakeItemManager fim = FakeItemManager.Instance;
                if (fim != null && FakeItemManagerAllItemsField != null)
                {
                    fakeItems = FakeItemManagerAllItemsField.GetValue(fim) as IReadOnlyList<FakeItem>;
                }
                if (fakeItems == null)
                {
                    fakeItems = UnityEngine.Object.FindObjectsByType<FakeItem>(FindObjectsSortMode.None);
                }

                if (fakeItems != null && fakeItems.Count > 0)
                {
                    for (int i = 0; i < fakeItems.Count; i++)
                    {
                        FakeItem fi = fakeItems[i];
                        if (fi == null || fi.pickedUp || !fi.gameObject.activeInHierarchy) continue;
                        if (fi.index < 0 || fi.realItemPrefab == null) continue;

                        float dist = Vector3.Distance(origin, fi.transform.position);
                        if (dist > ScanRadiusMeters) continue;

                        ClassifyItem(fi.realItemPrefab, out string realName, out string kind, out string tier, out int prio);
                        if (tier == "skip") continue;
                        if (tier == "chaotic" && !includeChaotic) continue;

                        string pileLabel;
                        int pilePrio;
                        if (kind == "snowball")
                        {
                            pileLabel = Loc.T("雪堆(雪球)", "Snow Pile (Snowball)");
                            pilePrio = 95; // 略低于现成散落雪球(100)，高于飞盘(93)/篮球(89)
                        }
                        else
                        {
                            string fakeDisplay = !string.IsNullOrWhiteSpace(fi.itemName) ? fi.itemName.Trim() : realName;
                            pileLabel = Loc.F("野生{0}({1})", "Wild {0} ({1})", fakeDisplay, realName);
                            pilePrio = Mathf.Max(70, prio - 5);
                        }

                        list.Add(new PrankItemCandidate
                        {
                            Item = null,
                            SourceFakeItem = fi,
                            DisplayName = pileLabel,
                            Kind = kind,
                            Tier = tier,
                            Distance = dist,
                            Priority = pilePrio
                        });
                    }
                }
            }
            catch { }

            list.Sort((a, b) =>
            {
                int cmp = b.Priority.CompareTo(a.Priority);
                return cmp != 0 ? cmp : a.Distance.CompareTo(b.Distance);
            });
            return list;
        }

        private static List<PrankItemCandidate> FilterCandidatesByPreference(List<PrankItemCandidate> candidates, string preference)
        {
            var matched = new List<PrankItemCandidate>();
            if (candidates == null || candidates.Count == 0) return matched;
            string pref = (preference ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(pref))
            {
                matched.AddRange(candidates);
                return matched;
            }

            // 常见中英文别名映射（含雪堆 SNOWPILE、飞碟 disc 等）
            string wantKind = null;
            bool preferSourcePileOnly = pref.Contains("雪堆") || pref.Contains("snowpile") || pref.Contains("snow pile");
            if (pref.Contains("雪") || pref.Contains("snow")) wantKind = "snowball";
            else if (pref.Contains("飞盘") || pref.Contains("飞碟") || pref.Contains("frisbee") || pref.Contains("disc")) wantKind = "frisbee";
            else if (pref.Contains("篮球") || pref.Contains("basketball")) wantKind = "basketball";
            else if (pref.Contains("仙人") || pref.Contains("刺") || pref.Contains("cactus")) wantKind = "cactus";
            else if (pref.Contains("蝎") || pref.Contains("scorp")) wantKind = "scorpion";
            else if (pref.Contains("蜂") || pref.Contains("bee") || pref.Contains("hive")) wantKind = "beehive";
            else if (pref.Contains("炸") || pref.Contains("爆") || pref.Contains("dynamite")) wantKind = "dynamite";
            else if (pref.Contains("蕉") || pref.Contains("banana")) wantKind = "banana";
            else if (pref.Contains("椰") || pref.Contains("coco")) wantKind = "coconut";

            for (int i = 0; i < candidates.Count; i++)
            {
                PrankItemCandidate c = candidates[i];
                if (preferSourcePileOnly && !c.IsSourcePile) continue;
                if ((wantKind != null && c.Kind == wantKind) ||
                    c.DisplayName.IndexOf(pref, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (c.PrototypeItem != null && c.PrototypeItem.name.IndexOf(pref, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (c.SourceFakeItem != null && !string.IsNullOrWhiteSpace(c.SourceFakeItem.itemName) && c.SourceFakeItem.itemName.IndexOf(pref, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    matched.Add(c);
                }
            }

            // 若用户指定「雪堆」但周围已有现成散落雪球且无雪堆，允许平滑回退到雪球
            if (matched.Count == 0 && preferSourcePileOnly)
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (candidates[i].Kind == "snowball") matched.Add(candidates[i]);
                }
            }

            return matched;
        }

        internal static void ClassifyItem(Item it, out string displayName, out string kind, out string tier, out int priority)
        {
            displayName = it.UIData != null && !string.IsNullOrWhiteSpace(it.UIData.itemName)
                ? it.UIData.itemName.Trim()
                : it.name.Replace("(Clone)", string.Empty).Trim();
            string low = (displayName + " " + it.name).ToLowerInvariant();

            // 1) 关键任务/护符/背包/信号枪/冰镐/绳索等受保护物品一律排除，绝不拿去乱扔
            if (IsProtectedSpecialItem(it, low))
            {
                kind = "skip";
                tier = "skip";
                priority = 0;
                return;
            }

            // 2) 明确高危整蛊物（chaotic 档位）：先于 Bonkable 检测，杜绝高危物误入 playful 档
            if (it.GetComponentInChildren<StickyCactus>(true) != null ||
                it.GetComponentInChildren<CactusBall>(true) != null ||
                HasHarmfulStickyItem(it))
            {
                kind = "cactus";
                tier = "chaotic";
                priority = 92;
                return;
            }

            Scorpion scorpion = it.GetComponentInChildren<Scorpion>(true);
            if (scorpion != null && scorpion.enabled)
            {
                kind = "scorpion";
                tier = "chaotic";
                priority = 94;
                return;
            }

            if (it.GetComponentInChildren<Beehive>(true) != null)
            {
                kind = "beehive";
                tier = "chaotic";
                priority = 90;
                return;
            }

            Dynamite dyn = it.GetComponentInChildren<Dynamite>(true);
            if (dyn != null && !IsDynamiteExploded(dyn))
            {
                kind = "dynamite";
                tier = "chaotic";
                priority = 88;
                return;
            }

            // 3) 明确具备真实击倒/滑倒整蛊效果的轻度安全整蛊物（playful 档位）
            bool hasBonkOrRagdoll = HasEffectiveBonkable(it) || HasRagdollBreakable(it);

            if (it.GetComponentInChildren<Snowball>(true) != null)
            {
                kind = "snowball";
                tier = "playful";
                priority = 100;
                return;
            }

            if (it.GetComponentInChildren<Frisbee>(true) != null || (hasBonkOrRagdoll && (low.Contains("frisbee") || low.Contains("飞盘"))))
            {
                kind = "frisbee";
                tier = "playful";
                priority = 93;
                return;
            }

            if (it.GetComponentInChildren<Basketball>(true) != null || (hasBonkOrRagdoll && (low.Contains("basketball") || low.Contains("篮球"))))
            {
                kind = "basketball";
                tier = "playful";
                priority = 89;
                return;
            }

            // 仅真正带 BananaPeel 组件的香蕉皮能让人滑倒，彻底排除未吃的香蕉果实
            BananaPeel peel = it.GetComponentInChildren<BananaPeel>(true);
            if (peel != null && peel.enabled)
            {
                kind = "banana";
                tier = "playful";
                priority = 86;
                return;
            }

            // 仅具备真实击倒/碎裂击倒组件的椰子（完整椰子）可整蛊，排除无击倒效果的半颗椰肉
            if (hasBonkOrRagdoll && (low.Contains("coconut") || low.Contains("椰")))
            {
                kind = "coconut";
                tier = "playful";
                priority = 84;
                return;
            }

            // 其余地面道具必须经原生组件验证（有效 Bonkable 或碰撞击倒 Breakable）才纳入可用整蛊列表；
            // 彻底排除棒棒糖、浆果、绷带、能量棒等蓄力丢出也不会造成击退/眩晕/滑倒的普通物品。
            if (it.rig != null && it.CarryWeight <= 5 && hasBonkOrRagdoll)
            {
                kind = "bonkable";
                tier = "playful";
                priority = 72;
                return;
            }

            kind = "skip";
            tier = "skip";
            priority = 0;
        }

        private void OnDestroy()
        {
            if (_hitTriggerGo != null)
            {
                Destroy(_hitTriggerGo);
                _hitTriggerGo = null;
            }
            if (_hitVfxMat != null)
            {
                Destroy(_hitVfxMat);
                _hitVfxMat = null;
            }
        }
    }
}
