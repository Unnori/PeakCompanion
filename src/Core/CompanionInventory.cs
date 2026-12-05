using System;
using System.Collections;
using System.Reflection;
using BepInEx.Logging;
using Peak.Afflictions;
using PeakCompanion.Config;
using PeakCompanion.Network;
using PeakCompanion.UI;
using PeakCompanion.Visual;
using Photon.Pun;
using UnityEngine;
using UnityEngine.SceneManagement;
using Zorro.Core;

namespace PeakCompanion.Core
{
    /// <summary>
    /// 伴侣 1 格专属物品栏与物品能力执行引擎：
    /// - 严格通过 Player.EmptySlot / Player.AddItem / PhotonNetwork.Instantiate 与原版背包同步，杜绝联机复制刷物。
    /// - 按物品类别自动获得对应能力：
    ///   1) 食物/急救/Buff：自动解析 ItemAction 效果作用于玩家（默认）或指定队友；
    ///   2) 绳索（RopeSpool / RopeShooter）：在玩家或中键标记点部署真实联机攀爬绳索（未装 Mod 队友也可爬）；
    ///   3) 照明（Lantern / ItemTorch）：存放在包内时伴侣持续发出柔和 3D 照明光；
    ///   4) 其余道具：伴侣飞往标记点或指定玩家处递送/投放真实联机道具。
    /// - 同时支持离线独立模式下的快捷 1 格操作窗与自动急救。
    /// </summary>
    public struct CompanionThermalCarryBonus
    {
        public float HeldColdReliefPerSec;
        public float HeldHotReliefPerSec;
        public float HeldDrowsyReliefPerSec;
        public float HeldDrowsyInMistReliefPerSec;
        public bool IsEnhanced;
        public string SourceLabel;
    }

    public struct LanternStatusEffect
    {
        public CharacterAfflictions.STATUSTYPE StatusType;
        public float ReducePerSec;
        public float Radius;
    }

    public sealed class CompanionInventory : MonoBehaviour
    {
        private static readonly MethodInfo UpdateWeightMethod =
            typeof(CharacterAfflictions).GetMethod("UpdateWeight", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly MethodInfo IncrementPermanentItemsPlacedMethod =
            typeof(GameUtils).GetMethod("IncrementPermanentItemsPlaced", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo RescueHookIsPullingField =
            typeof(RescueHook).GetField("isPulling", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private ManualLogSource _log;
        private CompanionConfig _config;
        private Transform _visualAnchor;
        private CompanionBackpackWheel _nativeWheel;

        private bool _hasItem;
        private ushort _itemId;
        private ItemInstanceData _itemData;
        private Item _prefabRef;
        private ItemInfoDto _cachedInfo;
        private bool _isFeedingInProgress;
        private float _bagOpBusyUntil;

        // 原版救援抓钩执行锁 / 原版阳伞与降落伞状态
        private bool _isRescueHookActive;
        private bool _parasolGliding;
        private bool _parasolAutoEmergency;
        private float _parasolGlideStartTime;
        private float _parasolFallbackYDrag = 0.85f;
        private float _parasolFallbackXZDrag = 0.45f;
        private float _parasolSinceGroundedOnClose;
        private GameObject _liveParasolGo;
        private Item _liveParasolItem;
        private Parasol _liveParasolComp;
        private bool _liveParasolIsNetworked;
        private bool _autoParachuteDeployed;
        private float _autoGliderCooldownUntil;
        private GameObject _activeBingBongTempGo;
        private Coroutine _activeBingBongCleanupRoutine;

        // 统一「C 键贴贴能力 + 三档强度规则（原版还原 / 均衡探索 / 轻松休闲）」运行时状态
        internal static float ActiveSharedCarryWeightUnits { get; private set; }
        internal static bool IsLocalSharingOpenParasol { get; private set; }
        internal static bool IsLocalHuggingActive { get; private set; }
        internal static float ActiveHugGroundedRegenBonusRatio { get; private set; }
        private static float _lastGroundedRegenBoostAt = -999f;
        internal static void MarkGroundedRegenBoostTick() { _lastGroundedRegenBoostAt = Time.unscaledTime; }
        public static bool IsGroundedRegenBoostingNow =>
            IsLocalHuggingActive && ActiveHugGroundedRegenBonusRatio > 0.0001f && (Time.unscaledTime - _lastGroundedRegenBoostAt) <= 0.22f;
        public string ActiveHugShareLabel { get; private set; } = string.Empty;
        public HugAssistRules CurrentHugAssistRules => CompanionBalancePolicy.ResolveHugAssist(_config);
        private bool _isHugSharingParasol;
        private bool _hugShieldAppliedByUs;
        private float _nextHugShieldRefreshAt;
        private ItemSlot _hugPocketSlot;
        private Item _hugPocketBoundPrefab;
        private ItemInstanceData _hugPocketBoundData;
        private Character _hugPocketBoundChar;

        // 伴侣身旁浮动的 1 格物品小图标、原版风格实时耐久/燃料条、提灯光与原版迷雾安全区
        private GameObject _badgeQuad;
        private Material _badgeMat;
        private GameObject _badgeBarRoot;
        private Transform _badgeBarFillTf;
        private Material _badgeBarBgMat;
        private Material _badgeBarFillMat;
        private float _lastBadgeBarRatio = -1f;
        private bool _worldBadgeSuppressed;
        private CompanionLightRig _lightRig;
        private bool _lightOn;
        private bool _lastBroadcastLightLit;
        private ushort _lastBroadcastLightItemId;

        // Quicksave / F6 热重载持久化追踪（严格按当前局 RunId 绑定，杜绝机场带物、跨局带物与 SL 刷物）
        private const string AirportRunToken = "__AIRPORT__";
        private string _bagOwnerRunId = string.Empty;
        private string _lastObservedRunId = string.Empty;
        private bool _bagStoredInAirport;
        private bool _wasInAirport;
        private string _lastObservedSceneName = string.Empty;
        private bool _pendingQuicksaveRestore;
        private string _pendingQuicksaveRunId = string.Empty;
        private float _nextPersistCheckTime;

        // 伴侣 1 格背包轮盘打开追踪（已统一复用原版克隆 BackpackWheel，移除旧 IMGUI 兜底弹窗）
        private static CompanionInventory _openMenuOwner;

        // 离线自动辅助冷却与状态追踪（全部由 CompanionConfig 对应开关控制）
        private float _lastAutoAidTime = -999f;
        private float _nextAutoPluckCheckAt;
        private float _autoPluckSafeSince;
        private float _nextAutoPluckAt = -999f;
        private float _nextLanternSampleAt;
        private float _lanternDarkSince;
        private float _lanternBrightSince;
        private bool _autoLanternLitByUs;
        private bool _masterDisabled;

        public static bool AnyBagMenuOpen =>
            _openMenuOwner != null && _openMenuOwner.IsBagMenuOpen;

        public static bool TryConsumeEscape()
        {
            if (_openMenuOwner == null || !_openMenuOwner.IsBagMenuOpen) return false;
            _openMenuOwner.CloseBagMenu();
            return true;
        }
        public bool HasItem => _hasItem;
        public bool IsBagMenuOpen => _nativeWheel != null && _nativeWheel.IsOpen;
        public ItemInfoDto CurrentItemInfo
        {
            get
            {
                if (!_hasItem || _cachedInfo == null) return null;
                if (_prefabRef != null)
                {
                    ItemInspector.PopulateDynamicDurability(_cachedInfo, _prefabRef, _itemData, _lightOn);
                }
                return _cachedInfo;
            }
        }
        public CompanionBalanceRules CurrentBalanceRules => CompanionBalancePolicy.Resolve(_config);
        public bool HasGliderReady => _hasItem && _cachedInfo != null && _cachedInfo.Category == "glider";
        public bool HasAutoGliderProtection => HasGliderReady && CurrentBalanceRules.AllowAutoGliderDeploy;
        public bool IsParasolGliding => _parasolGliding;
        public bool IsParasolEmergencyHover => _parasolGliding && _parasolAutoEmergency;
        public bool IsRescueHookActive => _isRescueHookActive;
        public bool RequiresConfirmationForCurrent => _hasItem && _cachedInfo != null && _cachedInfo.RequiresConfirmation;
        public bool IsLightCurrentlyLit => _hasItem && _cachedInfo != null && _cachedInfo.Category == "light" && _lightOn && HasUsableLanternFuel();
        public ushort ActiveLightItemId => (!_masterDisabled && IsLightCurrentlyLit) ? _itemId : (ushort)0;

        private bool _suppressBagChangedEvent;

        public event Action<string, string> OnCompanionFeedback;
        public event Action<string, string, string> OnNarrativeEvent;
        public event Action<string, string, ItemInfoDto> OnBagChanged;

        public void Initialize(Transform visualAnchor, CompanionConfig config, ManualLogSource log)
        {
            _visualAnchor = visualAnchor;
            _config = config;
            _log = log;
            _lastObservedSceneName = SceneManager.GetActiveScene().name ?? string.Empty;
            _wasInAirport = IsAirportSceneName(_lastObservedSceneName);
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneLoaded += OnSceneLoaded;
            _nativeWheel = gameObject.AddComponent<CompanionBackpackWheel>();
            _nativeWheel.Initialize(this, _log);
            BuildSideBadge();
            BuildCompanionLight();
            RefreshAttachmentVisuals();
        }

        public void SetMasterDisabled(bool disabled)
        {
            _masterDisabled = disabled;
            if (disabled)
            {
                CloseBagMenu();
                ClearHugAbilityShare(StateSampler.TryGetLocalCharacter());
                StopParasolGlide();
                CleanupActiveBingBongDisplay();
                if (_badgeQuad != null) _badgeQuad.SetActive(false);
                if (_badgeBarRoot != null) _badgeBarRoot.SetActive(false);
                _lightRig?.SetState(false, _prefabRef);
                SyncNetworkLightStateIfChanged(false, 0);
            }
            else
            {
                RefreshAttachmentVisuals();
            }
        }

        /// <summary>
        /// 在机场关闭本机伴侣前，自动将伴侣背包里的物品安全退还到玩家背包或脚前地面，防止物品丢失。
        /// </summary>
        public bool TryReturnItemBeforeDisable(Character local, out string note)
        {
            note = string.Empty;
            if (!_hasItem) return true;
            Vector3 dropPos = local != null
                ? local.Head + (local.data != null && local.data.lookDirection_Flat.sqrMagnitude > 0.001f ? local.data.lookDirection_Flat.normalized : Vector3.forward) * 0.85f + Vector3.up * 0.1f
                : transform.position + Vector3.up * 0.2f;
            if (TryWithdrawToPlayer(local, dropPos, out string msg))
            {
                note = msg;
                return true;
            }
            if (TryDropStoredItem(local, "player", out _, out string dropMsg))
            {
                note = dropMsg;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 当前伴侣背包物品是否支持离线「到达标记点后短时间连标两次」立即部署/使用（自动跳过需二次确认的高危/献祭物与食物医疗品）。
        /// </summary>
        public bool IsEligibleForOfflineDoublePing()
        {
            if (!_hasItem || _cachedInfo == null) return false;
            if (_cachedInfo.RequiresConfirmation) return false;
            switch (_cachedInfo.Category)
            {
                case "rope":
                case "piton":
                case "vine":
                case "magic_bean":
                case "flare":
                case "constructable":
                case "rescue_hook":
                case "blowdart":
                case "hazard_throw":
                case "throwable":
                case "balloon":
                case "bugle":
                case "light":
                    return true;
                default:
                    return false;
            }
        }

        internal void RaiseFeedback(string msg, string expression)
        {
            OnCompanionFeedback?.Invoke(msg, expression);
        }

        internal bool GetStoredItemIconAndTint(out Texture2D icon, out Color tint)
        {
            if (!_hasItem || _prefabRef == null)
            {
                icon = null;
                tint = Color.white;
                return false;
            }
            return ResolveItemIconAndTint(_prefabRef, _itemData, out icon, out tint);
        }

        internal bool TryGetStoredDurabilityRatio(out float ratio)
        {
            if (!_hasItem || _prefabRef == null)
            {
                ratio = 0f;
                return false;
            }
            return TryGetItemDurabilityRatio(_prefabRef, _itemData, out ratio);
        }

        /// <summary>
        /// 1:1 对齐原版 InventoryItemUI.UpdateCookedAmount / SetItem：
        /// 优先走 Item.UIData.GetIcon()（自动兼容色盲/替代图标），并调用 ItemCooking.GetCookColor(cookedAmount) 染出烤熟/过熟/烤糊色泽。
        /// </summary>
        internal static bool ResolveItemIconAndTint(Item item, ItemInstanceData data, out Texture2D icon, out Color tint)
        {
            icon = null;
            tint = Color.white;
            if (item == null || item.UIData == null) return false;

            try { icon = item.UIData.GetIcon(); } catch { icon = null; }
            if (icon == null) icon = item.UIData.icon;
            if (icon == null) return false;

            int cooked = 0;
            try
            {
                if (data != null && data.TryGetDataEntry(DataEntryKey.CookedAmount, out IntItemData cEntry) && cEntry != null)
                {
                    cooked = cEntry.Value;
                }
                else if (item.cooking != null)
                {
                    cooked = item.cooking.preCooked;
                }
            }
            catch { }

            if (cooked > 0)
            {
                try
                {
                    tint = ItemCooking.GetCookColor(cooked);
                    tint.a = 1f;
                }
                catch
                {
                    tint = cooked == 1
                        ? new Color(0.84f, 0.56f, 0.34f, 1f)
                        : new Color(0.32f, 0.24f, 0.20f, 1f);
                }
            }

            return true;
        }

        /// <summary>
        /// 1:1 对齐原版 InventoryItemUI.TrySetFuel：
        /// 尊重 UIData.hideFuel；依次读取 DataEntryKey.UseRemainingPercentage（11）、Fuel/startingFuel、ItemUses/totalUses 返回 0..1 耐久占比。
        /// </summary>
        internal static bool TryGetItemDurabilityRatio(Item prefab, ItemInstanceData data, out float ratio)
        {
            ratio = 1f;
            if (prefab == null) return false;
            if (prefab.UIData != null && prefab.UIData.hideFuel) return false;

            try
            {
                if (data != null && data.TryGetDataEntry(DataEntryKey.UseRemainingPercentage, out FloatItemData pct) && pct != null)
                {
                    ratio = Mathf.Clamp01(pct.Value);
                    return true;
                }

                if (TryGetFuelLightConfig(prefab, out float maxFuel) && maxFuel > 0.01f)
                {
                    if (data != null && data.TryGetDataEntry(DataEntryKey.Fuel, out FloatItemData fuel) && fuel != null)
                    {
                        ratio = Mathf.Clamp01(fuel.Value / maxFuel);
                    }
                    else
                    {
                        ratio = 1f;
                    }
                    return true;
                }

                RopeSpool ropeSpool = prefab.GetComponentInChildren<RopeSpool>(true);
                if (ropeSpool != null && ropeSpool.ropeStartFuel > 0.01f)
                {
                    if (data != null && data.TryGetDataEntry(DataEntryKey.Fuel, out FloatItemData ropeFuel) && ropeFuel != null)
                    {
                        ratio = Mathf.Clamp01(ropeFuel.Value / ropeSpool.ropeStartFuel);
                    }
                    else
                    {
                        ratio = 1f;
                    }
                    return true;
                }

                if (prefab.totalUses > 1)
                {
                    if (data != null && data.TryGetDataEntry(DataEntryKey.ItemUses, out OptionableIntItemData uses) && uses != null && uses.HasData)
                    {
                        ratio = Mathf.Clamp01((float)uses.Value / prefab.totalUses);
                    }
                    else
                    {
                        ratio = 1f;
                    }
                    return true;
                }
            }
            catch { }

            return false;
        }

        private static bool _cachedNativeFuelColors;
        private static Color _nativeFuelFillColor = new Color(0.98f, 0.87f, 0.44f, 1.0f);
        private static Color _nativeFuelBgColor = new Color(0.08f, 0.09f, 0.12f, 0.86f);

        private static void EnsureNativeFuelColorsSampled()
        {
            if (_cachedNativeFuelColors) return;
            try
            {
                GUIManager gui = GUIManager.instance;
                if (gui == null || gui.items == null) return;
                for (int i = 0; i < gui.items.Length; i++)
                {
                    InventoryItemUI slot = gui.items[i];
                    if (slot == null || slot.fuelBar == null || slot.fuelBarFill == null) continue;

                    Color c = slot.fuelBarFill.color;
                    // 若原版填充图不是纯透明色，则直接采用原版色（保证不透明清晰，绝不发灰）
                    if (c.a > 0.2f && (c.r + c.g + c.b) > 0.25f)
                    {
                        _nativeFuelFillColor = new Color(c.r, c.g, c.b, 1.0f);
                    }

                    UnityEngine.UI.Image bgImg = slot.fuelBar.GetComponent<UnityEngine.UI.Image>();
                    if (bgImg != null && bgImg != slot.fuelBarFill && bgImg.color.a > 0.15f)
                    {
                        _nativeFuelBgColor = bgImg.color;
                    }
                    _cachedNativeFuelColors = true;
                    return;
                }
            }
            catch { }
        }

        internal static Color GetVanillaDurabilityBgColor()
        {
            EnsureNativeFuelColorsSampled();
            return _nativeFuelBgColor;
        }

        internal static Color GetVanillaDurabilityFillColor(float ratio)
        {
            // 对齐原版 InventoryItemUI.TrySetFuel：全程保持清晰的原生燃料条高亮色，绝不随比例衰减或发灰
            EnsureNativeFuelColorsSampled();
            return _nativeFuelFillColor;
        }

        internal static string GetSafeItemNameStatic(Item item, ItemInstanceData data = null) => GetSafeItemName(item, data);

        internal string GetQuickUseWheelLabel()
        {
            if (!_hasItem || _cachedInfo == null) return Loc.T("使用物品", "USE ITEM");
            string n = _cachedInfo.Name;
            switch (_cachedInfo.Category)
            {
                case "rope": return Loc.F("部署绳索：{0}", "DEPLOY ROPE: {0}", n);
                case "piton": return Loc.F("打入岩钉：{0}", "HAMMER PITON: {0}", n);
                case "vine": return Loc.F("架设藤蔓/链桥：{0}", "SHOOT BRIDGE: {0}", n);
                case "magic_bean": return Loc.F("种下魔豆：{0}", "PLANT BEAN: {0}", n);
                case "flare": return Loc.F("点燃信号弹：{0}", "LIGHT FLARE: {0}", n);
                case "constructable": return Loc.F("放置装置：{0}", "PLACE: {0}", n);
                case "rescue_hook": return Loc.F("发射救援抓钩：{0}", "FIRE RESCUE HOOK: {0}", n);
                case "bugle": return Loc.F("吹响号角：{0}", "TOOT BUGLE: {0}", n);
                case "scoutmaster_bugle": return Loc.F("⚠ 吹响侦察长号角：{0}", "⚠ CALL SCOUTMASTER: {0}", n);
                case "blowdart": return Loc.F("发射吹箭：{0}", "FIRE DART: {0}", n);
                case "glider": return _parasolGliding
                    ? Loc.F("收起阳伞：{0}", "CLOSE PARASOL: {0}", n)
                    : Loc.F("撑开阳伞：{0}", "OPEN PARASOL: {0}", n);
                case "hug_share":
                {
                    if (_prefabRef != null && _prefabRef.GetComponentInChildren<Peak.AmuletBase>(true) != null)
                    {
                        return IsStoredAmuletPowerEnabled()
                            ? Loc.F("关闭护符：{0}", "DISABLE AMULET: {0}", n)
                            : Loc.F("开启护符：{0}", "ENABLE AMULET: {0}", n);
                    }
                    return Loc.F("按 C 贴贴共享：{0}", "HUG (C) TO SHARE: {0}", n);
                }
                case "balloon": return Loc.F("给玩家系上气球：{0}", "TIE BALLOON: {0}", n);
                case "hazard_throw": return Loc.F("向标记点远投：{0}", "THROW AT PING: {0}", n);
                case "throwable": return Loc.F("朝目标 / 标记点丢出：{0}", "THROW / PLACE: {0}", n);
                case "high_cost_confirm": return Loc.F("⚠ 高代价触发：{0}", "⚠ HIGH-COST: {0}", n);
                case "light": return _lightOn ? Loc.F("熄灭照明：{0}", "LIGHT OFF: {0}", n) : Loc.F("点亮照明：{0}", "LIGHT ON: {0}", n);
                case "consumable": return Loc.F("喂食 / 治疗玩家：{0}", "FEED / HEAL: {0}", n);
                case "player_only": return Loc.F("交还玩家亲自使用：{0}", "DROP FOR PLAYER: {0}", n);
                default: return Loc.F("交还玩家亲自使用：{0}", "DROP FOR PLAYER: {0}", n);
            }
        }

        private static bool ShouldUseMasterItemRelay()
        {
            return PhotonSync.Instance != null &&
                   PhotonSync.Instance.IsInOnlineRoom &&
                   !PhotonNetwork.IsMasterClient &&
                   PhotonSync.Instance.IsMasterClientModded(PhotonSync.CapItemRelay);
        }

        private static bool IsAirportSceneName(string sceneName)
        {
            return !string.IsNullOrWhiteSpace(sceneName) &&
                   sceneName.IndexOf("Airport", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsMenuSceneName(string sceneName)
        {
            if (string.IsNullOrWhiteSpace(sceneName)) return false;
            return sceneName.IndexOf("Title", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   sceneName.IndexOf("MainMenu", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsInAirportContext(Character local)
        {
            if (local != null && local.inAirport) return true;
            return IsAirportSceneName(SceneManager.GetActiveScene().name);
        }

        /// <summary>
        /// 1:1 对齐《PEAK》原版 BackpackWheelSlice.get_canInteract / ItemUIData 规则：
        /// 拦截大背包、护照（Action_Passport）以及所有 UIData.canBackpack == false 或 canDrop == false 的不可入包物品。
        /// </summary>
        public static bool CanStorePrefab(Item prefab, out string rejectReason)
        {
            rejectReason = string.Empty;
            if (prefab == null)
            {
                rejectReason = Loc.T("无效物品，无法存入背包。", "Invalid item — cannot be stashed.");
                return false;
            }
            if (prefab is Backpack)
            {
                rejectReason = Loc.F("不能把大背包塞进{0}的 1 格小包里哦。", "Can't stuff a full backpack into {0}'s 1-slot bag.", Loc.Name);
                return false;
            }
            if (prefab.GetComponentInChildren<Action_Passport>(true) != null)
            {
                rejectReason = Loc.F("护照无法存入{0}的背包哦。", "Passport cannot be stashed in {0}'s bag.", Loc.Name);
                return false;
            }
            if (prefab.UIData != null && (!prefab.UIData.canBackpack || !prefab.UIData.canDrop))
            {
                string itemName = GetSafeItemName(prefab);
                rejectReason = Loc.F("「{0}」无法存入{1}的背包哦。", "'{0}' cannot be stashed in {1}'s bag.", itemName, Loc.Name);
                return false;
            }
            return true;
        }

        public static bool CanStoreHeldItem(Character local, Item held, out string rejectReason)
        {
            rejectReason = string.Empty;
            if (held == null)
            {
                rejectReason = Loc.T("你当前空手，没有可存入的物品。", "Hands are empty — nothing to stash.");
                return false;
            }
            if (!CanStorePrefab(held, out rejectReason))
                return false;

            try
            {
                StickyItemComponent heldSticky = held.GetComponentInChildren<StickyItemComponent>(true);
                if ((heldSticky != null && heldSticky.stuckToCharacter != null) ||
                    (local != null && local.data != null && local.data.currentStickyItem != null &&
                     local.data.currentStickyItem.gameObject == held.gameObject))
                {
                    rejectReason = Loc.T("粘在手上的物品无法存入背包哦。", "Cannot stash an item stuck to your hand.");
                    return false;
                }
            }
            catch { }

            return true;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (mode != LoadSceneMode.Single) return;

            string prevScene = _lastObservedSceneName;
            string nextScene = scene.name ?? string.Empty;
            _lastObservedSceneName = nextScene;

            bool enteringAirport = IsAirportSceneName(nextScene);
            bool enteringMenu = IsMenuSceneName(nextScene);
            bool leavingAirport = IsAirportSceneName(prevScene) || _bagStoredInAirport || _wasInAirport;

            // PEAK 整局爬山全程位于同一个 Level_* 场景内，任何 Single 切场景（机场 <-> 正式局 / 返回主菜单 / 重开新局 / 读档切图）
            // 都绝不允许把旧场景内存里的背包物品直接带入新场景；同局读档交由 Quicksave/RunId 校验恢复。
            if (_hasItem)
            {
                string prevItemName = _cachedInfo?.Name ?? _itemId.ToString();
                _log?.LogInfo($"[BagPersist] 场景切换（{prevScene} -> {nextScene}），已清空伴侣内存背包（原物品：{prevItemName}，airport={_bagStoredInAirport}）。");
                ClearSlot(persist: false);
            }

            if (enteringAirport || enteringMenu || leavingAirport)
            {
                CompanionBagPersistence.ClearSessionSnapshot(_log);
            }

            _bagStoredInAirport = false;
            _bagOwnerRunId = string.Empty;
            _lastObservedRunId = string.Empty;
            _wasInAirport = enteringAirport;
        }

        public bool TryStoreFromPlayer(Character local, out string message)
        {
            return TryStoreFromPlayerInternal(local, broadcastEmptySlot: true, out message);
        }

        private bool TryStoreFromPlayerInternal(Character local, bool broadcastEmptySlot, out string message)
        {
            message = string.Empty;
            if (Time.unscaledTime < _bagOpBusyUntil)
            {
                message = Loc.F("{0}正在同步背包，请稍候片刻。", "{0} is syncing the bag, please wait a moment.", Loc.Name);
                return false;
            }
            if (local == null || local.data == null || local.player == null || local.refs == null || local.refs.items == null)
            {
                message = Loc.T("玩家角色未就绪，无法存入物品。", "Player not ready to stash item.");
                return false;
            }

            Item held = local.data.currentItem;
            if (!CanStoreHeldItem(local, held, out message))
            {
                return false;
            }

            if (_hasItem)
            {
                message = Loc.F(
                    "{0}背包已满（当前：{1}），请先取出或互换。",
                    "{0}'s bag is full (holding {1}). Take or swap first.",
                    Loc.Name, _cachedInfo?.Name ?? Loc.T("物品", "item"));
                return false;
            }

            if (!TryReadHeldSlot(local, out byte slotIdx, out ItemInstanceData slotData))
            {
                message = Loc.T("未能读取当前物品栏槽位，存入已取消。", "Could not read active hotbar slot; stash canceled.");
                return false;
            }

            if (!ItemDatabase.TryGetItem(held.itemID, out Item prefab) || prefab == null)
            {
                message = Loc.F("物品 #{0} 暂不支持存入。", "Item #{0} cannot be stashed.", held.itemID);
                return false;
            }
            if (!CanStorePrefab(prefab, out message))
            {
                return false;
            }

            ItemInstanceData copied = slotData != null ? slotData.Copy() : (held.data != null ? held.data.Copy() : null);
            ItemInfoDto info = ItemInspector.InspectItem(held, copied);

            try
            {
                try { held.CancelUsePrimary(); } catch { }
                try { held.CancelUseSecondary(); } catch { }

                // 严格对齐原版 Backpack.Stash(Character, byte) 序列：
                // 1) EmptySlot 清空物品栏槽位（互换走房主原子代办时暂不单独发 RPCRemoveItemFromSlot，避免异步竞态）；
                // 2) DestroyHeldItemRpc 同步卸载并销毁玩家手中实体（杜绝“槽空但手还拿着”的幽灵道具）；
                // 3) UpdateWeight 刷新负重，并始终通过 EquipSlot(None) 广播空手状态给全体队友。
                local.player.EmptySlot(Optionable<byte>.Some(slotIdx), broadcastEmptySlot);
                if (local.photonView != null)
                {
                    local.photonView.RPC("DestroyHeldItemRpc", RpcTarget.All);
                }
                try
                {
                    if (local.refs.afflictions != null)
                        UpdateWeightMethod?.Invoke(local.refs.afflictions, null);
                }
                catch { }

                local.refs.items.EquipSlot(Optionable<byte>.None);
            }
            catch (Exception ex)
            {
                message = Loc.F("清空物品栏失败：{0}", "Failed to clear hotbar slot: {0}", ex.Message);
                _log?.LogWarning($"[Bag] {message}");
                return false;
            }

            bool storedInAirport = IsInAirportContext(local);
            _hasItem = true;
            _itemId = held.itemID;
            _itemData = copied;
            _prefabRef = prefab;
            _cachedInfo = info;
            _bagStoredInAirport = storedInAirport;
            _bagOwnerRunId = storedInAirport ? AirportRunToken : CompanionBagPersistence.ResolveCurrentRunId();
            // 严格继承提灯/蜡烛原本的点亮/熄灭状态（默认熄灭存入绝不自动点燃白烧燃料！）
            _lightOn = ReadLanternLitFlag(copied, prefab);
            _autoLanternLitByUs = false;

            RefreshAttachmentVisuals();
            if (!storedInAirport)
            {
                SyncSessionPersistence();
            }
            message = Loc.F("已收下「{0}」：{1}", "Stashed '{0}' - {1}", info.Name, DescribeCapabilityHint(info));
            _log?.LogInfo($"[Bag] {message} (lightOn={_lightOn}, runId={_bagOwnerRunId}, airport={storedInAirport})");
            NotifyBagChanged("store", $"玩家刚刚将「{info.Name}」放入你的背包（{DescribeCapabilityHint(info)}）。");
            return true;
        }

        private static bool TryGetFuelLightConfig(Item prefab, out float startingFuel)
        {
            startingFuel = 0f;
            if (prefab == null) return false;
            Lantern lantern = prefab.GetComponentInChildren<Lantern>(true);
            if (lantern != null)
            {
                startingFuel = lantern.startingFuel > 0.1f ? lantern.startingFuel : 90f;
                return true;
            }
            Candle candle = prefab.GetComponentInChildren<Candle>(true);
            if (candle != null)
            {
                startingFuel = candle.startingFuel > 0.1f ? candle.startingFuel : 90f;
                return true;
            }
            return false;
        }

        private static bool ReadLanternLitFlag(ItemInstanceData data, Item prefab)
        {
            if (!TryGetFuelLightConfig(prefab, out _))
                return false;
            try
            {
                if (data != null && data.TryGetDataEntry((DataEntryKey)3, out BoolItemData litEntry) && litEntry != null)
                    return litEntry.Value;
            }
            catch { }
            return false;
        }

        private static void WriteLanternLitFlag(ItemInstanceData data, Item prefab, bool lit)
        {
            if (data == null || !TryGetFuelLightConfig(prefab, out _))
                return;
            try
            {
                if (!data.TryGetDataEntry((DataEntryKey)3, out BoolItemData litEntry) || litEntry == null)
                {
                    litEntry = data.RegisterNewEntry<BoolItemData>((DataEntryKey)3);
                }
                if (litEntry != null)
                {
                    litEntry.Value = lit;
                }
            }
            catch { }
        }

        public void OnQuicksaveSaved(string runIdOverride = null, bool broadcastToRoom = true)
        {
            if (IsInAirportContext(StateSampler.TryGetLocalCharacter()) || _bagStoredInAirport)
                return;

            bool hasRealOwnerRun = !string.IsNullOrWhiteSpace(_bagOwnerRunId) &&
                                   !string.Equals(_bagOwnerRunId, AirportRunToken, StringComparison.OrdinalIgnoreCase);
            string runId = !string.IsNullOrWhiteSpace(runIdOverride)
                ? runIdOverride.Trim()
                : (hasRealOwnerRun
                    ? _bagOwnerRunId
                    : CompanionBagPersistence.ResolveCurrentRunId());
            if (_hasItem) WriteLanternLitFlag(_itemData, _prefabRef, _lightOn);
            CompanionBagPersistence.SaveQuicksaveSnapshot(runId, _hasItem, _itemId, _itemData, _lightOn, _log);

            if (broadcastToRoom && PhotonNetwork.IsMasterClient)
            {
                PhotonSync.Instance?.BroadcastQuicksaveBagSync(PhotonSync.QuicksaveOpSave, runId);
            }
        }

        public void OnQuicksaveLoaded(string savedRunId, bool broadcastToRoom = true)
        {
            _pendingQuicksaveRestore = true;
            _pendingQuicksaveRunId = savedRunId != null ? savedRunId.Trim() : string.Empty;
            if (!string.IsNullOrWhiteSpace(_pendingQuicksaveRunId))
            {
                TryRestoreFromPersistence(_pendingQuicksaveRunId, preferQuicksave: true);
            }

            if (broadcastToRoom && PhotonNetwork.IsMasterClient)
            {
                PhotonSync.Instance?.BroadcastQuicksaveBagSync(PhotonSync.QuicksaveOpLoad, _pendingQuicksaveRunId);
            }
        }

        public void OnQuicksaveDestroyed(bool broadcastToRoom = true)
        {
            CompanionBagPersistence.ClearQuicksaveSnapshot(_log);

            if (broadcastToRoom && PhotonNetwork.IsMasterClient)
            {
                PhotonSync.Instance?.BroadcastQuicksaveBagSync(PhotonSync.QuicksaveOpDestroy, string.Empty);
            }
        }

        private void SyncSessionPersistence()
        {
            Character local = StateSampler.TryGetLocalCharacter();
            string activeScene = SceneManager.GetActiveScene().name;
            if (_bagStoredInAirport ||
                string.Equals(_bagOwnerRunId, AirportRunToken, StringComparison.OrdinalIgnoreCase) ||
                IsAirportSceneName(activeScene) ||
                IsMenuSceneName(activeScene) ||
                (local != null && local.inAirport))
            {
                return;
            }

            string runId = CompanionBagPersistence.ResolveCurrentRunId();
            if (string.IsNullOrWhiteSpace(runId)) return;
            if (_hasItem)
            {
                _bagOwnerRunId = runId;
                WriteLanternLitFlag(_itemData, _prefabRef, _lightOn);
            }
            CompanionBagPersistence.SaveSessionSnapshot(runId, _hasItem, _itemId, _itemData, _lightOn, _log);
        }

        private void TickRunPersistence(Character local)
        {
            if (local == null) return;

            bool inAirport = IsInAirportContext(local);

            // 机场大厅内仅允许当前大厅临时保管（且绝不持久化到磁盘）；若携带上一正式局残留物则立刻清理
            if (inAirport)
            {
                if (_hasItem && !_bagStoredInAirport)
                {
                    ClearSlot(persist: false);
                    CompanionBagPersistence.ClearSessionSnapshot(_log);
                    _log?.LogInfo("[BagPersist] 玩家已返回机场，已自动清理上一局伴侣背包。");
                }
                _wasInAirport = true;
                _lastObservedRunId = string.Empty;
                return;
            }

            // 正式局保底闸门（不受 0.5s 轮询节流与 RunId 延迟影响）：
            // 任何来自机场或无有效局号的物品进入正式局时一律立即清空，彻底堵死机场刷物带入正式局漏洞！
            if (_hasItem &&
                (_bagStoredInAirport ||
                 _wasInAirport ||
                 string.Equals(_bagOwnerRunId, AirportRunToken, StringComparison.OrdinalIgnoreCase) ||
                 string.IsNullOrWhiteSpace(_bagOwnerRunId)))
            {
                string prevName = _cachedInfo?.Name ?? _itemId.ToString();
                _log?.LogInfo($"[BagPersist] 检测到机场或无局号残留物品「{prevName}」进入正式局，已立即清空伴侣背包。");
                ClearSlot(persist: false);
                _bagStoredInAirport = false;
                _bagOwnerRunId = string.Empty;
            }
            _wasInAirport = false;

            if (Time.unscaledTime < _nextPersistCheckTime && !_pendingQuicksaveRestore) return;
            _nextPersistCheckTime = Time.unscaledTime + 0.5f;

            string runId = CompanionBagPersistence.ResolveCurrentRunId();
            if (string.IsNullOrWhiteSpace(runId)) return;

            if (_pendingQuicksaveRestore &&
                (string.IsNullOrWhiteSpace(_pendingQuicksaveRunId) ||
                 string.Equals(_pendingQuicksaveRunId, runId, StringComparison.OrdinalIgnoreCase)))
            {
                _pendingQuicksaveRestore = false;
                _pendingQuicksaveRunId = string.Empty;
                _lastObservedRunId = runId;
                TryRestoreFromPersistence(runId, preferQuicksave: true);
                return;
            }

            if (!string.Equals(runId, _lastObservedRunId, StringComparison.OrdinalIgnoreCase))
            {
                _lastObservedRunId = runId;
                // 若开启了不同 RunId 的新局，立刻清除内存中旧局物品与旧局磁盘快照
                if (_hasItem && !string.Equals(_bagOwnerRunId, runId, StringComparison.OrdinalIgnoreCase))
                {
                    ClearSlot(persist: false);
                }
                CompanionBagPersistence.ClearStaleSnapshotsForNewRun(runId, _log);

                if (!_hasItem)
                {
                    TryRestoreFromPersistence(runId, preferQuicksave: false);
                }
            }
        }

        private void TryRestoreFromPersistence(string runId, bool preferQuicksave)
        {
            if (string.IsNullOrWhiteSpace(runId)) return;
            if (!CompanionBagPersistence.TryLoadForRun(
                    runId,
                    preferQuicksave,
                    out bool found,
                    out bool hasItem,
                    out ushort itemId,
                    out ItemInstanceData data,
                    out bool lightOn,
                    out string sourceLabel,
                    _log))
            {
                return;
            }

            if (!found) return;

            if (!hasItem)
            {
                if (_hasItem) ClearSlot(persist: false);
                _bagStoredInAirport = false;
                _bagOwnerRunId = runId;
                if (sourceLabel == "Quicksave")
                {
                    CompanionBagPersistence.SaveSessionSnapshot(runId, false, 0, null, false, _log);
                }
                return;
            }

            if (!ItemDatabase.TryGetItem(itemId, out Item prefab) || prefab == null)
            {
                _log?.LogWarning($"[BagPersist] ItemDatabase 中未找到持久化物品 #{itemId}，跳过恢复。");
                return;
            }
            if (!CanStorePrefab(prefab, out string rejectReason))
            {
                _log?.LogWarning($"[BagPersist] 持久化物品 #{itemId}（{GetSafeItemName(prefab)}）不符合入包规则（{rejectReason}），已丢弃恢复。");
                CompanionBagPersistence.SaveSessionSnapshot(runId, false, 0, null, false, _log);
                return;
            }

            _hasItem = true;
            _itemId = itemId;
            _itemData = data ?? new ItemInstanceData(Guid.NewGuid());
            _prefabRef = prefab;
            _bagStoredInAirport = false;
            _bagOwnerRunId = runId;
            _lightOn = lightOn && HasUsableLanternFuel();
            WriteLanternLitFlag(_itemData, _prefabRef, _lightOn);
            _cachedInfo = ItemInspector.InspectItem(prefab, _itemData);
            RefreshAttachmentVisuals();

            if (sourceLabel == "Quicksave")
            {
                // 读档成功后同步写入会话缓存，确保后续按 F6 热重载同样保留
                CompanionBagPersistence.SaveSessionSnapshot(runId, true, _itemId, _itemData, _lightOn, _log);
            }

            _log?.LogInfo($"[BagPersist] 已从 {sourceLabel} 恢复伴侣背包物品「{_cachedInfo?.Name ?? itemId.ToString()}」(runId={runId}, lightOn={_lightOn})。");
            NotifyBagChanged("restore", $"已恢复你背包里的物品「{_cachedInfo?.Name ?? itemId.ToString()}」。");
        }

        public bool TryWithdrawToPlayer(Character local, Vector3 dropFallbackPos, out string message)
        {
            message = string.Empty;
            if (_isFeedingInProgress || _isRescueHookActive)
            {
                message = Loc.F("{0}正在使用当前物品，请稍候片刻。", "{0} is currently busy with an item action, please wait.", Loc.Name);
                return false;
            }
            if (Time.unscaledTime < _bagOpBusyUntil)
            {
                message = Loc.F("{0}正在同步背包，请稍候片刻。", "{0} is syncing the bag, please wait a moment.", Loc.Name);
                return false;
            }
            if (!_hasItem)
            {
                message = Loc.F("{0}的背包目前是空的。", "{0}'s bag is empty.", Loc.Name);
                return false;
            }
            if (local == null || local.player == null)
            {
                message = Loc.T("玩家未就绪，无法取出物品。", "Player not ready to take item.");
                return false;
            }

            string itemName = _cachedInfo?.Name ?? Loc.T("物品", "item");
            ushort giveId = _itemId;
            Item savedPrefab = _prefabRef;
            WriteLanternLitFlag(_itemData, _prefabRef, _lightOn);
            ItemInstanceData dataToGive = _itemData != null ? _itemData.Copy() : null;

            // 联机非房主 + 已装 Mod 房主：交由房主权威执行 Player.AddItem（直入槽位并自动举起，满包则房主生成房间物品，彻底根治刷物）
            if (ShouldUseMasterItemRelay())
            {
                _bagOpBusyUntil = Time.unscaledTime + 0.55f;
                bool sent = PhotonSync.Instance.RequestMasterBagGiveOrSwap(
                    giveId,
                    dataToGive,
                    dropFallbackPos,
                    clearHotbarFirst: false,
                    clearSlotIdx: 0,
                    onComplete: (ok, addedToSlot) =>
                    {
                        _bagOpBusyUntil = 0f;
                        if (!ok)
                        {
                            _log?.LogWarning($"[Bag] 房主代理取出「{itemName}」超时或失败，回退地面生成并移交房主所有权。");
                            TrySpawnWorldItemLocalDirect(savedPrefab, dataToGive, dropFallbackPos, out _, out _);
                        }
                    });
                if (sent)
                {
                    ClearSlotSilent();
                    message = Loc.F("已把「{0}」还给你。", "Returned '{0}' to you.", itemName);
                    _log?.LogInfo($"[Bag] {message} (MasterRelay)");
                    NotifyBagChanged("take", $"玩家已从你的背包取回「{itemName}」，你的背包现已清空。");
                    return true;
                }
                _bagOpBusyUntil = 0f;
            }

            bool added = false;
            bool canAddLocally = PhotonNetwork.IsMasterClient || !PhotonNetwork.InRoom || PhotonNetwork.OfflineMode;
            if (canAddLocally)
            {
                try
                {
                    added = local.player.AddItem(giveId, dataToGive, out ItemSlot slot);
                    if (added && slot != null && local.refs != null && local.refs.items != null)
                    {
                        local.refs.items.EquipSlot(Optionable<byte>.Some(slot.itemSlotID));
                    }
                }
                catch (Exception ex)
                {
                    _log?.LogWarning($"[Bag] Player.AddItem 失败，尝试在地面生成: {ex.Message}");
                }
            }

            if (!added)
            {
                if (!TrySpawnWorldItemLocalDirect(savedPrefab, dataToGive, dropFallbackPos, out _, out string spawnErr))
                {
                    message = Loc.F("背包已满且地面投放失败：{0}", "Inventory full and drop failed: {0}", spawnErr);
                    return false;
                }
                ClearSlotSilent();
                message = canAddLocally
                    ? Loc.F("背包已满，已把「{0}」放在你面前。", "Inventory full — dropped '{0}' in front of you.", itemName)
                    : Loc.F("已把「{0}」放在你面前（野房模式已自动移交房主权限防刷物）。", "Dropped '{0}' in front of you (ownership handed to host).", itemName);
                NotifyBagChanged("take", $"玩家从你的背包取出了「{itemName}」（已放在玩家面前），你的背包现已清空。");
                return true;
            }

            ClearSlotSilent();
            message = Loc.F("已把「{0}」还给你。", "Returned '{0}' to you.", itemName);
            _log?.LogInfo($"[Bag] {message}");
            NotifyBagChanged("take", $"玩家已从你的背包取回「{itemName}」，你的背包现已清空。");
            return true;
        }

        public bool TrySwapWithPlayer(Character local, Vector3 dropFallbackPos, out string message)
        {
            if (_isFeedingInProgress || _isRescueHookActive)
            {
                message = Loc.F("{0}正在使用当前物品，请稍候片刻。", "{0} is currently busy with an item action, please wait.", Loc.Name);
                return false;
            }
            if (Time.unscaledTime < _bagOpBusyUntil)
            {
                message = Loc.F("{0}正在同步背包，请稍候片刻。", "{0} is syncing the bag, please wait a moment.", Loc.Name);
                return false;
            }
            if (!_hasItem)
                return TryStoreFromPlayer(local, out message);

            if (local == null || local.data == null || local.data.currentItem == null)
                return TryWithdrawToPlayer(local, dropFallbackPos, out message);

            // 互换前先校验手中新物是否允许入包，避免对大背包/护照等不可入包物品触发无效清槽与回滚闪烁
            if (!CanStoreHeldItem(local, local.data.currentItem, out message))
                return false;

            // 暂存当前伴侣包里的物品（保留提灯当前开关状态与剩余燃料）
            WriteLanternLitFlag(_itemData, _prefabRef, _lightOn);
            ushort oldId = _itemId;
            ItemInstanceData oldData = _itemData != null ? _itemData.Copy() : null;
            Item oldPrefab = _prefabRef;
            bool oldLightOn = _lightOn;
            bool oldStoredInAirport = _bagStoredInAirport;
            string oldOwnerRunId = _bagOwnerRunId;
            string oldName = _cachedInfo?.Name ?? Loc.T("原物品", "previous item");

            byte heldSlotIdx = 0;
            bool useMasterRelay = ShouldUseMasterItemRelay() && TryReadHeldSlot(local, out heldSlotIdx, out _);

            // 先清伴侣包并存入玩家手里的新物品（屏蔽中间态事件，互换成功后统一发一条 swap）
            bool storedOk;
            string storeMsg;
            bool prevSuppress = _suppressBagChangedEvent;
            _suppressBagChangedEvent = true;
            try
            {
                ClearSlot(persist: false);
                // 走房主原子互换时暂不单独广播 RPCRemoveItemFromSlot，由房主在单次 AddItem 事务内原子清旧槽+塞新物
                storedOk = TryStoreFromPlayerInternal(local, broadcastEmptySlot: !useMasterRelay, out storeMsg);
            }
            finally
            {
                _suppressBagChangedEvent = prevSuppress;
            }

            if (!storedOk)
            {
                // 回滚
                _hasItem = true;
                _itemId = oldId;
                _itemData = oldData;
                _prefabRef = oldPrefab;
                _lightOn = oldLightOn;
                _bagStoredInAirport = oldStoredInAirport;
                _bagOwnerRunId = oldOwnerRunId;
                _cachedInfo = ItemInspector.InspectItem(oldPrefab, oldData);
                RefreshAttachmentVisuals();
                message = storeMsg;
                return false;
            }

            if (useMasterRelay)
            {
                _bagOpBusyUntil = Time.unscaledTime + 0.65f;
                bool sent = PhotonSync.Instance.RequestMasterBagGiveOrSwap(
                    oldId,
                    oldData,
                    dropFallbackPos,
                    clearHotbarFirst: true,
                    clearSlotIdx: heldSlotIdx,
                    onComplete: (ok, addedToSlot) =>
                    {
                        _bagOpBusyUntil = 0f;
                        if (!ok)
                        {
                            try { local?.player?.EmptySlot(Optionable<byte>.Some(heldSlotIdx), true); } catch { }
                            _log?.LogWarning($"[Bag] 房主代理互换归还「{oldName}」超时或失败，补清旧槽并回退地面生成。");
                            TrySpawnWorldItemLocalDirect(oldPrefab, oldData, dropFallbackPos, out _, out _);
                        }
                    });
                if (sent)
                {
                    message = Loc.F("已互换：收下「{0}」，归还「{1}」。", "Swapped: stashed '{0}', returned '{1}'.", _cachedInfo?.Name, oldName);
                    NotifyBagChanged("swap", $"玩家刚刚互换了你背包里的物品：现存放「{_cachedInfo?.Name}」（{DescribeCapabilityHint(_cachedInfo)}），原「{oldName}」已归还玩家。");
                    return true;
                }
                // 发送失败时立即补清旧槽位并走本地回退
                _bagOpBusyUntil = 0f;
                try { local?.player?.EmptySlot(Optionable<byte>.Some(heldSlotIdx), true); } catch { }
            }

            // 把原先伴侣包里的物品还给玩家（房主/离线直入背包；野房非房主地面生成并立刻交权给房主防刷物）
            bool gaveBack = false;
            if (PhotonNetwork.IsMasterClient || !PhotonNetwork.InRoom || PhotonNetwork.OfflineMode)
            {
                try
                {
                    gaveBack = local.player.AddItem(oldId, oldData, out ItemSlot slot);
                    if (gaveBack && slot != null && local.refs != null && local.refs.items != null)
                    {
                        local.refs.items.EquipSlot(Optionable<byte>.Some(slot.itemSlotID));
                    }
                }
                catch { }
            }

            if (!gaveBack)
            {
                TrySpawnWorldItemLocalDirect(oldPrefab, oldData, dropFallbackPos, out _, out _);
            }

            message = Loc.F("已互换：收下「{0}」，归还「{1}」。", "Swapped: stashed '{0}', returned '{1}'.", _cachedInfo?.Name, oldName);
            NotifyBagChanged("swap", $"玩家刚刚互换了你背包里的物品：现存放「{_cachedInfo?.Name}」（{DescribeCapabilityHint(_cachedInfo)}），原「{oldName}」已归还玩家。");
            return true;
        }

        /// <summary>
        /// 按伴侣背包内物品类型执行对应能力（消耗品给玩家/队友、绳索/岩钉/藤蔓/魔豆/信号弹/装置部署、
        /// 救援抓钩活体锚点拉人、号角/吹箭/气球/伞具、高危投掷、高代价二次确认、照明开关等）。
        /// </summary>
        public bool TryUseStoredItem(
            Character local,
            string targetSpecifier,
            Vector3? pingPoint,
            Vector3? pingNormal,
            out Vector3? actionMoveSpot,
            out string message,
            bool confirmed = false,
            bool requireExplicitPing = false)
        {
            actionMoveSpot = null;
            message = string.Empty;

            if (!_hasItem || _prefabRef == null || _cachedInfo == null)
            {
                message = Loc.F("{0}背包是空的，没有可使用的物品。", "{0}'s bag is empty.", Loc.Name);
                return false;
            }

            if (_isFeedingInProgress || _isRescueHookActive)
            {
                message = Loc.F("{0}正在使用当前物品，请稍候片刻。", "{0} is currently busy with an item action, please wait.", Loc.Name);
                return false;
            }

            string cat = _cachedInfo.Category;
            CompanionBalanceRules rules = CurrentBalanceRules;

            // 纯伴游/损友预留档：仅允许照明、消耗品、普通号角与近身递物，不替玩家部署地形/远程/牵引工具
            if (!rules.AllowTerrainTools &&
                (cat == "rope" || cat == "piton" || cat == "vine" || cat == "magic_bean" ||
                 cat == "flare" || cat == "constructable" || cat == "rescue_hook" ||
                 cat == "blowdart" || cat == "glider" || cat == "balloon" || cat == "hazard_throw"))
            {
                message = Loc.F(
                    "当前处于「纯伴游 / 损友档」，{0}力气太小干不了地形/工具重活啦！自己动手或在 Alt+C 切换平衡档位吧。",
                    "Pure Companion / Banter mode active: {0} is too tiny for terrain/tool actions! Switch Balance Mode in Alt+C if needed.",
                    Loc.Name);
                return false;
            }

            // 1. 照明类（提灯 / 仙子提灯 / 蜡烛 / 火把）：切换伴侣随身灯光（校验剩余燃料）
            if (cat == "light")
            {
                if (!_lightOn && !HasUsableLanternFuel())
                {
                    message = Loc.F("「{0}」的燃料已经耗尽，无法再点亮。", "'{0}' is out of fuel.", _cachedInfo.Name);
                    return false;
                }
                _lightOn = !_lightOn;
                _autoLanternLitByUs = false; // 手动操作后尊重玩家意愿，不立刻自动熄灭
                if (_itemData == null) _itemData = new ItemInstanceData(Guid.NewGuid());
                WriteLanternLitFlag(_itemData, _prefabRef, _lightOn);
                RefreshAttachmentVisuals();
                CompanionLightRig.PlayToggleSfx(_prefabRef, _lightOn, _visualAnchor != null ? _visualAnchor.position : transform.position);
                SyncSessionPersistence();
                message = _lightOn
                    ? Loc.F("已点亮背包里的「{0}」，{1}正在照亮并温暖周围。", "Lit '{0}' in {1}'s bag.", _cachedInfo.Name, Loc.Name)
                    : Loc.F("已暂时熄灭背包里的「{0}」。", "Turned off '{0}' in {1}'s bag.", _cachedInfo.Name, Loc.Name);
                NotifyBagChanged("light_toggle", _lightOn ? $"你点亮了背包里的「{_cachedInfo.Name}」。" : $"你熄灭了背包里的「{_cachedInfo.Name}」。");
                return true;
            }

            // 2. 绳索类（绳卷 / 反重力绳卷 / 绳索发射器）：部署真实联机攀爬绳索（必须命中真实实体地形，绝不半空空放！）
            if (cat == "rope")
            {
                RopeShooter ropeShooterPrefab = _prefabRef.GetComponentInChildren<RopeShooter>(true);
                RopeSpool ropeSpoolPrefab = _prefabRef.GetComponentInChildren<RopeSpool>(true);
                bool isRangedLauncher = ropeShooterPrefab != null;
                bool isAntiRope = ropeSpoolPrefab != null && ropeSpoolPrefab.isAntiRope;
                bool isCoopHandLimited = !isRangedLauncher && rules.HandPlacedToolMaxRange > 0f && rules.HandPlacedToolMaxRange < 500f;

                float shooterMaxLen = ropeShooterPrefab != null && ropeShooterPrefab.maxLength > 2f ? ropeShooterPrefab.maxLength : 35f;
                float effectiveMaxRange = isRangedLauncher
                    ? shooterMaxLen
                    : (isCoopHandLimited ? rules.HandPlacedToolMaxRange : 25f);

                var ropeOpt = new DeploySurfaceOptions
                {
                    MaxRange = effectiveMaxRange,
                    CrosshairSearchRange = isRangedLauncher ? shooterMaxLen : (isCoopHandLimited ? rules.HandPlacedToolMaxRange : 18f),
                    MaxPingRange = effectiveMaxRange,
                    MaxPingAgeSec = 30f,
                    PreferWall = isRangedLauncher,
                    RequireExplicitPing = requireExplicitPing,
                    AllowFreshAutoPing = true,
                    AllowCliffLipFallback = !isRangedLauncher && !isAntiRope,
                    RequireCliffDropOffForLip = !isRangedLauncher && !isAntiRope,
                    AllowUnderFeetFallback = false,
                    AllowFrontWallFallback = !isRangedLauncher,
                    AllowClimbingWallFallback = !isRangedLauncher,
                    MinNormalY = -0.35f,
                    MaxNormalYForFallback = 1.0f,
                    MaxSlopeAngleFromUp = 0f,
                    IsCoopHandLimited = isCoopHandLimited,
                    ToolLabelZh = isRangedLauncher ? "绳索发射器" : (isAntiRope ? "反重力绳卷" : "普通绳卷"),
                    ToolLabelEn = isRangedLauncher ? "Rope Cannon" : (isAntiRope ? "Anti-Rope Spool" : "Rope Spool"),
                    ExtraHintZh = isRangedLauncher ? string.Empty : "（绳索发射器不受限）",
                    ExtraHintEn = isRangedLauncher ? string.Empty : " (Rope Cannon is unrestricted)"
                };

                if (!TryResolveToolDeployPoint(local, pingPoint, pingNormal, ropeOpt, out Vector3 anchorPos, out Vector3 anchorNormal, out string deployErr))
                {
                    message = deployErr;
                    return false;
                }
                if (_itemData == null) _itemData = new ItemInstanceData(Guid.NewGuid());
                if (TryDeployNetworkedRope(_prefabRef, _itemData, local, anchorPos, anchorNormal, out bool ropeConsumedAll, out string ropeMsg))
                {
                    actionMoveSpot = anchorPos + anchorNormal * 0.6f + Vector3.up * 0.4f;
                    if (ropeConsumedAll) ClearSlot();
                    else CommitPartialUseChange();
                    message = ropeMsg;
                    return true;
                }
                message = ropeMsg;
                return false;
            }

            // 3. 攀爬岩钉（ClimbingSpikeComponent）：在标记岩壁或准星/身旁岩壁钉入真实联机岩钉（严禁半空/天花板/平地兜底空放）
            if (cat == "piton")
            {
                bool isCoopHandLimited = rules.HandPlacedToolMaxRange > 0f && rules.HandPlacedToolMaxRange < 500f;
                var pitonOpt = new DeploySurfaceOptions
                {
                    MaxRange = isCoopHandLimited ? rules.HandPlacedToolMaxRange : 22f,
                    CrosshairSearchRange = isCoopHandLimited ? rules.HandPlacedToolMaxRange : 18f,
                    MaxPingRange = isCoopHandLimited ? rules.HandPlacedToolMaxRange : 22f,
                    MaxPingAgeSec = 30f,
                    PreferWall = true,
                    RequireExplicitPing = requireExplicitPing,
                    AllowFreshAutoPing = true,
                    AllowCliffLipFallback = false,
                    RequireCliffDropOffForLip = false,
                    AllowUnderFeetFallback = false,
                    AllowFrontWallFallback = true,
                    AllowClimbingWallFallback = true,
                    MinNormalY = -0.45f,
                    MaxNormalYForFallback = 0.85f,
                    MaxSlopeAngleFromUp = 0f,
                    IsCoopHandLimited = isCoopHandLimited,
                    ToolLabelZh = "岩钉",
                    ToolLabelEn = "Piton",
                    ExtraHintZh = string.Empty,
                    ExtraHintEn = string.Empty
                };

                if (!TryResolveToolDeployPoint(local, pingPoint, pingNormal, pitonOpt, out Vector3 spikePos, out Vector3 spikeNormal, out string deployErr))
                {
                    message = deployErr;
                    return false;
                }
                if (TryDeployNetworkedPiton(_prefabRef, local, spikePos, spikeNormal, out string pitonMsg))
                {
                    actionMoveSpot = spikePos + spikeNormal * 0.65f + Vector3.up * 0.25f;
                    ClearSlot();
                    message = pitonMsg;
                    return true;
                }
                message = pitonMsg;
                return false;
            }

            // 4. 藤蔓 / 链条发射器（VineShooter）：严格校验对侧真实岩壁落点与原版射程，绝不半空截断或空放！
            if (cat == "vine")
            {
                VineShooter vinePrefab = _prefabRef.GetComponentInChildren<VineShooter>(true);
                float vineMaxLen = vinePrefab != null && vinePrefab.maxLength > 2f ? vinePrefab.maxLength : 35f;
                var vineOpt = new DeploySurfaceOptions
                {
                    MaxRange = vineMaxLen,
                    CrosshairSearchRange = vineMaxLen,
                    MaxPingRange = vineMaxLen,
                    MaxPingAgeSec = 30f,
                    PreferWall = true,
                    RequireExplicitPing = requireExplicitPing,
                    AllowFreshAutoPing = true,
                    AllowCliffLipFallback = false,
                    RequireCliffDropOffForLip = false,
                    AllowUnderFeetFallback = false,
                    AllowFrontWallFallback = false,
                    AllowClimbingWallFallback = false,
                    MinNormalY = -0.60f,
                    MaxNormalYForFallback = 1.0f,
                    MaxSlopeAngleFromUp = 0f,
                    IsCoopHandLimited = false,
                    ToolLabelZh = "藤蔓/链条发射器",
                    ToolLabelEn = "Vine/Chain Launcher",
                    ExtraHintZh = string.Empty,
                    ExtraHintEn = string.Empty
                };

                if (!TryResolveToolDeployPoint(local, pingPoint, pingNormal, vineOpt, out Vector3 endPos, out _, out string deployErr))
                {
                    message = deployErr;
                    return false;
                }
                if (TryDeployNetworkedVine(_prefabRef, _itemData, local, endPos, out bool consumedAll, out string vineMsg))
                {
                    actionMoveSpot = endPos + Vector3.up * 0.5f;
                    if (consumedAll) ClearSlot();
                    else CommitPartialUseChange();
                    message = vineMsg;
                    return true;
                }
                message = vineMsg;
                return false;
            }

            // 5. 魔豆（MagicBean）：必须命中真实实体地形表面再投下种植，杜绝向悬崖深渊/半空空扔白白损失！
            if (cat == "magic_bean")
            {
                var beanOpt = new DeploySurfaceOptions
                {
                    MaxRange = 24f,
                    CrosshairSearchRange = 20f,
                    MaxPingRange = 24f,
                    MaxPingAgeSec = 30f,
                    PreferWall = false,
                    RequireExplicitPing = requireExplicitPing,
                    AllowFreshAutoPing = true,
                    AllowCliffLipFallback = true,
                    RequireCliffDropOffForLip = false,
                    AllowUnderFeetFallback = true,
                    AllowFrontWallFallback = true,
                    AllowClimbingWallFallback = false,
                    MinNormalY = -0.25f,
                    MaxNormalYForFallback = 1.0f,
                    MaxSlopeAngleFromUp = 0f,
                    IsCoopHandLimited = false,
                    ToolLabelZh = "魔豆",
                    ToolLabelEn = "Magic Bean",
                    ExtraHintZh = string.Empty,
                    ExtraHintEn = string.Empty
                };

                if (!TryResolveToolDeployPoint(local, pingPoint, pingNormal, beanOpt, out Vector3 beanPos, out Vector3 beanNormal, out string deployErr))
                {
                    message = deployErr;
                    return false;
                }
                if (TryDeployNetworkedMagicBean(_prefabRef, _itemData, beanPos, beanNormal, out string beanMsg))
                {
                    actionMoveSpot = beanPos + beanNormal * 0.8f + Vector3.up * 0.5f;
                    ClearSlot();
                    message = beanMsg;
                    return true;
                }
                message = beanMsg;
                return false;
            }

            // 6. 信号弹（Flare）：在标点/准星或稳固脚下地面点燃投放（山顶自动叫直升机），绝不悬空乱丢进深渊
            if (cat == "flare")
            {
                bool isCoopHandLimited = rules.HandPlacedToolMaxRange > 0f && rules.HandPlacedToolMaxRange < 500f;
                var flareOpt = new DeploySurfaceOptions
                {
                    MaxRange = isCoopHandLimited ? rules.HandPlacedToolMaxRange : 22f,
                    CrosshairSearchRange = isCoopHandLimited ? rules.HandPlacedToolMaxRange : 18f,
                    MaxPingRange = isCoopHandLimited ? rules.HandPlacedToolMaxRange : 22f,
                    MaxPingAgeSec = 30f,
                    PreferWall = false,
                    RequireExplicitPing = requireExplicitPing,
                    AllowFreshAutoPing = true,
                    AllowCliffLipFallback = true,
                    RequireCliffDropOffForLip = false,
                    AllowUnderFeetFallback = true,
                    AllowFrontWallFallback = true,
                    AllowClimbingWallFallback = false,
                    MinNormalY = -0.25f,
                    MaxNormalYForFallback = 1.0f,
                    MaxSlopeAngleFromUp = 0f,
                    IsCoopHandLimited = isCoopHandLimited,
                    ToolLabelZh = "信号弹",
                    ToolLabelEn = "Flare",
                    ExtraHintZh = string.Empty,
                    ExtraHintEn = string.Empty
                };

                if (!TryResolveToolDeployPoint(local, pingPoint, pingNormal, flareOpt, out Vector3 flarePos, out Vector3 flareNormal, out string deployErr))
                {
                    message = deployErr;
                    return false;
                }
                if (TryDeployNetworkedFlare(_prefabRef, _itemData, flarePos + flareNormal * 0.3f, out string flareMsg))
                {
                    actionMoveSpot = flarePos + Vector3.up * 0.6f;
                    ClearSlot();
                    message = flareMsg;
                    return true;
                }
                message = flareMsg;
                return false;
            }

            // 7. 可建造装置（Constructable：便携炉 / 检查点旗帜 / 大炮 / 童子军雕像等）：严格校验实体地形与原版坡度上限！
            if (cat == "constructable")
            {
                ScoutEffigy effigyCheck = _prefabRef.GetComponentInChildren<ScoutEffigy>(true);
                if (effigyCheck != null && !HasAnyRevivableTeammate())
                {
                    message = Loc.T(
                        "当前没有阵亡或彻底昏迷的队友需要复活，未消耗童子军雕像。",
                        "No dead or fully passed-out teammate to revive; Scout Effigy was not consumed.");
                    return false;
                }

                Constructable conPrefab = _prefabRef.GetComponentInChildren<Constructable>(true);
                float vanillaMaxSlope = effigyCheck != null
                    ? 60f
                    : (conPrefab != null && conPrefab.maxConstructVerticalAngle > 0.1f ? conPrefab.maxConstructVerticalAngle : 0f);
                bool isCoopHandLimited = rules.HandPlacedToolMaxRange > 0f && rules.HandPlacedToolMaxRange < 500f;
                string buildLabelZh = _cachedInfo != null && !string.IsNullOrWhiteSpace(_cachedInfo.Name) ? _cachedInfo.Name : "便携装置";
                string buildLabelEn = _cachedInfo != null && !string.IsNullOrWhiteSpace(_cachedInfo.Name) ? _cachedInfo.Name : "Constructables";

                var conOpt = new DeploySurfaceOptions
                {
                    MaxRange = isCoopHandLimited ? rules.HandPlacedToolMaxRange : 22f,
                    CrosshairSearchRange = isCoopHandLimited ? rules.HandPlacedToolMaxRange : 16f,
                    MaxPingRange = isCoopHandLimited ? rules.HandPlacedToolMaxRange : 22f,
                    MaxPingAgeSec = 30f,
                    PreferWall = false,
                    RequireExplicitPing = requireExplicitPing,
                    AllowFreshAutoPing = true,
                    AllowCliffLipFallback = true,
                    RequireCliffDropOffForLip = false,
                    AllowUnderFeetFallback = true,
                    AllowFrontWallFallback = vanillaMaxSlope <= 0.1f || vanillaMaxSlope >= 75f,
                    AllowClimbingWallFallback = false,
                    MinNormalY = effigyCheck != null ? 0.40f : -0.25f,
                    MaxNormalYForFallback = 1.0f,
                    MaxSlopeAngleFromUp = vanillaMaxSlope,
                    IsCoopHandLimited = isCoopHandLimited,
                    ToolLabelZh = buildLabelZh,
                    ToolLabelEn = buildLabelEn,
                    ExtraHintZh = string.Empty,
                    ExtraHintEn = string.Empty
                };

                if (!TryResolveToolDeployPoint(local, pingPoint, pingNormal, conOpt, out Vector3 buildPos, out Vector3 buildNormal, out string deployErr))
                {
                    message = deployErr;
                    return false;
                }
                if (TryDeployNetworkedConstructable(_prefabRef, local, targetSpecifier, buildPos, buildNormal, out string buildMsg))
                {
                    actionMoveSpot = buildPos + buildNormal * 0.6f + Vector3.up * 0.45f;
                    ClearSlot();
                    message = buildMsg;
                    return true;
                }
                message = buildMsg;
                return false;
            }

            // 7b. 救援抓钩（RescueHook）：100% 遵循原版 RescueHook（准星/标点命中真实岩壁或队友，交由原版 RPCA_RescueWall / RPCA_RescueCharacter 牵引与自动松手）
            if (cat == "rescue_hook")
            {
                if (TryUseRescueHookNative(_prefabRef, _itemData, local, targetSpecifier, pingPoint, requireExplicitPing, out string hookMsg))
                {
                    message = hookMsg;
                    return true;
                }
                message = hookMsg;
                return false;
            }

            // 7c. 友情/魔法/常规号角（Bugle / MagicBugle）：统一走原版 StartUsePrimary / ContinueUsePrimary（全员原生号角声、音符粒子、燃料与群体增益）
            if (cat == "bugle")
            {
                return TryTriggerNativeBagItem(local, targetSpecifier, pingPoint, pingNormal, confirmed: true, out actionMoveSpot, out message);
            }

            // 7d. 侦察长号角（Action_CallScoutmaster）：严格禁止自动触发，确认后走原版 StartUsePrimary / ContinueUsePrimary 原生吹响与召唤
            if (cat == "scoutmaster_bugle")
            {
                if (!confirmed)
                {
                    message = Loc.T(
                        "【高危警告】吹响侦察长号角会立刻召来敌对侦察长追击玩家！绝不自动触发，若你确认要吹，请二次确认（或传 confirm=true）。",
                        "[Warning] Blowing the Scoutmaster Bugle immediately summons the hostile Scoutmaster! Never auto-used; please confirm explicitly (confirm=true).");
                    return false;
                }
                return TryTriggerNativeBagItem(local, targetSpecifier, pingPoint, pingNormal, confirmed: true, out actionMoveSpot, out message);
            }

            // 7e. 吹箭（Action_RaycastDart）：飞出瞄准指定队友或标记方向发射真实原版联机吹箭（并走原版 Action_ReduceUses / Consume）
            if (cat == "blowdart")
            {
                if (TryUseBlowdart(_prefabRef, _itemData, local, targetSpecifier, pingPoint, out Vector3? fireSpot, out string dartMsg))
                {
                    actionMoveSpot = fireSpot;
                    message = dartMsg;
                    return true;
                }
                message = dartMsg;
                return false;
            }

            // 7f. 阳伞 / 降落伞（Parasol / ParachuteItem）：手动常驻开伞（按 C 贴贴共享滑翔与防晒）或高空急坠自动撑伞
            if (cat == "glider")
            {
                return TryUseGlider(_prefabRef, local, out message);
            }

            // 7f-2. 被动持有共享类（古老雕像 BingBongShieldWhileHolding / 护符 AmuletBase）：
            //       护符可切换 PowerEnabled 启停；按 C 与伴侣贴贴即可共享原版能力并同步承担原版 CarryWeight 负重
            if (cat == "hug_share")
            {
                return TryUseHugShareItem(_prefabRef, local, out message);
            }

            // 7g. 气球 / 气球束（Balloon / Action_Balloon）：统一走原版原生触发（本机 StartUsePrimary / 队友 GetFedItemRPC 由目标端权威生成 TiedBalloon）
            if (cat == "balloon")
            {
                return TryTriggerNativeBagItem(local, targetSpecifier, pingPoint, pingNormal, confirmed: true, out actionMoveSpot, out message);
            }

            // 7h. 高危投掷/整蛊道具（炸药 / 蜂巢 / 曼德拉草）：飞向远离玩家的标记点投出/引爆
            if (cat == "hazard_throw")
            {
                if (TryUseHazardThrow(_prefabRef, _itemData, local, pingPoint, pingNormal, confirmed, requireExplicitPing, out Vector3? throwSpot, out string hazMsg))
                {
                    actionMoveSpot = throwSpot;
                    ClearSlot();
                    message = hazMsg;
                    return true;
                }
                message = hazMsg;
                return false;
            }

            // 7h-2. 常规投掷 / 整蛊陷阱道具（架子菇 / 香蕉皮 / 滑溜水母 / 仙人球 / 雪球 / 毒蝎 / 篮球 / 飞盘 / 整颗椰子 / 物理杂物）：
            //       按目标或标记点执行真实联机抛物线投掷或脚前放陷阱，架子菇与地面陷阱严格校验实体落点防空放！
            if (cat == "throwable")
            {
                if (TryUseThrowableItem(_prefabRef, _itemData, local, targetSpecifier, pingPoint, pingNormal, requireExplicitPing, out Vector3? throwSpot, out string throwMsg))
                {
                    actionMoveSpot = throwSpot;
                    ClearSlot();
                    message = throwMsg;
                    return true;
                }
                message = throwMsg;
                return false;
            }

            // 7i. 高代价传送类道具（传送队友、传送群落、投掷传送球等）：严格二次确认后全走原版原生触发/真实抛掷！
            if (cat == "high_cost_confirm")
            {
                if (TryUseHighCostConfirmed(_prefabRef, _itemData, local, pingPoint, pingNormal, confirmed, out Vector3? warpMoveSpot, out string hcMsg))
                {
                    actionMoveSpot = warpMoveSpot;
                    message = hcMsg;
                    return true;
                }
                message = hcMsg;
                return false;
            }

            // 8. 全部消耗品 / 医疗 / 增益 / 通用原生可触发道具（含 BingBong / 火箭背包 / Antizooka / 超级跳护符 / 宝石及未来任意 ItemAction 道具）：
            //    统一走《PEAK》原生 Item.StartUsePrimary -> ContinueUsePrimary -> FinishCastPrimary 或 GetFedItemRPC 权威管线！
            if (cat == "consumable" || cat == "native_action")
            {
                return TryTriggerNativeBagItem(local, targetSpecifier, pingPoint, pingNormal, confirmed, out actionMoveSpot, out message);
            }

            // 9. 献祭类 / 纯玩家界面视角类 / 口袋常驻被动护符：
            //    严格不假使用、不私自销毁，原样丢在玩家面前并明确告知需要玩家亲自操作！
            return TryDropForPlayerToUse(local, _prefabRef, _itemData, _cachedInfo, out actionMoveSpot, out message);
        }

        /// <summary>
        /// 将伴侣背包中的当前物品原样放回地面（绝不触发部署、食用、吹响或引爆），
        /// 用于明确区分“把绳索/道具放下来还给我”与“部署/使用道具”。
        /// </summary>
        public bool TryDropStoredItem(
            Character local,
            string targetSpecifier,
            out Vector3? actionMoveSpot,
            out string message)
        {
            actionMoveSpot = null;
            message = string.Empty;

            if (!_hasItem || _prefabRef == null)
            {
                message = Loc.F("{0}的背包当前是空的，没有可以放下的物品。", "{0}'s bag is empty — nothing to drop.", Loc.Name);
                return false;
            }
            if (_isFeedingInProgress)
            {
                message = Loc.F("{0}正在喂食中，请稍等片刻再操作。", "{0} is busy feeding right now; please wait.", Loc.Name);
                return false;
            }

            Character recipient = ItemInspector.ResolveTargetCharacter(targetSpecifier, out _);
            if (recipient == null) recipient = local;

            if (recipient != null && !recipient.IsLocal && local != null)
            {
                float dist = Vector3.Distance(local.Center, recipient.Center);
                if (dist > 14f)
                {
                    message = Loc.F(
                        "队友「{0}」距离过远（{1:0.0}m > 14m），请走近后再让{2}把物品放给对方。",
                        "Teammate '{0}' is too far ({1:0.0}m > 14m) for {2} to drop the item there.",
                        recipient.characterName, dist, Loc.Name);
                    return false;
                }
            }

            string itemName = _cachedInfo != null ? _cachedInfo.Name : GetSafeItemName(_prefabRef);
            WriteLanternLitFlag(_itemData, _prefabRef, _lightOn);

            Vector3 fwd = recipient != null && recipient.data != null && recipient.data.lookDirection_Flat.sqrMagnitude > 0.001f
                ? recipient.data.lookDirection_Flat.normalized
                : (recipient != null ? recipient.transform.forward : Vector3.forward);
            Vector3 dropPos = recipient != null
                ? recipient.Head + fwd * 0.85f + Vector3.up * 0.12f
                : transform.position + Vector3.up * 0.2f;

            if (!TrySpawnWorldItem(_prefabRef, _itemData, dropPos, out string err))
            {
                message = Loc.F("将「{0}」放回地面失败：{1}", "Failed to drop '{0}': {1}", itemName, err);
                return false;
            }

            ClearSlotSilent();
            var dropCtrl = GetComponent<CompanionController>();

            if (recipient == null || recipient.IsLocal)
            {
                // 本地玩家就在身旁，直接原地轻跳提示，不再飞去额前发呆
                actionMoveSpot = null;
                dropCtrl?.TriggerEmote("hop", 0.55f, 0.55f);
                message = Loc.F(
                    "已将背包里的「{0}」原样放在你面前（未部署/未使用）。",
                    "Dropped '{0}' right in front of you (not deployed/used).",
                    itemName);
            }
            else
            {
                if (Vector3.Distance(transform.position, dropPos) > 1.8f)
                {
                    actionMoveSpot = dropPos + Vector3.up * 0.35f;
                }
                else
                {
                    actionMoveSpot = null;
                    dropCtrl?.TriggerEmote("hop", 0.55f, 0.55f);
                }
                message = Loc.F(
                    "已将背包里的「{0}」原样放在队友「{1}」面前（未部署/未使用）。",
                    "Dropped '{0}' right in front of teammate '{1}' (not deployed/used).",
                    itemName, recipient.characterName);
            }
            _log?.LogInfo($"[Bag:Drop] {message}");
            NotifyBagChanged("drop", $"你已将背包里的「{itemName}」放回地面，你的背包现已清空。");
            return true;
        }

        /// <summary>
        /// 伴侣牺牲化光融入玩家时，立刻关闭轮盘与一切临时能力共享（贴贴增益/负重、阳伞、降落伞）。
        /// </summary>
        public void ClearTransientAbilitiesOnMerge(Character local)
        {
            CloseBagMenu();
            ClearHugAbilityShare(local);
            StopParasolGlide(local);
            CleanupActiveBingBongDisplay();
            _autoParachuteDeployed = false;
        }

        /// <summary>
        /// 伴侣选择牺牲并化光消失时，按正常物理与联机权威规则将伴侣背包内的物品原样掉落到玩家身旁，
        /// 并立刻清空伴侣背包与会话快照（避免物品随隐藏实体白白带到下处篝火重聚或 F6 刷物）。
        /// </summary>
        public bool DropStoredItemOnSacrifice(Character local, Vector3? preferredDropPos, out string droppedItemName)
        {
            droppedItemName = string.Empty;
            ClearTransientAbilitiesOnMerge(local);

            if (!_hasItem || _prefabRef == null)
                return false;

            string itemName = _cachedInfo != null ? _cachedInfo.Name : GetSafeItemName(_prefabRef, _itemData);
            WriteLanternLitFlag(_itemData, _prefabRef, _lightOn);

            Vector3 dropPos;
            if (preferredDropPos.HasValue)
            {
                dropPos = preferredDropPos.Value;
            }
            else if (local != null)
            {
                Vector3 fwd = local.data != null && local.data.lookDirection_Flat.sqrMagnitude > 0.001f
                    ? local.data.lookDirection_Flat.normalized
                    : local.transform.forward;
                dropPos = local.Center + fwd * 0.65f + Vector3.up * 0.35f;
            }
            else
            {
                dropPos = transform.position + Vector3.up * 0.25f;
            }

            // 地形防穿模修正：若牺牲聚光点正好插进峭壁内，则顺法线退回至玩家与岩壁之间的安全空位；
            // 若紧贴地面则略微抬离地面 0.25m，保证掉落物可见且可拾取。
            try
            {
                int terrainMask = HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap);
                if (local != null && preferredDropPos.HasValue)
                {
                    Vector3 origin = local.Center + Vector3.up * 0.35f;
                    if (Vector3.Distance(origin, dropPos) > 0.15f &&
                        Physics.Linecast(origin, dropPos, out RaycastHit wallHit, terrainMask, QueryTriggerInteraction.Ignore))
                    {
                        dropPos = wallHit.point + wallHit.normal * 0.28f;
                    }
                }
                if (Physics.Raycast(dropPos + Vector3.up * 0.15f, Vector3.down, out RaycastHit floorHit, 1.2f, terrainMask, QueryTriggerInteraction.Ignore))
                {
                    dropPos.y = Mathf.Max(dropPos.y, floorHit.point.y + 0.25f);
                }
            }
            catch { }

            if (!TrySpawnWorldItem(_prefabRef, _itemData, dropPos, out string err))
            {
                _log?.LogWarning($"[Bag:SacrificeDrop] 伴侣牺牲掉落「{itemName}」失败: {err}");
                return false;
            }

            droppedItemName = itemName;
            ClearSlotSilent(persist: true);
            _log?.LogInfo($"[Bag:SacrificeDrop] 伴侣牺牲化光时已将背包里的「{itemName}」掉落到地面（{dropPos}），伴侣背包已清空。");
            NotifyBagChanged("sacrifice_drop", $"你牺牲化光时，原本背负的「{itemName}」已掉落到玩家身旁，你的背包现已清空。");
            return true;
        }

        private bool TryDropForPlayerToUse(
            Character local,
            Item prefab,
            ItemInstanceData data,
            ItemInfoDto info,
            out Vector3? actionMoveSpot,
            out string message)
        {
            actionMoveSpot = null;
            string itemName = info != null ? info.Name : (prefab != null ? GetSafeItemName(prefab) : Loc.T("物品", "item"));

            Vector3 fwd = local != null && local.data != null && local.data.lookDirection_Flat.sqrMagnitude > 0.001f
                ? local.data.lookDirection_Flat.normalized
                : Vector3.forward;
            Vector3 dropPos = local != null
                ? local.Head + fwd * 0.85f + Vector3.up * 0.12f
                : transform.position + Vector3.up * 0.2f;

            if (!TrySpawnWorldItem(prefab, data, dropPos, out string err))
            {
                message = Loc.F("「{0}」需要玩家亲自使用，但丢回地面失败：{1}", "'{0}' must be used by the player, but dropping it failed: {1}", itemName, err);
                return false;
            }

            ClearSlotSilent();
            NotifyBagChanged("drop", $"你已将需要玩家亲自使用的「{itemName}」放到玩家面前，你的背包现已清空。");
            // 伴侣就在本地玩家身旁，直接原地轻跳示意，不再触发半空前飞悬停
            actionMoveSpot = null;
            GetComponent<CompanionController>()?.TriggerEmote("hop", 0.55f, 0.55f);
            _log?.LogInfo($"[Bag:DropPlayerOnly] 已将需玩家亲自使用的「{itemName}」放回玩家面前 @ {dropPos}。");

            bool isSacrifice = prefab != null && (
                prefab.GetComponentInChildren<Peak.Action_SacrificeFriend>(true) != null ||
                prefab.GetComponentInChildren<Peak.RitualDaggerFeedBehavior>(true) != null ||
                prefab.GetComponentInChildren<Action_Die>(true) != null ||
                prefab.GetComponentInChildren<CursedSkullVFX>(true) != null ||
                prefab.GetComponentInChildren<Action_BecomeSkeleton>(true) != null ||
                prefab.GetComponentInChildren<Action_BookOfBonesAnim>(true) != null ||
                prefab.GetComponentInChildren<Peak.Action_WarpToShadowRealm>(true) != null);
            bool isBreakable = prefab != null && prefab.GetComponentInChildren<Breakable>(true) != null;

            if (isSacrifice)
            {
                message = Loc.F(
                    "「{0}」属于献祭/仪式类特殊道具，{1}无法也不能替你使用，已经原样丢在你面前，由你自己决定吧！",
                    "'{0}' is a sacrificial/ritual item that {1} cannot use for you — dropped it right in front of you!",
                    itemName, Loc.Name);
            }
            else if (isBreakable)
            {
                message = Loc.F(
                    "「{0}」得先由你亲自摔开/敲开才能吃，{1}直接用不了，已经丢在你面前啦！",
                    "'{0}' must be cracked open first and cannot be used directly by {1} — dropped it in front of you!",
                    itemName, Loc.Name);
            }
            else
            {
                message = Loc.F(
                    "「{0}」需要你亲自操作，{1}用不了这东西，已经帮你丢在面前啦！",
                    "'{0}' needs to be operated directly by you — {1} can't use it and dropped it right in front of you!",
                    itemName, Loc.Name);
            }

            return true;
        }

        /// <summary>
        /// 离线模式智能自动辅助引擎（所有子项均由 CompanionConfig 独立配置，不写死）：
        /// 1) 自动开关提灯（暗处/迷雾/寒冷自动点亮，持续日光自动熄灭省燃料）；
        /// 2) 自动拔除身上黏附物（站稳安全地面时自动拔仙人球/荆棘/蜱虫）；
        /// 3) 攀爬空体力自动补给（攀爬悬空且总体力 <= 15% 时用体力药/号角）；
        /// 4) 零浪费智能医疗（单项药按匹配状态比例触发；医疗箱/万灵药仅危急或晕倒时触发）；
        /// 5) 零浪费智能喂食（纯有益且未烤糊食物，仅在饥饿条足够完整覆盖回复量或重度饥饿/晕倒时触发）。
        /// </summary>
        public void TickOfflineAutoAid(Character local, bool isBridgeConnected, bool enableAutoAid, bool enableBubbles)
        {
            if (isBridgeConnected || !enableAutoAid || _masterDisabled || _config == null) return;
            if (local == null || local.data == null || local.data.dead || local.inAirport) return;

            CharacterAfflictions aff = local.refs != null ? local.refs.afflictions : null;
            CompanionBalanceRules rules = CurrentBalanceRules;

            // 1) 离线智能自动开关提灯（暗处/迷雾/寒冷自动点亮，回到明亮日光片刻后自动熄灭省燃料）
            if (_config.OfflineAutoLantern.Value)
            {
                TickOfflineAutoLantern(local, aff, enableBubbles);
            }

            if (!rules.AllowOfflineAutoAid) return;

            // 2) 离线站稳自动拔除身上仙人球 / 荆棘 / 蜱虫等黏附物
            if (_config.OfflineAutoPluck.Value)
            {
                TickOfflineAutoPluck(local, enableBubbles);
            }

            // 3) 背包物品零浪费智能自动使用（攀爬体力 / 医疗 / 食物）
            if (!_hasItem || _prefabRef == null || _cachedInfo == null) return;
            if (_isFeedingInProgress || _isRescueHookActive) return;
            if (Time.unscaledTime - _lastAutoAidTime < 10.0f) return;

            string cat = _cachedInfo.Category;
            string itemName = _cachedInfo.Name;
            bool passedOut = local.data.passedOut || local.data.fullyPassedOut;

            // 3A) 友好号角（如友情号角 / 魔法号角）在攀爬悬空体力见底时自动吹响补体力
            if (cat == "bugle")
            {
                if (_config.OfflineAutoStamina.Value &&
                    !local.infiniteStam &&
                    local.data.isClimbingAnything &&
                    !local.data.isGrounded &&
                    local.data.TotalStamina <= 0.15f &&
                    HasStaminaOrMoraleBenefit(_prefabRef))
                {
                    if (TryUseStoredItem(local, "player", null, null, out _, out string bugleMsg))
                    {
                        _lastAutoAidTime = Time.unscaledTime;
                        _log?.LogInfo($"[OfflineAutoStamina] {bugleMsg}");
                        if (enableBubbles)
                        {
                            OnCompanionFeedback?.Invoke(
                                Loc.F("撑住！吹响「{0}」给你提神！", "Hold on! Blowing '{0}' for stamina!", itemName),
                                "excited");
                        }
                    }
                }
                return;
            }

            if (cat != "consumable") return;

            // 严格拒绝烤焦/焦炭食物（CookedAmount >= 3；原版 2=全熟 Well-Done 可安全食用）与任何含毒/随机蘑菇/献祭/负面副作用的物品
            if (_cachedInfo.CookedAmount >= 3) return;

            ItemAction[] actions;
            try { actions = _prefabRef.GetComponentsInChildren<ItemAction>(true); }
            catch { return; }
            if (actions == null || actions.Length == 0) return;

            bool hasHarmful = false;
            bool hasClearAll = false;
            bool hasHealingGem = false;
            bool hasStaminaBoost = false;
            bool hasThornsRemove = false;
            bool hasNumb = false;
            float hungerRestore = 0f;
            var clearableStatuses = new System.Collections.Generic.HashSet<CharacterAfflictions.STATUSTYPE>();
            var singleHealEffects = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<CharacterAfflictions.STATUSTYPE, float>>(4);

            for (int i = 0; i < actions.Length; i++)
            {
                ItemAction act = actions[i];
                if (act == null) continue;

                if (act is Action_InflictPoison || act is Action_RandomMushroomEffect || act is Action_Die || act is Action_BecomeSkeleton)
                {
                    hasHarmful = true;
                    break;
                }
                if (act is Action_RestoreHunger rh)
                {
                    if (rh.restorationAmount > 0.001f) hungerRestore += rh.restorationAmount;
                    else if (rh.restorationAmount < -0.001f) hasHarmful = true;
                }
                else if (act is Action_ModifyStatus ms)
                {
                    if (ms.ifSkeleton) continue;
                    if (ms.changeAmount > 0.001f)
                    {
                        hasHarmful = true;
                        break;
                    }
                    else if (ms.changeAmount < -0.001f)
                    {
                        float heal = Mathf.Abs(ms.changeAmount);
                        if (ms.statusType == CharacterAfflictions.STATUSTYPE.Hunger)
                            hungerRestore += heal;
                        else
                            singleHealEffects.Add(new System.Collections.Generic.KeyValuePair<CharacterAfflictions.STATUSTYPE, float>(ms.statusType, heal));
                    }
                }
                else if (act is Action_ClearAllStatus clearAll)
                {
                    hasClearAll = true;
                    ItemInspector.GetClearAllStatusScope(clearAll, out var cleared, out _);
                    for (int c = 0; c < cleared.Count; c++) clearableStatuses.Add(cleared[c]);
                }
                else if (act is Peak.Action_HealingGem gem)
                {
                    hasHealingGem = true;
                    var gemList = ItemInspector.GetHealAllAfflictionStatuses(gem.healingAffliction);
                    for (int g = 0; g < gemList.Count; g++) clearableStatuses.Add(gemList[g]);
                }
                else if (act is Action_ApplyAffliction applyAff)
                {
                    var affList = new System.Collections.Generic.List<Affliction>(3);
                    if (applyAff.affliction != null) affList.Add(applyAff.affliction);
                    if (applyAff.extraAfflictions != null)
                    {
                        for (int k = 0; k < applyAff.extraAfflictions.Length; k++)
                            if (applyAff.extraAfflictions[k] != null) affList.Add(applyAff.extraAfflictions[k]);
                    }
                    for (int k = 0; k < affList.Count; k++)
                    {
                        Affliction a = affList[k];
                        if (a is Affliction_Chaos || a is Affliction_PoisonOverTime)
                        {
                            hasHarmful = true;
                            break;
                        }
                        if (a is Affliction_AdjustStatus adj)
                        {
                            if (adj.statusAmount > 0.001f) { hasHarmful = true; break; }
                            if (adj.statusAmount < -0.001f)
                            {
                                float heal = Mathf.Abs(adj.statusAmount);
                                if (adj.statusType == CharacterAfflictions.STATUSTYPE.Hunger) hungerRestore += heal;
                                else singleHealEffects.Add(new System.Collections.Generic.KeyValuePair<CharacterAfflictions.STATUSTYPE, float>(adj.statusType, heal));
                            }
                        }
                        else if (a is Affliction_AdjustColdOverTime coldOt)
                        {
                            if (coldOt.statusPerSecond < -0.001f)
                                singleHealEffects.Add(new System.Collections.Generic.KeyValuePair<CharacterAfflictions.STATUSTYPE, float>(
                                    CharacterAfflictions.STATUSTYPE.Cold,
                                    Mathf.Abs(coldOt.statusPerSecond) * Mathf.Max(1f, coldOt.totalTime)));
                            else if (coldOt.statusPerSecond > 0.001f) { hasHarmful = true; break; }
                        }
                        else if (a is Affliction_AdjustDrowsyOverTime drOt)
                        {
                            if (drOt.statusPerSecond < -0.001f)
                                singleHealEffects.Add(new System.Collections.Generic.KeyValuePair<CharacterAfflictions.STATUSTYPE, float>(
                                    CharacterAfflictions.STATUSTYPE.Drowsy,
                                    Mathf.Abs(drOt.statusPerSecond) * Mathf.Max(1f, drOt.totalTime)));
                            else if (drOt.statusPerSecond > 0.001f) { hasHarmful = true; break; }
                        }
                        else if (a is Affliction_ClearAllStatus clrAff)
                        {
                            hasClearAll = true;
                            clearableStatuses.Add(CharacterAfflictions.STATUSTYPE.Injury);
                            clearableStatuses.Add(CharacterAfflictions.STATUSTYPE.Hunger);
                            clearableStatuses.Add(CharacterAfflictions.STATUSTYPE.Cold);
                            clearableStatuses.Add(CharacterAfflictions.STATUSTYPE.Poison);
                            clearableStatuses.Add(CharacterAfflictions.STATUSTYPE.Hot);
                            clearableStatuses.Add(CharacterAfflictions.STATUSTYPE.Drowsy);
                            clearableStatuses.Add(CharacterAfflictions.STATUSTYPE.Spores);
                            if (!clrAff.excludeCurse) clearableStatuses.Add(CharacterAfflictions.STATUSTYPE.Curse);
                        }
                        else if (a is Affliction_HealAll ha)
                        {
                            hasClearAll = true;
                            var list = ItemInspector.GetHealAllAfflictionStatuses(ha);
                            for (int g = 0; g < list.Count; g++) clearableStatuses.Add(list[g]);
                        }
                        else if (a is Affliction_AddBonusStamina bs && bs.staminaAmount > 0.01f)
                        {
                            hasStaminaBoost = true;
                        }
                    }
                    if (hasHarmful) break;
                }
                else if (act is Action_GiveExtraStamina extra && extra.amount > 0.01f)
                {
                    hasStaminaBoost = true;
                }
                else if (act is Action_ApplyInfiniteStamina || act is Action_MoraleBoost)
                {
                    hasStaminaBoost = true;
                }
                else if (act is Action_AddOrRemoveThorns thorns)
                {
                    if (thorns.thornCount < 0) hasThornsRemove = true;
                    else if (thorns.thornCount > 0) hasHarmful = true;
                }
                else if (act is Action_Numb)
                {
                    hasNumb = true;
                }
            }

            if (hasHarmful) return;

            // 3B) 攀爬悬空空体力自动吃体力药 / 能量饮（仅在攀爬离地、非无限体力且总体力 <= 15% 时触发）
            if (_config.OfflineAutoStamina.Value &&
                !local.infiniteStam &&
                hasStaminaBoost &&
                !hasClearAll &&
                !hasHealingGem &&
                local.data.isClimbingAnything &&
                !local.data.isGrounded &&
                local.data.TotalStamina <= 0.15f)
            {
                TriggerOfflineConsumable(
                    local,
                    "OfflineAutoStamina",
                    enableBubbles,
                    Loc.F("抓紧岩壁！快用「{0}」补体力！", "Hold tight! Using '{0}' for stamina!", itemName),
                    "excited");
                return;
            }

            // 3C) 智能零浪费自动医疗（严格仅对道具真实能消除的状态触发，绝不拿不能解寒的医疗道具浪费在冻伤晕倒上）
            if (_config.OfflineAutoMedical.Value && aff != null)
            {
                bool shouldTriggerMedical = false;
                bool isEmergencyFullClear = hasClearAll || hasHealingGem;

                if (isEmergencyFullClear)
                {
                    int activeBad = 0;
                    float maxCurable = 0f;
                    float curableSum = 0f;
                    foreach (CharacterAfflictions.STATUSTYPE st in clearableStatuses)
                    {
                        float v = SafeStatus(aff, st);
                        curableSum += v;
                        if (v >= 0.15f) activeBad++;
                        if (v > maxCurable) maxCurable = v;
                    }

                    // 必须至少存在一项本道具真实能消除的显著负面状态（>= 15%），绝不对无法消除的状态盲目触发！
                    shouldTriggerMedical =
                        maxCurable >= 0.15f &&
                        (passedOut ||
                         curableSum >= 0.65f ||
                         maxCurable >= 0.62f ||
                         (activeBad >= 2 && maxCurable >= 0.45f));
                }
                else
                {
                    for (int i = 0; i < singleHealEffects.Count; i++)
                    {
                        CharacterAfflictions.STATUSTYPE st = singleHealEffects[i].Key;
                        float healAmt = singleHealEffects[i].Value;
                        float cur = SafeStatus(aff, st);
                        float zeroWasteThreshold = Mathf.Clamp(Mathf.Min(healAmt * 0.85f, 0.45f), 0.15f, 0.55f);
                        if (cur >= zeroWasteThreshold || (passedOut && cur >= 0.15f))
                        {
                            shouldTriggerMedical = true;
                            break;
                        }
                    }

                    if (!shouldTriggerMedical && hasThornsRemove)
                    {
                        if (SafeStatus(aff, CharacterAfflictions.STATUSTYPE.Thorns) >= 0.15f)
                            shouldTriggerMedical = true;
                    }

                    if (!shouldTriggerMedical && hasNumb)
                    {
                        float injury = SafeStatus(aff, CharacterAfflictions.STATUSTYPE.Injury);
                        if (passedOut || injury >= 0.55f || aff.statusSum >= 0.72f)
                            shouldTriggerMedical = true;
                    }
                }

                if (shouldTriggerMedical)
                {
                    string medBubble = isEmergencyFullClear
                        ? Loc.F("情况危急！赶紧用「{0}」急救！", "Emergency! Using '{0}' now!", itemName)
                        : Loc.F("撑住！我帮你用了「{0}」！", "Hang in there! Using '{0}' on you!", itemName);
                    TriggerOfflineConsumable(local, "OfflineAutoMedical", enableBubbles, medBubble, "worried");
                    return;
                }
            }

            // 3D) 零浪费智能自动喂食（仅纯有益非医疗箱食物，饥饿值刚好能完全覆盖食物回复量，或重度饥饿/晕倒保底）
            if (_config.OfflineAutoFood.Value &&
                aff != null &&
                hungerRestore > 0.01f &&
                !hasClearAll &&
                !hasHealingGem)
            {
                float hunger = SafeStatus(aff, CharacterAfflictions.STATUSTYPE.Hunger);
                bool fullCoverage = hunger >= hungerRestore - 0.005f;
                bool starvationFallback = hunger >= 0.72f || (passedOut && hunger >= 0.35f);
                if (fullCoverage || starvationFallback)
                {
                    TriggerOfflineConsumable(
                        local,
                        "OfflineAutoFood",
                        enableBubbles,
                        Loc.F("肚子饿啦，刚好吃完这份「{0}」不浪费！", "Hungry! Feeding you '{0}' with zero waste!", itemName),
                        "happy");
                }
            }
        }

        private void TriggerOfflineConsumable(Character local, string logTag, bool enableBubbles, string bubbleText, string expression)
        {
            if (TryUseStoredItem(local, "player", null, null, out _, out string msg))
            {
                _lastAutoAidTime = Time.unscaledTime;
                _log?.LogInfo($"[{logTag}] {msg}");
                if (enableBubbles && !string.IsNullOrEmpty(bubbleText))
                {
                    OnCompanionFeedback?.Invoke(bubbleText, expression);
                }
            }
        }

        private static bool HasStaminaOrMoraleBenefit(Item prefab)
        {
            if (prefab == null) return false;
            try
            {
                return prefab.GetComponentInChildren<Action_GiveExtraStamina>(true) != null ||
                       prefab.GetComponentInChildren<Action_ApplyInfiniteStamina>(true) != null ||
                       prefab.GetComponentInChildren<Action_MoraleBoost>(true) != null;
            }
            catch
            {
                return false;
            }
        }

        private void TickOfflineAutoPluck(Character local, bool enableBubbles)
        {
            float now = Time.unscaledTime;
            if (now < _nextAutoPluckCheckAt || now < _nextAutoPluckAt) return;
            _nextAutoPluckCheckAt = now + 0.75f;

            BodyAttachmentSummary att = BodyAttachmentHelper.Inspect(local);
            if (att.TotalCount <= 0)
            {
                _autoPluckSafeSince = 0f;
                return;
            }

            bool safeGrounded = local.data.isGrounded && !local.data.isClimbingAnything && !local.data.passedOut;
            if (!safeGrounded)
            {
                _autoPluckSafeSince = 0f;
                return;
            }

            if (_autoPluckSafeSince <= 0f)
            {
                _autoPluckSafeSince = now;
                return;
            }

            if (now - _autoPluckSafeSince < 1.8f) return;

            _autoPluckSafeSince = 0f;
            _nextAutoPluckAt = now + 6.0f;
            var ctrl = GetComponent<CompanionController>();
            if (BodyAttachmentHelper.TryRemoveAll(local, "player", ctrl, CurrentBalanceRules, _log, out _, out string pluckMsg))
            {
                _log?.LogInfo($"[OfflineAutoPluck] {pluckMsg}");
                ctrl?.SfxSynth?.PlayBubblePop();
                if (enableBubbles)
                {
                    OnCompanionFeedback?.Invoke(
                        Loc.T("站稳啦，帮你把身上的刺都拔掉咯！", "All clear — plucked those off you!"),
                        "happy");
                }
            }
        }

        private void TickOfflineAutoLantern(Character local, CharacterAfflictions aff, bool enableBubbles)
        {
            if (!_hasItem || _prefabRef == null || _cachedInfo == null || _cachedInfo.Category != "light")
            {
                _lanternDarkSince = 0f;
                _lanternBrightSince = 0f;
                _autoLanternLitByUs = false;
                return;
            }
            if (!HasUsableLanternFuel()) return;

            float now = Time.unscaledTime;
            if (now < _nextLanternSampleAt) return;
            _nextLanternSampleAt = now + 0.65f;

            // 采样当前环境亮度（环境光 + 日光仰角/头顶遮挡判断）与迷雾/寒冷需求
            Color amb = RenderSettings.ambientLight;
            float ambLuma = amb.r * 0.299f + amb.g * 0.587f + amb.b * 0.114f;
            float sunContrib = 0f;
            Light sun = RenderSettings.sun;
            if (sun != null && sun.enabled && sun.gameObject.activeInHierarchy)
            {
                float sunElev = Vector3.Dot(-sun.transform.forward, Vector3.up);
                if (sunElev > 0.05f)
                {
                    bool underRoof = false;
                    try
                    {
                        int mask = HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap);
                        underRoof = Physics.Raycast(local.Head + Vector3.up * 0.25f, Vector3.up, 18f, mask, QueryTriggerInteraction.Ignore);
                    }
                    catch { }
                    if (!underRoof)
                    {
                        sunContrib = Mathf.Clamp01(sun.intensity * 0.42f * Mathf.Clamp01(sunElev * 2.5f));
                    }
                }
            }

            float effectiveLuma = ambLuma + sunContrib;
            bool heavyDarkFog = RenderSettings.fog &&
                                RenderSettings.fogDensity > 0.028f &&
                                (RenderSettings.fogColor.r * 0.299f + RenderSettings.fogColor.g * 0.587f + RenderSettings.fogColor.b * 0.114f) < 0.26f;
            float cold = aff != null ? SafeStatus(aff, CharacterAfflictions.STATUSTYPE.Cold) : 0f;
            bool needWarmth = cold >= 0.40f;
            bool isDarkOrGloom = effectiveLuma < 0.28f || heavyDarkFog;

            string itemName = _cachedInfo.Name;

            if (!_lightOn)
            {
                _lanternBrightSince = 0f;
                if (isDarkOrGloom || needWarmth)
                {
                    if (_lanternDarkSince <= 0f) _lanternDarkSince = now;
                    if (now - _lanternDarkSince >= 1.4f)
                    {
                        _lanternDarkSince = 0f;
                        _lightOn = true;
                        _autoLanternLitByUs = true;
                        if (_itemData == null) _itemData = new ItemInstanceData(Guid.NewGuid());
                        WriteLanternLitFlag(_itemData, _prefabRef, true);
                        RefreshAttachmentVisuals();
                        CompanionLightRig.PlayToggleSfx(_prefabRef, true, _visualAnchor != null ? _visualAnchor.position : transform.position);
                        SyncSessionPersistence();
                        _log?.LogInfo($"[OfflineAutoLantern] 已自动点亮「{itemName}」(luma={effectiveLuma:F2}, fog={heavyDarkFog}, cold={cold:F2})");
                        if (enableBubbles)
                        {
                            string line = needWarmth && !isDarkOrGloom
                                ? Loc.F("好冷呀，点亮「{0}」给你暖暖身！", "Getting chilly — lit '{0}' to keep you warm!", itemName)
                                : Loc.F("这里好暗，我把「{0}」点亮照路啦！", "It's dark here — lit '{0}' for you!", itemName);
                            OnCompanionFeedback?.Invoke(line, "happy");
                        }
                    }
                }
                else
                {
                    _lanternDarkSince = 0f;
                }
            }
            else if (_autoLanternLitByUs)
            {
                _lanternDarkSince = 0f;
                if (effectiveLuma > 0.48f && !heavyDarkFog && cold < 0.18f)
                {
                    if (_lanternBrightSince <= 0f) _lanternBrightSince = now;
                    if (now - _lanternBrightSince >= 6.0f)
                    {
                        _lanternBrightSince = 0f;
                        _lightOn = false;
                        _autoLanternLitByUs = false;
                        if (_itemData == null) _itemData = new ItemInstanceData(Guid.NewGuid());
                        WriteLanternLitFlag(_itemData, _prefabRef, false);
                        RefreshAttachmentVisuals();
                        CompanionLightRig.PlayToggleSfx(_prefabRef, false, _visualAnchor != null ? _visualAnchor.position : transform.position);
                        SyncSessionPersistence();
                        _log?.LogInfo($"[OfflineAutoLantern] 回到明亮区，已自动熄灭「{itemName}」省燃料 (luma={effectiveLuma:F2})");
                        if (enableBubbles)
                        {
                            OnCompanionFeedback?.Invoke(
                                Loc.F("外面挺亮的，先把「{0}」熄掉省燃料！", "Bright daylight now — turned off '{0}' to save fuel!", itemName),
                                "neutral");
                        }
                    }
                }
                else
                {
                    _lanternBrightSince = 0f;
                }
            }
        }

        public void OpenBagMenu(KeyCode holdKey = KeyCode.C)
        {
            if (IsBagMenuOpen) return;

            // 统一呼出克隆自《PEAK》原生 BackpackWheel 的圆环轮盘（已接入 MenuWindow.AllActiveWindows）
            if (_nativeWheel != null && _nativeWheel.TryOpen(holdKey))
            {
                _openMenuOwner = this;
            }
        }

        public void CloseBagMenu()
        {
            if (_nativeWheel != null && _nativeWheel.IsOpen)
            {
                _nativeWheel.Close();
            }
            if (_openMenuOwner == this) _openMenuOwner = null;
        }

        public void TickVisuals(Camera mainCam, bool suppressWorldBadge = false)
        {
            _worldBadgeSuppressed = suppressWorldBadge;
            if (_masterDisabled)
            {
                if (_badgeQuad != null && _badgeQuad.activeSelf) _badgeQuad.SetActive(false);
                if (_badgeBarRoot != null && _badgeBarRoot.activeSelf) _badgeBarRoot.SetActive(false);
                if (_lightRig != null && _lightRig.IsLit) _lightRig.SetState(false, _prefabRef);
                return;
            }

            _lightRig?.Tick(Time.deltaTime, mainCam, suppressVisualGlow: suppressWorldBadge);

            if (_badgeQuad != null)
            {
                bool shouldShowBadge = _hasItem && !suppressWorldBadge && _activeBingBongTempGo == null;
                if (_badgeQuad.activeSelf != shouldShowBadge)
                {
                    _badgeQuad.SetActive(shouldShowBadge);
                }
            }

            if (_badgeQuad != null && _badgeQuad.activeSelf)
            {
                if (mainCam != null)
                {
                    Vector3 toCam = _badgeQuad.transform.position - mainCam.transform.position;
                    if (toCam.sqrMagnitude > 0.0001f)
                    {
                        _badgeQuad.transform.rotation = Quaternion.LookRotation(toCam.normalized, Vector3.up);
                    }
                }
                UpdateBadgeDurabilityVisual(force: false);
            }
        }

        private static string GetSafeItemName(Item item, ItemInstanceData data = null)
        {
            if (item == null) return Loc.T("空手", "Empty");
            try
            {
                string localized = item.GetItemName(data ?? item.data);
                if (!string.IsNullOrWhiteSpace(localized))
                    return localized.Trim();
            }
            catch { }
            try
            {
                if (item.UIData != null && !string.IsNullOrWhiteSpace(item.UIData.itemName))
                    return item.UIData.itemName;
            }
            catch { }
            return item.name.Replace("(Clone)", "").Trim();
        }

        private void ClearSlotSilent(bool persist = true)
        {
            bool prev = _suppressBagChangedEvent;
            _suppressBagChangedEvent = true;
            try
            {
                ClearSlot(persist);
            }
            finally
            {
                _suppressBagChangedEvent = prev;
            }
        }

        private void CommitPartialUseChange()
        {
            if (!_hasItem || _prefabRef == null) return;
            _cachedInfo = ItemInspector.InspectItem(_prefabRef, _itemData);
            SyncSessionPersistence();
            ItemInfoDto info = CurrentItemInfo;
            string rem = info != null && info.UsesRemaining.HasValue
                ? $"剩余 {info.UsesRemaining.Value} 次"
                : (!string.IsNullOrEmpty(info?.DurabilityLabel) ? info.DurabilityLabel : "仍有余量");
            NotifyBagChanged("use_partial", $"你使用了一次背包里的「{info?.Name ?? "物品"}」（{rem}）。");
        }

        private void NotifyBagChanged(string changeKind, string summary)
        {
            if (_suppressBagChangedEvent) return;
            try
            {
                OnBagChanged?.Invoke(changeKind, summary, CurrentItemInfo);
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Bag] OnBagChanged 回调异常: {ex.Message}");
            }
        }

        private void ClearSlot(bool persist = true)
        {
            bool hadItem = _hasItem;
            bool wasAirportItem = _bagStoredInAirport;
            string prevName = _cachedInfo?.Name ?? "物品";
            ClearHugAbilityShare(StateSampler.TryGetLocalCharacter());
            StopParasolGlide();
            CleanupActiveBingBongDisplay();
            _autoParachuteDeployed = false;
            _hasItem = false;
            _itemId = 0;
            _itemData = null;
            _prefabRef = null;
            _cachedInfo = null;
            _lightOn = false;
            _bagStoredInAirport = false;
            if (wasAirportItem)
            {
                _bagOwnerRunId = string.Empty;
            }
            RefreshAttachmentVisuals();
            if (persist && !wasAirportItem) SyncSessionPersistence();
            if (hadItem)
            {
                NotifyBagChanged("cleared", $"你背包里的「{prevName}」已消耗完毕或清空，当前背包为空。");
            }
        }

        private void BuildSideBadge()
        {
            if (_visualAnchor == null) return;
            _badgeQuad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            _badgeQuad.name = "CompanionBagBadge";
            _badgeQuad.transform.SetParent(_visualAnchor, false);
            _badgeQuad.transform.localPosition = new Vector3(0.32f, -0.06f, 0.05f);
            _badgeQuad.transform.localScale = Vector3.one * 0.24f;
            ShaderHelper.StripAllColliders(_badgeQuad);

            var r = _badgeQuad.GetComponent<Renderer>();
            if (r != null)
            {
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows = false;
            }

            // 图标下方挂载原版风格水平耐久/燃料进度条（随图标同步面向镜头，实时响应消耗与提灯燃烧）
            _badgeBarRoot = new GameObject("DurabilityBar");
            _badgeBarRoot.transform.SetParent(_badgeQuad.transform, false);
            _badgeBarRoot.transform.localPosition = new Vector3(0f, -0.58f, -0.008f);
            _badgeBarRoot.transform.localRotation = Quaternion.identity;
            _badgeBarRoot.transform.localScale = Vector3.one;

            Shader barShader = Shader.Find("Sprites/Default") ?? Shader.Find("Universal Render Pipeline/Unlit");
            if (barShader != null)
            {
                // 显式分离 Transparent 渲染队列（图标 3000 < 背景 3001 < 填充 3002）：
                // 根治填充条在 <50% 左移后因物体中心距相机反超背景板，被 Unity 透明排序画到背景后方而显得置灰的 Bug。
                _badgeBarBgMat = new Material(barShader);
                _badgeBarBgMat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent + 1;
                ShaderHelper.ApplyColor(_badgeBarBgMat, GetVanillaDurabilityBgColor());

                _badgeBarFillMat = new Material(barShader);
                _badgeBarFillMat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent + 2;
                ShaderHelper.ApplyColor(_badgeBarFillMat, GetVanillaDurabilityFillColor(1f));

                GameObject bgGo = GameObject.CreatePrimitive(PrimitiveType.Quad);
                bgGo.name = "BarBg";
                bgGo.transform.SetParent(_badgeBarRoot.transform, false);
                bgGo.transform.localPosition = Vector3.zero;
                bgGo.transform.localScale = new Vector3(0.90f, 0.145f, 1f);
                ShaderHelper.StripAllColliders(bgGo);
                Renderer bgR = bgGo.GetComponent<Renderer>();
                if (bgR != null)
                {
                    bgR.sharedMaterial = _badgeBarBgMat;
                    bgR.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    bgR.receiveShadows = false;
                }

                GameObject fillGo = GameObject.CreatePrimitive(PrimitiveType.Quad);
                fillGo.name = "BarFill";
                fillGo.transform.SetParent(_badgeBarRoot.transform, false);
                fillGo.transform.localPosition = new Vector3(0f, 0f, -0.012f);
                fillGo.transform.localScale = new Vector3(0.82f, 0.085f, 1f);
                ShaderHelper.StripAllColliders(fillGo);
                Renderer fillR = fillGo.GetComponent<Renderer>();
                if (fillR != null)
                {
                    fillR.sharedMaterial = _badgeBarFillMat;
                    fillR.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    fillR.receiveShadows = false;
                }
                _badgeBarFillTf = fillGo.transform;
            }

            _badgeBarRoot.SetActive(false);
            _badgeQuad.SetActive(false);
        }

        private void UpdateBadgeDurabilityVisual(bool force)
        {
            if (_badgeBarRoot == null) return;
            if (!_hasItem || _prefabRef == null || !TryGetItemDurabilityRatio(_prefabRef, _itemData, out float ratio))
            {
                if (_badgeBarRoot.activeSelf) _badgeBarRoot.SetActive(false);
                _lastBadgeBarRatio = -1f;
                return;
            }

            if (!_badgeBarRoot.activeSelf) _badgeBarRoot.SetActive(true);
            if (!force && Mathf.Abs(ratio - _lastBadgeBarRatio) < 0.004f) return;
            _lastBadgeBarRatio = ratio;

            if (_badgeBarFillTf != null)
            {
                const float maxW = 0.82f;
                float w = Mathf.Max(0.001f, maxW * ratio);
                _badgeBarFillTf.localScale = new Vector3(w, 0.085f, 1f);
                _badgeBarFillTf.localPosition = new Vector3(-maxW * 0.5f + w * 0.5f, 0f, -0.012f);
                _badgeBarFillTf.gameObject.SetActive(ratio > 0.002f);
            }
            if (_badgeBarBgMat != null)
            {
                _badgeBarBgMat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent + 1;
                ShaderHelper.ApplyColor(_badgeBarBgMat, GetVanillaDurabilityBgColor());
            }
            if (_badgeBarFillMat != null)
            {
                _badgeBarFillMat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent + 2;
                ShaderHelper.ApplyColor(_badgeBarFillMat, GetVanillaDurabilityFillColor(ratio));
            }
        }

        private void BuildCompanionLight()
        {
            if (_visualAnchor == null) return;
            _lightRig?.Dispose();
            _lightRig = new CompanionLightRig(_visualAnchor, "Local", _log);
        }

        private void SyncNetworkLightStateIfChanged(bool lit, ushort itemId)
        {
            if (_lastBroadcastLightLit == lit && _lastBroadcastLightItemId == itemId)
                return;
            _lastBroadcastLightLit = lit;
            _lastBroadcastLightItemId = itemId;
            try
            {
                PhotonSync.Instance?.BroadcastLightState(lit, itemId);
            }
            catch { }
        }

        private void RefreshAttachmentVisuals()
        {
            bool lit = !_masterDisabled && IsLightCurrentlyLit;
            _lightRig?.SetState(lit, _prefabRef);
            SyncNetworkLightStateIfChanged(lit, lit ? _itemId : (ushort)0);

            if (_badgeQuad == null) return;
            if (!_hasItem || _prefabRef == null || !ResolveItemIconAndTint(_prefabRef, _itemData, out Texture2D icon, out Color iconTint))
            {
                _badgeQuad.SetActive(false);
                if (_badgeBarRoot != null) _badgeBarRoot.SetActive(false);
                _lastBadgeBarRatio = -1f;
                return;
            }

            if (_badgeMat == null)
            {
                _badgeMat = ShaderHelper.CreateTransparentTextureMaterial(icon, _log);
                if (_badgeMat != null) _badgeMat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
                var r = _badgeQuad.GetComponent<Renderer>();
                if (r != null) r.sharedMaterial = _badgeMat;
            }
            else
            {
                if (_badgeMat.HasProperty("_BaseMap")) _badgeMat.SetTexture("_BaseMap", icon);
                if (_badgeMat.HasProperty("_MainTex")) _badgeMat.SetTexture("_MainTex", icon);
            }
            ShaderHelper.ApplyColor(_badgeMat, iconTint);
            _badgeQuad.SetActive(!_masterDisabled && !_worldBadgeSuppressed && _activeBingBongTempGo == null);
            UpdateBadgeDurabilityVisual(force: true);
        }

        private static bool TryReadHeldSlot(Character local, out byte slotIdx, out ItemInstanceData slotData)
        {
            slotIdx = 0;
            slotData = null;
            try
            {
                if (local.refs.items.currentSelectedSlot.IsSome)
                {
                    slotIdx = local.refs.items.currentSelectedSlot.Value;
                    ItemSlot slot = local.player.GetItemSlot(slotIdx);
                    if (slot != null && !slot.IsEmpty())
                    {
                        slotData = slot.data;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private bool TrySpawnWorldItem(Item prefab, ItemInstanceData data, Vector3 pos, out string error)
        {
            error = null;
            if (prefab == null)
            {
                error = Loc.T("物品预制体为空。", "Item prefab is null.");
                return false;
            }

            // 联机非房主 + 已装 Mod 房主：直接请求房主生成真正 RoomObject 世界物品，彻底杜绝拾取复制刷物
            if (ShouldUseMasterItemRelay())
            {
                string cleanName = prefab.name.Replace("(Clone)", "").Trim();
                if (PhotonSync.Instance.RequestMasterSpawnItem(
                    MasterItemRelay.SpawnModeWorldItem,
                    prefab.itemID,
                    cleanName,
                    data,
                    pos,
                    Quaternion.identity,
                    Vector3.zero,
                    Vector3.zero))
                {
                    return true;
                }
            }

            return TrySpawnWorldItemLocalDirect(prefab, data, pos, out _, out error);
        }

        private bool TrySpawnWorldItemLocalDirect(
            Item prefab,
            ItemInstanceData data,
            Vector3 pos,
            out Item spawnedItem,
            out string error,
            bool scheduleHandoverToMaster = true,
            float handoverDelaySec = 0.08f)
        {
            spawnedItem = null;
            error = null;
            if (prefab == null)
            {
                error = Loc.T("物品预制体为空。", "Item prefab is null.");
                return false;
            }
            try
            {
                string cleanName = prefab.name.Replace("(Clone)", "").Trim();
                Item item = MasterItemRelay.SpawnRoomWorldItem(cleanName, data, pos, Quaternion.identity, out error);
                if (item == null)
                {
                    if (string.IsNullOrEmpty(error))
                        error = Loc.F("SpawnRoomWorldItem({0}) 返回 null。", "SpawnRoomWorldItem({0}) returned null.", cleanName);
                    return false;
                }
                spawnedItem = item;
                // 刚生成/丢下的物品自动加入 3.2 秒防自伤白名单，防止物理穿模弹开反砸伴侣自身
                GetComponent<CompanionPrankController>()?.RegisterCompanionIgnoredItem(item, 3.2f);

                // 野房非房主兜底：延迟极短时间后主动把地面物品所有权移交给房主，确保房主在任意玩家拾取时拥有 PhotonNetwork.Destroy 权限，根治无限刷物！
                if (scheduleHandoverToMaster &&
                    PhotonSync.Instance != null &&
                    PhotonSync.Instance.IsInOnlineRoom &&
                    !PhotonNetwork.IsMasterClient)
                {
                    PhotonSync.Instance.ScheduleHandoverItemToMaster(item, handoverDelaySec);
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 统一创建临时联机原版道具载体：
        /// - 默认仅隐藏实体网格（MeshRenderer / SkinnedMeshRenderer），保留原生粒子/绳索线渲染器与音效，
        ///   并剥离碰撞体、经 SetKinematicAndResetSyncData(true) 全员锁定物理；
        /// - keepVisibleInWorld=true 时保留外观（如 BingBong 说话动画、Rocketpack 点火升空）。
        /// </summary>
        private GameObject SpawnHiddenTempNetworkedItem(
            Item prefab,
            Vector3 pos,
            Quaternion rot,
            out Item liveItem,
            bool keepVisibleInWorld = false,
            bool keepPhysics = false)
        {
            liveItem = null;
            if (prefab == null) return null;
            string resName = "0_Items/" + prefab.name.Replace("(Clone)", "").Trim();
            GameObject tempGo = PhotonNetwork.Instantiate(resName, pos, rot);
            if (tempGo == null) return null;

            liveItem = tempGo.GetComponent<Item>();
            if (!keepPhysics)
            {
                if (liveItem != null && liveItem.rig != null)
                {
                    liveItem.rig.isKinematic = true;
                    liveItem.rig.useGravity = false;
                    liveItem.rig.interpolation = RigidbodyInterpolation.None;
                    liveItem.rig.position = pos;
                    liveItem.rig.rotation = rot;
                }
                ShaderHelper.StripAllColliders(tempGo);
                if (liveItem != null && liveItem.photonView != null)
                {
                    try { liveItem.photonView.RPC("SetKinematicAndResetSyncData", RpcTarget.All, true, pos, rot); } catch { }
                }
            }
            else if (liveItem != null && liveItem.photonView != null)
            {
                try { liveItem.photonView.RPC("SetKinematicAndResetSyncData", RpcTarget.All, false, pos, rot); } catch { }
            }

            if (!keepVisibleInWorld)
            {
                try
                {
                    Renderer[] rends = tempGo.GetComponentsInChildren<Renderer>(true);
                    for (int i = 0; i < rends.Length; i++)
                    {
                        Renderer r = rends[i];
                        if (r == null) continue;
                        if (r is ParticleSystemRenderer || r is LineRenderer || r is TrailRenderer) continue;
                        r.enabled = false;
                    }
                }
                catch { }
            }

            return tempGo;
        }

        private static ItemInstanceData PrepareSyncedInstanceData(Item prefab, ItemInstanceData sourceData)
        {
            ItemInstanceData copy = sourceData != null ? sourceData.Copy() : new ItemInstanceData(Guid.NewGuid());
            if (copy.guid == Guid.Empty || ItemInstanceDataHandler.TryGetInstanceData(copy.guid, out _))
            {
                copy.guid = Guid.NewGuid();
            }

            bool hasReduceUses = prefab != null && prefab.GetComponentInChildren<Action_ReduceUses>(true) != null;
            if (hasReduceUses && prefab != null && prefab.totalUses > 1)
            {
                if (!copy.TryGetDataEntry(DataEntryKey.ItemUses, out OptionableIntItemData uEntry) || uEntry == null)
                {
                    uEntry = copy.RegisterNewEntry<OptionableIntItemData>(DataEntryKey.ItemUses);
                    uEntry.HasData = true;
                    uEntry.Value = prefab.totalUses;
                }
                else if (!uEntry.HasData)
                {
                    uEntry.HasData = true;
                    uEntry.Value = prefab.totalUses;
                }
            }

            try { ItemInstanceDataHandler.AddInstanceData(copy); } catch { }
            return copy;
        }

        private static bool TryReadRemainingUses(ItemInstanceData data, out int uses)
        {
            uses = -1;
            if (data != null &&
                data.TryGetDataEntry(DataEntryKey.ItemUses, out OptionableIntItemData uEntry) &&
                uEntry != null && uEntry.HasData)
            {
                uses = uEntry.Value;
                return true;
            }
            return false;
        }

        private static bool TryReadFuel(ItemInstanceData data, out float fuel)
        {
            fuel = -1f;
            if (data != null &&
                data.TryGetDataEntry(DataEntryKey.Fuel, out FloatItemData fEntry) &&
                fEntry != null)
            {
                fuel = fEntry.Value;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 1:1 对齐原版 RopeTier / RopeShooter 绳锚朝向，杜绝固定世界前向导致锚环插进岩壁、绳节贴墙卡死与客机无法互动。
        /// </summary>
        private static Quaternion ComputeVanillaRopeAnchorRotation(Character local, Vector3 anchorPos, Vector3 normal, bool isShooter)
        {
            Vector3 up = normal.sqrMagnitude > 0.001f ? normal.normalized : Vector3.up;
            Camera cam = ScoutCamera.ResolveMainCamera();

            Vector3 lookFwd = Vector3.zero;
            if (local != null)
            {
                Vector3 toAnchor = anchorPos - local.Head;
                if (toAnchor.sqrMagnitude > 0.04f) lookFwd = toAnchor.normalized;
                else if (local.data != null && local.data.lookDirection.sqrMagnitude > 0.001f) lookFwd = local.data.lookDirection.normalized;
            }
            if (lookFwd.sqrMagnitude < 0.001f)
            {
                lookFwd = cam != null ? cam.transform.forward : Vector3.forward;
            }

            if (isShooter)
            {
                // 对齐原版 RopeShooter.cs:99-103：以法线为 up、视线前向投影为 forward，陡壁（Dot < 0.5）翻转 180° 使锚环朝向崖外
                Vector3 projFwd = Vector3.ProjectOnPlane(lookFwd, up);
                if (projFwd.sqrMagnitude < 0.001f) projFwd = Vector3.ProjectOnPlane(Vector3.down, up);
                if (projFwd.sqrMagnitude < 0.001f) projFwd = Vector3.ProjectOnPlane(Vector3.forward, up);
                if (projFwd.sqrMagnitude < 0.001f) projFwd = Vector3.ProjectOnPlane(Vector3.right, up);
                Quaternion rot = Quaternion.LookRotation(projFwd.normalized, up);
                if (Vector3.Dot(up, Vector3.up) < 0.5f)
                {
                    rot *= Quaternion.Euler(0f, 180f, 0f);
                }
                return rot;
            }
            else
            {
                // 对齐原版 RopeTier.cs:106-107：forward = Cross(camRight, normal), up = normal
                Vector3 camRight = cam != null ? cam.transform.right : Vector3.Cross(Vector3.up, lookFwd);
                if (camRight.sqrMagnitude < 0.001f) camRight = Vector3.right;
                Vector3 fwd = Vector3.Cross(camRight.normalized, up);
                if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.ProjectOnPlane(lookFwd, up);
                if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.ProjectOnPlane(Vector3.forward, up);
                if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.ProjectOnPlane(Vector3.right, up);
                return Quaternion.LookRotation(fwd.normalized, up);
            }
        }

        private static bool ConsumeRopeShooterAmmo(RopeShooter shooter, ItemInstanceData data)
        {
            if (shooter == null) return true;
            int startAmmo = Mathf.Max(1, shooter.startAmmo);
            if (data == null) return startAmmo <= 1;

            if (!data.TryGetDataEntry(DataEntryKey.PetterItemUses, out IntItemData ammoEntry) || ammoEntry == null)
            {
                ammoEntry = data.RegisterNewEntry<IntItemData>(DataEntryKey.PetterItemUses);
                ammoEntry.Value = startAmmo;
            }

            ammoEntry.Value = Mathf.Max(0, ammoEntry.Value - 1);
            UpdateUsePercentage(data, (float)ammoEntry.Value / startAmmo);
            return ammoEntry.Value <= 0;
        }

        private static void PlayRopeShooterNativeFeedback(RopeShooter shooter, Vector3 pos, float segs)
        {
            if (shooter == null) return;
            try
            {
                if (shooter.shotSound != null)
                {
                    for (int i = 0; i < shooter.shotSound.Length; i++)
                    {
                        shooter.shotSound[i]?.Play(pos);
                    }
                }
                if (GamefeelHandler.instance != null && shooter.screenshakeIntensity > 0.01f)
                {
                    GamefeelHandler.instance.AddPerlinShakeProximity(pos, shooter.screenshakeIntensity, 0.3f);
                }
                if (Singleton<AchievementManager>.Instance != null)
                {
                    Singleton<AchievementManager>.Instance.AddToRunBasedFloat(RUNBASEDVALUETYPE.RopePlaced, Rope.GetLengthInMeters(segs));
                }
            }
            catch { }
        }

        private bool TryDeployNetworkedRope(Item prefab, ItemInstanceData data, Character local, Vector3 anchorPos, Vector3 normal, out bool consumedAll, out string message)
        {
            consumedAll = true;
            try
            {
                // 1) RopeShooter（绳索发射器）：按原版发射器朝向旋转，房间级锚点 + 房间级绳索，且等第 0 节生成后再发 AttachToAnchor_Rpc 触发真实 Tie()
                RopeShooter shooter = prefab.GetComponentInChildren<RopeShooter>(true);
                if (shooter != null && shooter.ropeAnchorWithRopePref != null)
                {
                    if (data != null &&
                        data.TryGetDataEntry(DataEntryKey.PetterItemUses, out IntItemData existingAmmo) &&
                        existingAmmo != null && existingAmmo.Value <= 0)
                    {
                        try
                        {
                            if (shooter.emptySound != null)
                            {
                                for (int i = 0; i < shooter.emptySound.Length; i++)
                                    shooter.emptySound[i]?.Play(transform.position);
                            }
                        }
                        catch { }
                        message = Loc.T("绳索发射器已经没有弹药啦。", "Rope Cannon is out of ammo.");
                        return false;
                    }

                    Quaternion shooterRot = ComputeVanillaRopeAnchorRotation(local, anchorPos, normal, isShooter: true);
                    float segs = Mathf.Clamp(shooter.length > 1f ? shooter.length : 16f, 4f, Rope.MaxSegments);
                    float spoolTime = Mathf.Clamp(segs * 0.06f, 1.0f, 3.0f);

                    if (ShouldUseMasterItemRelay() &&
                        PhotonSync.Instance.RequestMasterSpawnItem(
                            MasterItemRelay.SpawnModeRopeShooter,
                            prefab.itemID,
                            shooter.ropeAnchorWithRopePref.name,
                            null,
                            anchorPos,
                            shooterRot,
                            Vector3.zero,
                            Vector3.zero,
                            floatParam1: segs,
                            floatParam2: spoolTime))
                    {
                        PlayRopeShooterNativeFeedback(shooter, transform.position, segs);
                        consumedAll = ConsumeRopeShooterAmmo(shooter, data);
                        _log?.LogInfo($"[Bag:Rope] 已请求房主部署房间绳索发射器：segs={segs:0.#} @ {anchorPos}");
                        message = Loc.F("{0}已使用绳索发射器在目标位置打下锚点并放出绳索！", "{0} fired the Rope Cannon and anchored the rope!", Loc.Name);
                        return true;
                    }

                    GameObject go = PhotonNetwork.IsMasterClient
                        ? PhotonNetwork.InstantiateRoomObject(shooter.ropeAnchorWithRopePref.name, anchorPos, shooterRot)
                        : PhotonNetwork.Instantiate(shooter.ropeAnchorWithRopePref.name, anchorPos, shooterRot);
                    if (go != null)
                    {
                        var anchorWithRope = go.GetComponent<RopeAnchorWithRope>();
                        if (anchorWithRope != null && anchorWithRope.ropePrefab != null)
                        {
                            RopeAnchor ropeAnchor = anchorWithRope.anchor != null ? anchorWithRope.anchor : go.GetComponent<RopeAnchor>();
                            if (ropeAnchor != null)
                            {
                                try
                                {
                                    if (ropeAnchor.anchorPoint != null && !ropeAnchor.anchorPoint.gameObject.activeSelf)
                                        ropeAnchor.anchorPoint.gameObject.SetActive(true);
                                    ropeAnchor.Ghost = false;
                                }
                                catch { }
                            }
                            Transform attachTf = (ropeAnchor != null && ropeAnchor.anchorPoint != null) ? ropeAnchor.anchorPoint : go.transform;
                            PhotonView anchorPv = (ropeAnchor != null && ropeAnchor.photonView != null) ? ropeAnchor.photonView : go.GetComponent<PhotonView>();

                            Vector3 ropeSpawnPos = MasterItemRelay.ResolveSafeRopeSpawnPos(attachTf.position, go.transform.up);
                            GameObject ropeObj = PhotonNetwork.IsMasterClient
                                ? PhotonNetwork.InstantiateRoomObject(anchorWithRope.ropePrefab.name, ropeSpawnPos, Quaternion.identity)
                                : PhotonNetwork.Instantiate(anchorWithRope.ropePrefab.name, ropeSpawnPos, Quaternion.identity);
                            Rope rope = ropeObj != null ? ropeObj.GetComponent<Rope>() : null;
                            if (rope != null && anchorPv != null)
                            {
                                anchorWithRope.ropeSegmentLength = segs;
                                anchorWithRope.spoolOutTime = spoolTime;
                                anchorWithRope.ropeInstance = ropeObj;
                                anchorWithRope.rope = rope;
                                StartCoroutine(MasterItemRelay.DeployAnchoredRopeRoutine(rope, anchorPv, segs, spoolTime));
                                PlayRopeShooterNativeFeedback(shooter, transform.position, segs);
                                consumedAll = ConsumeRopeShooterAmmo(shooter, data);
                                try
                                {
                                    if (GameUtils.instance != null)
                                        IncrementPermanentItemsPlacedMethod?.Invoke(GameUtils.instance, null);
                                }
                                catch { }
                                _log?.LogInfo($"[Bag:Rope] RopeShooter 部署完成（对齐锚向+Tie）：segs={segs:0.#} @ {anchorPos}");
                                message = Loc.F("{0}已使用绳索发射器在目标位置打下锚点并放出绳索！", "{0} fired the Rope Cannon and anchored the rope!", Loc.Name);
                                return true;
                            }
                            if (ropeObj != null) DestroyTempNetworkedObjectImmediate(ropeObj);
                        }
                        DestroyTempNetworkedObjectImmediate(go);
                    }
                }

                // 2) RopeSpool（绳卷 / 反重力绳卷）：
                // 1:1 对齐原版 RopeSpool 燃料（ropeStartFuel=60）与单次最大节数（Rope.MaxSegments=40），
                // 部署后按实际放绳节数扣减 DataEntryKey.Fuel 与 UseRemainingPercentage，仅剩余燃料 <= minSegments 时才整卷消耗！
                RopeSpool spool = prefab.GetComponentInChildren<RopeSpool>(true);
                RopeTier tier = prefab.GetComponentInChildren<RopeTier>(true);
                if (spool != null && spool.ropePrefab != null && tier != null && tier.anchorPrefab != null)
                {
                    float startFuel = spool.ropeStartFuel > 1f ? spool.ropeStartFuel : 60f;
                    float minSegs = Mathf.Max(2f, spool.minSegments > 0.1f ? spool.minSegments : 2f);
                    float fuel = startFuel;
                    if (data != null && data.TryGetDataEntry(DataEntryKey.Fuel, out FloatItemData fData) && fData != null)
                    {
                        fuel = Mathf.Max(0f, fData.Value);
                    }
                    if (fuel <= minSegs)
                    {
                        consumedAll = true;
                        message = Loc.T("这卷绳索已经用完了。", "This rope spool is out of rope.");
                        return false;
                    }

                    Quaternion spoolRot = ComputeVanillaRopeAnchorRotation(local, anchorPos, normal, isShooter: false);
                    float targetSegs = Mathf.Clamp(fuel, Mathf.Max(4f, minSegs), Rope.MaxSegments);
                    float spoolTime = Mathf.Clamp(targetSegs * 0.06f, 1.0f, 3.0f);

                    if (ShouldUseMasterItemRelay() &&
                        PhotonSync.Instance.RequestMasterSpawnItem(
                            MasterItemRelay.SpawnModeRopeSpool,
                            prefab.itemID,
                            tier.anchorPrefab.name + "|" + spool.ropePrefab.name,
                            null,
                            anchorPos,
                            spoolRot,
                            Vector3.zero,
                            Vector3.zero,
                            floatParam1: targetSegs,
                            floatParam2: spoolTime))
                    {
                        PlayItemUsedSfx(prefab, anchorPos);
                        consumedAll = ConsumeRopeSpoolFuel(spool, data, fuel, targetSegs, out float remFuel);
                        try { Singleton<AchievementManager>.Instance?.AddToRunBasedFloat(RUNBASEDVALUETYPE.RopePlaced, Rope.GetLengthInMeters(targetSegs)); } catch { }
                        _log?.LogInfo($"[Bag:Rope] 已请求房主部署房间绳卷：targetSegs={targetSegs:0.#}, remFuel={remFuel:0.#}/{startFuel:0.#} @ {anchorPos}");
                        message = consumedAll
                            ? Loc.F("{0}已在目标位置钉好绳锚并放下绳索（约 {1:0.#} 节，绳卷已用完）！", "{0} anchored and spooled out a rope (~{1:0.#} segments, spool finished)!", Loc.Name, targetSegs)
                            : Loc.F("{0}已在目标位置钉好绳锚并放下绳索（约 {1:0.#} 节，绳卷还剩 {2:0.#}/{3:0.#}）！", "{0} anchored and spooled out a rope (~{1:0.#} segments, {2:0.#}/{3:0.#} left)!", Loc.Name, targetSegs, remFuel, startFuel);
                        return true;
                    }

                    GameObject anchorObj = PhotonNetwork.IsMasterClient
                        ? PhotonNetwork.InstantiateRoomObject(tier.anchorPrefab.name, anchorPos, spoolRot)
                        : PhotonNetwork.Instantiate(tier.anchorPrefab.name, anchorPos, spoolRot);
                    if (anchorObj != null)
                    {
                        RopeAnchor ropeAnchor = anchorObj.GetComponent<RopeAnchor>();
                        if (ropeAnchor != null)
                        {
                            try
                            {
                                if (ropeAnchor.anchorPoint != null && !ropeAnchor.anchorPoint.gameObject.activeSelf)
                                    ropeAnchor.anchorPoint.gameObject.SetActive(true);
                                ropeAnchor.Ghost = false;
                            }
                            catch { }
                        }
                        Transform attachTf = (ropeAnchor != null && ropeAnchor.anchorPoint != null)
                            ? ropeAnchor.anchorPoint
                            : anchorObj.transform;
                        PhotonView anchorPv = (ropeAnchor != null && ropeAnchor.photonView != null)
                            ? ropeAnchor.photonView
                            : anchorObj.GetComponent<PhotonView>();

                        Vector3 ropeSpawnPos = MasterItemRelay.ResolveSafeRopeSpawnPos(attachTf.position, anchorObj.transform.up);
                        GameObject ropeObj = PhotonNetwork.IsMasterClient
                            ? PhotonNetwork.InstantiateRoomObject(spool.ropePrefab.name, ropeSpawnPos, Quaternion.identity)
                            : PhotonNetwork.Instantiate(spool.ropePrefab.name, ropeSpawnPos, Quaternion.identity);
                        if (ropeObj != null)
                        {
                            Rope rope = ropeObj.GetComponent<Rope>();
                            if (rope != null && anchorPv != null)
                            {
                                StartCoroutine(MasterItemRelay.DeployAnchoredRopeRoutine(rope, anchorPv, targetSegs, spoolTime));
                                PlayItemUsedSfx(prefab, anchorPos);
                                consumedAll = ConsumeRopeSpoolFuel(spool, data, fuel, targetSegs, out float remFuel);
                                try
                                {
                                    Singleton<AchievementManager>.Instance?.AddToRunBasedFloat(RUNBASEDVALUETYPE.RopePlaced, Rope.GetLengthInMeters(targetSegs));
                                    if (GameUtils.instance != null)
                                        IncrementPermanentItemsPlacedMethod?.Invoke(GameUtils.instance, null);
                                }
                                catch { }

                                _log?.LogInfo($"[Bag:Rope] RopeSpool 部署完成（对齐原版燃料扣减）：targetSegs={targetSegs:0.#}, remFuel={remFuel:0.#}/{startFuel:0.#}, antigrav={rope.antigrav} @ {ropeSpawnPos}");
                                message = consumedAll
                                    ? Loc.F("{0}已在目标位置钉好绳锚并放下绳索（约 {1:0.#} 节，绳卷已用完）！", "{0} anchored and spooled out a rope (~{1:0.#} segments, spool finished)!", Loc.Name, targetSegs)
                                    : Loc.F("{0}已在目标位置钉好绳锚并放下绳索（约 {1:0.#} 节，绳卷还剩 {2:0.#}/{3:0.#}）！", "{0} anchored and spooled out a rope (~{1:0.#} segments, {2:0.#}/{3:0.#} left)!", Loc.Name, targetSegs, remFuel, startFuel);
                                return true;
                            }
                            DestroyTempNetworkedObjectImmediate(ropeObj);
                        }
                        DestroyTempNetworkedObjectImmediate(anchorObj);
                    }
                }

                message = Loc.T("未在绳索道具上找到可用锚点预制体。", "No deployable rope anchor prefab found.");
                return false;
            }
            catch (Exception ex)
            {
                message = Loc.F("部署绳索失败：{0}", "Rope deploy failed: {0}", ex.Message);
                _log?.LogWarning($"[Bag:Rope] {message}");
                return false;
            }
        }

        private static bool ConsumeRopeSpoolFuel(RopeSpool spool, ItemInstanceData data, float currentFuel, float deployedSegs, out float remainingFuel)
        {
            float startFuel = spool != null && spool.ropeStartFuel > 1f ? spool.ropeStartFuel : 60f;
            float minSegs = spool != null && spool.minSegments > 0.1f ? Mathf.Max(2f, spool.minSegments) : 2f;
            remainingFuel = Mathf.Max(0f, currentFuel - deployedSegs);
            if (data != null)
            {
                if (!data.TryGetDataEntry(DataEntryKey.Fuel, out FloatItemData fEntry) || fEntry == null)
                {
                    fEntry = data.RegisterNewEntry<FloatItemData>(DataEntryKey.Fuel);
                }
                fEntry.Value = remainingFuel;
                UpdateUsePercentage(data, remainingFuel / startFuel);
            }
            return remainingFuel <= minSegs;
        }

        private static bool CanShowNativeFriendFeedRing(Character local)
        {
            try
            {
                return local != null && local.photonView != null &&
                       GUIManager.instance != null &&
                       GUIManager.instance.friendUseItemProgressPrefab != null &&
                       GUIManager.instance.friendProgressTF != null;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 统一《PEAK》原生道具触发入口：
        /// 不再手写状态数值、音效、粒子或燃料扣减脚本——全部实例化真实联网 Item，
        /// 同步 ItemInstanceData，直接驱动原版 Item.StartUsePrimary() / ContinueUsePrimary() / FinishCastPrimary()
        /// 或原版 Character.FeedItem() -> GetFedItemRPC()，执行完毕后把原版写回的真实剩余次数/燃料同步回伴侣背包。
        /// 覆盖全部消耗品、号角/魔法号角/侦察长号角、气球/气球束、传送道具、BingBong、火箭背包、Antizooka、护符及未来任意 ItemAction 道具。
        /// </summary>
        private bool TryTriggerNativeBagItem(
            Character local,
            string targetSpecifier,
            Vector3? pingPoint,
            Vector3? pingNormal,
            bool confirmed,
            out Vector3? actionMoveSpot,
            out string message)
        {
            actionMoveSpot = null;
            message = string.Empty;

            if (local == null || local.data == null)
            {
                message = Loc.T("当前不在局内，无法使用道具。", "Not in-game; cannot use item.");
                return false;
            }
            if (!_hasItem || _prefabRef == null || _cachedInfo == null)
            {
                message = Loc.F("{0}背包是空的。", "{0}'s bag is empty.", Loc.Name);
                return false;
            }

            Item prefab = _prefabRef;
            ItemInstanceData data = _itemData;
            ItemInfoDto info = _cachedInfo;
            string cat = info.Category;
            string itemName = info.Name;

            // 射线生成类原版道具（如 Action_RaycastSpawnSomething）：若原版开启 setShootableBasedOnRaycast，先校验准星确实命中目标再实例化，防空放！
            Peak.Action_RaycastSpawnSomething raySpawnAct = prefab.GetComponentInChildren<Peak.Action_RaycastSpawnSomething>(true);
            if (raySpawnAct != null && raySpawnAct.setShootableBasedOnRaycast)
            {
                Camera rayCam = ScoutCamera.ResolveMainCamera();
                Vector3 rayOrigin = rayCam != null ? rayCam.transform.position : local.Head;
                Vector3 rayDir = rayCam != null && rayCam.transform.forward.sqrMagnitude > 0.001f
                    ? rayCam.transform.forward.normalized
                    : (local.data.lookDirection.sqrMagnitude > 0.001f ? local.data.lookDirection.normalized : Vector3.forward);
                float maxDist = raySpawnAct.maxDistance > 0.5f ? raySpawnAct.maxDistance : 25f;
                int mask = raySpawnAct.hitLayerMask.value != 0
                    ? raySpawnAct.hitLayerMask.value
                    : HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap);
                if (!Physics.Raycast(rayOrigin, rayDir, maxDist, mask, raySpawnAct.queryTriggerInteraction))
                {
                    message = Loc.F(
                        "准星方向 {0:0.#}m 内没有可供放置「{1}」的有效落点，请先对准目标表面再使用。",
                        "No valid target surface within {0:0.#}m along your aim to use '{1}'.",
                        maxDist,
                        itemName);
                    return false;
                }
            }

            // 魔法号角预检剩余魔力（避免完全吹空的号角再空转一次）
            MagicBugle magicPrefab = prefab.GetComponentInChildren<MagicBugle>(true);
            if (magicPrefab != null &&
                TryReadFuel(data, out float curMagicFuel) &&
                curMagicFuel < Mathf.Max(0.05f, magicPrefab.initialTootCost))
            {
                message = Loc.F("「{0}」已经吹空没有魔力啦。", "'{0}' has no magic left.", itemName);
                ClearSlot();
                return false;
            }

            // 解析目标角色（消耗品 / 气球支持喂给或系在指定队友身上）
            bool supportsTeammateFeed =
                cat == "consumable" ||
                cat == "balloon" ||
                prefab.canUseOnFriend;

            Character targetChar = local;
            string role = "player";
            if (supportsTeammateFeed && !string.IsNullOrWhiteSpace(targetSpecifier))
            {
                Character resolved = ItemInspector.ResolveTargetCharacter(targetSpecifier, out string resolvedRole);
                if (resolved != null)
                {
                    targetChar = resolved;
                    role = resolvedRole;
                }
            }

            if (targetChar == null || targetChar.data == null || targetChar.data.dead)
            {
                message = Loc.T("未找到可生效的存活目标角色。", "No eligible alive target character found.");
                return false;
            }

            bool useFriendFeedPath = supportsTeammateFeed && !targetChar.IsLocal;
            if (useFriendFeedPath)
            {
                actionMoveSpot = targetChar.Head + Vector3.up * 0.5f;
            }

            // 识别需要世界真实坐标 / 可见外观 / 持续按住的原版组件（绝不放去 220m 高空导致 AoE/音效/字幕失效！）
            bool isBugle = cat == "bugle" || cat == "scoutmaster_bugle" ||
                           magicPrefab != null ||
                           prefab.GetComponentInChildren<BugleSFX>(true) != null ||
                           prefab.GetComponentInChildren<Action_CallScoutmaster>(true) != null;
            bool isScoutmasterBugle = cat == "scoutmaster_bugle" || prefab.GetComponentInChildren<Action_CallScoutmaster>(true) != null;
            bool isBingBong = prefab.GetComponentInChildren<Action_AskBingBong>(true) != null;
            bool isRocketpack = prefab.GetComponentInChildren<Peak.Action_LightRocketPack>(true) != null ||
                                prefab.GetComponentInChildren<Rocketpack>(true) != null;
            bool isAntizooka = prefab.GetComponentInChildren<Peak.Action_Antizooka>(true) != null;
            bool needsWorldPosition =
                isBugle ||
                isBingBong ||
                isRocketpack ||
                isAntizooka ||
                prefab.GetComponentInChildren<Action_MoraleBoost>(true) != null ||
                prefab.GetComponentInChildren<Action_ApplyMassAffliction>(true) != null ||
                prefab.GetComponentInChildren<Action_Spawn>(true) != null ||
                prefab.GetComponentInChildren<Peak.Action_RaycastSpawnSomething>(true) != null;

            bool keepVisibleInWorld = isBingBong || isRocketpack;
            bool keepPhysics = isRocketpack;
            bool keepAliveForever = isRocketpack;

            Camera cam = ScoutCamera.ResolveMainCamera();
            Vector3 lookFwd = cam != null
                ? cam.transform.forward
                : (local.data.lookDirection.sqrMagnitude > 0.001f ? local.data.lookDirection.normalized : Vector3.forward);
            Vector3 flatFwd = local.data.lookDirection_Flat.sqrMagnitude > 0.001f
                ? local.data.lookDirection_Flat.normalized
                : Vector3.forward;

            Vector3 spawnPos;
            Quaternion spawnRot = Quaternion.identity;
            if (isRocketpack)
            {
                spawnPos = pingPoint.HasValue && Vector3.Distance(local.Center, pingPoint.Value) <= 8f
                    ? pingPoint.Value + (pingNormal ?? Vector3.up) * 0.45f
                    : local.Center + flatFwd * 1.35f + Vector3.up * 0.45f;
                spawnRot = Quaternion.LookRotation(flatFwd, Vector3.up);
                actionMoveSpot = spawnPos + Vector3.up * 0.6f;
            }
            else if (isBingBong)
            {
                float initialSide = ResolveBingBongSideSign(cam);
                ComputeBingBongDisplayPose(cam, initialSide, out spawnPos, out spawnRot);
            }
            else if (isAntizooka)
            {
                spawnPos = local.Head + lookFwd * 0.65f;
                spawnRot = Quaternion.LookRotation(lookFwd, Vector3.up);
            }
            else if (needsWorldPosition)
            {
                spawnPos = Vector3.Distance(transform.position, local.Center) <= 5.5f
                    ? transform.position
                    : local.Head + Vector3.up * 0.35f;
                spawnRot = Quaternion.LookRotation(lookFwd, Vector3.up);
            }
            else
            {
                spawnPos = targetChar.Head + Vector3.up * 220f;
            }

            float holdDurationSec = 0f;
            if (magicPrefab != null)
            {
                float availFuel = TryReadFuel(data, out float fVal) ? fVal : (magicPrefab.totalTootTime > 0.5f ? magicPrefab.totalTootTime : 10f);
                float usableAfterInit = Mathf.Max(0.45f, availFuel - magicPrefab.initialTootCost);
                holdDurationSec = Mathf.Clamp(usableAfterInit, 0.55f, 2.4f);
            }
            else if (isBugle)
            {
                holdDurationSec = Mathf.Max(1.35f, prefab.usingTimePrimary + 0.25f);
            }

            bool hasConsumeAndSpawn =
                prefab.GetComponentInChildren<Action_ConsumeAndSpawn>(true) != null ||
                prefab.GetComponentInChildren<Action_SpawnGuidebookPage>(true) != null;

            float postCleanupDelaySec =
                hasConsumeAndSpawn ? 0.55f :
                isBingBong ? 3.8f :
                isBugle ? 0.65f :
                isAntizooka ? 1.8f :
                (cat == "high_cost_confirm" ? 2.2f : 1.35f);

            bool showFeedRing =
                targetChar.photonView != null &&
                (useFriendFeedPath ||
                 ((cat == "consumable" || cat == "balloon") && CanShowNativeFriendFeedRing(targetChar)));

            string expr = isScoutmasterBugle ? "surprised" : (isBugle ? "excited" : "happy");
            string emote = isBugle ? "cheer" : "hop";

            StartCoroutine(ExecuteNativeItemActionRoutine(
                local,
                targetChar,
                role,
                _itemId,
                prefab,
                data,
                info,
                spawnPos,
                spawnRot,
                keepVisibleInWorld,
                keepPhysics,
                keepAliveForever,
                needsWorldPosition,
                useFriendFeedPath,
                holdDurationSec,
                postCleanupDelaySec,
                showFeedRing,
                expr,
                emote));

            if (isScoutmasterBugle)
            {
                message = Loc.T("已按你的确认原版吹响侦察长号角…小心身后！", "Blowing the Scoutmaster Bugle natively as confirmed... watch your back!");
            }
            else if (isBugle)
            {
                message = Loc.F("呜——{0}正在吹响「{1}」！", "Toot! {0} is playing '{1}'!", Loc.Name, itemName);
            }
            else if (cat == "balloon")
            {
                string who = role == "player" ? Loc.T("你", "you") : targetChar.characterName;
                message = Loc.F("{0}正在给{1}系上「{2}」…", "{0} is tying '{2}' onto {1}...", Loc.Name, who, itemName);
            }
            else if (isBingBong)
            {
                message = Loc.F("{0}摇了摇「{1}」向它提问！", "{0} shook '{1}' to ask it a question!", Loc.Name, itemName);
            }
            else if (isRocketpack)
            {
                message = Loc.F("{0}点燃了「{1}」的引信，快散开！", "{0} lit '{1}' — stand back!", Loc.Name, itemName);
            }
            else if (useFriendFeedPath)
            {
                message = Loc.F("{0}正在飞往队友「{1}」身边为其使用「{2}」…", "{0} is flying to teammate '{1}' to use '{2}'...", Loc.Name, targetChar.characterName, itemName);
            }
            else
            {
                message = Loc.F("{0}正在为你原生触发「{1}」…", "{0} is natively activating '{1}' for you...", Loc.Name, itemName);
            }
            return true;
        }

        private IEnumerator ExecuteNativeItemActionRoutine(
            Character local,
            Character targetChar,
            string role,
            ushort itemId,
            Item prefab,
            ItemInstanceData data,
            ItemInfoDto info,
            Vector3 spawnPos,
            Quaternion spawnRot,
            bool keepVisibleInWorld,
            bool keepPhysics,
            bool keepAliveForever,
            bool trackWorldAnchor,
            bool useFriendFeedPath,
            float holdDurationSec,
            float postCleanupDelaySec,
            bool showFeedRing,
            string expressionOnStart,
            string emoteOnStart)
        {
            _isFeedingInProgress = true;
            string itemName = info != null ? info.Name : GetSafeItemName(prefab);
            bool hasReduceUses = prefab != null && prefab.GetComponentInChildren<Action_ReduceUses>(true) != null;
            bool hasConsume = prefab != null && (
                prefab.GetComponentInChildren<Action_Consume>(true) != null ||
                prefab.GetComponentInChildren<Action_ConsumeAndSpawn>(true) != null ||
                prefab.GetComponentInChildren<Action_SpawnGuidebookPage>(true) != null);
            bool isBingBong = prefab != null && prefab.GetComponentInChildren<Action_AskBingBong>(true) != null;
            float bingBongSideSign = isBingBong ? ResolveBingBongSideSign(ScoutCamera.ResolveMainCamera()) : 1f;
            float bingBongAnimElapsed = 0f;

            GameObject tempGo = null;
            Item liveItem = null;
            bool sentNetworkFeedRing = false;
            int feedGiverId = local != null && local.photonView != null
                ? -(Mathf.Abs(local.photonView.ViewID) + 1000)
                : -999;

            try
            {
                var ctrl = GetComponent<CompanionController>();
                ctrl?.SetExpressionTimed(expressionOnStart, Mathf.Max(2.8f, holdDurationSec + 2.2f), playVfx: true, forceVfx: true);
                if (!string.IsNullOrEmpty(emoteOnStart))
                {
                    ctrl?.TriggerEmote(emoteOnStart, 0.75f, 0.85f);
                }
            }
            catch { }

            int preUses = -1;
            float preFuel = -1f;
            bool hasPreUses = false;
            bool hasPreFuel = false;

            // 1) 实例化真实《PEAK》联网原版 Item 并同步完整 ItemInstanceData
            try
            {
                if (isBingBong)
                {
                    // 连摇 BingBong 时先清理上一次尚未退场的临时展示体，杜绝半空叠出多个宾邦
                    CleanupActiveBingBongDisplay();
                }
                tempGo = SpawnHiddenTempNetworkedItem(prefab, spawnPos, spawnRot, out liveItem, keepVisibleInWorld, keepPhysics);
                if (tempGo != null && isBingBong)
                {
                    _activeBingBongTempGo = tempGo;
                    tempGo.transform.localScale = Vector3.one * 0.12f;
                }
                if (tempGo != null && liveItem != null && liveItem.photonView != null)
                {
                    ItemInstanceData syncedData = PrepareSyncedInstanceData(prefab, data);
                    hasPreUses = TryReadRemainingUses(syncedData, out preUses);
                    hasPreFuel = TryReadFuel(syncedData, out preFuel);
                    liveItem.photonView.RPC("SetItemInstanceDataRPC", RpcTarget.All, syncedData);
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Bag:NativeUse] 准备原生联网道具「{itemName}」异常: {ex.Message}");
                liveItem = null;
            }

            if (tempGo == null || liveItem == null || liveItem.photonView == null)
            {
                if (tempGo != null)
                {
                    try { PhotonNetwork.Destroy(tempGo); } catch { Destroy(tempGo); }
                }
                _isFeedingInProgress = false;
                yield break;
            }

            // 等待 1 帧让新实体完成 Awake / Start / ItemActionBase.Subscribe / ItemCooking / MagicBugle / Balloon 初始化
            yield return null;
            if (prefab != null && prefab.GetComponentInChildren<Peak.Action_RaycastSpawnSomething>(true) != null)
            {
                // 对齐原版 Action_RaycastSpawnSomething.FixedUpdate()：确保至少经历一次 FixedUpdate 刷新 raycastResult 后再触发 RunAction
                yield return new WaitForFixedUpdate();
            }

            if (liveItem == null || tempGo == null || targetChar == null || targetChar.data == null || targetChar.data.dead || !_hasItem || _prefabRef != prefab)
            {
                if (tempGo != null)
                {
                    try { PhotonNetwork.Destroy(tempGo); } catch { Destroy(tempGo); }
                }
                _isFeedingInProgress = false;
                yield break;
            }

            // 补采一次初始化后的真实初值（例如 MagicBugle.OnInstanceDataSet 或 Item.Start 补齐的默认 Fuel/ItemUses）
            if (!hasPreUses) hasPreUses = TryReadRemainingUses(liveItem.data, out preUses);
            if (!hasPreFuel) hasPreFuel = TryReadFuel(liveItem.data, out preFuel);

            // 检查是否已被烤废（ItemCooking.Wreck）或零燃料
            MagicBugle liveMagic = liveItem.GetComponentInChildren<MagicBugle>(true);
            if (liveMagic != null && liveMagic.currentFuel < Mathf.Max(0.02f, liveMagic.initialTootCost))
            {
                try { PhotonNetwork.Destroy(tempGo); } catch { Destroy(tempGo); }
                ClearSlot();
                _isFeedingInProgress = false;
                yield break;
            }

            bool executed = false;
            bool forceConsumed = keepAliveForever || liveItem.GetComponentInChildren<Action_WarpToBiome>(true) != null;

            // 2) 走原版原生喂食/主交互生命周期
            if (useFriendFeedPath)
            {
                float ringSec = showFeedRing
                    ? (liveItem.totalSecondaryUsingTime > 0.1f ? Mathf.Clamp(liveItem.totalSecondaryUsingTime, 0.55f, 1.45f) : 1.0f)
                    : 0f;

                try
                {
                    if (ringSec > 0.05f && targetChar.photonView != null)
                    {
                        try
                        {
                            liveItem.photonView.RPC("SendFeedDataRPC", RpcTarget.All, feedGiverId, targetChar.photonView.ViewID, (int)itemId, ringSec);
                            sentNetworkFeedRing = true;
                        }
                        catch { }

                        float elapsed = 0f;
                        while (elapsed < ringSec)
                        {
                            if (targetChar == null || targetChar.data == null || targetChar.data.dead || !_hasItem || _prefabRef != prefab || liveItem == null)
                                break;
                            elapsed += Time.deltaTime;
                            yield return null;
                        }
                    }
                }
                finally
                {
                    if (sentNetworkFeedRing && liveItem != null && liveItem.photonView != null)
                    {
                        try { liveItem.photonView.RPC("RemoveFeedDataRPC", RpcTarget.All, feedGiverId); } catch { }
                        sentNetworkFeedRing = false;
                    }
                }

                if (liveItem != null && targetChar != null && targetChar.data != null && !targetChar.data.dead && _hasItem && _prefabRef == prefab)
                {
                    try
                    {
                        if (local != null) liveItem.holderCharacter = local;
                        if (liveItem.TryGetComponent<Peak.IExtraFeedBehavior>(out Peak.IExtraFeedBehavior extraFeed) &&
                            local != null && local.data != null && !local.data.dead)
                        {
                            try { extraFeed.FeederAction(local, targetChar); } catch { }
                        }
                        targetChar.FeedItem(liveItem);
                        PlayItemUsedSfx(prefab, targetChar.Head);
                        executed = true;
                    }
                    catch (Exception ex)
                    {
                        _log?.LogWarning($"[Bag:NativeFeed] 调用原版 Character.FeedItem 异常: {ex.Message}");
                    }
                }

                if (executed)
                {
                    // 等待目标队友客户端回传原版 ReduceUsesRPC / Consume RPC，以读取真实剩余次数
                    float waitSync = 0f;
                    while (waitSync < 0.35f && liveItem != null)
                    {
                        bool consumedNow = liveItem.consuming || !liveItem.gameObject.activeSelf;
                        bool usesChanged = hasPreUses && TryReadRemainingUses(liveItem.data, out int curU) && curU != preUses;
                        if (consumedNow || usesChanged) break;
                        waitSync += Time.deltaTime;
                        yield return null;
                    }
                }
            }
            else
            {
                // 本地/主交互路径：直接驱动原版 CharacterItems.DoUsing() 的 StartUsePrimary -> ContinueUsePrimary -> 释放 完整链路！
                float ringSec = showFeedRing
                    ? (liveItem.usingTimePrimary > 0.1f ? Mathf.Clamp(liveItem.usingTimePrimary, 0.55f, 1.85f) : 0.75f)
                    : 0f;

                try
                {
                    liveItem.holderCharacter = local;
                    liveItem.overrideHolderCharacter = null;

                    if (ringSec > 0.05f && local != null && local.photonView != null)
                    {
                        try
                        {
                            liveItem.photonView.RPC("SendFeedDataRPC", RpcTarget.All, feedGiverId, local.photonView.ViewID, (int)itemId, ringSec);
                            sentNetworkFeedRing = true;
                        }
                        catch { }
                    }

                    // 非房主执行 Action_WarpToRandomPlayer 特殊兜底：原版 Character.WarpPlayerRPC 仅接受房主发送，
                    // 先让原生施法进度与特效跑满，再由已装 Mod 的房主权威代发 WarpPlayerRPC，确保客机传送 100% 生效！
                    Action_WarpToRandomPlayer warpToPlayerAct = liveItem.GetComponentInChildren<Action_WarpToRandomPlayer>(true);
                    bool interceptNonHostWarp =
                        warpToPlayerAct != null &&
                        PhotonSync.Instance != null &&
                        PhotonSync.Instance.IsInOnlineRoom &&
                        !PhotonNetwork.IsMasterClient &&
                        PhotonSync.Instance.IsMasterClientModded(PhotonSync.CapWarpRelay);

                    if (interceptNonHostWarp)
                    {
                        float castTime = liveItem.usingTimePrimary > 0.05f ? liveItem.usingTimePrimary : 0.75f;
                        try { liveItem.StartUsePrimary(); } catch (Exception ex) { _log?.LogWarning($"[Bag:NativeUse] StartUsePrimary 异常: {ex.Message}"); }
                        float t = 0f;
                        while (t < castTime * 0.96f && liveItem != null && local != null && !local.data.dead)
                        {
                            t += Time.deltaTime;
                            try { liveItem.ContinueUsePrimary(); } catch { break; }
                            yield return null;
                        }

                        Character destChar = PickEligibleWarpTeammate(local, warpToPlayerAct.minimumDistance);
                        if (destChar != null)
                        {
                            try
                            {
                                if (warpToPlayerAct.warpSFX != null)
                                {
                                    for (int si = 0; si < warpToPlayerAct.warpSFX.Length; si++)
                                        warpToPlayerAct.warpSFX[si]?.Play();
                                }
                            }
                            catch { }
                            PhotonSync.Instance.RequestMasterWarpPlayer(destChar.Center, poof: true);
                            Action_ReduceUses ru = liveItem.GetComponentInChildren<Action_ReduceUses>(true);
                            if (ru != null) { try { ru.RunAction(); } catch { } }
                            Action_Consume ac = liveItem.GetComponentInChildren<Action_Consume>(true);
                            if (ac != null) { try { ac.RunAction(); } catch { } }
                            executed = true;
                        }
                    }
                    else
                    {
                        // 如果无原版施法时长但开启了喂食圆环，先展示短暂圆环再瞬发原生触发
                        if (ringSec > 0.05f && liveItem.usingTimePrimary <= 0.05f)
                        {
                            float w = 0f;
                            while (w < ringSec && liveItem != null && local != null && !local.data.dead && _hasItem && _prefabRef == prefab)
                            {
                                w += Time.deltaTime;
                                yield return null;
                            }
                        }

                        if (liveItem != null && local != null && !local.data.dead && _hasItem && _prefabRef == prefab)
                        {
                            try { liveItem.StartUsePrimary(); }
                            catch (Exception ex) { _log?.LogWarning($"[Bag:NativeUse] StartUsePrimary 异常（「{itemName}」）: {ex.Message}"); }

                            if (holdDurationSec > 0.05f)
                            {
                                // 持续按住类（魔法号角 / 普通号角 / 侦察长号角）：每帧驱动 ContinueUsePrimary，
                                // 由原版 MagicBugle.UpdateToot / BugleSFX.UpdateTooting / Action_CallScoutmaster 全权处理音效、粒子、燃料与增益！
                                float held = 0f;
                                while (held < holdDurationSec && liveItem != null && local != null && !local.data.dead)
                                {
                                    if (trackWorldAnchor && !keepPhysics && tempGo != null)
                                    {
                                        Vector3 followPos = Vector3.Distance(transform.position, local.Center) <= 5.5f
                                            ? transform.position
                                            : local.Head + Vector3.up * 0.35f;
                                        tempGo.transform.position = followPos;
                                        if (liveItem.rig != null) liveItem.rig.position = followPos;
                                    }

                                    try { liveItem.ContinueUsePrimary(); }
                                    catch (Exception ex)
                                    {
                                        _log?.LogWarning($"[Bag:NativeUse] ContinueUsePrimary 异常（「{itemName}」）: {ex.Message}");
                                        break;
                                    }
                                    executed = true;

                                    if (liveItem.consuming || !liveItem.gameObject.activeSelf) break;
                                    if (liveMagic != null && liveMagic.currentFuel <= 0.02f) break;

                                    held += Time.deltaTime;
                                    yield return null;
                                }
                            }
                            else
                            {
                                // 标准施法/瞬发类：按原版 usingTimePrimary 逐帧推进 ContinueUsePrimary 直至原生 FinishCastPrimary() 完成！
                                float maxWait = Mathf.Max(3.5f, liveItem.usingTimePrimary + 1.5f);
                                float waited = 0f;
                                while (waited < maxWait && liveItem != null && local != null && !local.data.dead)
                                {
                                    if (trackWorldAnchor && !keepPhysics && tempGo != null)
                                    {
                                        if (isBingBong)
                                        {
                                            bingBongAnimElapsed += Time.deltaTime;
                                            ApplyBingBongDisplayFrame(
                                                tempGo,
                                                liveItem,
                                                ScoutCamera.ResolveMainCamera(),
                                                bingBongSideSign,
                                                bingBongAnimElapsed,
                                                popOutAlpha: 1f);
                                        }
                                        else
                                        {
                                            Vector3 followPos = local.Head + Vector3.up * 0.25f;
                                            tempGo.transform.position = followPos;
                                            if (liveItem.rig != null) liveItem.rig.position = followPos;
                                        }
                                    }

                                    try { liveItem.ContinueUsePrimary(); }
                                    catch (Exception ex)
                                    {
                                        _log?.LogWarning($"[Bag:NativeUse] ContinueUsePrimary 异常（「{itemName}」）: {ex.Message}");
                                        break;
                                    }
                                    if (liveItem.finishedCast || liveItem.consuming || !liveItem.gameObject.activeSelf)
                                    {
                                        executed = true;
                                        break;
                                    }
                                    waited += Time.deltaTime;
                                    yield return null;
                                }
                            }
                        }
                    }
                }
                finally
                {
                    if (sentNetworkFeedRing && liveItem != null && liveItem.photonView != null)
                    {
                        try { liveItem.photonView.RPC("RemoveFeedDataRPC", RpcTarget.All, feedGiverId); } catch { }
                        sentNetworkFeedRing = false;
                    }
                }

                // 等待 1 帧让原版 ReduceUsesRPC / ConsumeDelayed / MagicBugle.UpdateFuel 写完数据
                yield return null;

                // 安全结束持续按住态（绝不调用会打断玩家攀爬动作的 CancelUsePrimary -> PlaySpecificAnimation("Movement")）
                if (liveItem != null && liveItem.isUsingPrimary)
                {
                    try { liveItem.OnPrimaryCancelled?.Invoke(); } catch { }
                    liveItem.isUsingPrimary = false;
                }
            }

            // 3) 从 liveItem 读取原版写回的真实消耗与剩余次数/燃料，同步回伴侣背包（零手算猜测！）
            if (executed && _hasItem && _prefabRef == prefab)
            {
                bool nativeConsumed = forceConsumed || liveItem == null || liveItem.consuming || !liveItem.gameObject.activeSelf;
                bool dataChanged = false;

                if (!nativeConsumed && liveItem != null && liveItem.data != null)
                {
                    if (TryReadRemainingUses(liveItem.data, out int postUses))
                    {
                        if (hasPreUses && postUses != preUses) dataChanged = true;
                        if (postUses <= 0)
                        {
                            Action_ReduceUses ru = prefab.GetComponentInChildren<Action_ReduceUses>(true);
                            if (ru == null || ru.consumeOnFullyUsed || hasConsume)
                            {
                                nativeConsumed = true;
                            }
                        }
                    }

                    if (liveMagic != null && TryReadFuel(liveItem.data, out float postFuel))
                    {
                        if (!hasPreFuel || Mathf.Abs(postFuel - preFuel) > 0.005f) dataChanged = true;
                        if (postFuel <= 0.05f) nativeConsumed = true;
                    }
                }

                // 远端喂食场景若高延迟导致 ReduceUsesRPC 尚未回传，再按预制体原生 Action 兜底核对一次
                if (useFriendFeedPath && !nativeConsumed && !dataChanged)
                {
                    if (hasConsume && !hasReduceUses)
                    {
                        nativeConsumed = true;
                    }
                    else if (hasReduceUses)
                    {
                        nativeConsumed = ConsumeOneUseOrClear(prefab, _itemData);
                        dataChanged = !nativeConsumed;
                    }
                }

                string who = role == "player" ? "玩家" : $"队友 {targetChar.characterName}";
                if (nativeConsumed)
                {
                    ClearSlot();
                    _log?.LogInfo($"[Bag:NativeUse] 已按原版原生方式对{who}完成使用「{itemName}」（已消耗）");
                }
                else if (dataChanged && liveItem != null && liveItem.data != null)
                {
                    _itemData = liveItem.data.Copy();
                    CommitPartialUseChange();
                    _log?.LogInfo($"[Bag:NativeUse] 已按原版原生方式对{who}使用「{itemName}」（剩余次数={_cachedInfo?.UsesRemaining}，燃料={_cachedInfo?.Fuel:0.##}）");
                }
                else
                {
                    // 无次数限制 / 可反复使用的原版道具（如普通号角、BingBong、可重复切换道具）保留在伴侣背包
                    _log?.LogInfo($"[Bag:NativeUse] 已按原版原生方式对{who}触发「{itemName}」（可重复使用，保留在背包）");
                }
            }

            _isFeedingInProgress = false;

            if (!keepAliveForever && tempGo != null)
            {
                if (isBingBong)
                {
                    _activeBingBongTempGo = tempGo;
                    _activeBingBongCleanupRoutine = StartCoroutine(
                        TrackAndCleanupTempItemRoutine(tempGo, postCleanupDelaySec, bingBongSideSign, bingBongAnimElapsed));
                }
                else
                {
                    StartCoroutine(CleanupTempNetworkedObjectDelayed(tempGo, postCleanupDelaySec));
                }
            }
        }

        private float ResolveBingBongSideSign(Camera cam)
        {
            if (cam == null) return 1f;
            Vector3 camRight = Vector3.ProjectOnPlane(cam.transform.right, Vector3.up);
            if (camRight.sqrMagnitude < 0.0004f) return 1f;
            camRight.Normalize();
            // 锁定在伴侣靠屏幕内侧的一旁（只在出场瞬间判定一次，避免玩家微动视角导致左右来回跳变）
            float sideDot = Vector3.Dot(transform.position - cam.transform.position, camRight);
            return sideDot <= 0f ? 1f : -1f;
        }

        private void ComputeBingBongDisplayPose(Camera cam, float sideSign, out Vector3 pos, out Quaternion rot)
        {
            Vector3 compPos = transform.position;
            Vector3 camRight = Vector3.right;
            Vector3 camFwd = Vector3.forward;

            if (cam != null)
            {
                camRight = Vector3.ProjectOnPlane(cam.transform.right, Vector3.up);
                if (camRight.sqrMagnitude < 0.0004f) camRight = Vector3.right;
                camRight.Normalize();

                camFwd = Vector3.ProjectOnPlane(cam.transform.forward, Vector3.up);
                if (camFwd.sqrMagnitude < 0.0004f) camFwd = Vector3.forward;
                camFwd.Normalize();
            }

            pos = compPos + camRight * (sideSign * 0.46f) + camFwd * 0.14f + Vector3.up * -0.04f;

            // 原版 BingBong 模型的正面（眼睛与说话张嘴的 BingBongMouth）朝向本地 -Z，
            // 因此需以 -toCam 构造朝向，使宾邦正脸面向玩家（而不是背对玩家）！
            Vector3 toCam = cam != null ? (cam.transform.position - pos) : -camFwd;
            toCam.y = 0f;
            rot = toCam.sqrMagnitude > 0.001f
                ? Quaternion.LookRotation(-toCam.normalized, Vector3.up)
                : Quaternion.identity;
        }

        private void ApplyBingBongDisplayFrame(
            GameObject tempGo,
            Item bbItem,
            Camera cam,
            float sideSign,
            float elapsedSec,
            float popOutAlpha)
        {
            const float targetScale = 0.72f;
            const float popInSec = 0.16f;

            ComputeBingBongDisplayPose(cam, sideSign, out Vector3 basePos, out Quaternion baseRot);

            float bobY = Mathf.Sin(elapsedSec * 4.4f) * 0.022f;
            float shakeRoll = elapsedSec < 0.48f ? Mathf.Sin(elapsedSec * 30f) * 8.5f * (1f - elapsedSec / 0.48f) : 0f;
            Vector3 pos = basePos + Vector3.up * bobY;
            Quaternion rot = baseRot * Quaternion.Euler(0f, 0f, shakeRoll);

            float scaleFactor = targetScale;
            if (elapsedSec < popInSec)
            {
                float u = Mathf.Clamp01(elapsedSec / popInSec);
                float eased = 1f - (1f - u) * (1f - u);
                scaleFactor = Mathf.Lerp(0.12f, targetScale, eased);
            }
            if (popOutAlpha < 1f)
            {
                float u = Mathf.Clamp01(popOutAlpha);
                scaleFactor = Mathf.Lerp(0.05f, scaleFactor, u * u);
            }

            tempGo.transform.SetPositionAndRotation(pos, rot);
            tempGo.transform.localScale = Vector3.one * scaleFactor;
            if (bbItem != null && bbItem.rig != null)
            {
                bbItem.rig.position = pos;
                bbItem.rig.rotation = rot;
            }
        }

        private void CleanupActiveBingBongDisplay()
        {
            if (_activeBingBongCleanupRoutine != null)
            {
                try { StopCoroutine(_activeBingBongCleanupRoutine); } catch { }
                _activeBingBongCleanupRoutine = null;
            }
            if (_activeBingBongTempGo != null)
            {
                GameObject go = _activeBingBongTempGo;
                _activeBingBongTempGo = null;
                DestroyTempNetworkedObjectImmediate(go);
            }
        }

        private static void DestroyTempNetworkedObjectImmediate(GameObject go)
        {
            if (go == null) return;
            try
            {
                PhotonView pv = go.GetComponent<PhotonView>();
                if (pv != null && pv.IsMine && PhotonNetwork.InRoom) PhotonNetwork.Destroy(go);
                else Destroy(go);
            }
            catch
            {
                try { Destroy(go); } catch { }
            }
        }

        private IEnumerator TrackAndCleanupTempItemRoutine(
            GameObject tempGo,
            float fallbackDurationSec,
            float sideSign,
            float initialElapsedSec)
        {
            const float minBeforeFinishCheckSec = 1.65f; // 原版 AskRoutine 先摇晃 0.5s + 停顿 0.5s 后才开嗓，字幕再延迟 0.19s
            const float holdAfterDoneSec = 0.28f;
            const float popOutSec = 0.18f;
            const float maxTotalSec = 6.5f;

            float t = Mathf.Max(0f, initialElapsedSec);
            float silentElapsed = 0f;
            float popOutElapsed = -1f;
            Item bbItem = tempGo != null ? tempGo.GetComponent<Item>() : null;
            Action_AskBingBong bbAsk = tempGo != null ? tempGo.GetComponentInChildren<Action_AskBingBong>(true) : null;

            while (tempGo != null)
            {
                float dt = Time.deltaTime;
                t += dt;

                if (popOutElapsed < 0f)
                {
                    bool shouldExit = false;
                    if (t >= maxTotalSec)
                    {
                        shouldExit = true;
                    }
                    else if (bbAsk == null)
                    {
                        shouldExit = t >= Mathf.Max(2.2f, fallbackDurationSec);
                    }
                    else if (t >= minBeforeFinishCheckSec)
                    {
                        bool audioPlaying = bbAsk.source != null && bbAsk.source.isPlaying;
                        bool subtitleShowing = bbAsk.subtitles != null && bbAsk.subtitles.gameObject.activeSelf;
                        if (audioPlaying || subtitleShowing)
                        {
                            silentElapsed = 0f;
                        }
                        else
                        {
                            silentElapsed += dt;
                            if (silentElapsed >= holdAfterDoneSec)
                                shouldExit = true;
                        }
                    }

                    if (shouldExit)
                    {
                        popOutElapsed = 0f;
                    }
                }
                else
                {
                    popOutElapsed += dt;
                    if (popOutElapsed >= popOutSec)
                        break;
                }

                float popOutAlpha = popOutElapsed >= 0f
                    ? Mathf.Clamp01(1f - popOutElapsed / popOutSec)
                    : 1f;

                ApplyBingBongDisplayFrame(
                    tempGo,
                    bbItem,
                    ScoutCamera.ResolveMainCamera(),
                    sideSign,
                    t,
                    popOutAlpha);
                yield return null;
            }

            if (_activeBingBongTempGo == tempGo)
            {
                _activeBingBongTempGo = null;
                _activeBingBongCleanupRoutine = null;
            }
            DestroyTempNetworkedObjectImmediate(tempGo);
        }

        private static Character PickEligibleWarpTeammate(Character local, float minDistance)
        {
            var candidates = new System.Collections.Generic.List<Character>();
            var all = Character.AllCharacters;
            if (all != null)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    Character c = all[i];
                    if (c == null || c == local || c.isBot || c.isScoutmaster || c.data == null || c.data.dead) continue;
                    if (Vector3.Distance(local.Center, c.Center) > minDistance)
                        candidates.Add(c);
                }
            }
            if (candidates.Count == 0) return null;
            return candidates[UnityEngine.Random.Range(0, candidates.Count)];
        }

        private IEnumerator CleanupTempNetworkedObjectDelayed(GameObject tempGo, float delaySec)
        {
            yield return new WaitForSeconds(delaySec);
            if (tempGo != null)
            {
                try
                {
                    PhotonView pv = tempGo.GetComponent<PhotonView>();
                    if (pv != null && pv.IsMine) PhotonNetwork.Destroy(tempGo);
                    else Destroy(tempGo);
                }
                catch
                {
                    try { Destroy(tempGo); } catch { }
                }
            }
        }

        private static void PlayItemUsedSfx(Item prefab, Vector3 pos)
        {
            if (prefab == null) return;
            try
            {
                ItemUseFeedback fb = prefab.GetComponentInChildren<ItemUseFeedback>(true);
                if (fb != null && fb.sfxUsed != null)
                {
                    fb.sfxUsed.Play(pos);
                }
            }
            catch { }
        }

        private bool TryDeployNetworkedPiton(Item prefab, Character local, Vector3 pos, Vector3 normal, out string message)
        {
            try
            {
                ClimbingSpikeComponent spike = prefab.GetComponentInChildren<ClimbingSpikeComponent>(true);
                if (spike == null || spike.hammeredVersionPrefab == null)
                {
                    message = Loc.T("未在岩钉预制体上找到可钉入版本。", "Hammered piton prefab not found.");
                    return false;
                }

                Vector3 n = normal.sqrMagnitude > 0.001f ? normal.normalized : Vector3.forward;
                Vector3 faceDir;
                if (Mathf.Abs(Vector3.Dot(n, Vector3.up)) > 0.90f)
                {
                    // 近水平表面防 LookRotation(-Vector3.up, Vector3.up) 万向节退化导致岩钉打歪、手部挂点钻入岩石
                    faceDir = (local != null && local.data != null && local.data.lookDirection_Flat.sqrMagnitude > 0.001f)
                        ? local.data.lookDirection_Flat.normalized
                        : Vector3.forward;
                }
                else
                {
                    faceDir = -n;
                }
                Quaternion rot = Quaternion.LookRotation(faceDir, Vector3.up);
                Vector3 safePos = pos + n * 0.02f;

                // 联机非房主 + 已装 Mod 房主：交由房主权威 InstantiateItemRoom（防野房警告/掉线消失）
                if (ShouldUseMasterItemRelay() &&
                    PhotonSync.Instance.RequestMasterSpawnItem(
                        MasterItemRelay.SpawnModePiton,
                        prefab.itemID,
                        spike.hammeredVersionPrefab.name,
                        null,
                        safePos,
                        rot,
                        Vector3.zero,
                        Vector3.zero))
                {
                    _log?.LogInfo($"[Bag:Piton] 已请求房主钉入房间岩钉 @ {safePos}");
                    message = Loc.F("{0}已在目标岩壁钉好一枚攀爬岩钉！", "{0} hammered a climbable piton into the cliff!", Loc.Name);
                    return true;
                }

                GameObject spawned = PhotonNetwork.InstantiateItemRoom(spike.hammeredVersionPrefab.name, safePos, rot, false);
                if (spawned == null && PhotonSync.Instance != null && PhotonSync.Instance.IsInOnlineRoom && !PhotonNetwork.IsMasterClient)
                {
                    // 野房非房主兜底：若 InstantiateItemRoom 受限返回 null，改用 PhotonNetwork.Instantiate 防止无声失败
                    try { spawned = PhotonNetwork.Instantiate(spike.hammeredVersionPrefab.name, safePos, rot); } catch { }
                }
                if (spawned == null)
                {
                    message = Loc.T("联网生成岩钉失败。", "Failed to spawn networked piton.");
                    return false;
                }

                PlayItemUsedSfx(prefab, safePos);

                try
                {
                    if (GameUtils.instance != null)
                        IncrementPermanentItemsPlacedMethod?.Invoke(GameUtils.instance, null);
                }
                catch { }

                _log?.LogInfo($"[Bag:Piton] 已钉入岩钉 @ {safePos}");
                message = Loc.F("{0}已在目标岩壁钉好一枚攀爬岩钉！", "{0} hammered a climbable piton into the cliff!", Loc.Name);
                return true;
            }
            catch (Exception ex)
            {
                message = Loc.F("部署岩钉异常：{0}", "Piton deploy error: {0}", ex.Message);
                return false;
            }
        }

        private bool TryDeployNetworkedVine(Item prefab, ItemInstanceData data, Character local, Vector3 endPos, out bool consumedAll, out string message)
        {
            consumedAll = true;
            try
            {
                VineShooter shooter = prefab.GetComponentInChildren<VineShooter>(true);
                if (shooter == null || shooter.vinePrefab == null)
                {
                    message = Loc.T("未在发射器上找到藤蔓/链条预制体。", "Vine/chain prefab not found.");
                    return false;
                }

                JungleVine vineTemplate = shooter.vinePrefab.GetComponent<JungleVine>();
                if (vineTemplate == null)
                {
                    message = Loc.T("藤蔓/链条组件不可用。", "JungleVine component unavailable.");
                    return false;
                }

                int mask = HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap);
                Vector3 startPos = local != null ? local.Head + Vector3.up * 0.2f : transform.position;
                bool hasNearFooting = local != null && local.data != null && local.data.isGrounded;
                if (local != null)
                {
                    Vector3 flatLook = local.data != null && local.data.lookDirection_Flat.sqrMagnitude > 0.001f
                        ? local.data.lookDirection_Flat.normalized
                        : Vector3.forward;
                    if (Physics.Raycast(local.Head + flatLook, Vector3.down, out RaycastHit downHit, 4.0f, mask, QueryTriggerInteraction.Ignore))
                    {
                        startPos = downHit.point + Vector3.up * 1.5f;
                        hasNearFooting = true;
                    }
                    else if (Physics.Raycast(local.Center + Vector3.up * 0.2f, Vector3.down, out RaycastHit underHit, 4.0f, mask, QueryTriggerInteraction.Ignore))
                    {
                        startPos = underHit.point + Vector3.up * 1.5f;
                        hasNearFooting = true;
                    }
                }

                // 对齐原版 VineShooter.WillAttach：玩家纯悬空且脚下 4m 无任何落脚地面时禁止把近端钉在半空！
                if (!hasNearFooting)
                {
                    message = Loc.T(
                        "你当前悬空且脚下没有稳固地面，无法锚定藤蔓/链桥近端（请先站稳岩台或地面再发射）。",
                        "No solid footing beneath you to anchor the near end of the vine/chain bridge — stand on solid ground first.");
                    return false;
                }

                float maxLen = shooter.maxLength > 2f ? shooter.maxLength : 35f;
                float rawDist = Vector3.Distance(startPos, endPos);
                if (rawDist < 2.5f)
                {
                    message = Loc.T("目标点距离你太近（< 2.5m），请瞄准或标记更远的对面岩壁再架设藤蔓/链桥。", "Target is too close (< 2.5m); aim at or ping a farther wall to build a vine/chain bridge.");
                    return false;
                }
                if (rawDist > maxLen)
                {
                    // 严禁把超距目标强行截断到半空坐标导致“空放悬空桥”！
                    message = Loc.F(
                        "目标岩壁距离约 {0:0.#}m，超过藤蔓/链条发射器最大射程（{1:0.#}m），请靠近一些再架设。",
                        "Target wall is ~{0:0.#}m away, beyond Vine/Chain Launcher range ({1:0.#}m). Move closer first.",
                        rawDist,
                        maxLen);
                    return false;
                }

                // 严格对齐原版 VineShooter.WillAttach(82-90)：限制仰俯角在 [-44°, +30°]，杜绝过陡角度导致 Shader 弯曲网格与 50 节胶囊碰撞体错位！
                float slopeDot = Vector3.Dot(Vector3.up, (endPos - startPos).normalized);
                if (slopeDot > 0.5f || slopeDot < -0.7f)
                {
                    message = Loc.T("目标角度过陡（超出原版藤蔓/链桥可架设倾角），请标记较平缓的对面岩壁再试。", "Target angle is too steep for a vine/chain bridge; ping a flatter wall across.");
                    return false;
                }

                Vector2 downRange = new Vector2(vineTemplate.minDown, vineTemplate.maxDown);
                float minSafeHang = Mathf.Max(0.35f, downRange.x * 0.25f);
                bool foundPath = false;
                float chosenHang = -Mathf.Lerp(downRange.x, downRange.y, 0.5f);
                Vector3 midPoint = Vector3.Lerp(startPos, endPos, 0.5f);

                for (int i = 0; i < 10; i++)
                {
                    float t = i / 9f;
                    float hang = -Mathf.Lerp(Mathf.Lerp(downRange.x, downRange.y, 0.5f), minSafeHang, t);
                    if (JungleVine.CheckVinePath(startPos, endPos, hang, out Vector3 candidateMid, 0f))
                    {
                        chosenHang = hang;
                        midPoint = candidateMid;
                        foundPath = true;
                        break;
                    }
                }

                if (!foundPath)
                {
                    message = Loc.T("两点之间被地形阻挡，无法架设藤蔓/链桥（请换一个开阔角度再试）。", "Path blocked by terrain; cannot build vine/chain bridge here.");
                    return false;
                }

                if (ShouldUseMasterItemRelay() &&
                    PhotonSync.Instance.RequestMasterSpawnItem(
                        MasterItemRelay.SpawnModeVineBridge,
                        prefab.itemID,
                        shooter.vinePrefab.name,
                        null,
                        startPos,
                        Quaternion.identity,
                        endPos,
                        midPoint,
                        floatParam1: chosenHang))
                {
                    consumedAll = ConsumeOneUseOrClear(prefab, data);
                    _log?.LogInfo($"[Bag:Vine] 已请求房主架设房间藤蔓/链桥：{startPos} -> {endPos}");
                    message = Loc.F("{0}已从你身边向标记点架起了一条可攀爬藤蔓/链桥！", "{0} built a climbable vine/chain bridge to the marked spot!", Loc.Name);
                    return true;
                }

                GameObject go = PhotonNetwork.IsMasterClient
                    ? PhotonNetwork.InstantiateRoomObject(shooter.vinePrefab.name, startPos, Quaternion.identity)
                    : PhotonNetwork.Instantiate(shooter.vinePrefab.name, startPos, Quaternion.identity);
                JungleVine vine = go != null ? go.GetComponent<JungleVine>() : null;
                if (vine == null)
                {
                    message = Loc.T("联网生成藤蔓/链桥失败。", "Failed to instantiate vine/chain bridge.");
                    return false;
                }

                vine.photonView.RPC("ForceBuildVine_RPC", RpcTarget.AllBuffered, startPos, endPos, chosenHang, midPoint);
                try
                {
                    if (GameUtils.instance != null)
                        IncrementPermanentItemsPlacedMethod?.Invoke(GameUtils.instance, null);
                }
                catch { }

                consumedAll = ConsumeOneUseOrClear(prefab, data);

                _log?.LogInfo($"[Bag:Vine] 已架设藤蔓/链桥：{startPos} -> {endPos}");
                message = Loc.F("{0}已从你身边向标记点架起了一条可攀爬藤蔓/链桥！", "{0} built a climbable vine/chain bridge to the marked spot!", Loc.Name);
                return true;
            }
            catch (Exception ex)
            {
                message = Loc.F("架设藤蔓/链桥异常：{0}", "Vine bridge error: {0}", ex.Message);
                return false;
            }
        }

        private bool TryDeployNetworkedMagicBean(Item prefab, ItemInstanceData data, Vector3 targetPos, Vector3 normal, out string message)
        {
            try
            {
                Vector3 up = normal.sqrMagnitude > 0.001f ? normal.normalized : Vector3.up;
                string cleanName = prefab.name.Replace("(Clone)", "").Trim();
                int terrainMask = HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap);

                // 防顶板穿模：若落点上方紧贴挑檐/洞顶，收紧起投偏移高度，避免魔豆直接出生在岩石内部穿透地图空放
                float SafeSpawnOffset(float desired)
                {
                    if (Physics.Raycast(targetPos + up * 0.05f, up, out RaycastHit ceilHit, desired + 0.16f, terrainMask, QueryTriggerInteraction.Ignore))
                    {
                        return Mathf.Clamp(ceilHit.distance - 0.12f, 0.14f, desired);
                    }
                    return desired;
                }

                // 1) 联机非房主 + 已装 Mod 房主：由房主权威生成房间魔豆并写入 Used 标记（MagicBean.Update 要求 IsMine && IsMasterClient）
                if (ShouldUseMasterItemRelay() &&
                    PhotonSync.Instance.RequestMasterSpawnItem(
                        MasterItemRelay.SpawnModeMagicBean,
                        prefab.itemID,
                        cleanName,
                        data,
                        targetPos + up * SafeSpawnOffset(0.55f),
                        Quaternion.identity,
                        up,
                        Vector3.zero))
                {
                    _log?.LogInfo($"[Bag:MagicBean] 已请求房主投下魔豆 @ {targetPos}");
                    message = Loc.F("{0}已向目标位置种下魔豆！", "{0} planted the Magic Bean at the marked spot!", Loc.Name);
                    return true;
                }

                // 2) 房主 / 离线 / 野房非房主：准备 DataEntryKey.Used=true 并通过 SetItemInstanceDataRPC(AllBuffered) 同步给全房
                ItemInstanceData beanData = data != null ? data.Copy() : new ItemInstanceData(Guid.NewGuid());
                if (!beanData.TryGetDataEntry(DataEntryKey.Used, out OptionableBoolItemData thrownEntry) || thrownEntry == null)
                {
                    thrownEntry = beanData.RegisterNewEntry<OptionableBoolItemData>(DataEntryKey.Used);
                }
                if (thrownEntry != null)
                {
                    thrownEntry.HasData = true;
                    thrownEntry.Value = true;
                }

                bool isUnmoddedNonHost = PhotonSync.Instance != null && PhotonSync.Instance.IsInOnlineRoom && !PhotonNetwork.IsMasterClient;
                // 野房非房主抬高起投点并适当降速（约 0.25s 落地），保证高延迟下 TransferOwnership(MasterClient) 在触地前送达房主触发原版发芽！
                float spawnOffset = SafeSpawnOffset(isUnmoddedNonHost ? 0.95f : 0.55f);
                Vector3 spawnPos = targetPos + up * spawnOffset;
                if (!TrySpawnWorldItemLocalDirect(prefab, beanData, spawnPos, out Item item, out string err, scheduleHandoverToMaster: false))
                {
                    message = Loc.F("联网生成魔豆失败：{0}", "Failed to spawn Magic Bean: {0}", err);
                    return false;
                }

                if (item != null)
                {
                    if (item.rig != null)
                    {
                        item.rig.isKinematic = false;
                        item.rig.linearVelocity = -up * (isUnmoddedNonHost ? 3.8f : 6.5f);
                    }
                    MasterItemRelay.ForceSyncItemPhysics(item, 12);
                    if (isUnmoddedNonHost && item.photonView != null && PhotonNetwork.MasterClient != null)
                    {
                        try { item.photonView.TransferOwnership(PhotonNetwork.MasterClient); } catch { }
                    }
                }

                _log?.LogInfo($"[Bag:MagicBean] 已向目标点投下魔豆 @ {targetPos} (unmoddedNonHost={isUnmoddedNonHost})");
                message = Loc.F("{0}已向目标位置种下魔豆！", "{0} planted the Magic Bean at the marked spot!", Loc.Name);
                return true;
            }
            catch (Exception ex)
            {
                message = Loc.F("种下魔豆异常：{0}", "Magic Bean error: {0}", ex.Message);
                return false;
            }
        }

        private bool TryDeployNetworkedFlare(Item prefab, ItemInstanceData data, Vector3 pos, out string message)
        {
            try
            {
                Color flareColor = Color.red;
                Character local = Character.localCharacter;
                if (local != null && local.refs != null && local.refs.customization != null)
                {
                    flareColor = local.refs.customization.PlayerColor;
                    flareColor.a = 1f;
                }

                string cleanName = prefab.name.Replace("(Clone)", "").Trim();

                // 1) 联机非房主 + 已装 Mod 房主：由房主权威生成房间信号弹并在下一帧调用原版 Action_Flare / Flare.LightFlare()
                if (ShouldUseMasterItemRelay() &&
                    PhotonSync.Instance.RequestMasterSpawnItem(
                        MasterItemRelay.SpawnModeFlare,
                        prefab.itemID,
                        cleanName,
                        data,
                        pos,
                        Quaternion.identity,
                        new Vector3(flareColor.r, flareColor.g, flareColor.b),
                        Vector3.zero))
                {
                    _log?.LogInfo($"[Bag:Flare] 已请求房主原生点燃并投放信号弹 @ {pos}");
                    message = Loc.F("{0}已点燃信号弹并投放到目标位置！", "{0} lit and dropped the Flare!", Loc.Name);
                    return true;
                }

                // 2) 房主 / 离线 / 野房非房主：生成真实世界信号弹并在下一帧走原版 Action_Flare.RunAction() -> Flare.LightFlare()
                if (!TrySpawnWorldItemLocalDirect(prefab, data, pos, out Item item, out string err, scheduleHandoverToMaster: true, handoverDelaySec: 0.20f))
                {
                    message = Loc.F("联网生成信号弹失败：{0}", "Failed to spawn Flare: {0}", err);
                    return false;
                }

                if (item != null)
                {
                    StartCoroutine(IgniteLocalFlareNativeNextFrameRoutine(item, local, flareColor, pos));
                }

                _log?.LogInfo($"[Bag:Flare] 已原生点燃并投放信号弹 @ {pos}");
                message = Loc.F("{0}已点燃信号弹并投放到目标位置！", "{0} lit and dropped the Flare!", Loc.Name);
                return true;
            }
            catch (Exception ex)
            {
                message = Loc.F("点燃信号弹异常：{0}", "Flare error: {0}", ex.Message);
                return false;
            }
        }

        private IEnumerator IgniteLocalFlareNativeNextFrameRoutine(Item item, Character local, Color fallbackColor, Vector3 pos)
        {
            yield return null;
            if (item == null) yield break;
            try
            {
                Character prevHolder = item.holderCharacter;
                if (local != null) item.holderCharacter = local;

                Action_Flare flareAction = item.GetComponentInChildren<Action_Flare>(true);
                Flare flare = item.GetComponentInChildren<Flare>(true);
                if (flareAction != null)
                {
                    flareAction.RunAction();
                }
                else if (flare != null)
                {
                    flare.LightFlare();
                }

                if (flare != null)
                {
                    if (local == null)
                    {
                        flare.flareColor = fallbackColor;
                        flare.GetData<ColorItemData>(DataEntryKey.Color).Value = fallbackColor;
                    }
                    MasterItemRelay.TrySummonPeakHelicopterSafe(flare, pos);
                }

                PlayItemUsedSfx(item, item.transform.position);
                item.holderCharacter = prevHolder;
            }
            catch { }
        }

        private bool TryDeployNetworkedConstructable(Item prefab, Character local, string targetSpecifier, Vector3 pos, Vector3 normal, out string message)
        {
            try
            {
                // 1) 童子军雕像（ScoutEffigy）：按原版 ScoutEffigy.FinishConstruction 复活一名阵亡/彻底昏迷的队友！
                ScoutEffigy effigy = prefab.GetComponentInChildren<ScoutEffigy>(true);
                if (effigy != null)
                {
                    var revivable = new System.Collections.Generic.List<Character>();
                    var allChars = PlayerHandler.GetAllPlayerCharacters();
                    if (allChars == null) allChars = Character.AllCharacters;
                    if (allChars != null)
                    {
                        for (int i = 0; i < allChars.Count; i++)
                        {
                            Character c = allChars[i];
                            if (c == null || c.isBot || c.isScoutmaster || c.data == null) continue;
                            if (c.data.dead || c.data.fullyPassedOut)
                            {
                                revivable.Add(c);
                            }
                        }
                    }

                    if (revivable.Count == 0)
                    {
                        message = Loc.T(
                            "当前没有阵亡或彻底昏迷的队友需要复活，未消耗童子军雕像。",
                            "No dead or fully passed-out teammate to revive; Scout Effigy was not consumed.");
                        return false;
                    }

                    Character chosen = null;
                    if (!string.IsNullOrWhiteSpace(targetSpecifier))
                    {
                        Character named = ItemInspector.ResolveTargetCharacter(targetSpecifier, out _);
                        if (named != null && revivable.Contains(named)) chosen = named;
                    }
                    if (chosen == null)
                    {
                        chosen = revivable[UnityEngine.Random.Range(0, revivable.Count)];
                    }

                    Vector3 revivePos = pos + Vector3.up * 1.0f;
                    if (chosen.photonView != null)
                    {
                        chosen.photonView.RPC("RPCA_ReviveAtPosition", RpcTarget.All, revivePos, false, -1);
                    }
                    PlayItemUsedSfx(prefab, revivePos);
                    try
                    {
                        Singleton<AchievementManager>.Instance?.AddToRunBasedInt(RUNBASEDVALUETYPE.ScoutsResurrected, 1);
                        if (GameUtils.instance != null)
                            IncrementPermanentItemsPlacedMethod?.Invoke(GameUtils.instance, null);
                    }
                    catch { }

                    _log?.LogInfo($"[Bag:ScoutEffigy] 已按原版复活队友 {chosen.characterName} @ {revivePos}");
                    message = Loc.F(
                        "{0}放下了童子军雕像，将队友「{1}」当场复活了！",
                        "{0} placed the Scout Effigy and revived '{1}'!",
                        Loc.Name,
                        chosen.characterName);
                    return true;
                }

                Constructable constructable = prefab.GetComponentInChildren<Constructable>(true);
                if (constructable == null || constructable.constructedPrefab == null)
                {
                    message = Loc.T("该装置缺少可放置的预制体。", "Constructable prefab not found.");
                    return false;
                }

                Vector3 up = constructable.angleToNormal && normal.sqrMagnitude > 0.001f ? normal.normalized : Vector3.up;
                // 严格对齐原版 Constructable.cs:111-120：以玩家/相机朝向投影到表面切平面，不再死朝世界正北
                Camera cam = ScoutCamera.ResolveMainCamera();
                Vector3 rawLook = (local != null && local.data != null && local.data.lookDirection.sqrMagnitude > 0.001f)
                    ? local.data.lookDirection.normalized
                    : (cam != null ? cam.transform.forward : Vector3.forward);
                Vector3 fwd = Vector3.ProjectOnPlane(rawLook, up);
                if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.ProjectOnPlane(Vector3.forward, up);
                if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.ProjectOnPlane(Vector3.right, up);
                Quaternion rot = Quaternion.LookRotation(fwd.normalized, up);

                GameObject built = null;
                if (constructable.constructedPrefab.GetComponent<PhotonView>() != null)
                {
                    bool isCheckpoint = constructable.constructedPrefab.GetComponent<CheckpointFlag>() != null;
                    // CheckpointFlag 必须由放置者本机持有所有权（Character.TryCheckpoint 在本机调 flag.DestroySelf -> PhotonNetwork.Destroy），
                    // 不可由房主 InstantiateRoomObject 代建！其余公共设施（便携炉/大炮等）走房主 RoomObject 确保掉线不消失。
                    if (!isCheckpoint && ShouldUseMasterItemRelay() &&
                        PhotonSync.Instance.RequestMasterSpawnItem(
                            MasterItemRelay.SpawnModeConstructableWithPV,
                            prefab.itemID,
                            constructable.constructedPrefab.name,
                            null,
                            pos,
                            rot,
                            Vector3.zero,
                            Vector3.zero,
                            boolParam1: false))
                    {
                        _log?.LogInfo($"[Bag:Constructable] 已请求房主部署房间装置 {constructable.constructedPrefab.name} @ {pos}");
                        message = Loc.F("{0}已在目标位置放好了「{1}」！", "{0} placed '{1}' at the target spot!", Loc.Name, _cachedInfo?.Name ?? constructable.constructedPrefab.name);
                        return true;
                    }

                    built = (!isCheckpoint && PhotonNetwork.IsMasterClient)
                        ? PhotonNetwork.InstantiateRoomObject(constructable.constructedPrefab.name, pos, rot)
                        : PhotonNetwork.Instantiate(constructable.constructedPrefab.name, pos, rot);
                }
                else if (PhotonSync.Instance != null && PhotonSync.Instance.IsInOnlineRoom)
                {
                    // 无 PhotonView 的原版装置（如架子菇 / 便携炉等）：严格对齐原版 Constructable.FinishConstruction，
                    // 通过高空隐藏临时 Item 广播 CreatePrefabRPC(RpcTarget.AllBuffered) 让全体联机玩家（含未装 Mod 队友）同步可见且可踩！
                    StartCoroutine(DeployLocalConstructableNetworkedRoutine(prefab, pos, rot));
                    try
                    {
                        if (GameUtils.instance != null)
                            IncrementPermanentItemsPlacedMethod?.Invoke(GameUtils.instance, null);
                    }
                    catch { }
                    _log?.LogInfo($"[Bag:Constructable] 已通过 CreatePrefabRPC 联机部署无PV装置 {constructable.constructedPrefab.name} @ {pos}");
                    message = Loc.F("{0}已在目标位置放好了「{1}」！", "{0} placed '{1}' at the target spot!", Loc.Name, _cachedInfo?.Name ?? constructable.constructedPrefab.name);
                    return true;
                }
                else
                {
                    built = Instantiate(constructable.constructedPrefab, pos, rot);
                }

                if (built == null)
                {
                    message = Loc.T("放置装置失败。", "Failed to place constructable.");
                    return false;
                }

                // 2) 复活检查点旗帜（CheckpointConstructable）：按原版 FinishConstruction 调用 CheckpointFlag.Initialize(local) 绑定玩家！
                if (built.TryGetComponent<CheckpointFlag>(out CheckpointFlag flag) && local != null)
                {
                    try { flag.Initialize(local); } catch { }
                    _log?.LogInfo($"[Bag:CheckpointFlag] 已为玩家 {local.characterName} 绑定检查点复活旗 @ {pos}");
                }

                try
                {
                    if (GameUtils.instance != null)
                        IncrementPermanentItemsPlacedMethod?.Invoke(GameUtils.instance, null);
                }
                catch { }

                _log?.LogInfo($"[Bag:Constructable] 已部署装置 {constructable.constructedPrefab.name} @ {pos}");
                message = Loc.F("{0}已在目标位置放好了「{1}」！", "{0} placed '{1}' at the target spot!", Loc.Name, _cachedInfo?.Name ?? constructable.constructedPrefab.name);
                return true;
            }
            catch (Exception ex)
            {
                message = Loc.F("放置装置异常：{0}", "Constructable error: {0}", ex.Message);
                return false;
            }
        }

        private IEnumerator DeployLocalConstructableNetworkedRoutine(Item prefab, Vector3 pos, Quaternion rot)
        {
            GameObject tempGo = null;
            bool rpcSent = false;
            try
            {
                tempGo = SpawnHiddenTempNetworkedItem(prefab, pos + Vector3.up * 220f, Quaternion.identity, out _);
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Bag:Constructable] 实例化无PV装置临时载体异常: {ex.Message}");
            }

            yield return null;

            try
            {
                if (tempGo != null)
                {
                    Constructable tempCon = tempGo.GetComponentInChildren<Constructable>(true);
                    if (tempCon != null && tempCon.photonView != null)
                    {
                        tempCon.photonView.RPC("CreatePrefabRPC", RpcTarget.AllBuffered, pos, rot);
                        rpcSent = true;
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Bag:Constructable] CreatePrefabRPC 发送异常: {ex.Message}");
            }

            if (!rpcSent)
            {
                try
                {
                    Constructable c = prefab != null ? prefab.GetComponentInChildren<Constructable>(true) : null;
                    if (c != null && c.constructedPrefab != null)
                        Instantiate(c.constructedPrefab, pos, rot);
                }
                catch { }
            }

            yield return new WaitForSeconds(0.45f);
            if (tempGo != null)
            {
                try { PhotonNetwork.Destroy(tempGo); } catch { Destroy(tempGo); }
            }
        }

        private const float FreshOutOfRangePingSec = 12.0f;
        private const float FreshAutoPingWindowSec = 10.0f;

        private struct DeploySurfaceOptions
        {
            public float MaxRange;
            public float CrosshairSearchRange;
            public float MaxPingRange;
            public float MaxPingAgeSec;
            public bool PreferWall;
            public bool RequireExplicitPing;
            public bool AllowFreshAutoPing;
            public bool AllowCliffLipFallback;
            public bool RequireCliffDropOffForLip;
            public bool AllowUnderFeetFallback;
            public bool AllowFrontWallFallback;
            public bool AllowClimbingWallFallback;
            public float MinNormalY;
            public float MaxNormalYForFallback;
            public float MaxSlopeAngleFromUp;
            public bool IsCoopHandLimited;
            public string ToolLabelZh;
            public string ToolLabelEn;
            public string ExtraHintZh;
            public string ExtraHintEn;
        }

        private static bool HasAnyRevivableTeammate()
        {
            var allChars = PlayerHandler.GetAllPlayerCharacters();
            if (allChars == null) allChars = Character.AllCharacters;
            if (allChars == null) return false;
            for (int i = 0; i < allChars.Count; i++)
            {
                Character c = allChars[i];
                if (c == null || c.isBot || c.isScoutmaster || c.data == null) continue;
                if (c.data.dead || c.data.fullyPassedOut) return true;
            }
            return false;
        }

        private static float ComputePlayerHandDistance(Character local, Vector3 worldPos)
        {
            if (local == null) return 0f;
            float dCenter = Vector3.Distance(local.Center, worldPos);
            float dHead = Vector3.Distance(local.Head, worldPos);
            return Mathf.Min(dCenter, dHead);
        }

        /// <summary>
        /// 校验候选锚点是否真实贴合在《PEAK》TerrainMap 实体地形表面上，绝不接受悬空点、队友身体或空气坐标！
        /// 全程仅使用 Raycast 与 CheckSphere，避免在非凸 MeshCollider 上调用 ClosestPoint 触发引擎报错。
        /// </summary>
        private static bool ValidateAndSnapTerrainAnchor(
            Vector3 candidatePos,
            Vector3 candidateNormal,
            out Vector3 snappedPos,
            out Vector3 snappedNormal)
        {
            snappedPos = candidatePos;
            Vector3 n = candidateNormal.sqrMagnitude > 0.001f ? candidateNormal.normalized : Vector3.up;
            snappedNormal = n;

            int mask = HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap);

            // 1) 沿表面法线反向做短距射线贴合
            if (Physics.Raycast(candidatePos + n * 0.28f, -n, out RaycastHit directHit, 0.78f, mask, QueryTriggerInteraction.Ignore))
            {
                snappedPos = directHit.point;
                snappedNormal = directHit.normal.sqrMagnitude > 0.001f ? directHit.normal.normalized : n;
                return true;
            }

            // 2) 向下短距兜底贴合（适配地面标点偏移）
            if (Physics.Raycast(candidatePos + Vector3.up * 0.30f, Vector3.down, out RaycastHit downHit, 0.85f, mask, QueryTriggerInteraction.Ignore))
            {
                snappedPos = downHit.point;
                snappedNormal = downHit.normal.sqrMagnitude > 0.001f ? downHit.normal.normalized : Vector3.up;
                return true;
            }

            // 3) 6 轴短距射线采样找最近真实地形面
            Vector3[] probeDirs = { Vector3.down, Vector3.forward, Vector3.back, Vector3.left, Vector3.right, Vector3.up };
            float bestDist = float.MaxValue;
            RaycastHit bestHit = default;
            for (int i = 0; i < probeDirs.Length; i++)
            {
                if (Physics.Raycast(candidatePos, probeDirs[i], out RaycastHit h, 0.48f, mask, QueryTriggerInteraction.Ignore) &&
                    h.distance < bestDist)
                {
                    bestDist = h.distance;
                    bestHit = h;
                }
            }
            if (bestDist < float.MaxValue)
            {
                snappedPos = bestHit.point;
                snappedNormal = bestHit.normal.sqrMagnitude > 0.001f ? bestHit.normal.normalized : n;
                return true;
            }

            // 4) 若标点恰好紧嵌于实体表面边界（射线起点略在表面内），用 CheckSphere 核实确实触碰 TerrainMap
            if (Physics.CheckSphere(candidatePos, 0.32f, mask, QueryTriggerInteraction.Ignore))
            {
                snappedPos = candidatePos;
                snappedNormal = n;
                return true;
            }

            return false;
        }

        private static bool CheckSurfaceNormalAcceptable(
            Vector3 normal,
            in DeploySurfaceOptions opt,
            bool isFallbackCandidate,
            out float rejectedSlopeDeg,
            out bool rejectedCeiling)
        {
            rejectedSlopeDeg = 0f;
            rejectedCeiling = false;
            Vector3 n = normal.sqrMagnitude > 0.001f ? normal.normalized : Vector3.up;

            if (n.y < opt.MinNormalY)
            {
                rejectedCeiling = true;
                rejectedSlopeDeg = Vector3.Angle(Vector3.up, n);
                return false;
            }

            if (isFallbackCandidate && n.y > opt.MaxNormalYForFallback)
            {
                return false;
            }

            if (opt.MaxSlopeAngleFromUp > 0.1f)
            {
                float slopeDeg = Vector3.Angle(Vector3.up, n);
                if (slopeDeg > opt.MaxSlopeAngleFromUp + 0.5f)
                {
                    rejectedSlopeDeg = slopeDeg;
                    return false;
                }
            }

            return true;
        }

        private string FormatSurfaceRejectionError(in DeploySurfaceOptions opt, float rejectedSlopeDeg, bool rejectedCeiling)
        {
            string label = Loc.IsChinese ? opt.ToolLabelZh : opt.ToolLabelEn;
            if (rejectedCeiling)
            {
                return Loc.F(
                    "目标表面是倒挂顶板/天花板，无法在此固定「{0}」，请对准岩壁或地面再试。",
                    "Cannot anchor {0} onto an upside-down ceiling/overhang — aim at a rock wall or ground instead.",
                    label);
            }
            if (opt.MaxSlopeAngleFromUp > 0.1f && rejectedSlopeDeg > 0.1f)
            {
                return Loc.F(
                    "目标表面坡度过陡（{0:0}° > 允许上限 {1:0}°），无法放置「{2}」，请对准较平缓的地面或岩台。",
                    "Surface is too steep ({0:0}° > max {1:0}°) to place {2} — aim at flatter ground or a ledge.",
                    rejectedSlopeDeg,
                    opt.MaxSlopeAngleFromUp,
                    label);
            }
            return Loc.F(
                "目标方向 {0:0.#}m 内没有可供固定「{1}」的实体岩壁或地面（绝不半空空放），请先对准落点或中键标记岩壁/崖边后再试。",
                "No solid rock or ground anchor found within {0:0.#}m for {1} — aim at or middle-click ping a solid surface first.",
                opt.CrosshairSearchRange > 0.5f ? opt.CrosshairSearchRange : opt.MaxRange,
                label);
        }

        private bool TryValidatePingCandidate(
            Character local,
            Vector3 rawPingPos,
            Vector3? rawPingNormal,
            float pingAge,
            in DeploySurfaceOptions opt,
            string sourceTag,
            out Vector3 anchorPos,
            out Vector3 anchorNormal,
            out string errorMessage,
            out bool canFallbackToCrosshair)
        {
            anchorPos = Vector3.zero;
            anchorNormal = Vector3.up;
            errorMessage = string.Empty;
            canFallbackToCrosshair = false;

            float pingRangeLimit = opt.MaxPingRange > 0.5f ? opt.MaxPingRange : opt.MaxRange;
            float pingDist = ComputePlayerHandDistance(local, rawPingPos);
            string label = Loc.IsChinese ? opt.ToolLabelZh : opt.ToolLabelEn;

            if (opt.MaxPingAgeSec > 0.5f && pingAge > opt.MaxPingAgeSec)
            {
                if (!opt.RequireExplicitPing)
                {
                    canFallbackToCrosshair = true;
                    return false;
                }
                errorMessage = Loc.F(
                    "上次标点已过时（{0:0} 秒前），请重新用鼠标中键标记目标位置后再放置「{1}」。",
                    "Your last ping expired ({0:0}s ago) — middle-click to ping a fresh spot before placing {1}.",
                    pingAge,
                    label);
                return false;
            }

            if (pingDist > pingRangeLimit)
            {
                if (opt.IsCoopHandLimited)
                {
                    if (opt.RequireExplicitPing || pingAge <= FreshOutOfRangePingSec)
                    {
                        _log?.LogInfo($"[Bag:Deploy] {opt.ToolLabelZh} 拒绝超距标点 dist={pingDist:F2}m > limit={pingRangeLimit:0.#}m (age={pingAge:F1}s)");
                        errorMessage = Loc.F(
                            "多人平衡模式：标记的位置距你约 {0:0.#}m，超过{1}手放上限 {2:0.#}m（请走近或在准星/脚边直接放置，也可在 Alt+C 平衡设置微调至最高 {3:0.#}m）{4}！",
                            "Co-op Balanced: Your ping is ~{0:0.#}m away, exceeding {1} reach ({2:0.#}m). Move closer, aim nearby, or adjust Co-op Hand Reach in Alt+C (max {3:0.#}m){4}.",
                            pingDist,
                            label,
                            pingRangeLimit,
                            CompanionBalancePolicy.MaxCoopHandPlacedReachMeters,
                            Loc.IsChinese ? opt.ExtraHintZh : opt.ExtraHintEn);
                        return false;
                    }
                    _log?.LogInfo($"[Bag:Deploy] 忽略 {pingAge:F0}s 前的超距旧标点（dist={pingDist:F1}m > {pingRangeLimit:0.#}m），改用当前准星/身边表面。");
                    canFallbackToCrosshair = true;
                    return false;
                }

                if (!opt.RequireExplicitPing && pingAge > FreshOutOfRangePingSec)
                {
                    canFallbackToCrosshair = true;
                    return false;
                }

                _log?.LogInfo($"[Bag:Deploy] {opt.ToolLabelZh} 拒绝超距标点 dist={pingDist:F2}m > max={pingRangeLimit:0.#}m");
                errorMessage = Loc.F(
                    "标记位置距你约 {0:0.#}m，超出「{1}」最大有效距离（{2:0.#}m），请靠近些或重新标记近处落点。",
                    "Pinged spot is ~{0:0.#}m away, exceeding max range ({2:0.#}m) for {1}. Move closer or ping nearer.",
                    pingDist,
                    label,
                    pingRangeLimit);
                return false;
            }

            Vector3 safePingNormal = rawPingNormal.HasValue && rawPingNormal.Value.sqrMagnitude > 0.001f
                ? rawPingNormal.Value.normalized
                : Vector3.up;

            if (!ValidateAndSnapTerrainAnchor(rawPingPos, safePingNormal, out Vector3 snappedPos, out Vector3 snappedNormal))
            {
                _log?.LogInfo($"[Bag:Deploy] {opt.ToolLabelZh} 拒绝悬空/非地形标点 @ {rawPingPos}");
                if (!opt.RequireExplicitPing)
                {
                    canFallbackToCrosshair = true;
                    return false;
                }
                errorMessage = Loc.F(
                    "标记位置未贴合在实体岩壁或地面上（可能是半空或非地形物体），请重新中键标记实体岩面后再放置「{0}」。",
                    "The pinged point is not on solid terrain/rock — ping a solid cliff or ground surface before placing {0}.",
                    label);
                return false;
            }

            if (!CheckSurfaceNormalAcceptable(snappedNormal, opt, isFallbackCandidate: false, out float rejSlope, out bool rejCeil))
            {
                _log?.LogInfo($"[Bag:Deploy] {opt.ToolLabelZh} 拒绝不合规坡度/顶板标点 normal={snappedNormal}, slope={rejSlope:F1}°");
                errorMessage = FormatSurfaceRejectionError(opt, rejSlope, rejCeil);
                return false;
            }

            anchorPos = snappedPos;
            anchorNormal = snappedNormal;
            _log?.LogInfo($"[Bag:Deploy] {opt.ToolLabelZh} 命中实体标点 source={sourceTag} dist={pingDist:F2}m limit={pingRangeLimit:0.#}m");
            return true;
        }

        private bool TryResolveToolDeployPoint(
            Character local,
            Vector3? pingPoint,
            Vector3? pingNormal,
            DeploySurfaceOptions opt,
            out Vector3 anchorPos,
            out Vector3 anchorNormal,
            out string errorMessage)
        {
            anchorPos = Vector3.zero;
            anchorNormal = Vector3.up;
            errorMessage = string.Empty;

            if (local == null)
            {
                errorMessage = Loc.T("当前不在局内，无法确定部署锚点。", "Not in-game; cannot resolve deploy anchor.");
                return false;
            }

            var ctrl = GetComponent<CompanionController>();
            float pingAge = ctrl != null ? ctrl.RecentPingAgeSec : 0f;

            // 1) 显式要求打在标点处（useAtPing=true）或调用方传入标点（双标/轮盘新鲜标点）
            if (opt.RequireExplicitPing && !pingPoint.HasValue)
            {
                string label = Loc.IsChinese ? opt.ToolLabelZh : opt.ToolLabelEn;
                _log?.LogInfo($"[Bag:Deploy] {opt.ToolLabelZh} 请求 useAtPing 但当前无有效标点，已拒绝防空放。");
                errorMessage = Loc.F(
                    "你还没有标记目标位置（或上次标点已过期），请先用鼠标中键标记岩壁/地面后再放置「{0}」。",
                    "No active ping found (or your last ping expired) — middle-click to ping a solid rock or ground spot before placing {0}.",
                    label);
                return false;
            }

            if (pingPoint.HasValue)
            {
                if (TryValidatePingCandidate(local, pingPoint.Value, pingNormal, pingAge, opt, "ping", out anchorPos, out anchorNormal, out errorMessage, out bool canFallback))
                {
                    return true;
                }
                if (!canFallback)
                {
                    return false;
                }
            }

            // 2) 沿玩家准星及严格受控的本机表面探测（绝不回退到半空 local.Center！）
            if (TryFindNearbyDeploySurface(
                local,
                ctrl,
                opt,
                out anchorPos,
                out anchorNormal,
                out string sourceTag,
                out float rejectedSlopeDeg,
                out bool rejectedCeiling))
            {
                float dist = ComputePlayerHandDistance(local, anchorPos);
                _log?.LogInfo($"[Bag:Deploy] {opt.ToolLabelZh} 命中实体表面 source={sourceTag} dist={dist:F2}m limit={opt.MaxRange:0.#}m");
                return true;
            }

            // 3) 没有任何合法实体地形表面 -> 严格拒绝，绝不半空空放消耗道具！
            _log?.LogInfo($"[Bag:Deploy] {opt.ToolLabelZh} 未检测到有效实体锚点（range={opt.CrosshairSearchRange:0.#}m, rejSlope={rejectedSlopeDeg:F1}°, rejCeil={rejectedCeiling}），已拒绝防空放。");
            errorMessage = FormatSurfaceRejectionError(opt, rejectedSlopeDeg, rejectedCeiling);
            return false;
        }

        /// <summary>
        /// 严格对齐《PEAK》各原版放置类物品规则的实体地形锚点探测：
        /// 1) 主相机准星直射 -> 贴脸胸口补射 -> 轻量准星球体前探（精准锁定玩家所看表面）；
        /// 2) 若准星望空且玩家刚刚（<=10s）中键标过有效实体地形点，自动承接该新鲜标点；
        /// 3) 仅在满足该物品专属约束（如普通绳卷仅限真正临崖落差/低头时才探崖唇，岩钉/绳卷攀爬时才探身旁岩壁，绝不探测天花板/背后）时启用受控近身兜底；
        /// 4) 若全路径均无有效实体表面，严格返回 false，绝不退化到半空坐标空放！
        /// </summary>
        private bool TryFindNearbyDeploySurface(
            Character local,
            CompanionController ctrl,
            in DeploySurfaceOptions opt,
            out Vector3 anchorPos,
            out Vector3 normal,
            out string sourceTag,
            out float rejectedSlopeDeg,
            out bool rejectedCeiling)
        {
            anchorPos = Vector3.zero;
            normal = Vector3.up;
            sourceTag = "none";
            rejectedSlopeDeg = 0f;
            rejectedCeiling = false;

            int mask = HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap);
            Camera cam = ScoutCamera.ResolveMainCamera();
            Vector3 aimOrigin = cam != null ? cam.transform.position : local.Head;
            Vector3 aimDir = cam != null && cam.transform.forward.sqrMagnitude > 0.001f
                ? cam.transform.forward.normalized
                : (local.data != null && local.data.lookDirection.sqrMagnitude > 0.001f
                    ? local.data.lookDirection.normalized
                    : Vector3.forward);

            Vector3 flatFwd = new Vector3(aimDir.x, 0f, aimDir.z);
            if (flatFwd.sqrMagnitude < 0.001f && local.data != null && local.data.lookDirection_Flat.sqrMagnitude > 0.001f)
                flatFwd = local.data.lookDirection_Flat;
            if (flatFwd.sqrMagnitude < 0.001f) flatFwd = Vector3.forward;
            flatFwd.Normalize();

            float effectiveCap = Mathf.Max(2.0f, opt.MaxRange);
            float crosshairCap = Mathf.Min(effectiveCap, Mathf.Max(2.0f, opt.CrosshairSearchRange));
            float crosshairRayLen = crosshairCap + 1.5f;

            // 1) 主相机准星直射（与原版 RopeTier / RopeShooter / VineShooter / Constructable / ClimbingSpike 保持一致）
            if (Physics.Raycast(aimOrigin, aimDir, out RaycastHit camHit, crosshairRayLen, mask, QueryTriggerInteraction.Ignore) &&
                ComputePlayerHandDistance(local, camHit.point) <= effectiveCap)
            {
                Vector3 hitN = camHit.normal.sqrMagnitude > 0.001f ? camHit.normal.normalized : Vector3.up;
                if (CheckSurfaceNormalAcceptable(hitN, opt, isFallbackCandidate: false, out float rSlope, out bool rCeil))
                {
                    anchorPos = camHit.point;
                    normal = hitN;
                    sourceTag = "crosshair";
                    return true;
                }
                rejectedSlopeDeg = rSlope;
                rejectedCeiling = rCeil;
            }

            // 1b) 极端贴脸导致相机微嵌岩壁表面时，从胸口沿视线补射
            if (Physics.Raycast(local.Center, aimDir, out RaycastHit centerHit, Mathf.Min(crosshairCap, 4.5f), mask, QueryTriggerInteraction.Ignore) &&
                ComputePlayerHandDistance(local, centerHit.point) <= effectiveCap)
            {
                Vector3 hitN = centerHit.normal.sqrMagnitude > 0.001f ? centerHit.normal.normalized : Vector3.up;
                if (CheckSurfaceNormalAcceptable(hitN, opt, isFallbackCandidate: false, out float rSlope, out bool rCeil))
                {
                    anchorPos = centerHit.point;
                    normal = hitN;
                    sourceTag = "center_aim";
                    return true;
                }
                if (rejectedSlopeDeg <= 0.1f) { rejectedSlopeDeg = rSlope; rejectedCeiling = rCeil; }
            }

            // 1c) 准星轻度容错球体前探（避免瞄准薄岩檐/岩石边缘差几像素脱靶）
            if (Physics.SphereCast(aimOrigin, 0.22f, aimDir, out RaycastHit sphereHit, Mathf.Min(crosshairCap, 8.0f), mask, QueryTriggerInteraction.Ignore) &&
                ComputePlayerHandDistance(local, sphereHit.point) <= effectiveCap)
            {
                Vector3 hitN = sphereHit.normal.sqrMagnitude > 0.001f ? sphereHit.normal.normalized : Vector3.up;
                if (CheckSurfaceNormalAcceptable(hitN, opt, isFallbackCandidate: false, out float rSlope, out bool rCeil))
                {
                    anchorPos = sphereHit.point;
                    normal = hitN;
                    sourceTag = "aim_sphere";
                    return true;
                }
                if (rejectedSlopeDeg <= 0.1f) { rejectedSlopeDeg = rSlope; rejectedCeiling = rCeil; }
            }

            // 2) 若准星望空，且玩家 10 秒内刚刚中键标过一个合规实体地形点，自动承接该新鲜标点（避免“刚标完说放这里却被忽略”）
            if (opt.AllowFreshAutoPing &&
                ctrl != null &&
                ctrl.RecentPingPoint.HasValue &&
                ctrl.RecentPingAgeSec <= FreshAutoPingWindowSec)
            {
                if (TryValidatePingCandidate(
                    local,
                    ctrl.RecentPingPoint.Value,
                    ctrl.RecentPingNormal,
                    ctrl.RecentPingAgeSec,
                    opt,
                    "fresh_ping",
                    out anchorPos,
                    out normal,
                    out _,
                    out _))
                {
                    sourceTag = "fresh_ping";
                    return true;
                }
            }

            bool isGrounded = local.data != null && local.data.isGrounded;
            bool isClimbing = local.data != null && local.data.isClimbingAnything;

            // 3) 贴脸前方岩壁（仅手放岩钉/绳卷/魔豆等允许，且玩家未仰头望天）
            Vector3 chest = local.Center + Vector3.up * 0.35f;
            bool hasFrontWall = Physics.Raycast(chest, flatFwd, out RaycastHit frontWallHit, 2.0f, mask, QueryTriggerInteraction.Ignore);
            float maxForwardClear = hasFrontWall ? Mathf.Max(0f, frontWallHit.distance - 0.18f) : 2.0f;

            if (opt.AllowFrontWallFallback &&
                aimDir.y > -0.60f && aimDir.y < 0.65f &&
                hasFrontWall &&
                ComputePlayerHandDistance(local, frontWallHit.point) <= effectiveCap)
            {
                Vector3 hitN = frontWallHit.normal.sqrMagnitude > 0.001f ? frontWallHit.normal.normalized : Vector3.up;
                if (CheckSurfaceNormalAcceptable(hitN, opt, isFallbackCandidate: true, out _, out _))
                {
                    anchorPos = frontWallHit.point;
                    normal = hitN;
                    sourceTag = "front_wall";
                    return true;
                }
            }

            // 4) 崖边唇缘探测：仅限站稳地面且非仰视天空（aimDir.y <= 0.15f）；
            //    对普通绳卷额外要求“玩家正在向下看”或“崖唇前方确实存在真实深崖落差”，彻底杜绝望向远山/天空时被偷偷钉在平地脚边空放！
            if (opt.AllowCliffLipFallback && isGrounded && aimDir.y <= 0.15f)
            {
                float downLen = Mathf.Min(effectiveCap, 3.8f);
                float[] offsets = { 0.95f, 1.55f, 0.45f };
                for (int i = 0; i < offsets.Length; i++)
                {
                    if (offsets[i] > maxForwardClear) continue;
                    Vector3 probeStart = chest + flatFwd * offsets[i];
                    if (Physics.Raycast(probeStart, Vector3.down, out RaycastHit downHit, downLen, mask, QueryTriggerInteraction.Ignore) &&
                        ComputePlayerHandDistance(local, downHit.point) <= effectiveCap)
                    {
                        Vector3 hitN = downHit.normal.sqrMagnitude > 0.001f ? downHit.normal.normalized : Vector3.up;
                        if (!CheckSurfaceNormalAcceptable(hitN, opt, isFallbackCandidate: true, out _, out _))
                            continue;

                        if (opt.RequireCliffDropOffForLip && aimDir.y > -0.12f)
                        {
                            // 检查该点前方 1.65m 处是否确有 >3.0m 崖边落差；若是平坦高台而非崖边，拒绝误放！
                            Vector3 beyondLip = downHit.point + flatFwd * 1.65f + Vector3.up * 0.65f;
                            bool hasGroundBeyond = Physics.Raycast(beyondLip, Vector3.down, 3.6f, mask, QueryTriggerInteraction.Ignore);
                            if (hasGroundBeyond)
                            {
                                continue;
                            }
                        }

                        anchorPos = downHit.point;
                        normal = hitN;
                        sourceTag = "cliff_lip";
                        return true;
                    }
                }
            }

            // 5) 脚下实体地面兜底（仅信号弹/便携装置/魔豆在站稳地面且非仰望高空时允许，绝不用于绳索/岩钉/藤蔓）
            if (opt.AllowUnderFeetFallback && isGrounded && (opt.ToolLabelEn == "Flare" || aimDir.y <= 0.15f))
            {
                if (Physics.Raycast(local.Center + Vector3.up * 0.25f, Vector3.down, out RaycastHit underHit, Mathf.Min(effectiveCap, 3.2f), mask, QueryTriggerInteraction.Ignore) &&
                    ComputePlayerHandDistance(local, underHit.point) <= effectiveCap)
                {
                    Vector3 hitN = underHit.normal.sqrMagnitude > 0.001f ? underHit.normal.normalized : Vector3.up;
                    if (CheckSurfaceNormalAcceptable(hitN, opt, isFallbackCandidate: true, out _, out _))
                    {
                        anchorPos = underHit.point;
                        normal = hitN;
                        sourceTag = "under_feet";
                        return true;
                    }
                }
            }

            // 6) 攀爬中近身岩壁兜底：仅在玩家正在攀爬时探测前方与左右近身岩面（严禁探测头顶天花板 Vector3.up 与背后 -flatFwd！）
            if (opt.AllowClimbingWallFallback && isClimbing)
            {
                Vector3 right = Vector3.Cross(Vector3.up, flatFwd);
                if (right.sqrMagnitude < 0.001f) right = Vector3.right;
                else right.Normalize();

                Vector3[] dirs = { flatFwd, aimDir, right, -right };
                float radialLen = Mathf.Min(effectiveCap, 2.3f);
                bool foundNearest = false;
                float bestDist = float.MaxValue;
                RaycastHit bestHit = default;

                for (int i = 0; i < dirs.Length; i++)
                {
                    if (Physics.Raycast(local.Center, dirs[i], out RaycastHit rHit, radialLen, mask, QueryTriggerInteraction.Ignore))
                    {
                        float d = ComputePlayerHandDistance(local, rHit.point);
                        Vector3 hitN = rHit.normal.sqrMagnitude > 0.001f ? rHit.normal.normalized : Vector3.up;
                        if (d <= effectiveCap && d < bestDist && CheckSurfaceNormalAcceptable(hitN, opt, isFallbackCandidate: true, out _, out _))
                        {
                            bestDist = d;
                            bestHit = rHit;
                            foundNearest = true;
                        }
                    }
                }

                if (foundNearest)
                {
                    anchorPos = bestHit.point;
                    normal = bestHit.normal.sqrMagnitude > 0.001f ? bestHit.normal.normalized : Vector3.up;
                    sourceTag = "climbing_wall";
                    return true;
                }
            }

            return false;
        }

        // ======================== 抱小鱼温控加成 & 提灯燃料 ========================

        public bool HasUsableLanternFuel()
        {
            if (!_hasItem || _prefabRef == null) return false;
            if (!TryGetFuelLightConfig(_prefabRef, out float startingFuel))
                return true; // 火把等无燃料组件照明物默认可用

            if (_itemData != null && _itemData.TryGetDataEntry(DataEntryKey.Fuel, out FloatItemData fData) && fData != null)
            {
                return fData.Value > 0.01f;
            }
            return startingFuel <= 0f || startingFuel > 0.01f;
        }

        public void ConsumeLanternFuel(float fuelSeconds)
        {
            if (fuelSeconds <= 0f || !_hasItem || _prefabRef == null || !_lightOn) return;
            if (!TryGetFuelLightConfig(_prefabRef, out float maxFuel)) return;

            if (_itemData == null) _itemData = new ItemInstanceData(Guid.NewGuid());
            if (!_itemData.TryGetDataEntry(DataEntryKey.Fuel, out FloatItemData fData) || fData == null)
            {
                fData = _itemData.RegisterNewEntry<FloatItemData>(DataEntryKey.Fuel);
                fData.Value = maxFuel;
            }

            fData.Value = Mathf.Max(0f, fData.Value - fuelSeconds);
            UpdateUsePercentage(_itemData, fData.Value / maxFuel);
            if (_cachedInfo != null) _cachedInfo.Fuel = (float)Math.Round(fData.Value, 2);

            if (fData.Value <= 0.01f)
            {
                _lightOn = false;
                WriteLanternLitFlag(_itemData, _prefabRef, false);
                RefreshAttachmentVisuals();
                CompanionLightRig.PlayToggleSfx(_prefabRef, false, _visualAnchor != null ? _visualAnchor.position : transform.position);
                SyncSessionPersistence();
                string itemName = _cachedInfo?.Name ?? Loc.T("提灯", "Lantern");
                OnCompanionFeedback?.Invoke(
                    Loc.F("「{0}」燃料燃尽熄灭了…", "'{0}' ran out of fuel...", itemName),
                    "worried");
                OnNarrativeEvent?.Invoke(
                    "lantern_fuel_empty",
                    "normal",
                    $"你背包里的「{itemName}」燃料已耗尽并自动熄灭。");
            }
        }

        /// <summary>
        /// 直接读取预制体上的《PEAK》原生 StatusEmitter / StatusFieldBase 数值，1:1 对齐原版提灯与仙子提灯全状态恢复能力：
        /// - 悬停陪伴（未抱住）：1.0x 原版完整效果（仙子提灯同时缓解寒冷/过热/伤势/中毒/困倦/孢子 + GloomSafeZone 迷雾防护）；
        /// - 按 C 抱住伴侣：调用方施加 1.28x 亲密协同增强倍率（同样消耗真实燃料）。
        /// </summary>
        public System.Collections.Generic.List<LanternStatusEffect> CollectActiveLanternEffects(out float maxRadius, out bool isFaerie)
        {
            maxRadius = 5.0f;
            isFaerie = false;

            if (!_hasItem || _prefabRef == null || _cachedInfo == null || _cachedInfo.Category != "light" || !_lightOn || !HasUsableLanternFuel())
                return new System.Collections.Generic.List<LanternStatusEffect>(0);

            return CollectEffectsForPrefab(_prefabRef, out maxRadius, out isFaerie);
        }

        /// <summary>
        /// 静态共享方法（本地伴侣与联机远端队友伴侣共用）：
        /// 从原版照明道具预制体 1:1 解析 StatusEmitter / StatusFieldBase 全部团队恢复与驱寒效果。
        /// </summary>
        public static System.Collections.Generic.List<LanternStatusEffect> CollectEffectsForPrefab(Item prefab, out float maxRadius, out bool isFaerie)
        {
            var list = new System.Collections.Generic.List<LanternStatusEffect>(6);
            maxRadius = 5.0f;
            isFaerie = false;
            if (prefab == null) return list;

            isFaerie = ItemInspector.IsFaerieLanternPrefab(prefab);
            var merged = new System.Collections.Generic.Dictionary<CharacterAfflictions.STATUSTYPE, LanternStatusEffect>();

            try
            {
                StatusEmitter[] emitters = prefab.GetComponentsInChildren<StatusEmitter>(true);
                for (int i = 0; i < emitters.Length; i++)
                {
                    StatusEmitter em = emitters[i];
                    if (em == null || em.amount >= -0.0001f) continue;
                    float rate = Mathf.Abs(em.amount);
                    float rad = Mathf.Max(3.5f, em.radius + em.outerFade);
                    if (rad > maxRadius) maxRadius = rad;
                    if (!merged.TryGetValue(em.statusType, out LanternStatusEffect prev) || rate > prev.ReducePerSec)
                    {
                        merged[em.statusType] = new LanternStatusEffect
                        {
                            StatusType = em.statusType,
                            ReducePerSec = rate,
                            Radius = rad
                        };
                    }
                }

                Peak.StatusFieldBase[] fields = prefab.GetComponentsInChildren<Peak.StatusFieldBase>(true);
                for (int i = 0; i < fields.Length; i++)
                {
                    Peak.StatusFieldBase f = fields[i];
                    if (f == null) continue;
                    float rad = 6.0f;
                    if (f is StatusField sf && sf.radius > 0.5f)
                    {
                        float scaleMul = sf.respectScale ? Mathf.Max(0.25f, sf.transform.lossyScale.x) : 1f;
                        rad = sf.radius * scaleMul;
                    }

                    MergeLanternStatusEffect(merged, f.statusType, f.statusAmountPerSecond, rad, ref maxRadius);

                    // 1:1 读取原版 Peak.StatusFieldBase.additionalStatuses（仙子提灯等复合状态场的全部副疗效）
                    if (f.additionalStatuses != null)
                    {
                        for (int k = 0; k < f.additionalStatuses.Count; k++)
                        {
                            Peak.StatusFieldBase.StatusFieldStatus extra = f.additionalStatuses[k];
                            if (extra == null) continue;
                            MergeLanternStatusEffect(merged, extra.statusType, extra.statusAmountPerSecond, rad, ref maxRadius);
                        }
                    }
                }
            }
            catch { }

            if (merged.Count > 0)
            {
                foreach (var kv in merged)
                    list.Add(kv.Value);
                return list;
            }

            // 兜底对齐原版真实参数（防止某些预制体把发射器挂在动态子物体上导致模板扫描为空）
            if (isFaerie)
            {
                maxRadius = 6.0f;
                list.Add(new LanternStatusEffect { StatusType = CharacterAfflictions.STATUSTYPE.Cold, ReducePerSec = 0.045f, Radius = 6.0f });
                list.Add(new LanternStatusEffect { StatusType = CharacterAfflictions.STATUSTYPE.Hot, ReducePerSec = 0.045f, Radius = 6.0f });
                list.Add(new LanternStatusEffect { StatusType = CharacterAfflictions.STATUSTYPE.Injury, ReducePerSec = 0.032f, Radius = 6.0f });
                list.Add(new LanternStatusEffect { StatusType = CharacterAfflictions.STATUSTYPE.Poison, ReducePerSec = 0.040f, Radius = 6.0f });
                list.Add(new LanternStatusEffect { StatusType = CharacterAfflictions.STATUSTYPE.Drowsy, ReducePerSec = 0.045f, Radius = 6.0f });
                list.Add(new LanternStatusEffect { StatusType = CharacterAfflictions.STATUSTYPE.Spores, ReducePerSec = 0.040f, Radius = 6.0f });
            }
            else if (prefab.GetComponentInChildren<Candle>(true) == null)
            {
                maxRadius = 5.0f;
                list.Add(new LanternStatusEffect { StatusType = CharacterAfflictions.STATUSTYPE.Cold, ReducePerSec = 0.035f, Radius = 5.0f });
            }

            return list;
        }

        private static void MergeLanternStatusEffect(
            System.Collections.Generic.Dictionary<CharacterAfflictions.STATUSTYPE, LanternStatusEffect> merged,
            CharacterAfflictions.STATUSTYPE statusType,
            float statusAmountPerSecond,
            float rad,
            ref float maxRadius)
        {
            if (statusAmountPerSecond >= -0.0001f) return;
            float rate = Mathf.Abs(statusAmountPerSecond);
            if (rad > maxRadius) maxRadius = rad;
            if (!merged.TryGetValue(statusType, out LanternStatusEffect prev) || rate > prev.ReducePerSec)
            {
                merged[statusType] = new LanternStatusEffect
                {
                    StatusType = statusType,
                    ReducePerSec = rate,
                    Radius = rad
                };
            }
        }

        /// <summary>
        /// 按当前三档贴贴强度（原版还原 / 均衡探索 / 轻松休闲）返回小鱼本体恒温速率（状态值/秒）。
        /// </summary>
        public CompanionThermalCarryBonus EvaluateThermalCarryBonus()
        {
            HugAssistRules rules = CurrentHugAssistRules;
            bool openParasol = _hasItem && _prefabRef != null && _parasolGliding && !_parasolAutoEmergency &&
                               _prefabRef.GetComponentInChildren<Parasol>(true) != null;
            return new CompanionThermalCarryBonus
            {
                HeldColdReliefPerSec = rules.ColdReliefPerSec,
                HeldHotReliefPerSec = rules.HotReliefPerSec,
                HeldDrowsyReliefPerSec = rules.DrowsyReliefPerSec,
                HeldDrowsyInMistReliefPerSec = rules.DrowsyReliefInMistPerSec,
                IsEnhanced = openParasol,
                SourceLabel = openParasol ? "parasol" : "hug"
            };
        }

        // ======================== 统一「C 键贴贴能力 + 原版 CarryWeight 对称共享」钩子 ========================

        private bool IsStoredAmuletPowerEnabled()
        {
            if (!_hasItem || _prefabRef == null) return false;
            Peak.AmuletBase amulet = _prefabRef.GetComponentInChildren<Peak.AmuletBase>(true);
            if (amulet == null) return false;
            if (_itemData != null && _itemData.TryGetDataEntry(DataEntryKey.PowerEnabled, out BoolItemData entry))
            {
                return entry.Value;
            }
            return amulet.startActive;
        }

        private bool TryUseHugShareItem(Item prefab, Character local, out string message)
        {
            if (prefab == null)
            {
                message = Loc.T("当前背包为空。", "Companion bag is empty.");
                return false;
            }

            Peak.AmuletBase amulet = prefab.GetComponentInChildren<Peak.AmuletBase>(true);
            if (amulet != null)
            {
                if (_itemData == null) _itemData = new ItemInstanceData(Guid.NewGuid());
                if (!_itemData.TryGetDataEntry(DataEntryKey.PowerEnabled, out BoolItemData entry))
                {
                    entry = _itemData.RegisterNewEntry<BoolItemData>(DataEntryKey.PowerEnabled);
                    entry.Value = amulet.startActive;
                }

                if (amulet.oneWayUse)
                {
                    entry.Value = true;
                    try { amulet.activateSFX?.Play(_visualAnchor != null ? _visualAnchor.position : transform.position); } catch { }
                }
                else
                {
                    entry.Value = !entry.Value;
                    try
                    {
                        SFX_Instance sfx = entry.Value ? amulet.activateSFX : amulet.deactivateSFX;
                        sfx?.Play(_visualAnchor != null ? _visualAnchor.position : transform.position);
                    }
                    catch { }
                }

                SyncSessionPersistence();
                message = entry.Value
                    ? Loc.F("已开启护符「{0}」：按 C 与{1}贴贴即可共享其原版能力（同步承担原版负重与石化代价）！", "Enabled '{0}': hug {1} (C) to share its native effect & weight!", GetSafeItemName(prefab, _itemData), Loc.Name)
                    : Loc.F("已关闭护符「{0}」。", "Disabled amulet '{0}'.", GetSafeItemName(prefab, _itemData));
                return true;
            }

            if (prefab.GetComponentInChildren<BingBongShieldWhileHolding>(true) != null)
            {
                message = Loc.F("「{0}」已由{1}随身持有：按 C 与{1}贴贴即可共享原版无敌护盾并同步承担原版负重，松开 C 立即解除！", "'{0}' is carried by {1}: hug (C) to share its native shield & CarryWeight!", GetSafeItemName(prefab, _itemData), Loc.Name);
                return true;
            }

            message = Loc.F("按 C 与{0}贴贴即可共享该道具的持有能力。", "Hug {0} (C) to share this item's passive ability.", Loc.Name);
            return true;
        }

        /// <summary>
        /// 统一「C 键贴贴」能力与 0.75x 原版 CarryWeight 共担驱动（每帧由 CompanionController 调用）：
        /// - 未贴贴时：伴侣自持/自开阳伞、雕像、护符、提灯不向玩家提供个人持有 Buff，也不给玩家增加任何负重；
        /// - 按 C 贴贴时：空手也能激活站稳回气 +20% 与恒温抱抱；携带激活中的持有类道具时，同步共享原版能力
        ///   （阳伞滑翔+防晒、古老雕像无敌护盾、全部 IItemPocketBehavior 护符、点亮提灯 1.25x 聚暖/疗愈），
        ///   并按 0.75x 共担其真实 CarryWeight，松开 C 瞬间双向撤销。
        /// </summary>
        public void TickHugAbilityShare(Character local, bool isHugging, float dt)
        {
            if (_masterDisabled || local == null || local.data == null || local.data.dead)
            {
                ClearHugAbilityShare(local);
                return;
            }

            bool isCollapsed = local.data.passedOut || local.data.fullyPassedOut;

            // 空手贴贴也可按当前档位触发站稳回气（仅玩家清醒且不在机场时生效）
            HugAssistRules hugRules = CurrentHugAssistRules;
            IsLocalHuggingActive = isHugging && !local.inAirport && !isCollapsed;
            ActiveHugGroundedRegenBonusRatio = IsLocalHuggingActive ? hugRules.GroundedRegenBonusRatio : 0f;

            if (isCollapsed)
            {
                // 玩家晕倒期间若伴侣主动贴贴救助：绝不向昏迷玩家叠加 CarryWeight（防止把 statusSum 顶死在 100% 阻碍苏醒），
                // 也不同步护符/雕像/阳伞，但仍允许 TickThermalComfort 驱动小鱼恒温解困与已点亮提灯的真实疗效！
                bool litLightHelping = isHugging && IsLightCurrentlyLit;
                string collapsedShare = litLightHelping
                    ? (hugRules.LanternEffectMultiplier > 1.005f
                        ? $"{GetSafeItemName(_prefabRef, _itemData)}({hugRules.LanternEffectMultiplier:0.##}x)"
                        : GetSafeItemName(_prefabRef, _itemData))
                    : string.Empty;
                ClearItemHugShares(local);
                ActiveHugShareLabel = collapsedShare;
                return;
            }

            if (!_hasItem || _prefabRef == null)
            {
                ClearItemHugShares(local);
                return;
            }

            bool sharingAnyHeldAbility = false;
            string shareLabel = string.Empty;

            // 1) 阳伞（手动常驻开伞）：仅按 C 贴贴时把 holderCharacter 绑给玩家共享原版滑翔与烈日防晒
            bool hasManualOpenParasol = _parasolGliding && !_parasolAutoEmergency && _prefabRef.GetComponentInChildren<Parasol>(true) != null;
            bool shareParasolNow = hasManualOpenParasol && isHugging;
            if (shareParasolNow != _isHugSharingParasol)
            {
                bool wasSharing = _isHugSharingParasol;
                _isHugSharingParasol = shareParasolNow;
                if (_liveParasolItem != null && !_parasolAutoEmergency)
                {
                    _liveParasolItem.holderCharacter = shareParasolNow ? local : null;
                }
                if (wasSharing && !shareParasolNow && !local.data.isGrounded)
                {
                    // 松开 C 解除阳伞共享时，对齐原版 Parasol.OnClose() 的 sinceGrounded 重置
                    local.data.sinceGrounded = _parasolSinceGroundedOnClose;
                }
            }
            IsLocalSharingOpenParasol = shareParasolNow || (_parasolGliding && _parasolAutoEmergency);
            if (shareParasolNow)
            {
                sharingAnyHeldAbility = true;
                shareLabel = GetSafeItemName(_prefabRef, _itemData) + Loc.T("(滑翔防晒)", " (Glide/Shade)");
            }

            // 2) 古老雕像（BingBongShieldWhileHolding）：按 C 贴贴时同步续期原版 Affliction_BingBongShield，松开立即移除
            bool hasBingBongShield = _prefabRef.GetComponentInChildren<BingBongShieldWhileHolding>(true) != null;
            if (hasBingBongShield && isHugging)
            {
                sharingAnyHeldAbility = true;
                shareLabel = GetSafeItemName(_prefabRef, _itemData) + Loc.T("(护盾)", " (Shield)");
                if (local.refs != null && local.refs.afflictions != null && Time.unscaledTime >= _nextHugShieldRefreshAt)
                {
                    _nextHugShieldRefreshAt = Time.unscaledTime + 1.4f;
                    try
                    {
                        var shield = new Peak.Afflictions.Affliction_BingBongShield { totalTime = 2f };
                        local.refs.afflictions.AddAffliction(shield, false);
                        _hugShieldAppliedByUs = true;
                    }
                    catch { }
                }
            }
            else if (_hugShieldAppliedByUs)
            {
                RemoveOurSharedBingBongShield(local);
            }

            // 3) 全部原版被动护符（IItemPocketBehavior：DoubleJumpAmulet / HealingAmulet / InfiniteStamAmulet 等）
            bool hasPocketBehavior = _prefabRef.GetComponentInChildren<Peak.IItemPocketBehavior>(true) != null;
            bool wantPocketShare = hasPocketBehavior && isHugging && IsStoredAmuletPowerEnabled() && local.player != null;
            if (wantPocketShare)
            {
                sharingAnyHeldAbility = true;
                shareLabel = GetSafeItemName(_prefabRef, _itemData) + Loc.T("(护符)", " (Amulet)");
                EnsureHugPocketSlotMounted(local);
                try { _hugPocketSlot?.UpdatePocketBehaviors(inBackpack: false); } catch { }
            }
            else
            {
                ClearHugPocketSlot();
            }

            // 4) 点亮中的提灯 / 仙子提灯 / 火把 / 蜡烛：按当前档位倍率（1.00x / 1.12x / 1.25x）协同保暖疗愈，并按档位共担负重
            if (isHugging && IsLightCurrentlyLit)
            {
                sharingAnyHeldAbility = true;
                string lightName = GetSafeItemName(_prefabRef, _itemData);
                shareLabel = hugRules.LanternEffectMultiplier > 1.005f
                    ? $"{lightName}({hugRules.LanternEffectMultiplier:0.##}x)"
                    : lightName;
            }

            ActiveHugShareLabel = shareLabel;

            // 5) 按当前档位共担负重（vanilla=100%，balanced=88%，casual=75%）；松开 C 立即归零
            float targetWeightUnits = (isHugging && sharingAnyHeldAbility && _prefabRef.CarryWeight > 0)
                ? Mathf.Max(0.5f, _prefabRef.CarryWeight * hugRules.SharedWeightMultiplier)
                : 0f;
            ApplySharedCarryWeight(local, targetWeightUnits);
        }

        private void EnsureHugPocketSlotMounted(Character local)
        {
            if (_hugPocketSlot != null &&
                _hugPocketBoundPrefab == _prefabRef &&
                _hugPocketBoundData == _itemData &&
                _hugPocketBoundChar == local)
            {
                return;
            }

            ClearHugPocketSlot();
            try
            {
                if (_itemData == null) _itemData = new ItemInstanceData(Guid.NewGuid());
                _hugPocketSlot = new ItemSlot(251, local.player);
                _hugPocketSlot.SetItem(_prefabRef, _itemData);
                _hugPocketBoundPrefab = _prefabRef;
                _hugPocketBoundData = _itemData;
                _hugPocketBoundChar = local;
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Bag:HugShare] 挂载原版 ItemPocketBehavior 失败: {ex.Message}");
                ClearHugPocketSlot();
            }
        }

        private void ClearHugPocketSlot()
        {
            if (_hugPocketSlot != null)
            {
                try { _hugPocketSlot.EmptyOut(); } catch { }
                _hugPocketSlot = null;
            }
            _hugPocketBoundPrefab = null;
            _hugPocketBoundData = null;
            _hugPocketBoundChar = null;
        }

        private void RemoveOurSharedBingBongShield(Character local)
        {
            if (!_hugShieldAppliedByUs) return;
            _hugShieldAppliedByUs = false;
            _nextHugShieldRefreshAt = 0f;
            try
            {
                if (local != null && local.refs != null && local.refs.afflictions != null)
                {
                    local.refs.afflictions.RemoveAffliction(Peak.Afflictions.Affliction.AfflictionType.BingBongShield);
                }
            }
            catch { }
        }

        private static void ApplySharedCarryWeight(Character local, float targetWeightUnits)
        {
            if (Mathf.Abs(ActiveSharedCarryWeightUnits - targetWeightUnits) < 0.001f) return;
            ActiveSharedCarryWeightUnits = targetWeightUnits;
            try
            {
                if (local != null && local.refs != null && local.refs.afflictions != null)
                {
                    PeakCompanion.Patches.CompanionSharedWeightPatch.RefreshNow(local.refs.afflictions);
                }
            }
            catch { }
        }

        private void ClearItemHugShares(Character local)
        {
            bool wasSharingParasol = _isHugSharingParasol;
            _isHugSharingParasol = false;
            IsLocalSharingOpenParasol = _parasolGliding && _parasolAutoEmergency;
            ActiveHugShareLabel = string.Empty;
            if (wasSharingParasol && _liveParasolItem != null && !_parasolAutoEmergency)
            {
                _liveParasolItem.holderCharacter = null;
            }
            RemoveOurSharedBingBongShield(local);
            ClearHugPocketSlot();
            ApplySharedCarryWeight(local, 0f);
        }

        private void ClearHugAbilityShare(Character local)
        {
            IsLocalHuggingActive = false;
            ActiveHugGroundedRegenBonusRatio = 0f;
            ClearItemHugShares(local);
        }

        // ======================== 自动伞具防摔 & 阳伞物理滑翔 ========================

        private void FixedUpdate()
        {
            Character local = StateSampler.TryGetLocalCharacter();
            if (local == null || local.data == null)
            {
                ClearHugAbilityShare(null);
                if (_parasolGliding) StopParasolGlide();
                _autoParachuteDeployed = false;
                if (_hasItem && IsMenuSceneName(SceneManager.GetActiveScene().name))
                {
                    ClearSlot(persist: false);
                    _bagOwnerRunId = string.Empty;
                }
                return;
            }

            TickRunPersistence(local);

            // 1) 追踪自动展开的原版降落伞：安全落地/抓墙/抓绳/抓藤后消耗单次降落伞（使用原版 isClimbingAnything）
            if (_autoParachuteDeployed)
            {
                if (local.data.isGrounded || local.data.isClimbingAnything || local.data.dead)
                {
                    _autoParachuteDeployed = false;
                    try { local.refs?.balloons?.SetParachute(false); } catch { }
                    if (_hasItem && _prefabRef != null && _prefabRef.GetComponentInChildren<Peak.ParachuteItem>(true) != null)
                    {
                        ClearSlot();
                        _log?.LogInfo("[Bag:AutoParachute] 玩家已安全着陆或抓住攀爬点，降落伞使用完毕并移除。");
                    }
                }
                return;
            }

            // 2) 伴侣阳伞展开中：
            //    - 手动开伞（_parasolAutoEmergency == false）：平地不再 0.65s 秒收！伴侣常驻撑伞，仅在玩家按 C 贴贴时共享滑翔与防晒；
            //    - 坠落急救自动撑伞（_parasolAutoEmergency == true）：直接救场并在安全着陆或抓墙后自动收伞。
            if (_parasolGliding)
            {
                bool fatalStopped = local.data.dead || local.data.passedOut || local.data.fullyPassedOut;
                bool emergencyDone = _parasolAutoEmergency &&
                    (local.data.isClimbingAnything || (local.data.isGrounded && Time.unscaledTime - _parasolGlideStartTime > 0.65f));

                if (fatalStopped || emergencyDone)
                {
                    StopParasolGlide(local);
                    return;
                }

                // 阳伞视觉位姿已迁至 LateUpdate 与 MainCameraMovement.LateUpdate 相机同步钩子，彻底消除 50Hz/144Hz 错帧抖动！
                bool playerReceivingGlide = _parasolAutoEmergency || _isHugSharingParasol;
                if (playerReceivingGlide && !local.data.isGrounded && !local.data.isClimbingAnything &&
                    local.refs != null && local.refs.movement != null)
                {
                    try
                    {
                        if (!_liveParasolIsNetworked || _liveParasolComp == null || !_liveParasolComp.isOpen ||
                            _liveParasolItem == null || _liveParasolItem.holderCharacter != local)
                        {
                            local.refs.movement.ApplyParasolDrag(_parasolFallbackYDrag, _parasolFallbackXZDrag, false);
                        }
                        if (local.data.fallSeconds > 0.35f) local.data.fallSeconds = 0.35f;
                    }
                    catch { }
                }
                return;
            }

            // 3) 高空坠落优先自动撑伞/开伞（方案 A：可重复/可消耗伞具优先于每局 1 次的绝境抓手！）
            TickAutoGliderRescue(local);
        }

        private void TickAutoGliderRescue(Character local)
        {
            if (!HasAutoGliderProtection || _prefabRef == null || _isRescueHookActive) return;
            if (local.inAirport || local.data.dead || local.data.passedOut || local.data.fullyPassedOut) return;
            if (local.data.isGrounded || local.data.isClimbingAnything || local.data.currentClimbHandle != null) return;
            if (Time.unscaledTime < _autoGliderCooldownUntil) return;

            bool fallingFast = local.data.sinceGrounded >= 0.72f && local.data.avarageVelocity.y < -5.2f;
            bool fallTimed = local.data.fallSeconds >= 0.55f;
            if (!fallingFast && !fallTimed) return;

            float clearance = FallLethalityEstimator.MeasureGroundClearance(local, out _);
            if (clearance < 3.2f && local.data.avarageVelocity.y > -9.5f) return;

            _autoGliderCooldownUntil = Time.unscaledTime + 1.5f;

            if (_prefabRef.GetComponentInChildren<Peak.ParachuteItem>(true) != null)
            {
                if (local.refs != null && local.refs.balloons != null)
                {
                    local.refs.balloons.SetParachute(true);
                    _autoParachuteDeployed = true;
                    local.data.fallSeconds = 0f;
                    var ctrl = GetComponent<CompanionController>();
                    ctrl?.SetExpressionTimed("excited", 4.5f, playVfx: true, forceVfx: true);
                    ctrl?.TriggerEmote("cheer", 1.0f, 1.4f);
                    OnCompanionFeedback?.Invoke(
                        Loc.F("抓稳！{0}已经替你拉开背包里的降落伞啦！", "Hold on! {0} auto-deployed your Parachute!", Loc.Name),
                        "excited");
                    OnNarrativeEvent?.Invoke(
                        "auto_glider_deployed",
                        "high",
                        $"玩家从高空坠落（净空 {clearance:F1}m），你自动展开了背包里的降落伞接住了玩家。");
                    _log?.LogInfo($"[Bag:AutoParachute] 高空坠落自动展开原版降落伞 (clearance={clearance:F1}m, vy={local.data.avarageVelocity.y:F1})");
                }
                return;
            }

            Parasol parasol = _prefabRef.GetComponentInChildren<Parasol>(true);
            if (parasol != null)
            {
                StartParasolGlide(parasol, local, autoTriggered: true);
            }
        }

        private void StartParasolGlide(Parasol parasolPrefab, Character local, bool autoTriggered)
        {
            StopParasolGlide(local, immediateDestroy: true);

            _parasolFallbackYDrag = parasolPrefab != null && parasolPrefab.extraYDrag > 0.05f ? parasolPrefab.extraYDrag : 0.85f;
            _parasolFallbackXZDrag = parasolPrefab != null && parasolPrefab.extraXZDrag > 0.02f ? parasolPrefab.extraXZDrag : 0.45f;
            _parasolSinceGroundedOnClose = parasolPrefab != null ? parasolPrefab.sinceGroundedOnClose : 0f;
            _parasolGliding = true;
            _parasolAutoEmergency = autoTriggered;
            _parasolGlideStartTime = Time.unscaledTime;

            SpawnNativeParasolVisual(parasolPrefab, local, bindHolderImmediately: autoTriggered);

            var ctrl = GetComponent<CompanionController>();
            ctrl?.SetExpressionTimed("happy", 5.0f, playVfx: true, forceVfx: true);
            if (autoTriggered)
            {
                OnCompanionFeedback?.Invoke(
                    Loc.F("别怕！{0}撑开包里的阳伞接住你滑翔啦！", "Gotcha! {0} opened the Parasol to glide you safely!", Loc.Name),
                    "happy");
                OnNarrativeEvent?.Invoke(
                    "auto_glider_deployed",
                    "high",
                    "玩家高空下坠时，你自动撑开了背包里的阳伞带着玩家滑翔缓降。");
                _log?.LogInfo("[Bag:AutoParasol] 高空坠落自动撑开原版阳伞滑翔。");
            }
        }

        private void SpawnNativeParasolVisual(Parasol parasolPrefab, Character local, bool bindHolderImmediately)
        {
            Vector3 spawnPos = (_visualAnchor != null ? _visualAnchor.position : transform.position) + Vector3.up * 0.42f;

            // 1) 主路径：实例化真实联机原版 Parasol（保留完整原版模型与动画，走原版 ToggleOpenRPC 全房同步开伞；
            //    手动开伞时 holderCharacter 先置 null，仅按 C 贴贴或高空急救时才绑定 local 由原版 Parasol.FixedUpdate 施力）
            if (_prefabRef != null)
            {
                try
                {
                    GameObject liveGo = SpawnHiddenTempNetworkedItem(
                        _prefabRef,
                        spawnPos,
                        Quaternion.identity,
                        out Item liveItem,
                        keepVisibleInWorld: true,
                        keepPhysics: false);
                    if (liveGo != null && liveItem != null)
                    {
                        liveItem.holderCharacter = bindHolderImmediately ? local : null;
                        Parasol liveParasol = liveGo.GetComponentInChildren<Parasol>(true);
                        _liveParasolGo = liveGo;
                        _liveParasolItem = liveItem;
                        _liveParasolComp = liveParasol;
                        _liveParasolIsNetworked = true;
                        if (liveItem.photonView != null)
                        {
                            try { liveItem.photonView.RPC("ToggleOpenRPC", RpcTarget.All, true); } catch { }
                        }
                        else if (liveParasol != null)
                        {
                            liveParasol.isOpen = true;
                            if (liveParasol.anim != null) liveParasol.anim.SetBool("Open", true);
                        }
                        return;
                    }
                }
                catch (Exception ex)
                {
                    _log?.LogWarning($"[Bag:Parasol] 实例化原版联机阳伞回退至原版模型克隆: {ex.Message}");
                }
            }

            // 2) 离线兜底：直接克隆原版 Parasol 预制体的 openParasol 子网格（绝不用原语球体/圆柱造假伞）
            if (parasolPrefab != null && parasolPrefab.openParasol != null && _visualAnchor != null)
            {
                try
                {
                    GameObject clone = UnityEngine.Object.Instantiate(parasolPrefab.openParasol, _visualAnchor);
                    clone.name = "CompanionNativeParasolClone";
                    clone.transform.localPosition = new Vector3(0f, 0.42f, 0f);
                    clone.transform.localRotation = Quaternion.identity;
                    clone.SetActive(true);
                    ShaderHelper.StripAllColliders(clone);
                    _liveParasolGo = clone;
                    _liveParasolItem = null;
                    _liveParasolComp = null;
                    _liveParasolIsNetworked = false;
                }
                catch { }
            }
        }

        /// <summary>
        /// 渲染帧/相机同步锁位更新原版展开阳伞的位姿（由 CompanionController.LateUpdate 与
        /// MainCameraMovement.LateUpdate Postfix 调用，彻底消除 FixedUpdate 50Hz 与第一人称相机错帧导致的剧烈抖动）：
        /// - 第一人称贴贴共享时：刚性锚定在相机水平正上方微偏伴侣侧，不随布娃娃头部晃动，0 错帧、0 抖动；
        /// - 第三人称或高空急救撑伞时：平滑对齐玩家头顶上方并朝向玩家水平视线；
        /// - 伴侣独自撑伞时：平滑跟随伴侣本体上方。
        /// </summary>
        public void SyncLiveParasolPose(Character local, Camera mainCam, bool isFirstPersonAttached, int preferredSide)
        {
            if (!_parasolGliding || _liveParasolGo == null) return;

            Vector3 anchorPos;
            Quaternion anchorRot;

            bool overPlayer = (_isHugSharingParasol || _parasolAutoEmergency) && local != null;
            if (overPlayer && mainCam != null && (isFirstPersonAttached || Vector3.Distance(mainCam.transform.position, local.Head) < 0.78f))
            {
                Vector3 flatFwd = Vector3.ProjectOnPlane(mainCam.transform.forward, Vector3.up);
                if (flatFwd.sqrMagnitude < 0.0004f) flatFwd = Vector3.forward;
                flatFwd.Normalize();
                Vector3 flatRight = Vector3.Cross(Vector3.up, flatFwd).normalized;
                float sideSign = preferredSide < 0 ? -1f : 1f;

                anchorPos = mainCam.transform.position + Vector3.up * 0.62f + flatRight * (sideSign * 0.14f) + flatFwd * 0.08f;
                anchorRot = Quaternion.LookRotation(flatFwd, Vector3.up);
            }
            else if (overPlayer)
            {
                Vector3 flatFwd = local.data != null && local.data.lookDirection_Flat.sqrMagnitude > 0.0004f
                    ? local.data.lookDirection_Flat.normalized
                    : Vector3.forward;
                anchorPos = local.Head + Vector3.up * 0.65f;
                anchorRot = Quaternion.LookRotation(flatFwd, Vector3.up);
            }
            else
            {
                anchorPos = (_visualAnchor != null ? _visualAnchor.position : transform.position) + Vector3.up * 0.42f;
                anchorRot = Quaternion.Euler(0f, transform.eulerAngles.y, 0f);
            }

            if (_liveParasolItem != null && _liveParasolItem.rig != null)
            {
                if (_liveParasolItem.rig.interpolation != RigidbodyInterpolation.None)
                {
                    _liveParasolItem.rig.interpolation = RigidbodyInterpolation.None;
                }
            }
            _liveParasolGo.transform.SetPositionAndRotation(anchorPos, anchorRot);
        }

        private void StopParasolGlide(Character local = null, bool immediateDestroy = false)
        {
            bool wasGliding = _parasolGliding;
            bool wasAffectingPlayer = _parasolAutoEmergency || _isHugSharingParasol;
            _parasolGliding = false;
            _parasolAutoEmergency = false;
            _isHugSharingParasol = false;
            IsLocalSharingOpenParasol = false;

            GameObject goToClean = _liveParasolGo;
            Item itemToClose = _liveParasolItem;
            bool wasNetworked = _liveParasolIsNetworked;

            _liveParasolGo = null;
            _liveParasolItem = null;
            _liveParasolComp = null;
            _liveParasolIsNetworked = false;

            if (wasNetworked && itemToClose != null && itemToClose.photonView != null)
            {
                try { itemToClose.photonView.RPC("ToggleOpenRPC", RpcTarget.All, false); } catch { }
            }
            else if (wasGliding && wasAffectingPlayer && local != null && local.data != null)
            {
                // 对齐原版 Parasol.OnClose()：收伞时恢复 sinceGrounded = sinceGroundedOnClose
                local.data.sinceGrounded = _parasolSinceGroundedOnClose;
            }

            if (goToClean != null)
            {
                if (wasNetworked && !immediateDestroy && isActiveAndEnabled)
                {
                    StartCoroutine(CleanupTempNetworkedObjectDelayed(goToClean, 0.25f));
                }
                else
                {
                    try
                    {
                        PhotonView pv = wasNetworked ? goToClean.GetComponent<PhotonView>() : null;
                        if (pv != null && pv.IsMine && PhotonNetwork.InRoom)
                            PhotonNetwork.Destroy(goToClean);
                        else
                            UnityEngine.Object.Destroy(goToClean);
                    }
                    catch
                    {
                        try { UnityEngine.Object.Destroy(goToClean); } catch { }
                    }
                }
            }
        }

        // ======================== 特殊道具执行器（v0.6.0） ========================

        /// <summary>
        /// 100% 遵循《PEAK》原版 RescueHook 使用方式：
        /// - 对队友目标：校验原版射程（range / rangeDownward），从玩家位置发射原版 RPCA_RescueCharacter 拉回队友；
        /// - 对玩家/岩壁目标：沿玩家准星（或显式传入的标点）校验原版射程与 minRaycastDistance，命中队友则拉队友，命中实体地形则直接以真实命中点触发原版 RPCA_RescueWall；
        /// - 完整保留原版钩爪网格（liveHook.claw）、黑绳（RopeRender + liveHook.line）、音效、相机震屏、拉取物理与自动 RPCA_LetGo，零自定义蓝线、零悬空假锚点。
        /// </summary>
        private bool TryUseRescueHookNative(
            Item prefab,
            ItemInstanceData data,
            Character local,
            string targetSpecifier,
            Vector3? pingPoint,
            bool requireExplicitPing,
            out string message)
        {
            if (local == null)
            {
                message = Loc.T("当前不在局内，无法使用救援抓钩。", "Not in-game; cannot use Rescue Hook.");
                return false;
            }

            RescueHook hookPrefab = prefab.GetComponentInChildren<RescueHook>(true);
            float rangeUp = hookPrefab != null && hookPrefab.range > 1f ? hookPrefab.range : 30f;
            float rangeDown = hookPrefab != null && hookPrefab.rangeDownward > 1f ? hookPrefab.rangeDownward : rangeUp;
            float minDist = hookPrefab != null && hookPrefab.minRaycastDistance > 0f ? hookPrefab.minRaycastDistance : 2.0f;

            Character explicitTarget = ItemInspector.ResolveTargetCharacter(targetSpecifier, out string role);
            if (explicitTarget != null && !explicitTarget.IsLocal)
            {
                Vector3 toAlly = explicitTarget.Center - local.Center;
                float allyDist = toAlly.magnitude;
                float allowedRange = toAlly.y < 0f ? rangeDown : rangeUp;
                if (allyDist < minDist)
                {
                    message = Loc.F("队友「{0}」就在你身边，不需要发射救援抓钩。", "Teammate '{0}' is already right next to you.", explicitTarget.characterName);
                    return false;
                }
                if (allyDist > allowedRange)
                {
                    message = Loc.F(
                        "队友「{0}」距离约 {1:0.#}m，超出了救援抓钩原版射程（{2:0.#}m）。",
                        "Teammate '{0}' is ~{1:0.#}m away, beyond Rescue Hook range ({2:0.#}m).",
                        explicitTarget.characterName,
                        allyDist,
                        allowedRange);
                    return false;
                }

                StartCoroutine(RescueHookNativePullRoutine(prefab, data, local, explicitTarget, Vector3.zero));
                message = Loc.F("已按原版方式向队友「{0}」发射救援抓钩，正在拉向你身边！", "Fired Rescue Hook natively at teammate '{0}'!", explicitTarget.characterName);
                _log?.LogInfo($"[Bag:RescueHook] 原版 RPCA_RescueCharacter：target={role} ({explicitTarget.characterName}), dist={allyDist:F2}m");
                return true;
            }

            if (requireExplicitPing && !pingPoint.HasValue)
            {
                message = Loc.T(
                    "你还没有标记抓钩锚点（或上次标点已过期），请先用鼠标中键标记岩壁后再发射救援抓钩。",
                    "No active ping found (or your last ping expired) — middle-click to ping a wall before firing the Rescue Hook.");
                return false;
            }

            // 对玩家/壁面发射：仅在显式要求 useAtPing 时采用标点，否则严格按原版沿主相机准星探测（可命中队友或真实岩壁）
            Vector3 wallHitPoint = Vector3.zero;
            bool hasWallHit = false;
            Character rayHitAlly = null;

            if (pingPoint.HasValue)
            {
                if (!ValidateAndSnapTerrainAnchor(pingPoint.Value, Vector3.up, out Vector3 snappedWall, out _))
                {
                    message = Loc.T(
                        "标点未贴合在可钩住的实体岩壁上，请重新标记实体岩面后再发射救援抓钩。",
                        "The pinged spot is not on solid rock — ping a solid cliff wall before firing the Rescue Hook.");
                    return false;
                }
                Vector3 toPing = snappedWall - local.Center;
                float pingDist = toPing.magnitude;
                float allowedRange = toPing.y < 0f ? rangeDown : rangeUp;
                if (pingDist < minDist)
                {
                    message = Loc.T("标点离你太近了，超出救援抓钩原版最小发射距离。", "Ping is too close for Rescue Hook minimum distance.");
                    return false;
                }
                if (pingDist > allowedRange)
                {
                    message = Loc.F(
                        "标点距离约 {0:0.#}m，超出了救援抓钩原版射程（{1:0.#}m）。",
                        "Ping is ~{0:0.#}m away, beyond Rescue Hook range ({1:0.#}m).",
                        pingDist,
                        allowedRange);
                    return false;
                }
                wallHitPoint = snappedWall;
                hasWallHit = true;
            }
            else
            {
                Camera cam = ScoutCamera.ResolveMainCamera();
                Vector3 rayOrigin = cam != null ? cam.transform.position : local.Head;
                Vector3 rayDir = cam != null && cam.transform.forward.sqrMagnitude > 0.001f
                    ? cam.transform.forward.normalized
                    : (local.data != null && local.data.lookDirection.sqrMagnitude > 0.001f
                        ? local.data.lookDirection.normalized
                        : Vector3.forward);
                float curRange = Vector3.Dot(rayDir, Vector3.up) < 0f ? rangeDown : rangeUp;
                int hitMask = HelperFunctions.GetMask(HelperFunctions.LayerType.AllPhysicalExceptDefault);
                RaycastHit[] hits = Physics.RaycastAll(rayOrigin, rayDir, curRange, hitMask, QueryTriggerInteraction.Ignore);

                float bestDist = float.MaxValue;
                RaycastHit bestHit = default;
                Character bestAlly = null;

                for (int i = 0; i < hits.Length; i++)
                {
                    RaycastHit h = hits[i];
                    if (h.collider == null) continue;
                    if (h.rigidbody != null)
                    {
                        Item hitItem = h.rigidbody.GetComponent<Item>();
                        if (hitItem != null && hitItem.holderCharacter == local) continue;
                    }
                    if (CharacterRagdoll.TryGetCharacterFromCollider(h.collider, out Character hitChar))
                    {
                        if (hitChar == local) continue;
                        if (h.distance < bestDist)
                        {
                            bestDist = h.distance;
                            bestHit = h;
                            bestAlly = hitChar;
                        }
                        continue;
                    }
                    if (h.distance < bestDist)
                    {
                        bestDist = h.distance;
                        bestHit = h;
                        bestAlly = null;
                    }
                }

                if (bestDist < float.MaxValue && Vector3.Distance(rayOrigin, bestHit.point) >= minDist)
                {
                    if (bestAlly != null)
                    {
                        rayHitAlly = bestAlly;
                    }
                    else
                    {
                        wallHitPoint = bestHit.point;
                        hasWallHit = true;
                    }
                }
            }

            if (rayHitAlly != null)
            {
                StartCoroutine(RescueHookNativePullRoutine(prefab, data, local, rayHitAlly, Vector3.zero));
                message = Loc.F("已按原版方式向准星瞄准的队友「{0}」发射救援抓钩！", "Fired Rescue Hook natively at '{0}'!", rayHitAlly.characterName);
                _log?.LogInfo($"[Bag:RescueHook] 原版准星命中队友 RPCA_RescueCharacter：ally={rayHitAlly.characterName}");
                return true;
            }

            if (!hasWallHit)
            {
                message = Loc.F(
                    "准星方向 {0:0.#}m 内没有可钩住的岩壁或队友，请先对准目标后再使用救援抓钩。",
                    "No valid wall or teammate within {0:0.#}m along your aim for the Rescue Hook.",
                    rangeUp);
                return false;
            }

            StartCoroutine(RescueHookNativePullRoutine(prefab, data, local, null, wallHitPoint));
            message = Loc.T("已按原版方式发射救援抓钩！", "Fired Rescue Hook natively!");
            _log?.LogInfo($"[Bag:RescueHook] 原版 RPCA_RescueWall：hit={wallHitPoint}, dist={Vector3.Distance(local.Center, wallHitPoint):F2}m");
            return true;
        }

        private IEnumerator RescueHookNativePullRoutine(Item prefab, ItemInstanceData data, Character local, Character targetAlly, Vector3 wallHitPoint)
        {
            _isRescueHookActive = true;
            bool isWallPull = targetAlly == null;
            var ctrl = GetComponent<CompanionController>();
            ctrl?.SetExpressionTimed("excited", 3.5f, playVfx: true);

            GameObject tempHookGo = null;
            Item liveItem = null;
            RescueHook liveHook = null;
            try
            {
                Vector3 spawnPos = local != null ? local.Center : transform.position;
                tempHookGo = SpawnHiddenTempNetworkedItem(prefab, spawnPos, Quaternion.identity, out liveItem);
                if (tempHookGo != null && liveItem != null && liveItem.photonView != null)
                {
                    ItemInstanceData synced = PrepareSyncedInstanceData(prefab, data);
                    liveItem.photonView.RPC("SetItemInstanceDataRPC", RpcTarget.All, synced);
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Bag:RescueHook] 实例化原版救援抓钩异常: {ex.Message}");
            }

            // 等待 1 帧让新对象 Awake/Start/PhotonView 全房就绪
            yield return null;

            bool firedNative = false;
            try
            {
                if (tempHookGo != null && liveItem != null)
                {
                    liveItem.holderCharacter = local;
                    liveHook = tempHookGo.GetComponentInChildren<RescueHook>(true);
                    if (liveHook != null && liveHook.photonView != null)
                    {
                        // 恢复显示原版抓钩爪（claw），让原版钩爪 + 原版黑绳（RopeRender / line）完整呈现
                        if (liveHook.claw != null)
                        {
                            Renderer[] clawRends = liveHook.claw.GetComponentsInChildren<Renderer>(true);
                            for (int i = 0; i < clawRends.Length; i++)
                            {
                                if (clawRends[i] != null) clawRends[i].enabled = true;
                            }
                        }

                        if (liveHook.rescueShot != null)
                        {
                            Vector3 sfxPos = local != null ? local.Center : tempHookGo.transform.position;
                            for (int i = 0; i < liveHook.rescueShot.Length; i++)
                                liveHook.rescueShot[i]?.Play(sfxPos);
                        }

                        Action_ReduceUses reduceAct = liveItem.GetComponentInChildren<Action_ReduceUses>(true);
                        if (reduceAct != null)
                        {
                            try { reduceAct.RunAction(); } catch { }
                        }

                        if (isWallPull)
                        {
                            liveHook.photonView.RPC("RPCA_RescueWall", RpcTarget.All, false, wallHitPoint);
                            firedNative = true;
                        }
                        else if (targetAlly != null && targetAlly.photonView != null)
                        {
                            liveHook.photonView.RPC("RPCA_RescueCharacter", RpcTarget.All, targetAlly.photonView);
                            firedNative = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Bag:RescueHook] 触发原版 RescueHook RPC 异常: {ex.Message}");
            }

            if (firedNative && liveHook != null)
            {
                // 完全交由原版 RescueHook.FixedUpdate 按 stopPullDistance / maxWallHookTime / stopPullFriendDistance / maxScoutHookTime 自动牵引并松手
                float safetyMaxSec = isWallPull
                    ? Mathf.Clamp(liveHook.maxWallHookTime + 1.0f, 2.0f, 5.0f)
                    : Mathf.Clamp(liveHook.maxScoutHookTime + 1.0f, 2.5f, 5.5f);
                float elapsed = 0f;

                while (elapsed < safetyMaxSec && liveHook != null && tempHookGo != null)
                {
                    elapsed += Time.deltaTime;
                    if (local == null || local.data == null || local.data.dead || local.data.passedOut) break;
                    if (!isWallPull && (targetAlly == null || targetAlly.data == null || targetAlly.data.dead)) break;

                    tempHookGo.transform.position = local.Center;

                    bool stillPulling = true;
                    try
                    {
                        if (RescueHookIsPullingField != null)
                            stillPulling = (bool)RescueHookIsPullingField.GetValue(liveHook);
                    }
                    catch { }
                    if (!stillPulling && elapsed > 0.2f) break;

                    yield return null;
                }

                // 仅在异常中断或超安全上限且原版仍在拉取时兜底收尾
                bool remainingPulling = false;
                try
                {
                    if (liveHook != null && RescueHookIsPullingField != null)
                        remainingPulling = (bool)RescueHookIsPullingField.GetValue(liveHook);
                }
                catch { }
                if (remainingPulling && liveHook != null && liveHook.photonView != null)
                {
                    try { liveHook.photonView.RPC("RPCA_LetGo", RpcTarget.All); } catch { }
                }

                // 等 1 帧让原版 RPCA_LetGo 恢复阻尼与消耗状态
                yield return null;

                // 把原版 Action_ReduceUses 扣减后的真实剩余次数同步回伴侣背包
                if (_hasItem && _prefabRef == prefab)
                {
                    bool consumedAll = liveItem == null || liveItem.consuming || !liveItem.gameObject.activeSelf;
                    if (!consumedAll && liveItem != null && TryReadRemainingUses(liveItem.data, out int postUses))
                    {
                        consumedAll = postUses <= 0;
                    }
                    if (consumedAll)
                    {
                        ClearSlot();
                    }
                    else if (liveItem != null && liveItem.data != null)
                    {
                        _itemData = liveItem.data.Copy();
                        CommitPartialUseChange();
                    }
                }
            }

            if (tempHookGo != null)
            {
                StartCoroutine(CleanupTempNetworkedObjectDelayed(tempHookGo, 0.35f));
            }
            _isRescueHookActive = false;
        }

        private bool TryUseBlowdart(
            Item prefab,
            ItemInstanceData data,
            Character local,
            string targetSpecifier,
            Vector3? pingPoint,
            out Vector3? fireSpot,
            out string message)
        {
            fireSpot = null;
            if (local == null)
            {
                message = Loc.T("当前不在局内，无法发射吹箭。", "Not in-game; cannot fire blowdart.");
                return false;
            }

            Action_RaycastDart dartPrefab = prefab.GetComponentInChildren<Action_RaycastDart>(true);
            float maxDist = dartPrefab != null && dartPrefab.maxDistance > 2f ? dartPrefab.maxDistance : 45f;

            Vector3 origin = transform.position;
            Vector3 endpoint;
            Character hitChar = null;

            // 1) 若指定了队友，优先直接瞄准该队友！
            bool explicitlyNamedTeammate = !string.IsNullOrWhiteSpace(targetSpecifier) &&
                !targetSpecifier.Equals("player", StringComparison.OrdinalIgnoreCase) &&
                !targetSpecifier.Equals("self", StringComparison.OrdinalIgnoreCase) &&
                !targetSpecifier.Equals("local", StringComparison.OrdinalIgnoreCase) &&
                targetSpecifier != "玩家";

            if (explicitlyNamedTeammate)
            {
                Character specified = ItemInspector.ResolveTargetCharacter(targetSpecifier, out _);
                if (specified != null && !specified.data.dead)
                {
                    hitChar = specified;
                    endpoint = specified.Center;
                    fireSpot = Vector3.Lerp(local.Head, specified.Center, 0.35f) + Vector3.up * 0.6f;
                }
                else
                {
                    message = Loc.F("未找到可瞄准的队友「{0}」。", "Could not find target teammate '{0}'.", targetSpecifier);
                    return false;
                }
            }
            else if (pingPoint.HasValue && Vector3.Distance(pingPoint.Value, local.Center) > 1.8f)
            {
                // 2) 若玩家中键标记了远处目标，则朝标记点方向发射（优先命中路径上的队友）
                Vector3 dir = (pingPoint.Value - origin).normalized;
                int terrainMask = HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap);
                float castDist = maxDist;
                endpoint = origin + dir * maxDist;
                if (Physics.Raycast(origin, dir, out RaycastHit wallHit, maxDist, terrainMask, QueryTriggerInteraction.Ignore))
                {
                    castDist = wallHit.distance;
                    endpoint = wallHit.point;
                }

                float radius = dartPrefab != null && dartPrefab.dartCollisionSize > 0.05f ? dartPrefab.dartCollisionSize : 0.45f;
                RaycastHit[] hits = Physics.SphereCastAll(origin, radius, dir, castDist);
                float bestDist = float.MaxValue;
                for (int i = 0; i < hits.Length; i++)
                {
                    if (hits[i].collider == null) continue;
                    if (CharacterRagdoll.TryGetCharacterFromCollider(hits[i].collider, out Character c) &&
                        c != null && !c.IsLocal && hits[i].distance < bestDist)
                    {
                        bestDist = hits[i].distance;
                        hitChar = c;
                        endpoint = hits[i].point;
                    }
                }
                fireSpot = origin + dir * Mathf.Min(2.2f, castDist * 0.4f);
            }
            else
            {
                // 3) 对本地玩家使用吹箭：小鱼作为独立射手飞到玩家身前一点转身瞄准玩家发射
                Vector3 fwdFlat = local.data != null && local.data.lookDirection_Flat.sqrMagnitude > 0.001f
                    ? local.data.lookDirection_Flat.normalized
                    : Vector3.forward;
                origin = local.Head + fwdFlat * 1.35f + Vector3.up * 0.14f;
                endpoint = local.Center;
                hitChar = local;
                fireSpot = origin;
            }

            StartCoroutine(FireNetworkedBlowdartRoutine(prefab, data, local, origin, endpoint, hitChar));

            var ctrl = GetComponent<CompanionController>();
            ctrl?.SetExpressionTimed("happy", 3.5f, playVfx: true);
            message = hitChar != null
                ? (hitChar.IsLocal
                    ? Loc.F("噗！{0}转身向你射出了一发原版吹箭！", "Pffft! {0} turned around and fired a blowdart right at you!", Loc.Name)
                    : Loc.F("噗！{0}向「{1}」射出了一发原版吹箭！", "Pffft! {0} fired a blowdart at '{1}'!", Loc.Name, hitChar.characterName))
                : Loc.F("噗！{0}朝目标方向射出了一发原版吹箭！", "Pffft! {0} fired a blowdart toward the target!", Loc.Name);
            return true;
        }

        private IEnumerator FireNetworkedBlowdartRoutine(Item prefab, ItemInstanceData data, Character local, Vector3 origin, Vector3 endpoint, Character hitChar)
        {
            _isFeedingInProgress = true;
            GameObject tempGo = null;
            Item liveItem = null;
            try
            {
                Vector3 dir = (endpoint - origin).sqrMagnitude > 0.001f ? (endpoint - origin).normalized : Vector3.forward;
                tempGo = SpawnHiddenTempNetworkedItem(prefab, origin, Quaternion.LookRotation(dir, Vector3.up), out liveItem);
                if (tempGo != null && liveItem != null && liveItem.photonView != null)
                {
                    ItemInstanceData synced = PrepareSyncedInstanceData(prefab, data);
                    liveItem.photonView.RPC("SetItemInstanceDataRPC", RpcTarget.All, synced);
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Bag:Blowdart] 实例化临时吹箭异常: {ex.Message}");
            }

            // 等 1 帧确保新实例的 PhotonView 与组件初始化完毕，再走原版 RPC_DartImpact + Action_ReduceUses
            yield return null;

            bool firedOk = false;
            try
            {
                if (tempGo != null && liveItem != null)
                {
                    liveItem.holderCharacter = local;
                    Action_RaycastDart dart = tempGo.GetComponentInChildren<Action_RaycastDart>(true);
                    int targetViewId = hitChar != null && hitChar.photonView != null ? hitChar.photonView.ViewID : -1;
                    if (dart != null && dart.photonView != null)
                    {
                        if (dart.shotSFX != null)
                        {
                            try { dart.shotSFX.Play(origin); } catch { }
                        }
                        dart.photonView.RPC("RPC_DartImpact", RpcTarget.All, targetViewId, origin, endpoint);
                        Action_ReduceUses ru = liveItem.GetComponentInChildren<Action_ReduceUses>(true);
                        if (ru != null) { try { ru.RunAction(); } catch { } }
                        Action_Consume ac = liveItem.GetComponentInChildren<Action_Consume>(true);
                        if (ac != null) { try { ac.RunAction(); } catch { } }
                        firedOk = true;
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Bag:Blowdart] 原版 RPC_DartImpact 异常: {ex.Message}");
            }

            yield return null;

            if (firedOk && _hasItem && _prefabRef == prefab)
            {
                bool consumedAll = liveItem == null || liveItem.consuming || !liveItem.gameObject.activeSelf;
                if (!consumedAll && liveItem != null && TryReadRemainingUses(liveItem.data, out int postUses))
                {
                    consumedAll = postUses <= 0;
                }
                if (consumedAll)
                {
                    ClearSlot();
                }
                else if (liveItem != null && liveItem.data != null)
                {
                    _itemData = liveItem.data.Copy();
                    CommitPartialUseChange();
                }
            }

            _isFeedingInProgress = false;
            if (tempGo != null)
            {
                StartCoroutine(CleanupTempNetworkedObjectDelayed(tempGo, 0.55f));
            }
        }

        private bool TryUseGlider(Item prefab, Character local, out string message)
        {
            if (local == null || local.data == null)
            {
                message = Loc.T("当前不在局内。", "Not in-game.");
                return false;
            }

            Parasol parasol = prefab.GetComponentInChildren<Parasol>(true);
            if (parasol != null)
            {
                if (_parasolGliding)
                {
                    StopParasolGlide(local);
                    message = Loc.F("{0}已收起阳伞。", "{0} closed the Parasol.", Loc.Name);
                }
                else
                {
                    StartParasolGlide(parasol, local, autoTriggered: false);
                    message = Loc.F("{0}已撑开原版阳伞！按 C 与{0}贴贴即可共享滑翔与防晒（同步分摊原版负重），再次点击可收伞。", "{0} opened the Parasol! Hug (C) to share gliding, sun-shade & CarryWeight.", Loc.Name);
                }
                return true;
            }

            if (prefab.GetComponentInChildren<Peak.ParachuteItem>(true) != null)
            {
                if (!local.data.isGrounded && !local.data.isClimbingAnything && local.refs != null && local.refs.balloons != null)
                {
                    local.refs.balloons.SetParachute(true);
                    _autoParachuteDeployed = true;
                    local.data.fallSeconds = 0f;
                    message = Loc.F("{0}已立即为你拉开降落伞！", "{0} deployed your Parachute!", Loc.Name);
                    return true;
                }
                message = CurrentBalanceRules.AllowAutoGliderDeploy
                    ? Loc.F(
                        "降落伞已处于高空自动待命状态：一旦从高处坠落，{0}会优先替你开伞（保住绝境抓手）！",
                        "Parachute is armed for auto-deploy: if you fall from height, {0} will open it automatically!",
                        Loc.Name)
                    : Loc.F(
                        "多人平衡模式：降落伞不会自动秒开，请在空中主动触发或喊{0}开伞！",
                        "Co-op Balanced: Auto-deploy is off; trigger or ask {0} to open the Parachute mid-air!",
                        Loc.Name);
                return true;
            }

            message = Loc.T("当前伞具已待命。", "Glider ready.");
            return true;
        }

        private bool TryUseHazardThrow(
            Item prefab,
            ItemInstanceData data,
            Character local,
            Vector3? pingPoint,
            Vector3? pingNormal,
            bool confirmed,
            bool requireExplicitPing,
            out Vector3? throwSpot,
            out string message)
        {
            throwSpot = null;
            if (local == null)
            {
                message = Loc.T("当前不在局内。", "Not in-game.");
                return false;
            }

            if (requireExplicitPing && !pingPoint.HasValue)
            {
                message = Loc.T(
                    "你还没有标记投掷落点（或上次标点已过期），请先用鼠标中键标记远处目标再投掷。",
                    "No active ping found (or your last ping expired) — middle-click to ping a distant spot before throwing.");
                return false;
            }

            Vector3 targetPos;
            if (pingPoint.HasValue)
            {
                targetPos = pingPoint.Value + (pingNormal ?? Vector3.up) * 0.45f;
                if (!confirmed && Vector3.Distance(local.Center, targetPos) < 4.5f)
                {
                    message = Loc.T(
                        "标记点离你太近了（< 4.5m），扔炸药/蜂巢会炸伤自己！请标记更远处再丢，或二次确认强制投放。",
                        "Marked spot is too close (< 4.5m)! Ping somewhere farther away or confirm explicitly.");
                    return false;
                }
            }
            else
            {
                Camera cam = ScoutCamera.ResolveMainCamera();
                Vector3 origin = cam != null ? cam.transform.position : local.Head;
                Vector3 fwd = cam != null ? cam.transform.forward : (local.data != null ? local.data.lookDirection.normalized : Vector3.forward);
                int mask = HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap);
                if (Physics.Raycast(origin, fwd, out RaycastHit hit, 22f, mask, QueryTriggerInteraction.Ignore) && hit.distance >= 4.5f)
                {
                    targetPos = hit.point + hit.normal * 0.4f;
                }
                else
                {
                    targetPos = origin + fwd * 12f + Vector3.up * 1.2f;
                }
            }

            try
            {
                // 从玩家与目标之间的中远点抛出，避免在玩家脸前引爆
                Vector3 launchPos = Vector3.Lerp(local.Head + Vector3.up * 0.6f, targetPos + Vector3.up * 1.2f, 0.72f);
                Vector3 throwVec = (targetPos - launchPos).normalized * 11.5f + Vector3.up * 2.2f;
                bool isDynamite = prefab.GetComponentInChildren<Dynamite>(true) != null;
                string cleanName = prefab.name.Replace("(Clone)", "").Trim();
                int localViewId = local.photonView != null ? local.photonView.ViewID : -1;

                // 1) 联机非房主 + 已装 Mod 房主：由房主权威生成房间高危物并延迟 1 帧点燃炸药（全员同步且绝不刷物）
                if (ShouldUseMasterItemRelay() &&
                    PhotonSync.Instance.RequestMasterSpawnItem(
                        MasterItemRelay.SpawnModeHazardThrow,
                        prefab.itemID,
                        cleanName,
                        data,
                        launchPos,
                        Quaternion.identity,
                        throwVec,
                        Vector3.zero,
                        intParam1: localViewId,
                        boolParam1: isDynamite))
                {
                    throwSpot = launchPos;
                    var ctrlRelay = GetComponent<CompanionController>();
                    ctrlRelay?.SetExpressionTimed("surprised", 4.0f, playVfx: true, forceVfx: true);
                    message = isDynamite
                        ? Loc.F("{0}已飞去远处点燃炸药并远远丢出，快躲好！", "{0} flew out, lit the Dynamite, and tossed it safely away!", Loc.Name)
                        : Loc.F("{0}已把「{1}」飞往远处目标点丢了出去！", "{0} flew out and threw '{1}' at the distant target!", Loc.Name, _cachedInfo?.Name ?? Loc.T("投掷物", "item"));
                    return true;
                }

                // 2) 房主 / 离线 / 野房非房主：非炸药自动安排交权防刷物，炸药保留归属直至倒计时引爆销毁
                if (!TrySpawnWorldItemLocalDirect(
                    prefab,
                    data,
                    launchPos,
                    out Item item,
                    out string err,
                    scheduleHandoverToMaster: !isDynamite,
                    handoverDelaySec: 0.45f))
                {
                    message = Loc.F("联网投放投掷物失败：{0}", "Failed to instantiate throwable: {0}", err);
                    return false;
                }

                if (item != null)
                {
                    GetComponent<CompanionPrankController>()?.RegisterCompanionIgnoredItem(item, 3.5f);
                    if (item.rig != null)
                    {
                        item.rig.isKinematic = false;
                        item.rig.linearVelocity = throwVec;
                    }
                    MasterItemRelay.ForceSyncItemPhysics(item, 14);
                    CompanionPrankController.ApplyThrownDataForCompanion(item, local, aimedAtLocalPlayer: false);
                    if (isDynamite)
                    {
                        // 延迟 1 帧待远端 Awake/Start 就绪后再发 SetFlareLitRPC，杜绝炸药引信未同步
                        StartCoroutine(LightDynamiteNextFrameRoutine(item));
                    }
                }

                throwSpot = launchPos;
                var ctrl = GetComponent<CompanionController>();
                ctrl?.SetExpressionTimed("surprised", 4.0f, playVfx: true, forceVfx: true);
                message = isDynamite
                    ? Loc.F("{0}已飞去远处点燃炸药并远远丢出，快躲好！", "{0} flew out, lit the Dynamite, and tossed it safely away!", Loc.Name)
                    : Loc.F("{0}已把「{1}」飞往远处目标点丢了出去！", "{0} flew out and threw '{1}' at the distant target!", Loc.Name, _cachedInfo?.Name ?? Loc.T("投掷物", "item"));
                return true;
            }
            catch (Exception ex)
            {
                message = Loc.F("投掷道具异常：{0}", "Hazard throw error: {0}", ex.Message);
                return false;
            }
        }

        private IEnumerator LightDynamiteNextFrameRoutine(Item item)
        {
            yield return null;
            if (item == null) yield break;
            try
            {
                Dynamite dyn = item.GetComponentInChildren<Dynamite>(true);
                dyn?.LightFlare();
            }
            catch { }
        }

        private bool TryUseThrowableItem(
            Item prefab,
            ItemInstanceData data,
            Character local,
            string targetSpecifier,
            Vector3? pingPoint,
            Vector3? pingNormal,
            bool requireExplicitPing,
            out Vector3? throwSpot,
            out string message)
        {
            throwSpot = null;
            message = string.Empty;
            if (local == null)
            {
                message = Loc.T("当前不在局内。", "Not in-game.");
                return false;
            }

            string itemName = _cachedInfo != null ? _cachedInfo.Name : GetSafeItemName(prefab);
            bool isSlipTrap = prefab != null && (
                prefab.GetComponentInChildren<BananaPeel>(true) != null ||
                prefab.GetComponentInChildren<SlipperyJellyfish>(true) != null);
            bool isBreakable = prefab != null && prefab.GetComponentInChildren<Breakable>(true) != null;

            Character targetChar = null;
            string targetRole = "player";
            if (!pingPoint.HasValue)
            {
                targetChar = ItemInspector.ResolveTargetCharacter(targetSpecifier, out targetRole);
                if (targetChar == null)
                {
                    targetChar = local;
                    targetRole = "player";
                }
            }

            int terrainMask = HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap);

            // 1) 地面滑倒陷阱（香蕉皮 / 滑溜水母）：严格校验实体地面落点，绝不悬空丢进深渊空放！
            if (isSlipTrap)
            {
                if (requireExplicitPing && !pingPoint.HasValue)
                {
                    message = Loc.F(
                        "你还没有标记放置位置（或上次标点已过期），请先用鼠标中键标记地面后再放「{0}」。",
                        "No active ping found — middle-click to ping solid ground before placing '{0}'.",
                        itemName);
                    return false;
                }

                Vector3 placePos;
                Vector3 tossVel;
                string destLabel;

                if (pingPoint.HasValue)
                {
                    Vector3 rawN = pingNormal.HasValue && pingNormal.Value.sqrMagnitude > 0.001f ? pingNormal.Value.normalized : Vector3.up;
                    if (!ValidateAndSnapTerrainAnchor(pingPoint.Value, rawN, out Vector3 snappedTrapPos, out Vector3 snappedTrapN) || snappedTrapN.y < 0.25f)
                    {
                        message = Loc.F(
                            "标记位置不是可供摆放「{0}」的实体地面，请重新标记平缓地面。",
                            "The pinged spot is not flat solid ground for '{0}' — ping a ground surface instead.",
                            itemName);
                        return false;
                    }
                    placePos = snappedTrapPos + snappedTrapN * 0.24f;
                    tossVel = Vector3.down * 1.2f;
                    destLabel = Loc.T("标记点地面", "the pinged ground");
                }
                else
                {
                    Vector3 fwd = targetChar.data != null && targetChar.data.lookDirection_Flat.sqrMagnitude > 0.001f
                        ? targetChar.data.lookDirection_Flat.normalized
                        : targetChar.transform.forward;
                    Vector3 probeTop = targetChar.Center + fwd * 1.45f + Vector3.up * 0.65f;
                    if (Physics.Raycast(probeTop, Vector3.down, out RaycastHit floorHit, 4.0f, terrainMask, QueryTriggerInteraction.Ignore))
                    {
                        placePos = floorHit.point + floorHit.normal * 0.16f;
                    }
                    else if (Physics.Raycast(targetChar.Center + Vector3.up * 0.35f, Vector3.down, out RaycastHit underHit, 4.0f, terrainMask, QueryTriggerInteraction.Ignore))
                    {
                        placePos = underHit.point + underHit.normal * 0.16f;
                    }
                    else
                    {
                        message = Loc.F(
                            "脚下与前方均没有实体地面，无法摆放「{0}」（已防止空丢进悬崖）。",
                            "No solid ground ahead or underfoot to place '{0}' — refused to avoid dropping it off a cliff.",
                            itemName);
                        return false;
                    }
                    tossVel = fwd * 1.4f + Vector3.up * 0.45f;
                    string who = targetChar.IsLocal
                        ? (!string.IsNullOrWhiteSpace(targetChar.characterName)
                            ? Loc.F("玩家「{0}」", "'{0}'", targetChar.characterName)
                            : Loc.T("玩家", "you"))
                        : Loc.F("队友「{0}」", "teammate '{0}'", targetChar.characterName);
                    destLabel = Loc.F("{0}脚前地面", "the ground ahead of {0}", who);
                }

                string cleanTrapName = prefab.name.Replace("(Clone)", "").Trim();
                bool trapDispatchedByMaster = ShouldUseMasterItemRelay() &&
                    PhotonSync.Instance.RequestMasterSpawnItem(
                        MasterItemRelay.SpawnModeWorldItem,
                        prefab.itemID,
                        cleanTrapName,
                        data,
                        placePos,
                        Quaternion.identity,
                        tossVel,
                        Vector3.zero,
                        intParam1: local.photonView != null ? local.photonView.ViewID : -1,
                        boolParam1: true,
                        boolParam2: false);

                if (!trapDispatchedByMaster)
                {
                    if (!TrySpawnWorldItemLocalDirect(prefab, data, placePos, out Item trapItem, out string err, scheduleHandoverToMaster: true, handoverDelaySec: 0.25f))
                    {
                        message = Loc.F("投放「{0}」失败：{1}", "Failed to place '{0}': {1}", itemName, err);
                        return false;
                    }

                    if (trapItem != null && trapItem.rig != null)
                    {
                        try
                        {
                            trapItem.rig.isKinematic = false;
                            trapItem.rig.linearVelocity = tossVel;
                            MasterItemRelay.ForceSyncItemPhysics(trapItem, 12);
                        }
                        catch { }
                    }
                }

                throwSpot = placePos + Vector3.up * 0.35f;
                var ctrl = GetComponent<CompanionController>();
                ctrl?.TriggerEmote("wiggle", 0.7f, 0.75f);
                message = Loc.F("{0}已把「{1}」悄悄丢在{2}。", "{0} tossed '{1}' onto {2}.", Loc.Name, itemName, destLabel);
                return true;
            }

            // 2) 抛物线投掷物（架子菇 / 弹跳菇 / 疗愈菇 / 仙人球 / 雪球 / 毒蝎 / 篮球 / 飞盘 / 椰子 / 棋子杂物）：真实重力抛物线丢向标记点或目标角色
            ShelfShroom shelfComp = prefab != null ? prefab.GetComponentInChildren<ShelfShroom>(true) : null;
            bool isShelfShroom = shelfComp != null;
            Vector3 aimPos;
            Vector3 launchPos;
            bool aimedAtLocal = false;
            string aimLabel;

            if (isShelfShroom)
            {
                // 撞击展开类真菌（架子菇 / 弹跳菇 / 疗愈菇）：严格要求命中真实实体岩壁或地面，杜绝悬崖边望空直接丢进深渊空放！
                var shroomOpt = new DeploySurfaceOptions
                {
                    MaxRange = 24f,
                    CrosshairSearchRange = 18f,
                    MaxPingRange = 24f,
                    MaxPingAgeSec = 30f,
                    PreferWall = shelfComp.stickToNormal,
                    RequireExplicitPing = requireExplicitPing,
                    AllowFreshAutoPing = true,
                    AllowCliffLipFallback = !shelfComp.stickToNormal,
                    RequireCliffDropOffForLip = false,
                    AllowUnderFeetFallback = !shelfComp.stickToNormal,
                    AllowFrontWallFallback = true,
                    AllowClimbingWallFallback = shelfComp.stickToNormal,
                    MinNormalY = shelfComp.stickToNormal ? -0.60f : -0.25f,
                    MaxNormalYForFallback = 1.0f,
                    MaxSlopeAngleFromUp = 0f,
                    IsCoopHandLimited = false,
                    ToolLabelZh = itemName,
                    ToolLabelEn = itemName,
                    ExtraHintZh = string.Empty,
                    ExtraHintEn = string.Empty
                };

                if (!TryResolveToolDeployPoint(local, pingPoint, pingNormal, shroomOpt, out Vector3 shroomHitPos, out Vector3 shroomHitNormal, out string shroomErr))
                {
                    message = shroomErr;
                    return false;
                }

                aimPos = shroomHitPos - shroomHitNormal * 0.12f;
                Vector3 compPos = transform.position + Vector3.up * 0.2f;
                float d = Vector3.Distance(compPos, aimPos);
                if (d < 1.8f)
                {
                    launchPos = shroomHitPos + shroomHitNormal * 1.9f + Vector3.up * 0.35f;
                    // 若退后起投点撞进背后岩壁，则缩回至安全净空位置
                    if (Physics.Linecast(shroomHitPos + shroomHitNormal * 0.12f, launchPos, out RaycastHit backHit, terrainMask, QueryTriggerInteraction.Ignore))
                    {
                        launchPos = Vector3.Lerp(shroomHitPos + shroomHitNormal * 0.12f, backHit.point, 0.8f);
                    }
                }
                else
                {
                    launchPos = compPos;
                }

                aimLabel = pingPoint.HasValue
                    ? Loc.T("标记岩壁/地面", "the pinged surface")
                    : (Mathf.Abs(shroomHitNormal.y) < 0.65f ? Loc.T("前方岩壁", "the wall ahead") : Loc.T("前方地面", "the ground ahead"));
            }
            else if (requireExplicitPing && !pingPoint.HasValue)
            {
                message = Loc.F(
                    "你还没有标记投掷落点（或上次标点已过期），请先用鼠标中键标记目标位置后再投出「{0}」。",
                    "No active ping found — middle-click to ping a target spot before throwing '{0}'.",
                    itemName);
                return false;
            }
            else if (pingPoint.HasValue)
            {
                Vector3 pn = pingNormal.HasValue && pingNormal.Value.sqrMagnitude > 0.001f ? pingNormal.Value.normalized : Vector3.up;
                aimPos = pingPoint.Value + pn * 0.25f;
                Vector3 compPos = transform.position + Vector3.up * 0.2f;
                float d = Vector3.Distance(compPos, aimPos);
                launchPos = d < 1.2f ? aimPos + Vector3.up * 1.1f : compPos;
                aimLabel = Loc.T("标记点", "the pinged spot");
            }
            else if (isBreakable && targetChar != null && targetChar.IsLocal)
            {
                // 对玩家使用整颗可摔碎物（如整颗椰子）：往玩家面前空地/岩石用力摔下去直接敲开，无实体地面时拒绝防掉下悬崖！
                Vector3 fwd = targetChar.data != null && targetChar.data.lookDirection_Flat.sqrMagnitude > 0.001f
                    ? targetChar.data.lookDirection_Flat.normalized
                    : targetChar.transform.forward;
                Vector3 groundProbe = targetChar.Center + fwd * 2.4f + Vector3.up * 1.2f;
                if (Physics.Raycast(groundProbe, Vector3.down, out RaycastHit gHit, 6f, terrainMask, QueryTriggerInteraction.Ignore))
                {
                    aimPos = gHit.point + gHit.normal * 0.08f;
                }
                else if (Physics.Raycast(targetChar.Center + Vector3.up * 0.35f, Vector3.down, out RaycastHit selfHit, 4f, terrainMask, QueryTriggerInteraction.Ignore))
                {
                    aimPos = selfHit.point + selfHit.normal * 0.08f;
                }
                else
                {
                    message = Loc.F(
                        "前方与脚下没有可供摔开「{0}」的实体地面，请站稳地面后再试。",
                        "No solid ground ahead or underfoot to crack open '{0}' — stand on solid ground first.",
                        itemName);
                    return false;
                }
                launchPos = aimPos + Vector3.up * 2.2f - fwd * 0.9f;
                aimLabel = Loc.T("玩家面前地面（尝试摔开）", "the ground ahead to crack it open");
            }
            else
            {
                aimedAtLocal = targetChar.IsLocal;
                aimPos = Vector3.Lerp(targetChar.Center, targetChar.Head, 0.45f);
                Vector3 away = transform.position - aimPos;
                away.y = 0f;
                if (away.sqrMagnitude < 0.04f)
                {
                    away = targetChar.data != null && targetChar.data.lookDirection_Flat.sqrMagnitude > 0.001f
                        ? targetChar.data.lookDirection_Flat.normalized
                        : targetChar.transform.forward;
                }
                else
                {
                    away.Normalize();
                }

                float curDist = Vector3.Distance(transform.position, aimPos);
                launchPos = curDist < 1.9f
                    ? aimPos + away * 2.15f + Vector3.up * 0.55f
                    : transform.position + Vector3.up * 0.25f;

                aimLabel = targetChar.IsLocal
                    ? (!string.IsNullOrWhiteSpace(targetChar.characterName)
                        ? Loc.F("玩家「{0}」", "'{0}'", targetChar.characterName)
                        : Loc.T("你", "you"))
                    : Loc.F("队友「{0}」", "teammate '{0}'", targetChar.characterName);
            }

            Vector3 g = Physics.gravity;
            float dist = Vector3.Distance(launchPos, aimPos);
            float flightTime = Mathf.Clamp(dist / (isShelfShroom ? 14.0f : 11.5f), 0.16f, 0.85f);
            Vector3 launchVel = (aimPos - launchPos - 0.5f * g * (flightTime * flightTime)) / flightTime;
            float minRequiredSpd = isShelfShroom ? Mathf.Max(11.5f, shelfComp.minBreakVelocity + 3.5f) : 5.5f;
            float spd = launchVel.magnitude;
            if (spd > 20f) launchVel = launchVel.normalized * 20f;
            else if (spd < minRequiredSpd) launchVel = (aimPos - launchPos).normalized * Mathf.Max(7.5f, minRequiredSpd) + Vector3.up * (isShelfShroom ? 0.8f : 1.4f);
            Vector3 angVel = UnityEngine.Random.insideUnitSphere * 8.5f;

            string cleanProjName = prefab.name.Replace("(Clone)", "").Trim();
            bool projDispatchedByMaster = ShouldUseMasterItemRelay() &&
                PhotonSync.Instance.RequestMasterSpawnItem(
                    MasterItemRelay.SpawnModeWorldItem,
                    prefab.itemID,
                    cleanProjName,
                    data,
                    launchPos,
                    Quaternion.identity,
                    launchVel,
                    angVel,
                    intParam1: local.photonView != null ? local.photonView.ViewID : -1,
                    boolParam1: true,
                    boolParam2: aimedAtLocal);

            if (!projDispatchedByMaster)
            {
                if (!TrySpawnWorldItemLocalDirect(prefab, data, launchPos, out Item projItem, out string spawnErr, scheduleHandoverToMaster: true, handoverDelaySec: 0.75f))
                {
                    message = Loc.F("投掷「{0}」失败：{1}", "Failed to throw '{0}': {1}", itemName, spawnErr);
                    return false;
                }

                try
                {
                    if (projItem != null)
                    {
                        if (projItem.rig != null)
                        {
                            projItem.rig.isKinematic = false;
                            projItem.rig.linearVelocity = launchVel;
                            projItem.rig.angularVelocity = angVel;
                        }
                        MasterItemRelay.ForceSyncItemPhysics(projItem, 14);
                        CompanionPrankController.ApplyThrownDataForCompanion(projItem, local, aimedAtLocal);
                    }
                }
                catch (Exception ex)
                {
                    _log?.LogWarning($"[Bag:Throw] 施加抛物线初速度异常: {ex.Message}");
                }
            }

            throwSpot = launchPos;
            var ctrl2 = GetComponent<CompanionController>();
            ctrl2?.TriggerEmote("cheer", 0.7f, 0.75f);
            message = Loc.F("{0}已将背包里的「{1}」抛向{2}。", "{0} threw '{1}' from bag toward {2}.", Loc.Name, itemName, aimLabel);
            _log?.LogInfo($"[Bag:Throw] {message}");
            return true;
        }

        private bool TryUseHighCostConfirmed(
            Item prefab,
            ItemInstanceData data,
            Character local,
            Vector3? pingPoint,
            Vector3? pingNormal,
            bool confirmed,
            out Vector3? actionMoveSpot,
            out string message)
        {
            actionMoveSpot = null;
            string itemName = _cachedInfo != null ? _cachedInfo.Name : prefab.name;

            if (!confirmed)
            {
                message = Loc.F(
                    "【高代价确认】「{0}」会触发不可逆传送效果！绝不自动执行，请明确二次确认（或传 confirm=true）。",
                    "[High-Cost Confirm] '{0}' triggers an irreversible warp! Please confirm explicitly (confirm=true).",
                    itemName);
                return false;
            }

            if (local == null)
            {
                message = Loc.T("当前不在局内。", "Not in-game.");
                return false;
            }

            try
            {
                // 1) 投掷传送物（Peak.WarpOnThrow）：走真实物理抛掷 + 原版 RPC_SetThrownData，撞击地形后由原版 WarpOnThrow.OnCollisionEnter 触发原生拖尾、音效与传送！
                //    非房主时经房主权威生成房间物品（MasterClient 拥有 IsMine），彻底绕开 WarpPlayerRPC 仅房主限制！
                Peak.WarpOnThrow warpThrow = prefab.GetComponentInChildren<Peak.WarpOnThrow>(true);
                if (warpThrow != null)
                {
                    Camera cam = ScoutCamera.ResolveMainCamera();
                    Vector3 aimDir = cam != null
                        ? cam.transform.forward
                        : (local.data != null && local.data.lookDirection.sqrMagnitude > 0.001f ? local.data.lookDirection.normalized : Vector3.forward);
                    Vector3 launchPos = local.Head + aimDir * 0.75f + Vector3.up * 0.15f;
                    Vector3 launchVel;
                    if (pingPoint.HasValue)
                    {
                        Vector3 targetPos = pingPoint.Value + (pingNormal ?? Vector3.up) * 0.15f;
                        float dist = Vector3.Distance(launchPos, targetPos);
                        float flightTime = Mathf.Clamp(dist / 15.0f, 0.22f, 1.05f);
                        launchVel = (targetPos - launchPos - 0.5f * Physics.gravity * (flightTime * flightTime)) / flightTime;
                        float minReq = Mathf.Max(8.5f, warpThrow.minVelocity + 2.5f);
                        if (launchVel.magnitude < minReq) launchVel = (targetPos - launchPos).normalized * minReq + Vector3.up * 1.6f;
                        else if (launchVel.magnitude > 24f) launchVel = launchVel.normalized * 24f;
                    }
                    else
                    {
                        float spd = Mathf.Max(14.5f, warpThrow.minVelocity + 4.0f);
                        launchVel = aimDir * spd + Vector3.up * 2.4f;
                    }

                    string cleanName = prefab.name.Replace("(Clone)", "").Trim();
                    int localViewId = local.photonView != null ? local.photonView.ViewID : -1;
                    bool relayed = ShouldUseMasterItemRelay() &&
                        PhotonSync.Instance.RequestMasterSpawnItem(
                            MasterItemRelay.SpawnModeWorldItem,
                            prefab.itemID,
                            cleanName,
                            data,
                            launchPos,
                            Quaternion.identity,
                            launchVel,
                            Vector3.zero,
                            intParam1: localViewId,
                            boolParam1: true,
                            boolParam2: false);

                    if (!relayed)
                    {
                        if (!TrySpawnWorldItemLocalDirect(prefab, data, launchPos, out Item orb, out string err, scheduleHandoverToMaster: true, handoverDelaySec: 0.08f))
                        {
                            message = Loc.F("抛出「{0}」失败：{1}", "Failed to throw '{0}': {1}", itemName, err);
                            return false;
                        }
                        if (orb != null)
                        {
                            if (orb.rig != null)
                            {
                                orb.rig.isKinematic = false;
                                orb.rig.linearVelocity = launchVel;
                            }
                            MasterItemRelay.ForceSyncItemPhysics(orb, 14);
                            CompanionPrankController.ApplyThrownDataForCompanion(orb, local, aimedAtLocalPlayer: false);
                        }
                    }

                    ClearSlot();
                    actionMoveSpot = launchPos;
                    message = Loc.F("{0}已按确认为你抛出「{1}」，落点碰撞后将原版传送过去！", "{0} threw '{1}' as confirmed — you'll warp natively on impact!", Loc.Name, itemName);
                    return true;
                }

                // 2) 传送到随机存活队友（Action_WarpToRandomPlayer）：预检距离条件后交由统一原生触发器（含原生 WarpCompassVFX / 音效 / 房主传送代理）
                Action_WarpToRandomPlayer warpPlayer = prefab.GetComponentInChildren<Action_WarpToRandomPlayer>(true);
                if (warpPlayer != null)
                {
                    if (PickEligibleWarpTeammate(local, warpPlayer.minimumDistance) == null)
                    {
                        message = Loc.T("当前没有符合距离条件的存活队友可以传送。", "No eligible alive teammates to warp to.");
                        return false;
                    }
                    return TryTriggerNativeBagItem(local, "player", pingPoint, pingNormal, confirmed: true, out actionMoveSpot, out message);
                }

                // 3) 传送群落（Action_WarpToBiome）及任意其它已确认原生传送动作：交由统一原生触发器执行
                if (prefab.GetComponentInChildren<Action_WarpToBiome>(true) != null ||
                    prefab.GetComponentInChildren<ItemAction>(true) != null)
                {
                    return TryTriggerNativeBagItem(local, "player", pingPoint, pingNormal, confirmed: true, out actionMoveSpot, out message);
                }

                // 4) 兜底：无可执行动作的特殊高代价道具安全交还玩家亲自操作
                return TryDropForPlayerToUse(local, prefab, data, _cachedInfo, out actionMoveSpot, out message);
            }
            catch (Exception ex)
            {
                message = Loc.F("触发高代价道具异常：{0}", "High-cost item error: {0}", ex.Message);
                return false;
            }
        }

        private static bool ConsumeOneUseOrClear(Item prefab, ItemInstanceData data)
        {
            int totalUses = prefab != null && prefab.totalUses > 0 ? prefab.totalUses : 0;
            if (data != null)
            {
                if (!data.TryGetDataEntry(DataEntryKey.ItemUses, out OptionableIntItemData usesEntry) || usesEntry == null)
                {
                    if (totalUses > 1)
                    {
                        usesEntry = data.RegisterNewEntry<OptionableIntItemData>(DataEntryKey.ItemUses);
                        usesEntry.HasData = true;
                        usesEntry.Value = totalUses;
                    }
                }
                else if (!usesEntry.HasData && totalUses > 1)
                {
                    usesEntry.HasData = true;
                    usesEntry.Value = totalUses;
                }

                if (usesEntry != null && usesEntry.HasData && usesEntry.Value > 1)
                {
                    usesEntry.Value -= 1;
                    float ratio = totalUses > 0
                        ? Mathf.Clamp01((float)usesEntry.Value / totalUses)
                        : Mathf.Clamp01(usesEntry.Value / (float)(usesEntry.Value + 1));
                    UpdateUsePercentage(data, ratio);
                    return false;
                }
            }
            return true;
        }

        private static void UpdateUsePercentage(ItemInstanceData data, float percentage)
        {
            if (data == null) return;
            try
            {
                if (!data.TryGetDataEntry(DataEntryKey.UseRemainingPercentage, out FloatItemData pctEntry) || pctEntry == null)
                {
                    pctEntry = data.RegisterNewEntry<FloatItemData>(DataEntryKey.UseRemainingPercentage);
                }
                if (pctEntry != null)
                {
                    pctEntry.Value = Mathf.Clamp01(percentage);
                }
            }
            catch { }
        }

        private static float SafeStatus(CharacterAfflictions aff, CharacterAfflictions.STATUSTYPE type)
        {
            try { return Mathf.Max(0f, aff.GetCurrentStatus(type)); } catch { return 0f; }
        }

        private static string DescribeCapabilityHint(ItemInfoDto info)
        {
            if (info == null) return Loc.T("随身保管", "Carry");
            switch (info.Category)
            {
                case "consumable":
                {
                    string compact = Loc.IsChinese ? info.CompactEffect : info.CompactEffectEn;
                    return !string.IsNullOrWhiteSpace(compact)
                        ? compact
                        : Loc.T("可给玩家或队友食用/急救", "Can feed/heal player or teammate");
                }
                case "rope": return Loc.T("可在标记点或玩家附近部署绳索", "Can deploy climbable rope");
                case "piton": return Loc.T("可在标记岩壁打入可攀爬岩钉", "Can hammer a piton into rock");
                case "vine": return Loc.T("可从玩家侧向标记岩壁架设藤蔓/链桥", "Can shoot a vine/chain bridge");
                case "magic_bean": return Loc.T("可在标记点种下参天魔豆茎", "Can plant a climbable beanstalk");
                case "flare": return Loc.T("可在标记点点燃并投放信号弹", "Can light & drop a flare");
                case "constructable": return Loc.T("可在标记点放置该可建造装置", "Can place this constructable");
                case "rescue_hook": return Loc.T("可按原版方式向准星/标点岩壁或队友发射救援抓钩", "Fires Rescue Hook natively at wall or teammate");
                case "bugle": return Loc.F("{0}可在身边吹响号角触发祝福/士气", "{0} plays bugle buff nearby", Loc.Name);
                case "scoutmaster_bugle": return Loc.T("⚠ 侦察长号角：须玩家二次确认才会吹响", "⚠ Scoutmaster Bugle: confirm required");
                case "blowdart": return Loc.F("{0}可飞出瞄准队友或标记方向发射吹箭", "{0} fires blowdart at teammate/ping", Loc.Name);
                case "glider": return Loc.T("可展开自用，按 C 贴贴共享滑翔与防晒（坠落自动撑伞）", "Opens cleanly; press C to hug & share glide/shade (auto-opens on fall)");
                case "hug_share": return Loc.T("伴侣可持有/开关，按 C 贴贴同步共享原版能力与真实负重", "Companion holds/toggles; press C to hug & share native buff + weight");
                case "balloon": return Loc.T("可直接把气球系在玩家或队友身上减重", "Ties buoyancy balloons onto player/ally");
                case "hazard_throw": return Loc.F("{0}会飞去远处标记点安全投出/引爆", "{0} throws safely at distant ping", Loc.Name);
                case "throwable": return Loc.F("{0}可朝目标或标记点丢出/放陷阱", "{0} can throw or place trap at target/ping", Loc.Name);
                case "high_cost_confirm": return Loc.T("⚠ 传送类特殊道具：须玩家二次确认才会触发", "⚠ Warp item: confirm required");
                case "light": return Loc.F("照明并在按 C 抱{0}时增强驱寒保暖", "Illuminates & boosts C-hug warmth with {0}", Loc.Name);
                case "native_action": return Loc.F("{0}可走原版原生方式直接触发该道具效果", "{0} activates this item natively", Loc.Name);
                case "player_only": return Loc.F("仅由{0}代为保管，使用时直接丢回玩家面前亲自操作", "Storage only; drops in front of you when used", Loc.Name);
                default: return Loc.F("仅由{0}代为保管，使用时直接丢回玩家面前亲自操作", "Storage only; drops in front of you when used", Loc.Name);
            }
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            // F6 ScriptEngine 热重载或退出场景前把当前局伴侣背包写入会话缓存（绝不覆盖 Quicksave 事务快照）
            try { SyncSessionPersistence(); } catch { }
            CloseBagMenu();
            ClearHugAbilityShare(StateSampler.TryGetLocalCharacter());
            StopParasolGlide(immediateDestroy: true);
            CleanupActiveBingBongDisplay();
            _lightRig?.Dispose();
            _lightRig = null;
            if (_badgeMat != null) { UnityEngine.Object.Destroy(_badgeMat); _badgeMat = null; }
            if (_badgeBarBgMat != null) { UnityEngine.Object.Destroy(_badgeBarBgMat); _badgeBarBgMat = null; }
            if (_badgeBarFillMat != null) { UnityEngine.Object.Destroy(_badgeBarFillMat); _badgeBarFillMat = null; }
        }
    }
}
