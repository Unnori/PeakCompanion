using System;
using System.Collections.Generic;
using PeakCompanion.Config;
using PeakCompanion.UI;
using Photon.Pun;
using UnityEngine;

namespace PeakCompanion.Core
{
    public enum CompanionBalanceProfile
    {
        SoloPartner = 0,
        CoopBalanced = 1,
        BanterCompanion = 2
    }

    public struct CompanionBalanceRules
    {
        public CompanionBalanceProfile Profile;
        public string ProfileId;
        public bool IsMultiplayerRoom;
        public int PlayerCount;

        /// <summary>需要亲手安放的近身工具（普通绳卷、岩钉、便携装置、信号弹落点）允许的最大协助半径（米）。</summary>
        public float HandPlacedToolMaxRange;

        /// <summary>高空坠落时是否自动零延迟展开包内阳伞/降落伞（关闭后仍可手动/口头触发）。</summary>
        public bool AllowAutoGliderDeploy;

        /// <summary>离线模式下是否允许自动使用包内食物/急救品。</summary>
        public bool AllowOfflineAutoAid;

        /// <summary>是否允许小鱼执行地形改造/部署类工具（纯伴游/损友档关闭，仅保留陪伴/喂食/提灯/看路）。</summary>
        public bool AllowTerrainTools;

        /// <summary>牺牲复活后赋予玩家的《PEAK》原生奶白金同款无敌时间（秒）：单人 8s / 多人平衡 5s。</summary>
        public float SacrificeInvincibilitySec;

        /// <summary>是否允许任何日常「拉一把」协作能力（翻坎或脱困）。</summary>
        public bool AllowHelpingHand;

        /// <summary>是否允许岩台翻坎拉一把。</summary>
        public bool AllowHelpingHandLedge;

        /// <summary>是否允许蛛网/捕蝇草脱困拉拽。</summary>
        public bool AllowHelpingHandUnstick;

        /// <summary>拉一把强度档位（strict / balanced / relaxed）。</summary>
        public HelpingHandTier HelpingHandTier;
        public string HelpingHandTierId;

        /// <summary>多人拉一把策略（stranded / trap_only / off）。</summary>
        public CoopHelpingHandMode CoopHelpingHandMode;
        public string CoopHelpingHandModeId;

        /// <summary>每处营地篝火段内允许的岩台翻坎配额（-1 = 不限次，0 = 禁用，>0 = 每段次数上限；脱困不扣此配额）。</summary>
        public int HelpingHandLedgeQuotaPerSegment;

        /// <summary>原生 EnviroGrab 拉力（微收紧默认：单人 65 / 多人 58）。</summary>
        public float HelpingHandPullForce;

        /// <summary>岩台免按键触发抓取半径（米：单人 3.6m / 多人 3.4m）。</summary>
        public float HelpingHandPullRangeMeters;

        /// <summary>单次拉拽最长持续秒数（单人 2.4s / 多人 2.2s）。</summary>
        public float HelpingHandMaxPullDurationSec;

        /// <summary>对应触发半径的物理抬升增幅（米：单人 2.7m / 多人 2.5m），供 ClimbReachEstimator 同步解算。</summary>
        public float HelpingHandAssistGainMeters;

        /// <summary>单次岩台翻坎完成后的冷却秒数（均衡档：单人 25s / 多人 45s）。</summary>
        public float HelpingHandCooldownSec;

        /// <summary>蛛网/捕蝇草脱困独立冷却秒数（单人 15s / 多人 25s，不扣翻坎配额）。</summary>
        public float HelpingHandUnstickCooldownSec;

        /// <summary>短时攀爬护航单轮最多拉手次数（同时受本段剩余翻坎配额封顶）。</summary>
        public int HelpingHandEscortMaxUses;

        /// <summary>短时攀爬护航单轮最长持续秒数。</summary>
        public float HelpingHandEscortMaxSec;

        /// <summary>多人模式下，岩台翻坎礼让存活未昏迷真人队友的半径（单人 0m / 多人默认 20m，范围 10 - 35m）。</summary>
        public float HelpingHandTeammateYieldMeters;

        /// <summary>多人模式下，陷阱脱困礼让存活未昏迷真人队友的半径（单人 0m / 多人默认 10m）。</summary>
        public float HelpingHandUnstickTeammateYieldMeters;

        /// <summary>当队友正长按伸手（isReaching）时的额外礼让半径增量（默认 +5m）。</summary>
        public float HelpingHandReachingYieldBonusMeters;
    }

    public enum HelpingHandTier
    {
        Strict = 0,
        Balanced = 1,
        Relaxed = 2
    }

    public enum CoopHelpingHandMode
    {
        Stranded = 0,
        TrapOnly = 1,
        Off = 2
    }

    public enum HugAssistTier
    {
        Vanilla = 0,
        Balanced = 1,
        Casual = 2
    }

    public struct HugAssistRules
    {
        public HugAssistTier Tier;
        public string TierId; // "vanilla" | "balanced" | "casual"
        public float ColdReliefPerSec;
        public float HotReliefPerSec;
        public float DrowsyReliefPerSec;
        public float DrowsyReliefInMistPerSec;
        public float GroundedRegenBonusRatio;
        public float LanternEffectMultiplier;
        public float SharedWeightMultiplier;
    }

    /// <summary>
    /// 伴侣能力平衡规则引擎（单人强搭档 / 多人不挤压队友 / 纯伴游预留）：
    /// - 默认 BalanceMode = "auto"：单人房间自动启用 SoloPartner（完整能力）；一旦房间玩家数 > 1，自动切换为 CoopBalanced。
    /// </summary>
    public static class CompanionBalancePolicy
    {
        public const float DefaultCoopHandPlacedReachMeters = 5.5f;
        public const float MinCoopHandPlacedReachMeters = 3.5f;
        public const float MaxCoopHandPlacedReachMeters = 8.0f;

        public const float DefaultCoopHelpingHandYieldMeters = 20.0f;
        public const float MinCoopHelpingHandYieldMeters = 10.0f;
        public const float MaxCoopHelpingHandYieldMeters = 35.0f;

        /// <summary>解析多人平衡档下的手放工具协助半径（始终硬限幅在 3.5m - 8.0m 以守住联机平衡）。</summary>
        public static float ResolveCoopHandPlacedReachMeters(CompanionConfig config)
        {
            float raw = config != null && config.CoopHandPlacedReachMeters != null
                ? config.CoopHandPlacedReachMeters.Value
                : DefaultCoopHandPlacedReachMeters;
            if (float.IsNaN(raw) || float.IsInfinity(raw))
                return DefaultCoopHandPlacedReachMeters;
            return Mathf.Clamp(raw, MinCoopHandPlacedReachMeters, MaxCoopHandPlacedReachMeters);
        }

        public static HelpingHandTier ResolveHelpingHandTier(CompanionConfig config)
        {
            string raw = config != null && config.HelpingHandTier != null && !string.IsNullOrWhiteSpace(config.HelpingHandTier.Value)
                ? config.HelpingHandTier.Value.Trim().ToLowerInvariant()
                : "balanced";
            switch (raw)
            {
                case "strict":
                case "hardcore":
                case "challenge":
                    return HelpingHandTier.Strict;
                case "relaxed":
                case "casual":
                case "cozy":
                    return HelpingHandTier.Relaxed;
                default:
                    return HelpingHandTier.Balanced;
            }
        }

        public static string FormatHelpingHandTierId(HelpingHandTier tier)
        {
            switch (tier)
            {
                case HelpingHandTier.Strict: return "strict";
                case HelpingHandTier.Relaxed: return "relaxed";
                default: return "balanced";
            }
        }

        public static CoopHelpingHandMode ResolveCoopHelpingHandMode(CompanionConfig config)
        {
            string raw = config != null && config.CoopHelpingHandMode != null && !string.IsNullOrWhiteSpace(config.CoopHelpingHandMode.Value)
                ? config.CoopHelpingHandMode.Value.Trim().ToLowerInvariant()
                : "stranded";
            switch (raw)
            {
                case "trap_only":
                case "trap":
                case "unstick_only":
                    return CoopHelpingHandMode.TrapOnly;
                case "off":
                case "disabled":
                case "none":
                    return CoopHelpingHandMode.Off;
                default:
                    return CoopHelpingHandMode.Stranded;
            }
        }

        public static string FormatCoopHelpingHandModeId(CoopHelpingHandMode mode)
        {
            switch (mode)
            {
                case CoopHelpingHandMode.TrapOnly: return "trap_only";
                case CoopHelpingHandMode.Off: return "off";
                default: return "stranded";
            }
        }

        public static float ResolveCoopHelpingHandYieldMeters(CompanionConfig config)
        {
            float raw = config != null && config.CoopHelpingHandYieldMeters != null
                ? config.CoopHelpingHandYieldMeters.Value
                : DefaultCoopHelpingHandYieldMeters;
            if (float.IsNaN(raw) || float.IsInfinity(raw))
                return DefaultCoopHelpingHandYieldMeters;
            return Mathf.Clamp(Mathf.Round(raw), MinCoopHelpingHandYieldMeters, MaxCoopHelpingHandYieldMeters);
        }

        public static int DetectRoomPlayerCount()
        {
            int count = 1;
            try
            {
                if (PhotonNetwork.InRoom && PhotonNetwork.CurrentRoom != null && PhotonNetwork.CurrentRoom.PlayerCount > 0)
                {
                    count = Mathf.Max(count, PhotonNetwork.CurrentRoom.PlayerCount);
                }
            }
            catch { }

            try
            {
                List<Character> chars = PlayerHandler.GetAllPlayerCharacters();
                if (chars != null)
                {
                    int humans = 0;
                    for (int i = 0; i < chars.Count; i++)
                    {
                        if (chars[i] != null && !chars[i].isBot && !chars[i].isScoutmaster)
                            humans++;
                    }
                    if (humans > count) count = humans;
                }
            }
            catch { }

            return count;
        }

        public static CompanionBalanceRules Resolve(CompanionConfig config)
        {
            int playerCount = DetectRoomPlayerCount();
            bool isMultiplayer = playerCount > 1;

            string rawMode = config != null && !string.IsNullOrWhiteSpace(config.BalanceMode.Value)
                ? config.BalanceMode.Value.Trim().ToLowerInvariant()
                : "auto";

            CompanionBalanceProfile profile;
            switch (rawMode)
            {
                case "solo":
                case "solo_partner":
                    profile = CompanionBalanceProfile.SoloPartner;
                    break;
                case "coop":
                case "coop_balanced":
                case "multiplayer":
                    profile = CompanionBalanceProfile.CoopBalanced;
                    break;
                case "banter":
                case "banter_companion":
                case "pure":
                    profile = CompanionBalanceProfile.BanterCompanion;
                    break;
                default:
                    profile = isMultiplayer
                        ? CompanionBalanceProfile.CoopBalanced
                        : CompanionBalanceProfile.SoloPartner;
                    break;
            }

            HelpingHandTier hhTier = ResolveHelpingHandTier(config);
            string hhTierId = FormatHelpingHandTierId(hhTier);
            CoopHelpingHandMode coopHhMode = ResolveCoopHelpingHandMode(config);
            string coopHhModeId = FormatCoopHelpingHandModeId(coopHhMode);
            float coopYieldMeters = ResolveCoopHelpingHandYieldMeters(config);

            switch (profile)
            {
                case CompanionBalanceProfile.CoopBalanced:
                {
                    bool allowLedge = coopHhMode == CoopHelpingHandMode.Stranded;
                    bool allowUnstick = coopHhMode != CoopHelpingHandMode.Off;
                    int coopQuota = 0;
                    float coopCd = 45.0f;
                    int coopEscortUses = 0;
                    float coopEscortSec = 0f;
                    if (allowLedge)
                    {
                        switch (hhTier)
                        {
                            case HelpingHandTier.Strict:
                                coopQuota = 1;
                                coopCd = 60.0f;
                                coopEscortUses = 1;
                                coopEscortSec = 45.0f;
                                break;
                            case HelpingHandTier.Relaxed:
                                coopQuota = 4;
                                coopCd = 25.0f;
                                coopEscortUses = 2;
                                coopEscortSec = 75.0f;
                                break;
                            default:
                                coopQuota = 2;
                                coopCd = 45.0f;
                                coopEscortUses = 1;
                                coopEscortSec = 60.0f;
                                break;
                        }
                    }

                    return new CompanionBalanceRules
                    {
                        Profile = CompanionBalanceProfile.CoopBalanced,
                        ProfileId = "coop_balanced",
                        IsMultiplayerRoom = isMultiplayer,
                        PlayerCount = playerCount,
                        HandPlacedToolMaxRange = ResolveCoopHandPlacedReachMeters(config),
                        AllowAutoGliderDeploy = false,
                        AllowOfflineAutoAid = false,
                        AllowTerrainTools = true,
                        SacrificeInvincibilitySec = 5.0f,
                        AllowHelpingHand = allowLedge || allowUnstick,
                        AllowHelpingHandLedge = allowLedge,
                        AllowHelpingHandUnstick = allowUnstick,
                        HelpingHandTier = hhTier,
                        HelpingHandTierId = hhTierId,
                        CoopHelpingHandMode = coopHhMode,
                        CoopHelpingHandModeId = coopHhModeId,
                        HelpingHandLedgeQuotaPerSegment = coopQuota,
                        HelpingHandPullForce = 58.0f,
                        HelpingHandPullRangeMeters = 3.4f,
                        HelpingHandMaxPullDurationSec = 2.2f,
                        HelpingHandAssistGainMeters = 2.50f,
                        HelpingHandCooldownSec = coopCd,
                        HelpingHandUnstickCooldownSec = 25.0f,
                        HelpingHandEscortMaxUses = coopEscortUses,
                        HelpingHandEscortMaxSec = coopEscortSec,
                        HelpingHandTeammateYieldMeters = coopYieldMeters,
                        HelpingHandUnstickTeammateYieldMeters = Mathf.Min(10.0f, coopYieldMeters),
                        HelpingHandReachingYieldBonusMeters = 5.0f
                    };
                }

                case CompanionBalanceProfile.BanterCompanion:
                    return new CompanionBalanceRules
                    {
                        Profile = CompanionBalanceProfile.BanterCompanion,
                        ProfileId = "banter_companion",
                        IsMultiplayerRoom = isMultiplayer,
                        PlayerCount = playerCount,
                        HandPlacedToolMaxRange = 0f,
                        AllowAutoGliderDeploy = false,
                        AllowOfflineAutoAid = false,
                        AllowTerrainTools = false,
                        SacrificeInvincibilitySec = 5.0f,
                        AllowHelpingHand = false,
                        AllowHelpingHandLedge = false,
                        AllowHelpingHandUnstick = false,
                        HelpingHandTier = hhTier,
                        HelpingHandTierId = hhTierId,
                        CoopHelpingHandMode = coopHhMode,
                        CoopHelpingHandModeId = coopHhModeId,
                        HelpingHandLedgeQuotaPerSegment = 0,
                        HelpingHandPullForce = 0f,
                        HelpingHandPullRangeMeters = 3.4f,
                        HelpingHandMaxPullDurationSec = 0f,
                        HelpingHandAssistGainMeters = 2.50f,
                        HelpingHandCooldownSec = 45.0f,
                        HelpingHandUnstickCooldownSec = 25.0f,
                        HelpingHandEscortMaxUses = 0,
                        HelpingHandEscortMaxSec = 0f,
                        HelpingHandTeammateYieldMeters = 999f,
                        HelpingHandUnstickTeammateYieldMeters = 999f,
                        HelpingHandReachingYieldBonusMeters = 5.0f
                    };

                default:
                {
                    int soloQuota;
                    float soloCd;
                    int soloEscortUses;
                    float soloEscortSec;
                    switch (hhTier)
                    {
                        case HelpingHandTier.Strict:
                            soloQuota = 2;
                            soloCd = 40.0f;
                            soloEscortUses = 1;
                            soloEscortSec = 75.0f;
                            break;
                        case HelpingHandTier.Relaxed:
                            soloQuota = -1;
                            soloCd = 15.0f;
                            soloEscortUses = 3;
                            soloEscortSec = 90.0f;
                            break;
                        default:
                            soloQuota = 4;
                            soloCd = 25.0f;
                            soloEscortUses = 2;
                            soloEscortSec = 90.0f;
                            break;
                    }

                    return new CompanionBalanceRules
                    {
                        Profile = CompanionBalanceProfile.SoloPartner,
                        ProfileId = "solo_partner",
                        IsMultiplayerRoom = isMultiplayer,
                        PlayerCount = playerCount,
                        HandPlacedToolMaxRange = 999f,
                        AllowAutoGliderDeploy = true,
                        AllowOfflineAutoAid = true,
                        AllowTerrainTools = true,
                        SacrificeInvincibilitySec = 8.0f,
                        AllowHelpingHand = true,
                        AllowHelpingHandLedge = true,
                        AllowHelpingHandUnstick = true,
                        HelpingHandTier = hhTier,
                        HelpingHandTierId = hhTierId,
                        CoopHelpingHandMode = coopHhMode,
                        CoopHelpingHandModeId = coopHhModeId,
                        HelpingHandLedgeQuotaPerSegment = soloQuota,
                        HelpingHandPullForce = 65.0f,
                        HelpingHandPullRangeMeters = 3.6f,
                        HelpingHandMaxPullDurationSec = 2.4f,
                        HelpingHandAssistGainMeters = 2.70f,
                        HelpingHandCooldownSec = soloCd,
                        HelpingHandUnstickCooldownSec = 15.0f,
                        HelpingHandEscortMaxUses = soloEscortUses,
                        HelpingHandEscortMaxSec = soloEscortSec,
                        HelpingHandTeammateYieldMeters = 0f,
                        HelpingHandUnstickTeammateYieldMeters = 0f,
                        HelpingHandReachingYieldBonusMeters = 0f
                    };
                }
            }
        }

        public static string FormatProfileDisplayName(CompanionBalanceProfile profile)
        {
            switch (profile)
            {
                case CompanionBalanceProfile.CoopBalanced:
                    return Loc.T("多人平衡档（不挤压队友）", "Co-op Balanced (No Teammate Creep)");
                case CompanionBalanceProfile.BanterCompanion:
                    return Loc.T("纯伴游 / 损友预留档", "Pure Companion / Banter (Reserved)");
                default:
                    return Loc.T("单人搭档档（完整能力）", "Solo Partner (Full Abilities)");
            }
        }

        /// <summary>
        /// 解析 C 键贴贴三档强度规则（锚定《PEAK》原版 Ascents.nightColdRate = 0.005f = 0.50%/s 与池塘迷雾昏睡增速）：
        /// - vanilla（原版还原）：0 空手温控/解困、0 回气加成、提灯 1.00x、负重 100%（减负 0%），仅保留贴贴共享原版持有能力；
        /// - balanced（默认均衡）：空手寒 0.36%/s（低于夜寒 0.50%/s）、热 0.55%/s、昏睡 0.35%/s（迷雾持续施压时自动降为 0.18%/s，绝不压过池塘迷雾）、回气 +10%、提灯 1.12x、负重 88%；
        /// - casual（轻松休闲）：空手寒 1.20%/s、热 1.50%/s、昏睡 0.75%/s（迷雾持续施压时降为 0.35%/s 防站桩免疫）、回气 +20%、提灯 1.25x、负重 75%。
        /// </summary>
        public static HugAssistRules ResolveHugAssist(CompanionConfig config)
        {
            string raw = config != null && config.HugAssistTier != null && !string.IsNullOrWhiteSpace(config.HugAssistTier.Value)
                ? config.HugAssistTier.Value.Trim().ToLowerInvariant()
                : "balanced";

            switch (raw)
            {
                case "vanilla":
                case "strict":
                case "purist":
                    return new HugAssistRules
                    {
                        Tier = HugAssistTier.Vanilla,
                        TierId = "vanilla",
                        ColdReliefPerSec = 0f,
                        HotReliefPerSec = 0f,
                        DrowsyReliefPerSec = 0f,
                        DrowsyReliefInMistPerSec = 0f,
                        GroundedRegenBonusRatio = 0f,
                        LanternEffectMultiplier = 1.00f,
                        SharedWeightMultiplier = 1.00f
                    };

                case "casual":
                case "cozy":
                case "relaxed":
                    return new HugAssistRules
                    {
                        Tier = HugAssistTier.Casual,
                        TierId = "casual",
                        ColdReliefPerSec = 0.012f,
                        HotReliefPerSec = 0.015f,
                        DrowsyReliefPerSec = 0.0075f,
                        DrowsyReliefInMistPerSec = 0.0035f,
                        GroundedRegenBonusRatio = 0.20f,
                        LanternEffectMultiplier = 1.25f,
                        SharedWeightMultiplier = 0.75f
                    };

                default:
                    return new HugAssistRules
                    {
                        Tier = HugAssistTier.Balanced,
                        TierId = "balanced",
                        ColdReliefPerSec = 0.0036f,
                        HotReliefPerSec = 0.0055f,
                        DrowsyReliefPerSec = 0.0035f,
                        DrowsyReliefInMistPerSec = 0.0018f,
                        GroundedRegenBonusRatio = 0.10f,
                        LanternEffectMultiplier = 1.12f,
                        SharedWeightMultiplier = 0.88f
                    };
            }
        }

        public static string FormatHugAssistSummary(HugAssistRules rules)
        {
            switch (rules.Tier)
            {
                case HugAssistTier.Vanilla:
                    return Loc.T(
                        "原版还原：无空手恒温/解困/回气  |  提灯 1.00x  |  共享负重 100%（仅贴贴共享持有能力）",
                        "Vanilla: No bare hug buff  |  Lantern 1.00x  |  100% Weight (pure held-item share)");
                case HugAssistTier.Casual:
                    return Loc.T(
                        "轻松休闲：寒 1.2%  热 1.5%  睡 0.75%/s(雾内0.35%)  |  回气 +20%  |  提灯 1.25x  |  负重 75%",
                        "Casual: Cold 1.2%  Hot 1.5%  Drowsy 0.75%/s (0.35% mist)  |  Regen +20%  |  Lantern 1.25x  |  75% Wt");
                default:
                    return Loc.T(
                        "均衡探索：寒 0.36%  热 0.55%  睡 0.35%/s(雾内0.18%)  |  回气 +10%  |  提灯 1.12x  |  负重 88%",
                        "Balanced: Cold 0.36%  Hot 0.55%  Drowsy 0.35%/s (0.18% mist)  |  Regen +10%  |  Lantern 1.12x  |  88% Wt");
            }
        }

        public static string FormatHelpingHandSummary(CompanionConfig config, CompanionBalanceRules rules)
        {
            if (rules.Profile == CompanionBalanceProfile.BanterCompanion)
            {
                return Loc.T(
                    "纯伴游档：已关闭岩台翻坎与陷阱脱困",
                    "Banter Profile: Ledge lift and trap unstick disabled");
            }

            string tierZh = rules.HelpingHandTier == HelpingHandTier.Strict
                ? "严苛挑战"
                : (rules.HelpingHandTier == HelpingHandTier.Relaxed ? "轻松搭档" : "均衡探索");
            string tierEn = rules.HelpingHandTier == HelpingHandTier.Strict
                ? "Strict"
                : (rules.HelpingHandTier == HelpingHandTier.Relaxed ? "Relaxed" : "Balanced");

            string soloQuotaZh = rules.HelpingHandTier == HelpingHandTier.Strict
                ? "2次/篝火 40s"
                : (rules.HelpingHandTier == HelpingHandTier.Relaxed ? "不限次 15s" : "4次/篝火 25s");
            string soloQuotaEn = rules.HelpingHandTier == HelpingHandTier.Strict
                ? "2/fire 40s"
                : (rules.HelpingHandTier == HelpingHandTier.Relaxed ? "Unlimited 15s" : "4/fire 25s");

            string coopPartZh;
            string coopPartEn;
            if (rules.CoopHelpingHandMode == CoopHelpingHandMode.Off)
            {
                coopPartZh = "多人关闭";
                coopPartEn = "Co-op Off";
            }
            else if (rules.CoopHelpingHandMode == CoopHelpingHandMode.TrapOnly)
            {
                coopPartZh = "多人仅脱困(>10m落单)";
                coopPartEn = "Co-op Trap-Only (>10m)";
            }
            else
            {
                int coopQ = rules.HelpingHandTier == HelpingHandTier.Strict
                    ? 1
                    : (rules.HelpingHandTier == HelpingHandTier.Relaxed ? 4 : 2);
                int coopCd = rules.HelpingHandTier == HelpingHandTier.Strict
                    ? 60
                    : (rules.HelpingHandTier == HelpingHandTier.Relaxed ? 25 : 45);
                float yieldM = ResolveCoopHelpingHandYieldMeters(config);
                coopPartZh = $"多人落单 >{yieldM:0}m {coopQ}次/篝火 {coopCd}s";
                coopPartEn = $"Co-op >{yieldM:0}m {coopQ}/fire {coopCd}s";
            }

            return Loc.T(
                $"{tierZh}：单人 {soloQuotaZh} (3.6m/力65)  |  {coopPartZh}  |  脱困不扣次数",
                $"{tierEn}: Solo {soloQuotaEn} (3.6m/F65)  |  {coopPartEn}  |  Unstick free");
        }
    }
}
