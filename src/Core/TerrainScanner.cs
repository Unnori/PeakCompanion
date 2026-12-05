using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace PeakCompanion.Core
{
    /// <summary>
    /// 面向 AI 的机器可读 3D 地形与客观路点扫描器（直接采样《PEAK》原生 TerrainMap 碰撞体与真实场景交互物）：
    /// - 零帧率损耗（单次扫描 < 1.5ms，纯 Physics 射线），在浓雾、黑夜、暴风雪或贴近岩壁时依然 100% 精确；
    /// - 只上报客观物理事实（绝不替桌宠做主观路线决策），同时缓存精确 3D 世界坐标与表面法线供桌宠用短编号（L1/P1/M1）驱动伴侣实地飞去带路：
    ///   1) 相对玩家朝向的 7×7 高程/坡度网格（S=可站立 / C=可攀爬 / O=反斜面或顶棚 / V=深谷悬崖）；
    ///   2) 带编号高台落脚点 L1..L6 与同层/缓坡安全绕行点 P1..P5（含直视可见性、反斜面、中段深谷跨度与周边真实危险）；
    ///   3) 带编号可利用地标 M1..M5（绳索、藤蔓/豆茎、岩钉、篝火、未开行李箱）与周边危险源清单。
    /// </summary>
    public static class TerrainScanner
    {
        public sealed class CachedWaypoint
        {
            public string Id = string.Empty;
            public string Kind = "ledge";
            public string Label = string.Empty;
            public string Direction = string.Empty;
            public string Safety = "safe";
            public Vector3 Position;
            public Vector3 Normal = Vector3.up;
            public float CachedAt;
        }

        public struct HelpingLedgeCandidate
        {
            public Vector3 SurfacePos;
            public Vector3 SurfaceNormal;
            public Vector3 CompanionHoverPos;
            public Vector3 GrabPointPos;
            public Vector3 HandVisualPos;
            public float HeightAboveCenter;
            public float HorizontalMeters;
            public float SlopeDeg;
            public string Direction;
        }

        private struct HazardSpot
        {
            public Vector3 Position;
            public string Label;
        }

        private const float StandableMaxSlopeDeg = 50f;
        private const float OverhangMinSlopeDeg = 86f;
        private const float SameDeckStepUpLimit = 2.8f;
        private const float DefaultPeakUnitsToMeters = 1.6f;
        private const float WaypointCacheTtlSec = 90.0f;
        private const float HazardInfluenceRadiusMeters = 5.2f;

        private static readonly FieldInfo LuggageStateField =
            typeof(Luggage).GetField("state", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo FakeItemManagerAllItemsField =
            typeof(FakeItemManager).GetField("allFakeItems", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private static readonly object CacheLock = new object();
        private static readonly Dictionary<string, CachedWaypoint> CachedWaypoints =
            new Dictionary<string, CachedWaypoint>(StringComparer.OrdinalIgnoreCase);
        private static float LastWaypointScanTime = -999f;

        public static bool TryGetCachedWaypoint(string id, out CachedWaypoint waypoint, out string error)
        {
            waypoint = null;
            error = null;
            if (string.IsNullOrWhiteSpace(id))
            {
                error = "缺少目标路点编号（如 L1 / P1 / M1）。";
                return false;
            }

            string key = id.Trim().ToUpperInvariant();
            float now = Time.unscaledTime;
            lock (CacheLock)
            {
                if (CachedWaypoints.Count == 0 || (now - LastWaypointScanTime) > WaypointCacheTtlSec)
                {
                    error = "当前没有有效的地形路点缓存（或已超过 90 秒过期），请先调用 peak_terrain_scan 重新扫描再飞往带路。";
                    return false;
                }

                if (CachedWaypoints.TryGetValue(key, out CachedWaypoint found) && found != null)
                {
                    waypoint = found;
                    return true;
                }

                var keys = new List<string>(CachedWaypoints.Keys);
                error = $"未找到路点编号「{key}」，当前可用路点：{string.Join(", ", keys)}。";
                return false;
            }
        }

        public static void ClearWaypointCache()
        {
            lock (CacheLock)
            {
                CachedWaypoints.Clear();
                LastWaypointScanTime = -999f;
            }
        }

        private static void StoreWaypoints(List<TerrainWaypointDto> waypoints)
        {
            float now = Time.unscaledTime;
            lock (CacheLock)
            {
                CachedWaypoints.Clear();
                LastWaypointScanTime = now;
                if (waypoints == null) return;
                for (int i = 0; i < waypoints.Count; i++)
                {
                    TerrainWaypointDto dto = waypoints[i];
                    if (dto == null || string.IsNullOrWhiteSpace(dto.Id) || dto.Position == null) continue;
                    Vector3 norm = dto.Normal != null
                        ? new Vector3(dto.Normal.X, dto.Normal.Y, dto.Normal.Z)
                        : Vector3.up;
                    if (norm.sqrMagnitude < 0.001f) norm = Vector3.up;
                    else norm.Normalize();

                    CachedWaypoints[dto.Id.Trim().ToUpperInvariant()] = new CachedWaypoint
                    {
                        Id = dto.Id.Trim().ToUpperInvariant(),
                        Kind = dto.Kind ?? "ledge",
                        Label = dto.Label ?? dto.Id,
                        Direction = dto.Direction ?? string.Empty,
                        Safety = dto.Safety ?? "safe",
                        Position = new Vector3(dto.Position.X, dto.Position.Y, dto.Position.Z),
                        Normal = norm,
                        CachedAt = now
                    };
                }
            }
        }

        public static TerrainScanResultDto Scan(
            Character local,
            Vector3 rawAnchorPos,
            Vector3 forwardFlat,
            string anchorMode,
            float gridStepMeters = 2.5f)
        {
            int terrainMask = GetTerrainMask();
            string resolvedMode = string.IsNullOrWhiteSpace(anchorMode) ? "player" : anchorMode.Trim().ToLowerInvariant();
            Vector3 anchorPos = ResolveAnchorPos(local, rawAnchorPos, resolvedMode, terrainMask);
            float gameAlt = ResolveGameAltitudeMeters(local, anchorPos);

            var result = new TerrainScanResultDto
            {
                AnchorMode = resolvedMode,
                AnchorPos = ToVec3(anchorPos, 2),
                AltitudeMeters = (float)Math.Round(gameAlt, 1),
                WorldY = (float)Math.Round(anchorPos.y, 1)
            };

            Vector3 fwd = forwardFlat;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
            else fwd.Normalize();
            Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;
            result.HeadingDeg = (float)Math.Round(Quaternion.LookRotation(fwd, Vector3.up).eulerAngles.y, 0);

            // 锚点正下方净空（贴地站立时为 0.0m，避免把胸口中心误报成脚下悬空）
            if (Physics.Raycast(anchorPos + Vector3.up * 0.25f, Vector3.down, out RaycastHit underHit, 120f, terrainMask, QueryTriggerInteraction.Ignore))
            {
                result.GroundClearanceMeters = (float)Math.Round(Mathf.Max(0f, underHit.distance - 0.25f), 1);
            }
            else
            {
                result.GroundClearanceMeters = 120f;
            }

            // 锚点正上方顶棚/岩拱净空探测（防止扫描射线穿透顶棚打到上方楼板/屋顶）
            float? anchorCeilingY = null;
            if (Physics.Raycast(anchorPos + Vector3.up * 0.45f, Vector3.up, out RaycastHit ceilHit, 22f, terrainMask, QueryTriggerInteraction.Ignore) &&
                ceilHit.normal.y < -0.25f)
            {
                anchorCeilingY = ceilHit.point.y;
                result.CeilingClearanceMeters = (float)Math.Round(Mathf.Max(0f, ceilHit.point.y - anchorPos.y), 1);
            }

            // 0) 先采集 36m 内真实环境危险源（供为候选落脚点标注周边危险）
            List<HazardSpot> hazards = CollectNearbyHazards(anchorPos, 36f);

            // 1) 相对朝向的 7×7 高程与坡度网格（前向 5..后1，左右 L3..R3；不输出具体米数以免诱发模型向玩家报米数）
            float step = Mathf.Clamp(gridStepMeters, 1.5f, 5.0f);
            var gridSb = new StringBuilder();
            gridSb.AppendLine("[地形拓扑网格 7x7 | 列=左3..右3 行=前5..后1 | S=可站立 C=可攀爬 O=反斜面/顶棚 V=深谷 | 括号为高低差档位]");

            int standableCount = 0;
            int overhangCount = 0;
            int voidCount = 0;

            for (int fIdx = 5; fIdx >= -1; fIdx--)
            {
                float fDist = fIdx * step;
                string rowTag = fIdx > 0 ? $"前{fIdx}" : (fIdx == 0 ? "当前" : $"后{-fIdx}");
                gridSb.Append($"{rowTag}: ");
                for (int rIdx = -3; rIdx <= 3; rIdx++)
                {
                    float rDist = rIdx * step;
                    Vector3 colXZ = anchorPos + fwd * fDist + right * rDist;
                    string token = SampleColumnToken(colXZ, anchorPos, anchorCeilingY, terrainMask, out char code);
                    if (code == 'S') standableCount++;
                    else if (code == 'O') overhangCount++;
                    else if (code == 'V') voidCount++;

                    if (rIdx > -3) gridSb.Append(" | ");
                    gridSb.Append(token);
                }
                gridSb.AppendLine();
            }

            result.GridText = gridSb.ToString().TrimEnd();

            // 2) 扫描可攀爬的高台落脚点 L1..L6（左右扩展至 ±85° 覆盖贴墙侧绕）
            Vector3 eyeFrom = local != null ? local.Head : (anchorPos + Vector3.up * 1.45f);
            result.LedgesAbove = ScanStandableLedgesAbove(anchorPos, eyeFrom, anchorCeilingY, fwd, right, terrainMask, hazards);

            // 3) 扫描同层/缓坡安全绕行路点 P1..P5（dy 在 -3.8m ~ +1.6m，左右覆盖 ±95°）
            List<TerrainWaypointDto> detourPaths = ScanSafeDetourPaths(anchorPos, eyeFrom, anchorCeilingY, fwd, right, terrainMask, hazards, result.LedgesAbove);

            // 4) 扫描 35m 内真实游戏交互地标（复用原版静态注册表与已采集危险源，杜绝重复全场景扫描）
            result.Landmarks = ScanNearbyLandmarks(anchorPos, fwd, right, 35f, terrainMask, hazards);

            // 5) 汇总全部可带路候选路点（L 高台 + P 绕行路点 + M 可利用地标）并写入内存缓存
            var allWaypoints = new List<TerrainWaypointDto>();

            for (int i = 0; i < result.LedgesAbove.Count && i < 6; i++)
            {
                TerrainLedgeDto lg = result.LedgesAbove[i];
                string id = $"L{i + 1}";
                lg.Id = id;
                allWaypoints.Add(new TerrainWaypointDto
                {
                    Id = id,
                    Kind = "ledge",
                    Label = "高台",
                    Direction = lg.Direction,
                    RangeBand = ClassifyRangeBand(lg.HorizontalMeters),
                    ElevationTrend = ClassifyElevationTrend(lg.HeightGainMeters),
                    Safety = lg.Safety,
                    HorizontalMeters = lg.HorizontalMeters,
                    HeightGainMeters = lg.HeightGainMeters,
                    SlopeDeg = lg.SlopeDeg,
                    HasOverhangBelow = lg.HasOverhangBelow,
                    LineOfSight = lg.LineOfSight,
                    HasDropGap = lg.HasDropGap,
                    NearbyHazards = lg.NearbyHazards,
                    Position = lg.Position,
                    Normal = lg.Normal ?? new Vec3Dto { X = 0f, Y = 1f, Z = 0f }
                });
            }

            for (int i = 0; i < detourPaths.Count && i < 5; i++)
            {
                detourPaths[i].Id = $"P{i + 1}";
                allWaypoints.Add(detourPaths[i]);
            }

            int markIdx = 0;
            for (int i = 0; i < result.Landmarks.Count && markIdx < 5; i++)
            {
                TerrainLandmarkDto lm = result.Landmarks[i];
                if (lm == null || string.Equals(lm.Kind, "hazard", StringComparison.OrdinalIgnoreCase) || lm.Position == null)
                    continue;

                markIdx++;
                string id = $"M{markIdx}";
                lm.Id = id;
                Vector3 lmPos = new Vector3(lm.Position.X, lm.Position.Y, lm.Position.Z);
                Vector3 lmDelta = lmPos - anchorPos;
                float horiz = new Vector2(lmDelta.x, lmDelta.z).magnitude;
                bool los = CheckLineOfSight(eyeFrom, lmPos + Vector3.up * 0.45f, terrainMask);
                List<string> lmHazards = FindHazardsNear(lmPos, hazards);
                string lmSafety = lmHazards != null && lmHazards.Count > 0 ? "caution" : "safe";

                allWaypoints.Add(new TerrainWaypointDto
                {
                    Id = id,
                    Kind = lm.Kind,
                    Label = FormatLandmarkShortLabel(lm),
                    Direction = lm.Direction,
                    RangeBand = ClassifyRangeBand(lm.DistanceMeters),
                    ElevationTrend = ClassifyElevationTrend(lm.DeltaY),
                    Safety = lmSafety,
                    HorizontalMeters = (float)Math.Round(horiz, 1),
                    HeightGainMeters = lm.DeltaY,
                    SlopeDeg = 0f,
                    HasOverhangBelow = false,
                    LineOfSight = los,
                    HasDropGap = CheckMidpointDropGap(anchorPos, lmPos, terrainMask),
                    NearbyHazards = lmHazards,
                    Position = lm.Position,
                    Normal = lm.Normal ?? new Vec3Dto { X = 0f, Y = 1f, Z = 0f }
                });
            }

            result.Waypoints = allWaypoints;
            StoreWaypoints(allWaypoints);

            // 6) 组装面向 AI 的零米数诱因高密度摘要文本
            var summary = new StringBuilder();
            string dropLabel = result.GroundClearanceMeters <= 1.2f
                ? "脚下踩实"
                : (result.GroundClearanceMeters <= 6.0f ? "脚下有小落差" : "脚下高空深谷");
            string ceilLabel = result.CeilingClearanceMeters.HasValue ? "头顶有岩棚/顶盖" : "头顶开阔";
            summary.AppendLine(
                $"[3D 地形与客观路点({result.AnchorMode}) | {dropLabel},{ceilLabel} | 可站立格={standableCount}, 反斜面={overhangCount}, 深谷={voidCount}]");
            summary.AppendLine(
                "指引：请由你自主判断哪条路最安全好走，选定编号后立刻调用 peak_move(mode=\"guide\", targetId=\"编号\" 或 waypoints=[\"P1\",\"L1\"]) 实地飞过去悬停带路，再 peak_say 自然提示玩家（严禁向玩家报具体米数或角度）。");

            AppendWaypointGroup(summary, "高台落脚点(L)：", allWaypoints, w => w.Kind == "ledge");
            AppendWaypointGroup(summary, "同层/缓坡绕行点(P)：", allWaypoints, w => w.Kind == "path");
            AppendWaypointGroup(summary, "可利用地标(M)：", allWaypoints, w => w.Kind != "ledge" && w.Kind != "path");

            // 单独列出周边真实危险源
            var hazardLines = new List<string>();
            for (int i = 0; i < result.Landmarks.Count; i++)
            {
                TerrainLandmarkDto lm = result.Landmarks[i];
                if (lm == null || !string.Equals(lm.Kind, "hazard", StringComparison.OrdinalIgnoreCase)) continue;
                hazardLines.Add($"  - {FormatLandmarkShortLabel(lm)} @ {lm.Direction}·{ClassifyRangeBand(lm.DistanceMeters)}·{ClassifyElevationTrend(lm.DeltaY)}");
            }
            if (hazardLines.Count > 0)
            {
                summary.AppendLine("周边危险源：");
                int maxH = Mathf.Min(6, hazardLines.Count);
                for (int i = 0; i < maxH; i++) summary.AppendLine(hazardLines[i]);
            }

            if (allWaypoints.Count == 0)
            {
                summary.AppendLine("候选路点：视野扇区内未扫到明显可站立平台，可结合下方 7×7 网格或调 peak_scout 观察。");
            }

            result.CompactSummary = summary.ToString().TrimEnd();
            return result;
        }

        private static void AppendWaypointGroup(StringBuilder sb, string header, List<TerrainWaypointDto> all, Predicate<TerrainWaypointDto> match)
        {
            bool wroteHeader = false;
            for (int i = 0; i < all.Count; i++)
            {
                TerrainWaypointDto w = all[i];
                if (!match(w)) continue;
                if (!wroteHeader)
                {
                    sb.AppendLine(header);
                    wroteHeader = true;
                }

                var traits = new List<string>();
                if (w.Kind == "ledge" || w.Kind == "path")
                {
                    traits.Add(w.SlopeDeg <= 22f ? "平坦" : (w.SlopeDeg <= 36f ? "缓坡" : "较陡落脚"));
                }
                if (w.HasOverhangBelow) traits.Add("下方有反斜面!");
                if (w.HasDropGap) traits.Add("中间跨深谷!");
                traits.Add(w.LineOfSight ? "直视可见" : "视线有遮挡");
                if (w.NearbyHazards != null && w.NearbyHazards.Count > 0)
                {
                    traits.Add("附近危险:" + string.Join("/", w.NearbyHazards));
                }

                string safetyZh = w.Safety == "safe" ? "安全" : (w.Safety == "caution" ? "注意" : "高危");
                string tag = (w.Kind == "ledge" || w.Kind == "path") ? safetyZh : $"{w.Label}|{safetyZh}";
                sb.AppendLine($"  - {w.Id} [{tag}] {w.Direction}·{w.ElevationTrend}·{w.RangeBand} | {string.Join(",", traits)}");
            }
        }

        /// <summary>
        /// 将玩家锚点对齐到真实脚底/立足地面（避免使用 local.Center 胸口高度导致站平地却报告悬空）。
        /// </summary>
        private static Vector3 ResolveAnchorPos(Character local, Vector3 rawAnchorPos, string mode, int terrainMask)
        {
            if (mode != "player" || local == null)
                return rawAnchorPos;

            Vector3 center = rawAnchorPos;
            try { center = local.Center; } catch { }

            bool isGrounded = false;
            try { isGrounded = local.data != null && local.data.isGrounded; } catch { }

            if (Physics.Raycast(center + Vector3.up * 0.12f, Vector3.down, out RaycastHit footHit, 2.0f, terrainMask, QueryTriggerInteraction.Ignore))
            {
                float belowCenter = footHit.distance - 0.12f;
                if (isGrounded || belowCenter <= 1.25f)
                {
                    return footHit.point;
                }
            }

            return center - Vector3.up * 0.78f;
        }

        /// <summary>
        /// 对齐《PEAK》原生 CharacterStats.heightInMeters 的 1.6x 换算比例，使地形扫描海拔与 peak_status 完全一致。
        /// </summary>
        private static float ResolveGameAltitudeMeters(Character local, Vector3 anchorPos)
        {
            float scale = CharacterStats.unitsToMeters > 0.01f ? CharacterStats.unitsToMeters : DefaultPeakUnitsToMeters;

            try
            {
                if (local != null && local.refs != null && local.refs.stats != null && local.refs.stats.IsInitialized)
                {
                    float playerY = local.Center.y;
                    return local.refs.stats.heightInMeters + (anchorPos.y - playerY) * scale;
                }
            }
            catch { }

            return anchorPos.y * scale;
        }

        private static string SampleColumnToken(
            Vector3 colPos,
            Vector3 anchorPos,
            float? anchorCeilingY,
            int terrainMask,
            out char code)
        {
            float refY = anchorPos.y;

            float? colCeilingY = null;
            if (Physics.Raycast(new Vector3(colPos.x, refY + 0.55f, colPos.z), Vector3.up, out RaycastHit upHit, 22f, terrainMask, QueryTriggerInteraction.Ignore) &&
                upHit.normal.y < -0.25f)
            {
                colCeilingY = upHit.point.y;
            }

            Vector3 probeTop = new Vector3(colPos.x, refY + 22f, colPos.z);
            RaycastHit[] hits = Physics.RaycastAll(probeTop, Vector3.down, 46f, terrainMask, QueryTriggerInteraction.Ignore);
            if (hits == null || hits.Length == 0)
            {
                code = 'V';
                return "V";
            }

            Array.Sort(hits, (a, b) => a.point.y.CompareTo(b.point.y));

            bool hasChosen = false;
            RaycastHit chosen = default;
            bool hasSameDeck = false;
            RaycastHit bestSameDeck = default;
            bool hasLowestAbove = false;
            RaycastHit lowestAbove = default;

            Vector3 eyeFrom = anchorPos + Vector3.up * 0.9f;
            for (int i = 0; i < hits.Length; i++)
            {
                RaycastHit h = hits[i];
                if (colCeilingY.HasValue && h.point.y > colCeilingY.Value - 0.08f)
                    continue;

                if (anchorCeilingY.HasValue && h.point.y > anchorCeilingY.Value - 0.08f)
                {
                    Vector3 toSurface = (h.point + Vector3.up * 0.3f) - eyeFrom;
                    if (toSurface.magnitude > 0.6f &&
                        Physics.Raycast(eyeFrom, toSurface.normalized, out RaycastHit blockHit, toSurface.magnitude - 0.25f, terrainMask, QueryTriggerInteraction.Ignore) &&
                        blockHit.normal.y < -0.25f)
                    {
                        continue;
                    }
                }

                if (h.point.y <= refY + SameDeckStepUpLimit)
                {
                    bestSameDeck = h;
                    hasSameDeck = true;
                }
                else if (!hasLowestAbove)
                {
                    lowestAbove = h;
                    hasLowestAbove = true;
                }
            }

            if (hasSameDeck)
            {
                chosen = bestSameDeck;
                hasChosen = true;
            }
            else if (hasLowestAbove)
            {
                chosen = lowestAbove;
                hasChosen = true;
            }

            if (!hasChosen)
            {
                code = 'V';
                return "V";
            }

            float dy = chosen.point.y - refY;
            if (dy < -12f)
            {
                code = 'V';
                return "V";
            }

            float slope = Vector3.Angle(chosen.normal, Vector3.up);
            bool blockedAbove =
                (colCeilingY.HasValue && (colCeilingY.Value - chosen.point.y) < 1.45f) ||
                (dy > -2f && Physics.Raycast(chosen.point + Vector3.up * 0.25f, Vector3.up, 1.45f, terrainMask, QueryTriggerInteraction.Ignore));

            string dyTag = FormatGridElevationTag(dy);
            if (slope > OverhangMinSlopeDeg || blockedAbove)
            {
                code = 'O';
                return $"O{dyTag}";
            }
            if (slope <= StandableMaxSlopeDeg)
            {
                code = 'S';
                return $"S{dyTag}";
            }

            code = 'C';
            return $"C{dyTag}";
        }

        private static string FormatGridElevationTag(float dy)
        {
            if (dy >= 8.5f) return "++";
            if (dy >= 1.8f) return "+";
            if (dy <= -6.0f) return "--";
            if (dy <= -1.8f) return "-";
            return "=";
        }

        private static List<TerrainLedgeDto> ScanStandableLedgesAbove(
            Vector3 anchorPos,
            Vector3 eyeFrom,
            float? anchorCeilingY,
            Vector3 fwd,
            Vector3 right,
            int terrainMask,
            List<HazardSpot> hazards)
        {
            var ledges = new List<TerrainLedgeDto>();
            float[] azimuths = { -85f, -55f, -28f, 0f, 28f, 55f, 85f };
            float[] radii = { 3.0f, 5.8f, 9.0f, 12.8f, 17.2f };

            for (int a = 0; a < azimuths.Length; a++)
            {
                float az = azimuths[a];
                Vector3 dir = Quaternion.AngleAxis(az, Vector3.up) * fwd;

                for (int r = 0; r < radii.Length; r++)
                {
                    float dist = radii[r];
                    Vector3 sampleXZ = anchorPos + dir * dist;

                    float? colCeilingY = null;
                    if (Physics.Raycast(new Vector3(sampleXZ.x, anchorPos.y + 0.55f, sampleXZ.z), Vector3.up, out RaycastHit colCeilHit, 22f, terrainMask, QueryTriggerInteraction.Ignore) &&
                        colCeilHit.normal.y < -0.35f)
                    {
                        colCeilingY = colCeilHit.point.y;
                    }

                    Vector3 rayStart = new Vector3(sampleXZ.x, anchorPos.y + 23f, sampleXZ.z);
                    RaycastHit[] hits = Physics.RaycastAll(rayStart, Vector3.down, 22.5f, terrainMask, QueryTriggerInteraction.Ignore);
                    if (hits == null || hits.Length == 0) continue;

                    for (int h = 0; h < hits.Length; h++)
                    {
                        RaycastHit hit = hits[h];
                        float dy = hit.point.y - anchorPos.y;
                        if (dy < 1.5f || dy > 21.5f) continue;

                        if (colCeilingY.HasValue && hit.point.y > colCeilingY.Value - 0.1f)
                            continue;

                        float slope = Vector3.Angle(hit.normal, Vector3.up);
                        if (slope > StandableMaxSlopeDeg) continue;

                        if (Physics.Raycast(hit.point + Vector3.up * 0.2f, Vector3.up, 1.65f, terrainMask, QueryTriggerInteraction.Ignore))
                            continue;

                        Vector3 fromPlayer = anchorPos + Vector3.up * 1.1f;
                        Vector3 toBelowLedge = hit.point - Vector3.up * 0.35f;
                        bool hasOverhang = false;
                        Vector3 seg = toBelowLedge - fromPlayer;
                        if (seg.magnitude > 1.2f &&
                            Physics.Raycast(fromPlayer, seg.normalized, out RaycastHit midHit, seg.magnitude - 0.35f, terrainMask, QueryTriggerInteraction.Ignore))
                        {
                            if (anchorCeilingY.HasValue && hit.point.y > anchorCeilingY.Value + 0.2f && midHit.normal.y < -0.45f)
                                continue;
                            if (midHit.normal.y < -0.15f)
                                hasOverhang = true;
                        }

                        bool dup = false;
                        for (int k = 0; k < ledges.Count; k++)
                        {
                            Vector3 prev = new Vector3(ledges[k].Position.X, ledges[k].Position.Y, ledges[k].Position.Z);
                            if (Vector3.Distance(prev, hit.point) < 2.6f)
                            {
                                dup = true;
                                break;
                            }
                        }
                        if (dup) continue;

                        bool los = CheckLineOfSight(eyeFrom, hit.point + hit.normal * 0.45f + Vector3.up * 0.35f, terrainMask);
                        bool hasGap = CheckMidpointDropGap(anchorPos, hit.point, terrainMask);
                        List<string> nearHazards = FindHazardsNear(hit.point, hazards);

                        string difficulty = (dy <= 6.5f && !hasOverhang) ? "easy"
                            : ((dy <= 12.5f && !hasOverhang) ? "medium" : "hard");
                        string safety = EvaluateWaypointSafety(slope, hasOverhang, hasGap, nearHazards);

                        ledges.Add(new TerrainLedgeDto
                        {
                            Direction = FormatRelativeDirectionZh(hit.point - anchorPos, fwd, right),
                            HorizontalMeters = (float)Math.Round(dist, 1),
                            HeightGainMeters = (float)Math.Round(dy, 1),
                            SlopeDeg = (float)Math.Round(slope, 0),
                            HasOverhangBelow = hasOverhang,
                            LineOfSight = los,
                            HasDropGap = hasGap,
                            Difficulty = difficulty,
                            Safety = safety,
                            NearbyHazards = nearHazards,
                            Position = ToVec3(hit.point, 2),
                            Normal = ToVec3(hit.normal.normalized, 3)
                        });
                    }
                }
            }

            // 优先排序：安全无危险 & 无反斜面 & 直视可见优先，再按最实用爬升距离排序
            ledges.Sort((x, y) =>
            {
                int safeCmp = SafetyRank(x.Safety).CompareTo(SafetyRank(y.Safety));
                if (safeCmp != 0) return safeCmp;
                int ohCmp = x.HasOverhangBelow.CompareTo(y.HasOverhangBelow);
                if (ohCmp != 0) return ohCmp;
                int losCmp = y.LineOfSight.CompareTo(x.LineOfSight);
                if (losCmp != 0) return losCmp;
                float scoreX = Mathf.Abs(x.HeightGainMeters - 6.0f) + x.HorizontalMeters * 0.55f + x.SlopeDeg * 0.08f;
                float scoreY = Mathf.Abs(y.HeightGainMeters - 6.0f) + y.HorizontalMeters * 0.55f + y.SlopeDeg * 0.08f;
                return scoreX.CompareTo(scoreY);
            });

            if (ledges.Count > 6) ledges.RemoveRange(6, ledges.Count - 6);
            return ledges;
        }

        /// <summary>
        /// 扫描同层或缓坡绕行落脚点（覆盖左右 ±95°、高差 -3.8m ~ +1.6m），解决贴墙/横移绕行时没有可飞路点的问题。
        /// </summary>
        private static List<TerrainWaypointDto> ScanSafeDetourPaths(
            Vector3 anchorPos,
            Vector3 eyeFrom,
            float? anchorCeilingY,
            Vector3 fwd,
            Vector3 right,
            int terrainMask,
            List<HazardSpot> hazards,
            List<TerrainLedgeDto> existingLedges)
        {
            var paths = new List<TerrainWaypointDto>();
            float[] azimuths = { -95f, -65f, -35f, 0f, 35f, 65f, 95f };
            float[] radii = { 3.6f, 6.8f, 10.5f, 14.5f };

            for (int a = 0; a < azimuths.Length; a++)
            {
                Vector3 dir = Quaternion.AngleAxis(azimuths[a], Vector3.up) * fwd;

                for (int r = 0; r < radii.Length; r++)
                {
                    float dist = radii[r];
                    Vector3 sampleXZ = anchorPos + dir * dist;

                    Vector3 rayStart = new Vector3(sampleXZ.x, anchorPos.y + 4.2f, sampleXZ.z);
                    RaycastHit[] hits = Physics.RaycastAll(rayStart, Vector3.down, 9.2f, terrainMask, QueryTriggerInteraction.Ignore);
                    if (hits == null || hits.Length == 0) continue;

                    for (int h = 0; h < hits.Length; h++)
                    {
                        RaycastHit hit = hits[h];
                        float dy = hit.point.y - anchorPos.y;
                        if (dy < -3.8f || dy > 1.6f) continue;

                        if (anchorCeilingY.HasValue && hit.point.y > anchorCeilingY.Value - 0.1f)
                            continue;

                        float slope = Vector3.Angle(hit.normal, Vector3.up);
                        if (slope > StandableMaxSlopeDeg) continue;

                        // 上方足够人站立通过
                        if (Physics.Raycast(hit.point + Vector3.up * 0.2f, Vector3.up, 1.65f, terrainMask, QueryTriggerInteraction.Ignore))
                            continue;

                        // 去重（与已有高台及已有绕行点间隔 >= 2.8m）
                        bool dup = false;
                        for (int k = 0; k < existingLedges.Count; k++)
                        {
                            Vector3 lp = new Vector3(existingLedges[k].Position.X, existingLedges[k].Position.Y, existingLedges[k].Position.Z);
                            if (Vector3.Distance(lp, hit.point) < 2.6f) { dup = true; break; }
                        }
                        if (dup) continue;

                        for (int k = 0; k < paths.Count; k++)
                        {
                            Vector3 pp = new Vector3(paths[k].Position.X, paths[k].Position.Y, paths[k].Position.Z);
                            if (Vector3.Distance(pp, hit.point) < 2.8f) { dup = true; break; }
                        }
                        if (dup) continue;

                        bool los = CheckLineOfSight(eyeFrom, hit.point + hit.normal * 0.45f + Vector3.up * 0.35f, terrainMask);
                        bool hasGap = CheckMidpointDropGap(anchorPos, hit.point, terrainMask);
                        List<string> nearHazards = FindHazardsNear(hit.point, hazards);
                        string safety = EvaluateWaypointSafety(slope, hasOverhang: false, hasGap: hasGap, nearHazards: nearHazards);

                        paths.Add(new TerrainWaypointDto
                        {
                            Kind = "path",
                            Label = "绕行落脚点",
                            Direction = FormatRelativeDirectionZh(hit.point - anchorPos, fwd, right),
                            RangeBand = ClassifyRangeBand(dist),
                            ElevationTrend = ClassifyElevationTrend(dy),
                            Safety = safety,
                            HorizontalMeters = (float)Math.Round(dist, 1),
                            HeightGainMeters = (float)Math.Round(dy, 1),
                            SlopeDeg = (float)Math.Round(slope, 0),
                            HasOverhangBelow = false,
                            LineOfSight = los,
                            HasDropGap = hasGap,
                            NearbyHazards = nearHazards,
                            Position = ToVec3(hit.point, 2),
                            Normal = ToVec3(hit.normal.normalized, 3)
                        });
                    }
                }
            }

            paths.Sort((x, y) =>
            {
                int safeCmp = SafetyRank(x.Safety).CompareTo(SafetyRank(y.Safety));
                if (safeCmp != 0) return safeCmp;
                int gapCmp = x.HasDropGap.CompareTo(y.HasDropGap);
                if (gapCmp != 0) return gapCmp;
                int losCmp = y.LineOfSight.CompareTo(x.LineOfSight);
                if (losCmp != 0) return losCmp;
                float scoreX = Mathf.Abs(x.HorizontalMeters - 6.8f) + x.SlopeDeg * 0.1f + Mathf.Abs(x.HeightGainMeters) * 0.5f;
                float scoreY = Mathf.Abs(y.HorizontalMeters - 6.8f) + y.SlopeDeg * 0.1f + Mathf.Abs(y.HeightGainMeters) * 0.5f;
                return scoreX.CompareTo(scoreY);
            });

            if (paths.Count > 5) paths.RemoveRange(5, paths.Count - 5);
            return paths;
        }

        private static List<HazardSpot> CollectNearbyHazards(Vector3 anchorPos, float maxRadius)
        {
            var list = new List<HazardSpot>();
            float sqrMax = maxRadius * maxRadius;

            // 1) 蜂巢：直接读原版静态注册表 Beehive.ALL_BEEHIVES
            try
            {
                var hives = Beehive.ALL_BEEHIVES;
                if (hives != null)
                {
                    for (int i = 0; i < hives.Count; i++)
                    {
                        Beehive bh = hives[i];
                        if (bh == null || !bh.gameObject.activeInHierarchy) continue;
                        if ((bh.transform.position - anchorPos).sqrMagnitude <= sqrMax)
                            list.Add(new HazardSpot { Position = bh.transform.position, Label = "蜂巢" });
                    }
                }
            }
            catch { }

            // 2) 侦察长：直接读原版 Scoutmaster.GetPrimaryScoutmaster
            try
            {
                if (Scoutmaster.GetPrimaryScoutmaster(out Scoutmaster sm) && sm != null && sm.gameObject.activeInHierarchy)
                {
                    if ((sm.transform.position - anchorPos).sqrMagnitude <= sqrMax * 2.25f)
                        list.Add(new HazardSpot { Position = sm.transform.position, Label = "侦察长" });
                }
            }
            catch { }

            // 3) 毒蝎与仙人球物品：直接遍历原版静态 Item.ALL_ITEMS（零全场景 FindObjectsByType）
            try
            {
                var items = Item.ALL_ITEMS;
                if (items != null)
                {
                    for (int i = 0; i < items.Count; i++)
                    {
                        Item it = items[i];
                        if (it == null || !it.gameObject.activeInHierarchy) continue;
                        if ((it.transform.position - anchorPos).sqrMagnitude > sqrMax) continue;
                        if (it.TryGetComponent<Scorpion>(out _))
                        {
                            list.Add(new HazardSpot { Position = it.transform.position, Label = "毒蝎" });
                        }
                        else if (it.TryGetComponent<StickyCactus>(out _))
                        {
                            list.Add(new HazardSpot { Position = it.transform.position, Label = "仙人球" });
                        }
                    }
                }
            }
            catch { }

            // 4) 野生仙人球：直接读原版 FakeItemManager.Instance.allFakeItems
            try
            {
                FakeItemManager fim = FakeItemManager.Instance;
                var fakeItems = fim != null && FakeItemManagerAllItemsField != null
                    ? FakeItemManagerAllItemsField.GetValue(fim) as IReadOnlyList<FakeItem>
                    : null;
                if (fakeItems != null)
                {
                    for (int i = 0; i < fakeItems.Count; i++)
                    {
                        FakeItem fi = fakeItems[i];
                        if (fi == null || fi.pickedUp || !fi.gameObject.activeInHierarchy) continue;
                        if ((fi.transform.position - anchorPos).sqrMagnitude > sqrMax) continue;
                        if (fi is FakeItemSticky || fi.TryGetComponent<FakeItemSticky>(out _))
                            list.Add(new HazardSpot { Position = fi.transform.position, Label = "仙人球" });
                    }
                }
            }
            catch { }

            return list;
        }

        private static List<string> FindHazardsNear(Vector3 point, List<HazardSpot> hazards)
        {
            if (hazards == null || hazards.Count == 0) return null;
            List<string> found = null;
            float sqrLim = HazardInfluenceRadiusMeters * HazardInfluenceRadiusMeters;
            for (int i = 0; i < hazards.Count; i++)
            {
                if ((hazards[i].Position - point).sqrMagnitude <= sqrLim)
                {
                    if (found == null) found = new List<string>();
                    if (!found.Contains(hazards[i].Label)) found.Add(hazards[i].Label);
                }
            }
            return found;
        }

        private static bool CheckLineOfSight(Vector3 eyeFrom, Vector3 targetPos, int terrainMask)
        {
            Vector3 seg = targetPos - eyeFrom;
            float dist = seg.magnitude;
            if (dist < 0.6f) return true;
            return !Physics.Raycast(eyeFrom, seg / dist, dist - 0.35f, terrainMask, QueryTriggerInteraction.Ignore);
        }

        private static bool CheckMidpointDropGap(Vector3 anchorPos, Vector3 targetPos, int terrainMask)
        {
            float horiz = new Vector2(targetPos.x - anchorPos.x, targetPos.z - anchorPos.z).magnitude;
            if (horiz < 3.2f) return false;

            Vector3 mid = Vector3.Lerp(anchorPos, targetPos, 0.5f);
            float probeStartY = Mathf.Max(anchorPos.y, targetPos.y) + 1.5f;
            float floorMinY = Mathf.Min(anchorPos.y, targetPos.y) - 6.0f;
            if (Physics.Raycast(new Vector3(mid.x, probeStartY, mid.z), Vector3.down, out RaycastHit hit, (probeStartY - floorMinY) + 1.0f, terrainMask, QueryTriggerInteraction.Ignore))
            {
                return hit.point.y < floorMinY;
            }
            return true;
        }

        private static string EvaluateWaypointSafety(float slopeDeg, bool hasOverhang, bool hasGap, List<string> nearHazards)
        {
            bool hasHazard = nearHazards != null && nearHazards.Count > 0;
            if (hasHazard && (hasOverhang || hasGap)) return "risky";
            if (hasOverhang || hasHazard) return "caution";
            if (hasGap || slopeDeg > 38f) return "caution";
            return "safe";
        }

        private static int SafetyRank(string safety)
        {
            if (safety == "safe") return 0;
            if (safety == "caution") return 1;
            return 2;
        }

        private static List<TerrainLandmarkDto> ScanNearbyLandmarks(
            Vector3 anchorPos,
            Vector3 fwd,
            Vector3 right,
            float maxRadius,
            int terrainMask,
            List<HazardSpot> precollectedHazards)
        {
            var list = new List<TerrainLandmarkDto>();
            float sqrMax = maxRadius * maxRadius;

            // 1. 篝火（优先读原版 MapHandler.CurrentCampfire / PreviousCampfire，零全场景扫描）
            try
            {
                Campfire curCf = MapHandler.Exists ? MapHandler.CurrentCampfire : null;
                Campfire prevCf = MapHandler.Exists ? MapHandler.PreviousCampfire : null;
                Campfire[] campfires = (curCf != null || prevCf != null)
                    ? new[] { curCf, prevCf }
                    : UnityEngine.Object.FindObjectsByType<Campfire>(FindObjectsSortMode.None);
                for (int i = 0; i < campfires.Length; i++)
                {
                    Campfire cf = campfires[i];
                    if (cf == null || !cf.gameObject.activeInHierarchy) continue;
                    if (i > 0 && campfires[0] == cf) continue;
                    Vector3 d = cf.transform.position - anchorPos;
                    if (d.sqrMagnitude > sqrMax) continue;
                    string st = cf.state.ToString().ToLowerInvariant();
                    AddLandmark(list, "campfire", "Campfire", st, cf.transform.position, d, fwd, right, terrainMask);
                }
            }
            catch { }

            // 2. 已部署绳索（Rope）
            try
            {
                var ropes = UnityEngine.Object.FindObjectsByType<Rope>(FindObjectsSortMode.None);
                for (int i = 0; i < ropes.Length; i++)
                {
                    Rope rp = ropes[i];
                    if (rp == null || !rp.gameObject.activeInHierarchy) continue;
                    Vector3 d = rp.transform.position - anchorPos;
                    if (d.sqrMagnitude > sqrMax) continue;
                    string detail = rp.antigrav ? "antigrav" : $"segs~{rp.Segments:0}";
                    AddLandmark(list, "rope", "Climbable Rope", detail, rp.transform.position, d, fwd, right, terrainMask);
                }
            }
            catch { }

            // 3. 藤蔓 / 魔豆茎（JungleVine）
            try
            {
                var vines = UnityEngine.Object.FindObjectsByType<JungleVine>(FindObjectsSortMode.None);
                for (int i = 0; i < vines.Length; i++)
                {
                    JungleVine v = vines[i];
                    if (v == null || !v.gameObject.activeInHierarchy) continue;
                    Vector3 d = v.transform.position - anchorPos;
                    if (d.sqrMagnitude > sqrMax) continue;
                    AddLandmark(list, "vine", "Vine Bridge", "", v.transform.position, d, fwd, right, terrainMask);
                }
            }
            catch { }

            // 4. 已钉入岩钉 / 攀爬挂点（ClimbHandle，排除伴侣临时抓手）
            try
            {
                var handles = UnityEngine.Object.FindObjectsByType<ClimbHandle>(FindObjectsSortMode.None);
                for (int i = 0; i < handles.Length; i++)
                {
                    ClimbHandle p = handles[i];
                    if (p == null || !p.gameObject.activeInHierarchy || p.GetComponent<CompanionGripTag>() != null) continue;
                    Vector3 d = p.transform.position - anchorPos;
                    if (d.sqrMagnitude > sqrMax) continue;
                    AddLandmark(list, "piton", "Piton / Handle", "", p.transform.position, d, fwd, right, terrainMask);
                }
            }
            catch { }

            // 5. 未开启补给行李箱（直接读原版静态 Luggage.ALL_LUGGAGE）
            try
            {
                var luggages = Luggage.ALL_LUGGAGE;
                if (luggages != null)
                {
                    for (int i = 0; i < luggages.Count; i++)
                    {
                        Luggage lg = luggages[i];
                        if (lg == null || !lg.gameObject.activeInHierarchy) continue;
                        if (LuggageStateField != null)
                        {
                            object stVal = LuggageStateField.GetValue(lg);
                            if (stVal != null && !string.Equals(stVal.ToString(), "Closed", StringComparison.OrdinalIgnoreCase))
                                continue;
                        }
                        Vector3 d = lg.transform.position - anchorPos;
                        if (d.sqrMagnitude > sqrMax) continue;
                        string lbl = !string.IsNullOrWhiteSpace(lg.displayName) ? lg.displayName : "Supply Luggage";
                        AddLandmark(list, "luggage", lbl, "closed", lg.transform.position, d, fwd, right, terrainMask);
                    }
                }
            }
            catch { }

            // 6. 直接复用 CollectNearbyHazards 已采集的蜂巢 / 毒蝎 / 侦察长（零重复全场景扫描）
            if (precollectedHazards != null)
            {
                for (int i = 0; i < precollectedHazards.Count; i++)
                {
                    HazardSpot hz = precollectedHazards[i];
                    Vector3 d = hz.Position - anchorPos;
                    if (hz.Label == "蜂巢" && d.sqrMagnitude <= sqrMax)
                    {
                        AddLandmark(list, "hazard", "Beehive", "bees", hz.Position, d, fwd, right, terrainMask);
                    }
                    else if (hz.Label == "毒蝎" && d.sqrMagnitude <= sqrMax)
                    {
                        AddLandmark(list, "hazard", "Scorpion", "venom", hz.Position, d, fwd, right, terrainMask);
                    }
                    else if (hz.Label == "侦察长" && d.sqrMagnitude <= sqrMax * 2.25f)
                    {
                        AddLandmark(list, "hazard", "Scoutmaster", "HOSTILE", hz.Position, d, fwd, right, terrainMask);
                    }
                }
            }

            list.Sort((a, b) => a.DistanceMeters.CompareTo(b.DistanceMeters));
            if (list.Count > 12) list.RemoveRange(12, list.Count - 12);
            return list;
        }

        private static void AddLandmark(
            List<TerrainLandmarkDto> list,
            string kind,
            string label,
            string detail,
            Vector3 worldPos,
            Vector3 delta,
            Vector3 fwd,
            Vector3 right,
            int terrainMask)
        {
            Vector3 surfacePos = worldPos;
            Vector3 surfaceNorm = Vector3.up;
            if (Physics.Raycast(worldPos + Vector3.up * 0.5f, Vector3.down, out RaycastHit downHit, 2.2f, terrainMask, QueryTriggerInteraction.Ignore))
            {
                surfacePos = downHit.point;
                surfaceNorm = downHit.normal.sqrMagnitude > 0.001f ? downHit.normal.normalized : Vector3.up;
            }

            list.Add(new TerrainLandmarkDto
            {
                Kind = kind,
                Label = label,
                Detail = detail ?? string.Empty,
                Direction = FormatRelativeDirectionZh(delta, fwd, right),
                DistanceMeters = (float)Math.Round(delta.magnitude, 1),
                DeltaY = (float)Math.Round(delta.y, 1),
                Position = ToVec3(surfacePos, 2),
                Normal = ToVec3(surfaceNorm, 3)
            });
        }

        private static string FormatLandmarkShortLabel(TerrainLandmarkDto lm)
        {
            switch ((lm.Kind ?? string.Empty).ToLowerInvariant())
            {
                case "campfire":
                    return string.Equals(lm.Detail, "lit", StringComparison.OrdinalIgnoreCase) ? "已点燃篝火" : "篝火";
                case "rope":
                    return lm.Detail == "antigrav" ? "反重力绳索" : "可爬绳索";
                case "vine":
                    return "藤蔓桥";
                case "piton":
                    return "攀爬岩钉";
                case "luggage":
                    return "未开行李箱";
                case "hazard":
                    if (lm.Label == "Beehive") return "蜂巢";
                    if (lm.Label == "Scorpion") return "毒蝎";
                    if (lm.Label == "Scoutmaster") return "侦察长(敌对)";
                    return lm.Label;
                default:
                    return lm.Label;
            }
        }

        private static string ClassifyRangeBand(float distMeters)
        {
            if (distMeters <= 6.0f) return "近";
            if (distMeters <= 13.0f) return "中";
            return "远";
        }

        private static string ClassifyElevationTrend(float dy)
        {
            if (dy >= 11.0f) return "很高";
            if (dy >= 5.2f) return "高处";
            if (dy >= 1.3f) return "略高";
            if (dy <= -4.5f) return "较低";
            if (dy <= -1.3f) return "略低";
            return "平齐";
        }

        public static string FormatRelativeDirectionZh(Vector3 delta, Vector3 fwd, Vector3 right)
        {
            Vector3 flat = new Vector3(delta.x, 0f, delta.z);
            if (flat.sqrMagnitude < 0.04f)
                return delta.y >= 0f ? "正上方" : "正下方";

            flat.Normalize();
            float fDot = Vector3.Dot(flat, fwd);
            float rDot = Vector3.Dot(flat, right);
            float angleDeg = Mathf.Atan2(rDot, fDot) * Mathf.Rad2Deg;

            float absA = Mathf.Abs(angleDeg);
            if (absA <= 18f) return "正前方";
            if (absA >= 162f) return "正后方";
            string side = angleDeg > 0f ? "右" : "左";
            if (absA < 68f) return $"{side}前方";
            if (absA <= 112f) return $"{side}侧";
            return $"{side}后方";
        }

        private static Vec3Dto ToVec3(Vector3 v, int decimals)
        {
            return new Vec3Dto
            {
                X = (float)Math.Round(v.x, decimals),
                Y = (float)Math.Round(v.y, decimals),
                Z = (float)Math.Round(v.z, decimals)
            };
        }

        private static int GetTerrainMask()
        {
            try { return HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap); }
            catch { return Physics.DefaultRaycastLayers; }
        }

        /// <summary>
        /// 基于原生攀爬物理极限（ClimbReachAssessment）的动态真实岩台探测（< 0.25ms，纯 Physics 射线 + 原版静态危险表）：
        /// - 将「伴侣提前上台守候半径（由玩家当前真实体力/天阶/岩面极限 + 4m 拉手增幅决定）」与「原生 4.0m 触发抓取半径」解耦；
        /// - 严守反空中电梯红线：必须存在坡度 <= 50°、头顶净空 >= 1.55m、无顶棚阻断且避开近身危险源的真实可站立岩台；
        /// - 优先挑选处于「接近极限、差临门一脚」黄金区间的岩台，避开一跳就能上的低坎浪费冷却。
        /// </summary>
        public static bool TryFindNearbyHelpingLedge(
            Character local,
            Vector3? preferredPos,
            ClimbReachAssessment reach,
            bool strictAntiWaste,
            out HelpingLedgeCandidate best,
            out string rejectReason)
        {
            best = default;
            rejectReason = string.Empty;
            if (local == null || local.data == null)
            {
                rejectReason = "角色状态不可用。";
                return false;
            }

            int terrainMask = GetTerrainMask();
            Vector3 playerCenter = local.Center;
            Vector3 playerHead = local.Head;
            Vector3 fwd = local.data.lookDirection_Flat;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
            else fwd.Normalize();
            Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;

            float minSurfaceY = playerCenter.y + (strictAntiWaste ? Mathf.Max(0.65f, reach.PreferredMinHeightMeters) : 0.48f);
            float maxHeightCap = Mathf.Clamp(reach.EffectiveLedgeCapMeters > 0.1f ? reach.EffectiveLedgeCapMeters : reach.MaxAssistedHeightMeters, 3.8f, 9.8f);
            float maxSurfaceY = playerCenter.y + maxHeightCap;
            float horizCap = Mathf.Clamp(reach.MaxHorizontalReachMeters, 4.0f, 7.6f);
            float preferredHorizCap = Mathf.Max(horizCap, 8.2f);

            // 仅在玩家头顶 <= 2.3m 存在真正宽大顶棚（中心 + 左右至少 2 根均撞向低顶棚）时才封顶，
            // 防止站在陡壁脚下被壁面小凸岩误判为顶棚而把上方 5-7m 真实崖顶全部滤掉！
            float? playerCeilingY = null;
            int ceilHits = 0;
            float lowestCeilY = float.MaxValue;
            Vector3[] ceilOffsets = { Vector3.zero, right * 0.42f, -right * 0.42f };
            for (int c = 0; c < ceilOffsets.Length; c++)
            {
                if (Physics.Raycast(playerHead + Vector3.up * 0.12f + ceilOffsets[c], Vector3.up, out RaycastHit chHit, 2.3f, terrainMask, QueryTriggerInteraction.Ignore) &&
                    chHit.normal.y < -0.58f)
                {
                    ceilHits++;
                    if (chHit.point.y < lowestCeilY) lowestCeilY = chHit.point.y;
                }
            }
            if (ceilHits >= 2)
            {
                playerCeilingY = lowestCeilY;
            }

            List<HazardSpot> hazards = CollectNearbyHazards(playerCenter, Mathf.Max(14.0f, horizCap + 6.0f));
            float lipMaxSlope = StandableMaxSlopeDeg + 4f; // 崖沿轻微倒角宽容至 54°，仍严格拒绝不可站陡壁

            bool EvaluateColumn(
                Vector3 sampleXZ,
                float columnHorizCap,
                float columnMinSurfaceY,
                float preferredBonus,
                ref bool foundAny,
                ref float bestScore,
                ref HelpingLedgeCandidate winner,
                out string colReject)
            {
                colReject = string.Empty;
                Vector3 flatDelta = new Vector3(sampleXZ.x - playerCenter.x, 0f, sampleXZ.z - playerCenter.z);
                float horizDist = flatDelta.magnitude;
                if (horizDist < 0.30f || horizDist > columnHorizCap)
                {
                    colReject = $"水平距离 {horizDist:F1}m 超出当前可攀爬范围（上限 {columnHorizCap:F1}m）";
                    return false;
                }

                float rayTopY = maxSurfaceY + 1.4f;
                float rayLen = (rayTopY - columnMinSurfaceY) + 0.6f;
                if (rayLen <= 0.2f) return false;

                RaycastHit[] hits = Physics.RaycastAll(
                    new Vector3(sampleXZ.x, rayTopY, sampleXZ.z),
                    Vector3.down,
                    rayLen,
                    terrainMask,
                    QueryTriggerInteraction.Ignore);
                if (hits == null || hits.Length == 0)
                {
                    colReject = "该位置未检测到可站立岩台表面";
                    return false;
                }

                bool improved = false;
                for (int i = 0; i < hits.Length; i++)
                {
                    RaycastHit hit = hits[i];
                    float dyCenter = hit.point.y - playerCenter.y;
                    if (hit.point.y < columnMinSurfaceY || dyCenter > maxHeightCap) continue;
                    if (playerCeilingY.HasValue && hit.point.y > playerCeilingY.Value - 0.15f) continue;

                    float slope = Vector3.Angle(hit.normal, Vector3.up);
                    if (slope > lipMaxSlope) continue;

                    // 确认台面上方有足够人站立的净空（杜绝夹缝/反斜面假台）
                    if (Physics.Raycast(hit.point + Vector3.up * 0.18f, Vector3.up, 1.55f, terrainMask, QueryTriggerInteraction.Ignore))
                        continue;

                    // 避开直接落在蜂巢/毒蝎/仙人球/侦察长正上方的危险岩台
                    bool dangerous = false;
                    for (int h = 0; h < hazards.Count; h++)
                    {
                        if ((hazards[h].Position - hit.point).sqrMagnitude <= 2.4f * 2.4f)
                        {
                            dangerous = true;
                            break;
                        }
                    }
                    if (dangerous) continue;

                    Vector3 toPlayerFlat = new Vector3(playerCenter.x - hit.point.x, 0f, playerCenter.z - hit.point.z);
                    if (toPlayerFlat.sqrMagnitude > 0.001f) toPlayerFlat.Normalize();
                    else toPlayerFlat = -fwd;

                    // 统一经 TerrainClearanceHelper 外推，确保伴侣悬停位与光手 100% 落在崖沿外侧空气中绝不埋进凸岩
                    Vector3 rawHoverPos = hit.point + toPlayerFlat * 0.34f + Vector3.up * 0.64f;
                    Vector3 hoverPos = TerrainClearanceHelper.PushOutOfTerrain(
                        rawHoverPos,
                        safeAirOrigin: hit.point + Vector3.up * 1.15f,
                        preferredOutNormal: (toPlayerFlat + Vector3.up * 0.45f).normalized,
                        clearanceRadius: 0.26f,
                        terrainMask: terrainMask);

                    // 硬防穿墙门禁：严禁选到隔着实心山体、玩家根本看不见的墙后/山体内部暗台！
                    bool visibleFromClimbSide = TerrainClearanceHelper.HasClimbSideVisibility(
                        playerHead,
                        outFromWallHint: toPlayerFlat,
                        targetHoverPos: hoverPos,
                        terrainMask: terrainMask);
                    if (!visibleFromClimbSide)
                    {
                        continue;
                    }

                    bool directEyeLos = TerrainClearanceHelper.IsSegmentUnobstructed(
                        playerHead + Vector3.up * 0.08f,
                        hoverPos,
                        terrainMask);

                    float forwardDot = Vector3.Dot(flatDelta.normalized, fwd);
                    float regSolo = reach.RegularSoloClimbHeightMeters > 0.1f ? reach.RegularSoloClimbHeightMeters : reach.SoloClimbHeightMeters;
                    bool isSweetSpot = dyCenter >= Mathf.Max(reach.PreferredMinHeightMeters, regSolo * 0.72f) && dyCenter <= maxHeightCap;
                    bool isTrivialLow = dyCenter < reach.PreferredMinHeightMeters;

                    float sweetBonus = isSweetSpot
                        ? 3.4f - Mathf.Abs(dyCenter - reach.SweetSpotHeightMeters) * 0.42f
                        : -Mathf.Abs(dyCenter - reach.SweetSpotHeightMeters) * 0.50f;
                    float lowPenalty = (isTrivialLow && preferredBonus <= 0.1f) ? -5.8f : 0f;

                    float score =
                        preferredBonus +
                        forwardDot * 3.8f +
                        sweetBonus +
                        lowPenalty +
                        (directEyeLos ? 2.0f : 0.4f) -
                        horizDist * 0.36f -
                        slope * 0.025f;

                    if (!foundAny || score > bestScore)
                    {
                        Vector3 grabPos = hit.point + Vector3.up * 1.05f;
                        Vector3 rawHandPos = hit.point + toPlayerFlat * 0.42f + Vector3.up * 0.30f;
                        Vector3 handPos = TerrainClearanceHelper.PushOutOfTerrain(
                            rawHandPos,
                            safeAirOrigin: hoverPos,
                            preferredOutNormal: toPlayerFlat,
                            clearanceRadius: 0.18f,
                            terrainMask: terrainMask);
                        winner = new HelpingLedgeCandidate
                        {
                            SurfacePos = hit.point,
                            SurfaceNormal = hit.normal.sqrMagnitude > 0.001f ? hit.normal.normalized : Vector3.up,
                            CompanionHoverPos = hoverPos,
                            GrabPointPos = grabPos,
                            HandVisualPos = handPos,
                            HeightAboveCenter = (float)Math.Round(dyCenter, 2),
                            HorizontalMeters = (float)Math.Round(horizDist, 2),
                            SlopeDeg = (float)Math.Round(slope, 0),
                            Direction = FormatRelativeDirectionZh(hit.point - playerCenter, fwd, right)
                        };
                        foundAny = true;
                        bestScore = score;
                        improved = true;
                    }
                }
                if (!improved && string.IsNullOrEmpty(colReject))
                {
                    colReject = "该位置在可见攀爬侧无符合坡度/净空条件的岩台（或被山体遮挡）。";
                }
                return improved;
            }

            bool found = false;
            float topScore = float.NegativeInfinity;
            HelpingLedgeCandidate chosen = default;

            if (preferredPos.HasValue)
            {
                float prefDy = preferredPos.Value.y - playerCenter.y;
                if (prefDy > maxHeightCap + 0.35f)
                {
                    bool cappedByScoutDistance = reach.MaxAssistedHeightMeters > maxHeightCap + 0.25f;
                    rejectReason = cappedByScoutDistance
                        ? $"指定岩台高出约 {prefDy:F1}m，超出单次守台上限 {maxHeightCap:F1}m（玩家当前常规可爬约 {reach.RegularSoloClimbHeightMeters:F1}m、总可爬约 {reach.SoloClimbHeightMeters:F1}m，含拉一把可达约 {reach.MaxAssistedHeightMeters:F1}m）。"
                        : $"指定岩台高出约 {prefDy:F1}m，超出物理可达上限（玩家当前常规可爬约 {reach.RegularSoloClimbHeightMeters:F1}m、总可爬约 {reach.SoloClimbHeightMeters:F1}m，含拉一把可达约 {reach.MaxAssistedHeightMeters:F1}m）。";
                    return false;
                }

                EvaluateColumn(
                    preferredPos.Value,
                    preferredHorizCap,
                    playerCenter.y + 0.45f,
                    preferredBonus: 8.0f,
                    ref found,
                    ref topScore,
                    ref chosen,
                    out string prefErr);
                if (found)
                {
                    best = chosen;
                    return true;
                }

                // 若指定坐标点稍偏台沿，围绕其 1.1m 微调采样 4 个邻点再复核一次
                Vector3[] nudges =
                {
                    Vector3.forward * 0.9f,
                    Vector3.back * 0.9f,
                    Vector3.left * 0.9f,
                    Vector3.right * 0.9f
                };
                for (int n = 0; n < nudges.Length; n++)
                {
                    EvaluateColumn(
                        preferredPos.Value + nudges[n],
                        preferredHorizCap,
                        playerCenter.y + 0.45f,
                        preferredBonus: 6.0f,
                        ref found,
                        ref topScore,
                        ref chosen,
                        out _);
                }
                if (found)
                {
                    best = chosen;
                    return true;
                }

                rejectReason = string.IsNullOrEmpty(prefErr)
                    ? $"指定岩台不可见或不符合站立条件（单次守台上限 {maxHeightCap:F1}m）。"
                    : prefErr;
                return false;
            }

            float[] radii = { 0.65f, 1.25f, 1.90f, 2.65f, 3.50f, 4.45f, 5.50f, 6.65f };
            float[] azimuths = { 0f, -15f, 15f, -32f, 32f, -55f, 55f, -82f, 82f };

            for (int a = 0; a < azimuths.Length; a++)
            {
                Vector3 dir = Quaternion.AngleAxis(azimuths[a], Vector3.up) * fwd;
                for (int r = 0; r < radii.Length; r++)
                {
                    if (radii[r] > horizCap) continue;
                    Vector3 sampleXZ = playerCenter + dir * radii[r];
                    EvaluateColumn(sampleXZ, horizCap, minSurfaceY, preferredBonus: 0f, ref found, ref topScore, ref chosen, out _);
                }
            }

            if (found)
            {
                best = chosen;
                return true;
            }

            rejectReason =
                $"单次守台上限内未探测到可见可站立岩台（玩家当前常规可爬约 {reach.RegularSoloClimbHeightMeters:F1}m、总可爬约 {reach.SoloClimbHeightMeters:F1}m，含拉一把可达约 {reach.MaxAssistedHeightMeters:F1}m，单次守台上限 {maxHeightCap:F1}m）。";
            return false;
        }
    }
}
