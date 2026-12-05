using BepInEx.Configuration;
using UnityEngine;

namespace PeakCompanion.Config
{
    public sealed class CompanionConfig
    {
        public ConfigEntry<bool> Enabled { get; }
        public ConfigEntry<string> CompanionName { get; }
        public ConfigEntry<string> UiLanguage { get; }
        public ConfigEntry<string> BalanceMode { get; }
        public ConfigEntry<string> HugAssistTier { get; }
        public ConfigEntry<float> CoopHandPlacedReachMeters { get; }
        public ConfigEntry<string> VisualMode { get; }
        public ConfigEntry<string> GlbFileName { get; }
        public ConfigEntry<float> CompanionScale { get; }
        public ConfigEntry<bool> FollowPlayerColor { get; }
        public ConfigEntry<string> CustomColorHex { get; }

        // 可选 Live2D (Spout2) 兼容配置（默认不强制启用；仅在 VisualMode=live2d_spout2 或主动开启肖像气泡时生效）
        public ConfigEntry<string> SpoutSenderName { get; }
        public ConfigEntry<bool> SpoutFlipY { get; }
        public ConfigEntry<float> SpoutBodyZoom { get; }
        public ConfigEntry<float> SpoutBodyCenterX { get; }
        public ConfigEntry<float> SpoutBodyCenterY { get; }
        public ConfigEntry<float> SpoutBodyAspect { get; }
        public ConfigEntry<float> SpoutPortraitZoom { get; }
        public ConfigEntry<float> SpoutPortraitCenterX { get; }
        public ConfigEntry<float> SpoutPortraitCenterY { get; }
        public ConfigEntry<bool> Live2DBubblePortrait { get; }
        public ConfigEntry<bool> Live2DBubblePortraitWithOtherModels { get; }
        public ConfigEntry<string> Live2DBubblePlacement { get; }
        public ConfigEntry<bool> BubbleWorldDepthMode { get; }

        // 损友双向受击与主动整活
        public ConfigEntry<string> MischiefMode { get; }
        public ConfigEntry<bool> EnableCompanionHitReaction { get; }
        public ConfigEntry<float> PrankThrowCooldownSec { get; }
        public ConfigEntry<bool> AutoClearPrankWatchOnThrow { get; }

        // 动态左右侧与明显偏慢的缓变跟随参数
        public ConfigEntry<bool> DynamicSide { get; }
        public ConfigEntry<float> SideSwitchHysteresis { get; }
        public ConfigEntry<float> AnchorRight { get; }
        public ConfigEntry<float> AnchorUp { get; }
        public ConfigEntry<float> AnchorForward { get; }
        public ConfigEntry<float> LazyYawSmoothSec { get; }
        public ConfigEntry<float> LazyYawMaxDegPerSec { get; }
        public ConfigEntry<float> LazyYawDeadzoneDeg { get; }
        public ConfigEntry<float> GazePauseAngleDeg { get; }
        public ConfigEntry<float> LazyPosBaseSpeed { get; }
        public ConfigEntry<float> LazyPosDistanceFactor { get; }
        public ConfigEntry<float> LazyPosMaxSpeed { get; }
        public ConfigEntry<float> BobAmplitude { get; }
        public ConfigEntry<float> BobFrequency { get; }

        // 专属交互键（贴附屏幕角 / 短按解除 / 长按丢出 / 面向按住开 1 格背包）与游戏内面板快捷键
        public ConfigEntry<string> CompanionActionKey { get; }
        public ConfigEntry<string> PanelToggleHotkey { get; }
        public ConfigEntry<float> ThrowHoldThresholdSec { get; }
        public ConfigEntry<float> BagHoldThresholdSec { get; }
        public ConfigEntry<float> MinThrowSpeed { get; }
        public ConfigEntry<float> MaxThrowSpeed { get; }
        public ConfigEntry<float> ThrowReturnDelaySec { get; }
        public ConfigEntry<float> ReturnBaseSpeed { get; }
        public ConfigEntry<float> ReturnDistanceFactor { get; }
        public ConfigEntry<float> ReturnMaxSpeed { get; }

        // 鼠标中键标记飞行（暂不通知桌宠）
        public ConfigEntry<bool> EnablePingFly { get; }
        public ConfigEntry<float> PingHoldDurationSec { get; }
        public ConfigEntry<float> PingMaxDistance { get; }

        // 日常「拉一把」攀爬协助（混合双轨：仅认真实可站立岩台翻坎 + 蛛网/捕蝇草拽脱困；在线模式严格默认不作为）
        public ConfigEntry<bool> EnableHelpingHand { get; }
        public ConfigEntry<bool> OfflineAutoHelpingHand { get; }
        public ConfigEntry<string> HelpingHandTier { get; }
        public ConfigEntry<string> CoopHelpingHandMode { get; }
        public ConfigEntry<float> CoopHelpingHandYieldMeters { get; }

        // 叙事兜底机制一（每局限 1 次）：高空致死攀爬预警 -> 自动临时预备消除推理延迟（伴侣仍可 disarm 撤回或 grab 立即出手）
        public ConfigEntry<bool> GripAutoArmOnLethalRisk { get; }
        public ConfigEntry<float> GripAlertStaminaThreshold { get; }
        public ConfigEntry<float> GripTriggerSlideDelaySec { get; }
        public ConfigEntry<float> GripStableSec { get; }
        public ConfigEntry<float> GripCrackIntervalSec { get; }
        public ConfigEntry<int> GripCracksToBreak { get; }
        public ConfigEntry<float> GripSafeDisarmHoldSec { get; }
        public ConfigEntry<float> GripSafeClearanceKeepMeters { get; }
        public ConfigEntry<float> GripDespawnAfterReleaseSec { get; }
        public ConfigEntry<string> GripVisualMode { get; }
        public ConfigEntry<string> TrueFormGripGlb { get; }
        public ConfigEntry<string> TrueFormGripImage { get; }
        public ConfigEntry<bool> OfflineAutoGripRescue { get; }

        // 叙事兜底机制二（每局限 1 次）：真性死亡晕倒 -> 伴侣自主决定牺牲复活，与玩家融为一体直至下一篝火重逢
        public ConfigEntry<float> SacrificeDecisionGraceSec { get; }
        public ConfigEntry<bool> OfflineAutoSacrificeRevive { get; }

        // 离线独立模式（未运行 Coopanion/Cortico 时仍可独立游玩使用，全部功能均为独立可配置项）
        public ConfigEntry<bool> EnableOfflineAutoAid { get; }
        public ConfigEntry<bool> OfflineDoublePingUse { get; }
        public ConfigEntry<bool> OfflineAutoFood { get; }
        public ConfigEntry<bool> OfflineAutoMedical { get; }
        public ConfigEntry<bool> OfflineAutoStamina { get; }
        public ConfigEntry<bool> OfflineAutoPluck { get; }
        public ConfigEntry<bool> OfflineAutoLantern { get; }
        public ConfigEntry<string> OfflinePrankRetaliate { get; }
        public ConfigEntry<bool> EnableOfflineBubbles { get; }

        public ConfigEntry<string> BridgeHost { get; }
        public ConfigEntry<int> BridgePort { get; }
        public ConfigEntry<string> BridgeToken { get; }
        public ConfigEntry<float> StateSampleIntervalSec { get; }

        public ConfigEntry<bool> EnablePhotonSync { get; }
        public ConfigEntry<int> PhotonEventCode { get; }
        public ConfigEntry<float> PhotonSyncHz { get; }

        public ConfigEntry<int> ScoutDefaultWidth { get; }
        public ConfigEntry<int> ScoutDefaultHeight { get; }

        // v0.2 语音管线预留配置（独立于玩家麦克风）
        public ConfigEntry<bool> EnableVoiceOutput { get; }
        public ConfigEntry<float> VoiceOutputVolume { get; }
        public ConfigEntry<bool> EnableVoiceCapture { get; }
        public ConfigEntry<string> VoiceCaptureScope { get; }
        public ConfigEntry<string> VoicePushToWakeKey { get; }
        public ConfigEntry<float> TeammateVoiceMaxDistance { get; }
        public ConfigEntry<int> MaxActiveTeammateVoiceTracks { get; }

        public ConfigEntry<bool> VerboseLogging { get; }

        public Vector3 FollowOffset => new Vector3(AnchorRight.Value, AnchorUp.Value, AnchorForward.Value);

        public byte SafePhotonEventCode
        {
            get
            {
                int v = Mathf.Clamp(PhotonEventCode.Value, 1, 199);
                return (byte)v;
            }
        }

        public static Color ParseColorHex(string hex, Color fallback)
        {
            if (string.IsNullOrWhiteSpace(hex)) return fallback;
            string s = hex.Trim();
            if (!s.StartsWith("#")) s = "#" + s;
            if (ColorUtility.TryParseHtmlString(s, out Color parsed))
            {
                parsed.a = 1f;
                return parsed;
            }
            return fallback;
        }

        public static string ToColorHex(Color c)
        {
            return "#" + ColorUtility.ToHtmlStringRGB(c);
        }

        public CompanionConfig(ConfigFile cfg)
        {
            Enabled = cfg.Bind("General", "Enabled", true,
                "是否启用 PEAK 悬浮伴侣 Mod。");
            CompanionName = cfg.Bind("General", "CompanionName", "",
                "伴侣在游戏内与联机同步中显示的名称。");
            UiLanguage = cfg.Bind("General", "UiLanguage", "auto",
                "面板与离线提示语言：auto（自动跟随 PEAK 游戏语言）/ zh（简体中文）/ en（English）。");
            BalanceMode = cfg.Bind("General", "BalanceMode", "auto",
                "伴侣能力平衡模式：auto（默认：单人完整搭档 / 多人房间自动切换联机平衡档，不挤压队友定位）/ solo_partner（始终单人搭档）/ coop_balanced（始终联机平衡）/ banter_companion（纯伴游/损友预留档）。");
            HugAssistTier = cfg.Bind("General", "HugAssistTier", "balanced",
                "C 键贴贴辅助强度档位：vanilla（原版还原：无空手恒温/解困/回气、提灯 1.00x、负重 100%，仅共享原版持有能力）/ balanced（默认均衡：空手寒 0.36%/s 低于夜寒 0.50%/s、热 0.55%/s、昏睡 0.35%/s 雾内降为 0.18%/s、回气 +10%、提灯 1.12x、负重 88%）/ casual（轻松休闲：空手寒 1.20%/s、热 1.50%/s、昏睡 0.75%/s 雾内降为 0.35%/s、回气 +20%、提灯 1.25x、负重 75%）。");
            CoopHandPlacedReachMeters = cfg.Bind("General", "CoopHandPlacedReachMeters", 5.5f,
                new ConfigDescription(
                    "多人平衡档下，伴侣协助安放手放工具（普通绳卷、岩钉、信号弹、便携装置）的最大距离（米）。原版手放绳卷为 5.0m，默认 5.5m，平衡硬上限 8.0m（范围 3.5 - 8.0m）。",
                    new AcceptableValueRange<float>(3.5f, 8.0f)));
            VisualMode = cfg.Bind("Visual", "VisualMode", "placeholder",
                "伴侣外观模式：placeholder（内置默认 3D 模型）/ billboard（本地立绘 PNG）/ glb（自定义 3D 模型 .glb）/ live2d_spout2（可选 Live2D Spout2 实时透明画面）。");
            GlbFileName = cfg.Bind("Visual", "GlbFileName", "companion.glb",
                "glb 模式下 models/ 目录内的自定义模型文件名。");
            CompanionScale = cfg.Bind("Visual", "CompanionScale", 0.34f,
                "伴侣整体缩放比例（建议 0.25 - 0.8）。");
            FollowPlayerColor = cfg.Bind("Visual", "FollowPlayerColor", true,
                "内置默认 3D 模型是否自动跟随玩家当前角色肤色（仅换主色并保留白肚/白帽/金边，多人房间天然区分各玩家伴侣）。");
            CustomColorHex = cfg.Bind("Visual", "CustomColorHex", "#6CC9F0",
                "关闭「跟随玩家肤色」时内置默认 3D 模型的自定义主色（#RRGGBB）。");

            SpoutSenderName = cfg.Bind("Live2D", "SpoutSenderName", "",
                "指定 Spout2 发送端名称；留空则自动优先选择 VTube Studio 或当前活跃 Spout2 发送端。");
            SpoutFlipY = cfg.Bind("Live2D", "SpoutFlipY", true,
                "Spout2 共享贴图是否上下翻转（VTube Studio / 标准 D3D11 Spout2 默认需开启）。");
            SpoutBodyZoom = cfg.Bind("Live2D", "SpoutBodyZoom", 1.15f,
                "3D 悬浮 Live2D 全身/半身裁剪缩放（1.0 = 完整画面高度，越大越放大）。");
            SpoutBodyCenterX = cfg.Bind("Live2D", "SpoutBodyCenterX", 0.50f,
                "3D 悬浮 Live2D 裁剪水平中心（0.0 - 1.0，默认 0.50）。");
            SpoutBodyCenterY = cfg.Bind("Live2D", "SpoutBodyCenterY", 0.50f,
                "3D 悬浮 Live2D 裁剪垂直中心（0.0 - 1.0，默认 0.50）。");
            SpoutBodyAspect = cfg.Bind("Live2D", "SpoutBodyAspect", 0.78f,
                "3D 悬浮 Live2D 画面宽高比（默认 0.78，适合半身/全身立绘）。");
            SpoutPortraitZoom = cfg.Bind("Live2D", "SpoutPortraitZoom", 1.85f,
                "《PEAK》手账气泡左侧实时头像框的裁剪缩放（越大越聚焦脸部）。");
            SpoutPortraitCenterX = cfg.Bind("Live2D", "SpoutPortraitCenterX", 0.50f,
                "气泡头像框裁剪水平中心（0.0 - 1.0，默认 0.50）。");
            SpoutPortraitCenterY = cfg.Bind("Live2D", "SpoutPortraitCenterY", 0.68f,
                "气泡头像框裁剪垂直中心（0.0 - 1.0，默认 0.68 偏头脸区域）。");
            Live2DBubblePortrait = cfg.Bind("Live2D", "Live2DBubblePortrait", true,
                "在 Live2D (Spout2) 模式下，气泡自动切换为《PEAK》童子军手账风实时肖像对话卡。");
            Live2DBubblePortraitWithOtherModels = cfg.Bind("Live2D", "Live2DBubblePortraitWithOtherModels", false,
                "可选混搭：使用默认小鱼 / .glb / 2D 立绘作为 3D 本体时，也在气泡左侧接入 Spout2 Live2D 实时头像（默认关闭，不强行启用）。");
            Live2DBubblePlacement = cfg.Bind("Live2D", "Live2DBubblePlacement", "head",
                "肖像气泡锚点位置：head（默认跟随伴侣头顶 / 贴屏上方）/ hud_corner（固定停靠屏幕左下角探险卡片位，避开体力条）。");
            BubbleWorldDepthMode = cfg.Bind("Visual", "BubbleWorldDepthMode", true,
                "开启后，伴侣头顶说话气泡统一接入 URP 后处理后硬件深度遮挡与环境光照/雾效（所有外观通用，完全真实遮挡且文字依然锐利）；关闭则回退至传统屏顶 HUD 气泡。");

            MischiefMode = cfg.Bind("Interaction", "MischiefMode", "playful",
                "伴侣损友整活尺度：off（仅保留被砸受击反应，不主动坑人）/ playful（默认轻度整活：仅限具备真实击倒/滑倒整蛊效果的安全道具，目标站稳安全地面时出手）/ chaotic（混乱损友档：解禁仙人球、毒蝎子、蜂巢与点燃炸药等，由伴侣性格自主决定）。");
            EnableCompanionHitReaction = cfg.Bind("Interaction", "EnableCompanionHitReaction", true,
                "开启后，玩家或队友高速蓄力扔出的道具可真实砸中伴侣，触发弹飞翻滚、沾霜/扎刺/头晕异常反应并实时通知桌宠（普通拿起/轻放道具不会误伤）。");
            PrankThrowCooldownSec = cfg.Bind("Interaction", "PrankThrowCooldownSec", 0.0f,
                "伴侣在线主动整活出手后的冷却时间（秒，默认 0 = 关闭使坏冷却；设为正数可按需开启冷却）。");
            AutoClearPrankWatchOnThrow = cfg.Bind("Interaction", "AutoClearPrankWatchOnThrow", false,
                "伴侣成功丢出整蛊道具后是否自动清除「使坏备忘」状态（默认 false：不自动清除并保留原备忘时间，仅由桌宠明确调用 cancel_watch 时取消）。");

            DynamicSide = cfg.Bind("Follow", "DynamicSide", true,
                "开启后伴侣会根据当前方位就近停靠在玩家左侧或右侧，不再生硬固定只飞右侧。");
            SideSwitchHysteresis = cfg.Bind("Follow", "SideSwitchHysteresis", 0.45f,
                "动态切换左右侧的防抖滞回阈值（米），防止玩家微晃视角时伴侣左右反复横跳。");
            AnchorRight = cfg.Bind("Follow", "AnchorRight", 0.56f,
                "悬浮侧向距离（米），动态左右侧模式下左侧取负值、右侧取正值。");
            AnchorUp = cfg.Bind("Follow", "AnchorUp", 0.06f,
                "默认悬浮相对玩家眼部的垂直偏移（米）。");
            AnchorForward = cfg.Bind("Follow", "AnchorForward", 0.96f,
                "默认悬浮在玩家前方的偏移（米），保证第一人称下自然可见。");

            LazyYawSmoothSec = cfg.Bind("Follow", "LazyYawSmoothSec", 2.4f,
                "玩家转身时伴侣绕行调整方位的缓变时长（秒），明显偏慢。");
            LazyYawMaxDegPerSec = cfg.Bind("Follow", "LazyYawMaxDegPerSec", 52.0f,
                "伴侣绕玩家调整方位的最大角速度（度/秒）。");
            LazyYawDeadzoneDeg = cfg.Bind("Follow", "LazyYawDeadzoneDeg", 60.0f,
                "玩家静止原地转头在此角度内时伴侣几乎停在原位。");
            GazePauseAngleDeg = cfg.Bind("Follow", "GazePauseAngleDeg", 20.0f,
                "当玩家准星朝向伴侣落在该进入角度内时，伴侣停在原地并转过来与玩家对视（自动附带 +9° 退出迟滞防鬼畜）。");
            // 迁移旧版过宽默认值 42°（该值大于默认悬停侧偏角 30.3°，会导致玩家直视前方时伴侣也误判对视）
            if (Mathf.Approximately(GazePauseAngleDeg.Value, 42.0f))
            {
                GazePauseAngleDeg.Value = 20.0f;
            }
            LazyPosBaseSpeed = cfg.Bind("Follow", "LazyPosBaseSpeed", 0.45f,
                "伴侣近距离缓跟基础速度（米/秒），越近越慢。");
            LazyPosDistanceFactor = cfg.Bind("Follow", "LazyPosDistanceFactor", 0.72f,
                "跟随速度随距离增长的系数（远快近慢）。");
            LazyPosMaxSpeed = cfg.Bind("Follow", "LazyPosMaxSpeed", 14.0f,
                "跟随追赶的最高速度上限（米/秒）。");

            BobAmplitude = cfg.Bind("Follow", "BobAmplitude", 0.055f,
                "上下呼吸浮动幅度（米）。");
            BobFrequency = cfg.Bind("Follow", "BobFrequency", 2.0f,
                "上下呼吸浮动角频率。");

            CompanionActionKey = cfg.Bind("Interaction", "CompanionActionKey", "C",
                "伴侣专属交互键（默认 C，可在游戏内面板改为 Mouse4 / Mouse5 / V / G 等任意 KeyCode）。\n" +
                "未附着短按=贴附屏幕角；已附着短按=轻放回左/右侧；已附着长按=蓄力丢出；面向伴侣长按=打开/存取伴侣 1 格背包。");
            PanelToggleHotkey = cfg.Bind("Interaction", "PanelToggleHotkey", "Alt+C",
                "游戏内伴侣设置/导入/桥接诊断面板的呼出快捷键（默认 Alt+C，支持单键如 F6 或 Alt/Ctrl/Shift 组合键）。");
            ThrowHoldThresholdSec = cfg.Bind("Interaction", "ThrowHoldThresholdSec", 0.28f,
                "已贴附屏幕角时，长按专属键超过该时长（秒）进入抛物线蓄力丢出；短按则温柔解除附着不丢出。");
            BagHoldThresholdSec = cfg.Bind("Interaction", "BagHoldThresholdSec", 0.36f,
                "面向悬浮中的伴侣长按专属键超过该时长（秒）触发伴侣 1 格背包存入或打开背包操作窗。");
            MinThrowSpeed = cfg.Bind("Interaction", "MinThrowSpeed", 7.0f,
                "刚触发蓄力丢出时的最小初速度（米/秒）。");
            MaxThrowSpeed = cfg.Bind("Interaction", "MaxThrowSpeed", 19.5f,
                "蓄满力丢出伴侣的最大初速度（米/秒）。");
            ThrowReturnDelaySec = cfg.Bind("Interaction", "ThrowReturnDelaySec", 2.0f,
                "丢出伴侣后在外飞翔/落地停留的最短时间（秒），随后缓慢飞回玩家身边。");
            ReturnBaseSpeed = cfg.Bind("Interaction", "ReturnBaseSpeed", 0.55f,
                "丢出或标记后飞回玩家身边时的近距离基础速度（米/秒）。");
            ReturnDistanceFactor = cfg.Bind("Interaction", "ReturnDistanceFactor", 0.42f,
                "飞回速度随距离增长的系数（远快近慢）。");
            ReturnMaxSpeed = cfg.Bind("Interaction", "ReturnMaxSpeed", 12.5f,
                "飞回玩家身边的最高巡航速度（米/秒）。");

            EnablePingFly = cfg.Bind("Ping", "EnablePingFly", true,
                "玩家按鼠标中键标记位置时，伴侣自动飞往该标记点悬停观察一段时间再缓慢飞回（暂不通知桌宠）。");
            PingHoldDurationSec = cfg.Bind("Ping", "PingHoldDurationSec", 7.0f,
                "伴侣飞到中键标记点后的悬停停留时长（秒）。");
            PingMaxDistance = cfg.Bind("Ping", "PingMaxDistance", 22.0f,
                "伴侣响应中键标记飞行的最大牵引半径（米，建议 10 - 35 米；超出该距离的适中标记会飞至上限处遥望，极远山顶标记则自动忽略）。");

            EnableHelpingHand = cfg.Bind("HelpingHand", "EnableHelpingHand", true,
                "是否启用日常「拉一把」攀爬协助（仅认真实可站立岩台翻坎与蛛网/捕蝇草拽脱困；在线模式严格默认不作为，由桌宠主动伸手或开启短时护航）。");
            OfflineAutoHelpingHand = cfg.Bind("HelpingHand", "OfflineAutoHelpingHand", true,
                "纯离线模式（未连接 Cortico/Coopanion）下，是否按当前平衡档在上方真实岩台或被蛛网/捕蝇草困住时自动伸手拉一把。");
            HelpingHandTier = cfg.Bind("HelpingHand", "HelpingHandTier", "balanced",
                "拉一把强度档位（按营地篝火分段刷新配额，陷阱脱困不扣翻坎配额）：strict（严苛挑战：单人2次/段 40s冷却，多人落单1次/段 60s冷却）/ balanced（默认均衡：单人4次/段 25s冷却，多人落单2次/段 45s冷却）/ relaxed（轻松搭档：单人不限次 15s冷却，多人落单4次/段 25s冷却）。");
            CoopHelpingHandMode = cfg.Bind("HelpingHand", "CoopHelpingHandMode", "stranded",
                "多人房间拉一把策略：stranded（默认落单救急：存活队友超出礼让半径才允许翻坎并受每段限次约束）/ trap_only（仅陷阱脱困：多人禁用岩台翻坎，只保留蛛网/捕蝇草落单脱困）/ off（多人完全关闭拉一把）。");
            CoopHelpingHandYieldMeters = cfg.Bind("HelpingHand", "CoopHelpingHandYieldMeters", 20.0f,
                new ConfigDescription(
                    "多人落单救急模式下，玩家周围此半径（米）内存在存活未昏迷真人队友时自动礼让不抢拉（默认 20m，范围 10 - 35m）。",
                    new AcceptableValueRange<float>(10.0f, 35.0f)));

            GripAutoArmOnLethalRisk = cfg.Bind("FallbackRescue", "GripAutoArmOnLethalRisk", true,
                "检测到高空致死攀爬风险并推送给桌宠时，是否立即自动开启临时抓手预备（默认 true，0ms 消除 LLM 推理延迟防止落手太晚；伴侣仍可随时调用 disarm 主动撤回或 grab 立即出手）。");
            GripAlertStaminaThreshold = cfg.Bind("FallbackRescue", "GripAlertStaminaThreshold", 0.40f,
                "高空致死攀爬预警的体力阈值（0.10 - 0.90，默认 0.40 即 40%）：仅在经真实物理公式判定此刻摔落必死且无自动降落伞、总体力降至该阈值以下时向桌宠推送警报。");
            GripTriggerSlideDelaySec = cfg.Bind("FallbackRescue", "GripTriggerSlideDelaySec", 0.35f,
                "已开启预备（或离线模式）时，攀爬体力打叉后持续下滑多少秒触发抓手（默认 0.35 秒，既防刚松手误触又足够快）。");
            GripStableSec = cfg.Bind("FallbackRescue", "GripStableSec", 1.4f,
                "抓住玩家双手后的初期稳住时长（秒，默认 1.4 秒），之后按 GripCrackIntervalSec 进入逐段风化打滑。");
            GripCrackIntervalSec = cfg.Bind("FallbackRescue", "GripCrackIntervalSec", 1.2f,
                "进入风化打滑阶段后每段裂解震屏与下沉的间隔（秒，可配 0.5 - 4.0，默认 1.2 秒，4 段风化约 5 秒完整缓冲）。");
            GripCracksToBreak = cfg.Bind("FallbackRescue", "GripCracksToBreak", 4,
                "风化打滑总段数（对齐原版风化岩钉 4 段，第 4 段脱手并保留原生岩壁重抓）。");
            GripSafeDisarmHoldSec = cfg.Bind("FallbackRescue", "GripSafeDisarmHoldSec", 3.5f,
                "安全着陆或脱离致死高度后需连续保持安全多少秒才自动关闭抓手预备（默认 3.5 秒，防止爬山途中轻踩小凸台误关预备）。");
            GripSafeClearanceKeepMeters = cfg.Bind("FallbackRescue", "GripSafeClearanceKeepMeters", 8.0f,
                "脚下净空仍大于该米数（或仍判定致死）时，即使短暂站上岩壁小落脚点也会继续维持预备，直到持续稳站且体力恢复至 90% 以上才解除。");
            GripDespawnAfterReleaseSec = cfg.Bind("FallbackRescue", "GripDespawnAfterReleaseSec", 5.0f,
                "玩家主动离开临时抓手挂点后，挂点持续多少秒自动消散（默认 5 秒）。");
            GripVisualMode = cfg.Bind("FallbackRescue", "GripVisualMode", "native_golden",
                "绝境抓手外观样式：native_golden（默认开箱即用：复用《PEAK》原版手臂网格 + 半透明金色光灵渲染）/ custom（优先使用自定义 models/grip_hand.glb 或 assets/true_form_grip.png）/ light_wings（经典光翼与光带）。");
            TrueFormGripGlb = cfg.Bind("FallbackRescue", "TrueFormGripGlb", "grip_hand.glb",
                "custom 样式下 models/ 目录中用于绝境抓手的自定义 3D 手部模型（.glb）。");
            TrueFormGripImage = cfg.Bind("FallbackRescue", "TrueFormGripImage", "true_form_grip.png",
                "custom 样式下 assets/ 目录中用于绝境抓手的 2D 立绘 PNG。");
            OfflineAutoGripRescue = cfg.Bind("FallbackRescue", "OfflineAutoGripRescue", true,
                "离线模式（未连接 Coopanion）下，在高空致死攀爬力竭打叉时是否自动触发 1 次抓手兜底。");

            SacrificeDecisionGraceSec = cfg.Bind("FallbackRescue", "SacrificeDecisionGraceSec", 10.0f,
                "在线模式下真性死亡倒计时接近终点时，最多缓冲多少秒等待桌宠决策是否牺牲复活（显式声明给模型，超时或拒绝立刻放行死亡）。");
            OfflineAutoSacrificeRevive = cfg.Bind("FallbackRescue", "OfflineAutoSacrificeRevive", true,
                "离线模式（未连接 Coopanion）下，是否在真性死亡倒计时最后几秒自动触发一次伴侣牺牲复活（每局限 1 次，直至下一篝火重逢）。");

            EnableOfflineAutoAid = cfg.Bind("Offline", "EnableOfflineAutoAid", true,
                "离线独立自动辅助总开关（未连接 Cortico/Coopanion 时控制各项自动照料）。");
            OfflineDoublePingUse = cfg.Bind("Offline", "OfflineDoublePingUse", true,
                "离线模式：伴侣飞抵标记点后，短时间内再次连标两次同一位置即立刻使用或部署背包道具。");
            OfflineAutoFood = cfg.Bind("Offline", "OfflineAutoFood", true,
                "离线模式：零浪费智能自动喂食（仅限纯有益食物，在饥饿度足以完全吸收食物回复量或重度饥饿/晕倒时才自动喂食）。");
            OfflineAutoMedical = cfg.Bind("Offline", "OfflineAutoMedical", true,
                "离线模式：零浪费智能自动医疗（单项药按对应负面状态比例触发；医疗箱/万灵药等全清高价值道具仅在危急或晕倒时使用）。");
            OfflineAutoStamina = cfg.Bind("Offline", "OfflineAutoStamina", true,
                "离线模式：攀爬悬空且总体力耗尽（<=15%）时，自动使用背包里的体力补给或友好号角。");
            OfflineAutoPluck = cfg.Bind("Offline", "OfflineAutoPluck", true,
                "离线模式：站稳地面时自动拔除玩家身上黏附的仙人球、荆棘、蜱虫等附着物。");
            OfflineAutoLantern = cfg.Bind("Offline", "OfflineAutoLantern", true,
                "离线模式：背包存有提灯/火把/蜡烛时，在暗处或迷雾区自动点亮，回到明亮日光区片刻后自动熄灭省燃料。");
            OfflinePrankRetaliate = cfg.Bind("Offline", "OfflinePrankRetaliate", "retaliate_only",
                "离线模式损友打闹行为：off（不主动扔物）/ retaliate_only（仅被砸后用安全道具反击一次）/ playful_auto（偶尔在机场或安全地面主动丢安全道具）。");
            EnableOfflineBubbles = cfg.Bind("Offline", "EnableOfflineBubbles", true,
                "离线模式下伴侣互动、存取背包或自动辅助时是否弹出简短气泡提示。");

            BridgeHost = cfg.Bind("Bridge", "Host", "127.0.0.1",
                "本地桥接监听地址（默认仅绑定 127.0.0.1）。");
            BridgePort = cfg.Bind("Bridge", "Port", 18765,
                "本地 WebSocket/HTTP 桥接端口，需与 Cortico World 配置一致。");
            BridgeToken = cfg.Bind("Bridge", "AuthToken", "",
                "可选本地桥接校验令牌；留空表示仅限本机 127.0.0.1 无令牌访问。");
            StateSampleIntervalSec = cfg.Bind("Bridge", "StateSampleIntervalSec", 2.0f,
                "玩家状态低频采集与推送间隔（秒）。");

            EnablePhotonSync = cfg.Bind("Network", "EnablePhotonSync", true,
                "联机房间内是否通过 Photon RaiseEvent 向装了本 Mod 的队友同步伴侣位姿与气泡。");
            PhotonEventCode = cfg.Bind("Network", "PhotonEventCode", 189,
                "Photon RaiseEvent 自定义事件码（1-199，默认 189）。");
            PhotonSyncHz = cfg.Bind("Network", "PhotonSyncHz", 10.0f,
                "伴侣位姿同步频率（Hz），接收端平滑插值。");

            ScoutDefaultWidth = cfg.Bind("ScoutCamera", "DefaultWidth", 768,
                "peak_scout 离屏探路默认截图宽度（像素）。");
            ScoutDefaultHeight = cfg.Bind("ScoutCamera", "DefaultHeight", 432,
                "peak_scout 离屏探路默认截图高度（像素）。");

            EnableVoiceOutput = cfg.Bind("Audio", "EnableVoiceOutput", true,
                "是否启用伴侣头顶独立 3D 发声入口（独立于玩家麦克风）。");
            VoiceOutputVolume = cfg.Bind("Audio", "VoiceOutputVolume", 0.85f,
                "伴侣独立 3D 发声音量（0.0 - 1.0）。");
            EnableVoiceCapture = cfg.Bind("Audio", "EnableVoiceCapture", true,
                "是否开启游戏内语音识别与按键通话（按键通话在单人/多人均可使用；后台按人分轨旁听仅多人房间自动激活，单人待机零开销）。");
            VoiceCaptureScope = cfg.Bind("Audio", "VoiceCaptureScope", "all",
                "多人后台采音范围：all（玩家+队友分轨）/ teammates（仅队友）/ player（仅自己）。");
            VoicePushToWakeKey = cfg.Bind("Audio", "VoicePushToWakeKey", "Mouse5",
                "游戏内按键通话热键（Push-to-Talk）：按住立即监听并实时识别，松手后将识别结果与近期语音历史一并上传桌宠（按 Esc 取消）；轻按一下可直推当前语音缓存；设为 None 关闭。");
            TeammateVoiceMaxDistance = cfg.Bind("Audio", "TeammateVoiceMaxDistance", 50.0f,
                new ConfigDescription(
                    "联机队友语音转写最大距离（米，0 表示跟随 PEAK 原版听觉衰减约 185m）；默认 50m 刚好避开 60m 山谷强回声，防止 40 人大房远距串音与算力浪费。",
                    new AcceptableValueRange<float>(0f, 200f)));
            MaxActiveTeammateVoiceTracks = cfg.Bind("Audio", "MaxActiveTeammateVoiceTracks", 6,
                new ConfigDescription(
                    "联机时最多同时开启语音转写的最近队友轨数（默认 6，范围 1 - 12）；在 40 人超大房扎堆场景自动按声源距离优先保留最近的队友音轨，其余自动休眠省 CPU。",
                    new AcceptableValueRange<int>(1, 12)));

            VerboseLogging = cfg.Bind("Debug", "VerboseLogging", false,
                "是否输出高频调试日志到 BepInEx 控制台/日志文件。");
        }
    }
}
