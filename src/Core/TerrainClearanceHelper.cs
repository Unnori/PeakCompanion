using UnityEngine;

namespace PeakCompanion.Core
{
    /// <summary>
    /// 统一 3D 岩体防穿模与外推净空工具（同时服务于「绝境抓手」「日常拉一把」与伴侣飞行避障）：
    /// - 100% 基于 Unity PhysX 原生 SphereCast + OverlapSphere + ComputePenetration（原生支持任意非凸 TerrainMap MeshCollider）；
    /// - 保证抓手模型、光手与伴侣本体在凸壁、反斜面、岩脊棱角处始终稳稳停在岩壁外侧空气中，绝不穿进山体。
    /// </summary>
    public static class TerrainClearanceHelper
    {
        private static GameObject _probeGo;
        private static SphereCollider _probeCollider;
        private static readonly Collider[] OverlapBuf = new Collider[24];

        public static int GetTerrainMask()
        {
            try { return HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap); }
            catch { return Physics.DefaultRaycastLayers; }
        }

        private static SphereCollider EnsureProbeCollider(float radius)
        {
            if (_probeCollider == null)
            {
                _probeGo = new GameObject("PeakCompanion_TerrainClearanceProbe");
                Object.DontDestroyOnLoad(_probeGo);
                _probeGo.hideFlags = HideFlags.HideAndDontSave;
                // 放到不影响玩家交互的默认/忽略射线层，并设为 Trigger 防止产生任何物理碰撞力
                int ignoreLayer = LayerMask.NameToLayer("Ignore Raycast");
                if (ignoreLayer >= 0) _probeGo.layer = ignoreLayer;
                _probeCollider = _probeGo.AddComponent<SphereCollider>();
                _probeCollider.isTrigger = true;
            }
            _probeCollider.radius = Mathf.Max(0.05f, radius);
            return _probeCollider;
        }

        /// <summary>
        /// 将目标点从实心岩体内部或贴墙穿模位置安全推回外侧空气中：
        /// 1) 若提供 safeAirOrigin（如玩家头部/胸口外侧），先做 SphereCast 阻止目标点穿过实心岩壁落到墙体背面；
        /// 2) 再通过 Physics.ComputePenetration 逐碰撞体精确解穿（支持凸壁、斜棱与非凸 MeshCollider）；
        /// 3) 最后附带外法线兜底，确保输出点保持至少 clearanceRadius 的可见空气净空。
        /// </summary>
        public static Vector3 PushOutOfTerrain(
            Vector3 desiredPos,
            Vector3? safeAirOrigin,
            Vector3 preferredOutNormal,
            float clearanceRadius,
            int terrainMask = -1)
        {
            int mask = terrainMask == -1 ? GetTerrainMask() : terrainMask;
            float r = Mathf.Clamp(clearanceRadius, 0.08f, 0.85f);
            Vector3 pos = desiredPos;

            Vector3 outFallback = preferredOutNormal.sqrMagnitude > 0.001f
                ? preferredOutNormal.normalized
                : Vector3.up;

            // 1) 从已知安全空气点做球体扫掠，防止目标直接落在凸岩内部或墙体背面
            if (safeAirOrigin.HasValue)
            {
                Vector3 from = safeAirOrigin.Value;
                Vector3 seg = pos - from;
                float dist = seg.magnitude;
                if (dist > 0.04f)
                {
                    float castR = Mathf.Max(0.05f, r * 0.72f);
                    if (Physics.SphereCast(from, castR, seg / dist, out RaycastHit hit, dist, mask, QueryTriggerInteraction.Ignore))
                    {
                        Vector3 pushNorm = hit.normal.sqrMagnitude > 0.001f ? hit.normal.normalized : outFallback;
                        // 退回到撞击表面外侧 r 净空处，同时保留切面方向尽量贴近原目标高度
                        pos = hit.point + pushNorm * (r + 0.03f);
                    }
                }
            }

            // 2) 使用 Unity 原生 ComputePenetration 精确解穿（3 轮迭代解决凹角/双面夹角）
            SphereCollider probe = EnsureProbeCollider(r);
            for (int iter = 0; iter < 3; iter++)
            {
                int hitCount = Physics.OverlapSphereNonAlloc(pos, r, OverlapBuf, mask, QueryTriggerInteraction.Ignore);
                if (hitCount <= 0) break;

                Vector3 totalPush = Vector3.zero;
                bool anyResolved = false;

                if (probe != null)
                {
                    _probeGo.transform.position = pos;
                    for (int i = 0; i < hitCount; i++)
                    {
                        Collider col = OverlapBuf[i];
                        if (col == null || col == probe) continue;
                        try
                        {
                            if (Physics.ComputePenetration(
                                    probe, pos, Quaternion.identity,
                                    col, col.transform.position, col.transform.rotation,
                                    out Vector3 dir, out float penDist))
                            {
                                if (penDist > 0.0005f && dir.sqrMagnitude > 0.001f)
                                {
                                    totalPush += dir.normalized * (penDist + 0.015f);
                                    anyResolved = true;
                                }
                            }
                        }
                        catch { }
                    }
                }

                if (anyResolved && totalPush.sqrMagnitude > 0.00001f)
                {
                    pos += Vector3.ClampMagnitude(totalPush, 1.2f);
                }
                else
                {
                    // 兜底：若个别特殊碰撞体未返回穿透量，沿首选外法线微推
                    pos += outFallback * (r * 0.55f);
                }
            }

            return pos;
        }

        /// <summary>
        /// 检测玩家能否在真正空气通道内看到并到达岩台边缘（严禁穿透实心山体选到墙后/山体内部暗台）。
        /// 同时允许从玩家正上方无遮挡空气点（模拟爬高 1.0~1.8m 后视线越过近处小凸石）确认可见性。
        /// </summary>
        public static bool HasClimbSideVisibility(
            Vector3 playerHead,
            Vector3 outFromWallHint,
            Vector3 targetHoverPos,
            int terrainMask = -1)
        {
            int mask = terrainMask == -1 ? GetTerrainMask() : terrainMask;

            // 1) 直接从玩家眼部看过去无实心岩体遮挡 -> 100% 可见
            if (IsSegmentUnobstructed(playerHead + Vector3.up * 0.08f, targetHoverPos, mask))
                return true;

            // 2) 检查稍微抬高/微外偏的空气观察点（处理贴壁站立时面前 1m 处凸石轻微遮眼，但上方崖顶完全在同一面墙的情况）：
            //    前提是玩家眼部 -> 观察点本身必须完全在空气中无穿墙！
            Vector3 outFlat = new Vector3(outFromWallHint.x, 0f, outFromWallHint.z);
            if (outFlat.sqrMagnitude > 0.001f) outFlat.Normalize();
            else outFlat = Vector3.zero;

            Vector3[] airCheckOffsets =
            {
                Vector3.up * 0.85f + outFlat * 0.45f,
                Vector3.up * 1.55f + outFlat * 0.65f
            };

            for (int i = 0; i < airCheckOffsets.Length; i++)
            {
                Vector3 midAir = playerHead + airCheckOffsets[i];
                if (!IsSegmentUnobstructed(playerHead + Vector3.up * 0.08f, midAir, mask))
                    continue;
                if (IsSegmentUnobstructed(midAir, targetHoverPos, mask))
                    return true;
            }

            return false;
        }

        public static bool IsSegmentUnobstructed(Vector3 from, Vector3 to, int terrainMask = -1)
        {
            int mask = terrainMask == -1 ? GetTerrainMask() : terrainMask;
            Vector3 seg = to - from;
            float dist = seg.magnitude;
            if (dist <= 0.12f) return true;
            return !Physics.Raycast(from, seg / dist, dist - 0.12f, mask, QueryTriggerInteraction.Ignore);
        }

        /// <summary>
        /// 为伴侣飞行路径计算防穿墙绕行中间点：若当前位置到目标点直线撞墙，
        /// 自动沿撞墙表面法线外侧 + 向上抬出一条贴壁外侧的清晰弧线，杜绝穿山飞过去。
        /// </summary>
        public static Vector3 ComputeObstacleAvoidanceTarget(
            Vector3 currentPos,
            Vector3 finalTargetPos,
            Vector3 playerHead,
            float bodyRadius = 0.24f,
            int terrainMask = -1)
        {
            int mask = terrainMask == -1 ? GetTerrainMask() : terrainMask;
            float r = Mathf.Clamp(bodyRadius, 0.10f, 0.55f);

            // PhysX 关键保护：SphereCast 会忽略起点已重叠的碰撞体！
            // 若伴侣当前恰好陷在岩壁内，先立刻沿安全方向推出山体回到空气中，再绕障飞向目标。
            if (Physics.CheckSphere(currentPos, r * 0.85f, mask, QueryTriggerInteraction.Ignore))
            {
                Vector3 toPlayer = playerHead - currentPos;
                Vector3 escapeDir = toPlayer.sqrMagnitude > 0.01f ? (toPlayer.normalized + Vector3.up * 0.45f).normalized : Vector3.up;
                return PushOutOfTerrain(currentPos + escapeDir * 0.45f, playerHead, escapeDir, r + 0.10f, mask);
            }

            Vector3 seg = finalTargetPos - currentPos;
            float dist = seg.magnitude;
            if (dist <= 0.45f) return finalTargetPos;

            if (!Physics.SphereCast(currentPos, r, seg / dist, out RaycastHit hit, dist - 0.20f, mask, QueryTriggerInteraction.Ignore))
                return finalTargetPos;

            // 撞墙了：先沿撞墙法线外偏 + 向上抬起绕过凸岩，尽量保持在面向玩家的岩壁外侧
            Vector3 away = hit.normal.sqrMagnitude > 0.001f ? hit.normal.normalized : Vector3.up;
            Vector3 toPlayerFlat = playerHead - hit.point;
            toPlayerFlat.y = 0f;
            if (toPlayerFlat.sqrMagnitude > 0.01f && Vector3.Dot(away, toPlayerFlat.normalized) < 0f)
            {
                away = (away + toPlayerFlat.normalized * 0.8f).normalized;
            }

            Vector3 detour = hit.point + away * 0.95f + Vector3.up * 0.75f;
            return PushOutOfTerrain(detour, currentPos, away, r + 0.08f, mask);
        }
    }
}
