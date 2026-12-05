using System;
using System.Collections.Generic;
using System.Reflection;
using Peak.Afflictions;
using PeakCompanion.UI;
using UnityEngine;

namespace PeakCompanion.Core
{
    /// <summary>
    /// 真实读取 PEAK 任意 Item + ItemInstanceData 上的名称、熟度、剩余次数/燃料及所有 ItemAction 数值效果。
    /// 支持查询本地玩家手持物品、联机队友手持物品，以及伴侣 1 格背包内存储的物品。
    /// </summary>
    public static class ItemInspector
    {
        private static readonly BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo ClearAllDefaultExclusionsField =
            typeof(Action_ClearAllStatus).GetField("defaultExclusions", AnyInstance);
        private static readonly FieldInfo HealAllStatusesField =
            typeof(Affliction_HealAll).GetField("statusesToHeal", AnyStatic);

        private static readonly CharacterAfflictions.STATUSTYPE[] CoreAilmentOrder =
        {
            CharacterAfflictions.STATUSTYPE.Cold,
            CharacterAfflictions.STATUSTYPE.Injury,
            CharacterAfflictions.STATUSTYPE.Poison,
            CharacterAfflictions.STATUSTYPE.Hunger,
            CharacterAfflictions.STATUSTYPE.Hot,
            CharacterAfflictions.STATUSTYPE.Drowsy,
            CharacterAfflictions.STATUSTYPE.Spores,
            CharacterAfflictions.STATUSTYPE.Curse
        };

        private static readonly CharacterAfflictions.STATUSTYPE[] NonCurseCoreAilments =
        {
            CharacterAfflictions.STATUSTYPE.Injury,
            CharacterAfflictions.STATUSTYPE.Hunger,
            CharacterAfflictions.STATUSTYPE.Cold,
            CharacterAfflictions.STATUSTYPE.Poison,
            CharacterAfflictions.STATUSTYPE.Hot,
            CharacterAfflictions.STATUSTYPE.Drowsy,
            CharacterAfflictions.STATUSTYPE.Spores
        };

        // 对齐 PEAK 原版 Affliction_HealAll.statusesToHeal（不含 Hunger）
        private static readonly CharacterAfflictions.STATUSTYPE[] HealAllFallbackStatuses =
        {
            CharacterAfflictions.STATUSTYPE.Injury,
            CharacterAfflictions.STATUSTYPE.Spores,
            CharacterAfflictions.STATUSTYPE.Poison,
            CharacterAfflictions.STATUSTYPE.Cold,
            CharacterAfflictions.STATUSTYPE.Hot,
            CharacterAfflictions.STATUSTYPE.Drowsy
        };

        /// <summary>
        /// 1:1 对齐 PEAK 原版 Action_ClearAllStatus.RunAction()，完整读取 excludeCurse / defaultExclusions / otherExclusions，
        /// 返回该动作真实会清除的状态列表与排除状态列表。
        /// </summary>
        public static void GetClearAllStatusScope(
            Action_ClearAllStatus clear,
            out List<CharacterAfflictions.STATUSTYPE> cleared,
            out List<CharacterAfflictions.STATUSTYPE> excluded)
        {
            cleared = new List<CharacterAfflictions.STATUSTYPE>();
            excluded = new List<CharacterAfflictions.STATUSTYPE>();
            if (clear == null) return;

            var excludedSet = new HashSet<CharacterAfflictions.STATUSTYPE>();
            try
            {
                if (ClearAllDefaultExclusionsField != null &&
                    ClearAllDefaultExclusionsField.GetValue(clear) is List<CharacterAfflictions.STATUSTYPE> defEx)
                {
                    for (int i = 0; i < defEx.Count; i++) excludedSet.Add(defEx[i]);
                }
                else
                {
                    excludedSet.Add(CharacterAfflictions.STATUSTYPE.Weight);
                    excludedSet.Add(CharacterAfflictions.STATUSTYPE.Petrify);
                    excludedSet.Add(CharacterAfflictions.STATUSTYPE.Arrow);
                    excludedSet.Add(CharacterAfflictions.STATUSTYPE.Thorns);
                }
            }
            catch
            {
                excludedSet.Add(CharacterAfflictions.STATUSTYPE.Weight);
                excludedSet.Add(CharacterAfflictions.STATUSTYPE.Petrify);
                excludedSet.Add(CharacterAfflictions.STATUSTYPE.Arrow);
                excludedSet.Add(CharacterAfflictions.STATUSTYPE.Thorns);
            }

            if (clear.excludeCurse)
            {
                excludedSet.Add(CharacterAfflictions.STATUSTYPE.Curse);
            }

            if (clear.otherExclusions != null)
            {
                for (int i = 0; i < clear.otherExclusions.Count; i++)
                {
                    excludedSet.Add(clear.otherExclusions[i]);
                }
            }

            foreach (CharacterAfflictions.STATUSTYPE st in Enum.GetValues(typeof(CharacterAfflictions.STATUSTYPE)))
            {
                if (excludedSet.Contains(st)) excluded.Add(st);
                else cleared.Add(st);
            }
        }

        public static List<CharacterAfflictions.STATUSTYPE> GetHealAllAfflictionStatuses(Affliction_HealAll healAll)
        {
            var result = new List<CharacterAfflictions.STATUSTYPE>();
            if (HealAllStatusesField != null)
            {
                try
                {
                    if (HealAllStatusesField.GetValue(null) is CharacterAfflictions.STATUSTYPE[] arr && arr.Length > 0)
                    {
                        for (int i = 0; i < arr.Length; i++)
                        {
                            if (!result.Contains(arr[i])) result.Add(arr[i]);
                        }
                        return result;
                    }
                }
                catch { }
            }

            result.AddRange(HealAllFallbackStatuses);
            return result;
        }

        public static string FormatStatusShort(CharacterAfflictions.STATUSTYPE st)
        {
            switch (st)
            {
                case CharacterAfflictions.STATUSTYPE.Injury: return "伤";
                case CharacterAfflictions.STATUSTYPE.Hunger: return "饥";
                case CharacterAfflictions.STATUSTYPE.Cold: return "冻";
                case CharacterAfflictions.STATUSTYPE.Poison: return "毒";
                case CharacterAfflictions.STATUSTYPE.Crab: return "蟹";
                case CharacterAfflictions.STATUSTYPE.Curse: return "咒";
                case CharacterAfflictions.STATUSTYPE.Drowsy: return "困";
                case CharacterAfflictions.STATUSTYPE.Weight: return "重";
                case CharacterAfflictions.STATUSTYPE.Hot: return "热";
                case CharacterAfflictions.STATUSTYPE.Thorns: return "刺";
                case CharacterAfflictions.STATUSTYPE.Spores: return "孢";
                case CharacterAfflictions.STATUSTYPE.Web: return "网";
                case CharacterAfflictions.STATUSTYPE.Arrow: return "箭";
                case CharacterAfflictions.STATUSTYPE.Petrify: return "石";
                case CharacterAfflictions.STATUSTYPE.FlyTrap: return "草";
                default: return st.ToString();
            }
        }
        public static ItemInfoDto InspectItem(Item item, ItemInstanceData overrideData = null)
        {
            if (item == null) return null;

            ItemInstanceData data = overrideData ?? item.data;
            var dto = new ItemInfoDto
            {
                ItemId = item.itemID,
                InternalName = CleanPrefabName(item.name),
                CarryWeight = SafeCarryWeight(item)
            };

            try
            {
                string localized = item.GetItemName(data);
                dto.Name = !string.IsNullOrWhiteSpace(localized) ? localized.Trim() : dto.InternalName;
            }
            catch
            {
                dto.Name = dto.InternalName;
            }

            // 烹饪熟度
            int cooked = 0;
            try
            {
                if (data != null && data.TryGetDataEntry(DataEntryKey.CookedAmount, out IntItemData cookedEntry) && cookedEntry != null)
                {
                    cooked = cookedEntry.Value;
                }
                else if (item.cooking != null)
                {
                    cooked = item.cooking.preCooked;
                }
            }
            catch { }
            dto.CookedAmount = cooked;
            dto.CookedLabel = cooked <= 0
                ? "生 / 未烹饪"
                : (cooked == 1 ? "已烤熟"
                : (cooked == 2 ? "全熟（Well-Done）"
                : (cooked == 3 ? "烤焦（Burnt）" : $"焦炭（Incinerated · {cooked}次）")));

            // 剩余使用次数 / 燃料 / 百分比耐久（自动补齐未使用多用途道具与提灯/绳卷的满初始值）
            PopulateDynamicDurability(dto, item, data, null);

            // 标签
            CollectTags(item.itemTags, dto.Tags);

            // 检查伪装物品
            try
            {
                if (item.isSecretlyOtherItemPrefab != null)
                {
                    dto.Effects.Add($"注意：该物品实际伪装原型为「{CleanPrefabName(item.isSecretlyOtherItemPrefab.name)}」");
                }
            }
            catch { }

            // 识别类别与解析所有 ItemAction
            bool hasRope = item.GetComponentInChildren<RopeSpool>(true) != null || item.GetComponentInChildren<RopeShooter>(true) != null;
            bool hasPiton = item.GetComponentInChildren<ClimbingSpikeComponent>(true) != null;
            bool hasVine = item.GetComponentInChildren<VineShooter>(true) != null;
            bool hasMagicBean = item.GetComponentInChildren<MagicBean>(true) != null;
            bool hasFlare = item.GetComponentInChildren<Flare>(true) != null;
            bool hasConstructable = item.GetComponentInChildren<Constructable>(true) != null;
            bool hasHook = item.GetComponentInChildren<RescueHook>(true) != null;
            bool hasScoutmasterBugle = item.GetComponentInChildren<Action_CallScoutmaster>(true) != null;
            bool hasBugle = !hasScoutmasterBugle && (
                item.GetComponentInChildren<MagicBugle>(true) != null ||
                item.GetComponentInChildren<Action_TootMagicBugle>(true) != null ||
                item.GetComponentInChildren<BugleSFX>(true) != null);
            bool hasBlowdart = item.GetComponentInChildren<Action_RaycastDart>(true) != null;
            bool hasParasol = item.GetComponentInChildren<Parasol>(true) != null || item.GetComponentInChildren<Action_Parasol>(true) != null;
            bool hasParachute = item.GetComponentInChildren<Peak.ParachuteItem>(true) != null;
            bool hasHangGlider = item.GetComponentInChildren<Glider>(true) != null;
            bool hasGlider = hasParasol || hasParachute;
            bool hasBalloon = item.GetComponentInChildren<Balloon>(true) != null || item.GetComponentInChildren<Action_Balloon>(true) != null;

            // 1) 一刀切禁止伴侣代用的献祭/诅咒/白骨/即死类仪式道具（避免误杀、破坏平衡与演出违和，一律交还玩家亲自操作）
            bool isSacrificialOrRitual =
                item.GetComponentInChildren<Peak.Action_SacrificeFriend>(true) != null ||
                item.GetComponentInChildren<Peak.RitualDaggerFeedBehavior>(true) != null ||
                item.GetComponentInChildren<Action_Die>(true) != null ||
                item.GetComponentInChildren<CursedSkullVFX>(true) != null ||
                item.GetComponentInChildren<Action_BecomeSkeleton>(true) != null ||
                item.GetComponentInChildren<Action_BookOfBonesAnim>(true) != null ||
                item.GetComponentInChildren<Peak.Action_WarpToShadowRealm>(true) != null;

            // 2) 未敲开的整颗可摔碎物品（如生/熟整颗椰子、蛋等：原版无法直接吃，必须玩家扔出敲开后才能食用）
            //    仅拦截原版没有主交互（hasMainInteract == false）的可摔碎物，避免误伤可直接食用的物品
            bool isBreakableUnopened =
                !hasMagicBean &&
                item.GetComponentInChildren<Breakable>(true) != null &&
                (item.UIData == null || !item.UIData.hasMainInteract);

            // 3) 明确要求玩家本人操作、界面/镜头类或强制仅能对队友使用（自身无法左键主交互）的专用道具
            //    注意：《PEAK》原版 Item..ctor 默认将 mustUseOnFriend 初始化为 true（表示右键喂人需要瞄准队友），
            //    因此绝不能单看 mustUseOnFriend，必须在 hasMainInteract == false 且 canUseOnFriend && mustUseOnFriend 时才算“仅限对队友”！
            bool isFriendOnlyItem =
                item.canUseOnFriend &&
                item.mustUseOnFriend &&
                item.UIData != null &&
                !item.UIData.hasMainInteract;

            bool isPocketPassiveAmulet =
                item.GetComponentInChildren<Peak.IItemPocketBehavior>(true) != null ||
                item.GetComponentInChildren<Peak.AmuletBase>(true) != null;
            bool isHeldShieldRelic =
                item.GetComponentInChildren<BingBongShieldWhileHolding>(true) != null;
            bool isHugSharePassive = !isSacrificialOrRitual && (isPocketPassiveAmulet || isHeldShieldRelic);

            bool isPlayerOperatedSpecial =
                isFriendOnlyItem ||
                hasHangGlider ||
                item.GetComponentInChildren<Action_Guidebook>(true) != null ||
                item.GetComponentInChildren<Action_Passport>(true) != null ||
                item.GetComponentInChildren<Action_ShowBinocularOverlay>(true) != null ||
                item.GetComponentInChildren<Action_OverrideCamera>(true) != null ||
                item.GetComponentInChildren<Peak.Action_CloneSelectedItem>(true) != null;

            bool hasHighCostConfirm = !isSacrificialOrRitual && (
                item.GetComponentInChildren<Action_WarpRandomly>(true) != null ||
                item.GetComponentInChildren<Action_WarpToBiome>(true) != null ||
                item.GetComponentInChildren<Action_WarpToRandomPlayer>(true) != null ||
                item.GetComponentInChildren<Peak.WarpOnThrow>(true) != null);
            bool hasHazardThrow = !isSacrificialOrRitual && !hasHighCostConfirm && (
                item.GetComponentInChildren<Dynamite>(true) != null ||
                item.GetComponentInChildren<Beehive>(true) != null ||
                item.GetComponentInChildren<Mandrake>(true) != null);
            bool hasThrowableProp = !isSacrificialOrRitual && !hasHighCostConfirm && !hasHazardThrow && (
                item.GetComponentInChildren<ShelfShroom>(true) != null ||
                item.GetComponentInChildren<BananaPeel>(true) != null ||
                item.GetComponentInChildren<SlipperyJellyfish>(true) != null ||
                item.GetComponentInChildren<CactusBall>(true) != null ||
                item.GetComponentInChildren<StickyCactus>(true) != null ||
                item.GetComponentInChildren<Scorpion>(true) != null ||
                item.GetComponentInChildren<Snowball>(true) != null ||
                item.GetComponentInChildren<Basketball>(true) != null ||
                item.GetComponentInChildren<Frisbee>(true) != null ||
                item.GetComponentInChildren<Peak.GhostBall>(true) != null);
            bool hasLight = item.GetComponentInChildren<Lantern>(true) != null ||
                            item.GetComponentInChildren<ItemTorch>(true) != null ||
                            item.GetComponentInChildren<Candle>(true) != null;

            bool hasConsumableAction = false;
            bool hasConcreteConsumableEffect = false;
            bool hasNativeExecutableAction = false;
            bool hasHelpful = false;
            bool hasHarmful = false;
            bool requiresConfirmation = false;

            // 精确追踪消耗品的真实生效范围（用于直接告诉桌宠“能减什么、不能减什么”，彻底防止急救箱误用于冻伤等）
            float totalHungerRestore = 0f;
            float totalExtraStamina = 0f;
            float maxInfStaminaSec = 0f;
            float infStaminaDrowsy = 0f;
            var reducedStatusAmounts = new Dictionary<CharacterAfflictions.STATUSTYPE, float>();
            var reducedStatusOverTime = new HashSet<CharacterAfflictions.STATUSTYPE>();
            var clearedStatusSet = new HashSet<CharacterAfflictions.STATUSTYPE>();
            var addedHarmfulShorts = new List<string>();
            var addedHarmfulShortsEn = new List<string>();
            var miscCompactNotes = new List<string>();
            var miscCompactNotesEn = new List<string>();
            bool hasAnyStatusClearAction = false;
            bool hasChaosEffect = false;
            bool hasThornsRemoval = false;

            // 对齐原版 ItemCooking.ChangeStatsCooked：背包内直接检视 prefab 时（overrideData != null）原版尚未改写组件数值，需按熟度推算真实生效值
            bool simulateCookedStats = overrideData != null && cooked > 0 && item.cooking != null && item.cooking.canBeCooked;
            bool cookedWrecked = simulateCookedStats && item.cooking.wreckWhenCooked;
            bool cookedApplyDefault = simulateCookedStats && !cookedWrecked && !item.cooking.ignoreDefaultCookBehavior;
            bool sawGiveExtraStamina = false;
            bool sawRestoreHunger = false;

            try
            {
                if (cookedWrecked)
                {
                    hasHarmful = true;
                    dto.Effects.Add("烤熟后已损毁（原版 ItemCooking.Wreck：原有使用效果全部失效）");
                    addedHarmfulShorts.Add("已烤坏");
                    addedHarmfulShortsEn.Add("Ruined (cooked)");
                }

                ItemAction[] actions = cookedWrecked ? Array.Empty<ItemAction>() : item.GetComponentsInChildren<ItemAction>(true);
                for (int i = 0; i < actions.Length; i++)
                {
                    ItemAction act = actions[i];
                    if (act == null) continue;

                    if (act is Action_RestoreHunger hunger)
                    {
                        sawRestoreHunger = true;
                        hasConsumableAction = true;
                        hasConcreteConsumableEffect = true;
                        float amt = hunger.restorationAmount;
                        if (cookedApplyDefault)
                        {
                            amt = cooked <= 2 ? amt * 2f : Mathf.Max(0f, amt - 0.05f);
                        }
                        if (amt > 0f)
                        {
                            hasHelpful = true;
                            totalHungerRestore += amt;
                        }
                        dto.Effects.Add($"恢复饱食度 {amt * 100f:0.#}%");
                    }
                    else if (act is Action_ModifyStatus mod)
                    {
                        hasConsumableAction = true;
                        hasConcreteConsumableEffect = true;
                        string stName = FormatStatusType(mod.statusType);
                        float amt = mod.changeAmount;
                        string skelPrefix = mod.ifSkeleton ? "仅骷髅形态：" : string.Empty;
                        if (amt < 0f)
                        {
                            hasHelpful = true;
                            float absAmt = Mathf.Abs(amt);
                            dto.Effects.Add($"{skelPrefix}减轻 {stName} {absAmt * 100f:0.#}%");
                            if (!mod.ifSkeleton)
                            {
                                if (mod.statusType == CharacterAfflictions.STATUSTYPE.Hunger)
                                {
                                    totalHungerRestore += absAmt;
                                }
                                else
                                {
                                    reducedStatusAmounts.TryGetValue(mod.statusType, out float prev);
                                    reducedStatusAmounts[mod.statusType] = prev + absAmt;
                                }
                            }
                        }
                        else if (amt > 0f)
                        {
                            hasHarmful = true;
                            dto.Effects.Add($"{skelPrefix}增加 {stName} +{amt * 100f:0.#}%");
                            if (!mod.ifSkeleton)
                            {
                                addedHarmfulShorts.Add($"{FormatStatusType(mod.statusType)}+{amt * 100f:0.#}%");
                                addedHarmfulShortsEn.Add($"{FormatStatusTypeEn(mod.statusType)} +{amt * 100f:0.#}%");
                            }
                        }
                    }
                    else if (act is Action_GiveExtraStamina extra)
                    {
                        sawGiveExtraStamina = true;
                        hasConsumableAction = true;
                        hasConcreteConsumableEffect = true;
                        float amt = extra.amount;
                        if (cookedApplyDefault)
                        {
                            amt = cooked <= 2 ? Mathf.Max(0.1f, amt * 1.5f) : 0f;
                        }
                        if (amt > 0f)
                        {
                            hasHelpful = true;
                            totalExtraStamina += amt;
                            dto.Effects.Add($"获得额外体力 +{amt * 100f:0.#}%");
                        }
                    }
                    else if (act is Action_ClearAllStatus clear)
                    {
                        hasConsumableAction = true;
                        hasConcreteConsumableEffect = true;
                        hasHelpful = true;
                        hasAnyStatusClearAction = true;

                        GetClearAllStatusScope(clear, out List<CharacterAfflictions.STATUSTYPE> cleared, out List<CharacterAfflictions.STATUSTYPE> excluded);
                        var clearedNames = new List<string>();
                        for (int c = 0; c < cleared.Count; c++)
                        {
                            clearedStatusSet.Add(cleared[c]);
                            if (IsCoreDisplayStatus(cleared[c])) clearedNames.Add(FormatStatusType(cleared[c]));
                        }
                        var excludedNames = new List<string>();
                        for (int e = 0; e < excluded.Count; e++)
                        {
                            if (IsCoreDisplayStatus(excluded[e]) ||
                                excluded[e] == CharacterAfflictions.STATUSTYPE.Weight ||
                                excluded[e] == CharacterAfflictions.STATUSTYPE.Thorns ||
                                excluded[e] == CharacterAfflictions.STATUSTYPE.Petrify)
                            {
                                excludedNames.Add(FormatStatusType(excluded[e]));
                            }
                        }
                        string clearedStr = clearedNames.Count > 0 ? string.Join("/", clearedNames) : "常规负面状态";
                        string exclStr = excludedNames.Count > 0 ? $"（不含：{string.Join("/", excludedNames)}）" : string.Empty;
                        dto.Effects.Add($"清除 {clearedStr}{exclStr}");
                    }
                    else if (act is Action_InflictPoison poison)
                    {
                        hasConsumableAction = true;
                        hasConcreteConsumableEffect = true;
                        hasHarmful = true;
                        float total = poison.poisonPerSecond * poison.inflictionTime;
                        dto.Effects.Add($"造成持续中毒：每秒 +{poison.poisonPerSecond * 100f:0.#}%，持续 {poison.inflictionTime:0.#}s（总计约 +{total * 100f:0.#}%）");
                        addedHarmfulShorts.Add($"毒+{total * 100f:0.#}%");
                        addedHarmfulShortsEn.Add($"Poison +{total * 100f:0.#}%");
                    }
                    else if (act is Action_ApplyInfiniteStamina inf)
                    {
                        hasConsumableAction = true;
                        hasConcreteConsumableEffect = true;
                        hasHelpful = true;
                        if (inf.buffTime > maxInfStaminaSec) maxInfStaminaSec = inf.buffTime;
                        dto.Effects.Add($"短时无限体力 {inf.buffTime:0.#}s");
                    }
                    else if (act is Peak.Action_SuperJumpAmulet jumpAmulet)
                    {
                        hasConsumableAction = true;
                        hasConcreteConsumableEffect = true;
                        hasHelpful = true;
                        if (jumpAmulet.petrifyPerUse > 0.001f)
                        {
                            hasHarmful = true;
                            addedHarmfulShorts.Add($"石化+{jumpAmulet.petrifyPerUse * 100f:0.#}%");
                            addedHarmfulShortsEn.Add($"Petrify +{jumpAmulet.petrifyPerUse * 100f:0.#}%");
                        }
                        if (jumpAmulet.affliction != null)
                        {
                            DescribeAfflictionEffect(
                                jumpAmulet.affliction,
                                dto.Effects,
                                reducedStatusAmounts,
                                reducedStatusOverTime,
                                clearedStatusSet,
                                addedHarmfulShorts,
                                addedHarmfulShortsEn,
                                miscCompactNotes,
                                miscCompactNotesEn,
                                ref totalHungerRestore,
                                ref totalExtraStamina,
                                ref maxInfStaminaSec,
                                ref infStaminaDrowsy,
                                ref hasHelpful,
                                ref hasHarmful,
                                ref hasAnyStatusClearAction,
                                ref hasChaosEffect);
                        }
                        if (jumpAmulet.petrifyPerUse > 0.001f)
                        {
                            dto.Effects.Add($"每次激活消耗自身石化 +{jumpAmulet.petrifyPerUse * 100f:0.#}%");
                        }
                    }
                    else if (act is Action_ApplyAffliction applyAff)
                    {
                        var affList = new List<Affliction>(4);
                        if (applyAff.affliction != null) affList.Add(applyAff.affliction);
                        if (applyAff.extraAfflictions != null)
                        {
                            for (int k = 0; k < applyAff.extraAfflictions.Length; k++)
                            {
                                if (applyAff.extraAfflictions[k] != null) affList.Add(applyAff.extraAfflictions[k]);
                            }
                        }

                        for (int k = 0; k < affList.Count; k++)
                        {
                            hasConsumableAction = true;
                            hasConcreteConsumableEffect = true;
                            DescribeAfflictionEffect(
                                affList[k],
                                dto.Effects,
                                reducedStatusAmounts,
                                reducedStatusOverTime,
                                clearedStatusSet,
                                addedHarmfulShorts,
                                addedHarmfulShortsEn,
                                miscCompactNotes,
                                miscCompactNotesEn,
                                ref totalHungerRestore,
                                ref totalExtraStamina,
                                ref maxInfStaminaSec,
                                ref infStaminaDrowsy,
                                ref hasHelpful,
                                ref hasHarmful,
                                ref hasAnyStatusClearAction,
                                ref hasChaosEffect);
                        }
                    }
                    else if (act is Action_MoraleBoost morale)
                    {
                        hasConsumableAction = true;
                        hasConcreteConsumableEffect = true;
                        hasHelpful = true;
                        dto.Effects.Add($"团队士气鼓舞：半径 {morale.boostRadius:0.#}m 恢复额外体力");
                        miscCompactNotes.Add("团队士气回体力");
                        miscCompactNotesEn.Add("Team morale stamina");
                    }
                    else if (act is Action_Numb numb)
                    {
                        hasConsumableAction = true;
                        hasConcreteConsumableEffect = true;
                        hasHelpful = true;
                        dto.Effects.Add($"止痛麻木效果 {numb.numbAmount:0.#}s（暂缓痛觉，不消除冻伤/饥饿/中毒）");
                        miscCompactNotes.Add($"止痛{numb.numbAmount:0.#}s");
                        miscCompactNotesEn.Add($"Numb {numb.numbAmount:0.#}s");
                    }
                    else if (act is Peak.Action_HealingGem gem)
                    {
                        hasConsumableAction = true;
                        hasConcreteConsumableEffect = true;
                        hasHelpful = true;
                        hasHarmful = true; // 施用者承受原版动态石化代价（minPetrify..maxPetrify）
                        hasAnyStatusClearAction = true;
                        List<CharacterAfflictions.STATUSTYPE> gemStatuses = GetHealAllAfflictionStatuses(gem.healingAffliction);
                        var gemNames = new List<string>();
                        for (int g = 0; g < gemStatuses.Count; g++)
                        {
                            clearedStatusSet.Add(gemStatuses[g]);
                            gemNames.Add(FormatStatusType(gemStatuses[g]));
                        }
                        addedHarmfulShorts.Add($"施用者石化{gem.minPetrify * 100f:0.#}~{gem.maxPetrify * 100f:0.#}%");
                        addedHarmfulShortsEn.Add($"User Petrify {gem.minPetrify * 100f:0.#}-{gem.maxPetrify * 100f:0.#}%");
                        dto.Effects.Add($"治愈宝石：强力恢复 {string.Join("/", gemNames)} 并赋予短暂无敌（施用者承受石化 {gem.minPetrify * 100f:0.#}%~{gem.maxPetrify * 100f:0.#}%，不含饥饿）");
                    }
                    else if (act is Action_BecomeSkeleton)
                    {
                        hasHarmful = true;
                        dto.Effects.Add("白骨仪式：将目标转化为骷髅形态（仅限玩家亲自使用）");
                    }
                    else if (act is Action_ConsumeAndSpawn spawnAfter)
                    {
                        hasConsumableAction = true;
                        hasConcreteConsumableEffect = true;
                        string spawnedName = spawnAfter.itemToSpawn != null ? CleanPrefabName(spawnAfter.itemToSpawn.name) : "副产物";
                        dto.Effects.Add($"使用后在原地生成「{spawnedName}」");
                    }
                    else if (act is Action_AddOrRemoveThorns thorns)
                    {
                        hasConsumableAction = true;
                        hasConcreteConsumableEffect = true;
                        if (thorns.thornCount < 0)
                        {
                            hasHelpful = true;
                            hasThornsRemoval = true;
                            dto.Effects.Add($"拔除荆棘 {-thorns.thornCount} 根");
                        }
                        else if (thorns.thornCount > 0)
                        {
                            hasHarmful = true;
                            dto.Effects.Add($"扎入荆棘 +{thorns.thornCount} 根");
                            addedHarmfulShorts.Add($"荆棘+{thorns.thornCount}");
                            addedHarmfulShortsEn.Add($"Thorns +{thorns.thornCount}");
                        }
                    }
                    else if (act is Action_RandomMushroomEffect)
                    {
                        hasConsumableAction = true;
                        hasConcreteConsumableEffect = true;
                        hasHarmful = true;
                        dto.Effects.Add("随机神秘蘑菇效果（可能触发有益增益，也可能中毒/吹飞等负面效果）");
                        miscCompactNotes.Add("随机蘑菇效果");
                        miscCompactNotesEn.Add("Random mushroom effect");
                    }
                    else if (act is Action_Die)
                    {
                        hasHarmful = true;
                        dto.Effects.Add("致命献祭效果：会导致使用者死亡（仅限玩家亲自操作）");
                    }
                    else if (act is Action_Consume)
                    {
                        hasConsumableAction = true;
                    }
                    else if (act is Action_AskBingBong)
                    {
                        hasNativeExecutableAction = true;
                        dto.Effects.Add("向 BingBong 提问：走原版原生触发播放语音、挤压动画与悬浮字幕");
                    }
                    else if (act is Peak.Action_LightRocketPack)
                    {
                        hasNativeExecutableAction = true;
                        hasHarmful = true;
                        dto.Effects.Add("点燃火箭背包：在地面原生点火并在引信后升空爆炸");
                    }
                    else if (act is Peak.Action_Antizooka)
                    {
                        hasNativeExecutableAction = true;
                        dto.Effects.Add("原版原生射击触发（含反冲与特效）");
                    }
                    else if (act is Action_LaunchPlayer)
                    {
                        hasNativeExecutableAction = true;
                        dto.Effects.Add("按玩家视线方向原生推射弹飞");
                    }
                    else if (act is Peak.Action_RaycastSpawnSomething || act is Action_Spawn || act is Action_SpawnGuidebookPage)
                    {
                        hasNativeExecutableAction = true;
                        dto.Effects.Add("走原版原生主交互生成对应物品/实体");
                    }
                    else if (act is Action_StrangeGem && !isPocketPassiveAmulet)
                    {
                        hasNativeExecutableAction = true;
                        dto.Effects.Add("走原版原生激活/切换宝石效果");
                    }
                    else if (!(act is Action_PlayAnimation) &&
                             !(act is Action_PlayItemAnimation) &&
                             !(act is Action_ReduceUses) &&
                             !(act is Action_ThrowAchievement) &&
                             !(act is Action_IncrementSteamStat) &&
                             !(act is Action_TryHotDogAchievement) &&
                             !(act is Action_Guidebook) &&
                             !(act is Action_Passport) &&
                             !(act is Action_ShowBinocularOverlay) &&
                             !(act is Action_OverrideCamera))
                    {
                        // 任意其它/未来版本新增的可执行原版 ItemAction，统一走原生主交互触发，绝不再误归入 throwable 丢地！
                        hasNativeExecutableAction = true;
                    }
                }

                // 补齐原版 ItemCooking.ChangeStatsCooked 隐式添加的熟食额外体力与焦炭中毒
                if (cookedApplyDefault)
                {
                    if (cooked <= 2 && !sawGiveExtraStamina && sawRestoreHunger)
                    {
                        hasHelpful = true;
                        totalExtraStamina += 0.1f;
                        dto.Effects.Add("烤熟附加额外体力 +10%");
                    }
                    if (cooked >= 4 && !item.cooking.ignoreDefaultPoisonBehavior)
                    {
                        hasHarmful = true;
                        dto.Effects.Add("烤成焦炭附加中毒 +10%");
                        addedHarmfulShorts.Add("毒+10%");
                        addedHarmfulShortsEn.Add("Poison +10%");
                    }
                }
            }
            catch { }

            bool hasVanillaMainOrFriendUse = item.UIData == null || item.UIData.hasMainInteract || item.canUseOnFriend;
            bool canCompanionFeed =
                !isSacrificialOrRitual &&
                !isBreakableUnopened &&
                !isPlayerOperatedSpecial &&
                hasConsumableAction &&
                hasConcreteConsumableEffect &&
                hasVanillaMainOrFriendUse;

            if (isSacrificialOrRitual)
            {
                dto.Category = "player_only";
                hasHarmful = true;
                requiresConfirmation = false;
                dto.Effects.Add($"【献祭/仪式类禁代用】{Loc.Name}无法替你使用此类献祭、灵魂头颅或白骨道具；尝试使用时会自动丢回你面前交由你亲自决定");
            }
            else if (isBreakableUnopened)
            {
                dto.Category = "throwable";
                dto.Effects.Add($"可投掷摔开物（如整颗椰子/蛋）：{Loc.Name}可朝地面/岩石丢出摔开，或抛向指定目标");
            }
            else if (isHugSharePassive)
            {
                dto.Category = "hug_share";
                hasHelpful = true;
                if (isHeldShieldRelic)
                {
                    dto.Effects.Add($"持有护盾遗物：未贴贴时不给玩家上 Buff；按 C 与{Loc.Name}贴贴时同步共享原版无敌护盾并承担其原版负重，松开 C 立即解除");
                }
                else
                {
                    dto.Effects.Add($"被动护符：可由{Loc.Name}切换启停；开启后按 C 贴贴时同步共享原版护符能力并承担原版负重与石化代价，松开 C 立即解除");
                }
            }
            else if (isPlayerOperatedSpecial)
            {
                dto.Category = "player_only";
                dto.Effects.Add($"【仅限玩家亲自操作】该道具需由玩家亲自使用或专用于特定队友互动，{Loc.Name}无法代用；尝试使用时会自动丢回你面前");
            }
            else if (hasRope)
            {
                dto.Category = "rope";
                dto.Effects.Add($"绳索装备：{Loc.Name}可在玩家或鼠标中键标记点附近部署真实攀爬绳索");
            }
            else if (hasPiton)
            {
                dto.Category = "piton";
                dto.Effects.Add($"攀爬岩钉：{Loc.Name}可在标记岩壁或玩家附近钉入真实可攀爬岩钉");
            }
            else if (hasVine)
            {
                dto.Category = "vine";
                dto.Effects.Add($"藤蔓/链条发射器：{Loc.Name}可从玩家侧向标记岩壁架设真实可攀爬桥链");
            }
            else if (hasMagicBean)
            {
                dto.Category = "magic_bean";
                dto.Effects.Add($"魔豆：{Loc.Name}可在标记点或脚下种出参天攀爬豆茎");
            }
            else if (hasFlare)
            {
                dto.Category = "flare";
                dto.Effects.Add($"信号弹：{Loc.Name}可在标记点或玩家脚下点燃并投放照明信号弹（山顶自动呼叫救援）");
            }
            else if (hasConstructable)
            {
                dto.Category = "constructable";
                if (item.GetComponentInChildren<ScoutEffigy>(true) != null)
                {
                    dto.Effects.Add($"童子军雕像：{Loc.Name}放置后可按原版机制立即复活一名阵亡/彻底昏迷的队友");
                }
                else if (item.GetComponentInChildren<CheckpointConstructable>(true) != null)
                {
                    dto.Effects.Add($"复活检查点旗帜：{Loc.Name}放置后将直接绑定为你自己的复活检查点");
                }
                else
                {
                    dto.Effects.Add($"可部署装置：{Loc.Name}可在标记点或附近放置该装置（如便携炉/架子菇等）");
                }
            }
            else if (hasHook)
            {
                dto.Category = "rescue_hook";
                dto.Effects.Add($"救援抓钩：按原版射线与射程向岩壁或队友发射抓钩牵引");
            }
            else if (hasScoutmasterBugle)
            {
                dto.Category = "scoutmaster_bugle";
                hasHarmful = true;
                requiresConfirmation = true;
                dto.Effects.Add("【高危·须确认】侦察长号角：吹响会强行召来敌对侦察长追击！绝不自动使用，必须玩家明确确认");
            }
            else if (hasBugle)
            {
                dto.Category = "bugle";
                hasHelpful = true;
                dto.Effects.Add($"号角装备：{Loc.Name}可在玩家/队伍身边吹响号角触发增益或士气演出");
            }
            else if (hasBlowdart)
            {
                dto.Category = "blowdart";
                dto.Effects.Add($"吹箭：{Loc.Name}可飞出瞄准指定队友或标记方向发射吹箭");
            }
            else if (hasGlider)
            {
                dto.Category = "glider";
                hasHelpful = true;
                dto.Effects.Add(hasParasol
                    ? $"阳伞（可重复）：可由{Loc.Name}常驻撑开；按 C 贴贴即可共享原版滑翔、烈日防晒与降温（并同步分摊原版负重），高空急坠时仍可自动紧急撑伞"
                    : $"降落伞：存放在{Loc.Name}包里时，高空坠落优先自动为你开伞缓冲（保住每局 1 次的绝境抓手）");
            }
            else if (hasBalloon)
            {
                dto.Category = "balloon";
                hasHelpful = true;
                dto.Effects.Add($"气球：{Loc.Name}可将气球直接系在玩家或队友身上减轻重力并提升跳跃浮力");
            }
            else if (hasHighCostConfirm)
            {
                dto.Category = "high_cost_confirm";
                hasHarmful = true;
                requiresConfirmation = true;
                dto.Effects.Add("【高代价·须确认】传送/献祭/致命类特殊道具：绝不自动使用，必须玩家明确二次确认才触发");
            }
            else if (hasHazardThrow)
            {
                dto.Category = "hazard_throw";
                hasHarmful = true;
                dto.Effects.Add($"高危投掷物（炸药/蜂巢/曼德拉草）：{Loc.Name}会飞往远处标记点安全丢出或引爆");
            }
            else if (hasThrowableProp)
            {
                dto.Category = "throwable";
                bool isShelfShroom = item.GetComponentInChildren<ShelfShroom>(true) != null;
                bool isTrap = item.GetComponentInChildren<BananaPeel>(true) != null ||
                              item.GetComponentInChildren<SlipperyJellyfish>(true) != null;
                bool isHarmfulThrow = item.GetComponentInChildren<CactusBall>(true) != null ||
                                      item.GetComponentInChildren<StickyCactus>(true) != null ||
                                      item.GetComponentInChildren<Scorpion>(true) != null;
                if (isHarmfulThrow) hasHarmful = true;
                dto.Effects.Add(isShelfShroom
                    ? $"架子菇踏板：{Loc.Name}可朝标记岩壁或前方墙面抛掷撞击，长出可供全队踩踏的架子菇平台"
                    : (isTrap
                        ? $"地面整蛊陷阱（香蕉皮/水母）：{Loc.Name}可丢在目标脚前或标记点制造滑倒陷阱"
                        : $"可投掷道具（仙人球/雪球/毒蝎/球类/飞盘等）：{Loc.Name}可朝指定目标或标记点抛物线丢出"));
            }
            else if (hasLight)
            {
                dto.Category = "light";
                bool isFaerie = IsFaerieLanternPrefab(item);
                dto.Effects.Add(isFaerie
                    ? $"仙子提灯：未点亮存入不耗燃料；点亮时同步触发原版多状态恢复（寒冷/过热/受伤/中毒/困倦/孢子）与迷雾安全区，按 C 抱住{Loc.Name}时恢复速率增至 1.28x（消耗 1.0x 原版燃料）"
                    : $"照明取暖装备：未点亮存入不耗燃料；点亮时提供随身照明、原版驱寒与迷雾安全区，按 C 抱住{Loc.Name}时效果增至 1.28x（消耗 1.0x 原版燃料）");
            }
            else if (canCompanionFeed)
            {
                dto.Category = "consumable";
            }
            else if (hasNativeExecutableAction && hasVanillaMainOrFriendUse)
            {
                dto.Category = "native_action";
                if (dto.Effects.Count == 0)
                {
                    dto.Effects.Add($"原版原生可触发道具：{Loc.Name}将按《PEAK》原生主交互直接触发其原版效果");
                }
            }
            else if (item.rig != null)
            {
                // 其余常规物理可投掷道具（如棋子、石头、杂物等）：不再误判为不可用，支持直接朝目标或标记点丢出！
                dto.Category = "throwable";
                if (dto.Effects.Count == 0)
                {
                    dto.Effects.Add($"物理可投掷道具：{Loc.Name}可朝指定目标或标记点抛物线丢出");
                }
            }
            else
            {
                dto.Category = "player_only";
                if (dto.Effects.Count == 0)
                {
                    dto.Effects.Add($"非伴侣可直接使用的道具，可存入{Loc.Name}背包代为保管；触发使用时将直接丢回玩家面前由玩家亲自操作");
                }
            }

            dto.IsConsumable = canCompanionFeed;
            dto.IsHelpfulAid = canCompanionFeed && hasHelpful && !hasHarmful;
            dto.HasHarmfulEffect = hasHarmful;
            dto.RequiresConfirmation = requiresConfirmation;

            if (dto.Category == "consumable")
            {
                dto.CompactEffect = BuildConsumableSummaryAndCoverage(
                    dto.Effects,
                    totalHungerRestore,
                    totalExtraStamina,
                    maxInfStaminaSec,
                    infStaminaDrowsy,
                    reducedStatusAmounts,
                    reducedStatusOverTime,
                    clearedStatusSet,
                    addedHarmfulShorts,
                    miscCompactNotes,
                    hasAnyStatusClearAction,
                    hasChaosEffect,
                    hasThornsRemoval);
                dto.CompactEffectEn = BuildConsumableSummaryEn(
                    totalHungerRestore,
                    totalExtraStamina,
                    maxInfStaminaSec,
                    infStaminaDrowsy,
                    reducedStatusAmounts,
                    reducedStatusOverTime,
                    clearedStatusSet,
                    addedHarmfulShortsEn,
                    miscCompactNotesEn,
                    hasAnyStatusClearAction,
                    hasChaosEffect,
                    hasThornsRemoval);
            }

            return dto;
        }

        private static bool IsCoreDisplayStatus(CharacterAfflictions.STATUSTYPE st)
        {
            switch (st)
            {
                case CharacterAfflictions.STATUSTYPE.Injury:
                case CharacterAfflictions.STATUSTYPE.Hunger:
                case CharacterAfflictions.STATUSTYPE.Cold:
                case CharacterAfflictions.STATUSTYPE.Poison:
                case CharacterAfflictions.STATUSTYPE.Hot:
                case CharacterAfflictions.STATUSTYPE.Drowsy:
                case CharacterAfflictions.STATUSTYPE.Spores:
                case CharacterAfflictions.STATUSTYPE.Curse:
                    return true;
                default:
                    return false;
            }
        }

        private static void DescribeAfflictionEffect(
            Affliction aff,
            List<string> effects,
            Dictionary<CharacterAfflictions.STATUSTYPE, float> reducedStatusAmounts,
            HashSet<CharacterAfflictions.STATUSTYPE> reducedStatusOverTime,
            HashSet<CharacterAfflictions.STATUSTYPE> clearedStatusSet,
            List<string> addedHarmfulShorts,
            List<string> addedHarmfulShortsEn,
            List<string> miscCompactNotes,
            List<string> miscCompactNotesEn,
            ref float totalHungerRestore,
            ref float totalExtraStamina,
            ref float maxInfStaminaSec,
            ref float infStaminaDrowsy,
            ref bool hasHelpful,
            ref bool hasHarmful,
            ref bool hasAnyStatusClearAction,
            ref bool hasChaosEffect)
        {
            if (aff == null) return;

            if (aff is Affliction_AdjustStatus adj)
            {
                string stName = FormatStatusType(adj.statusType);
                if (adj.statusAmount < 0f)
                {
                    hasHelpful = true;
                    float absAmt = Mathf.Abs(adj.statusAmount);
                    effects.Add($"减轻 {stName} {absAmt * 100f:0.#}%");
                    if (adj.statusType == CharacterAfflictions.STATUSTYPE.Hunger)
                        totalHungerRestore += absAmt;
                    else
                    {
                        reducedStatusAmounts.TryGetValue(adj.statusType, out float prev);
                        reducedStatusAmounts[adj.statusType] = prev + absAmt;
                    }
                }
                else if (adj.statusAmount > 0f)
                {
                    hasHarmful = true;
                    effects.Add($"增加 {stName} +{adj.statusAmount * 100f:0.#}%");
                    addedHarmfulShorts.Add($"{stName}+{adj.statusAmount * 100f:0.#}%");
                    addedHarmfulShortsEn.Add($"{FormatStatusTypeEn(adj.statusType)} +{adj.statusAmount * 100f:0.#}%");
                }
                return;
            }

            if (aff is Affliction_ClearAllStatus clearAff)
            {
                hasHelpful = true;
                hasAnyStatusClearAction = true;
                for (int i = 0; i < NonCurseCoreAilments.Length; i++)
                    clearedStatusSet.Add(NonCurseCoreAilments[i]);
                if (!clearAff.excludeCurse)
                    clearedStatusSet.Add(CharacterAfflictions.STATUSTYPE.Curse);
                if (clearAff.includePetrify)
                    clearedStatusSet.Add(CharacterAfflictions.STATUSTYPE.Petrify);
                effects.Add(clearAff.excludeCurse
                    ? "清除 受伤/饥饿/冻伤/中毒/过热/困倦/孢子（不含诅咒/负重/荆棘）"
                    : "清除全部负面状态（含诅咒，不含负重/荆棘）");
                return;
            }

            if (aff is Affliction_HealAll healAll)
            {
                hasHelpful = true;
                hasAnyStatusClearAction = true;
                List<CharacterAfflictions.STATUSTYPE> list = GetHealAllAfflictionStatuses(healAll);
                var names = new List<string>(list.Count);
                for (int i = 0; i < list.Count; i++)
                {
                    clearedStatusSet.Add(list[i]);
                    names.Add(FormatStatusType(list[i]));
                }
                effects.Add($"持续恢复 {string.Join("/", names)}（上限 {healAll.maxHealing * 100f:0.#}%）");
                return;
            }

            if (aff is Affliction_AdjustColdOverTime coldOt)
            {
                if (coldOt.statusPerSecond < 0f)
                {
                    hasHelpful = true;
                    reducedStatusOverTime.Add(CharacterAfflictions.STATUSTYPE.Cold);
                    float total = Mathf.Abs(coldOt.statusPerSecond) * Mathf.Max(0.1f, coldOt.totalTime);
                    effects.Add($"持续减轻 冻伤（总计约 {total * 100f:0.#}%，持续 {coldOt.totalTime:0.#}s）");
                }
                else if (coldOt.statusPerSecond > 0f)
                {
                    hasHarmful = true;
                    effects.Add($"持续增加 冻伤（持续 {coldOt.totalTime:0.#}s）");
                    addedHarmfulShorts.Add("持续冻伤");
                    addedHarmfulShortsEn.Add("Cold over time");
                }
                return;
            }

            if (aff is Affliction_AdjustDrowsyOverTime drowsyOt)
            {
                if (drowsyOt.statusPerSecond < 0f)
                {
                    hasHelpful = true;
                    reducedStatusOverTime.Add(CharacterAfflictions.STATUSTYPE.Drowsy);
                    effects.Add($"持续减轻 困倦（持续 {drowsyOt.totalTime:0.#}s）");
                }
                else if (drowsyOt.statusPerSecond > 0f)
                {
                    hasHarmful = true;
                    effects.Add($"持续增加 困倦（持续 {drowsyOt.totalTime:0.#}s）");
                    addedHarmfulShorts.Add("持续困倦");
                    addedHarmfulShortsEn.Add("Drowsy over time");
                }
                return;
            }

            if (aff is Affliction_AdjustStatusOverTime statusOt)
            {
                if (statusOt.statusPerSecond < 0f)
                {
                    hasHelpful = true;
                    effects.Add($"持续减轻状态（持续 {statusOt.totalTime:0.#}s）");
                    miscCompactNotes.Add($"持续减负{statusOt.totalTime:0.#}s");
                    miscCompactNotesEn.Add($"Relief {statusOt.totalTime:0.#}s");
                }
                else if (statusOt.statusPerSecond > 0f)
                {
                    hasHarmful = true;
                    effects.Add($"持续增加负面状态（持续 {statusOt.totalTime:0.#}s）");
                    addedHarmfulShorts.Add("持续负面状态");
                    addedHarmfulShortsEn.Add("Debuff over time");
                }
                return;
            }

            if (aff is Affliction_AddBonusStamina bonusStam)
            {
                if (bonusStam.staminaAmount > 0f)
                {
                    hasHelpful = true;
                    totalExtraStamina += bonusStam.staminaAmount;
                    effects.Add($"获得额外体力 +{bonusStam.staminaAmount * 100f:0.#}%");
                }
                return;
            }

            if (aff is Affliction_InfiniteStamina infStam)
            {
                hasHelpful = true;
                if (infStam.totalTime > maxInfStaminaSec) maxInfStaminaSec = infStam.totalTime;
                string drowsyNote = string.Empty;
                if (infStam.drowsyAffliction is Affliction_AdjustStatus drowsyAdj && drowsyAdj.statusAmount > 0.001f)
                {
                    if (drowsyAdj.statusAmount > infStaminaDrowsy) infStaminaDrowsy = drowsyAdj.statusAmount;
                    drowsyNote = $"（结束后困倦 +{drowsyAdj.statusAmount * 100f:0.#}%）";
                }
                else if (infStam.drowsyAffliction is Affliction_AdjustDrowsyOverTime drowsyEnd && drowsyEnd.statusPerSecond > 0.001f)
                {
                    float tot = drowsyEnd.statusPerSecond * Mathf.Max(0.1f, drowsyEnd.totalTime);
                    if (tot > infStaminaDrowsy) infStaminaDrowsy = tot;
                    drowsyNote = $"（结束后持续困倦约 +{tot * 100f:0.#}%）";
                }
                effects.Add($"短时无限体力 {infStam.totalTime:0.#}s{drowsyNote}");
                return;
            }

            if (aff is Affliction_RadiateInfiniteStam radInf)
            {
                hasHelpful = true;
                if (radInf.totalTime > maxInfStaminaSec) maxInfStaminaSec = radInf.totalTime;
                effects.Add($"群体辐射无限体力（半径 {radInf.radius:0.#}m，持续 {radInf.totalTime:0.#}s）");
                miscCompactNotes.Add($"群体无限体力{radInf.totalTime:0.#}s");
                miscCompactNotesEn.Add($"Team Inf. Stamina {radInf.totalTime:0.#}s");
                return;
            }

            if (aff is Affliction_MassSuperJump massJump)
            {
                hasHelpful = true;
                effects.Add($"群体超级跳（半径 {massJump.radius:0.#}m，持续 {massJump.totalTime:0.#}s）");
                miscCompactNotes.Add("群体超级跳");
                miscCompactNotesEn.Add("Team Super Jump");
                return;
            }

            if (aff is Affliction_BingBongShield)
            {
                hasHelpful = true;
                effects.Add($"BingBong 护盾无敌（持续 {aff.totalTime:0.#}s）");
                miscCompactNotes.Add($"护盾{aff.totalTime:0.#}s");
                miscCompactNotesEn.Add($"Shield {aff.totalTime:0.#}s");
                return;
            }

            if (aff is Affliction_Numb)
            {
                hasHelpful = true;
                effects.Add($"止痛麻木（持续 {aff.totalTime:0.#}s）");
                miscCompactNotes.Add($"止痛{aff.totalTime:0.#}s");
                miscCompactNotesEn.Add($"Numb {aff.totalTime:0.#}s");
                return;
            }

            if (aff is Affliction_Glowing)
            {
                hasHelpful = true;
                effects.Add($"自身发光照明（持续 {aff.totalTime:0.#}s）");
                miscCompactNotes.Add($"发光{aff.totalTime:0.#}s");
                miscCompactNotesEn.Add($"Glow {aff.totalTime:0.#}s");
                return;
            }

            if (aff is Affliction_DoubleJumpAmulet)
            {
                hasHelpful = true;
                effects.Add("赋予二段跳能力");
                miscCompactNotes.Add("二段跳");
                miscCompactNotesEn.Add("Double Jump");
                return;
            }

            if (aff is Affliction_Chaos)
            {
                hasHarmful = true;
                hasChaosEffect = true;
                effects.Add("混沌效果：随机重分配全部负面状态与体力");
                return;
            }

            if (aff is Affliction_Sunscreen)
            {
                hasHelpful = true;
                effects.Add($"防晒隔热（持续 {aff.totalTime:0.#}s）");
                miscCompactNotes.Add($"防晒{aff.totalTime:0.#}s");
                miscCompactNotesEn.Add($"Sunscreen {aff.totalTime:0.#}s");
                return;
            }

            if (aff is Affliction_NoHunger)
            {
                hasHelpful = true;
                effects.Add($"暂缓饥饿增长（持续 {aff.totalTime:0.#}s）");
                miscCompactNotes.Add($"免饥{aff.totalTime:0.#}s");
                miscCompactNotesEn.Add($"No Hunger {aff.totalTime:0.#}s");
                return;
            }

            if (aff is Affliction_FasterBoi)
            {
                hasHelpful = true;
                effects.Add($"移动与攀爬加速（持续 {aff.totalTime:0.#}s）");
                miscCompactNotes.Add($"加速{aff.totalTime:0.#}s");
                miscCompactNotesEn.Add($"Speed {aff.totalTime:0.#}s");
                return;
            }

            if (aff is Affliction_Invincibility)
            {
                hasHelpful = true;
                effects.Add($"短暂无敌（持续 {aff.totalTime:0.#}s）");
                miscCompactNotes.Add($"无敌{aff.totalTime:0.#}s");
                miscCompactNotesEn.Add($"Invincible {aff.totalTime:0.#}s");
                return;
            }

            if (aff is Affliction_LowGravity)
            {
                hasHelpful = true;
                effects.Add($"低重力跳跃（持续 {aff.totalTime:0.#}s）");
                miscCompactNotes.Add("低重力");
                miscCompactNotesEn.Add("Low Gravity");
                return;
            }

            if (aff is Affliction_ClimbingChalk)
            {
                hasHelpful = true;
                effects.Add($"降低攀爬体力消耗（持续 {aff.totalTime:0.#}s）");
                miscCompactNotes.Add("省力爬壁");
                miscCompactNotesEn.Add("Climb Chalk");
                return;
            }

            if (aff is Affliction_PoisonOverTime pot)
            {
                hasHarmful = true;
                effects.Add($"造成持续中毒（持续 {pot.totalTime:0.#}s）");
                addedHarmfulShorts.Add("持续中毒");
                addedHarmfulShortsEn.Add("Poison over time");
                return;
            }

            if (aff is Affliction_Exhaustion exh)
            {
                hasHarmful = true;
                effects.Add($"力竭消耗体力（扣减 {exh.drainAmount * 100f:0.#}%，持续 {exh.totalTime:0.#}s）");
                addedHarmfulShorts.Add("力竭耗体");
                addedHarmfulShortsEn.Add("Exhaustion");
                return;
            }

            if (aff is Affliction_Blind)
            {
                hasHarmful = true;
                effects.Add($"致盲（持续 {aff.totalTime:0.#}s）");
                addedHarmfulShorts.Add("致盲");
                addedHarmfulShortsEn.Add("Blind");
                return;
            }

            if (aff is Affliction_ZombieBite zb)
            {
                hasHarmful = true;
                effects.Add($"僵尸咬伤：持续孢子感染（持续 {zb.totalTime:0.#}s）");
                addedHarmfulShorts.Add("孢子感染");
                addedHarmfulShortsEn.Add("Spores infection");
                return;
            }

            if (aff is Affliction_PreventPoisonHealing)
            {
                hasHarmful = true;
                effects.Add($"抑制解毒（持续 {aff.totalTime:0.#}s）");
                addedHarmfulShorts.Add("禁解毒");
                addedHarmfulShortsEn.Add("Blocks poison cure");
                return;
            }

            // 未知新子类不再盲目标记为有益（避免新版本负面异常被误判为安全补给）
            string affName = aff.GetType().Name.Replace("Affliction_", "");
            effects.Add($"附加状态效果：{affName}（持续 {aff.totalTime:0.#}s）");
            miscCompactNotes.Add(affName);
            miscCompactNotesEn.Add(affName);
        }

        private static string BuildConsumableSummaryAndCoverage(
            List<string> effects,
            float totalHungerRestore,
            float totalExtraStamina,
            float maxInfStaminaSec,
            float infStaminaDrowsy,
            Dictionary<CharacterAfflictions.STATUSTYPE, float> reducedStatusAmounts,
            HashSet<CharacterAfflictions.STATUSTYPE> reducedStatusOverTime,
            HashSet<CharacterAfflictions.STATUSTYPE> clearedStatusSet,
            List<string> addedHarmfulShorts,
            List<string> miscCompactNotes,
            bool hasAnyStatusClearAction,
            bool hasChaosEffect,
            bool hasThornsRemoval)
        {
            if (hasChaosEffect)
            {
                return "随机重分配状态";
            }

            bool hasMedicalStatusHeal =
                hasAnyStatusClearAction ||
                reducedStatusAmounts.Count > 0 ||
                reducedStatusOverTime.Count > 0 ||
                hasThornsRemoval;

            var parts = new List<string>(4);

            if (hasAnyStatusClearAction && clearedStatusSet.Count > 0)
            {
                bool clearsAllNonCurse = true;
                for (int i = 0; i < NonCurseCoreAilments.Length; i++)
                {
                    if (!clearedStatusSet.Contains(NonCurseCoreAilments[i]))
                    {
                        clearsAllNonCurse = false;
                        break;
                    }
                }

                bool clearsCurse = clearedStatusSet.Contains(CharacterAfflictions.STATUSTYPE.Curse);
                if (clearsAllNonCurse)
                {
                    parts.Add(clearsCurse ? "清全负面(含咒,不含重/刺/石)" : "清伤/饥/冻/毒/热/困/孢(不含咒/重/刺/石)");
                }
                else
                {
                    var clrShorts = new List<string>();
                    var unclrFull = new List<string>();
                    var unclrShorts = new List<string>();
                    for (int i = 0; i < CoreAilmentOrder.Length; i++)
                    {
                        CharacterAfflictions.STATUSTYPE st = CoreAilmentOrder[i];
                        bool covered = clearedStatusSet.Contains(st) ||
                                       reducedStatusAmounts.ContainsKey(st) ||
                                       reducedStatusOverTime.Contains(st) ||
                                       (st == CharacterAfflictions.STATUSTYPE.Hunger && totalHungerRestore > 0.01f);
                        if (covered)
                        {
                            clrShorts.Add(FormatStatusShort(st));
                        }
                        else
                        {
                            unclrFull.Add(FormatStatusType(st));
                            if (unclrShorts.Count < 4) unclrShorts.Add(FormatStatusShort(st));
                        }
                    }

                    if (unclrFull.Count > 0)
                    {
                        effects.Add($"仅清除上述状态，无法减轻 {string.Join("/", unclrFull)}");
                    }

                    string clrText = clrShorts.Count > 0 ? $"仅清{string.Join("/", clrShorts)}" : "局部清除";
                    string unclrText = unclrShorts.Count > 0 ? $",不解{string.Join("/", unclrShorts)}" : string.Empty;
                    parts.Add($"{clrText}{unclrText}");
                }
            }
            else if (reducedStatusAmounts.Count > 0 || reducedStatusOverTime.Count > 0 || hasThornsRemoval)
            {
                var healItems = new List<string>();
                foreach (var kv in reducedStatusAmounts)
                {
                    healItems.Add($"{FormatStatusType(kv.Key)}{kv.Value * 100f:0.#}%");
                }
                foreach (CharacterAfflictions.STATUSTYPE ot in reducedStatusOverTime)
                {
                    if (!reducedStatusAmounts.ContainsKey(ot))
                    {
                        healItems.Add($"持续{FormatStatusType(ot)}");
                    }
                }
                if (hasThornsRemoval)
                {
                    healItems.Add("拔荆棘");
                }

                // 明确列出不能解除的主要负面状态（如急救箱只减受伤，直接点明不解冻/毒/饥/热！）
                var unhealedFull = new List<string>();
                var unhealedShorts = new List<string>();
                for (int i = 0; i < CoreAilmentOrder.Length; i++)
                {
                    CharacterAfflictions.STATUSTYPE st = CoreAilmentOrder[i];
                    bool covered = reducedStatusAmounts.ContainsKey(st) ||
                                   reducedStatusOverTime.Contains(st) ||
                                   (st == CharacterAfflictions.STATUSTYPE.Hunger && totalHungerRestore > 0.01f);
                    if (!covered)
                    {
                        unhealedFull.Add(FormatStatusType(st));
                        if (unhealedShorts.Count < 4) unhealedShorts.Add(FormatStatusShort(st));
                    }
                }

                if (unhealedFull.Count > 0)
                {
                    effects.Add($"仅减轻上述状态，无法减轻 {string.Join("/", unhealedFull)}");
                }

                string healText = healItems.Count > 0 ? $"仅减{string.Join("/", healItems)}" : "单项医疗";
                string notText = unhealedShorts.Count > 0 ? $",不解{string.Join("/", unhealedShorts)}" : string.Empty;
                parts.Add($"{healText}{notText}");
            }

            if (totalHungerRestore > 0.01f && !hasAnyStatusClearAction)
            {
                parts.Add($"饱食+{totalHungerRestore * 100f:0.#}%");
            }
            if (totalExtraStamina > 0.01f)
            {
                parts.Add($"额外体力+{totalExtraStamina * 100f:0.#}%");
            }
            if (maxInfStaminaSec > 0.1f)
            {
                parts.Add(infStaminaDrowsy > 0.001f
                    ? $"无限体力{maxInfStaminaSec:0.#}s,困倦+{infStaminaDrowsy * 100f:0.#}%"
                    : $"无限体力{maxInfStaminaSec:0.#}s");
            }
            if (parts.Count == 0 && miscCompactNotes.Count > 0)
            {
                parts.Add(string.Join(",", miscCompactNotes.GetRange(0, Mathf.Min(2, miscCompactNotes.Count))));
            }
            if (!hasMedicalStatusHeal && addedHarmfulShorts.Count > 0)
            {
                parts.Add(addedHarmfulShorts[0]);
            }

            return parts.Count > 0 ? string.Join(",", parts) : null;
        }

        private static string BuildConsumableSummaryEn(
            float totalHungerRestore,
            float totalExtraStamina,
            float maxInfStaminaSec,
            float infStaminaDrowsy,
            Dictionary<CharacterAfflictions.STATUSTYPE, float> reducedStatusAmounts,
            HashSet<CharacterAfflictions.STATUSTYPE> reducedStatusOverTime,
            HashSet<CharacterAfflictions.STATUSTYPE> clearedStatusSet,
            List<string> addedHarmfulShortsEn,
            List<string> miscCompactNotesEn,
            bool hasAnyStatusClearAction,
            bool hasChaosEffect,
            bool hasThornsRemoval)
        {
            if (hasChaosEffect)
                return "Randomizes afflictions & stamina";

            bool hasMedicalStatusHeal =
                hasAnyStatusClearAction ||
                reducedStatusAmounts.Count > 0 ||
                reducedStatusOverTime.Count > 0 ||
                hasThornsRemoval;

            var parts = new List<string>(4);

            if (hasAnyStatusClearAction && clearedStatusSet.Count > 0)
            {
                bool clearsAllNonCurse = true;
                for (int i = 0; i < NonCurseCoreAilments.Length; i++)
                {
                    if (!clearedStatusSet.Contains(NonCurseCoreAilments[i]))
                    {
                        clearsAllNonCurse = false;
                        break;
                    }
                }
                bool clearsCurse = clearedStatusSet.Contains(CharacterAfflictions.STATUSTYPE.Curse);
                if (clearsAllNonCurse)
                {
                    parts.Add(clearsCurse ? "Clears all ailments (incl. Curse)" : "Clears main ailments");
                }
                else
                {
                    var clrNames = new List<string>();
                    for (int i = 0; i < CoreAilmentOrder.Length; i++)
                    {
                        CharacterAfflictions.STATUSTYPE st = CoreAilmentOrder[i];
                        bool covered = clearedStatusSet.Contains(st) ||
                                       reducedStatusAmounts.ContainsKey(st) ||
                                       reducedStatusOverTime.Contains(st) ||
                                       (st == CharacterAfflictions.STATUSTYPE.Hunger && totalHungerRestore > 0.01f);
                        if (covered) clrNames.Add(FormatStatusTypeEn(st));
                    }
                    parts.Add(clrNames.Count > 0 ? $"Clears {string.Join("/", clrNames)}" : "Partial ailment cure");
                }
            }
            else if (reducedStatusAmounts.Count > 0 || reducedStatusOverTime.Count > 0 || hasThornsRemoval)
            {
                var healItems = new List<string>();
                foreach (var kv in reducedStatusAmounts)
                    healItems.Add($"{FormatStatusTypeEn(kv.Key)} -{kv.Value * 100f:0.#}%");
                foreach (CharacterAfflictions.STATUSTYPE ot in reducedStatusOverTime)
                {
                    if (!reducedStatusAmounts.ContainsKey(ot))
                        healItems.Add($"Eases {FormatStatusTypeEn(ot)}");
                }
                if (hasThornsRemoval) healItems.Add("Removes Thorns");
                parts.Add(healItems.Count > 0 ? string.Join(", ", healItems) : "Targeted heal");
            }

            if (totalHungerRestore > 0.01f && !hasAnyStatusClearAction)
                parts.Add($"Hunger -{totalHungerRestore * 100f:0.#}%");
            if (totalExtraStamina > 0.01f)
                parts.Add($"Bonus Stamina +{totalExtraStamina * 100f:0.#}%");
            if (maxInfStaminaSec > 0.1f)
            {
                parts.Add(infStaminaDrowsy > 0.001f
                    ? $"Inf. Stamina {maxInfStaminaSec:0.#}s, Drowsy +{infStaminaDrowsy * 100f:0.#}%"
                    : $"Inf. Stamina {maxInfStaminaSec:0.#}s");
            }
            if (parts.Count == 0 && miscCompactNotesEn.Count > 0)
                parts.Add(string.Join(", ", miscCompactNotesEn.GetRange(0, Mathf.Min(2, miscCompactNotesEn.Count))));
            if (!hasMedicalStatusHeal && addedHarmfulShortsEn.Count > 0)
                parts.Add(addedHarmfulShortsEn[0]);

            return parts.Count > 0 ? string.Join(", ", parts) : null;
        }

        public static string FormatStatusTypeEn(CharacterAfflictions.STATUSTYPE st)
        {
            switch (st)
            {
                case CharacterAfflictions.STATUSTYPE.Injury: return "Injury";
                case CharacterAfflictions.STATUSTYPE.Hunger: return "Hunger";
                case CharacterAfflictions.STATUSTYPE.Cold: return "Cold";
                case CharacterAfflictions.STATUSTYPE.Poison: return "Poison";
                case CharacterAfflictions.STATUSTYPE.Crab: return "Crab";
                case CharacterAfflictions.STATUSTYPE.Curse: return "Curse";
                case CharacterAfflictions.STATUSTYPE.Drowsy: return "Drowsy";
                case CharacterAfflictions.STATUSTYPE.Weight: return "Weight";
                case CharacterAfflictions.STATUSTYPE.Hot: return "Heat";
                case CharacterAfflictions.STATUSTYPE.Thorns: return "Thorns";
                case CharacterAfflictions.STATUSTYPE.Spores: return "Spores";
                case CharacterAfflictions.STATUSTYPE.Web: return "Web";
                case CharacterAfflictions.STATUSTYPE.Arrow: return "Arrow";
                case CharacterAfflictions.STATUSTYPE.Petrify: return "Petrify";
                case CharacterAfflictions.STATUSTYPE.FlyTrap: return "Fly Trap";
                default: return st.ToString();
            }
        }

        /// <summary>
        /// 实时刷新物品的剩余次数、燃料/绳长、耐久百分比与提灯点亮状态。
        /// 兼容全新未触发过 DataEntryKey.ItemUses / Fuel 写入的道具（如潘多拉魔盒 3 次、满燃料提灯、绳卷等）。
        /// </summary>
        public static void PopulateDynamicDurability(ItemInfoDto dto, Item item, ItemInstanceData data, bool? overrideLightLit = null)
        {
            if (dto == null || item == null) return;

            dto.UsesRemaining = null;
            dto.TotalUses = null;
            dto.Fuel = null;
            dto.MaxFuel = null;
            dto.DurabilityPct = null;
            dto.DurabilityLabel = string.Empty;
            dto.LightLit = null;

            try
            {
                bool hasTotalUses = item.totalUses > 1;
                if (hasTotalUses)
                {
                    dto.TotalUses = item.totalUses;
                }

                if (data != null && data.TryGetDataEntry(DataEntryKey.ItemUses, out OptionableIntItemData usesEntry) && usesEntry != null && usesEntry.HasData)
                {
                    dto.UsesRemaining = usesEntry.Value;
                }
                else if (hasTotalUses)
                {
                    dto.UsesRemaining = item.totalUses;
                }

                float maxFuel = 0f;
                bool isFuelLight = false;
                bool isRopeSpool = false;

                Lantern lantern = item.GetComponentInChildren<Lantern>(true);
                if (lantern != null)
                {
                    maxFuel = lantern.startingFuel > 0.1f ? lantern.startingFuel : 90f;
                    isFuelLight = true;
                }
                else
                {
                    Candle candle = item.GetComponentInChildren<Candle>(true);
                    if (candle != null)
                    {
                        maxFuel = candle.startingFuel > 0.1f ? candle.startingFuel : 90f;
                        isFuelLight = true;
                    }
                    else
                    {
                        RopeSpool spool = item.GetComponentInChildren<RopeSpool>(true);
                        if (spool != null)
                        {
                            maxFuel = spool.ropeStartFuel > 0.1f ? spool.ropeStartFuel : 0f;
                            isRopeSpool = true;
                        }
                    }
                }

                if (maxFuel > 0.01f)
                {
                    dto.MaxFuel = (float)Math.Round(maxFuel, 2);
                }

                if (data != null && data.TryGetDataEntry(DataEntryKey.Fuel, out FloatItemData fuelEntry) && fuelEntry != null)
                {
                    dto.Fuel = (float)Math.Round(Mathf.Max(0f, fuelEntry.Value), 2);
                }
                else if (maxFuel > 0.01f)
                {
                    dto.Fuel = (float)Math.Round(maxFuel, 2);
                }

                if (isFuelLight)
                {
                    if (overrideLightLit.HasValue)
                    {
                        dto.LightLit = overrideLightLit.Value;
                    }
                    else if (data != null && data.TryGetDataEntry((DataEntryKey)3, out BoolItemData litEntry) && litEntry != null)
                    {
                        dto.LightLit = litEntry.Value;
                    }
                    else
                    {
                        dto.LightLit = false;
                    }
                }

                float? ratio = null;
                if (data != null && data.TryGetDataEntry(DataEntryKey.UseRemainingPercentage, out FloatItemData pctEntry) && pctEntry != null)
                {
                    ratio = Mathf.Clamp01(pctEntry.Value);
                }
                else if (dto.Fuel.HasValue && dto.MaxFuel.HasValue && dto.MaxFuel.Value > 0.01f)
                {
                    ratio = Mathf.Clamp01(dto.Fuel.Value / dto.MaxFuel.Value);
                }
                else if (dto.UsesRemaining.HasValue && dto.TotalUses.HasValue && dto.TotalUses.Value > 1)
                {
                    ratio = Mathf.Clamp01((float)dto.UsesRemaining.Value / dto.TotalUses.Value);
                }

                if (ratio.HasValue)
                {
                    dto.DurabilityPct = Mathf.RoundToInt(ratio.Value * 100f);
                }

                if (dto.UsesRemaining.HasValue && dto.TotalUses.HasValue && dto.TotalUses.Value > 1)
                {
                    dto.DurabilityLabel = $"剩余 {dto.UsesRemaining.Value}/{dto.TotalUses.Value} 次";
                }
                else if (dto.UsesRemaining.HasValue)
                {
                    dto.DurabilityLabel = $"剩余 {dto.UsesRemaining.Value} 次";
                }
                else if (dto.Fuel.HasValue && dto.MaxFuel.HasValue && dto.MaxFuel.Value > 0.01f)
                {
                    int pct = dto.DurabilityPct ?? Mathf.RoundToInt(Mathf.Clamp01(dto.Fuel.Value / dto.MaxFuel.Value) * 100f);
                    dto.DurabilityLabel = isRopeSpool
                        ? $"剩余长度 {dto.Fuel.Value:0.#}/{dto.MaxFuel.Value:0.#} ({pct}%)"
                        : $"燃料 {pct}% ({dto.Fuel.Value:0.#}/{dto.MaxFuel.Value:0.#})";
                }
                else if (dto.DurabilityPct.HasValue)
                {
                    dto.DurabilityLabel = $"耐久 {dto.DurabilityPct.Value}%";
                }
                else if (dto.Fuel.HasValue)
                {
                    dto.DurabilityLabel = $"剩余量 {dto.Fuel.Value:0.#}";
                }
            }
            catch { }
        }

        public static bool IsFaerieLanternPrefab(Item item)
        {
            if (item == null) return false;
            string n = (item.name ?? string.Empty).ToLowerInvariant();
            if (n.Contains("faerie") || n.Contains("fairy") || n.Contains("fey"))
                return true;
            try
            {
                var fields = item.GetComponentsInChildren<Peak.StatusFieldBase>(true);
                for (int i = 0; i < fields.Length; i++)
                {
                    Peak.StatusFieldBase f = fields[i];
                    if (f == null) continue;
                    if (f.statusAmountPerSecond < 0f && f.statusType != CharacterAfflictions.STATUSTYPE.Cold)
                    {
                        return true;
                    }
                    if (f.additionalStatuses != null)
                    {
                        for (int k = 0; k < f.additionalStatuses.Count; k++)
                        {
                            Peak.StatusFieldBase.StatusFieldStatus extra = f.additionalStatuses[k];
                            if (extra != null && extra.statusAmountPerSecond < 0f && extra.statusType != CharacterAfflictions.STATUSTYPE.Cold)
                            {
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        public static Character ResolveTargetCharacter(string target, out string resolvedRole)
        {
            Character local = StateSampler.TryGetLocalCharacter();
            string t = (target ?? string.Empty).Trim();

            if (string.IsNullOrEmpty(t) ||
                t.Equals("player", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("self", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("local", StringComparison.OrdinalIgnoreCase) ||
                t == "玩家")
            {
                resolvedRole = "player";
                return local;
            }

            List<Character> all = null;
            try { all = PlayerHandler.GetAllPlayerCharacters(); } catch { }
            if (all == null)
            {
                try { all = Character.AllCharacters; } catch { }
            }
            if (all != null)
            {
                bool genericTeammate =
                    t.Equals("teammate", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("friend", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("ally", StringComparison.OrdinalIgnoreCase) ||
                    t == "队友";
                if (genericTeammate)
                {
                    Character nearestAlive = null;
                    float nearestAliveDist = float.MaxValue;
                    Character nearestAny = null;
                    float nearestAnyDist = float.MaxValue;
                    Vector3 refPos = local != null ? local.Center : Vector3.zero;
                    for (int i = 0; i < all.Count; i++)
                    {
                        Character c = all[i];
                        if (c == null || c.IsLocal || c.isBot || c.isScoutmaster) continue;
                        float d = local != null ? Vector3.Distance(refPos, c.Center) : 0f;
                        if (d < nearestAnyDist)
                        {
                            nearestAnyDist = d;
                            nearestAny = c;
                        }
                        bool alive = c.data != null && !c.data.dead;
                        if (alive && d < nearestAliveDist)
                        {
                            nearestAliveDist = d;
                            nearestAlive = c;
                        }
                    }
                    Character chosen = nearestAlive ?? nearestAny;
                    if (chosen != null)
                    {
                        resolvedRole = "teammate";
                        return chosen;
                    }
                }

                bool parsedActor = int.TryParse(t.Replace("actor:", ""), out int actorNum);
                for (int i = 0; i < all.Count; i++)
                {
                    Character c = all[i];
                    if (c == null || c.isBot || c.isScoutmaster) continue;

                    int cActor = -1;
                    try
                    {
                        if (c.refs != null && c.refs.view != null && c.refs.view.Owner != null)
                            cActor = c.refs.view.Owner.ActorNumber;
                    }
                    catch { }

                    bool matchActor = parsedActor && cActor == actorNum;
                    bool matchName = !string.IsNullOrEmpty(c.characterName) &&
                                     (c.characterName.Equals(t, StringComparison.OrdinalIgnoreCase) ||
                                      c.characterName.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0);

                    if (matchActor || matchName)
                    {
                        resolvedRole = c.IsLocal ? "player" : "teammate";
                        return c;
                    }
                }
            }

            resolvedRole = "not_found";
            return null;
        }

        public static string FormatStatusType(CharacterAfflictions.STATUSTYPE st)
        {
            switch (st)
            {
                case CharacterAfflictions.STATUSTYPE.Injury: return "受伤";
                case CharacterAfflictions.STATUSTYPE.Hunger: return "饥饿";
                case CharacterAfflictions.STATUSTYPE.Cold: return "冻伤";
                case CharacterAfflictions.STATUSTYPE.Poison: return "中毒";
                case CharacterAfflictions.STATUSTYPE.Crab: return "螃蟹夹伤";
                case CharacterAfflictions.STATUSTYPE.Curse: return "诅咒";
                case CharacterAfflictions.STATUSTYPE.Drowsy: return "困倦";
                case CharacterAfflictions.STATUSTYPE.Weight: return "负重";
                case CharacterAfflictions.STATUSTYPE.Hot: return "过热";
                case CharacterAfflictions.STATUSTYPE.Thorns: return "荆棘";
                case CharacterAfflictions.STATUSTYPE.Spores: return "孢子";
                case CharacterAfflictions.STATUSTYPE.Web: return "蛛网";
                case CharacterAfflictions.STATUSTYPE.Arrow: return "箭矢";
                case CharacterAfflictions.STATUSTYPE.Petrify: return "石化";
                case CharacterAfflictions.STATUSTYPE.FlyTrap: return "捕蝇草";
                default: return st.ToString();
            }
        }

        private static int SafeCarryWeight(Item item)
        {
            try { return item.CarryWeight; } catch { return 0; }
        }

        private static string CleanPrefabName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "UnknownItem";
            return name.Replace("(Clone)", "").Trim();
        }

        private static void CollectTags(Item.ItemTags tags, List<string> dest)
        {
            if (tags == Item.ItemTags.None) return;
            foreach (Item.ItemTags flag in Enum.GetValues(typeof(Item.ItemTags)))
            {
                if (flag == Item.ItemTags.None) continue;
                if ((tags & flag) == flag)
                {
                    dest.Add(flag.ToString());
                }
            }
        }
    }
}
