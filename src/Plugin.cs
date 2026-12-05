using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using PeakCompanion.Audio;
using PeakCompanion.Bridge;
using PeakCompanion.Config;
using PeakCompanion.Core;
using PeakCompanion.Network;
using PeakCompanion.Patches;
using PeakCompanion.UI;
using PeakCompanion.Visual;
using UnityEngine;

namespace PeakCompanion
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.cortico.peak.companion";
        public const string PluginName = "PeakCompanion";
        public const string PluginVersion = "0.12.3";

        internal static ManualLogSource LogSource { get; private set; }
        internal static Plugin Instance { get; private set; }

        private CompanionConfig _config;
        private StateSampler _sampler;
        private CompanionController _companion;
        private CutsceneCompanionDirector _cutsceneDirector;
        private PhotonSync _photonSync;
        private LocalBridgeServer _bridge;
        private GameVoiceCapture _voiceCapture;
        private NativeVoiceHudUI _voiceHud;
        private CompanionSettingsUI _settingsUI;
        internal static GameVoiceCapture VoiceCaptureInstance => Instance?._voiceCapture;
        private Harmony _harmony;
        private GameObject _runtimeHost;
        private EventHandler _reloadVisualHandler;
        private EventHandler _refreshColorHandler;
        private EventHandler _refreshAudioAndNameHandler;
        private bool _hadBridgeClient;

        private float _nextSampleTime;
        private int _lastCampfireLitInstanceId;
        private volatile bool _forceImmediateSnapshot;

        private bool IsLocalEnabled => _config != null && _config.Enabled.Value;

        internal static bool IsRagdollTrackingReady => Instance != null && Instance.IsLocalEnabled;

        internal static bool TryMatchCompanionThrownItem(Item item, Character victim, out string itemName, out string itemKind)
        {
            itemName = string.Empty;
            itemKind = string.Empty;
            CompanionPrankController prank = Instance?._companion?.PrankController;
            return prank != null && prank.TryMatchRecentCompanionThrow(item, victim, out itemName, out itemKind);
        }

        internal static void MarkCompanionThrowOutcomeReported(Item item, Character victim)
        {
            Instance?._companion?.PrankController?.MarkRecentCompanionThrowOutcomeReported(item, victim);
        }

        internal static void NotifyCharacterRagdolled(
            string edgeType,
            string severity,
            string summary,
            Dictionary<string, object> data)
        {
            Plugin inst = Instance;
            if (inst == null || !inst.IsLocalEnabled || string.IsNullOrWhiteSpace(summary)) return;
            inst.Logger.LogInfo($"[Ragdoll:{edgeType}] {summary}");
            if (inst._bridge != null && inst._bridge.ClientCount > 0)
            {
                inst._bridge.BroadcastEvent("state_edge", new StateEdgeEvent
                {
                    EdgeType = string.IsNullOrWhiteSpace(edgeType) ? "player_ragdolled" : edgeType,
                    Severity = string.IsNullOrWhiteSpace(severity) ? "normal" : severity,
                    Summary = summary,
                    Data = data ?? new Dictionary<string, object>()
                });
            }
        }

        internal static void NotifyLocalPlayerPing(Vector3 point, Vector3 hitNormal)
        {
            if (Instance == null || !Instance.IsLocalEnabled) return;
            Instance._companion?.FlyToPing(point, hitNormal);
        }

        internal static bool ShouldBlockAccidentalGripCancel(Character ch, bool grabWall)
        {
            if (Instance == null || !Instance.IsLocalEnabled) return false;
            return Instance._companion?.RescueDirector?.ShouldBlockAccidentalGripCancel(ch, grabWall) == true;
        }

        internal static void NotifyLocalPlayerPassedOut(Character local)
        {
            if (Instance == null || !Instance.IsLocalEnabled) return;
            Instance._companion?.RescueDirector?.OnLocalPlayerPassedOut(local);
        }

        internal static void ApplySacrificeDecisionGrace(Character local)
        {
            if (Instance == null || !Instance.IsLocalEnabled) return;
            Instance._companion?.RescueDirector?.ApplySacrificeDecisionGrace(local);
        }

        internal static bool ShouldInterceptPetrifyDeath(Character local)
        {
            if (Instance == null || !Instance.IsLocalEnabled) return false;
            return Instance._companion?.RescueDirector?.ShouldInterceptPetrifyDeath(local) == true;
        }

        internal static void NotifyQuicksaveSaved()
        {
            Instance?._companion?.Inventory?.OnQuicksaveSaved();
        }

        internal static void NotifyQuicksaveLoaded(string savedRunId)
        {
            Instance?._companion?.Inventory?.OnQuicksaveLoaded(savedRunId);
        }

        internal static void NotifyQuicksaveDestroyed()
        {
            Instance?._companion?.Inventory?.OnQuicksaveDestroyed();
        }

        internal static void NotifyCutscenePrepared(PeakHandler ph)
        {
            Instance?._cutsceneDirector?.OnCutscenePrepared(ph);
        }

        internal static void NotifyCutsceneScoutBound(PeakHandler ph, Character character, CustomizationRefs scoutRef)
        {
            Instance?._cutsceneDirector?.OnCutsceneScoutBound(ph, character, scoutRef);
        }

        internal static void NotifyCutsceneStageActivated(PeakHandler ph, string stageName)
        {
            Instance?._cutsceneDirector?.OnCutsceneStageActivated(ph, stageName);
        }

        internal static void NotifyCutsceneDestroyed(PeakHandler ph)
        {
            Instance?._cutsceneDirector?.OnCutsceneDestroyed(ph);
        }

        internal static void NotifyCampfireLit(Campfire campfire)
        {
            Plugin inst = Instance;
            if (inst == null || !inst.IsLocalEnabled || campfire == null) return;
            bool wasMerged = inst._companion != null && inst._companion.MergedWithPlayer;
            inst._companion?.RescueDirector?.OnCampfireLit(campfire);
            inst._companion?.HelpingHand?.OnCampfireLit(campfire);

            if (!wasMerged && !campfire.forceLit)
            {
                int id = campfire.GetInstanceID();
                if (id != inst._lastCampfireLitInstanceId)
                {
                    inst._lastCampfireLitInstanceId = id;
                    string seg = StateSampler.ResolveSegmentName();
                    string biome = StateSampler.ResolveBiomeName();
                    string fireName = !string.IsNullOrWhiteSpace(campfire.nameOverride) ? campfire.nameOverride : campfire.name;
                    Character localChar = StateSampler.TryGetLocalCharacter();
                    float distToFire = localChar != null ? Vector3.Distance(localChar.Center, campfire.transform.position) : 0f;
                    bool distantTeammateLit = Photon.Pun.PhotonNetwork.InRoom && !Photon.Pun.PhotonNetwork.OfflineMode && localChar != null && distToFire > 14f;
                    string summary = distantTeammateLit
                        ? $"队友在远处点燃了营地篝火（{seg} / {biome}，海拔 {campfire.transform.position.y:F0}m，距你约 {distToFire:F0}m，篝火={fireName}）。"
                        : $"玩家点燃了营地篝火（{seg} / {biome}，海拔 {campfire.transform.position.y:F0}m，篝火={fireName}），可以在火堆旁喘口气了。";
                    inst.HandleNarrativeEdgeEvent("campfire_reached", "normal", summary);
                }
            }
        }

        private void Awake()
        {
            Instance = this;
            LogSource = Logger;
            try
            {
                _config = new CompanionConfig(Config);
                Loc.Mode = _config.UiLanguage.Value;
                Loc.CompanionName = _config.CompanionName.Value;
                _config.UiLanguage.SettingChanged += (_, __) => Loc.Mode = _config.UiLanguage.Value;
                _config.CompanionName.SettingChanged += (_, __) => Loc.CompanionName = _config.CompanionName.Value;
                _sampler = new StateSampler(Logger);

                try
                {
                    _harmony = new Harmony(PluginGuid);
                    _harmony.PatchAll(typeof(PointPingerPatch).Assembly);
                }
                catch (Exception hex)
                {
                    Logger.LogWarning($"[Harmony] 注册鼠标中键标记补丁失败（其余功能不受影响）: {hex.Message}");
                }

                string pluginDir = ResolveResourcePluginDir(Info.Location);

                _runtimeHost = new GameObject("PeakCompanion_Runtime");
                DontDestroyOnLoad(_runtimeHost);
                _runtimeHost.hideFlags = HideFlags.HideAndDontSave;

                // 注册内置零依赖纯 C# glTF 2.0 (.glb) 运行时加载器
                GlbVisualLoader.RegisterImporter(new RuntimeGlbImporter(Logger));

                // 仅在本机总开关开启时启动本地桥接；关闭时保持端口不监听，彻底断开与桌宠通信
                if (_config.Enabled.Value)
                {
                    StartBridgeInternal(_config.BridgeHost.Value, _config.BridgePort.Value, _config.BridgeToken.Value);
                }

                _companion = _runtimeHost.AddComponent<CompanionController>();
                _companion.Initialize(_config, pluginDir, () => _bridge != null && _bridge.ClientCount > 0, Logger);
                _cutsceneDirector = _runtimeHost.AddComponent<CutsceneCompanionDirector>();
                _cutsceneDirector.Initialize(_companion, Logger);
                _cutsceneDirector.OnRealCutsceneStageEntered += HandleRealCutsceneStageEntered;
                _companion.OnProactiveEvent += HandleNarrativeEdgeEvent;
                if (_companion.Inventory != null)
                {
                    _companion.Inventory.OnBagChanged += HandleBagChanged;
                }
                if (_companion.PrankController != null)
                {
                    _companion.PrankController.OnPrankWatchChanged += HandlePrankWatchChanged;
                }
                if (_companion.HelpingHand != null)
                {
                    _companion.HelpingHand.OnHelpingHandEvent += HandleHelpingHandEvent;
                }
                if (_companion.RescueDirector != null)
                {
                    _companion.RescueDirector.OnNarrativeEdge += HandleNarrativeEdgeEvent;
                    _companion.RescueDirector.OnClimbLethalRiskDetected += HandleClimbLethalRiskDetected;
                    _companion.RescueDirector.OnFatalCollapseDetected += HandleFatalCollapseDetected;
                    _companion.RescueDirector.OnCompanionReunited += HandleCompanionReunited;
                }

                _photonSync = _runtimeHost.AddComponent<PhotonSync>();
                _photonSync.Initialize(_config, _companion, Logger);

                _settingsUI = _runtimeHost.AddComponent<CompanionSettingsUI>();
                _settingsUI.Initialize(
                    _config,
                    _companion,
                    () => _bridge,
                    RestartBridge,
                    IsLocalCompanionToggleAllowed,
                    TrySetLocalCompanionEnabled,
                    Logger);

                _voiceHud = new NativeVoiceHudUI(Logger);

                _voiceCapture = new GameVoiceCapture(_config, () => _bridge != null && _bridge.ClientCount > 0, Logger);
                _voiceCapture.OnUtteranceCaptured += HandleVoiceUtterance;
                _voiceCapture.OnPttStateChanged += HandleVoicePttState;
                _voiceCapture.OnManualWakeRequested += HandleVoiceManualWake;
                _voiceCapture.OnPttLocalCue += HandlePttLocalCue;
                if (_config.Enabled.Value)
                {
                    _voiceCapture.StartCapture();
                }
                else
                {
                    _companion.SetMasterDisabled(true);
                }

                _reloadVisualHandler = (_, __) => _companion?.ReloadVisualFromConfig();
                _refreshColorHandler = (_, __) => _companion?.RefreshBaseColor(force: true);
                _refreshAudioAndNameHandler = (_, __) => _companion?.ApplyAudioAndNameConfig();
                _config.VisualMode.SettingChanged += _reloadVisualHandler;
                _config.GlbFileName.SettingChanged += _reloadVisualHandler;
                _config.CompanionScale.SettingChanged += _reloadVisualHandler;
                _config.CompanionName.SettingChanged += _refreshAudioAndNameHandler;
                _config.EnableVoiceOutput.SettingChanged += _refreshAudioAndNameHandler;
                _config.VoiceOutputVolume.SettingChanged += _refreshAudioAndNameHandler;
                _config.FollowPlayerColor.SettingChanged += _refreshColorHandler;
                _config.CustomColorHex.SettingChanged += _refreshColorHandler;

                int activeBridgePort = _bridge != null && _bridge.IsListening ? _bridge.Port : _config.BridgePort.Value;
                Logger.LogInfo(
                    $"{PluginName} v{PluginVersion} 已加载 | 交互键={_config.CompanionActionKey.Value} | 面板快捷键={_config.PanelToggleHotkey.Value} | 外观={_companion.ActiveVisualMode} | 桥接={_config.BridgeHost.Value}:{activeBridgePort} | PhotonEventCode={_config.SafePhotonEventCode}");
            }
            catch (Exception ex)
            {
                Logger.LogError($"{PluginName} 初始化失败: {ex}");
            }
        }

        private void Update()
        {
            if (_config == null || !_config.Enabled.Value) return;

            bool hasClient = _bridge != null && _bridge.ClientCount > 0;
            if (_hadBridgeClient && !hasClient)
            {
                _voiceCapture?.ResetWorldCapabilities();
            }
            _hadBridgeClient = hasClient;

            ProcessBridgeRequests();
            _voiceCapture?.Tick();
            _voiceHud?.Tick(_voiceCapture);

            float interval = Mathf.Clamp(_config.StateSampleIntervalSec.Value, 0.5f, 15.0f);
            if (_forceImmediateSnapshot || Time.unscaledTime >= _nextSampleTime)
            {
                _forceImmediateSnapshot = false;
                _nextSampleTime = Time.unscaledTime + interval;
                SampleAndBroadcast();
            }
        }

        private void SampleAndBroadcast()
        {
            if (_sampler == null || _companion == null) return;
            try
            {
                _companion.ReleaseCollapseHugIfPlayerAwake(StateSampler.TryGetLocalCharacter());
                GameStateSnapshot snap = _sampler.Capture(_companion.BuildCompanionState(), out List<StateEdgeEvent> edges);
                if (_bridge != null && _bridge.ClientCount > 0)
                {
                    _bridge.BroadcastEvent("state_snapshot", snap);
                    for (int i = 0; i < edges.Count; i++)
                    {
                        _bridge.BroadcastEvent("state_edge", edges[i]);
                    }
                }
            }
            catch (Exception ex)
            {
                if (_config.VerboseLogging.Value)
                {
                    Logger.LogWarning($"[Plugin] 状态采样周期异常: {ex.Message}");
                }
            }
        }

        private bool StartBridgeInternal(string host, int port, string token, bool allowPortFallback = true)
        {
            StopBridge();

            _bridge = new LocalBridgeServer(
                host,
                port,
                token,
                BuildHelloPayload,
                () => _sampler.LastSnapshot,
                Logger,
                allowPortFallback);
            _bridge.OnClientConnected += HandleBridgeClientConnected;
            _bridge.Start();
            return _bridge.IsListening;
        }

        private void StopBridge()
        {
            if (_bridge == null) return;
            try { _bridge.OnClientConnected -= HandleBridgeClientConnected; } catch { }
            try { _bridge.Dispose(); } catch { }
            _bridge = null;
        }

        private bool RestartBridge(string host, int port, string token, bool allowPortFallback)
        {
            if (_config != null && !_config.Enabled.Value)
            {
                StopBridge();
                return false;
            }
            return StartBridgeInternal(host, port, token, allowPortFallback);
        }

        /// <summary>
        /// 仅允许在机场大厅或主菜单切换本机伴侣总开关，防止爬山中途切换产生背包/救援状态错乱。
        /// </summary>
        internal bool IsLocalCompanionToggleAllowed()
        {
            Character local = StateSampler.TryGetLocalCharacter();
            return local == null || local.inAirport;
        }

        /// <summary>
        /// 在机场/主菜单安全切换本机伴侣总开关：
        /// - 仅影响本机玩家自己的伴侣、本地桥接与语音采集；
        /// - 关闭时立刻归还背包物品、彻底隐藏本机伴侣、通过 Photon SubTypeHide 通知队友隐藏本机伴侣、关闭本地桥接；
        /// - 绝不影响或隐藏联机房间内其他队友自己的伴侣。
        /// </summary>
        internal bool TrySetLocalCompanionEnabled(bool enable, out string feedback)
        {
            if (_config == null)
            {
                feedback = Loc.T("配置尚未就绪。", "Config not ready.");
                return false;
            }

            if (!IsLocalCompanionToggleAllowed())
            {
                feedback = Loc.T(
                    "攀爬局内已锁定总开关，请返回机场后再开启或关闭。",
                    "Master switch is locked mid-run. Return to the Airport to toggle.");
                return false;
            }

            if (_config.Enabled.Value == enable)
            {
                _companion?.SetMasterDisabled(!enable);
                feedback = enable
                    ? Loc.T("本机伴侣已处于开启状态。", "Local companion is already enabled.")
                    : Loc.T("本机伴侣已处于关闭状态。", "Local companion is already disabled.");
                return true;
            }

            if (!enable)
            {
                Character local = StateSampler.TryGetLocalCharacter();
                string itemReturnedNote = string.Empty;
                if (_companion != null && _companion.Inventory != null)
                {
                    _companion.Inventory.TryReturnItemBeforeDisable(local, out itemReturnedNote);
                }

                _config.Enabled.Value = false;
                _companion?.SetPttListening(false);
                _companion?.SetMasterDisabled(true);
                _voiceHud?.HideImmediately();
                _photonSync?.BroadcastHide();
                _photonSync?.BroadcastSacrificeMark(false, false, Color.white);
                try { _voiceCapture?.StopCapture(); } catch { }
                _voiceCapture?.ResetWorldCapabilities();
                StopBridge();

                Logger.LogInfo("[Plugin] 本机伴侣总开关已在机场关闭（已隐藏本机伴侣、通知队友移除本机代理并关闭本地桥接；队友伴侣正常可见）。");
                feedback = string.IsNullOrEmpty(itemReturnedNote)
                    ? Loc.T("已关闭本机伴侣与本地桥接，队友不再看到你的伴侣。", "Local companion & bridge disabled; hidden from teammates too.")
                    : Loc.F("已关闭本机伴侣与本地桥接。{0}", "Local companion & bridge disabled. {0}", itemReturnedNote);
                return true;
            }
            else
            {
                _config.Enabled.Value = true;
                _companion?.SetMasterDisabled(false);
                bool listening = StartBridgeInternal(_config.BridgeHost.Value, _config.BridgePort.Value, _config.BridgeToken.Value);
                try { _voiceCapture?.StartCapture(); } catch { }
                _forceImmediateSnapshot = true;

                Logger.LogInfo($"[Plugin] 本机伴侣总开关已在机场开启（桥接监听={listening}）。");
                feedback = listening
                    ? Loc.T("已重新开启本机伴侣与本地桥接。", "Local companion & bridge re-enabled.")
                    : Loc.T("已开启本机伴侣，但本地桥接端口启动失败（请查看连接页）。", "Local companion enabled, but local bridge failed to bind.");
                return true;
            }
        }

        private void ProcessBridgeRequests()
        {
            if (_bridge == null) return;

            int budget = 8;
            while (budget-- > 0 && _bridge.TryDequeueRequest(out BridgeRequest req))
            {
                Action<bool, object, string> origReply = req.Reply;
                LocalBridgeServer activeBridge = _bridge;
                req.Reply = (ok, result, err) =>
                {
                    activeBridge?.RecordRpcHandled(req.Method, ok, err);
                    origReply?.Invoke(ok, result, err);
                };

                try
                {
                    HandleRpcOnMainThread(req);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning($"[Plugin] 处理 RPC '{req.Method}' 异常: {ex.Message}");
                    req.Reply?.Invoke(false, null, ex.Message);
                }
            }
        }

        private void HandleRpcOnMainThread(BridgeRequest req)
        {
            JObject p = req.Params ?? new JObject();
            string method = (req.Method ?? string.Empty).Trim().ToLowerInvariant();

            switch (method)
            {
                case "peak_status":
                {
                    // 只读采样：绝不推进边沿检测基线，防止状态查询吞掉刚发生的阵亡/结算/队友倒地等紧急事件
                    GameStateSnapshot snap = _sampler.Capture(_companion.BuildCompanionState(), out _, detectEdges: false);
                    req.Reply(true, snap, null);
                    break;
                }
                case "peak_say":
                {
                    if (StateSampler.TryGetCompanionInGameBlockReason(_companion, out string blockReason, out _))
                    {
                        req.Reply(false, null, blockReason);
                        return;
                    }
                    string text = p.Value<string>("text");
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        req.Reply(false, null, "text 不能为空。");
                        return;
                    }
                    string expression = p.Value<string>("expression");
                    string emote = p.Value<string>("emote");
                    float? duration = p["durationSec"] != null ? (float?)p.Value<float>("durationSec") : null;
                    string audioWavBase64 = p.Value<string>("audioWavBase64");
                    bool expectVoice = p["expectVoice"] != null && p.Value<bool>("expectVoice");

                    _companion.Say(text, expression, emote, duration, audioWavBase64, out string audioNote, expectVoice);

                    if (!string.IsNullOrWhiteSpace(audioWavBase64) && p.Value<bool?>("broadcastAudio") == true)
                    {
                        try { _photonSync?.BroadcastVoiceWav(Convert.FromBase64String(audioWavBase64)); } catch { }
                    }

                    req.Reply(true, new
                    {
                        spoken = true,
                        text = text.Trim(),
                        expression = _companion.CurrentExpression,
                        audioNote
                    }, null);
                    break;
                }
                case "peak_move":
                {
                    if (StateSampler.TryGetCompanionInGameBlockReason(_companion, out string blockReason, out _))
                    {
                        req.Reply(false, null, blockReason);
                        return;
                    }
                    string mode = (p.Value<string>("mode") ?? "follow").Trim().ToLowerInvariant();
                    string rawTargetId = (p.Value<string>("targetId") ?? string.Empty).Trim();
                    JArray rawWaypoints = p["waypoints"] as JArray;

                    if (mode == "lend_hand" || mode == "escort_climb" || mode == "cancel_hand")
                    {
                        Character handLocal = StateSampler.TryGetLocalCharacter();
                        if (_companion.HelpingHand == null)
                        {
                            req.Reply(false, null, "拉一把模块尚未就绪。");
                            break;
                        }

                        if (mode == "cancel_hand")
                        {
                            bool ok = _companion.HelpingHand.TryCancelHelpingHand(byAi: true, out string cancelMsg);
                            _forceImmediateSnapshot = true;
                            req.Reply(ok, ok ? new { mode = "cancel_hand", message = cancelMsg } : null, ok ? null : cancelMsg);
                            break;
                        }

                        if (mode == "escort_climb")
                        {
                            float? escortDur = p["durationSec"] != null ? (float?)p.Value<float>("durationSec") : null;
                            bool ok = _companion.HelpingHand.TryStartEscortClimb(handLocal, escortDur, byAi: true, out string escortMsg);
                            _forceImmediateSnapshot = true;
                            req.Reply(ok, ok ? new
                            {
                                mode = "escort_climb",
                                escortRemainingUses = _companion.HelpingHand.EscortRemainingUses,
                                escortRemainingSec = Math.Round(_companion.HelpingHand.EscortRemainingSec, 1),
                                message = escortMsg
                            } : null, ok ? null : escortMsg);
                            break;
                        }

                        Vector3? preferredLedgePos = null;
                        if (!string.IsNullOrEmpty(rawTargetId))
                        {
                            if (TerrainScanner.TryGetCachedWaypoint(rawTargetId, out TerrainScanner.CachedWaypoint wp, out _))
                            {
                                preferredLedgePos = wp.Position;
                            }
                        }
                        float waitDur = p["durationSec"] != null ? p.Value<float>("durationSec") : 20.0f;
                        bool started = _companion.HelpingHand.TryStartSingleLendHand(handLocal, preferredLedgePos, waitDur, byAi: true, out string handMsg);
                        _forceImmediateSnapshot = true;
                        req.Reply(started, started ? new
                        {
                            mode = "lend_hand",
                            durationSec = waitDur,
                            phase = _companion.HelpingHand.PhaseName,
                            message = handMsg
                        } : null, started ? null : handMsg);
                        break;
                    }

                    bool wantsGuide = mode == "guide" || !string.IsNullOrEmpty(rawTargetId) || (rawWaypoints != null && rawWaypoints.Count > 0);
                    if (wantsGuide)
                    {
                        var requestedIds = new List<string>();
                        if (rawWaypoints != null)
                        {
                            for (int i = 0; i < rawWaypoints.Count && requestedIds.Count < 3; i++)
                            {
                                string s = (rawWaypoints[i]?.Value<string>() ?? string.Empty).Trim().ToUpperInvariant();
                                if (!string.IsNullOrEmpty(s) && !requestedIds.Contains(s))
                                    requestedIds.Add(s);
                            }
                        }
                        if (!string.IsNullOrEmpty(rawTargetId))
                        {
                            string[] split = rawTargetId.Split(new[] { ',', '，', ' ', '>' }, StringSplitOptions.RemoveEmptyEntries);
                            for (int i = 0; i < split.Length && requestedIds.Count < 3; i++)
                            {
                                string s = split[i].Trim().ToUpperInvariant();
                                if (!string.IsNullOrEmpty(s) && !requestedIds.Contains(s))
                                    requestedIds.Add(s);
                            }
                        }

                        if (requestedIds.Count == 0)
                        {
                            req.Reply(false, null, "guide 模式需要提供来自 peak_terrain_scan 的 targetId（如 L1/P1/M1）或 waypoints 列表。");
                            return;
                        }

                        var resolved = new List<TerrainScanner.CachedWaypoint>(requestedIds.Count);
                        for (int i = 0; i < requestedIds.Count; i++)
                        {
                            if (!TerrainScanner.TryGetCachedWaypoint(requestedIds[i], out TerrainScanner.CachedWaypoint wp, out string wpErr))
                            {
                                req.Reply(false, null, wpErr);
                                return;
                            }
                            resolved.Add(wp);
                        }

                        float guideDuration = p["durationSec"] != null ? p.Value<float>("durationSec") : 20.0f;
                        if (_companion.StartGuideWaypoints(resolved, guideDuration, out string guideSummary))
                        {
                            req.Reply(true, new
                            {
                                mode = "guide",
                                durationSec = guideDuration,
                                waypoints = requestedIds,
                                message = guideSummary
                            }, null);
                        }
                        else
                        {
                            req.Reply(false, null, guideSummary);
                        }
                        break;
                    }

                    if (mode == "hug")
                    {
                        Character hugLocal = StateSampler.TryGetLocalCharacter();
                        bool isCollapsed = hugLocal != null && hugLocal.data != null &&
                            (hugLocal.data.passedOut || hugLocal.data.fullyPassedOut);
                        if (_companion.TryStartHug(byAi: true, forCollapseRescue: isCollapsed, out string hugMsg))
                        {
                            req.Reply(true, new
                            {
                                mode = "hug",
                                durationSec = 0f,
                                message = hugMsg
                            }, null);
                        }
                        else
                        {
                            req.Reply(false, null, hugMsg);
                        }
                        break;
                    }

                    float duration = p["durationSec"] != null ? p.Value<float>("durationSec") : 8.0f;
                    float offset = p["offsetMeters"] != null ? p.Value<float>("offsetMeters") : 2.6f;

                    _companion.SetMoveMode(mode, duration, offset);
                    req.Reply(true, new
                    {
                        mode = _companion.MoveMode,
                        durationSec = duration,
                        offsetMeters = offset
                    }, null);
                    break;
                }
                case "peak_emote":
                {
                    if (StateSampler.TryGetCompanionInGameBlockReason(_companion, out string blockReason, out _))
                    {
                        req.Reply(false, null, blockReason);
                        return;
                    }
                    string emote = p.Value<string>("emote") ?? "hop";
                    float intensity = p["intensity"] != null ? p.Value<float>("intensity") : 1.0f;
                    float duration = p["durationSec"] != null ? p.Value<float>("durationSec") : 1.3f;

                    _companion.TriggerEmote(emote, intensity, duration);
                    req.Reply(true, new { emote, durationSec = duration }, null);
                    break;
                }
                case "peak_scout":
                {
                    float forward = p["forwardMeters"] != null ? p.Value<float>("forwardMeters") : 2.0f;
                    float up = p["upMeters"] != null ? p.Value<float>("upMeters") : 3.5f;
                    float pitch = p["pitchDeg"] != null ? p.Value<float>("pitchDeg") : 18.0f;
                    int width = p["width"] != null ? p.Value<int>("width") : _config.ScoutDefaultWidth.Value;
                    int height = p["height"] != null ? p.Value<int>("height") : _config.ScoutDefaultHeight.Value;

                    if (_companion.CaptureScout(forward, up, pitch, width, height, out ScoutResultDto scout, out string err))
                    {
                        req.Reply(true, scout, null);
                    }
                    else
                    {
                        req.Reply(false, null, err ?? "离屏探路拍照失败。");
                    }
                    break;
                }
                case "peak_terrain_scan":
                {
                    string focus = p.Value<string>("focus") ?? "player";
                    float gridStep = p["gridStepMeters"] != null ? p.Value<float>("gridStepMeters") : 2.5f;
                    if (_companion.CaptureTerrainScan(focus, gridStep, out TerrainScanResultDto scan, out string scanErr))
                    {
                        req.Reply(true, scan, null);
                    }
                    else
                    {
                        req.Reply(false, null, scanErr ?? "3D 地形扫描失败。");
                    }
                    break;
                }
                case "peak_inspect_item":
                {
                    string target = (p.Value<string>("target") ?? "player").Trim();
                    string tLower = target.ToLowerInvariant();
                    string compName = (_config?.CompanionName?.Value ?? Loc.Name ?? string.Empty).Trim();
                    bool inspectCompanionBag =
                        tLower == "companion" ||
                        tLower == "bag" ||
                        tLower == "companion_bag" ||
                        target == "伴侣" ||
                        target == "背包" ||
                        target == "伴侣背包" ||
                        (!string.IsNullOrEmpty(compName) && target.Equals(compName, StringComparison.OrdinalIgnoreCase));

                    if (inspectCompanionBag)
                    {
                        ItemInfoDto bagInfo = _companion.Inventory != null ? _companion.Inventory.CurrentItemInfo : null;
                        req.Reply(true, new
                        {
                            targetRole = "companion",
                            characterName = Loc.Name,
                            holdingItem = bagInfo != null,
                            item = bagInfo
                        }, null);
                        break;
                    }

                    Character ch = ItemInspector.ResolveTargetCharacter(target, out string resolvedRole);
                    if (ch == null || ch.data == null)
                    {
                        req.Reply(false, null, $"未找到目标角色（{target}），或当前不在局内。");
                        return;
                    }

                    Item held = ch.data.currentItem;
                    ItemInfoDto info = held != null ? ItemInspector.InspectItem(held) : null;
                    req.Reply(true, new
                    {
                        targetRole = resolvedRole,
                        characterName = ch.characterName ?? target,
                        holdingItem = info != null,
                        item = info
                    }, null);
                    break;
                }
                case "peak_bag_info":
                {
                    req.Reply(true, new
                    {
                        capacity = 1,
                        hasItem = _companion.Inventory != null && _companion.Inventory.HasItem,
                        item = _companion.Inventory != null ? _companion.Inventory.CurrentItemInfo : null
                    }, null);
                    break;
                }
                case "peak_use_bag_item":
                {
                    if (_companion.MergedWithPlayer)
                    {
                        req.Reply(false, null, "你当前正与玩家融为一体，直到下一处篝火点燃前无法在游戏内操作背包或投递道具。");
                        return;
                    }
                    if (_companion.Inventory == null)
                    {
                        req.Reply(false, null, "你的背包尚未初始化。");
                        return;
                    }

                    Character local = StateSampler.TryGetLocalCharacter();
                    string action = (p.Value<string>("action") ?? "use_bag").Trim().ToLowerInvariant();
                    string target = p.Value<string>("target") ?? "player";
                    bool useAtPing = p["useAtPing"] != null && p.Value<bool>("useAtPing");
                    bool confirm = p["confirm"] != null && p.Value<bool>("confirm");

                    bool explicitDrop =
                        action == "drop" ||
                        action == "drop_bag" ||
                        action == "drop_item" ||
                        action == "put_down" ||
                        action == "hand_back" ||
                        action == "give_back" ||
                        action == "return_item";

                    if (explicitDrop)
                    {
                        if (_companion.Inventory.TryDropStoredItem(local, target, out Vector3? dropSpot, out string dropMsg))
                        {
                            if (dropSpot.HasValue)
                            {
                                _companion.FlyToSpotBriefly(dropSpot.Value);
                            }
                            req.Reply(true, new
                            {
                                used = true,
                                action = "drop",
                                message = dropMsg,
                                remainingItem = _companion.Inventory.CurrentItemInfo
                            }, null);
                        }
                        else
                        {
                            req.Reply(false, null, dropMsg);
                        }
                        break;
                    }

                    bool explicitRemove =
                        action == "remove_attachments" ||
                        action == "pluck" ||
                        action == "remove_thorns" ||
                        action == "interact";

                    // 复用同一个工具：显式指定 action="remove_attachments"，或背包为空且目标身上正挂有刺/箭/蜱虫/仙人球时自动拔除
                    if (explicitRemove || (!_companion.Inventory.HasItem && HasTargetAttachments(local, target)))
                    {
                        CompanionBalanceRules rules = CompanionBalancePolicy.Resolve(_config);
                        if (BodyAttachmentHelper.TryRemoveAll(local, target, _companion, rules, Logger, out Vector3? attMoveSpot, out string attMsg))
                        {
                            if (attMoveSpot.HasValue)
                            {
                                _companion.FlyToSpotBriefly(attMoveSpot.Value);
                            }
                            req.Reply(true, new
                            {
                                used = true,
                                action = "remove_attachments",
                                message = attMsg,
                                remainingItem = _companion.Inventory.CurrentItemInfo
                            }, null);
                        }
                        else
                        {
                            req.Reply(false, null, attMsg);
                        }
                        break;
                    }

                    Vector3? pp = useAtPing ? _companion.RecentPingPoint : null;
                    Vector3? pn = useAtPing ? _companion.RecentPingNormal : null;

                    if (_companion.Inventory.TryUseStoredItem(local, target, pp, pn, out Vector3? moveSpot, out string msg, confirmed: confirm, requireExplicitPing: useAtPing))
                    {
                        if (moveSpot.HasValue)
                        {
                            _companion.FlyToSpotBriefly(moveSpot.Value);
                        }
                        req.Reply(true, new
                        {
                            used = true,
                            action = "use_bag",
                            message = msg,
                            remainingItem = _companion.Inventory.CurrentItemInfo
                        }, null);
                    }
                    else
                    {
                        req.Reply(false, null, msg);
                    }
                    break;
                }
                case "peak_grip_rescue":
                {
                    if (_companion.RescueDirector == null)
                    {
                        req.Reply(false, null, "叙事兜底模块尚未初始化。");
                        return;
                    }
                    string action = p.Value<string>("action") ?? string.Empty;
                    string grabLine = p.Value<string>("grabLine");
                    if (_companion.RescueDirector.TryHandleGripRescueAction(action, grabLine, out string resMsg))
                    {
                        req.Reply(true, new
                        {
                            action = action.Trim().ToLowerInvariant(),
                            message = resMsg,
                            gripRescueArmed = _companion.GripRescueArmed,
                            gripRescueUsedThisRun = _companion.RescueDirector.GripRescueUsedThisRun,
                            despawnAfterReleaseSec = _config.GripDespawnAfterReleaseSec.Value
                        }, null);
                    }
                    else
                    {
                        req.Reply(false, null, resMsg);
                    }
                    break;
                }
                case "peak_sacrifice_revive":
                {
                    if (_companion.RescueDirector == null)
                    {
                        req.Reply(false, null, "叙事兜底模块尚未初始化。");
                        return;
                    }
                    bool accept = p["accept"] != null && p.Value<bool>("accept");
                    string farewellText = p.Value<string>("farewellText");
                    if (_companion.RescueDirector.TryHandleSacrificeDecision(accept, farewellText, out string resMsg))
                    {
                        req.Reply(true, new
                        {
                            accepted = accept,
                            message = resMsg,
                            mergedWithPlayer = _companion.MergedWithPlayer,
                            sacrificeReviveUsedThisRun = _companion.RescueDirector.SacrificeReviveUsedThisRun
                        }, null);
                    }
                    else
                    {
                        req.Reply(false, null, resMsg);
                    }
                    break;
                }
                case "peak_prank_throw":
                {
                    string action = p.Value<string>("action") ?? "throw";
                    string actNorm = action.Trim().ToLowerInvariant();
                    bool isCancelWatch = actNorm == "cancel_watch" || actNorm == "cancel" || actNorm == "disarm" || actNorm == "unwatch" || actNorm == "clear_watch";
                    if (!isCancelWatch && StateSampler.TryGetCompanionInGameBlockReason(_companion, out string blockReason, out _))
                    {
                        req.Reply(false, null, blockReason);
                        return;
                    }
                    if (_companion.PrankController == null)
                    {
                        req.Reply(false, null, "损友整活模块尚未初始化。");
                        return;
                    }
                    string target = p.Value<string>("target");
                    string itemPref = p.Value<string>("itemPreference");
                    if (_companion.PrankController.TryHandlePrankTool(action, target, itemPref, out object resData, out string errMsg))
                    {
                        req.Reply(true, resData, null);
                    }
                    else
                    {
                        req.Reply(false, null, errMsg);
                    }
                    break;
                }
                case "peak_voice_stop":
                {
                    try
                    {
                        _companion.StopVoice();
                        req.Reply(true, new { stopped = true }, null);
                    }
                    catch (Exception ex)
                    {
                        req.Reply(false, null, ex.Message);
                    }
                    break;
                }
                case "peak_voice_play":
                {
                    if (_companion.MergedWithPlayer)
                    {
                        req.Reply(false, null, "你当前正与玩家融为一体，无法在游戏内 3D 发声让队友听见。");
                        return;
                    }
                    string audioWavBase64 = p.Value<string>("audioWavBase64");
                    float? volume = p["volume"] != null ? (float?)p.Value<float>("volume") : null;
                    bool broadcast = p["broadcast"] != null && p.Value<bool>("broadcast");

                    if (_companion.PlayVoice(audioWavBase64, volume, out string err))
                    {
                        if (broadcast)
                        {
                            try { _photonSync?.BroadcastVoiceWav(Convert.FromBase64String(audioWavBase64)); } catch { }
                        }
                        req.Reply(true, new { played = true, broadcast }, null);
                    }
                    else
                    {
                        req.Reply(false, null, err ?? "你的游戏内语音播放失败。");
                    }
                    break;
                }
                case "peak_subtitle":
                {
                    if (_companion.MergedWithPlayer)
                    {
                        req.Reply(true, new { shown = false, merged = true }, null);
                        return;
                    }
                    string subText = p.Value<string>("text");
                    float speakSec = p["seconds"] != null ? p.Value<float>("seconds") : 3.0f;
                    if (!string.IsNullOrWhiteSpace(subText))
                    {
                        _companion.ShowVtuberSubtitle(subText, speakSec);
                    }
                    req.Reply(true, new { shown = !string.IsNullOrWhiteSpace(subText) }, null);
                    break;
                }
                case "peak_subtitle_cut":
                {
                    _companion.CutVtuberSubtitle();
                    req.Reply(true, new { cut = true }, null);
                    break;
                }
                case "peak_world_capabilities":
                {
                    bool pttSession = p["pttSession"] != null && p.Value<bool>("pttSession");
                    bool sttConfigured = p["sttConfigured"] == null || p.Value<bool>("sttConfigured");
                    _voiceCapture?.SetWorldCapabilities(pttSession, sttConfigured);
                    req.Reply(true, new
                    {
                        ok = true,
                        modVersion = PluginVersion,
                        pushToTalkSession = true,
                        nativeVoiceHud = true
                    }, null);
                    break;
                }
                case "peak_voice_hud":
                {
                    string sessionId = p.Value<string>("sessionId") ?? string.Empty;
                    string phase = p.Value<string>("phase") ?? string.Empty;
                    string text = p.Value<string>("text") ?? string.Empty;
                    string detail = p.Value<string>("detail") ?? string.Empty;
                    string code = p.Value<string>("code") ?? string.Empty;
                    int historyCount = p["historyCount"] != null ? p.Value<int>("historyCount") : 0;
                    float? audioDurationSec = p["audioDurationSec"] != null ? (float?)p.Value<float>("audioDurationSec") : null;
                    _voiceHud?.ApplyRemoteFeedback(sessionId, phase, text, detail, historyCount, code, audioDurationSec);
                    req.Reply(true, new { updated = true }, null);
                    break;
                }
                default:
                    req.Reply(false, null, $"未知方法: {method}");
                    break;
            }
        }

        private void HandleBridgeClientConnected()
        {
            // 新 WebSocket 客户端连接后，下一帧立刻采样并推送最新快照，消除 0~2 秒首帧盲窗
            _forceImmediateSnapshot = true;
        }

        private void HandleBagChanged(string changeKind, string summary, ItemInfoDto currentItem)
        {
            if (_bridge == null || _bridge.ClientCount <= 0 || _sampler == null || _companion == null) return;
            try
            {
                // 1) 零延迟推送只读最新快照，让桌宠侧 lastSnapshot.companion.bagItem 当帧即刻更新
                GameStateSnapshot snap = _sampler.Capture(_companion.BuildCompanionState(), out _, detectEdges: false);
                _bridge.BroadcastEvent("state_snapshot", snap);

                // 2) 同时发送 bag_changed 事实事件（搭车汇总用，不触发主动闲聊，但玩家立刻下指令时第一时间可见）
                var data = new Dictionary<string, object>
                {
                    ["changeKind"] = changeKind ?? "changed",
                    ["hasItem"] = currentItem != null,
                    ["itemName"] = currentItem?.Name ?? string.Empty,
                    ["category"] = currentItem?.Category ?? string.Empty
                };
                _bridge.BroadcastEvent("state_edge", new StateEdgeEvent
                {
                    EdgeType = "bag_changed",
                    Severity = "normal",
                    Summary = string.IsNullOrWhiteSpace(summary)
                        ? (currentItem != null
                            ? $"你的背包已更新，当前存放「{currentItem.Name}」。"
                            : "你的背包现已清空。")
                        : summary,
                    Data = data
                });
            }
            catch (Exception ex)
            {
                if (_config != null && _config.VerboseLogging.Value)
                {
                    Logger.LogWarning($"[Plugin] 推送背包变更事件异常: {ex.Message}");
                }
            }
        }

        private void HandlePrankWatchChanged()
        {
            if (_bridge == null || _bridge.ClientCount <= 0 || _sampler == null || _companion == null) return;
            try
            {
                // 静默推送只读最新快照，让桌宠侧立刻同步使坏备忘状态（零额外事件开销）
                GameStateSnapshot snap = _sampler.Capture(_companion.BuildCompanionState(), out _, detectEdges: false);
                _bridge.BroadcastEvent("state_snapshot", snap);
            }
            catch { }
        }

        private void HandleNarrativeEdgeEvent(string edgeType, string severity, string summary)
        {
            if (_bridge != null && _bridge.ClientCount > 0)
            {
                _bridge.BroadcastEvent("state_edge", new StateEdgeEvent
                {
                    EdgeType = edgeType,
                    Severity = string.IsNullOrWhiteSpace(severity) ? "normal" : severity,
                    Summary = summary
                });
            }
        }

        private void HandleHelpingHandEvent(string edgeType, string severity, string summary, Dictionary<string, object> data)
        {
            if (_bridge == null || _bridge.ClientCount <= 0) return;
            try
            {
                if (_sampler != null && _companion != null)
                {
                    GameStateSnapshot snap = _sampler.Capture(_companion.BuildCompanionState(), out _, detectEdges: false);
                    _bridge.BroadcastEvent("state_snapshot", snap);
                }
                _bridge.BroadcastEvent("state_edge", new StateEdgeEvent
                {
                    EdgeType = edgeType,
                    Severity = string.IsNullOrWhiteSpace(severity) ? "normal" : severity,
                    Summary = summary,
                    Data = data ?? new Dictionary<string, object>()
                });
            }
            catch (Exception ex)
            {
                if (_config != null && _config.VerboseLogging.Value)
                {
                    Logger.LogWarning($"[Plugin] 推送拉一把事件异常: {ex.Message}");
                }
            }
        }

        private void HandleRealCutsceneStageEntered(string stageKey, string summary)
        {
            if (_bridge == null || _bridge.ClientCount <= 0) return;
            try
            {
                if (_sampler != null && _companion != null)
                {
                    GameStateSnapshot snap = _sampler.Capture(_companion.BuildCompanionState(), out _, detectEdges: false);
                    _bridge.BroadcastEvent("state_snapshot", snap);
                }
                _bridge.BroadcastEvent("state_edge", new StateEdgeEvent
                {
                    EdgeType = "cutscene_started",
                    Severity = "high",
                    Summary = summary,
                    Data = new Dictionary<string, object>
                    {
                        ["stage"] = stageKey ?? string.Empty
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"[Plugin] 推送实机过场事件异常: {ex.Message}");
            }
        }

        private void HandleClimbLethalRiskDetected(ClimbLethalRiskPayload payload)
        {
            if (_bridge != null && _bridge.ClientCount > 0 && payload != null)
            {
                _bridge.BroadcastEvent("climb_lethal_risk", payload);
            }
        }

        private void HandleFatalCollapseDetected(FatalCollapsePayload payload)
        {
            if (_bridge != null && _bridge.ClientCount > 0 && payload != null)
            {
                _bridge.BroadcastEvent("fatal_collapse", payload);
            }
        }

        private void HandleCompanionReunited(CompanionReunitedPayload payload)
        {
            if (_bridge != null && _bridge.ClientCount > 0 && payload != null)
            {
                _bridge.BroadcastEvent("companion_reunited", payload);
            }
        }

        private void HandleVoiceUtterance(VoiceUtterancePayload payload)
        {
            if (_bridge != null && _bridge.ClientCount > 0 && payload != null)
            {
                _bridge.BroadcastEvent("voice_utterance", payload);
            }
        }

        private void HandleVoicePttState(VoicePttStatePayload payload)
        {
            if (_bridge != null && _bridge.ClientCount > 0 && payload != null)
            {
                _bridge.BroadcastEvent("voice_ptt_state", payload);
            }
        }

        private void HandleVoiceManualWake(string speakerId, string speakerName)
        {
            if (_bridge != null && _bridge.ClientCount > 0)
            {
                _bridge.BroadcastEvent("voice_manual_wake", new
                {
                    speakerRole = "player",
                    speakerId = string.IsNullOrWhiteSpace(speakerId) ? "player:local" : speakerId,
                    speakerName = string.IsNullOrWhiteSpace(speakerName) ? "玩家" : speakerName
                });
            }
        }

        private void HandlePttLocalCue(PttLocalCue cue)
        {
            try
            {
                _voiceHud?.OnLocalPttCue(cue);
                switch (cue.Kind)
                {
                    case PttLocalCueKind.Start:
                        _companion?.SetPttListening(true);
                        _companion?.SfxSynth?.PlayPttStartCue();
                        break;
                    case PttLocalCueKind.EndDispatched:
                    case PttLocalCueKind.EndQuickTap:
                        _companion?.SetPttListening(false);
                        _companion?.SfxSynth?.PlayPttEndCue();
                        break;
                    case PttLocalCueKind.EndEmpty:
                    case PttLocalCueKind.Cancel:
                    case PttLocalCueKind.BridgeOffline:
                    case PttLocalCueKind.NoMicrophone:
                        _companion?.SetPttListening(false);
                        _companion?.SfxSynth?.PlayPttCancelCue();
                        break;
                }
            }
            catch { }
        }

        private object BuildHelloPayload()
        {
            return new
            {
                modVersion = PluginVersion,
                game = "PEAK",
                unityVersion = Application.unityVersion,
                protocolVersion = 3,
                capabilities = new
                {
                    scoutCamera = true,
                    terrainScan = true,
                    photonSync = _config != null && _config.EnablePhotonSync.Value,
                    visualModes = new[] { "placeholder", "billboard", "glb", "live2d_spout2" },
                    live2dSpout2 = true,
                    vtuberSubtitleBridge = true,
                    companionBag = true,
                    bodyAttachmentRemoval = true,
                    itemInspector = true,
                    gripRescue = true,
                    sacrificeRevive = true,
                    sacrificeMark = true,
                    offlineStandalone = true,
                    voiceCaptureReserved = true,
                    pushToTalkSession = true,
                    nativeVoiceHud = true,
                    voiceOutputReserved = _config != null && _config.EnableVoiceOutput.Value,
                    ttsVoiceChunkBroadcast = _config != null && _config.EnablePhotonSync.Value && _config.EnableVoiceOutput.Value
                }
            };
        }

        private void OnDestroy()
        {
            if (_config != null && _reloadVisualHandler != null)
            {
                _config.VisualMode.SettingChanged -= _reloadVisualHandler;
                _config.GlbFileName.SettingChanged -= _reloadVisualHandler;
                _config.CompanionScale.SettingChanged -= _reloadVisualHandler;
                _reloadVisualHandler = null;
            }
            if (_config != null && _refreshAudioAndNameHandler != null)
            {
                _config.CompanionName.SettingChanged -= _refreshAudioAndNameHandler;
                _config.EnableVoiceOutput.SettingChanged -= _refreshAudioAndNameHandler;
                _config.VoiceOutputVolume.SettingChanged -= _refreshAudioAndNameHandler;
                _refreshAudioAndNameHandler = null;
            }
            if (_config != null && _refreshColorHandler != null)
            {
                _config.FollowPlayerColor.SettingChanged -= _refreshColorHandler;
                _config.CustomColorHex.SettingChanged -= _refreshColorHandler;
                _refreshColorHandler = null;
            }
            if (_companion != null)
            {
                _companion.OnProactiveEvent -= HandleNarrativeEdgeEvent;
                if (_companion.Inventory != null)
                {
                    _companion.Inventory.OnBagChanged -= HandleBagChanged;
                }
                if (_companion.PrankController != null)
                {
                    _companion.PrankController.OnPrankWatchChanged -= HandlePrankWatchChanged;
                }
            }
            if (_bridge != null)
            {
                _bridge.OnClientConnected -= HandleBridgeClientConnected;
            }
            if (_companion != null && _companion.RescueDirector != null)
            {
                _companion.RescueDirector.OnNarrativeEdge -= HandleNarrativeEdgeEvent;
                _companion.RescueDirector.OnClimbLethalRiskDetected -= HandleClimbLethalRiskDetected;
                _companion.RescueDirector.OnFatalCollapseDetected -= HandleFatalCollapseDetected;
                _companion.RescueDirector.OnCompanionReunited -= HandleCompanionReunited;
            }
            try { _harmony?.UnpatchSelf(); } catch { }
            if (_voiceCapture != null)
            {
                _voiceCapture.OnUtteranceCaptured -= HandleVoiceUtterance;
                _voiceCapture.OnPttStateChanged -= HandleVoicePttState;
                _voiceCapture.OnManualWakeRequested -= HandleVoiceManualWake;
                _voiceCapture.OnPttLocalCue -= HandlePttLocalCue;
            }
            try { _voiceCapture?.StopCapture(); } catch { }
            try { _voiceHud?.Dispose(); } catch { }
            _voiceHud = null;
            try { _bridge?.Dispose(); } catch { }
            if (_runtimeHost != null)
            {
                DestroyImmediate(_runtimeHost);
                _runtimeHost = null;
            }
            if (Instance == this) Instance = null;
        }

        /// <summary>
        /// 解析伴侣资源目录（兼容常规 BepInEx/plugins 加载与 ScriptEngine 的 BepInEx/scripts 热重载）。
        /// </summary>
        private static string ResolveResourcePluginDir(string infoLocation)
        {
            string dir = !string.IsNullOrWhiteSpace(infoLocation) ? Path.GetDirectoryName(infoLocation) : null;
            bool isFromScripts = !string.IsNullOrEmpty(dir) &&
                                 string.Equals(new DirectoryInfo(dir).Name, "scripts", StringComparison.OrdinalIgnoreCase);

            if (string.IsNullOrEmpty(dir) || isFromScripts)
            {
                string thunderstoreDir = Path.Combine(Paths.PluginPath, "Cortico-PeakCompanion");
                if (Directory.Exists(thunderstoreDir)) return thunderstoreDir;
                string fallbackDir = Path.Combine(Paths.PluginPath, PluginName);
                return Directory.Exists(fallbackDir) ? fallbackDir : thunderstoreDir;
            }
            return dir;
        }

        private static bool HasTargetAttachments(Character local, string targetSpecifier)
        {
            try
            {
                Character target = ItemInspector.ResolveTargetCharacter(targetSpecifier, out _) ?? local;
                return target != null && BodyAttachmentHelper.Inspect(target).TotalCount > 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
