using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using PeakCompanion.Network;
using PeakCompanion.UI;
using Photon.Pun;
using UnityEngine;

namespace PeakCompanion.Core
{
    public struct BodyAttachmentSummary
    {
        public int ThornCount;
        public int ArrowCount;
        public int TickCount;
        public int StickyItemCount;
        public bool IsWebbed;
        public bool IsStuckToCactus;
        public bool IsFlyTrapped;
        public List<string> StickyItemNames;

        public int TotalCount =>
            ThornCount + ArrowCount + TickCount + StickyItemCount +
            (IsWebbed ? 1 : 0) + (IsStuckToCactus ? 1 : 0) + (IsFlyTrapped ? 1 : 0);

        public List<string> ToCompactLabels()
        {
            var labels = new List<string>(6);
            if (ThornCount > 0) labels.Add(Loc.F("荆棘刺×{0}", "Thorn x{0}", ThornCount));
            if (ArrowCount > 0) labels.Add(Loc.F("箭×{0}", "Arrow x{0}", ArrowCount));
            if (TickCount > 0) labels.Add(Loc.F("蜱虫×{0}", "Tick x{0}", TickCount));
            if (StickyItemCount > 0)
            {
                if (StickyItemNames != null && StickyItemNames.Count > 0)
                {
                    var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < StickyItemNames.Count; i++)
                    {
                        string n = StickyItemNames[i];
                        if (string.IsNullOrWhiteSpace(n)) n = Loc.T("仙人球", "Cactus Ball");
                        counts[n] = counts.TryGetValue(n, out int c) ? c + 1 : 1;
                    }
                    foreach (var kv in counts)
                    {
                        labels.Add(kv.Value > 1 ? $"{kv.Key}×{kv.Value}" : kv.Key);
                    }
                }
                else
                {
                    labels.Add(Loc.F("仙人球×{0}", "Cactus x{0}", StickyItemCount));
                }
            }
            if (IsStuckToCactus) labels.Add(Loc.T("仙人掌粘滞", "Sticky Cactus"));
            if (IsWebbed) labels.Add(Loc.T("蛛网", "Web"));
            if (IsFlyTrapped) labels.Add(Loc.T("捕蝇草束缚", "Fly Trap"));
            return labels;
        }
    }

    /// <summary>
    /// 检测并代为移除角色身上全部《PEAK》原生附着物与束缚（全部走原版联网 RPC，单人/多人均可帮自己或队友解脱）：
    /// - 荆棘刺（ThornOnMe）与箭（Peak.ArrowOnMe）
    /// - 蜱虫（Bugfix / Bugfix.AllAttachedBugs）
    /// - 仙人球与黏附道具（CactusBall / StickyItemComponent.ALL_STUCK_ITEMS）
    /// - 野生仙人掌粘滞（Character.IsStuck / RPCA_Unstick）
    /// - 缠身蛛网（STATUSTYPE.Web -> SetStatus(Web, 0, true) 原生触发 ReleaseFromWebs）
    /// - 捕蝇草束缚（STATUSTYPE.FlyTrap -> SetStatus(FlyTrap, 0, true) 原生触发 ReleaseFromFlyTrap）
    /// </summary>
    public static class BodyAttachmentHelper
    {
        private static readonly MethodInfo StickyUnstickMethod =
            typeof(StickyItemComponent).GetMethod("Unstick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        public static bool IsStickyStuck(StickyItemComponent sticky)
        {
            return sticky != null && sticky.stuckToCharacter != null;
        }

        public static void InvokeUnstick(StickyItemComponent sticky)
        {
            if (sticky == null) return;
            try
            {
                StickyUnstickMethod?.Invoke(sticky, null);
            }
            catch { }
        }

        /// <summary>
        /// 在目标角色所属的本机端走原版 CharacterAfflictions.SetStatus(Web/FlyTrap, 0f, pushStatus: true) 权威解除束缚：
        /// 原版 SetStatus 内部已自动触发 ReleaseFromWebs() / ReleaseFromFlyTrap() 与 PushStatuses()，零冗余反射、无双倍 DOTween 动画。
        /// </summary>
        public static bool ClearLocalWebAuthoritative(Character local, ManualLogSource log = null)
        {
            if (local == null || local.refs == null || local.refs.afflictions == null) return false;
            try
            {
                CharacterAfflictions aff = local.refs.afflictions;
                bool clearedAny = false;

                float webVal = 0f;
                try { webVal = aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Web); } catch { }
                if (aff.isWebbed || webVal > 0.001f)
                {
                    aff.SetStatus(CharacterAfflictions.STATUSTYPE.Web, 0f, pushStatus: true);
                    clearedAny = true;
                    log?.LogInfo($"[BodyAttachment] 已按原版 SetStatus(Web, 0) 权威清除本机蛛网 (prevWeb={webVal:F2})。");
                }

                float flyTrapVal = 0f;
                try { flyTrapVal = aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.FlyTrap); } catch { }
                if (flyTrapVal > 0.001f)
                {
                    aff.SetStatus(CharacterAfflictions.STATUSTYPE.FlyTrap, 0f, pushStatus: true);
                    clearedAny = true;
                    log?.LogInfo($"[BodyAttachment] 已按原版 SetStatus(FlyTrap, 0) 权威解除捕蝇草束缚 (prev={flyTrapVal:F2})。");
                }

                return clearedAny;
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[BodyAttachment] 权威清除蛛网/捕蝇草异常: {ex.Message}");
                return false;
            }
        }

        private static PhotonView GetBugfixPhotonView(Bugfix bug)
        {
            return bug != null ? bug.GetComponent<PhotonView>() : null;
        }

        public static BodyAttachmentSummary Inspect(Character target)
        {
            var summary = new BodyAttachmentSummary
            {
                StickyItemNames = new List<string>()
            };
            if (target == null || target.data == null || target.data.dead) return summary;

            // 1) 荆棘刺与箭（ThornOnMe / Peak.ArrowOnMe）
            try
            {
                CharacterAfflictions aff = target.refs != null ? target.refs.afflictions : null;
                if (aff != null)
                {
                    if (aff.physicalThorns != null)
                    {
                        for (int i = 0; i < aff.physicalThorns.Count; i++)
                        {
                            ThornOnMe t = aff.physicalThorns[i];
                            if (t == null || !t.stuckIn) continue;
                            if (t.isArrow) summary.ArrowCount++;
                            else summary.ThornCount++;
                        }
                    }

                    if (aff.isWebbed || aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Web) > 0.001f)
                    {
                        summary.IsWebbed = true;
                    }
                    if (aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.FlyTrap) > 0.001f)
                    {
                        summary.IsFlyTrapped = true;
                    }
                }
            }
            catch { }

            // 1b) 野生仙人掌体表粘滞（Character.IsStuck）
            try
            {
                if (target.IsStuck())
                {
                    summary.IsStuckToCactus = true;
                }
            }
            catch { }

            // 2) 蜱虫（Bugfix.AllAttachedBugs）
            try
            {
                if (Bugfix.AllAttachedBugs != null)
                {
                    foreach (var kv in Bugfix.AllAttachedBugs)
                    {
                        if (kv.Key != null && kv.Value == target)
                        {
                            summary.TickCount++;
                        }
                    }
                }
            }
            catch { }

            // 3) 仙人球与黏附道具（StickyItemComponent.ALL_STUCK_ITEMS）
            try
            {
                if (StickyItemComponent.ALL_STUCK_ITEMS != null)
                {
                    for (int i = 0; i < StickyItemComponent.ALL_STUCK_ITEMS.Count; i++)
                    {
                        StickyItemComponent s = StickyItemComponent.ALL_STUCK_ITEMS[i];
                        if (s == null || !IsStickyStuck(s) || s.stuckToCharacter != target) continue;
                        summary.StickyItemCount++;
                        string itemName = ResolveStickyDisplayName(s);
                        summary.StickyItemNames.Add(itemName);
                    }
                }
            }
            catch { }

            return summary;
        }

        public static bool TryRemoveAll(
            Character local,
            string targetSpecifier,
            CompanionController companion,
            CompanionBalanceRules rules,
            ManualLogSource log,
            out Vector3? actionMoveSpot,
            out string message)
        {
            actionMoveSpot = null;
            message = string.Empty;

            if (local == null || local.data == null)
            {
                message = Loc.T("当前不在爬山局内，无法执行拔除附着物操作。", "Not in-game; cannot remove attachments.");
                return false;
            }

            Character target = ItemInspector.ResolveTargetCharacter(targetSpecifier, out string role);
            if (target == null)
            {
                target = local;
                role = "player";
            }

            if (target.data == null || target.data.dead)
            {
                message = Loc.T("目标角色已阵亡，无法执行拔除操作。", "Target character is dead.");
                return false;
            }

            // 多人平衡距离约束（不能隔着半张地图瞬移拔刺）
            float maxDist = rules.Profile == CompanionBalanceProfile.SoloPartner ? 22f : 14f;
            float dist = Vector3.Distance(local.Center, target.Center);
            if (!target.IsLocal && dist > maxDist)
            {
                message = Loc.F(
                    "队友「{0}」距离太远（{1:0.#}m，需在 {2:0}m 内），{3}飞不过去帮他拔除附着物。",
                    "Teammate '{0}' is too far ({1:0.#}m, max {2:0}m) for {3} to reach.",
                    target.characterName, dist, maxDist, Loc.Name);
                return false;
            }

            BodyAttachmentSummary before = Inspect(target);
            string who = role == "player"
                ? Loc.T("你", "you")
                : Loc.F("队友「{0}」", "teammate '{0}'", target.characterName);

            if (before.TotalCount <= 0)
            {
                message = Loc.F(
                    "{0}身上目前没有刺、箭、蜱虫、仙人球或蛛网等附着物。",
                    "No thorns, arrows, ticks, cactus balls, or webs are attached to {0}.",
                    who);
                return false;
            }

            int removedThorns = 0;
            int removedArrows = 0;
            int removedTicks = 0;
            int removedSticky = 0;
            bool removedWeb = false;
            bool removedCactusStick = false;
            bool removedFlyTrap = false;
            var removedStickyNames = new List<string>();

            // 1) 拔除全部荆棘刺与箭（走原版 CharacterAfflictions.RemoveThorn，自动转发 Photon Owner RPC）
            try
            {
                CharacterAfflictions aff = target.refs != null ? target.refs.afflictions : null;
                if (aff != null && aff.physicalThorns != null)
                {
                    var stuckList = new List<ThornOnMe>();
                    for (int i = 0; i < aff.physicalThorns.Count; i++)
                    {
                        ThornOnMe t = aff.physicalThorns[i];
                        if (t != null && t.stuckIn) stuckList.Add(t);
                    }

                    for (int i = 0; i < stuckList.Count; i++)
                    {
                        ThornOnMe t = stuckList[i];
                        bool wasArrow = t.isArrow;
                        aff.RemoveThorn(t, true);
                        if (wasArrow) removedArrows++;
                        else removedThorns++;
                    }
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[BodyAttachment] 拔除荆棘刺/箭异常: {ex.Message}");
            }

            // 2) 拔除全部蜱虫（走原版 Bugfix RPCA_Remove 联网销毁）
            try
            {
                if (Bugfix.AllAttachedBugs != null)
                {
                    var bugs = new List<Bugfix>();
                    foreach (var kv in Bugfix.AllAttachedBugs)
                    {
                        if (kv.Key != null && kv.Value == target)
                        {
                            bugs.Add(kv.Key);
                        }
                    }

                    for (int i = 0; i < bugs.Count; i++)
                    {
                        Bugfix bug = bugs[i];
                        if (bug == null) continue;
                        try
                        {
                            PhotonView bugPv = GetBugfixPhotonView(bug);
                            if (bugPv != null)
                            {
                                bugPv.RPC("RPCA_Remove", RpcTarget.All);
                            }
                            else
                            {
                                UnityEngine.Object.Destroy(bug.gameObject);
                            }
                            removedTicks++;
                        }
                        catch (Exception bex)
                        {
                            log?.LogWarning($"[BodyAttachment] 拔除蜱虫异常: {bex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[BodyAttachment] 扫描蜱虫异常: {ex.Message}");
            }

            // 3) 拔除全部仙人球/黏附物（StickyItemComponent）并轻轻抛离身体防立刻重新粘回
            try
            {
                if (StickyItemComponent.ALL_STUCK_ITEMS != null)
                {
                    var stickies = new List<StickyItemComponent>();
                    for (int i = 0; i < StickyItemComponent.ALL_STUCK_ITEMS.Count; i++)
                    {
                        StickyItemComponent s = StickyItemComponent.ALL_STUCK_ITEMS[i];
                        if (s == null || !IsStickyStuck(s) || s.stuckToCharacter != target) continue;
                        stickies.Add(s);
                    }

                    for (int i = 0; i < stickies.Count; i++)
                    {
                        StickyItemComponent sticky = stickies[i];
                        if (sticky == null) continue;
                        string dispName = ResolveStickyDisplayName(sticky);
                        if (DetachStickyItemSafely(sticky, target, log))
                        {
                            removedSticky++;
                            removedStickyNames.Add(dispName);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[BodyAttachment] 拔除仙人球/黏附物异常: {ex.Message}");
            }

            // 4) 清理缠身蛛网与捕蝇草束缚（本机直接走原版 SetStatus(..., 0f, true)；远端队友转发对方客户端权威执行）
            try
            {
                CharacterAfflictions aff = target.refs != null ? target.refs.afflictions : null;
                bool hasWeb = aff != null && (aff.isWebbed || aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.Web) > 0.001f);
                bool hasFlyTrap = aff != null && aff.GetCurrentStatus(CharacterAfflictions.STATUSTYPE.FlyTrap) > 0.001f;
                if (hasWeb || hasFlyTrap)
                {
                    if (target.IsLocal || (target.photonView != null && target.photonView.IsMine))
                    {
                        if (hasWeb)
                        {
                            aff.SetStatus(CharacterAfflictions.STATUSTYPE.Web, 0f, pushStatus: true);
                            removedWeb = true;
                        }
                        if (hasFlyTrap)
                        {
                            aff.SetStatus(CharacterAfflictions.STATUSTYPE.FlyTrap, 0f, pushStatus: true);
                            removedFlyTrap = true;
                        }
                    }
                    else if (target.photonView != null && PhotonSync.Instance != null)
                    {
                        bool sent = PhotonSync.Instance.RequestClearTeammateWeb(target.photonView.OwnerActorNr);
                        if (sent)
                        {
                            removedWeb = hasWeb;
                            removedFlyTrap = hasFlyTrap;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[BodyAttachment] 清理蛛网/捕蝇草异常: {ex.Message}");
            }

            // 5) 解除野生仙人掌粘滞（100% 走原版 Character.RPCA_Unstick 全房同步）
            try
            {
                if (target.IsStuck())
                {
                    PhotonView targetPv = target.refs != null && target.refs.view != null ? target.refs.view : target.photonView;
                    if (targetPv != null)
                    {
                        targetPv.RPC("RPCA_Unstick", RpcTarget.All);
                        removedCactusStick = true;
                    }
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[BodyAttachment] 解除仙人掌粘滞异常: {ex.Message}");
            }

            int totalRemoved =
                removedThorns + removedArrows + removedTicks + removedSticky +
                (removedWeb ? 1 : 0) + (removedCactusStick ? 1 : 0) + (removedFlyTrap ? 1 : 0);
            if (totalRemoved <= 0)
            {
                message = Loc.F("尝试为{0}拔除附着物未能生效，请重试。", "Failed to remove attachments from {0}.", who);
                return false;
            }

            // 视觉与动作演出：飞往目标身边（若是队友）+ 开心点头动作 + 原版轻快提示音
            if (!target.IsLocal)
            {
                actionMoveSpot = target.Head + Vector3.up * 0.45f;
            }
            companion?.SetExpressionTimed("happy", 3.5f, playVfx: true, forceVfx: true);
            companion?.TriggerEmote("hop", 0.7f, 0.75f);
            companion?.SfxSynth?.PlayBubblePop();

            var doneSummary = new BodyAttachmentSummary
            {
                ThornCount = removedThorns,
                ArrowCount = removedArrows,
                TickCount = removedTicks,
                StickyItemCount = removedSticky,
                IsWebbed = removedWeb,
                IsStuckToCactus = removedCactusStick,
                IsFlyTrapped = removedFlyTrap,
                StickyItemNames = removedStickyNames
            };
            string detail = string.Join(Loc.IsChinese ? "、" : ", ", doneSummary.ToCompactLabels());

            message = Loc.F(
                "{0}已帮{1}拔除身上的附着物：{2}！",
                "{0} plucked attached hazards from {1}: {2}!",
                Loc.Name, who, detail);

            log?.LogInfo($"[BodyAttachment] 已拔除 {target.characterName} 身上附着物：{detail}");
            return true;
        }

        private static bool DetachStickyItemSafely(StickyItemComponent sticky, Character target, ManualLogSource log)
        {
            if (sticky == null) return false;
            try
            {
                Item item = sticky.item;
                Vector3 itemPos = item != null ? item.transform.position : sticky.transform.position;
                Vector3 outDir = itemPos - target.Center;
                outDir.y = 0f;
                if (outDir.sqrMagnitude < 0.002f)
                {
                    outDir = target.data != null && target.data.lookDirection_Flat.sqrMagnitude > 0.001f
                        ? Vector3.Cross(Vector3.up, target.data.lookDirection_Flat.normalized)
                        : Vector3.right;
                }
                else
                {
                    outDir.Normalize();
                }

                Vector3 popPos = target.Center + outDir * 1.15f + Vector3.up * 0.35f;
                Quaternion rot = item != null ? item.transform.rotation : Quaternion.identity;
                Vector3 tossVel = outDir * 3.8f + Vector3.up * 2.2f;
                Vector3 tossTorque = new Vector3(2.2f, 1.8f, -2.0f);

                int viewId = (item != null && item.photonView != null) ? item.photonView.ViewID : -1;
                string cleanPrefab = item != null ? item.name.Replace("(Clone)", "").Trim() : string.Empty;
                ItemInstanceData savedData = item != null && item.data != null ? item.data.Copy() : null;

                // 本地立刻解除附着与负重/荆棘状态
                InvokeUnstick(sticky);

                if (item != null && item.photonView != null && PhotonNetwork.InRoom && !PhotonNetwork.OfflineMode)
                {
                    bool hasItemResource = !string.IsNullOrEmpty(cleanPrefab) && Resources.Load("0_Items/" + cleanPrefab) != null;

                    // 1) 联机非房主 + 已装 Mod 房主：由房主权威销毁原黏附物并生成房间级干净仙人球（未装 Mod 队友同样可见且零刷物！）
                    if (!PhotonNetwork.IsMasterClient &&
                        hasItemResource &&
                        PhotonSync.Instance != null &&
                        PhotonSync.Instance.IsMasterClientModded(PhotonSync.CapItemRelay))
                    {
                        if (PhotonSync.Instance.RequestMasterSpawnItem(
                            MasterItemRelay.SpawnModeUnstickRebuildCactus,
                            item.itemID,
                            cleanPrefab,
                            savedData,
                            popPos,
                            rot,
                            tossVel,
                            tossTorque,
                            intParam1: viewId))
                        {
                            return true;
                        }
                    }

                    // 2) 房主或持有该物体所有权（含野房）：销毁原物并重建干净实体（房主建 RoomObject；野房非房主建后立即交权给房主防刷物）
                    if (item.photonView.IsMine && hasItemResource)
                    {
                        try
                        {
                            PhotonNetwork.Destroy(item.gameObject);
                            Item fi = MasterItemRelay.SpawnRoomWorldItem(cleanPrefab, savedData, popPos, rot, out _);
                            if (fi != null)
                            {
                                if (fi.rig != null)
                                {
                                    fi.rig.isKinematic = false;
                                    fi.rig.linearVelocity = tossVel;
                                    fi.rig.angularVelocity = tossTorque;
                                }
                                MasterItemRelay.ForceSyncItemPhysics(fi, 12);
                                if (!PhotonNetwork.IsMasterClient)
                                {
                                    PhotonSync.Instance?.ScheduleHandoverItemToMaster(fi, 0.12f);
                                }
                            }
                            return true;
                        }
                        catch (Exception rex)
                        {
                            log?.LogDebug($"[BodyAttachment] 仙人球联网重建回退至 RPC 脱离: {rex.Message}");
                        }
                    }

                    // 3) 兜底（野房且所有权不在本机）：通知已装 Mod 客户端立即调用 Unstick，并用原版 RPC 解除刚体锁定并抛离
                    if (viewId > 0)
                    {
                        PhotonSync.Instance?.BroadcastUnstickItem(viewId);
                    }
                    try
                    {
                        // 原版 Item.ApplyForceRPC 按 ForceMode.Acceleration 结算单物理帧，需除以 fixedDeltaTime 换算等价初速
                        float accelScale = 1f / Mathf.Max(Time.fixedDeltaTime, 0.01f);
                        item.photonView.RPC("SetKinematicAndResetSyncData", RpcTarget.All, false, popPos, rot);
                        item.photonView.RPC("ApplyForceRPC", RpcTarget.All, tossVel * accelScale, tossTorque);
                    }
                    catch { }
                }
                else if (item != null && item.rig != null)
                {
                    item.rig.isKinematic = false;
                    item.rig.position = popPos;
                    item.rig.linearVelocity = tossVel;
                    item.rig.angularVelocity = tossTorque;
                }

                return true;
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[BodyAttachment] 脱离黏附物失败: {ex.Message}");
                return false;
            }
        }

        private static string ResolveStickyDisplayName(StickyItemComponent sticky)
        {
            if (sticky == null) return Loc.T("仙人球", "Cactus Ball");
            try
            {
                if (sticky.item != null)
                {
                    string n = CompanionInventory.GetSafeItemNameStatic(sticky.item, sticky.item.data);
                    if (!string.IsNullOrWhiteSpace(n)) return n;
                }
            }
            catch { }
            return sticky is CactusBall ? Loc.T("仙人球", "Cactus Ball") : Loc.T("黏附物", "Sticky Hazard");
        }
    }
}
