using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using PeakCompanion.Core;
using Photon.Pun;
using UnityEngine;

namespace PeakCompanion.Patches
{
    /// <summary>
    /// 非主观布娃娃（Ragdoll）归因与防抖追踪器：
    /// - 排除做表情（装死/后空翻）、摔落伤害、开局海滩昏迷、侦察炮、抓钩、瀑布等主观或已有事件覆盖的倒地；
    /// - 精准归因「伴侣刚丢出道具命中（命中反馈）」「队友丢掷道具/抛摔/香蕉皮整蛊（点名记仇）」「环境滑倒/风滚草/龙卷风/爆炸」；
    /// - 按角色实施独立冷却保护，避免滚地或连续碰撞刷屏。
    /// </summary>
    internal static class RagdollAttributionTracker
    {
        private const float LocalPlayerCooldownSec = 14.0f;
        private const float TeammateCooldownSec = 16.0f;
        private const float CompanionHitCooldownSec = 5.0f;
        private const float MaxTeammateObserveDist = 24.0f;

        private sealed class CauseHint
        {
            public string CauseKind = string.Empty; // "companion_prank_hit" | "thrown_item" | "item_impact" | "banana_slip" | "jellyfish_slip" | "character_throw" | "tumbleweed"
            public string ItemName = string.Empty;
            public Item Item;
            public Character Culprit;
            public bool IsCompanionThrow;
            public float ExpiresAt;
        }

        private static readonly BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        internal static readonly FieldInfo AnimCharField = typeof(CharacterAnimations).GetField("character", AnyInstance);
        internal static readonly FieldInfo AnimEmotingField = typeof(CharacterAnimations).GetField("emoting", AnyInstance);
        internal static readonly FieldInfo AnimSinceEmoteField = typeof(CharacterAnimations).GetField("sinceEmoteStart", AnyInstance);
        internal static readonly FieldInfo BonkableItemField = typeof(Bonkable).GetField("item", AnyInstance);
        internal static readonly FieldInfo BananaItemField = typeof(BananaPeel).GetField("item", AnyInstance);
        internal static readonly FieldInfo GrabbingCharField = typeof(CharacterGrabbing).GetField("character", AnyInstance);
        internal static readonly FieldInfo DataGrabbedPlayerField = typeof(CharacterData).GetField("grabbedPlayer", AnyInstance);

        private static readonly Dictionary<int, float> SelfSuppressUntil = new Dictionary<int, float>();
        private static readonly Dictionary<int, CauseHint> CauseHints = new Dictionary<int, CauseHint>();
        private static readonly Dictionary<int, float> EventCooldownUntil = new Dictionary<int, float>();

        private static int _selfFallCheckDepth;
        private static float _lastExplosionAt = -999f;
        private static Vector3 _lastExplosionPos;
        private static bool _lastExplosionWasCompanion;
        private static float _lastTornadoAt = -999f;
        private static Vector3 _lastTornadoPos;

        public static void EnterSelfFallCheck()
        {
            _selfFallCheckDepth++;
        }

        public static void ExitSelfFallCheck()
        {
            if (_selfFallCheckDepth > 0) _selfFallCheckDepth--;
        }

        public static void MarkSelfSuppressed(Character ch, float durationSec)
        {
            if (ch == null) return;
            int id = ch.GetInstanceID();
            float until = Time.unscaledTime + Mathf.Clamp(durationSec, 0.2f, 10f);
            if (!SelfSuppressUntil.TryGetValue(id, out float prev) || until > prev)
            {
                SelfSuppressUntil[id] = until;
            }
        }

        public static void RecordCauseHint(Character victim, string causeKind, string itemName, Character culprit, bool isCompanionThrow, float ttlSec = 0.75f, Item item = null)
        {
            if (victim == null) return;
            CauseHints[victim.GetInstanceID()] = new CauseHint
            {
                CauseKind = causeKind ?? string.Empty,
                ItemName = itemName ?? string.Empty,
                Item = item,
                Culprit = culprit,
                IsCompanionThrow = isCompanionThrow,
                ExpiresAt = Time.unscaledTime + Mathf.Clamp(ttlSec, 0.2f, 2.0f)
            };
        }

        public static void RecordExplosion(Vector3 pos, bool isCompanion)
        {
            _lastExplosionAt = Time.unscaledTime;
            _lastExplosionPos = pos;
            _lastExplosionWasCompanion = isCompanion;
        }

        public static void RecordTornadoCapture(Vector3 pos)
        {
            _lastTornadoAt = Time.unscaledTime;
            _lastTornadoPos = pos;
        }

        private static bool IsSelfSuppressed(Character ch)
        {
            if (ch == null) return true;
            if (_selfFallCheckDepth > 0) return true;

            int id = ch.GetInstanceID();
            float now = Time.unscaledTime;
            if (SelfSuppressUntil.TryGetValue(id, out float until))
            {
                if (now < until) return true;
                SelfSuppressUntil.Remove(id);
            }

            try
            {
                if (ch.data != null && ch.data.usingEmoteWheel)
                    return true;

                CharacterAnimations anims = ch.refs != null ? ch.refs.animations : null;
                if (anims != null)
                {
                    bool emoting = AnimEmotingField != null && AnimEmotingField.GetValue(anims) is bool em && em;
                    if (emoting) return true;
                    float sinceEmote = AnimSinceEmoteField != null && AnimSinceEmoteField.GetValue(anims) is float se ? se : 999f;
                    if (sinceEmote >= 0f && sinceEmote < 2.2f) return true;
                }
            }
            catch { }

            return false;
        }

        private static CauseHint ConsumeCauseHint(Character victim)
        {
            if (victim == null) return null;
            int id = victim.GetInstanceID();
            if (!CauseHints.TryGetValue(id, out CauseHint hint)) return null;
            CauseHints.Remove(id);
            return Time.unscaledTime <= hint.ExpiresAt ? hint : null;
        }

        internal static string ResolveItemDisplayName(Item item, string fallback = "道具")
        {
            if (item == null) return fallback;
            try
            {
                if (item.UIData != null && !string.IsNullOrWhiteSpace(item.UIData.itemName))
                {
                    return item.UIData.itemName.Trim();
                }
                string clean = (item.name ?? string.Empty).Replace("(Clone)", string.Empty).Trim();
                if (!string.IsNullOrEmpty(clean)) return clean;
            }
            catch { }
            return fallback;
        }

        private static string FormatCharacterRef(Character ch, out string role, out string rawName)
        {
            if (ch == null)
            {
                role = "unknown";
                rawName = string.Empty;
                return "未知对象";
            }

            rawName = !string.IsNullOrWhiteSpace(ch.characterName) ? ch.characterName.Trim() : string.Empty;
            if (ch.IsLocal)
            {
                role = "player";
                return string.IsNullOrEmpty(rawName) ? "玩家" : $"玩家「{rawName}」";
            }

            role = "teammate";
            return string.IsNullOrEmpty(rawName) ? "队友" : $"队友「{rawName}」";
        }

        private static bool TryInferNearbyThrownItemCause(
            Character victim,
            out string causeKind,
            out string itemName,
            out Character culprit)
        {
            causeKind = string.Empty;
            itemName = string.Empty;
            culprit = null;

            IReadOnlyList<Item> allItems = Item.ALL_ACTIVE_ITEMS;
            if (allItems == null || allItems.Count == 0)
            {
                allItems = Item.ALL_ITEMS;
            }
            if (allItems == null || allItems.Count == 0) return false;

            Vector3 vPos = victim.Center;
            Item bestItem = null;
            Character bestThrower = null;
            float bestScore = float.MaxValue;

            for (int i = 0; i < allItems.Count; i++)
            {
                Item it = allItems[i];
                if (it == null || !it.gameObject.activeInHierarchy) continue;
                if (it.itemState != ItemState.Ground) continue;

                float dist = Vector3.Distance(vPos, it.transform.position);
                if (dist > 3.25f) continue;

                float thrownAt = CompanionPrankController.GetLastThrownTime(it);
                float sinceThrown = thrownAt > 0f ? Time.time - thrownAt : 999f;
                bool recentlyThrown = sinceThrown >= -0.2f && sinceThrown <= 4.8f;
                float speed = it.rig != null ? it.rig.linearVelocity.magnitude : 0f;
                Character thrower = CompanionPrankController.GetLastThrownCharacter(it);

                if (!recentlyThrown && speed < 3.2f) continue;
                if (thrower == victim && sinceThrown <= 1.2f) continue;

                float score = dist - (recentlyThrown && thrower != null && thrower != victim ? 1.8f : 0f);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestItem = it;
                    bestThrower = thrower != victim ? thrower : null;
                }
            }

            if (bestItem == null) return false;

            itemName = ResolveItemDisplayName(bestItem);
            if (bestThrower != null)
            {
                causeKind = "thrown_item";
                culprit = bestThrower;
                return true;
            }

            causeKind = "item_impact";
            return true;
        }

        public static void HandleCharacterFallPrefix(Character victim, float seconds)
        {
            if (victim == null || victim.data == null) return;
            if (!Plugin.IsRagdollTrackingReady) return;
            if (seconds < 0.40f) return;
            if (victim.data.dead || victim.data.passedOut || victim.data.fullyPassedOut) return;
            // 已经处于布娃娃状态时忽略续时/二次碰撞，避免单次翻滚多次上报
            if (victim.data.fallSeconds > 0.35f) return;

            Character local = StateSampler.TryGetLocalCharacter();
            if (local == null || local.data == null) return;
            if (StateSampler.IsEndScreenOrRunEnded(local, out _)) return;

            if (!victim.IsLocal)
            {
                float distToLocal = Vector3.Distance(local.Center, victim.Center);
                if (distToLocal > MaxTeammateObserveDist) return;
            }

            // 严格过滤主观动作（表情/装死/后空翻）与摔崖/海滩开局/炮台/抓钩/瀑布
            if (IsSelfSuppressed(victim))
            {
                ConsumeCauseHint(victim);
                return;
            }

            float now = Time.unscaledTime;
            CauseHint hint = ConsumeCauseHint(victim);

            string causeKind = hint != null ? hint.CauseKind : string.Empty;
            string itemName = hint != null ? hint.ItemName : string.Empty;
            Character culprit = hint != null ? hint.Culprit : null;
            bool isCompanionHit = hint != null && hint.IsCompanionThrow;

            // 1) 若未命中本地显式提示（如远端客户端触发的 Bonk RPC），优先检查伴侣刚丢出的道具
            if (string.IsNullOrEmpty(causeKind) &&
                Plugin.TryMatchCompanionThrownItem(null, victim, out string compItemName, out _))
            {
                causeKind = "companion_prank_hit";
                itemName = compItemName;
                isCompanionHit = true;
            }

            // 2) 检查刚发生的爆炸 / 龙卷风
            if (string.IsNullOrEmpty(causeKind) &&
                now - _lastExplosionAt <= 0.45f &&
                Vector3.Distance(victim.Center, _lastExplosionPos) <= 10.5f)
            {
                causeKind = _lastExplosionWasCompanion ? "companion_prank_hit" : "explosion";
                itemName = "炸药";
                isCompanionHit = _lastExplosionWasCompanion;
            }

            if (string.IsNullOrEmpty(causeKind) &&
                now - _lastTornadoAt <= 0.45f &&
                Vector3.Distance(victim.Center, _lastTornadoPos) <= 16.5f)
            {
                causeKind = "tornado";
                itemName = "龙卷风";
            }

            // 3) 多人场景：Bonkable.Bonk 在投掷者端执行并通过 Photon 同步 RPCA_Fall，扫查 3.25m 内刚被丢出的道具以还原真凶
            if (string.IsNullOrEmpty(causeKind) &&
                TryInferNearbyThrownItemCause(victim, out string inferredCause, out string inferredItem, out Character inferredCulprit))
            {
                causeKind = inferredCause;
                itemName = inferredItem;
                culprit = inferredCulprit;
            }

            // 4) 若仍无明确外部道具/环境归因：非站地状态极可能是远端队友自己摔落，直接跳过避免误报
            if (string.IsNullOrEmpty(causeKind))
            {
                if (!victim.data.isGrounded || victim.data.sinceGrounded > 0.45f)
                {
                    return;
                }
                causeKind = "external_knockdown";
            }

            // 按角色执行冷却防抖（伴侣自己刚砸中采用短冷却，确保及时获得命中反馈）
            int victimId = victim.GetInstanceID();
            if (EventCooldownUntil.TryGetValue(victimId, out float cdUntil) && now < cdUntil)
            {
                if (!isCompanionHit) return;
            }

            float nextCooldown = isCompanionHit
                ? CompanionHitCooldownSec
                : (victim.IsLocal ? LocalPlayerCooldownSec : TeammateCooldownSec);
            EventCooldownUntil[victimId] = now + nextCooldown;

            string victimText = FormatCharacterRef(victim, out string victimRole, out string victimName);
            string culpritRole = isCompanionHit ? "companion" : "environment";
            string culpritName = isCompanionHit ? PeakCompanion.UI.Loc.Name : string.Empty;
            string culpritText = string.Empty;

            if (!isCompanionHit && culprit != null && culprit != victim)
            {
                culpritText = FormatCharacterRef(culprit, out culpritRole, out culpritName);
            }

            string summary = BuildObjectiveSummary(
                victim.IsLocal,
                victimText,
                causeKind,
                itemName,
                isCompanionHit,
                culpritText);

            string edgeType = victim.IsLocal ? "player_ragdolled" : "teammate_ragdolled";
            string severity = isCompanionHit ? "high" : "normal";

            var data = new Dictionary<string, object>
            {
                ["victimRole"] = victimRole,
                ["victimName"] = victimName,
                ["causeKind"] = causeKind,
                ["itemName"] = itemName ?? string.Empty,
                ["culpritRole"] = culpritRole,
                ["culpritName"] = culpritName ?? string.Empty,
                ["isCompanionHit"] = isCompanionHit,
                ["fallSeconds"] = (float)Math.Round(seconds, 1)
            };

            if (isCompanionHit)
            {
                Plugin.MarkCompanionThrowOutcomeReported(hint != null ? hint.Item : null, victim);
            }

            Plugin.NotifyCharacterRagdolled(edgeType, severity, summary, data);
        }

        private static string BuildObjectiveSummary(
            bool victimIsLocal,
            string victimText,
            string causeKind,
            string itemName,
            bool isCompanionHit,
            string culpritText)
        {
            string compName = PeakCompanion.UI.Loc.Name;
            string safeItem = string.IsNullOrWhiteSpace(itemName) ? "道具" : itemName;

            if (isCompanionHit)
            {
                return causeKind == "banana_slip"
                    ? $"{victimText}踩中了{compName}丢出的「{safeItem}」滑倒，进入布娃娃状态。"
                    : $"{compName}刚才丢出的「{safeItem}」命中了{victimText}，对方进入布娃娃倒地状态。";
            }

            switch (causeKind)
            {
                case "thrown_item":
                    if (!string.IsNullOrEmpty(culpritText))
                    {
                        return $"{culpritText}丢出的「{safeItem}」砸中了{victimText}，{victimText}进入布娃娃倒地状态。";
                    }
                    return $"飞来的「{safeItem}」砸中了{victimText}，{victimText}进入布娃娃倒地状态。";

                case "item_impact":
                    return $"「{safeItem}」撞中了{victimText}，{victimText}进入布娃娃倒地状态。";

                case "banana_slip":
                    if (!string.IsNullOrEmpty(culpritText))
                    {
                        return $"{victimText}踩中了{culpritText}丢下的香蕉皮滑倒，进入布娃娃状态。";
                    }
                    return $"{victimText}踩中香蕉皮滑倒，进入布娃娃状态。";

                case "jellyfish_slip":
                    return $"{victimText}踩到滑溜水母滑倒，进入布娃娃状态。";

                case "character_throw":
                    if (!string.IsNullOrEmpty(culpritText))
                    {
                        return $"{culpritText}把{victimText}抛了出去，{victimText}进入布娃娃倒地状态。";
                    }
                    return $"{victimText}被抛飞出去，进入布娃娃倒地状态。";

                case "explosion":
                    return $"{victimText}被爆炸气浪掀翻，进入布娃娃倒地状态。";

                case "tumbleweed":
                    return $"{victimText}被风滚草撞翻，进入布娃娃倒地状态。";

                case "tornado":
                    return $"{victimText}被龙卷风卷起，进入布娃娃状态。";

                default:
                    return victimIsLocal
                        ? $"{victimText}因外部冲击意外倒地，进入布娃娃状态。"
                        : $"{victimText}因外部冲击倒地，进入布娃娃状态。";
            }
        }
    }

    // ======================== 1) 主观/已有事件覆盖的倒地抑制钩子 ========================

    [HarmonyPatch(typeof(CharacterAnimations), "RPCA_PlayRemove")]
    internal static class CharacterEmoteSuppressPatch
    {
        private static void Prefix(CharacterAnimations __instance, string emoteName)
        {
            if (__instance == null) return;
            try
            {
                Character ch = RagdollAttributionTracker.AnimCharField?.GetValue(__instance) as Character;
                if (ch == null) return;
                float dur = 1.8f;
                if (string.Equals(emoteName, "A_Scout_Emote_PlayDead", StringComparison.Ordinal)) dur = 2.8f;
                else if (string.Equals(emoteName, "A_Scout_Emote_BackFlip", StringComparison.Ordinal)) dur = 4.8f;
                RagdollAttributionTracker.MarkSelfSuppressed(ch, dur);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(CharacterMovement), "CheckFallDamage")]
    internal static class CharacterMovementFallCheckSuppressPatch
    {
        private static void Prefix() => RagdollAttributionTracker.EnterSelfFallCheck();
        private static void Finalizer() => RagdollAttributionTracker.ExitSelfFallCheck();
    }

    [HarmonyPatch(typeof(CharacterClimbing), "CheckFallDamage")]
    internal static class CharacterClimbingFallCheckSuppressPatch
    {
        private static void Prefix() => RagdollAttributionTracker.EnterSelfFallCheck();
        private static void Finalizer() => RagdollAttributionTracker.ExitSelfFallCheck();
    }

    [HarmonyPatch(typeof(Character), "StartPassedOutOnTheBeach")]
    internal static class BeachStartSuppressPatch
    {
        private static void Prefix(Character __instance)
        {
            RagdollAttributionTracker.MarkSelfSuppressed(__instance, 4.0f);
        }
    }

    [HarmonyPatch(typeof(ScoutCannon), "RPCA_LaunchTarget")]
    internal static class ScoutCannonSuppressPatch
    {
        private static void Prefix(int targetID)
        {
            try
            {
                PhotonView pv = PhotonView.Find(targetID);
                Character ch = pv != null ? pv.GetComponent<Character>() : null;
                RagdollAttributionTracker.MarkSelfSuppressed(ch, 2.5f);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(RescueHook), "RPCA_RescueWall")]
    internal static class RescueHookWallSuppressPatch
    {
        private static void Prefix(RescueHook __instance)
        {
            try
            {
                Character ch = __instance != null ? __instance.GetComponentInParent<Character>() : null;
                RagdollAttributionTracker.MarkSelfSuppressed(ch, 2.2f);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(RescueHook), "RPCA_RescueCharacter")]
    internal static class RescueHookCharSuppressPatch
    {
        private static void Prefix(PhotonView characterView)
        {
            try
            {
                Character ch = characterView != null ? characterView.GetComponent<Character>() : null;
                RagdollAttributionTracker.MarkSelfSuppressed(ch, 2.2f);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(WaterfallPusher), "OnTriggerEnter")]
    internal static class WaterfallPusherSuppressPatch
    {
        private static void Prefix(Collider other)
        {
            try
            {
                Character ch = other != null ? other.GetComponentInParent<Character>() : null;
                RagdollAttributionTracker.MarkSelfSuppressed(ch, 1.0f);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(WaterfallTrigger), "OnTriggerStay")]
    internal static class WaterfallTriggerSuppressPatch
    {
        private static void Prefix(Collider other)
        {
            try
            {
                Character ch = other != null ? other.GetComponentInParent<Character>() : null;
                RagdollAttributionTracker.MarkSelfSuppressed(ch, 1.0f);
            }
            catch { }
        }
    }

    // ======================== 2) 外部归因上下文捕获钩子 ========================

    [HarmonyPatch(typeof(Bonkable), "Bonk")]
    internal static class BonkableAttributionPatch
    {
        private static void Prefix(Bonkable __instance, Collision coll)
        {
            if (__instance == null || coll == null || coll.gameObject == null) return;
            try
            {
                Character victim = coll.gameObject.GetComponentInParent<Character>();
                if (victim == null) return;

                Item item = RagdollAttributionTracker.BonkableItemField?.GetValue(__instance) as Item;
                if (Plugin.TryMatchCompanionThrownItem(item, victim, out string compName, out _))
                {
                    RagdollAttributionTracker.RecordCauseHint(victim, "companion_prank_hit", compName, null, isCompanionThrow: true, item: item);
                    return;
                }

                string itemName = RagdollAttributionTracker.ResolveItemDisplayName(item);
                Character thrower = CompanionPrankController.GetLastThrownCharacter(item);
                float thrownAt = CompanionPrankController.GetLastThrownTime(item);
                bool recent = thrownAt > 0f && (Time.time - thrownAt) <= 6.5f;
                if (thrower != null && thrower != victim && recent)
                {
                    RagdollAttributionTracker.RecordCauseHint(victim, "thrown_item", itemName, thrower, isCompanionThrow: false);
                }
                else
                {
                    RagdollAttributionTracker.RecordCauseHint(victim, "item_impact", itemName, null, isCompanionThrow: false);
                }
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(BananaPeel), "RPCA_TriggerBanana")]
    internal static class BananaPeelAttributionPatch
    {
        private static void Prefix(BananaPeel __instance, int viewID)
        {
            if (__instance == null) return;
            try
            {
                PhotonView pv = PhotonView.Find(viewID);
                Character victim = pv != null ? pv.GetComponent<Character>() : null;
                if (victim == null) return;

                Item item = RagdollAttributionTracker.BananaItemField?.GetValue(__instance) as Item;
                if (Plugin.TryMatchCompanionThrownItem(item, victim, out string compName, out _))
                {
                    RagdollAttributionTracker.RecordCauseHint(victim, "banana_slip", string.IsNullOrEmpty(compName) ? "香蕉皮" : compName, null, isCompanionThrow: true, item: item);
                    return;
                }

                Character thrower = CompanionPrankController.GetLastThrownCharacter(item);
                float thrownAt = CompanionPrankController.GetLastThrownTime(item);
                bool recent = thrownAt > 0f && (Time.time - thrownAt) <= 25.0f;
                RagdollAttributionTracker.RecordCauseHint(
                    victim,
                    "banana_slip",
                    "香蕉皮",
                    thrower != null && thrower != victim && recent ? thrower : null,
                    isCompanionThrow: false);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(SlipperyJellyfish), "Trigger")]
    internal static class SlipperyJellyfishAttributionPatch
    {
        private static void Prefix(int targetID)
        {
            try
            {
                PhotonView pv = PhotonView.Find(targetID);
                Character victim = pv != null ? pv.GetComponent<Character>() : null;
                if (victim != null)
                {
                    RagdollAttributionTracker.RecordCauseHint(victim, "jellyfish_slip", "滑溜水母", null, isCompanionThrow: false);
                }
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(CharacterGrabbing), "Throw")]
    internal static class CharacterGrabbingThrowAttributionPatch
    {
        private static void Prefix(CharacterGrabbing __instance)
        {
            if (__instance == null) return;
            try
            {
                Character grabber = RagdollAttributionTracker.GrabbingCharField?.GetValue(__instance) as Character;
                Character victim = grabber?.data != null
                    ? RagdollAttributionTracker.DataGrabbedPlayerField?.GetValue(grabber.data) as Character
                    : null;
                if (victim != null && grabber != null && grabber != victim)
                {
                    RagdollAttributionTracker.RecordCauseHint(victim, "character_throw", string.Empty, grabber, isCompanionThrow: false);
                }
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(TumbleWeed), "OnCollisionEnter")]
    internal static class TumbleWeedAttributionPatch
    {
        private static void Prefix(Collision collision)
        {
            if (collision == null || collision.gameObject == null) return;
            try
            {
                Character victim = collision.gameObject.GetComponentInParent<Character>();
                if (victim != null)
                {
                    RagdollAttributionTracker.RecordCauseHint(victim, "tumbleweed", "风滚草", null, isCompanionThrow: false);
                }
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(Tornado), "CapturedCharacter")]
    internal static class TornadoAttributionPatch
    {
        private static void Prefix(Tornado __instance)
        {
            if (__instance == null) return;
            try
            {
                RagdollAttributionTracker.RecordTornadoCapture(__instance.transform.position);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(AOE), "Explode")]
    internal static class AoeExplodeAttributionPatch
    {
        private static void Prefix(AOE __instance)
        {
            if (__instance == null) return;
            try
            {
                Item item = __instance.GetComponentInParent<Item>();
                bool isComp = item != null && Plugin.TryMatchCompanionThrownItem(item, null, out _, out _);
                RagdollAttributionTracker.RecordExplosion(__instance.transform.position, isComp);
            }
            catch { }
        }
    }

    // ======================== 3) 统一布娃娃接收钩子 ========================

    [HarmonyPatch(typeof(Character), "RPCA_Fall")]
    internal static class CharacterRagdollFallPatch
    {
        private static void Prefix(Character __instance, float seconds)
        {
            try
            {
                RagdollAttributionTracker.HandleCharacterFallPrefix(__instance, seconds);
            }
            catch { }
        }
    }
}
