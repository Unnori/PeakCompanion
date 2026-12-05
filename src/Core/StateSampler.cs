using System;
using System.Collections.Generic;
using BepInEx.Logging;
using Photon.Pun;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PeakCompanion.Core
{
    /// <summary>
    /// 基于已核对的 PEAK Assembly-CSharp.dll 符号采集玩家/队友/关卡状态，并输出关键边沿事件。
    /// 所有访问均做空引用保护与异常捕获，确保任何缺失字段都不会影响游戏主循环。
    /// </summary>
    public sealed class StateSampler
    {
        private readonly ManualLogSource _log;

        private bool _hasPrev;
        private bool _prevInGame;
        private bool _prevInEndScreen;
        private bool _prevFalling;
        private bool _prevPassedOut;
        private bool _prevDead;
        private bool _prevLowStamina;
        private bool _prevHighAffliction;
        private string _prevSegment = "Unknown";
        private int _lastMilestoneBucket;
        private bool _wasClimbingLowStamina;
        private float _prevInjury;
        private float _prevPoison;
        private float _prevThorns;
        private float _prevSpores;
        private float _prevHot;
        private float _prevCold;

        // 晕倒首帧稳定观察期与中途恶化升级提醒（过滤倒地前瞬间残影与丢包即醒假晕倒）
        private bool _pendingPassedOutEmit;
        private float _pendingPassedOutEmitAt;
        private bool _passedOutEdgeEmittedThisCollapse;
        private float _collapseStartTempSum;
        private float _collapseWorseningSince = -1f;
        private bool _worseningAlertSentThisCollapse;

        private readonly Dictionary<int, bool> _prevTeammateDown = new Dictionary<int, bool>();
        private readonly Dictionary<int, bool> _prevTeammateDead = new Dictionary<int, bool>();

        public GameStateSnapshot LastSnapshot { get; private set; }

        public StateSampler(ManualLogSource log)
        {
            _log = log;
        }

        public GameStateSnapshot Capture(CompanionStateDto companionState, out List<StateEdgeEvent> edges, bool detectEdges = true)
        {
            edges = new List<StateEdgeEvent>();
            var snap = new GameStateSnapshot
            {
                Companion = companionState ?? new CompanionStateDto()
            };

            try
            {
                Scene activeScene = SceneManager.GetActiveScene();
                snap.Scene = activeScene.IsValid() ? activeScene.name : string.Empty;
            }
            catch { }

            FillMultiplayer(snap.Multiplayer);
            FillMapInfo(snap);

            Character local = TryGetLocalCharacter();
            if (local == null || local.data == null)
            {
                snap.InGame = false;
                snap.Player = null;
                LastSnapshot = snap;
                if (detectEdges) ResetInGameEdgeState();
                return snap;
            }

            snap.InGame = true;
            try { snap.InAirport = local.inAirport; } catch { }
            snap.InEndScreen = IsEndScreenOrRunEnded(local, out string endDetail);
            snap.EndScreenReason = endDetail ?? string.Empty;
            snap.Player = ReadPlayerState(local, snap.Multiplayer.ActorNumber);
            ReadTeammates(local, snap.Teammates);

            if (detectEdges)
            {
                DetectEdges(snap, edges);
            }
            LastSnapshot = snap;
            return snap;
        }

        /// <summary>
        /// 检测本局是否已结束并进入结算/等待确认界面（全面覆盖：
        /// 1) 全员阵亡结算页与全灭过渡横幅；
        /// 2) 全员登顶直升机后的结算页与 WaitingForPlayersUI 确认页；
        /// 3) 单人/全队无人存活的即刻判负阶段；
        /// 注意：本地无结算登机过场调试预览期间不误判为结算页）。
        /// </summary>
        public static bool IsEndScreenOrRunEnded(Character local, out string detail)
        {
            detail = string.Empty;

            if (CutsceneCompanionDirector.Instance != null && CutsceneCompanionDirector.Instance.IsDebugPreviewActive)
            {
                return false;
            }

            try
            {
                EndScreen es = EndScreen.instance;
                if (es == null && GUIManager.instance != null)
                {
                    es = GUIManager.instance.endScreen;
                }

                if (es != null)
                {
                    bool waitingUiOpen = es.WaitingForPlayersUI != null && es.WaitingForPlayersUI.gameObject.activeInHierarchy;
                    bool endOpen = es.isOpen ||
                                   waitingUiOpen ||
                                   (es.gameObject.activeInHierarchy && (es.canvasGroup == null || es.canvasGroup.alpha > 0.05f));
                    if (endOpen)
                    {
                        if (waitingUiOpen)
                        {
                            detail = "登机/结算确认页（等待玩家点击确认）";
                        }
                        else if (es.deadBanner != null && es.deadBanner.activeInHierarchy)
                        {
                            detail = "全员阵亡结算页";
                        }
                        else if ((es.peakBanner != null && es.peakBanner.activeInHierarchy) ||
                                 (es.miniWinBanner != null && es.miniWinBanner.activeInHierarchy) ||
                                 (es.yourFriendsWonBanner != null && es.yourFriendsWonBanner.activeInHierarchy))
                        {
                            detail = "登顶胜利结算页";
                        }
                        else
                        {
                            detail = "本局结算页面";
                        }
                        return true;
                    }
                }
            }
            catch { }

            // 正在播放真实登机/隐藏结局过场且 EndScreen 尚未弹出（或已点击继续进入起飞尾声）期间：
            // 绝不让 EndgameCounter.winGroup 残留横幅提前拦截并隐藏过场里的小鱼！
            if (CutsceneCompanionDirector.Instance != null && CutsceneCompanionDirector.Instance.IsCutsceneActive)
            {
                return false;
            }

            try
            {
                EndgameCounter eg = GUIManager.instance != null ? GUIManager.instance.endgame : null;
                if (eg != null && eg.gameObject.activeInHierarchy)
                {
                    if (eg.loseGroup != null && eg.loseGroup.gameObject.activeInHierarchy && eg.loseGroup.alpha > 0.08f)
                    {
                        detail = "全员阵亡结算过渡中";
                        return true;
                    }
                    if (eg.winGroup != null && eg.winGroup.gameObject.activeInHierarchy && eg.winGroup.alpha > 0.08f)
                    {
                        detail = "全员登顶结算过渡中";
                        return true;
                    }
                }
            }
            catch { }

            // 全队无人存活（含单人模式玩家已彻底死亡，尚未切换完黑屏到 EndScreen 的 2-3 秒过渡期）：
            // 注意多人模式下若仍有存活队友，玩家以 PlayerGhost 观战且伴侣仍在灵魂相随，不会被误拦截！
            if (local != null && local.data != null && !local.inAirport && local.data.dead)
            {
                try
                {
                    bool nobodyAlive = FallLethalityEstimator.NobodyIsAlive(local, false);
                    if (nobodyAlive)
                    {
                        detail = "本局全员已阵亡（即将/正在进入结算页）";
                        return true;
                    }
                }
                catch { }
            }

            return false;
        }

        /// <summary>
        /// 统一判定游戏内伴侣当前是否可用（用于拦截 peak_say / peak_move / peak_emote / 整活等游戏内操作，
        /// 防止结算页、主菜单或伴侣隐藏时把台词丢进看不见的游戏内气泡造成消息丢失）。
        /// </summary>
        public static bool TryGetCompanionInGameBlockReason(CompanionController companion, out string reason, out bool isEndScreen)
        {
            isEndScreen = false;
            reason = null;

            Character local = TryGetLocalCharacter();
            if (IsEndScreenOrRunEnded(local, out string endDetail))
            {
                isEndScreen = true;
                reason = $"当前游戏已结束并处于结算界面（{endDetail}），游戏内实体与气泡已隐藏停用。";
                return true;
            }

            if (local == null || local.data == null)
            {
                reason = "当前不在《PEAK》局内（处于主菜单或场景加载中），游戏内实体不可见，气泡不可用。";
                return true;
            }

            if (companion == null)
            {
                reason = "游戏内形象控制器尚未就绪，游戏内气泡暂不可用。";
                return true;
            }

            if (companion.MergedWithPlayer)
            {
                reason = "已牺牲实体与玩家融为一体（至点燃下一处篝火前游戏内不可见，气泡与实体动作暂不可用）。";
                return true;
            }

            if (!companion.IsVisible)
            {
                reason = "游戏内实体当前处于隐藏/不可见状态，游戏内气泡不可用。";
                return true;
            }

            return false;
        }

        public static Character TryGetLocalCharacter()
        {
            try
            {
                if (Character.localCharacterExists && Character.localCharacter != null)
                    return Character.localCharacter;
            }
            catch { }
            return null;
        }

        public static string ResolveSegmentName()
        {
            try
            {
                if (MapHandler.Exists)
                    return MapHandler.CurrentSegmentNumber.ToString();
            }
            catch { }
            return "Unknown";
        }

        public static string ResolveBiomeName()
        {
            try
            {
                if (MapHandler.Exists && MapHandler.Instance != null)
                    return MapHandler.Instance.GetCurrentBiome().ToString();
            }
            catch { }
            return "Unknown";
        }

        private void FillMultiplayer(MultiplayerStateDto mp)
        {
            try
            {
                mp.Connected = PhotonNetwork.IsConnected;
                mp.InRoom = PhotonNetwork.InRoom && !PhotonNetwork.OfflineMode;
                mp.ActorNumber = PhotonNetwork.LocalPlayer != null ? PhotonNetwork.LocalPlayer.ActorNumber : -1;
                mp.PlayerCount = PhotonNetwork.PlayerList != null ? PhotonNetwork.PlayerList.Length : (mp.InRoom ? 1 : 0);
            }
            catch (Exception ex)
            {
                _log?.LogDebug($"[StateSampler] 读取 Photon 状态失败: {ex.Message}");
            }
        }

        private void FillMapInfo(GameStateSnapshot snap)
        {
            try
            {
                snap.Ascent = Ascents.currentAscent;
            }
            catch { }

            try
            {
                if (RunManager.Instance != null)
                {
                    snap.RunSeconds = Mathf.Max(0f, RunManager.Instance.TimeSinceRunStarted);
                }
            }
            catch { }

            try
            {
                if (MapHandler.Exists)
                {
                    snap.Segment = MapHandler.CurrentSegmentNumber.ToString();
                    if (MapHandler.Instance != null)
                    {
                        snap.Biome = MapHandler.Instance.GetCurrentBiome().ToString();
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.LogDebug($"[StateSampler] 读取 MapHandler 失败: {ex.Message}");
            }
        }

        private PlayerStateDto ReadPlayerState(Character local, int fallbackActorNumber)
        {
            var dto = new PlayerStateDto();
            try { dto.Name = !string.IsNullOrWhiteSpace(local.characterName) ? local.characterName : "Player"; }
            catch { dto.Name = "Player"; }

            try
            {
                if (local.refs != null && local.refs.view != null && local.refs.view.Owner != null)
                    dto.ActorNumber = local.refs.view.Owner.ActorNumber;
                else
                    dto.ActorNumber = fallbackActorNumber;
            }
            catch { dto.ActorNumber = fallbackActorNumber; }

            Vector3 center = Vector3.zero;
            try { center = local.Center; }
            catch
            {
                try { center = local.transform.position; } catch { }
            }
            dto.Position = new Vec3Dto { X = Round2(center.x), Y = Round2(center.y), Z = Round2(center.z) };

            float altitude = center.y;
            try
            {
                if (local.refs != null && local.refs.stats != null && local.refs.stats.IsInitialized)
                {
                    altitude = local.refs.stats.heightInMeters;
                }
            }
            catch { }
            dto.AltitudeMeters = Round1(altitude);

            CharacterData d = local.data;
            if (d != null)
            {
                try { dto.Stamina = Round3(d.currentStamina); } catch { }
                try { dto.ExtraStamina = Round3(d.extraStamina); } catch { }
                try { dto.TotalStamina = Round3(d.TotalStamina); } catch { }
                try { dto.IsClimbing = d.isClimbingAnything; } catch { }
                try { dto.IsRopeClimbing = d.isRopeClimbing; } catch { }
                try { dto.IsVineClimbing = d.isVineClimbing; } catch { }
                try { dto.IsGrounded = d.isGrounded; } catch { }
                try { dto.FallSeconds = Round2(d.fallSeconds); } catch { }
                try { dto.IsFalling = !d.isGrounded && !d.isClimbingAnything && d.fallSeconds >= 0.45f; } catch { }
                try { dto.IsInWater = d.isInWater; } catch { }
                try { dto.HasParachute = d.hasParachute; } catch { }
                try
                {
                    if (!d.isGrounded && (d.isClimbingAnything || d.fallSeconds > 0.1f))
                    {
                        float clearance = FallLethalityEstimator.MeasureGroundClearance(local, out _);
                        dto.GroundClearanceMeters = Round1(clearance);
                    }
                }
                catch { }
                try { dto.PassedOut = d.passedOut; } catch { }
                try { dto.FullyPassedOut = d.fullyPassedOut; } catch { }
                try { dto.Dead = d.dead; } catch { }
                try { dto.Zombified = d.zombified; } catch { }
                try
                {
                    if (d.currentItem != null)
                    {
                        dto.HeldItemInfo = ItemInspector.InspectItem(d.currentItem);
                        dto.HeldItem = dto.HeldItemInfo != null ? dto.HeldItemInfo.Name : (d.currentItem.name ?? string.Empty);
                    }
                }
                catch { }
            }

            try
            {
                CharacterAfflictions aff = local.refs != null ? local.refs.afflictions : null;
                if (aff != null)
                {
                    dto.Afflictions = ReadAfflictions(aff);
                    float permSumNow = FallLethalityEstimator.ComputePermanentStatusSum(local);
                    float tempSumNow = Mathf.Max(0f, dto.Afflictions.StatusSum - permSumNow);
                    StatusTrendAnalyzer.Shared.Sample(local);
                    if ((dto.PassedOut || dto.FullyPassedOut) && !dto.Dead)
                    {
                        dto.CollapseDiagnosis = StatusTrendAnalyzer.Shared.BuildCollapseDiagnosis(
                            local, dto.Afflictions, permSumNow, tempSumNow);
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.LogDebug($"[StateSampler] 读取 CharacterAfflictions 失败: {ex.Message}");
            }

            try
            {
                BodyAttachmentSummary att = BodyAttachmentHelper.Inspect(local);
                if (att.TotalCount > 0)
                {
                    dto.AttachedHazards = att.ToCompactLabels();
                }
            }
            catch { }

            return dto;
        }

        private static AfflictionSnapshot ReadAfflictions(CharacterAfflictions aff)
        {
            return new AfflictionSnapshot
            {
                Injury = Round3(SafeGetStatus(aff, CharacterAfflictions.STATUSTYPE.Injury)),
                Hunger = Round3(SafeGetStatus(aff, CharacterAfflictions.STATUSTYPE.Hunger)),
                Cold = Round3(SafeGetStatus(aff, CharacterAfflictions.STATUSTYPE.Cold)),
                Poison = Round3(SafeGetStatus(aff, CharacterAfflictions.STATUSTYPE.Poison)),
                Hot = Round3(SafeGetStatus(aff, CharacterAfflictions.STATUSTYPE.Hot)),
                Drowsy = Round3(SafeGetStatus(aff, CharacterAfflictions.STATUSTYPE.Drowsy)),
                Curse = Round3(SafeGetStatus(aff, CharacterAfflictions.STATUSTYPE.Curse)),
                Weight = Round3(SafeGetStatus(aff, CharacterAfflictions.STATUSTYPE.Weight)),
                Thorns = Round3(SafeGetStatus(aff, CharacterAfflictions.STATUSTYPE.Thorns)),
                Spores = Round3(SafeGetStatus(aff, CharacterAfflictions.STATUSTYPE.Spores)),
                StatusSum = Round3(aff.statusSum)
            };
        }

        private static float SafeGetStatus(CharacterAfflictions aff, CharacterAfflictions.STATUSTYPE type)
        {
            try { return Mathf.Max(0f, aff.GetCurrentStatus(type)); }
            catch { return 0f; }
        }

        private void ReadTeammates(Character local, List<TeammateStateDto> result)
        {
            List<Character> chars = null;
            try { chars = PlayerHandler.GetAllPlayerCharacters(); } catch { }
            if (chars == null)
            {
                try { chars = Character.AllCharacters; } catch { }
            }
            if (chars == null) return;

            Vector3 localPos = Vector3.zero;
            try { localPos = local.Center; } catch { }

            for (int i = 0; i < chars.Count; i++)
            {
                Character c = chars[i];
                if (c == null || c == local) continue;
                try
                {
                    if (c.IsLocal || c.isBot || c.isScoutmaster) continue;

                    int actor = -1;
                    if (c.refs != null && c.refs.view != null && c.refs.view.Owner != null)
                        actor = c.refs.view.Owner.ActorNumber;

                    Vector3 pos = c.Center;
                    float alt = pos.y;
                    if (c.refs != null && c.refs.stats != null && c.refs.stats.IsInitialized)
                        alt = c.refs.stats.heightInMeters;

                    float statusSum = 0f;
                    if (c.refs != null && c.refs.afflictions != null)
                        statusSum = c.refs.afflictions.statusSum;

                    string tmHeld = string.Empty;
                    try
                    {
                        if (c.data != null && c.data.currentItem != null)
                        {
                            var tmInfo = ItemInspector.InspectItem(c.data.currentItem);
                            tmHeld = tmInfo != null ? tmInfo.Name : (c.data.currentItem.name ?? string.Empty);
                        }
                    }
                    catch { }

                    List<string> tmAttachments = new List<string>();
                    try
                    {
                        BodyAttachmentSummary att = BodyAttachmentHelper.Inspect(c);
                        if (att.TotalCount > 0) tmAttachments = att.ToCompactLabels();
                    }
                    catch { }

                    result.Add(new TeammateStateDto
                    {
                        Name = !string.IsNullOrWhiteSpace(c.characterName) ? c.characterName : $"Teammate#{actor}",
                        ActorNumber = actor,
                        DistanceMeters = Round1(Vector3.Distance(localPos, pos)),
                        AltitudeMeters = Round1(alt),
                        IsClimbing = c.data != null && c.data.isClimbingAnything,
                        PassedOut = c.data != null && (c.data.passedOut || c.data.fullyPassedOut),
                        Dead = c.data != null && c.data.dead,
                        IsGhost = c.IsGhost,
                        StatusSum = Round3(statusSum),
                        HeldItem = tmHeld,
                        AttachedHazards = tmAttachments
                    });
                }
                catch { }
            }
        }

        private void DetectEdges(GameStateSnapshot snap, List<StateEdgeEvent> edges)
        {
            PlayerStateDto p = snap.Player;
            if (p == null) return;

            bool isDown = p.PassedOut || p.FullyPassedOut;
            bool lowStamina = !snap.InAirport && p.TotalStamina <= 0.15f && !p.Dead && !isDown;
            bool highAffliction = !snap.InAirport && p.Afflictions != null && p.Afflictions.StatusSum >= 0.72f && !p.Dead;

            if (!_hasPrev || !_prevInGame)
            {
                _hasPrev = true;
                _prevInGame = true;
                _prevInEndScreen = snap.InEndScreen;
                _prevFalling = p.IsFalling;
                _prevPassedOut = isDown;
                _passedOutEdgeEmittedThisCollapse = isDown;
                _prevDead = p.Dead;
                _prevLowStamina = lowStamina;
                _prevHighAffliction = highAffliction;
                _prevSegment = snap.Segment;
                _lastMilestoneBucket = snap.InAirport ? 0 : Mathf.Max(0, Mathf.FloorToInt(p.AltitudeMeters / 100f));
                _wasClimbingLowStamina = false;
                SyncAfflictionBaselines(p.Afflictions);
                SyncTeammateEdgeCache(snap.Teammates);
                return;
            }

            bool emittedEndScreenInDied = false;
            if (p.Dead && !_prevDead)
            {
                string endHint = snap.InEndScreen
                    ? $"｜【本局已结束并进入结算界面（{snap.EndScreenReason}），游戏内实体与气泡已停用】"
                    : string.Empty;
                if (snap.InEndScreen) emittedEndScreenInDied = true;
                edges.Add(MakeEdge("died", "high", $"玩家 {p.Name} 阵亡了（海拔 {p.AltitudeMeters}m）{endHint}",
                    new Dictionary<string, object>
                    {
                        ["altitudeMeters"] = p.AltitudeMeters,
                        ["segment"] = snap.Segment,
                        ["inEndScreen"] = snap.InEndScreen,
                        ["endScreenReason"] = snap.EndScreenReason
                    }));
            }
            else if (!p.Dead && _prevDead)
            {
                edges.Add(MakeEdge("revived", "normal", $"玩家 {p.Name} 已复活",
                    new Dictionary<string, object> { ["altitudeMeters"] = p.AltitudeMeters }));
            }

            if (snap.InEndScreen && !_prevInEndScreen && !emittedEndScreenInDied)
            {
                string reasonText = string.IsNullOrEmpty(snap.EndScreenReason) ? "本局结算页面" : snap.EndScreenReason;
                edges.Add(MakeEdge(
                    "end_screen_entered",
                    "high",
                    $"本局《PEAK》已结束并进入结算界面（{reasonText}），游戏内实体与气泡已隐藏停用。",
                    new Dictionary<string, object>
                    {
                        ["endScreenReason"] = reasonText,
                        ["segment"] = snap.Segment,
                        ["altitudeMeters"] = p.AltitudeMeters
                    }));
            }

            if (isDown && !_prevPassedOut && !p.Dead)
            {
                _collapseStartTempSum = p.CollapseDiagnosis != null ? p.CollapseDiagnosis.TempStatusSum : 0f;
                _collapseWorseningSince = -1f;
                _worseningAlertSentThisCollapse = false;

                bool isImmediateFatal = p.CollapseDiagnosis != null && p.CollapseDiagnosis.Kind == "permanent_fatal";
                if (isImmediateFatal)
                {
                    _pendingPassedOutEmit = false;
                    _passedOutEdgeEmittedThisCollapse = true;
                    EmitPassedOutEdge(p, edges);
                }
                else
                {
                    // 可恢复晕倒（~60s 倒计时）留出 1.25s 稳定观察窗：
                    // 等 PassOutDone 丢弃负重且布娃娃离开篝火/伤害源、完成倒地后独立采样后再推送，
                    // 杜绝“踩火后立刻离火却因倒地前动量误报恶化”与“丢完包 1 秒即醒却误报警报”。
                    _pendingPassedOutEmit = true;
                    _pendingPassedOutEmitAt = Time.unscaledTime + 1.25f;
                    _passedOutEdgeEmittedThisCollapse = false;
                }
            }
            else if (isDown && _prevPassedOut && !p.Dead)
            {
                if (_pendingPassedOutEmit)
                {
                    bool turnedFatal = p.CollapseDiagnosis != null && p.CollapseDiagnosis.Kind == "permanent_fatal";
                    if (turnedFatal || Time.unscaledTime >= _pendingPassedOutEmitAt)
                    {
                        _pendingPassedOutEmit = false;
                        _passedOutEdgeEmittedThisCollapse = true;
                        _collapseStartTempSum = p.CollapseDiagnosis != null ? p.CollapseDiagnosis.TempStatusSum : 0f;
                        _worseningAlertSentThisCollapse = p.CollapseDiagnosis != null && p.CollapseDiagnosis.Kind == "hazard_worsening";
                        EmitPassedOutEdge(p, edges);
                    }
                }
                else if (!snap.InAirport && p.CollapseDiagnosis != null)
                {
                    // 晕倒期间持续跟踪：若起初未见上涨，后续陷入沼泽毒气/暴风雪/岩浆导致临时项真实持续受创 >= 2.8s 或累计上涨 >= +8%，立刻主动推送恶化警报！
                    CollapseDiagnosisDto cd = p.CollapseDiagnosis;
                    bool isWorsening = cd.Kind == "hazard_worsening";
                    float tempGain = cd.TempStatusSum - _collapseStartTempSum;
                    if (isWorsening)
                    {
                        if (_collapseWorseningSince < 0f) _collapseWorseningSince = Time.unscaledTime;
                        if (!_worseningAlertSentThisCollapse &&
                            ((Time.unscaledTime - _collapseWorseningSince) >= 2.8f || tempGain >= 0.08f))
                        {
                            _worseningAlertSentThisCollapse = true;
                            string hz = !string.IsNullOrEmpty(cd.RisingHazard) ? cd.RisingHazard : $"临时项+{Mathf.Max(0f, cd.TempStatusDeltaPerSec) * 100f:F1}%/s";
                            edges.Add(MakeEdge(
                                "collapse_worsening",
                                "high",
                                $"玩家晕倒后状态未回落，正在持续恶化！【危险·持续恶化（未在自愈！）】永久项 {cd.PermanentStatusSum:P0} + 临时项 {cd.TempStatusSum:P0}｜持续受创：{hz}｜死亡倒计时 deathTimer={cd.DeathTimer:P0}（距判死还剩约 {cd.RemainingSeconds:F1}s，绝不会自动苏醒！）",
                                new Dictionary<string, object>
                                {
                                    ["collapseKind"] = cd.Kind,
                                    ["tempStatusTrend"] = cd.TempStatusTrend,
                                    ["risingHazard"] = cd.RisingHazard,
                                    ["deathTimer"] = cd.DeathTimer,
                                    ["remainingSeconds"] = cd.RemainingSeconds
                                }));
                        }
                    }
                    else
                    {
                        _collapseWorseningSince = -1f;
                    }
                }
            }
            else if (!isDown && _prevPassedOut && !p.Dead && !_prevDead)
            {
                CompanionController activeComp = CompanionController.ActiveInstance;
                bool releasedHug = activeComp != null && activeComp.ConsumeRecentCollapseHugRelease(4.5f);
                bool mergedBySacrifice = activeComp != null && activeComp.MergedWithPlayer;
                if (!mergedBySacrifice && (_passedOutEdgeEmittedThisCollapse || releasedHug))
                {
                    string statusNote = p.Afflictions != null
                        ? $"（当前负面状态合计 {p.Afflictions.StatusSum:P0}）"
                        : string.Empty;
                    string summary = releasedHug
                        ? $"玩家 {p.Name} 已从晕倒中苏醒{statusNote}，你已自动松开贴贴返回玩家身旁待命。"
                        : $"玩家 {p.Name} 已从晕倒中苏醒{statusNote}。";
                    _log?.LogInfo($"[StateSampler] {summary} (releasedHug={releasedHug})");
                    edges.Add(MakeEdge(
                        "recovered_from_passout",
                        "high",
                        summary,
                        new Dictionary<string, object>
                        {
                            ["statusSum"] = p.Afflictions != null ? p.Afflictions.StatusSum : 0f,
                            ["altitudeMeters"] = p.AltitudeMeters,
                            ["releasedCollapseHug"] = releasedHug
                        }));
                }
                _pendingPassedOutEmit = false;
                _passedOutEdgeEmittedThisCollapse = false;
                _collapseWorseningSince = -1f;
                _worseningAlertSentThisCollapse = false;
            }
            else if (!isDown || p.Dead)
            {
                _pendingPassedOutEmit = false;
                if (p.Dead) _passedOutEdgeEmittedThisCollapse = false;
                _collapseWorseningSince = -1f;
                _worseningAlertSentThisCollapse = false;
            }

            if (p.IsFalling && !_prevFalling && !p.Dead)
            {
                // 常规离地坠落统一记为 normal 搭车背景，避免 0.45s 小跳频繁强制唤醒 LLM；高空攀爬致死风险由独立 climb_lethal_risk 推送
                edges.Add(MakeEdge("fall_started", "normal", $"玩家正在失足坠落（海拔 {p.AltitudeMeters}m）",
                    new Dictionary<string, object> { ["fallSeconds"] = p.FallSeconds, ["altitudeMeters"] = p.AltitudeMeters }));
            }

            if (lowStamina && !_prevLowStamina)
            {
                edges.Add(MakeEdge("stamina_critical", "normal", $"玩家体力告急（剩余 {p.TotalStamina:P0}）",
                    new Dictionary<string, object> { ["totalStamina"] = p.TotalStamina, ["isClimbing"] = p.IsClimbing }));
            }

            if (highAffliction && !_prevHighAffliction)
            {
                edges.Add(MakeEdge("affliction_warning", "normal", $"玩家负面状态偏高（合计 {p.Afflictions.StatusSum:P0}）",
                    new Dictionary<string, object> { ["statusSum"] = p.Afflictions.StatusSum }));
            }

            if (!string.Equals(snap.Segment, _prevSegment, StringComparison.Ordinal) &&
                !string.Equals(snap.Segment, "Unknown", StringComparison.Ordinal))
            {
                string edgeType = string.Equals(snap.Segment, "Peak", StringComparison.OrdinalIgnoreCase)
                    ? "summit_reached"
                    : "segment_changed";
                edges.Add(MakeEdge(edgeType, edgeType == "summit_reached" ? "high" : "normal",
                    $"进入新区域：{snap.Segment}（生物群系：{snap.Biome}）",
                    new Dictionary<string, object> { ["from"] = _prevSegment, ["to"] = snap.Segment, ["biome"] = snap.Biome }));
            }

            // 低耗 Token 主动陪伴契机（仅在局内爬山且清醒时检测，由 Cortico 侧全局冷静期统一预算节流）
            if (snap.InAirport)
            {
                _lastMilestoneBucket = 0;
                _wasClimbingLowStamina = false;
            }
            else if (!p.Dead && !isDown)
            {
                // 1) 每上升 100m 海拔里程碑
                int altBucket = Mathf.FloorToInt(p.AltitudeMeters / 100f);
                if (altBucket >= 1 && altBucket > _lastMilestoneBucket)
                {
                    _lastMilestoneBucket = altBucket;
                    edges.Add(MakeEdge("altitude_milestone", "normal",
                        $"玩家已攀升突破海拔 {altBucket * 100}m（当前区域：{snap.Segment} / {snap.Biome}，实际海拔 {p.AltitudeMeters:F0}m）",
                        new Dictionary<string, object> { ["milestoneMeters"] = altBucket * 100, ["altitudeMeters"] = p.AltitudeMeters, ["segment"] = snap.Segment }));
                }
                else if (p.AltitudeMeters < (_lastMilestoneBucket - 1) * 100f)
                {
                    // 跌落超过一整段后回退基准，允许重新突破
                    _lastMilestoneBucket = Mathf.Max(0, altBucket);
                }

                // 2) 绝境惊险登台（攀爬体力 <= 14% 后稳稳踩上落脚点）
                if (p.IsClimbing && p.TotalStamina <= 0.14f)
                {
                    _wasClimbingLowStamina = true;
                }
                else if (p.IsGrounded && _wasClimbingLowStamina)
                {
                    _wasClimbingLowStamina = false;
                    edges.Add(MakeEdge("near_miss", "normal",
                        $"玩家刚在体力仅剩一丝的惊险状态下成功攀上落脚点（海拔 {p.AltitudeMeters:F0}m，剩余体力 {p.TotalStamina:P0}）",
                        new Dictionary<string, object> { ["kind"] = "low_stamina_ledge", ["altitudeMeters"] = p.AltitudeMeters }));
                }

                // 3) 突然摔伤未倒 / 中毒 / 扎刺 / 孢子 / 烫伤 / 冻伤瞬间（喜剧或关心切入点）
                if (p.Afflictions != null)
                {
                    float dInjury = p.Afflictions.Injury - _prevInjury;
                    float dPoison = p.Afflictions.Poison - _prevPoison;
                    float dThorns = p.Afflictions.Thorns - _prevThorns;
                    float dSpores = p.Afflictions.Spores - _prevSpores;
                    float dHot = p.Afflictions.Hot - _prevHot;
                    float dCold = p.Afflictions.Cold - _prevCold;

                    if (dInjury >= 0.18f)
                    {
                        edges.Add(MakeEdge("near_miss", "normal",
                            $"玩家刚重重摔/撞了一下但撑住了没晕倒（新增伤势 +{dInjury:P0}，当前伤势 {p.Afflictions.Injury:P0}）",
                            new Dictionary<string, object> { ["kind"] = "heavy_bump", ["deltaInjury"] = Round3(dInjury), ["injury"] = p.Afflictions.Injury }));
                    }
                    else if (dPoison >= 0.12f)
                    {
                        edges.Add(MakeEdge("ouch_moment", "normal",
                            $"玩家刚刚中了毒！（新增中毒 +{dPoison:P0}，当前中毒 {p.Afflictions.Poison:P0}）",
                            new Dictionary<string, object> { ["kind"] = "poison", ["value"] = p.Afflictions.Poison }));
                    }
                    else if (dThorns >= 0.10f)
                    {
                        edges.Add(MakeEdge("ouch_moment", "normal",
                            $"玩家刚刚被尖刺/荆棘扎到了！（当前扎刺 {p.Afflictions.Thorns:P0}）",
                            new Dictionary<string, object> { ["kind"] = "thorns", ["value"] = p.Afflictions.Thorns }));
                    }
                    else if (dSpores >= 0.12f)
                    {
                        edges.Add(MakeEdge("ouch_moment", "normal",
                            $"玩家刚刚沾染了孢子毒雾！（当前孢子 {p.Afflictions.Spores:P0}）",
                            new Dictionary<string, object> { ["kind"] = "spores", ["value"] = p.Afflictions.Spores }));
                    }
                    else if (dHot >= 0.18f)
                    {
                        edges.Add(MakeEdge("ouch_moment", "normal",
                            $"玩家刚刚被高温/岩浆烤了一下！（当前灼热 {p.Afflictions.Hot:P0}）",
                            new Dictionary<string, object> { ["kind"] = "hot", ["value"] = p.Afflictions.Hot }));
                    }
                    else if (dCold >= 0.22f)
                    {
                        edges.Add(MakeEdge("ouch_moment", "normal",
                            $"寒潮袭来，玩家体温骤降！（当前寒冷 {p.Afflictions.Cold:P0}）",
                            new Dictionary<string, object> { ["kind"] = "cold", ["value"] = p.Afflictions.Cold }));
                    }
                }
            }
            else
            {
                _wasClimbingLowStamina = false;
            }

            // 队友状态变化边沿
            for (int i = 0; i < snap.Teammates.Count; i++)
            {
                TeammateStateDto tm = snap.Teammates[i];
                int key = tm.ActorNumber >= 0 ? tm.ActorNumber : -(i + 1);
                bool prevDown = _prevTeammateDown.TryGetValue(key, out bool d) && d;
                bool prevDead = _prevTeammateDead.TryGetValue(key, out bool dd) && dd;

                if (tm.Dead && !prevDead)
                {
                    edges.Add(MakeEdge("teammate_died", "high",
                        $"队友 {tm.Name} 阵亡了（距离 {tm.DistanceMeters}m）",
                        new Dictionary<string, object> { ["teammate"] = tm.Name, ["actorNumber"] = tm.ActorNumber, ["distanceMeters"] = tm.DistanceMeters }));
                }
                else if (tm.PassedOut && !prevDown && !tm.Dead)
                {
                    edges.Add(MakeEdge("teammate_down", "normal",
                        $"队友 {tm.Name} 晕倒了（距离 {tm.DistanceMeters}m）",
                        new Dictionary<string, object> { ["teammate"] = tm.Name, ["actorNumber"] = tm.ActorNumber, ["distanceMeters"] = tm.DistanceMeters }));
                }
            }
            SyncTeammateEdgeCache(snap.Teammates);

            _prevInEndScreen = snap.InEndScreen;
            _prevFalling = p.IsFalling;
            _prevPassedOut = isDown;
            _prevDead = p.Dead;
            _prevLowStamina = lowStamina;
            _prevHighAffliction = highAffliction;
            _prevSegment = snap.Segment;
            SyncAfflictionBaselines(p.Afflictions);
        }

        private void SyncAfflictionBaselines(AfflictionSnapshot aff)
        {
            if (aff == null)
            {
                _prevInjury = 0f;
                _prevPoison = 0f;
                _prevThorns = 0f;
                _prevSpores = 0f;
                _prevHot = 0f;
                _prevCold = 0f;
                return;
            }
            _prevInjury = aff.Injury;
            _prevPoison = aff.Poison;
            _prevThorns = aff.Thorns;
            _prevSpores = aff.Spores;
            _prevHot = aff.Hot;
            _prevCold = aff.Cold;
        }

        private void SyncTeammateEdgeCache(List<TeammateStateDto> teammates)
        {
            _prevTeammateDown.Clear();
            _prevTeammateDead.Clear();
            for (int i = 0; i < teammates.Count; i++)
            {
                int key = teammates[i].ActorNumber >= 0 ? teammates[i].ActorNumber : -(i + 1);
                _prevTeammateDown[key] = teammates[i].PassedOut;
                _prevTeammateDead[key] = teammates[i].Dead;
            }
        }

        private void ResetInGameEdgeState()
        {
            _prevInGame = false;
            _prevInEndScreen = false;
            _prevFalling = false;
            _prevPassedOut = false;
            _prevDead = false;
            _prevLowStamina = false;
            _prevHighAffliction = false;
            _lastMilestoneBucket = 0;
            _wasClimbingLowStamina = false;
            _pendingPassedOutEmit = false;
            _passedOutEdgeEmittedThisCollapse = false;
            _collapseWorseningSince = -1f;
            _worseningAlertSentThisCollapse = false;
            StatusTrendAnalyzer.Shared.Reset();
            SyncAfflictionBaselines(null);
            _prevTeammateDown.Clear();
            _prevTeammateDead.Clear();
        }

        private static void EmitPassedOutEdge(PlayerStateDto p, List<StateEdgeEvent> edges)
        {
            string diagNote = FormatCollapseEdgeNote(p.CollapseDiagnosis);
            edges.Add(MakeEdge("passed_out", "high", $"玩家 {p.Name} 晕倒了（负面状态合计 {p.Afflictions.StatusSum:P0}{diagNote}）",
                new Dictionary<string, object>
                {
                    ["statusSum"] = p.Afflictions.StatusSum,
                    ["altitudeMeters"] = p.AltitudeMeters,
                    ["collapseKind"] = p.CollapseDiagnosis != null ? p.CollapseDiagnosis.Kind : "unknown",
                    ["tempStatusTrend"] = p.CollapseDiagnosis != null ? p.CollapseDiagnosis.TempStatusTrend : "stable"
                }));
        }

        private static string FormatCollapseEdgeNote(CollapseDiagnosisDto cd)
        {
            if (cd == null) return string.Empty;
            string tempArrow = cd.TempStatusTrend == "rising"
                ? $"↑上涨({(cd.TempStatusDeltaPerSec >= 0 ? "+" : "")}{cd.TempStatusDeltaPerSec * 100f:F1}%/s)"
                : (cd.TempStatusTrend == "falling"
                    ? $"↓回落({cd.TempStatusDeltaPerSec * 100f:F1}%/s)"
                    : "—平稳(0.0%/s)");

            if (cd.Kind == "permanent_fatal")
            {
                return $"｜【不可逆真死】永久项 {cd.PermanentStatusSum:P0} >= 100%，无法自然苏醒｜死亡倒计时距判死约 {cd.RemainingSeconds:F1}s";
            }

            string hugHint = !string.IsNullOrEmpty(cd.HugRescuableLabels)
                ? $"｜可主动贴贴救助：玩家含可消退的{cd.HugRescuableLabels}（非真死），可自主决定是否调 peak_move(mode=\"hug\") 主动贴贴助其消退苏醒"
                : string.Empty;

            if (cd.Kind == "hazard_worsening")
            {
                string hz = !string.IsNullOrEmpty(cd.RisingHazard) ? cd.RisingHazard : tempArrow;
                return $"｜【危险·持续恶化（未在自愈！）】永久项 {cd.PermanentStatusSum:P0} + 临时项 {cd.TempStatusSum:P0}｜持续受创：{hz}｜死亡倒计时距判死约 {cd.RemainingSeconds:F0}s{hugHint}";
            }
            if (cd.Kind == "recovering")
            {
                string eta = string.Empty;
                if (cd.EstimatedRecoverSeconds.HasValue)
                {
                    bool tooSlow = cd.EstimatedRecoverSeconds.Value > cd.RemainingSeconds;
                    eta = tooSlow
                        ? $"，预计自愈约 {cd.EstimatedRecoverSeconds.Value:F1}s 后跌破 100%（注意：慢于死线，未必来得及！）"
                        : $"，预计自愈约 {cd.EstimatedRecoverSeconds.Value:F1}s 后跌破 100%";
                }
                return $"｜【正在回落·可自愈】永久项 {cd.PermanentStatusSum:P0} + 临时项 {cd.TempStatusSum:P0}｜临时项趋势：{tempArrow}{eta}｜死亡倒计时距判死约 {cd.RemainingSeconds:F0}s{hugHint}";
            }
            if (cd.Kind == "cooldown_pending")
            {
                string cdPart = cd.CooldownRemainingSeconds.HasValue
                    ? $"已离开伤害源，约 {cd.CooldownRemainingSeconds.Value:F1}s 后进入自然消退"
                    : "已离开伤害源，正等待原生消退冷却结束";
                string eta = string.Empty;
                if (cd.EstimatedRecoverSeconds.HasValue)
                {
                    bool tooSlow = cd.EstimatedRecoverSeconds.Value > cd.RemainingSeconds;
                    eta = tooSlow
                        ? $"（预计总计约 {cd.EstimatedRecoverSeconds.Value:F1}s 后醒，注意慢于死线！）"
                        : $"（预计总计约 {cd.EstimatedRecoverSeconds.Value:F1}s 后苏醒）";
                }
                return $"｜【已离源·待自然回落】永久项 {cd.PermanentStatusSum:P0} + 临时项 {cd.TempStatusSum:P0}｜{cdPart}{eta}｜死亡倒计时距判死约 {cd.RemainingSeconds:F0}s{hugHint}";
            }
            return $"｜【晕倒·未见回落（尚不能判定会自愈）】永久项 {cd.PermanentStatusSum:P0} + 临时项 {cd.TempStatusSum:P0}｜临时项趋势：{tempArrow}｜死亡倒计时距判死约 {cd.RemainingSeconds:F0}s（注意：停滞不等于会自愈，若处于雾寒或棘刺可能无法及时自愈）{hugHint}";
        }

        private static StateEdgeEvent MakeEdge(string type, string severity, string summary, Dictionary<string, object> data)
        {
            return new StateEdgeEvent
            {
                EdgeType = type,
                Severity = severity,
                Summary = summary,
                Data = data
            };
        }

        private static float Round1(float v) => (float)Math.Round(v, 1);
        private static float Round2(float v) => (float)Math.Round(v, 2);
        private static float Round3(float v) => (float)Math.Round(v, 3);
    }
}
