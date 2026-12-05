using System;
using HarmonyLib;
using Photon.Pun;
using UnityEngine;
using Zorro.Core;

namespace PeakCompanion.Patches
{
    /// <summary>
    /// 修复《PEAK》原版联机客户端查看房主地面物品（尤其是顶峰木箱内大量密集照明棒）时的 60Hz 抖动与互撞问题：
    /// 原版 ItemPhysicsSyncer.FixedUpdate 在房主刚体休眠停包后，仍每帧对客户端非运动学（isKinematic=false, useGravity=true）
    /// 的地面刚体调用 rig.MovePosition / MoveRotation，导致刚体永不休眠、重力速度持续累积并与相邻碰撞体反复挤压反弹。
    /// 本补丁严格不修改 isKinematic（绝不影响 OnDataReceived、拾取射线或投掷碰撞），仅在远端已静止/微幅收敛时阻尼残余重力速度并允许刚体正常休眠。
    /// </summary>
    [HarmonyPatch(typeof(ItemPhysicsSyncer), "FixedUpdate")]
    internal static class ItemPhysicsSyncPatch
    {
        private static readonly AccessTools.FieldRef<ItemPhysicsSyncer, bool> ShouldSyncRef =
            AccessTools.FieldRefAccess<ItemPhysicsSyncer, bool>("shouldSync");
        private static readonly AccessTools.FieldRef<ItemPhysicsSyncer, Item> ItemRef =
            AccessTools.FieldRefAccess<ItemPhysicsSyncer, Item>("m_item");
        private static readonly AccessTools.FieldRef<ItemPhysicsSyncer, PhotonView> PhotonViewRef =
            AccessTools.FieldRefAccess<ItemPhysicsSyncer, PhotonView>("m_photonView");
        private static readonly AccessTools.FieldRef<ItemPhysicsSyncer, Optionable<Vector3>> LastPosRef =
            AccessTools.FieldRefAccess<ItemPhysicsSyncer, Optionable<Vector3>>("m_lastPos");
        private static readonly AccessTools.FieldRef<ItemPhysicsSyncer, double> TimeBetweenPackagesRef =
            AccessTools.FieldRefAccess<ItemPhysicsSyncer, double>("timeBetweenPackages");
        private static readonly AccessTools.FieldRef<PhotonBinaryStreamSerializer<ItemPhysicsSyncData>, Optionable<ItemPhysicsSyncData>> RemoteValueRef =
            AccessTools.FieldRefAccess<PhotonBinaryStreamSerializer<ItemPhysicsSyncData>, Optionable<ItemPhysicsSyncData>>("RemoteValue");
        private static readonly AccessTools.FieldRef<PhotonBinaryStreamSerializer<ItemPhysicsSyncData>, float> SinceLastPackageRef =
            AccessTools.FieldRefAccess<PhotonBinaryStreamSerializer<ItemPhysicsSyncData>, float>("sinceLastPackage");

        [HarmonyPrefix]
        private static bool Prefix(ItemPhysicsSyncer __instance)
        {
            if (__instance == null || !PhotonNetwork.InRoom)
            {
                return true;
            }

            try
            {
                if (!ShouldSyncRef(__instance))
                {
                    return true;
                }

                PhotonView pv = PhotonViewRef(__instance);
                if (pv == null || pv.IsMine)
                {
                    return true;
                }

                Item item = ItemRef(__instance);
                if (item == null || item.itemState != ItemState.Ground)
                {
                    return true;
                }

                Rigidbody rig = item.rig;
                if (rig == null || rig.isKinematic)
                {
                    return true;
                }

                Optionable<ItemPhysicsSyncData> remoteOpt = RemoteValueRef(__instance);
                if (remoteOpt.IsNone)
                {
                    return true;
                }

                Optionable<Vector3> lastPosOpt = LastPosRef(__instance);
                if (lastPosOpt.IsNone)
                {
                    return true;
                }

                ItemPhysicsSyncData value = remoteOpt.Value;
                Vector3 hostPos = value.position;
                Quaternion hostRot = value.rotation;
                Vector3 hostLinVel = value.linearVelocity;
                Vector3 hostAngVel = value.angularVelocity;

                Vector3 deltaPos = hostPos - rig.position;
                float posErrSq = deltaPos.sqrMagnitude;
                float rotErr = Quaternion.Angle(rig.rotation, hostRot);

                // 1) 超大瞬移偏差（> 2m）：直接对齐位姿，避免 MovePosition 高速扫过箱内其它物品引发炸飞
                if (posErrSq > 4.0f)
                {
                    rig.position = hostPos;
                    rig.rotation = hostRot;
                    rig.linearVelocity = hostLinVel;
                    rig.angularVelocity = hostAngVel;
                    LastPosRef(__instance) = Optionable<Vector3>.Some(hostPos);
                    return false;
                }

                float hostLinSpdSq = hostLinVel.sqrMagnitude;
                float hostAngSpdSq = hostAngVel.sqrMagnitude;
                bool hostAtRest = hostLinSpdSq < 0.025f && hostAngSpdSq < 0.05f;

                double pkgInterval = TimeBetweenPackagesRef(__instance);
                if (pkgInterval < 0.01) pkgInterval = 0.1;
                float sincePkg = SinceLastPackageRef(__instance);
                double settleSilenceSec = Math.Max(0.26, pkgInterval * 2.5);

                // 2) 房主刚体已休眠停发（超过 2.5 个同步周期无新包且末包速度接近 0）：
                //    收敛后停止每帧 MovePosition，清零重力漂移并让客户端刚体休眠，彻底根治地面物品/顶峰照明棒堆持续抖动。
                if (hostAtRest && sincePkg >= settleSilenceSec)
                {
                    if (posErrSq < 0.015f && rotErr < 6.0f)
                    {
                        if (!rig.IsSleeping())
                        {
                            if (posErrSq > 0.0001f || rotErr > 0.8f)
                            {
                                rig.position = hostPos;
                                rig.rotation = hostRot;
                            }
                            rig.linearVelocity = Vector3.zero;
                            rig.angularVelocity = Vector3.zero;
                            rig.Sleep();
                        }
                        return false;
                    }

                    if (posErrSq < 0.36f)
                    {
                        // 收敛尾段先衰减本地重力累积速度，防止最后几帧砸地回弹
                        rig.linearVelocity *= 0.25f;
                        rig.angularVelocity *= 0.25f;
                    }
                    return true;
                }

                // 3) 密集物品堆（如顶峰木箱内十几根照明棒）微抖稳态：
                //    即使房主端仍在发微幅低速包，客户端也跳过会激发相邻刚体穿透弹射的动态 MovePosition，改用温柔阻尼+静置休眠。
                if (hostLinSpdSq < 0.015f && hostAngSpdSq < 0.025f && posErrSq < 0.0016f && rotErr < 3.5f)
                {
                    SinceLastPackageRef(__instance) = sincePkg + Time.fixedDeltaTime * 0.6f;
                    rig.linearVelocity = Vector3.Lerp(rig.linearVelocity, hostLinVel, 0.75f);
                    rig.angularVelocity = Vector3.Lerp(rig.angularVelocity, hostAngVel, 0.75f);

                    if (posErrSq < 0.00025f && rotErr < 1.5f &&
                        rig.linearVelocity.sqrMagnitude < 0.004f &&
                        rig.angularVelocity.sqrMagnitude < 0.01f)
                    {
                        if (!rig.IsSleeping())
                        {
                            rig.linearVelocity = Vector3.zero;
                            rig.angularVelocity = Vector3.zero;
                            rig.Sleep();
                        }
                        return false;
                    }

                    rig.position = Vector3.Lerp(rig.position, hostPos, 0.35f);
                    rig.rotation = Quaternion.Slerp(rig.rotation, hostRot, 0.35f);
                    return false;
                }
            }
            catch
            {
                // 任何异常均无损回退原版 FixedUpdate
            }

            return true;
        }
    }
}
