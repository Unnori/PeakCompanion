using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using PeakCompanion.Core;
using PeakCompanion.UI;
using Photon.Pun;
using UnityEngine;
using Zorro.Core;
using Zorro.Core.Serizalization;

namespace PeakCompanion.Network
{
    /// <summary>
    /// 房主权威物品与整活物理执行器（解决 PEAK 非房主无法调用 Player.AddItem / InstantiateItemRoom /
    /// PhotonNetwork.Destroy 导致的刷物品、魔豆不发芽、掉线设施消失与整活所有权劫持问题）。
    /// 所有写操作严格仅在 PhotonNetwork.IsMasterClient 端执行。
    /// </summary>
    internal sealed class MasterItemRelay
    {
        public const byte SpawnModeWorldItem = 0;
        public const byte SpawnModeMagicBean = 1;
        public const byte SpawnModeFlare = 2;
        public const byte SpawnModeHazardThrow = 3;
        public const byte SpawnModePiton = 4;
        public const byte SpawnModeRopeShooter = 5;
        public const byte SpawnModeRopeSpool = 6;
        public const byte SpawnModeVineBridge = 7;
        public const byte SpawnModeConstructableWithPV = 8;
        public const byte SpawnModeUnstickRebuildCactus = 9;

        public const byte PrankPhaseGrab = 0;
        public const byte PrankPhaseMove = 1;
        public const byte PrankPhaseReleaseThrow = 2;
        public const byte PrankPhaseDropCancel = 3;

        private static readonly MethodInfo IncrementPermanentItemsPlacedMethod =
            typeof(GameUtils).GetMethod("IncrementPermanentItemsPlaced", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private sealed class ActivePrankGrab
        {
            public int OwnerActorNr;
            public int ItemViewId;
            public float LastUpdatedAt;
        }

        private readonly MonoBehaviour _coroutineHost;
        private readonly PhotonSync _sync;
        private readonly ManualLogSource _log;
        private readonly Dictionary<int, ActivePrankGrab> _activePrankGrabs = new Dictionary<int, ActivePrankGrab>();
        private readonly Dictionary<long, float> _processedBagGiveReqs = new Dictionary<long, float>();

        public MasterItemRelay(MonoBehaviour coroutineHost, PhotonSync sync, ManualLogSource log)
        {
            _coroutineHost = coroutineHost;
            _sync = sync;
            _log = log;
        }

        public void TickMaintenance()
        {
            if (_activePrankGrabs.Count == 0) return;
            if (!PhotonNetwork.IsMasterClient)
            {
                _activePrankGrabs.Clear();
                return;
            }

            float now = Time.unscaledTime;
            List<int> expired = null;
            foreach (var kv in _activePrankGrabs)
            {
                if (now - kv.Value.LastUpdatedAt > 5.5f)
                {
                    if (expired == null) expired = new List<int>();
                    expired.Add(kv.Key);
                }
            }

            if (expired != null)
            {
                for (int i = 0; i < expired.Count; i++)
                {
                    ReleasePrankGrabInternal(expired[i]);
                }
            }
        }

        public void ReleasePrankGrabsByActor(int actorNumber)
        {
            if (_activePrankGrabs.Count == 0) return;
            List<int> toRelease = null;
            foreach (var kv in _activePrankGrabs)
            {
                if (kv.Value.OwnerActorNr == actorNumber)
                {
                    if (toRelease == null) toRelease = new List<int>();
                    toRelease.Add(kv.Key);
                }
            }
            if (toRelease != null)
            {
                for (int i = 0; i < toRelease.Count; i++)
                {
                    ReleasePrankGrabInternal(toRelease[i]);
                }
            }
        }

        public void ClearAll()
        {
            _activePrankGrabs.Clear();
            _processedBagGiveReqs.Clear();
        }

        private void ReleasePrankGrabInternal(int itemViewId)
        {
            _activePrankGrabs.Remove(itemViewId);
            if (!PhotonNetwork.IsMasterClient) return;
            try
            {
                PhotonView pv = PhotonNetwork.GetPhotonView(itemViewId);
                Item item = pv != null ? pv.GetComponent<Item>() : null;
                if (item != null && item.itemState == ItemState.Ground && item.photonView != null)
                {
                    item.photonView.RPC("SetKinematicRPC", RpcTarget.All, false, item.transform.position, item.transform.rotation);
                    if (item.rig != null)
                    {
                        item.rig.isKinematic = false;
                        item.rig.linearVelocity = Vector3.zero;
                    }
                    ForceSyncItemPhysics(item, 8);
                }
            }
            catch { }
        }

        /// <summary>
        /// 房主原子执行非房主的「取出」或「互换（先清旧手槽再加新物）」：
        /// 消除 Player.AddItem 仅房主有效的限制，并消除 EmptySlot(RPCRemoveItemFromSlot) 与 SyncInventoryRPC 的异步竞态。
        /// </summary>
        public void HandleBagGiveOrSwap(
            int senderActorNr,
            int reqId,
            ushort giveItemId,
            byte[] giveDataBytes,
            Vector3 dropFallbackPos,
            bool clearHotbarFirst,
            byte clearSlotIdx)
        {
            if (!PhotonNetwork.IsMasterClient) return;

            // 幂等去重：防止极端重传/抖动导致同一 (actorNr, reqId) 被执行两次刷出双份物品
            long reqKey = ((long)senderActorNr << 32) | (uint)reqId;
            float now = Time.unscaledTime;
            if (_processedBagGiveReqs.TryGetValue(reqKey, out float prevAt) && now - prevAt < 20f)
            {
                _log?.LogDebug($"[MasterRelay] 忽略重复背包代理请求 actor={senderActorNr}, reqId={reqId}");
                return;
            }
            _processedBagGiveReqs[reqKey] = now;
            if (_processedBagGiveReqs.Count > 64)
            {
                List<long> oldKeys = null;
                foreach (var kv in _processedBagGiveReqs)
                {
                    if (now - kv.Value > 20f)
                    {
                        if (oldKeys == null) oldKeys = new List<long>();
                        oldKeys.Add(kv.Key);
                    }
                }
                if (oldKeys != null)
                {
                    for (int i = 0; i < oldKeys.Count; i++) _processedBagGiveReqs.Remove(oldKeys[i]);
                }
            }

            bool ok = false;
            bool addedToSlot = false;
            try
            {
                Character requester = PhotonSync.FindCharacterByActorNumber(senderActorNr);
                if (requester == null || requester.player == null)
                {
                    _log?.LogWarning($"[MasterRelay] 未找到请求者角色 actor={senderActorNr}，无法执行原子取出/互换。");
                    _sync?.SendMasterBagGiveAck(senderActorNr, reqId, ok: false, addedToSlot: false);
                    return;
                }

                // 1) 若为互换：在房主权威端先清空旧槽位，保证紧随其后的 AddItem 立即复用空槽且单包原子同步给全房
                if (clearHotbarFirst)
                {
                    try
                    {
                        ItemSlot oldSlot = requester.player.GetItemSlot(clearSlotIdx);
                        oldSlot?.EmptyOut();
                    }
                    catch { }
                }

                ItemInstanceData giveData = CompanionBagPersistence.DeserializeItemDataBytes(giveDataBytes, _log, registerInstance: true);
                if (giveData == null)
                {
                    giveData = new ItemInstanceData(Guid.NewGuid());
                    try { ItemInstanceDataHandler.AddInstanceData(giveData); } catch { }
                }

                // 2) 优先通过原版房主权威 Player.AddItem 直接放入请求者物品栏并自动举起
                if (ItemDatabase.TryGetItem(giveItemId, out Item prefab) && prefab != null)
                {
                    addedToSlot = requester.player.AddItem(giveItemId, giveData, out ItemSlot assignedSlot);
                    if (addedToSlot && assignedSlot != null)
                    {
                        if (requester.refs != null && requester.refs.view != null && requester.player.photonView != null && requester.player.photonView.Owner != null)
                        {
                            requester.refs.view.RPC("OnPickupAccepted", requester.player.photonView.Owner, assignedSlot.itemSlotID);
                        }
                        ok = true;
                        _log?.LogInfo($"[MasterRelay] 已为队友 actor={senderActorNr} 直接归还物品 #{giveItemId} 到槽位 {assignedSlot.itemSlotID} (swap={clearHotbarFirst})。");
                    }
                    else
                    {
                        // 物品栏确实已满：先补广播被清空的旧槽位（若有），再在地面生成真正房主权威 Room 物品（绝不刷物！）
                        if (clearHotbarFirst)
                        {
                            PushPlayerInventorySyncOnMaster(requester.player);
                        }

                        Item spawned = SpawnRoomWorldItem(prefab.name, giveData, dropFallbackPos, Quaternion.identity, out string spawnErr);
                        ok = spawned != null;
                        if (ok)
                        {
                            _log?.LogInfo($"[MasterRelay] 队友 actor={senderActorNr} 物品栏已满，已由房主在地面生成房间物品 {prefab.name} @ {dropFallbackPos}。");
                        }
                        else
                        {
                            _log?.LogWarning($"[MasterRelay] 为队友 actor={senderActorNr} 地面生成回退物品失败: {spawnErr}");
                        }
                    }
                }
                else if (clearHotbarFirst)
                {
                    PushPlayerInventorySyncOnMaster(requester.player);
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[MasterRelay] 处理原子取出/互换异常 (actor={senderActorNr}): {ex.Message}");
                ok = false;
            }

            _sync?.SendMasterBagGiveAck(senderActorNr, reqId, ok, addedToSlot);
        }

        private static void PushPlayerInventorySyncOnMaster(Player player)
        {
            if (player == null || player.photonView == null || !PhotonNetwork.IsMasterClient) return;
            try
            {
                byte[] bytes = IBinarySerializable.ToManagedArray(new InventorySyncData(player.itemSlots, player.backpackSlot, player.tempFullSlot));
                player.photonView.RPC("SyncInventoryRPC", RpcTarget.Others, bytes, false);
            }
            catch { }
        }

        /// <summary>
        /// 房主权威生成各类房间级物品、投掷物、魔豆、信号弹、炸药、岩钉、绳索、藤蔓与可建造装置。
        /// </summary>
        public void HandleMasterSpawnItem(
            int senderActorNr,
            byte mode,
            int itemId,
            string prefabName,
            byte[] dataBytes,
            Vector3 pos,
            Quaternion rot,
            Vector3 vec1,
            Vector3 vec2,
            int intParam1,
            int intParam2,
            float floatParam1,
            float floatParam2,
            bool boolParam1,
            bool boolParam2)
        {
            if (!PhotonNetwork.IsMasterClient) return;

            try
            {
                switch (mode)
                {
                    case SpawnModeWorldItem:
                    {
                        ItemInstanceData data = CompanionBagPersistence.DeserializeItemDataBytes(dataBytes, _log, registerInstance: true);
                        string clean = ResolveCleanItemName(itemId, prefabName);
                        Item spawned = SpawnRoomWorldItem(clean, data, pos, rot, out _);
                        if (spawned != null)
                        {
                            if (boolParam1 && spawned.rig != null)
                            {
                                spawned.rig.isKinematic = false;
                                spawned.rig.linearVelocity = vec1;
                                if (vec2.sqrMagnitude > 0.0001f) spawned.rig.angularVelocity = vec2;
                                ForceSyncItemPhysics(spawned, 14);
                            }
                            ApplyThrownMetadataOnMaster(spawned, intParam1, aimedAtOwnerNullThrower: boolParam2);
                        }
                        break;
                    }

                    case SpawnModeMagicBean:
                    {
                        ItemInstanceData data = CompanionBagPersistence.DeserializeItemDataBytes(dataBytes, _log, registerInstance: true)
                            ?? new ItemInstanceData(Guid.NewGuid());
                        if (!data.TryGetDataEntry(DataEntryKey.Used, out OptionableBoolItemData usedEntry) || usedEntry == null)
                        {
                            usedEntry = data.RegisterNewEntry<OptionableBoolItemData>(DataEntryKey.Used);
                        }
                        if (usedEntry != null)
                        {
                            usedEntry.HasData = true;
                            usedEntry.Value = true;
                        }
                        try { ItemInstanceDataHandler.AddInstanceData(data); } catch { }

                        string clean = ResolveCleanItemName(itemId, prefabName);
                        Item spawned = SpawnRoomWorldItem(clean, data, pos, Quaternion.identity, out _);
                        if (spawned != null && spawned.rig != null)
                        {
                            Vector3 up = vec1.sqrMagnitude > 0.001f ? vec1.normalized : Vector3.up;
                            spawned.rig.isKinematic = false;
                            spawned.rig.linearVelocity = -up * 6.5f;
                            ForceSyncItemPhysics(spawned, 12);
                            _log?.LogInfo($"[MasterRelay:MagicBean] 已由房主代队友 actor={senderActorNr} 投下房间魔豆 @ {pos}");
                        }
                        break;
                    }

                    case SpawnModeFlare:
                    {
                        ItemInstanceData data = CompanionBagPersistence.DeserializeItemDataBytes(dataBytes, _log, registerInstance: true)
                            ?? new ItemInstanceData(Guid.NewGuid());
                        Color flareColor = new Color(Mathf.Clamp01(vec1.x), Mathf.Clamp01(vec1.y), Mathf.Clamp01(vec1.z), 1f);
                        string clean = ResolveCleanItemName(itemId, prefabName);
                        Item spawned = SpawnRoomWorldItem(clean, data, pos, Quaternion.identity, out _);
                        if (spawned != null)
                        {
                            Character requester = PhotonSync.FindCharacterByActorNumber(senderActorNr);
                            _coroutineHost?.StartCoroutine(IgniteFlareNativeNextFrameRoutine(spawned, requester, flareColor, pos));
                            _log?.LogInfo($"[MasterRelay:Flare] 已由房主代队友 actor={senderActorNr} 原生点燃信号弹 @ {pos}");
                        }
                        break;
                    }

                    case SpawnModeHazardThrow:
                    {
                        ItemInstanceData data = CompanionBagPersistence.DeserializeItemDataBytes(dataBytes, _log, registerInstance: true);
                        string clean = ResolveCleanItemName(itemId, prefabName);
                        Item spawned = SpawnRoomWorldItem(clean, data, pos, Quaternion.identity, out _);
                        if (spawned != null)
                        {
                            if (spawned.rig != null)
                            {
                                spawned.rig.isKinematic = false;
                                spawned.rig.linearVelocity = vec1;
                                ForceSyncItemPhysics(spawned, 14);
                            }
                            ApplyThrownMetadataOnMaster(spawned, intParam1, aimedAtOwnerNullThrower: false);
                            if (boolParam1)
                            {
                                _coroutineHost?.StartCoroutine(LightDynamiteNextFrameRoutine(spawned));
                            }
                            _log?.LogInfo($"[MasterRelay:Hazard] 已由房主代队友 actor={senderActorNr} 抛投高危物 {clean} (litDyn={boolParam1})");
                        }
                        break;
                    }

                    case SpawnModePiton:
                    {
                        if (!string.IsNullOrWhiteSpace(prefabName))
                        {
                            GameObject spawned = PhotonNetwork.InstantiateItemRoom(prefabName, pos, rot, false);
                            if (spawned != null)
                            {
                                TryIncrementPermanentItemsPlaced();
                                _log?.LogInfo($"[MasterRelay:Piton] 已由房主代队友 actor={senderActorNr} 钉入房间岩钉 @ {pos}");
                            }
                        }
                        break;
                    }

                    case SpawnModeRopeShooter:
                    {
                        if (!string.IsNullOrWhiteSpace(prefabName))
                        {
                            GameObject go = PhotonNetwork.InstantiateRoomObject(prefabName, pos, rot);
                            var anchorWithRope = go != null ? go.GetComponent<RopeAnchorWithRope>() : null;
                            bool spawnedRopeOk = false;
                            if (anchorWithRope != null && anchorWithRope.ropePrefab != null)
                            {
                                float segs = Mathf.Clamp(floatParam1 > 1f ? floatParam1 : 16f, 4f, Rope.MaxSegments);
                                float spoolTime = Mathf.Clamp(floatParam2 > 0.2f ? floatParam2 : segs * 0.06f, 1.0f, 3.0f);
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

                                Vector3 ropeSpawnPos = ResolveSafeRopeSpawnPos(attachTf.position, go.transform.up);
                                GameObject ropeObj = PhotonNetwork.InstantiateRoomObject(anchorWithRope.ropePrefab.name, ropeSpawnPos, Quaternion.identity);
                                Rope rope = ropeObj != null ? ropeObj.GetComponent<Rope>() : null;
                                if (rope != null && anchorPv != null)
                                {
                                    anchorWithRope.ropeSegmentLength = segs;
                                    anchorWithRope.spoolOutTime = spoolTime;
                                    anchorWithRope.ropeInstance = ropeObj;
                                    anchorWithRope.rope = rope;
                                    _coroutineHost?.StartCoroutine(DeployAnchoredRopeRoutine(rope, anchorPv, segs, spoolTime));
                                    TryIncrementPermanentItemsPlaced();
                                    spawnedRopeOk = true;
                                    _log?.LogInfo($"[MasterRelay:RopeShooter] 已由房主代队友 actor={senderActorNr} 部署房间绳索发射器 segs={segs:0.#}");
                                }
                                else if (ropeObj != null)
                                {
                                    try { PhotonNetwork.Destroy(ropeObj); } catch { UnityEngine.Object.Destroy(ropeObj); }
                                }
                            }
                            if (!spawnedRopeOk && go != null)
                            {
                                try { PhotonNetwork.Destroy(go); } catch { UnityEngine.Object.Destroy(go); }
                            }
                        }
                        break;
                    }

                    case SpawnModeRopeSpool:
                    {
                        if (!string.IsNullOrWhiteSpace(prefabName))
                        {
                            string[] parts = prefabName.Split('|');
                            if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
                            {
                                GameObject anchorObj = PhotonNetwork.InstantiateRoomObject(parts[0], pos, rot);
                                if (anchorObj != null)
                                {
                                    bool spawnedRopeOk = false;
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

                                    Vector3 ropeSpawnPos = ResolveSafeRopeSpawnPos(attachTf.position, anchorObj.transform.up);
                                    GameObject ropeObj = PhotonNetwork.InstantiateRoomObject(parts[1], ropeSpawnPos, Quaternion.identity);
                                    Rope rope = ropeObj != null ? ropeObj.GetComponent<Rope>() : null;
                                    if (rope != null && anchorPv != null)
                                    {
                                        float targetSegs = Mathf.Clamp(floatParam1 > 1f ? floatParam1 : 24f, 4f, Rope.MaxSegments);
                                        float spoolTime = Mathf.Clamp(floatParam2 > 0.2f ? floatParam2 : targetSegs * 0.06f, 1.0f, 3.0f);
                                        _coroutineHost?.StartCoroutine(DeployAnchoredRopeRoutine(rope, anchorPv, targetSegs, spoolTime));
                                        TryIncrementPermanentItemsPlaced();
                                        spawnedRopeOk = true;
                                        _log?.LogInfo($"[MasterRelay:RopeSpool] 已由房主代队友 actor={senderActorNr} 部署房间绳卷 segs={targetSegs:0.#}");
                                    }
                                    else if (ropeObj != null)
                                    {
                                        try { PhotonNetwork.Destroy(ropeObj); } catch { UnityEngine.Object.Destroy(ropeObj); }
                                    }
                                    if (!spawnedRopeOk)
                                    {
                                        try { PhotonNetwork.Destroy(anchorObj); } catch { UnityEngine.Object.Destroy(anchorObj); }
                                    }
                                }
                            }
                        }
                        break;
                    }

                    case SpawnModeVineBridge:
                    {
                        if (!string.IsNullOrWhiteSpace(prefabName))
                        {
                            GameObject go = PhotonNetwork.InstantiateRoomObject(prefabName, pos, Quaternion.identity);
                            JungleVine vine = go != null ? go.GetComponent<JungleVine>() : null;
                            if (vine != null && vine.photonView != null)
                            {
                                vine.photonView.RPC("ForceBuildVine_RPC", RpcTarget.AllBuffered, pos, vec1, floatParam1, vec2);
                                TryIncrementPermanentItemsPlaced();
                                _log?.LogInfo($"[MasterRelay:Vine] 已由房主代队友 actor={senderActorNr} 部署房间藤蔓/链桥 {pos} -> {vec1}");
                            }
                        }
                        break;
                    }

                    case SpawnModeConstructableWithPV:
                    {
                        if (!string.IsNullOrWhiteSpace(prefabName))
                        {
                            GameObject built = PhotonNetwork.InstantiateRoomObject(prefabName, pos, rot);
                            if (built != null)
                            {
                                TryIncrementPermanentItemsPlaced();
                                _log?.LogInfo($"[MasterRelay:Constructable] 已由房主代队友 actor={senderActorNr} 部署房间装置 {prefabName} @ {pos}");
                            }
                        }
                        break;
                    }

                    case SpawnModeUnstickRebuildCactus:
                    {
                        // 先销毁原黏附物（由房主权威销毁，未装 Mod 队友也会立刻同步解除粘附！）
                        if (intParam1 > 0)
                        {
                            PhotonView oldPv = PhotonNetwork.GetPhotonView(intParam1);
                            if (oldPv != null)
                            {
                                StickyItemComponent oldSticky = oldPv.GetComponentInChildren<StickyItemComponent>(true);
                                if (oldSticky != null) BodyAttachmentHelper.InvokeUnstick(oldSticky);
                                if (oldPv.IsMine)
                                {
                                    try { PhotonNetwork.Destroy(oldPv.gameObject); } catch { }
                                }
                                else
                                {
                                    // 若原物体不归房主（极端情况），仍退回广播解锁避免双份复制
                                    // 原版 Item.ApplyForceRPC 按 ForceMode.Acceleration 结算单物理帧，需除以 fixedDeltaTime 换算成等价初速
                                    _sync?.BroadcastUnstickItem(intParam1);
                                    try
                                    {
                                        float accelScale = 1f / Mathf.Max(Time.fixedDeltaTime, 0.01f);
                                        oldPv.RPC("SetKinematicAndResetSyncData", RpcTarget.All, false, pos, rot);
                                        oldPv.RPC("ApplyForceRPC", RpcTarget.All, vec1 * accelScale, vec2);
                                    }
                                    catch { }
                                    break;
                                }
                            }
                        }

                        ItemInstanceData data = CompanionBagPersistence.DeserializeItemDataBytes(dataBytes, _log, registerInstance: true);
                        string clean = ResolveCleanItemName(itemId, prefabName);
                        Item fresh = SpawnRoomWorldItem(clean, data, pos, rot, out _);
                        if (fresh != null && fresh.rig != null)
                        {
                            fresh.rig.isKinematic = false;
                            fresh.rig.linearVelocity = vec1;
                            fresh.rig.angularVelocity = vec2;
                            ForceSyncItemPhysics(fresh, 12);
                        }
                        _log?.LogInfo($"[MasterRelay:Unstick] 已由房主权威拔除并重建房间黏附物 {clean} (actor={senderActorNr})");
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[MasterRelay] 处理房主生成事件异常 (mode={mode}, actor={senderActorNr}): {ex.Message}");
            }
        }

        /// <summary>
        /// 房主权威执行非房主伴侣的损友整活叼取/搬运/抛掷/取消，绝不夺取房间物品所有权。
        /// </summary>
        public void HandleMasterPrankControl(
            int senderActorNr,
            byte phase,
            int itemViewId,
            Vector3 pos,
            Quaternion rot,
            Vector3 launchVel,
            Vector3 angVel,
            int throwerViewId,
            bool aimedAtOwnerNullThrower,
            bool lightDynamite)
        {
            if (!PhotonNetwork.IsMasterClient || itemViewId <= 0) return;

            try
            {
                PhotonView pv = PhotonNetwork.GetPhotonView(itemViewId);
                Item item = pv != null ? pv.GetComponent<Item>() : null;
                if (item == null || item.itemState != ItemState.Ground)
                {
                    _activePrankGrabs.Remove(itemViewId);
                    return;
                }

                switch (phase)
                {
                    case PrankPhaseGrab:
                    {
                        // 防止两位伴侣同时抢同一件地上道具
                        if (_activePrankGrabs.TryGetValue(itemViewId, out ActivePrankGrab existing) &&
                            existing.OwnerActorNr != senderActorNr &&
                            Time.unscaledTime - existing.LastUpdatedAt < 3.5f)
                        {
                            return;
                        }
                        _activePrankGrabs[itemViewId] = new ActivePrankGrab
                        {
                            OwnerActorNr = senderActorNr,
                            ItemViewId = itemViewId,
                            LastUpdatedAt = Time.unscaledTime
                        };
                        CompanionPrankController.PrepareMobForBallisticFlight(item, syncNetwork: true);
                        pv.RPC("SetKinematicRPC", RpcTarget.All, true, pos, rot);
                        break;
                    }

                    case PrankPhaseMove:
                    {
                        if (_activePrankGrabs.TryGetValue(itemViewId, out ActivePrankGrab existing) &&
                            existing.OwnerActorNr == senderActorNr)
                        {
                            existing.LastUpdatedAt = Time.unscaledTime;
                            CompanionPrankController.PrepareMobForBallisticFlight(item, syncNetwork: false);
                            pv.RPC("SetKinematicRPC", RpcTarget.All, true, pos, rot);
                        }
                        break;
                    }

                    case PrankPhaseReleaseThrow:
                    {
                        _activePrankGrabs.Remove(itemViewId);
                        if (lightDynamite)
                        {
                            try
                            {
                                Dynamite dyn = item.GetComponentInChildren<Dynamite>(true);
                                dyn?.LightFlare();
                            }
                            catch { }
                        }

                        CompanionPrankController.PrepareMobForBallisticFlight(item, syncNetwork: true);
                        pv.RPC("SetKinematicRPC", RpcTarget.All, false, pos, rot);
                        if (item.rig != null)
                        {
                            item.rig.isKinematic = false;
                            item.rig.constraints = RigidbodyConstraints.None;
                            item.rig.position = pos;
                            item.rig.rotation = rot;
                            item.rig.linearVelocity = launchVel;
                            item.rig.angularVelocity = angVel;
                        }

                        ApplyThrownMetadataOnMaster(item, throwerViewId, aimedAtOwnerNullThrower);
                        ForceSyncItemPhysics(item, 16);
                        break;
                    }

                    case PrankPhaseDropCancel:
                    {
                        if (_activePrankGrabs.TryGetValue(itemViewId, out ActivePrankGrab existing) &&
                            existing.OwnerActorNr != senderActorNr)
                        {
                            return;
                        }
                        ReleasePrankGrabInternal(itemViewId);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[MasterRelay:Prank] 执行整活物理指令异常 (phase={phase}, viewId={itemViewId}): {ex.Message}");
            }
        }

        /// <summary>
        /// 房主权威消费场景内的真实 FakeItem（如雪堆 SNOWPILE / 野生仙人球 Cactus）：
        /// 通过原版 RPC_FakeItemPickupSuccess 全房同步隐藏源雪堆，并以 InstantiateItemRoom 生成真实房间物品交给请求者伴侣搬运投掷，
        /// 零刷物且兼容未装本 Mod 的队友。
        /// </summary>
        public void HandleConsumeFakeItemForPrank(
            int senderActorNr,
            int reqId,
            int fakeItemIndex,
            Vector3 spawnPos,
            Quaternion spawnRot)
        {
            if (!PhotonNetwork.IsMasterClient) return;

            bool ok = false;
            int spawnedViewId = -1;
            try
            {
                FakeItemManager mgr = FakeItemManager.Instance;
                if (mgr != null && mgr.TryGetFakeItem(fakeItemIndex, out FakeItem fake) &&
                    fake != null && !fake.pickedUp && fake.gameObject.activeInHierarchy && fake.realItemPrefab != null)
                {
                    if (mgr.photonView != null)
                    {
                        mgr.photonView.RPC("RPC_FakeItemPickupSuccess", RpcTarget.All, fakeItemIndex);
                    }
                    else
                    {
                        fake.PickUpVisibly();
                    }

                    string cleanName = fake.realItemPrefab.name.Replace("(Clone)", string.Empty).Trim();
                    Item spawned = SpawnRoomWorldItem(cleanName, null, spawnPos, spawnRot, out string spawnErr);
                    if (spawned != null && spawned.photonView != null)
                    {
                        spawnedViewId = spawned.photonView.ViewID;
                        spawned.photonView.RPC("SetKinematicRPC", RpcTarget.All, true, spawnPos, spawnRot);
                        if (spawned.rig != null)
                        {
                            spawned.rig.isKinematic = true;
                            spawned.rig.linearVelocity = Vector3.zero;
                            spawned.rig.angularVelocity = Vector3.zero;
                        }
                        ForceSyncItemPhysics(spawned, 6);
                        _activePrankGrabs[spawnedViewId] = new ActivePrankGrab
                        {
                            OwnerActorNr = senderActorNr,
                            ItemViewId = spawnedViewId,
                            LastUpdatedAt = Time.unscaledTime
                        };
                        ok = true;
                        _log?.LogInfo($"[MasterRelay:FakeItem] 已代队友 actor={senderActorNr} 从雪堆/地物 #{fakeItemIndex} 取出房间物品 {cleanName} (viewId={spawnedViewId})。");
                    }
                    else
                    {
                        _log?.LogWarning($"[MasterRelay:FakeItem] 从 FakeItem #{fakeItemIndex} 生成房间物品 {cleanName} 失败: {spawnErr}");
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[MasterRelay:FakeItem] 房主消费 FakeItem #{fakeItemIndex} 异常: {ex.Message}");
                ok = false;
            }

            _sync?.SendMasterConsumeFakeItemAck(senderActorNr, reqId, ok, spawnedViewId);
        }

        public static Item SpawnRoomWorldItem(string cleanPrefabName, ItemInstanceData data, Vector3 pos, Quaternion rot, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(cleanPrefabName))
            {
                error = Loc.T("物品预制体名为空。", "Item prefab name is empty.");
                return null;
            }

            try
            {
                string clean = cleanPrefabName.Replace("(Clone)", string.Empty).Trim();
                GameObject spawned = PhotonNetwork.IsMasterClient
                    ? PhotonNetwork.InstantiateItemRoom(clean, pos, rot, false)
                    : PhotonNetwork.Instantiate("0_Items/" + clean, pos, rot);

                if (spawned == null)
                {
                    error = Loc.F("InstantiateItemRoom({0}) 返回 null。", "InstantiateItemRoom({0}) returned null.", clean);
                    return null;
                }

                Item item = spawned.GetComponent<Item>();
                if (item != null && data != null)
                {
                    ItemInstanceData copy = data.Copy();
                    if (copy.guid == Guid.Empty || ItemInstanceDataHandler.TryGetInstanceData(copy.guid, out _))
                    {
                        copy.guid = Guid.NewGuid();
                    }
                    try { ItemInstanceDataHandler.AddInstanceData(copy); } catch { }

                    bool synced = false;
                    if (item.photonView != null)
                    {
                        try
                        {
                            // 原版 Item.OnPlayerEnteredRoom 已为后进房玩家自动补发 SetItemInstanceDataRPC，
                            // 对齐原版 Item.RPC_Clone / BackpackVisuals 使用 RpcTarget.All，避免房间缓冲永久泄漏与重复触发 OnInstanceDataSet。
                            item.photonView.RPC("SetItemInstanceDataRPC", RpcTarget.All, copy);
                            synced = true;
                        }
                        catch { }
                    }
                    if (!synced)
                    {
                        item.data = copy;
                        try { item.SetItemInstanceDataRPC(copy); } catch { }
                    }
                }
                return item;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        public static void ForceSyncItemPhysics(Item item, int frames = 12)
        {
            if (item == null) return;
            try
            {
                ItemPhysicsSyncer syncer = item.GetComponent<ItemPhysicsSyncer>();
                syncer?.ForceSyncForFrames(frames);
            }
            catch { }
        }

        public static void TrySummonPeakHelicopterSafe(Flare flare, Vector3 pos)
        {
            if (flare == null) return;
            try
            {
                if (Singleton<MountainProgressHandler>.Instance != null &&
                    Singleton<MountainProgressHandler>.Instance.IsAtPeak(pos) &&
                    Singleton<PeakHandler>.Instance != null &&
                    !Singleton<PeakHandler>.Instance.summonedHelicopter &&
                    !Ascents.shouldRequireNadir)
                {
                    PhotonView fv = flare.GetComponent<PhotonView>();
                    if (fv != null) fv.RPC("TriggerHelicopter", RpcTarget.AllBuffered);
                    else flare.TriggerHelicopter();
                }
            }
            catch { }
        }

        private static void ApplyThrownMetadataOnMaster(Item item, int throwerViewId, bool aimedAtOwnerNullThrower)
        {
            if (item == null) return;
            Character thrower = null;
            if (!aimedAtOwnerNullThrower && throwerViewId > 0)
            {
                try
                {
                    PhotonView tv = PhotonNetwork.GetPhotonView(throwerViewId);
                    thrower = tv != null ? tv.GetComponent<Character>() : null;
                }
                catch { }
            }

            CompanionPrankController.ApplyMasterAuthoritativeThrowMetadata(item, thrower, throwerViewId, aimedAtOwnerNullThrower);
        }

        private static string ResolveCleanItemName(int itemId, string fallbackName)
        {
            if (itemId > 0 && ItemDatabase.TryGetItem((ushort)itemId, out Item prefab) && prefab != null)
            {
                return prefab.name.Replace("(Clone)", string.Empty).Trim();
            }
            return (fallbackName ?? string.Empty).Replace("(Clone)", string.Empty).Trim();
        }

        private static void TryIncrementPermanentItemsPlaced()
        {
            try
            {
                if (GameUtils.instance != null)
                    IncrementPermanentItemsPlacedMethod?.Invoke(GameUtils.instance, null);
            }
            catch { }
        }

        /// <summary>
        /// 房主权威代发原版 Character.WarpPlayerRPC（原版限制仅 MasterClient 可发送该 RPC），
        /// 仅用于非房主伴侣触发已确认传送道具（如 Action_WarpToRandomPlayer）。
        /// </summary>
        public void HandleMasterWarpPlayer(int senderActorNr, Vector3 destPos, bool poof)
        {
            if (!PhotonNetwork.IsMasterClient) return;
            try
            {
                Character requester = PhotonSync.FindCharacterByActorNumber(senderActorNr);
                if (requester == null || requester.photonView == null || requester.data == null || requester.data.dead)
                    return;

                if (float.IsNaN(destPos.x) || float.IsNaN(destPos.y) || float.IsNaN(destPos.z) ||
                    float.IsInfinity(destPos.x) || float.IsInfinity(destPos.y) || float.IsInfinity(destPos.z))
                    return;

                requester.photonView.RPC("WarpPlayerRPC", RpcTarget.All, destPos, poof);
                _log?.LogInfo($"[MasterRelay:Warp] 已由房主代队友 actor={senderActorNr} ({requester.characterName}) 执行原生 WarpPlayerRPC -> {destPos}");
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[MasterRelay:Warp] 执行房主权威传送异常 (actor={senderActorNr}): {ex.Message}");
            }
        }

        private static IEnumerator IgniteFlareNativeNextFrameRoutine(Item spawned, Character requester, Color fallbackColor, Vector3 pos)
        {
            yield return null;
            if (spawned == null) yield break;
            try
            {
                Flare flare = spawned.GetComponentInChildren<Flare>(true);
                Action_Flare flareAction = spawned.GetComponentInChildren<Action_Flare>(true);
                Character prevHolder = spawned.holderCharacter;
                if (requester != null) spawned.holderCharacter = requester;
                else if (flare != null) flare.flareColor = fallbackColor;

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
                    if (requester == null)
                    {
                        flare.flareColor = fallbackColor;
                        flare.GetData<ColorItemData>(DataEntryKey.Color).Value = fallbackColor;
                    }
                    TrySummonPeakHelicopterSafe(flare, pos);
                }

                ItemUseFeedback fb = spawned.GetComponentInChildren<ItemUseFeedback>(true);
                if (fb != null && fb.sfxUsed != null)
                {
                    fb.sfxUsed.Play(spawned.transform.position);
                }

                spawned.holderCharacter = prevHolder;
            }
            catch { }
        }

        private static IEnumerator LightDynamiteNextFrameRoutine(Item item)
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

        /// <summary>
        /// 若锚环坐标紧贴/略嵌进地形碰撞体，沿表面法线微推 0.14m 供第 0 节安全生成（随后 Tie 会将其平整拉紧到锚环处，防卡墙无法互动）。
        /// </summary>
        public static Vector3 ResolveSafeRopeSpawnPos(Vector3 anchorPointPos, Vector3 surfaceNormal)
        {
            try
            {
                int terrainMask = HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap);
                Vector3 n = surfaceNormal.sqrMagnitude > 0.001f ? surfaceNormal.normalized : Vector3.up;
                if (Physics.CheckSphere(anchorPointPos, 0.08f, terrainMask, QueryTriggerInteraction.Ignore))
                {
                    return anchorPointPos + n * 0.14f;
                }
            }
            catch { }
            return anchorPointPos;
        }

        /// <summary>
        /// 统一锚定放绳协程：先等第 0 节在 Rope.Update() 生成（SegmentCount >= 1），
        /// 对齐原版 Rope.Detach_Rpc 清理第 0 节预制体残留 ConfigurableJoint 后再发 AttachToAnchor_Rpc(AllBuffered)，
        /// 让 Rope.cs:279 的 RopeSegment.Tie(anchorPoint) 以单一干净约束 100% 生效，杜绝双锁死关节拉扯与视觉骨骼错位。
        /// </summary>
        public static IEnumerator DeployAnchoredRopeRoutine(Rope rope, PhotonView anchorPv, float targetSegments, float spoolOutTime)
        {
            if (rope == null || anchorPv == null || rope.photonView == null) yield break;

            try
            {
                RopeAnchor anchorComp = anchorPv.GetComponent<RopeAnchor>();
                if (anchorComp != null)
                {
                    if (anchorComp.anchorPoint != null && !anchorComp.anchorPoint.gameObject.activeSelf)
                        anchorComp.anchorPoint.gameObject.SetActive(true);
                    anchorComp.Ghost = false;
                }
            }
            catch { }

            rope.Segments = 1f;
            int waitFrames = 0;
            while (rope != null && rope.SegmentCount < 1 && waitFrames < 10)
            {
                waitFrames++;
                yield return null;
            }
            if (rope == null || anchorPv == null || rope.photonView == null) yield break;

            // 与原版 Rope.Detach_Rpc 保持一致：移除第 0 节自带的未绑定预制体 ConfigurableJoint，
            // 避免 AttachToAnchor_Rpc -> RopeSegment.Tie() 新增第二个锁定关节时两者位置冲突导致绳索抖动/崩飞
            if (rope.photonView.IsMine)
            {
                try
                {
                    var segs = rope.GetRopeSegments();
                    if (segs != null && segs.Count > 0 && segs[0] != null)
                    {
                        ConfigurableJoint[] oldJoints = segs[0].GetComponents<ConfigurableJoint>();
                        for (int i = 0; i < oldJoints.Length; i++)
                        {
                            if (oldJoints[i] != null)
                            {
                                UnityEngine.Object.DestroyImmediate(oldJoints[i]);
                            }
                        }
                    }
                }
                catch { }
            }

            rope.photonView.RPC("AttachToAnchor_Rpc", RpcTarget.AllBuffered, anchorPv, targetSegments);
            yield return null;

            float elapsed = 0f;
            float duration = Mathf.Max(0.45f, spoolOutTime);
            while (rope != null && elapsed < duration)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.Clamp01(elapsed / duration);
                rope.Segments = Mathf.Lerp(1f, targetSegments, t);
                yield return null;
            }

            if (rope != null)
            {
                rope.Segments = targetSegments;
                float waitExtra = 0f;
                int expected = Mathf.Max(1, Mathf.FloorToInt(targetSegments));
                while (rope != null && rope.SegmentCount < expected && waitExtra < 2.0f)
                {
                    rope.Segments = targetSegments;
                    waitExtra += Time.deltaTime;
                    yield return null;
                }
            }
        }
    }
}
