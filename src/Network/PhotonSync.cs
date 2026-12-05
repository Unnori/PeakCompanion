using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx.Logging;
using ExitGames.Client.Photon;
using PeakCompanion.Audio;
using PeakCompanion.Config;
using PeakCompanion.Core;
using PeakCompanion.UI;
using PeakCompanion.Visual;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PeakCompanion.Network
{
    /// <summary>
    /// 基于 Photon PUN 2 RaiseEvent 的伴侣联机同步：
    /// - 默认 EventCode = 189（可配置），载荷附魔数头 "PKCP" 与协议版本，避免与其它 Mod 冲突。
    /// - 未安装本 Mod 的队友客户端会由 Photon 自动忽略未知 EventCode，不影响原版联机。
    /// - 房主装有本 Mod 时，非房主物品互换/取出/生成/整活抛掷通过房主权威代理执行，彻底杜绝刷物品与掉线设施消失。
    /// - 单人模式或 Photon 未连接时自动静默跳过。
    /// </summary>
    public sealed class PhotonSync : MonoBehaviour, IOnEventCallback, IInRoomCallbacks
    {
        private const string PacketMagic = "PKCP";
        private const byte PacketVersion = 1;
        private const byte SubTypePose = 1;
        private const byte SubTypeBubble = 2;
        private const byte SubTypeEmote = 3;
        // 4 已废弃（原未压缩整包 WAV，现统一走 SubTypeVoiceChunk = 8）
        private const byte SubTypeHide = 5;          // 伴侣牺牲融合进入玩家体内时立即通知远端隐藏实体
        private const byte SubTypeSacrificeMark = 6; // 伴侣牺牲常驻印记（双腕光环 + 背侧微尘，两段式）联机同步
        private const byte SubTypeUnstickItem = 7;   // 伴侣代为拔除仙人球/黏附道具时通知远端同步脱离
        private const byte SubTypeVoiceChunk = 8;    // 降采样 12kHz IMA ADPCM 分片伴侣语音（每片 <= 8KB，防队友卡顿/踢房）
        private const byte SubTypeHitStun = 9;       // 伴侣受击进入物理眩晕击飞时的可靠瞬时广播（位置/初速/角速度/异常类型）
        private const byte SubTypeRemoteHitRequest = 10; // 投掷端 0ms 命中远端伴侣后发往属主客户端的可靠受击同步请求
        private const byte SubTypeCapabilities = 11;     // Mod 联机协议能力位心跳（房主权威物品代理/Quicksave/解网/整活代理）
        private const byte SubTypeMasterBagGiveOrSwap = 12; // 非房主请求房主原子执行背包取出/互换（Player.AddItem 仅房主有效）
        private const byte SubTypeMasterBagGiveAck = 13;    // 房主回执背包取出/互换结果
        private const byte SubTypeMasterSpawnItem = 14;     // 非房主请求房主以 RoomObject/InstantiateItemRoom 生成物品或设施
        private const byte SubTypeMasterPrankControl = 15;  // 非房主请求房主权威执行整活叼取/搬运/抛掷（绝不抢夺房主所有权）
        private const byte SubTypeClearWebRequest = 16;     // 请求目标队友属主端权威清除缠身蛛网（STATUSTYPE.Web）
        private const byte SubTypeQuicksaveBagSync = 17;    // 房主 Quicksave 存盘/读档/清档事务同步至全体非房主客户端
        private const byte SubTypeReveal = 18;              // 伴侣在篝火重聚现身时立即解除远端防幽灵隐藏冷却
        // 19 已废弃（CheckpointFlag 保留由放置者本机 Instantiate 持有所有权）
        private const byte SubTypeMasterConsumeFakeItem = 20;    // 非房主伴侣请求房主原子消费 FakeItem（雪堆/野生仙人球）并生成真实房间物品
        private const byte SubTypeMasterConsumeFakeItemAck = 21; // 房主回执消费 FakeItem 后生成的房间物品 viewId
        private const byte SubTypeLightState = 22;               // 伴侣随身照明（火把/提灯/仙子提灯/蜡烛）点亮/熄灭可靠瞬时同步
        private const byte SubTypeMasterWarpPlayer = 23;         // 非房主使用已确认传送道具时请求房主权威广播 WarpPlayerRPC

        public const int CapItemRelay = 1 << 0;
        public const int CapQuicksaveSync = 1 << 1;
        public const int CapWebClear = 1 << 2;
        public const int CapPrankRelay = 1 << 3;
        public const int CapFakeItemConsume = 1 << 4;
        public const int CapLightSync = 1 << 5;
        public const int CapWarpRelay = 1 << 6;
        public const int AllCapabilities = CapItemRelay | CapQuicksaveSync | CapWebClear | CapPrankRelay | CapFakeItemConsume | CapLightSync | CapWarpRelay;

        public const byte QuicksaveOpSave = 0;
        public const byte QuicksaveOpLoad = 1;
        public const byte QuicksaveOpDestroy = 2;

        private const int VoiceBroadcastSampleRate = 12000;
        private const int VoiceChunkBytes = 8192;
        private const int MaxVoiceChunks = 24; // 约 32 秒 12kHz ADPCM 语音上限

        public static PhotonSync Instance { get; private set; }

        private CompanionConfig _config;
        private CompanionController _localCompanion;
        private ManualLogSource _log;
        private MasterItemRelay _masterRelay;

        private readonly Dictionary<int, RemoteCompanionProxy> _remotes = new Dictionary<int, RemoteCompanionProxy>();
        private readonly Dictionary<int, RemoteSacrificeMarkEntry> _remoteMarks = new Dictionary<int, RemoteSacrificeMarkEntry>();
        private readonly Dictionary<int, int> _moddedActorCaps = new Dictionary<int, int>();
        private readonly Dictionary<int, float> _hiddenActorsUntil = new Dictionary<int, float>();
        private readonly Dictionary<int, PendingBagGiveOp> _pendingBagGiveOps = new Dictionary<int, PendingBagGiveOp>();
        private readonly Dictionary<int, PendingFakeConsumeOp> _pendingFakeConsumeOps = new Dictionary<int, PendingFakeConsumeOp>();

        private float _nextPoseBroadcastTime;
        private float _nextMarkHeartbeatTime;
        private float _nextCapHeartbeatTime;
        private bool _wasInRoom;
        private int _voiceSessionSeq;
        private int _bagGiveReqSeq;
        private int _fakeConsumeReqSeq;
        private Coroutine _voiceStreamRoutine;
        private bool _registered;

        private sealed class PendingBagGiveOp
        {
            public int ReqId;
            public float Deadline;
            public Action<bool, bool> OnComplete;
        }

        private sealed class PendingFakeConsumeOp
        {
            public int ReqId;
            public float Deadline;
            public Action<bool, int> OnComplete;
        }

        private sealed class RemoteSacrificeMarkEntry
        {
            public SacrificeMarkVisual Visual;
            public bool IsMergedPhase;
            public Color Color;
            public float LastSeenTime;
        }

        public bool IsInOnlineRoom
        {
            get
            {
                try { return PhotonNetwork.IsConnected && PhotonNetwork.InRoom && !PhotonNetwork.OfflineMode; }
                catch { return false; }
            }
        }

        public bool IsMasterClientModded(int requiredCapMask = CapItemRelay)
        {
            if (!IsInOnlineRoom || _config == null || !_config.EnablePhotonSync.Value) return false;
            try
            {
                if (PhotonNetwork.IsMasterClient) return true;
                Photon.Realtime.Player mc = PhotonNetwork.MasterClient;
                if (mc == null) return false;
                return _moddedActorCaps.TryGetValue(mc.ActorNumber, out int caps) && (caps & requiredCapMask) == requiredCapMask;
            }
            catch
            {
                return false;
            }
        }

        public bool IsActorModded(int actorNumber, int requiredCapMask = CapItemRelay)
        {
            if (actorNumber <= 0 || !IsInOnlineRoom || _config == null || !_config.EnablePhotonSync.Value) return false;
            try
            {
                if (PhotonNetwork.LocalPlayer != null && PhotonNetwork.LocalPlayer.ActorNumber == actorNumber) return true;
                return _moddedActorCaps.TryGetValue(actorNumber, out int caps) && (caps & requiredCapMask) == requiredCapMask;
            }
            catch
            {
                return false;
            }
        }

        public void Initialize(CompanionConfig config, CompanionController localCompanion, ManualLogSource log)
        {
            Instance = this;
            _config = config;
            _localCompanion = localCompanion;
            _log = log;
            _masterRelay = new MasterItemRelay(this, this, _log);

            if (_localCompanion != null)
            {
                _localCompanion.OnSpoken += BroadcastBubble;
                _localCompanion.OnEmoteTriggered += BroadcastEmote;
                _localCompanion.OnStunnedPhysicsTriggered += BroadcastHitStun;
                if (_localCompanion.RescueDirector != null)
                {
                    _localCompanion.RescueDirector.OnCompanionVanishedInWorld += BroadcastHide;
                    _localCompanion.RescueDirector.OnCompanionRevealedInWorld += BroadcastReveal;
                    _localCompanion.RescueDirector.OnSacrificeMarkChanged += BroadcastSacrificeMark;
                }
            }

            SceneManager.sceneLoaded += HandleSceneLoaded;
            RegisterCallbacks();
        }

        private void RegisterCallbacks()
        {
            if (_registered) return;
            try
            {
                PhotonNetwork.AddCallbackTarget(this);
                _registered = true;
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[PhotonSync] 注册 Photon 回调失败（已降级为纯本地模式）: {ex.Message}");
            }
        }

        private bool CanBroadcast()
        {
            if (_config == null || !_config.Enabled.Value || !_config.EnablePhotonSync.Value || _localCompanion == null || !_localCompanion.IsVisible)
                return false;
            return IsInOnlineRoom;
        }

        private void Update()
        {
            if (_config == null) return;

            bool inRoom = IsInOnlineRoom;
            if (!inRoom)
            {
                if (_wasInRoom)
                {
                    _wasInRoom = false;
                    ResetRoomScopedState();
                }
                else
                {
                    if (_remotes.Count > 0) ClearAllRemotes();
                    if (_remoteMarks.Count > 0) ClearRemoteMarks();
                }
                return;
            }

            if (!_wasInRoom)
            {
                _wasInRoom = true;
                _nextCapHeartbeatTime = 0f;
            }

            if (_config.EnablePhotonSync.Value && Time.unscaledTime >= _nextCapHeartbeatTime)
            {
                _nextCapHeartbeatTime = Time.unscaledTime + (PhotonNetwork.IsMasterClient ? 4.0f : 6.0f);
                BroadcastCapabilities();
            }

            if (CanBroadcast() && Time.unscaledTime >= _nextPoseBroadcastTime)
            {
                float hz = Mathf.Clamp(_config.PhotonSyncHz.Value, 1f, 20f);
                // 物理眩晕击飞/翻滚期间自动拉高同步频率至 20Hz，让远端画面轨迹顺滑连贯
                if (_localCompanion != null && _localCompanion.InteractionState == CompanionInteractionState.StunnedPhysics)
                {
                    hz = Mathf.Max(hz, 20f);
                }
                _nextPoseBroadcastTime = Time.unscaledTime + (1f / hz);
                BroadcastPose();
            }

            if (_config.Enabled.Value &&
                _config.EnablePhotonSync.Value &&
                _localCompanion != null &&
                _localCompanion.RescueDirector != null &&
                _localCompanion.RescueDirector.HasActiveSacrificeMark &&
                Time.unscaledTime >= _nextMarkHeartbeatTime)
            {
                _nextMarkHeartbeatTime = Time.unscaledTime + 4.0f;
                BroadcastSacrificeMark(
                    active: true,
                    isMergedPhase: _localCompanion.RescueDirector.SacrificeMarkIsMergedPhase,
                    color: _localCompanion.CurrentBaseColor);
            }

            TickPendingBagGiveTimeouts();
            _masterRelay?.TickMaintenance();

            // 即使本机关闭了自己的伴侣开关，仍持续刷新并渲染房间内其他队友的伴侣与印记，互不干扰！
            TickAndPruneRemotes();
            TickRemoteMarks(Time.deltaTime);
        }

        private void BroadcastPose()
        {
            try
            {
                Vector3 pos = _localCompanion.GetNetworkBroadcastPose(out Quaternion worldRot, out bool isStunned);
                _localCompanion.GetNetworkLightSyncState(out bool lightLit, out ushort lightItemId);
                float yaw = worldRot.eulerAngles.y;
                Color bodyColor = _localCompanion.CurrentBaseColor;
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypePose,
                    pos.x, pos.y, pos.z,
                    yaw,
                    Loc.Name,
                    _localCompanion.ActiveVisualMode ?? "placeholder",
                    _localCompanion.CurrentExpression ?? "neutral",
                    _config.CompanionScale.Value,
                    bodyColor.r, bodyColor.g, bodyColor.b,
                    worldRot.x, worldRot.y, worldRot.z, worldRot.w,
                    isStunned,
                    lightLit,
                    (int)lightItemId
                };

                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.Others,
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendUnreliable);
            }
            catch (Exception ex)
            {
                if (_config.VerboseLogging.Value)
                    _log?.LogDebug($"[PhotonSync] 广播位姿失败: {ex.Message}");
            }
        }

        public void BroadcastHitStun(Vector3 pos, Vector3 launchVel, Vector3 angVel, float durationSec, string ailmentKind)
        {
            if (!CanBroadcast()) return;
            try
            {
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeHitStun,
                    pos.x, pos.y, pos.z,
                    launchVel.x, launchVel.y, launchVel.z,
                    angVel.x, angVel.y, angVel.z,
                    Mathf.Clamp(durationSec, 1.5f, 14.0f),
                    ailmentKind ?? "bonked"
                };

                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.Others,
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                if (_config.VerboseLogging.Value)
                    _log?.LogDebug($"[PhotonSync] 广播受击眩晕事件失败: {ex.Message}");
            }
        }

        internal void SendRemoteHitRequest(
            int targetOwnerActorNr,
            Vector3 impactPos,
            Vector3 launchVel,
            Vector3 angVel,
            string itemName,
            string itemKind,
            float impactSpeed,
            string throwerName)
        {
            if (_config == null || !_config.EnablePhotonSync.Value || targetOwnerActorNr <= 0) return;
            try
            {
                if (!PhotonNetwork.IsConnected || !PhotonNetwork.InRoom || PhotonNetwork.OfflineMode) return;
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeRemoteHitRequest,
                    impactPos.x, impactPos.y, impactPos.z,
                    launchVel.x, launchVel.y, launchVel.z,
                    angVel.x, angVel.y, angVel.z,
                    itemName ?? "道具",
                    itemKind ?? "bonked",
                    impactSpeed,
                    throwerName ?? string.Empty
                };

                var opts = new RaiseEventOptions
                {
                    TargetActors = new[] { targetOwnerActorNr },
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                if (_config.VerboseLogging.Value)
                    _log?.LogDebug($"[PhotonSync] 发送远端伴侣命中预判请求失败: {ex.Message}");
            }
        }

        public void BroadcastBubble(string text, string expression, float? durationSec)
        {
            if (!CanBroadcast() || string.IsNullOrWhiteSpace(text)) return;
            try
            {
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeBubble,
                    text,
                    expression ?? "neutral",
                    durationSec ?? 0f,
                    Loc.Name
                };

                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.Others,
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                if (_config.VerboseLogging.Value)
                    _log?.LogDebug($"[PhotonSync] 广播气泡失败: {ex.Message}");
            }
        }

        public void BroadcastEmote(string emote, float durationSec)
        {
            if (!CanBroadcast() || string.IsNullOrWhiteSpace(emote)) return;
            try
            {
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeEmote,
                    emote,
                    durationSec
                };

                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.Others,
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                if (_config.VerboseLogging.Value)
                    _log?.LogDebug($"[PhotonSync] 广播动作失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 向安装了本 Mod 的队友同步伴侣独立 3D 语音（不经过玩家麦克风）：
        /// 自动将原始 WAV 降至 12kHz 单声道并做 4:1 IMA ADPCM 压缩（~6 KB/s），按每片 <= 8KB 节流分片下发，防止队友端掉帧或触发 Photon 断连。
        /// </summary>
        public void BroadcastVoiceWav(byte[] wavBytes)
        {
            if (!CanBroadcast() || wavBytes == null || wavBytes.Length < 44) return;
            try
            {
                if (!CompanionVoiceOutput.TryDecodePcm16Wav(wavBytes, out float[] samples, out int channels, out int srcRate, out string decErr))
                {
                    if (_config.VerboseLogging.Value)
                        _log?.LogDebug($"[PhotonSync] 广播语音解码失败: {decErr}");
                    return;
                }

                short[] mono12k = AdpcmCodec.DownmixAndResampleToPcm16(samples, channels, srcRate, VoiceBroadcastSampleRate, maxSeconds: 24);
                if (mono12k == null || mono12k.Length == 0) return;

                byte[] adpcm = AdpcmCodec.EncodeImaAdpcm(mono12k);
                if (adpcm == null || adpcm.Length == 0) return;

                int totalChunks = (adpcm.Length + VoiceChunkBytes - 1) / VoiceChunkBytes;
                if (totalChunks > MaxVoiceChunks)
                {
                    totalChunks = MaxVoiceChunks;
                }

                if (_voiceStreamRoutine != null)
                {
                    StopCoroutine(_voiceStreamRoutine);
                    _voiceStreamRoutine = null;
                }

                int sessionId = ++_voiceSessionSeq;
                _voiceStreamRoutine = StartCoroutine(StreamVoiceChunksRoutine(sessionId, VoiceBroadcastSampleRate, mono12k.Length, adpcm, totalChunks));
            }
            catch (Exception ex)
            {
                if (_config.VerboseLogging.Value)
                    _log?.LogDebug($"[PhotonSync] 广播伴侣语音失败: {ex.Message}");
            }
        }

        private IEnumerator StreamVoiceChunksRoutine(int sessionId, int sampleRate, int totalSampleCount, byte[] adpcm, int totalChunks)
        {
            var opts = new RaiseEventOptions
            {
                Receivers = ReceiverGroup.Others,
                CachingOption = EventCaching.DoNotCache
            };

            for (int i = 0; i < totalChunks; i++)
            {
                if (!CanBroadcast()) break;

                int offset = i * VoiceChunkBytes;
                int len = Mathf.Min(VoiceChunkBytes, adpcm.Length - offset);
                if (len <= 0) break;

                byte[] slice = new byte[len];
                Buffer.BlockCopy(adpcm, offset, slice, 0, len);

                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeVoiceChunk,
                    sessionId,
                    i,
                    totalChunks,
                    sampleRate,
                    totalSampleCount,
                    slice
                };

                try
                {
                    PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
                }
                catch (Exception ex)
                {
                    if (_config.VerboseLogging.Value)
                        _log?.LogDebug($"[PhotonSync] 发送语音分片 {i + 1}/{totalChunks} 失败: {ex.Message}");
                    break;
                }

                // 每片间隔 ~22ms 温和流控，防止瞬间塞满 Photon 发送队列导致队友卡顿
                if (i + 1 < totalChunks)
                {
                    yield return new WaitForSecondsRealtime(0.022f);
                }
            }

            _voiceStreamRoutine = null;
        }

        public void BroadcastHide()
        {
            if (_config == null || !_config.EnablePhotonSync.Value) return;
            try
            {
                if (!PhotonNetwork.IsConnected || !PhotonNetwork.InRoom || PhotonNetwork.OfflineMode) return;
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeHide
                };
                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.Others,
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch { }
        }

        public void BroadcastSacrificeMark(bool active, bool isMergedPhase, Color color)
        {
            if (_config == null || !_config.EnablePhotonSync.Value) return;
            try
            {
                if (!PhotonNetwork.IsConnected || !PhotonNetwork.InRoom || PhotonNetwork.OfflineMode) return;
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeSacrificeMark,
                    active,
                    isMergedPhase,
                    color.r, color.g, color.b
                };
                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.Others,
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch { }
        }

        public void BroadcastUnstickItem(int itemViewId)
        {
            if (_config == null || !_config.EnablePhotonSync.Value || itemViewId <= 0) return;
            try
            {
                if (!IsInOnlineRoom) return;
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeUnstickItem,
                    itemViewId
                };
                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.Others,
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch { }
        }

        private void BroadcastCapabilities()
        {
            if (_config == null || !_config.EnablePhotonSync.Value || !IsInOnlineRoom) return;
            try
            {
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeCapabilities,
                    AllCapabilities
                };
                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.Others,
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch { }
        }

        public void BroadcastReveal()
        {
            if (_config == null || !_config.EnablePhotonSync.Value || !IsInOnlineRoom) return;
            try
            {
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeReveal
                };
                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.Others,
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch { }
        }

        public void BroadcastLightState(bool lit, ushort itemId)
        {
            if (_config == null || !_config.EnablePhotonSync.Value || !IsInOnlineRoom) return;
            try
            {
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeLightState,
                    lit,
                    (int)itemId
                };
                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.Others,
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch { }
        }

        /// <summary>
        /// 非房主请求房主原子执行伴侣背包「取出」或「互换（先清旧手槽再 AddItem）」；
        /// 仅在已检测到房主装有本 Mod 且支持 CapItemRelay 时发送，超时 1.8s 自动触发回调兜底防止物品丢失。
        /// </summary>
        public bool RequestMasterBagGiveOrSwap(
            ushort giveItemId,
            ItemInstanceData giveData,
            Vector3 dropFallbackPos,
            bool clearHotbarFirst,
            byte clearSlotIdx,
            Action<bool, bool> onComplete)
        {
            if (!IsInOnlineRoom || PhotonNetwork.IsMasterClient || !IsMasterClientModded(CapItemRelay))
                return false;

            try
            {
                int reqId = ++_bagGiveReqSeq;
                byte[] dataBytes = CompanionBagPersistence.SerializeItemDataBytes(giveData, _log);
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeMasterBagGiveOrSwap,
                    reqId,
                    (int)giveItemId,
                    dataBytes,
                    dropFallbackPos.x, dropFallbackPos.y, dropFallbackPos.z,
                    clearHotbarFirst,
                    clearSlotIdx
                };

                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.MasterClient,
                    CachingOption = EventCaching.DoNotCache
                };
                if (!PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable))
                    return false;

                if (onComplete != null)
                {
                    _pendingBagGiveOps[reqId] = new PendingBagGiveOp
                    {
                        ReqId = reqId,
                        Deadline = Time.unscaledTime + 3.5f,
                        OnComplete = onComplete
                    };
                }
                return true;
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[PhotonSync] 发送房主原子取出/互换请求失败: {ex.Message}");
                return false;
            }
        }

        internal void SendMasterBagGiveAck(int targetActorNr, int reqId, bool ok, bool addedToSlot)
        {
            if (!IsInOnlineRoom || targetActorNr <= 0) return;
            try
            {
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeMasterBagGiveAck,
                    reqId,
                    ok,
                    addedToSlot
                };
                var opts = new RaiseEventOptions
                {
                    TargetActors = new[] { targetActorNr },
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch { }
        }

        public bool RequestMasterSpawnItem(
            byte mode,
            int itemId,
            string prefabName,
            ItemInstanceData data,
            Vector3 pos,
            Quaternion rot,
            Vector3 vec1,
            Vector3 vec2,
            int intParam1 = 0,
            int intParam2 = 0,
            float floatParam1 = 0f,
            float floatParam2 = 0f,
            bool boolParam1 = false,
            bool boolParam2 = false)
        {
            if (!IsInOnlineRoom || PhotonNetwork.IsMasterClient || !IsMasterClientModded(CapItemRelay))
                return false;

            try
            {
                byte[] dataBytes = data != null ? CompanionBagPersistence.SerializeItemDataBytes(data, _log) : Array.Empty<byte>();
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeMasterSpawnItem,
                    mode,
                    itemId,
                    prefabName ?? string.Empty,
                    dataBytes,
                    pos.x, pos.y, pos.z,
                    rot.x, rot.y, rot.z, rot.w,
                    vec1.x, vec1.y, vec1.z,
                    vec2.x, vec2.y, vec2.z,
                    intParam1,
                    intParam2,
                    floatParam1,
                    floatParam2,
                    boolParam1,
                    boolParam2
                };
                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.MasterClient,
                    CachingOption = EventCaching.DoNotCache
                };
                return PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[PhotonSync] 发送房主生成房间物品请求失败 (mode={mode}): {ex.Message}");
                return false;
            }
        }

        public bool SendMasterPrankControl(
            byte phase,
            int itemViewId,
            Vector3 pos,
            Quaternion rot,
            Vector3 launchVel,
            Vector3 angVel,
            int throwerViewId = -1,
            bool aimedAtOwnerNullThrower = false,
            bool lightDynamite = false)
        {
            if (!IsInOnlineRoom || PhotonNetwork.IsMasterClient || itemViewId <= 0 || !IsMasterClientModded(CapPrankRelay))
                return false;

            try
            {
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeMasterPrankControl,
                    phase,
                    itemViewId,
                    pos.x, pos.y, pos.z,
                    rot.x, rot.y, rot.z, rot.w,
                    launchVel.x, launchVel.y, launchVel.z,
                    angVel.x, angVel.y, angVel.z,
                    throwerViewId,
                    aimedAtOwnerNullThrower,
                    lightDynamite
                };
                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.MasterClient,
                    CachingOption = EventCaching.DoNotCache
                };
                SendOptions sendOpt = phase == MasterItemRelay.PrankPhaseMove
                    ? SendOptions.SendUnreliable
                    : SendOptions.SendReliable;
                return PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, sendOpt);
            }
            catch
            {
                return false;
            }
        }

        public bool RequestClearTeammateWeb(int targetActorNr)
        {
            if (!IsInOnlineRoom || targetActorNr <= 0 || !IsActorModded(targetActorNr, CapWebClear))
                return false;

            try
            {
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeClearWebRequest
                };
                var opts = new RaiseEventOptions
                {
                    TargetActors = new[] { targetActorNr },
                    CachingOption = EventCaching.DoNotCache
                };
                return PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch
            {
                return false;
            }
        }

        public void BroadcastQuicksaveBagSync(byte op, string runId)
        {
            if (_config == null || !_config.EnablePhotonSync.Value || !IsInOnlineRoom || !PhotonNetwork.IsMasterClient)
                return;
            try
            {
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeQuicksaveBagSync,
                    op,
                    runId ?? string.Empty
                };
                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.Others,
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch { }
        }

        public bool RequestMasterConsumeFakeItem(
            int fakeItemIndex,
            Vector3 spawnPos,
            Quaternion spawnRot,
            Action<bool, int> onComplete)
        {
            if (!IsInOnlineRoom || PhotonNetwork.IsMasterClient || fakeItemIndex < 0 || !IsMasterClientModded(CapFakeItemConsume))
                return false;

            try
            {
                int reqId = ++_fakeConsumeReqSeq;
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeMasterConsumeFakeItem,
                    reqId,
                    fakeItemIndex,
                    spawnPos.x, spawnPos.y, spawnPos.z,
                    spawnRot.x, spawnRot.y, spawnRot.z, spawnRot.w
                };
                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.MasterClient,
                    CachingOption = EventCaching.DoNotCache
                };
                if (!PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable))
                    return false;

                if (onComplete != null)
                {
                    _pendingFakeConsumeOps[reqId] = new PendingFakeConsumeOp
                    {
                        ReqId = reqId,
                        Deadline = Time.unscaledTime + 2.5f,
                        OnComplete = onComplete
                    };
                }
                return true;
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[PhotonSync] 发送房主消费 FakeItem 请求失败: {ex.Message}");
                return false;
            }
        }

        internal void SendMasterConsumeFakeItemAck(int targetActorNr, int reqId, bool ok, int spawnedViewId)
        {
            if (!IsInOnlineRoom || targetActorNr <= 0) return;
            try
            {
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeMasterConsumeFakeItemAck,
                    reqId,
                    ok,
                    spawnedViewId
                };
                var opts = new RaiseEventOptions
                {
                    TargetActors = new[] { targetActorNr },
                    CachingOption = EventCaching.DoNotCache
                };
                PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch { }
        }

        /// <summary>
        /// 非房主使用已确认传送类道具（如 Action_WarpToRandomPlayer）时，由于原版 Character.WarpPlayerRPC 仅接受房主发送，
        /// 通过已装本 Mod 的房主权威代发原生 WarpPlayerRPC，确保非房主客户端传送 100% 生效。
        /// </summary>
        public bool RequestMasterWarpPlayer(Vector3 destPos, bool poof = true)
        {
            if (!IsInOnlineRoom || PhotonNetwork.IsMasterClient || !IsMasterClientModded(CapWarpRelay))
                return false;

            try
            {
                object[] payload =
                {
                    PacketMagic,
                    PacketVersion,
                    SubTypeMasterWarpPlayer,
                    destPos.x, destPos.y, destPos.z,
                    poof
                };
                var opts = new RaiseEventOptions
                {
                    Receivers = ReceiverGroup.MasterClient,
                    CachingOption = EventCaching.DoNotCache
                };
                return PhotonNetwork.RaiseEvent(_config.SafePhotonEventCode, payload, opts, SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[PhotonSync] 发送房主权威传送请求失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 野房（未装本 Mod 的房主）安全兜底：非房主通过 PhotonNetwork.Instantiate 生成地面物品后，
        /// 延迟极短时间（确保 SetItemInstanceDataRPC 已发完）立即把所有权交还房主，
        /// 使房主在任意玩家按 E 拾取执行 Item.RequestPickup -> PhotonNetwork.Destroy 时合法拥有销毁权限，彻底杜绝刷物品！
        /// </summary>
        public void ScheduleHandoverItemToMaster(Item item, float delaySec = 0.08f)
        {
            if (item == null || !IsInOnlineRoom || PhotonNetwork.IsMasterClient) return;
            StartCoroutine(HandoverItemToMasterRoutine(item, delaySec));
        }

        private IEnumerator HandoverItemToMasterRoutine(Item item, float delaySec)
        {
            if (delaySec > 0f)
                yield return new WaitForSeconds(delaySec);
            else
                yield return null;

            if (item == null || item.gameObject == null) yield break;
            try
            {
                if (!IsInOnlineRoom || PhotonNetwork.IsMasterClient || PhotonNetwork.MasterClient == null)
                    yield break;
                if (item.itemState != ItemState.Ground)
                    yield break;
                PhotonView pv = item.photonView;
                if (pv != null && pv.IsMine)
                {
                    pv.TransferOwnership(PhotonNetwork.MasterClient);
                }
            }
            catch { }
        }

        public void OnEvent(EventData photonEvent)
        {
            if (photonEvent == null || _config == null || !_config.EnablePhotonSync.Value) return;
            if (photonEvent.Code != _config.SafePhotonEventCode) return;

            int sender = photonEvent.Sender;
            if (sender <= 0) return;
            try
            {
                if (PhotonNetwork.LocalPlayer != null && sender == PhotonNetwork.LocalPlayer.ActorNumber)
                    return;
            }
            catch { }

            if (!(photonEvent.CustomData is object[] data) || data.Length < 3) return;
            if (!(data[0] is string magic) || magic != PacketMagic) return;
            if (!(data[1] is byte ver) || ver != PacketVersion) return;
            if (!(data[2] is byte subType)) return;

            try
            {
                if (subType == SubTypeCapabilities && data.Length >= 4)
                {
                    int caps = Convert.ToInt32(data[3]);
                    _moddedActorCaps[sender] = caps;
                    return;
                }

                if (subType == SubTypeMasterBagGiveOrSwap && data.Length >= 11)
                {
                    if (!PhotonNetwork.IsMasterClient) return;
                    int reqId = Convert.ToInt32(data[3]);
                    ushort giveItemId = (ushort)Mathf.Clamp(Convert.ToInt32(data[4]), 0, ushort.MaxValue);
                    byte[] giveDataBytes = data[5] as byte[];
                    Vector3 dropPos = new Vector3(Convert.ToSingle(data[6]), Convert.ToSingle(data[7]), Convert.ToSingle(data[8]));
                    bool clearFirst = Convert.ToBoolean(data[9]);
                    byte clearSlotIdx = Convert.ToByte(data[10]);
                    _masterRelay?.HandleBagGiveOrSwap(sender, reqId, giveItemId, giveDataBytes, dropPos, clearFirst, clearSlotIdx);
                    return;
                }

                if (subType == SubTypeMasterBagGiveAck && data.Length >= 6)
                {
                    int reqId = Convert.ToInt32(data[3]);
                    bool ok = Convert.ToBoolean(data[4]);
                    bool addedToSlot = Convert.ToBoolean(data[5]);
                    if (_pendingBagGiveOps.TryGetValue(reqId, out PendingBagGiveOp op))
                    {
                        _pendingBagGiveOps.Remove(reqId);
                        try { op.OnComplete?.Invoke(ok, addedToSlot); } catch { }
                    }
                    return;
                }

                if (subType == SubTypeMasterSpawnItem && data.Length >= 26)
                {
                    if (!PhotonNetwork.IsMasterClient) return;
                    byte mode = Convert.ToByte(data[3]);
                    int itemId = Convert.ToInt32(data[4]);
                    string prefabName = data[5] as string ?? string.Empty;
                    byte[] dataBytes = data[6] as byte[];
                    Vector3 pos = new Vector3(Convert.ToSingle(data[7]), Convert.ToSingle(data[8]), Convert.ToSingle(data[9]));
                    Quaternion rot = new Quaternion(Convert.ToSingle(data[10]), Convert.ToSingle(data[11]), Convert.ToSingle(data[12]), Convert.ToSingle(data[13]));
                    if (rot.x * rot.x + rot.y * rot.y + rot.z * rot.z + rot.w * rot.w < 0.0001f) rot = Quaternion.identity;
                    else rot = Quaternion.Normalize(rot);
                    Vector3 vec1 = new Vector3(Convert.ToSingle(data[14]), Convert.ToSingle(data[15]), Convert.ToSingle(data[16]));
                    Vector3 vec2 = new Vector3(Convert.ToSingle(data[17]), Convert.ToSingle(data[18]), Convert.ToSingle(data[19]));
                    int intParam1 = Convert.ToInt32(data[20]);
                    int intParam2 = Convert.ToInt32(data[21]);
                    float floatParam1 = Convert.ToSingle(data[22]);
                    float floatParam2 = Convert.ToSingle(data[23]);
                    bool boolParam1 = Convert.ToBoolean(data[24]);
                    bool boolParam2 = Convert.ToBoolean(data[25]);
                    _masterRelay?.HandleMasterSpawnItem(
                        sender, mode, itemId, prefabName, dataBytes, pos, rot, vec1, vec2,
                        intParam1, intParam2, floatParam1, floatParam2, boolParam1, boolParam2);
                    return;
                }

                if (subType == SubTypeMasterPrankControl && data.Length >= 21)
                {
                    if (!PhotonNetwork.IsMasterClient) return;
                    byte phase = Convert.ToByte(data[3]);
                    int itemViewId = Convert.ToInt32(data[4]);
                    Vector3 pos = new Vector3(Convert.ToSingle(data[5]), Convert.ToSingle(data[6]), Convert.ToSingle(data[7]));
                    Quaternion rot = new Quaternion(Convert.ToSingle(data[8]), Convert.ToSingle(data[9]), Convert.ToSingle(data[10]), Convert.ToSingle(data[11]));
                    if (rot.x * rot.x + rot.y * rot.y + rot.z * rot.z + rot.w * rot.w < 0.0001f) rot = Quaternion.identity;
                    else rot = Quaternion.Normalize(rot);
                    Vector3 launchVel = new Vector3(Convert.ToSingle(data[12]), Convert.ToSingle(data[13]), Convert.ToSingle(data[14]));
                    Vector3 angVel = new Vector3(Convert.ToSingle(data[15]), Convert.ToSingle(data[16]), Convert.ToSingle(data[17]));
                    int throwerViewId = Convert.ToInt32(data[18]);
                    bool aimedAtOwner = Convert.ToBoolean(data[19]);
                    bool lightDynamite = Convert.ToBoolean(data[20]);
                    _masterRelay?.HandleMasterPrankControl(
                        sender, phase, itemViewId, pos, rot, launchVel, angVel, throwerViewId, aimedAtOwner, lightDynamite);
                    return;
                }

                if (subType == SubTypeClearWebRequest)
                {
                    Character local = StateSampler.TryGetLocalCharacter();
                    if (local != null)
                    {
                        BodyAttachmentHelper.ClearLocalWebAuthoritative(local, _log);
                    }
                    return;
                }

                if (subType == SubTypeQuicksaveBagSync && data.Length >= 5)
                {
                    // 仅接受来自房主的 Quicksave 事务通知
                    if (PhotonNetwork.MasterClient == null || sender != PhotonNetwork.MasterClient.ActorNumber)
                        return;
                    byte op = Convert.ToByte(data[3]);
                    string runId = data[4] as string ?? string.Empty;
                    CompanionInventory inv = _localCompanion != null ? _localCompanion.Inventory : null;
                    if (inv != null)
                    {
                        if (op == QuicksaveOpSave) inv.OnQuicksaveSaved(runId, broadcastToRoom: false);
                        else if (op == QuicksaveOpLoad) inv.OnQuicksaveLoaded(runId, broadcastToRoom: false);
                        else if (op == QuicksaveOpDestroy) inv.OnQuicksaveDestroyed(broadcastToRoom: false);
                    }
                    return;
                }

                if (subType == SubTypeReveal)
                {
                    _hiddenActorsUntil.Remove(sender);
                    return;
                }

                if (subType == SubTypeMasterConsumeFakeItem && data.Length >= 12)
                {
                    if (!PhotonNetwork.IsMasterClient) return;
                    int reqId = Convert.ToInt32(data[3]);
                    int fakeIdx = Convert.ToInt32(data[4]);
                    Vector3 spawnPos = new Vector3(Convert.ToSingle(data[5]), Convert.ToSingle(data[6]), Convert.ToSingle(data[7]));
                    Quaternion spawnRot = new Quaternion(Convert.ToSingle(data[8]), Convert.ToSingle(data[9]), Convert.ToSingle(data[10]), Convert.ToSingle(data[11]));
                    if (spawnRot.x * spawnRot.x + spawnRot.y * spawnRot.y + spawnRot.z * spawnRot.z + spawnRot.w * spawnRot.w < 0.0001f)
                        spawnRot = Quaternion.identity;
                    else
                        spawnRot = Quaternion.Normalize(spawnRot);
                    _masterRelay?.HandleConsumeFakeItemForPrank(sender, reqId, fakeIdx, spawnPos, spawnRot);
                    return;
                }

                if (subType == SubTypeMasterConsumeFakeItemAck && data.Length >= 6)
                {
                    int reqId = Convert.ToInt32(data[3]);
                    bool ok = Convert.ToBoolean(data[4]);
                    int viewId = Convert.ToInt32(data[5]);
                    if (_pendingFakeConsumeOps.TryGetValue(reqId, out PendingFakeConsumeOp op))
                    {
                        _pendingFakeConsumeOps.Remove(reqId);
                        try { op.OnComplete?.Invoke(ok, viewId); } catch { }
                    }
                    return;
                }

                if (subType == SubTypeMasterWarpPlayer && data.Length >= 7)
                {
                    if (!PhotonNetwork.IsMasterClient) return;
                    Vector3 destPos = new Vector3(
                        Convert.ToSingle(data[3]),
                        Convert.ToSingle(data[4]),
                        Convert.ToSingle(data[5]));
                    bool poof = Convert.ToBoolean(data[6]);
                    _masterRelay?.HandleMasterWarpPlayer(sender, destPos, poof);
                    return;
                }

                if (subType == SubTypeSacrificeMark && data.Length >= 8)
                {
                    bool markActive = Convert.ToBoolean(data[3]);
                    bool isMergedPhase = Convert.ToBoolean(data[4]);
                    Color markColor = new Color(
                        Mathf.Clamp01(Convert.ToSingle(data[5])),
                        Mathf.Clamp01(Convert.ToSingle(data[6])),
                        Mathf.Clamp01(Convert.ToSingle(data[7])),
                        1f);
                    ApplyRemoteSacrificeMark(sender, markActive, isMergedPhase, markColor);
                    return;
                }

                if (subType == SubTypeUnstickItem && data.Length >= 4)
                {
                    int viewId = Convert.ToInt32(data[3]);
                    ApplyRemoteUnstickItem(viewId);
                    return;
                }

                if (subType == SubTypeHide)
                {
                    _hiddenActorsUntil[sender] = Time.unscaledTime + 2.8f;
                    if (_remotes.TryGetValue(sender, out RemoteCompanionProxy toHide) && toHide != null)
                    {
                        UnityEngine.Object.Destroy(toHide.gameObject);
                    }
                    _remotes.Remove(sender);
                    return;
                }

                if (subType == SubTypeRemoteHitRequest && data.Length >= 16)
                {
                    Vector3 impactPos = new Vector3(Convert.ToSingle(data[3]), Convert.ToSingle(data[4]), Convert.ToSingle(data[5]));
                    Vector3 launchVel = new Vector3(Convert.ToSingle(data[6]), Convert.ToSingle(data[7]), Convert.ToSingle(data[8]));
                    Vector3 angVel = new Vector3(Convert.ToSingle(data[9]), Convert.ToSingle(data[10]), Convert.ToSingle(data[11]));
                    string itemName = data[12] as string ?? "道具";
                    string itemKind = data[13] as string ?? "bonked";
                    float impactSpeed = Convert.ToSingle(data[14]);
                    string throwerName = data[15] as string ?? string.Empty;
                    _localCompanion?.PrankController?.ApplyNetworkPredictedHit(
                        sender,
                        throwerName,
                        impactPos,
                        launchVel,
                        angVel,
                        itemName,
                        itemKind,
                        impactSpeed);
                    return;
                }

                // 防止刚收到 SubTypeHide 后，在途延迟的不可靠 UDP 位姿包把已牺牲伴侣瞬间幽灵复活
                if (subType == SubTypePose &&
                    _hiddenActorsUntil.TryGetValue(sender, out float hiddenUntil))
                {
                    if (Time.unscaledTime < hiddenUntil)
                        return;
                    _hiddenActorsUntil.Remove(sender);
                }

                RemoteCompanionProxy proxy = GetOrCreateRemote(sender);
                if (proxy == null) return;

                switch (subType)
                {
                    case SubTypePose when data.Length >= 10:
                        float x = Convert.ToSingle(data[3]);
                        float y = Convert.ToSingle(data[4]);
                        float z = Convert.ToSingle(data[5]);
                        float yaw = Convert.ToSingle(data[6]);
                        string name = data[7] as string ?? Loc.T("伴侣", "Companion");
                        string expression = data[9] as string ?? "neutral";
                        float scale = data.Length >= 11 ? Convert.ToSingle(data[10]) : 0.38f;
                        Color? color = null;
                        if (data.Length >= 14)
                        {
                            color = new Color(
                                Mathf.Clamp01(Convert.ToSingle(data[11])),
                                Mathf.Clamp01(Convert.ToSingle(data[12])),
                                Mathf.Clamp01(Convert.ToSingle(data[13])),
                                1f);
                        }
                        Quaternion? fullRot = null;
                        if (data.Length >= 18)
                        {
                            Quaternion q = new Quaternion(
                                Convert.ToSingle(data[14]),
                                Convert.ToSingle(data[15]),
                                Convert.ToSingle(data[16]),
                                Convert.ToSingle(data[17]));
                            float sq = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
                            if (sq > 0.0001f)
                            {
                                fullRot = Quaternion.Normalize(q);
                            }
                        }
                        bool isStunned = data.Length >= 19 && Convert.ToBoolean(data[18]);
                        proxy.UpdateTarget(new Vector3(x, y, z), yaw, name, expression, scale, color, fullRot, isStunned);
                        if (data.Length >= 21)
                        {
                            bool lightLit = Convert.ToBoolean(data[19]);
                            int rawItemId = Convert.ToInt32(data[20]);
                            ushort lightItemId = (ushort)Mathf.Clamp(rawItemId, 0, ushort.MaxValue);
                            proxy.ApplyRemoteLightState(lightLit, lightItemId, playSfx: false);
                        }
                        break;

                    case SubTypeLightState when data.Length >= 5:
                        bool lsLit = Convert.ToBoolean(data[3]);
                        int lsRawId = Convert.ToInt32(data[4]);
                        ushort lsItemId = (ushort)Mathf.Clamp(lsRawId, 0, ushort.MaxValue);
                        proxy.ApplyRemoteLightState(lsLit, lsItemId, playSfx: true);
                        break;

                    case SubTypeHitStun when data.Length >= 14:
                        Vector3 stunPos = new Vector3(Convert.ToSingle(data[3]), Convert.ToSingle(data[4]), Convert.ToSingle(data[5]));
                        Vector3 stunVel = new Vector3(Convert.ToSingle(data[6]), Convert.ToSingle(data[7]), Convert.ToSingle(data[8]));
                        Vector3 stunAng = new Vector3(Convert.ToSingle(data[9]), Convert.ToSingle(data[10]), Convert.ToSingle(data[11]));
                        float stunDur = Convert.ToSingle(data[12]);
                        string stunAilment = data[13] as string ?? "bonked";
                        proxy.ApplyRemoteHitStun(stunPos, stunVel, stunAng, stunDur, stunAilment);
                        break;

                    case SubTypeBubble when data.Length >= 6:
                        string text = data[3] as string ?? string.Empty;
                        string expr = data[4] as string ?? "neutral";
                        float dur = Convert.ToSingle(data[5]);
                        string spk = data.Length >= 7 ? (data[6] as string) : null;
                        proxy.ShowBubble(text, expr, dur > 0.5f ? (float?)dur : null, spk);
                        break;

                    case SubTypeEmote when data.Length >= 5:
                        string emote = data[3] as string ?? "hop";
                        float eDur = Convert.ToSingle(data[4]);
                        proxy.TriggerEmote(emote, eDur);
                        break;

                    case SubTypeVoiceChunk when data.Length >= 9:
                        if (data[8] is byte[] chunkSlice && _config.EnableVoiceOutput.Value)
                        {
                            int sid = Convert.ToInt32(data[3]);
                            int cIdx = Convert.ToInt32(data[4]);
                            int cTotal = Convert.ToInt32(data[5]);
                            int sRate = Convert.ToInt32(data[6]);
                            int sCount = Convert.ToInt32(data[7]);
                            proxy.ReceiveVoiceChunk(sid, cIdx, cTotal, sRate, sCount, chunkSlice);
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                if (_config.VerboseLogging.Value)
                    _log?.LogDebug($"[PhotonSync] 处理远端事件失败 (sender={sender}): {ex.Message}");
            }
        }

        private RemoteCompanionProxy GetOrCreateRemote(int actorNumber)
        {
            if (_remotes.TryGetValue(actorNumber, out RemoteCompanionProxy existing) && existing != null)
                return existing;

            var go = new GameObject($"PeakCompanion_Remote_{actorNumber}");
            DontDestroyOnLoad(go);
            var proxy = go.AddComponent<RemoteCompanionProxy>();
            proxy.Initialize(actorNumber, this, _config, _log);
            _remotes[actorNumber] = proxy;
            return proxy;
        }

        public bool TryGetRemoteSacrificeMark(int actorNumber, out bool isMergedPhase, out Color color)
        {
            if (_remoteMarks.TryGetValue(actorNumber, out RemoteSacrificeMarkEntry entry) && entry != null)
            {
                isMergedPhase = entry.IsMergedPhase;
                color = entry.Color;
                return true;
            }
            isMergedPhase = false;
            color = new Color(0.42f, 0.80f, 0.96f, 1f);
            return false;
        }

        private void TickAndPruneRemotes()
        {
            if (_remotes.Count == 0) return;
            Camera mainCam = CutsceneCompanionDirector.Instance != null && CutsceneCompanionDirector.Instance.IsCutsceneActive
                ? (CutsceneCompanionDirector.Instance.ActiveCutsceneCamera ?? ScoutCamera.ResolveMainCamera())
                : ScoutCamera.ResolveMainCamera();
            float now = Time.unscaledTime;
            List<int> stale = null;

            bool cutsceneRunning = CutsceneCompanionDirector.Instance != null && CutsceneCompanionDirector.Instance.IsCutsceneActive;
            foreach (var kv in _remotes)
            {
                if (kv.Value == null || (!cutsceneRunning && now - kv.Value.LastPacketTime > 6.0f))
                {
                    if (stale == null) stale = new List<int>();
                    stale.Add(kv.Key);
                }
                else
                {
                    Character owner = FindCharacterByActorNumber(kv.Key);
                    bool ownerDead = owner != null && owner.data != null && owner.data.dead;
                    Vector3 cPos = Vector3.zero;
                    Quaternion cRot = Quaternion.identity;
                    string cExpr = null;
                    bool inCutscene = CutsceneCompanionDirector.Instance != null &&
                                      CutsceneCompanionDirector.Instance.TryComputeRemoteCompanionPose(
                                          kv.Key,
                                          Time.deltaTime,
                                          out cPos,
                                          out cRot,
                                          out cExpr);
                    if (inCutscene)
                    {
                        kv.Value.TickInCutscene(Time.deltaTime, cPos, cRot, cExpr, mainCam);
                    }
                    else
                    {
                        kv.Value.SetGhostMode(ownerDead);
                        kv.Value.Tick(Time.deltaTime, mainCam, owner);
                    }
                }
            }

            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                {
                    int key = stale[i];
                    if (_remotes.TryGetValue(key, out RemoteCompanionProxy p) && p != null)
                    {
                        UnityEngine.Object.Destroy(p.gameObject);
                    }
                    _remotes.Remove(key);
                }
            }
        }

        private void ApplyRemoteSacrificeMark(int actorNumber, bool active, bool isMergedPhase, Color color)
        {
            if (!active)
            {
                if (_remoteMarks.TryGetValue(actorNumber, out RemoteSacrificeMarkEntry existing))
                {
                    existing?.Visual?.Dispose();
                    _remoteMarks.Remove(actorNumber);
                }
                return;
            }

            if (!_remoteMarks.TryGetValue(actorNumber, out RemoteSacrificeMarkEntry entry) || entry == null)
            {
                entry = new RemoteSacrificeMarkEntry
                {
                    Visual = new SacrificeMarkVisual(isLocalPlayer: false)
                };
                _remoteMarks[actorNumber] = entry;
            }

            entry.IsMergedPhase = isMergedPhase;
            entry.Color = color;
            entry.LastSeenTime = Time.unscaledTime;

            Character remoteChar = FindCharacterByActorNumber(actorNumber);
            if (remoteChar != null)
            {
                entry.Visual.SetState(remoteChar, active: true, isMergedPhase: isMergedPhase, companionColor: color);
            }
        }

        private static void ApplyRemoteUnstickItem(int itemViewId)
        {
            if (itemViewId <= 0 || StickyItemComponent.ALL_STUCK_ITEMS == null) return;
            try
            {
                for (int i = StickyItemComponent.ALL_STUCK_ITEMS.Count - 1; i >= 0; i--)
                {
                    StickyItemComponent s = StickyItemComponent.ALL_STUCK_ITEMS[i];
                    if (s == null || s.item == null || s.item.photonView == null) continue;
                    if (s.item.photonView.ViewID == itemViewId)
                    {
                        BodyAttachmentHelper.InvokeUnstick(s);
                        break;
                    }
                }
            }
            catch { }
        }

        internal static Character FindCharacterByActorNumber(int actorNumber)
        {
            try
            {
                List<Character> all = PlayerHandler.GetAllPlayerCharacters();
                if (all == null) return null;
                for (int i = 0; i < all.Count; i++)
                {
                    Character c = all[i];
                    if (c != null && c.photonView != null && c.photonView.OwnerActorNr == actorNumber)
                        return c;
                }
            }
            catch { }
            return null;
        }

        private void TickPendingBagGiveTimeouts()
        {
            float now = Time.unscaledTime;
            if (_pendingBagGiveOps.Count > 0)
            {
                List<PendingBagGiveOp> timedOut = null;
                foreach (var kv in _pendingBagGiveOps)
                {
                    if (now >= kv.Value.Deadline)
                    {
                        if (timedOut == null) timedOut = new List<PendingBagGiveOp>();
                        timedOut.Add(kv.Value);
                    }
                }
                if (timedOut != null)
                {
                    for (int i = 0; i < timedOut.Count; i++)
                    {
                        _pendingBagGiveOps.Remove(timedOut[i].ReqId);
                        try { timedOut[i].OnComplete?.Invoke(false, false); } catch { }
                    }
                }
            }

            if (_pendingFakeConsumeOps.Count > 0)
            {
                List<PendingFakeConsumeOp> timedOutFake = null;
                foreach (var kv in _pendingFakeConsumeOps)
                {
                    if (now >= kv.Value.Deadline)
                    {
                        if (timedOutFake == null) timedOutFake = new List<PendingFakeConsumeOp>();
                        timedOutFake.Add(kv.Value);
                    }
                }
                if (timedOutFake != null)
                {
                    for (int i = 0; i < timedOutFake.Count; i++)
                    {
                        _pendingFakeConsumeOps.Remove(timedOutFake[i].ReqId);
                        try { timedOutFake[i].OnComplete?.Invoke(false, -1); } catch { }
                    }
                }
            }
        }

        private void FailAllPendingBagGiveOps()
        {
            if (_pendingBagGiveOps.Count > 0)
            {
                var list = new List<PendingBagGiveOp>(_pendingBagGiveOps.Values);
                _pendingBagGiveOps.Clear();
                for (int i = 0; i < list.Count; i++)
                {
                    try { list[i].OnComplete?.Invoke(false, false); } catch { }
                }
            }

            if (_pendingFakeConsumeOps.Count > 0)
            {
                var list = new List<PendingFakeConsumeOp>(_pendingFakeConsumeOps.Values);
                _pendingFakeConsumeOps.Clear();
                for (int i = 0; i < list.Count; i++)
                {
                    try { list[i].OnComplete?.Invoke(false, -1); } catch { }
                }
            }
        }

        private void ResetRoomScopedState()
        {
            ClearAllRemotes();
            ClearRemoteMarks();
            _moddedActorCaps.Clear();
            _hiddenActorsUntil.Clear();
            _masterRelay?.ClearAll();
            FailAllPendingBagGiveOps();
        }

        private void HandleSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            _hiddenActorsUntil.Clear();
            _masterRelay?.ClearAll();
            TerrainScanner.ClearWaypointCache();
            foreach (var kv in _remotes)
            {
                kv.Value?.ResetForSceneChange();
            }
            foreach (var kv in _remoteMarks)
            {
                kv.Value?.Visual?.SetState(null, false, false, kv.Value.Color);
            }
            if (IsInOnlineRoom)
            {
                _nextCapHeartbeatTime = 0f;
            }
        }

        public void OnPlayerEnteredRoom(Photon.Realtime.Player newPlayer)
        {
            _nextCapHeartbeatTime = 0f;
        }

        public void OnPlayerLeftRoom(Photon.Realtime.Player otherPlayer)
        {
            if (otherPlayer == null) return;
            int actorNr = otherPlayer.ActorNumber;
            _moddedActorCaps.Remove(actorNr);
            _hiddenActorsUntil.Remove(actorNr);
            _masterRelay?.ReleasePrankGrabsByActor(actorNr);

            if (_remotes.TryGetValue(actorNr, out RemoteCompanionProxy p))
            {
                if (p != null) UnityEngine.Object.Destroy(p.gameObject);
                _remotes.Remove(actorNr);
            }
            if (_remoteMarks.TryGetValue(actorNr, out RemoteSacrificeMarkEntry m))
            {
                m?.Visual?.Dispose();
                _remoteMarks.Remove(actorNr);
            }
        }

        public void OnMasterClientSwitched(Photon.Realtime.Player newMasterClient)
        {
            _nextCapHeartbeatTime = 0f;
            _masterRelay?.ClearAll();
            FailAllPendingBagGiveOps();
        }

        public void OnRoomPropertiesUpdate(ExitGames.Client.Photon.Hashtable propertiesThatChanged) { }
        public void OnPlayerPropertiesUpdate(Photon.Realtime.Player targetPlayer, ExitGames.Client.Photon.Hashtable changedProps) { }

        private void TickRemoteMarks(float dt)
        {
            if (_remoteMarks.Count == 0) return;
            Camera mainCam = ScoutCamera.ResolveMainCamera();
            float now = Time.unscaledTime;
            List<int> stale = null;

            foreach (var kv in _remoteMarks)
            {
                RemoteSacrificeMarkEntry entry = kv.Value;
                if (entry == null || entry.Visual == null || now - entry.LastSeenTime > 15.0f)
                {
                    if (stale == null) stale = new List<int>();
                    stale.Add(kv.Key);
                    continue;
                }

                Character ch = FindCharacterByActorNumber(kv.Key);
                if (ch == null || ch.inAirport)
                {
                    entry.Visual.SetState(null, false, false, entry.Color);
                    continue;
                }

                if (!entry.Visual.IsActive)
                {
                    entry.Visual.SetState(ch, active: true, isMergedPhase: entry.IsMergedPhase, companionColor: entry.Color);
                }
                entry.Visual.Tick(ch, mainCam, dt);
            }

            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                {
                    if (_remoteMarks.TryGetValue(stale[i], out RemoteSacrificeMarkEntry e))
                        e?.Visual?.Dispose();
                    _remoteMarks.Remove(stale[i]);
                }
            }
        }

        private void ClearRemoteMarks()
        {
            foreach (var kv in _remoteMarks)
            {
                kv.Value?.Visual?.Dispose();
            }
            _remoteMarks.Clear();
        }

        private void ClearAllRemotes()
        {
            foreach (var kv in _remotes)
            {
                if (kv.Value != null) UnityEngine.Object.Destroy(kv.Value.gameObject);
            }
            _remotes.Clear();
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= HandleSceneLoaded;
            if (Instance == this) Instance = null;
            if (_localCompanion != null)
            {
                _localCompanion.OnSpoken -= BroadcastBubble;
                _localCompanion.OnEmoteTriggered -= BroadcastEmote;
                _localCompanion.OnStunnedPhysicsTriggered -= BroadcastHitStun;
                if (_localCompanion.RescueDirector != null)
                {
                    _localCompanion.RescueDirector.OnCompanionVanishedInWorld -= BroadcastHide;
                    _localCompanion.RescueDirector.OnCompanionRevealedInWorld -= BroadcastReveal;
                    _localCompanion.RescueDirector.OnSacrificeMarkChanged -= BroadcastSacrificeMark;
                }
            }
            if (_registered)
            {
                try { PhotonNetwork.RemoveCallbackTarget(this); } catch { }
                _registered = false;
            }
            ResetRoomScopedState();
        }
    }

    internal sealed class RemoteCompanionProxy : MonoBehaviour
    {
        private sealed class RemoteHitTriggerForwarder : MonoBehaviour
        {
            public RemoteCompanionProxy Owner;

            private void OnTriggerEnter(Collider other)
            {
                Owner?.HandleLocalThrowTriggerEnter(other);
            }
        }

        private PhotonSync _sync;
        private CompanionConfig _config;
        private int _ownerActorNumber;
        private ICompanionVisual _visual;
        private readonly GhostEffectOverlay _ghostOverlay = new GhostEffectOverlay();
        private FlatCompanionDepthRenderPass _bubbleDepthPass;
        private bool _ghostMode;
        private bool _peakShadingAligned;
        private Color _bodyColor = new Color(0.55f, 0.84f, 0.98f, 1f);
        private float _currentScale = 0.36f;
        private WorldBubbleUI _bubble;
        private CompanionVoiceOutput _voice;
        private CompanionSfxSynth _sfx;
        private Transform _anchor;
        private GameObject _hitTriggerGo;
        private SphereCollider _hitTriggerCol;
        private ParticleSystem _hitVfx;
        private Material _hitVfxMat;
        private ManualLogSource _log;

        private Vector3 _targetPos;
        private float _targetYaw;
        private Quaternion _targetRot = Quaternion.identity;
        private bool _hasFullRot;
        private bool _remoteIsStunned;
        private bool _hasPose;
        private float _bobTime;
        private string _activeEmote;
        private float _emoteUntil;

        // 远端受击瞬时本地物理/弹道推演 + 属主权威平顺纠偏
        private bool _simStunActive;
        private bool _simIsOptimistic;
        private float _simStunEndsAt;
        private float _nextLocalPredictAt = -999f;
        private Vector3 _simVel;
        private Vector3 _simAngVel;
        private readonly Dictionary<int, Vector3> _prevActiveItemPos = new Dictionary<int, Vector3>();

        // 远端伴侣随身照明（火把 / 提灯 / 仙子提灯 / 蜡烛）同步光源、驱雾区与团队光环
        private CompanionLightRig _lightRig;
        private bool _remoteLightLit;
        private ushort _remoteLightItemId;
        private Item _remoteLightPrefab;
        private float _remoteLightAuraAccumDt;

        // 远端分片 ADPCM 语音重组缓冲
        private int _voiceRxSessionId = -1;
        private int _voiceRxTotalChunks;
        private int _voiceRxReceivedCount;
        private int _voiceRxSampleRate;
        private int _voiceRxSampleCount;
        private byte[][] _voiceRxChunks;
        private float _voiceRxStartedAt;

        public float LastPacketTime { get; private set; }

        public void Initialize(int actorNumber, PhotonSync sync, CompanionConfig config, ManualLogSource log)
        {
            _ownerActorNumber = actorNumber;
            _sync = sync;
            _config = config;
            _log = log;
            LastPacketTime = Time.unscaledTime;

            bool voiceEnabled = _config == null || _config.EnableVoiceOutput.Value;
            float voiceVolume = _config != null ? _config.VoiceOutputVolume.Value : 0.85f;

            var anchorGo = new GameObject("RemoteAnchor");
            anchorGo.transform.SetParent(transform, false);
            _anchor = anchorGo.transform;

            if (GlbVisualLoader.HasEmbeddedDefaultFish())
            {
                var fish = GlbVisualLoader.CreateBuiltInFish(_log);
                if (fish.Build(_anchor, 0.36f))
                {
                    _visual = fish;
                }
                else
                {
                    fish.Dispose();
                }
            }
            if (_visual == null)
            {
                var fallback = new PlaceholderVisual(_log);
                fallback.Build(_anchor, 0.36f);
                _visual = fallback;
            }

            // 与本地伴侣完全一致的 URP 后处理后原生硬件深度遮挡气泡渲染通道（气泡未显示时零 GPU 注入开销）
            _bubbleDepthPass = new FlatCompanionDepthRenderPass(_log, $"Remote{actorNumber}");

            _sfx = anchorGo.AddComponent<CompanionSfxSynth>();
            _sfx.Initialize(null, voiceEnabled, voiceVolume, _log);

            var bubbleGo = new GameObject("RemoteBubble");
            bubbleGo.transform.SetParent(_anchor, false);
            _bubble = bubbleGo.AddComponent<WorldBubbleUI>();
            _bubble.Initialize(Loc.F("队友伴侣#{0}", "Ally Companion #{0}", actorNumber), ComputeBubbleHeightOffset(), _log, _sfx);

            _voice = anchorGo.AddComponent<CompanionVoiceOutput>();
            _voice.Initialize(voiceEnabled, voiceVolume, _log);
            _bubble.BindVoiceBlipSuppressor(() => _voice != null && _voice.ShouldSuppressBubbleBlips);

            _lightRig = new CompanionLightRig(_anchor, $"Remote{actorNumber}", _log);

            BuildHitTriggerAndVfx();
        }

        private float ComputeBubbleHeightOffset()
        {
            return Mathf.Max(0.38f, _currentScale * 1.25f);
        }

        private void BuildHitTriggerAndVfx()
        {
            _hitTriggerGo = new GameObject("RemoteCompanionHitTrigger");
            _hitTriggerGo.transform.SetParent(transform, false);
            _hitTriggerGo.transform.localPosition = Vector3.zero;
            // Ignore Raycast 层（Layer 2）：杜绝队友伴侣触发器拦截本机玩家 Interaction.DoInteractableRaycasts
            int ignoreRaycastLayer = LayerMask.NameToLayer("Ignore Raycast");
            _hitTriggerGo.layer = ignoreRaycastLayer >= 0 ? ignoreRaycastLayer : 2;

            _hitTriggerCol = _hitTriggerGo.AddComponent<SphereCollider>();
            _hitTriggerCol.isTrigger = true;
            _hitTriggerCol.radius = Mathf.Clamp(_currentScale * 1.05f, 0.34f, 0.56f);

            var rb = _hitTriggerGo.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;
            rb.detectCollisions = true;

            var fwd = _hitTriggerGo.AddComponent<RemoteHitTriggerForwarder>();
            fwd.Owner = this;

            var vfxGo = new GameObject("RemoteHitBurstVfx");
            vfxGo.transform.SetParent(transform, false);
            vfxGo.transform.localPosition = Vector3.zero;
            _hitVfx = vfxGo.AddComponent<ParticleSystem>();
            var main = _hitVfx.main;
            main.playOnAwake = false;
            main.loop = false;
            main.duration = 0.55f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.28f, 0.55f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(2.2f, 5.6f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.05f, 0.11f);
            main.gravityModifier = 0.65f;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = 48;

            var emission = _hitVfx.emission;
            emission.enabled = false;

            var shape = _hitVfx.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.14f;

            var psr = vfxGo.GetComponent<ParticleSystemRenderer>();
            if (psr != null)
            {
                Shader pShader =
                    Shader.Find("Universal Render Pipeline/Particles/Unlit") ??
                    Shader.Find("Sprites/Default") ??
                    Shader.Find("UI/Default");
                if (pShader != null)
                {
                    _hitVfxMat = new Material(pShader);
                    if (_hitVfxMat.HasProperty("_BaseColor")) _hitVfxMat.SetColor("_BaseColor", Color.white);
                    if (_hitVfxMat.HasProperty("_Color")) _hitVfxMat.SetColor("_Color", Color.white);
                    psr.sharedMaterial = _hitVfxMat;
                }
            }
        }

        private void EmitHitBurst(Color color, int count)
        {
            if (_hitVfx == null) return;
            try
            {
                var main = _hitVfx.main;
                main.startColor = color;
                if (_hitVfxMat != null && _hitVfxMat.HasProperty("_BaseColor"))
                    _hitVfxMat.SetColor("_BaseColor", color);
                if (_hitVfxMat != null && _hitVfxMat.HasProperty("_Color"))
                    _hitVfxMat.SetColor("_Color", color);
                _hitVfx.transform.position = transform.position;
                _hitVfx.Emit(count);
            }
            catch { }
        }

        private void FixedUpdate()
        {
            List<Item> activeItems = Item.ALL_ACTIVE_ITEMS;
            if (activeItems == null || activeItems.Count == 0)
            {
                if (_prevActiveItemPos.Count > 0) _prevActiveItemPos.Clear();
                return;
            }

            bool canReact =
                _hasPose &&
                _config != null &&
                _config.EnableCompanionHitReaction.Value &&
                (CutsceneCompanionDirector.Instance == null || !CutsceneCompanionDirector.Instance.IsCutsceneActive) &&
                Time.unscaledTime >= _nextLocalPredictAt;

            Vector3 compPos = transform.position;
            float triggerRadius = _hitTriggerCol != null ? Mathf.Max(_hitTriggerCol.radius, 0.40f) : 0.42f;

            for (int i = activeItems.Count - 1; i >= 0; i--)
            {
                Item it = activeItems[i];
                if (it == null || it.gameObject == null || !it.gameObject.activeInHierarchy) continue;

                int id = it.GetInstanceID();
                Vector3 curPos = it.transform.position;
                bool hasPrev = _prevActiveItemPos.TryGetValue(id, out Vector3 prevPos);
                _prevActiveItemPos[id] = curPos;

                if (!canReact || it.itemState != ItemState.Ground) continue;
                Rigidbody rig = it.rig;
                if (rig == null || rig.isKinematic) continue;
                Vector3 vel = rig.linearVelocity;
                float speed = vel.magnitude;
                if (speed < 6.5f || speed > 42.0f) continue;

                if (!hasPrev || (curPos - prevPos).sqrMagnitude > 16.0f)
                {
                    prevPos = curPos - vel * Mathf.Clamp(Time.fixedDeltaTime, 0.01f, 0.05f);
                }

                float hitRadius = triggerRadius + CompanionPrankController.MeasureProjectileHitRadius(it);
                if (CompanionPrankController.DistancePointToSegment(compPos, prevPos, curPos) <= hitRadius)
                {
                    if (TryTriggerLocalThrowHitItem(it, prevPos))
                    {
                        canReact = false;
                    }
                }
            }

            if (_prevActiveItemPos.Count > 48)
            {
                _prevActiveItemPos.Clear();
            }
        }

        private void HandleLocalThrowTriggerEnter(Collider other)
        {
            if (other == null) return;
            Item hitItem = null;
            try
            {
                if (!Item.TryGetItemFromCollider(other, out hitItem) || hitItem == null)
                {
                    hitItem = other.GetComponentInParent<Item>();
                }
            }
            catch
            {
                hitItem = other.GetComponentInParent<Item>();
            }
            if (hitItem == null) return;
            Vector3? prevPos = _prevActiveItemPos.TryGetValue(hitItem.GetInstanceID(), out Vector3 p) ? (Vector3?)p : null;
            TryTriggerLocalThrowHitItem(hitItem, prevPos);
        }

        private bool TryTriggerLocalThrowHitItem(Item hitItem, Vector3? prevPosOverride)
        {
            if (!_hasPose || hitItem == null || _config == null || !_config.EnableCompanionHitReaction.Value) return false;
            if (CutsceneCompanionDirector.Instance != null && CutsceneCompanionDirector.Instance.IsCutsceneActive) return false;
            if (Time.unscaledTime < _nextLocalPredictAt) return false;

            if (!CompanionPrankController.TryEvaluateLocalPlayerThrowHitItem(
                hitItem,
                transform.position,
                prevPosOverride,
                out Vector3 launchVel,
                out Vector3 angVel,
                out string itemName,
                out string itemKind,
                out float speed,
                out string throwerName,
                out Color burstColor))
            {
                return false;
            }

            _nextLocalPredictAt = Time.unscaledTime + 1.5f;

            // 投掷者 0ms 本地瞬时反馈：立即播放火花/音效并沿投掷方向启动乐观物理击飞翻滚，随后由属主权威位姿平顺接管！
            _simStunActive = true;
            _simIsOptimistic = true;
            _simVel = launchVel;
            _simAngVel = angVel;
            _simStunEndsAt = Time.unscaledTime + 1.15f;
            _visual?.SetExpression("surprised");
            EmitHitBurst(burstColor, itemKind == "snowball" ? 26 : 18);
            _sfx?.PlayBubblePop();

            _sync?.SendRemoteHitRequest(
                _ownerActorNumber,
                transform.position,
                launchVel,
                angVel,
                itemName,
                itemKind,
                speed,
                throwerName);
            return true;
        }

        public void ApplyRemoteHitStun(Vector3 pos, Vector3 launchVel, Vector3 angVel, float durationSec, string ailmentKind)
        {
            LastPacketTime = Time.unscaledTime;
            bool wasOptimistic = _simStunActive && _simIsOptimistic;

            _targetPos = pos;
            _remoteIsStunned = true;
            _simStunActive = true;
            _simIsOptimistic = false;
            _simVel = launchVel;
            _simAngVel = angVel;
            _simStunEndsAt = Time.unscaledTime + Mathf.Clamp(durationSec, 1.5f, 14.0f);

            if (!_hasPose)
            {
                transform.position = pos;
                _hasPose = true;
            }
            else if (Vector3.Distance(transform.position, pos) > 2.2f)
            {
                transform.position = pos;
            }

            // 如果本机是投掷者刚刚已经播放过 0ms 乐观命中火花，不再重复爆一次粒子，直接平顺接管权威轨迹
            if (!wasOptimistic)
            {
                _visual?.SetExpression("surprised");
                EmitHitBurst(CompanionPrankController.ResolveHitBurstColor(ailmentKind), ailmentKind == "frosted" ? 26 : 18);
                _sfx?.PlayBubblePop();
            }
        }

        public void UpdateTarget(
            Vector3 pos,
            float yaw,
            string name,
            string expression,
            float scale,
            Color? bodyColor = null,
            Quaternion? fullRotation = null,
            bool isStunned = false)
        {
            LastPacketTime = Time.unscaledTime;
            _targetPos = pos;
            _targetYaw = yaw;
            _remoteIsStunned = isStunned;
            if (fullRotation.HasValue)
            {
                _targetRot = fullRotation.Value;
                _hasFullRot = true;
            }
            else
            {
                _targetRot = Quaternion.Euler(0f, yaw, 0f);
                _hasFullRot = false;
            }

            if (isStunned && _simIsOptimistic)
            {
                // 属主已确认进入眩晕态，乐观预判无缝转正
                _simIsOptimistic = false;
                _simStunEndsAt = Mathf.Max(_simStunEndsAt, Time.unscaledTime + 1.2f);
            }
            else if (!isStunned && _simStunActive && !_simIsOptimistic)
            {
                _simStunActive = false;
            }

            if (!_hasPose)
            {
                transform.position = pos;
                transform.rotation = _targetRot;
                _hasPose = true;
            }
            if (!string.IsNullOrWhiteSpace(name)) _bubble?.SetSpeakerName(name);
            if (bodyColor.HasValue)
            {
                _bodyColor = bodyColor.Value;
                if (_visual is GlbVisualLoader gv) gv.SetBaseColor(bodyColor.Value);
                else if (_visual is PlaceholderVisual pv) pv.SetBaseColor(bodyColor.Value);
            }
            _visual?.SetExpression(expression);
            float clampedScale = Mathf.Clamp(scale, 0.15f, 1.5f);
            if (Mathf.Abs(clampedScale - _currentScale) > 0.005f)
            {
                _currentScale = clampedScale;
                _bubble?.SetHeightOffset(ComputeBubbleHeightOffset());
                if (_hitTriggerCol != null)
                {
                    _hitTriggerCol.radius = Mathf.Clamp(_currentScale * 1.05f, 0.34f, 0.56f);
                }
            }
            if (_visual != null && _visual.Root != null)
                _visual.Root.localScale = Vector3.one * clampedScale;
        }

        public void ShowBubble(string text, string expression, float? durationSec, string speakerName)
        {
            LastPacketTime = Time.unscaledTime;
            if (!string.IsNullOrWhiteSpace(speakerName)) _bubble?.SetSpeakerName(speakerName);
            _visual?.SetExpression(expression);
            _bubble?.ShowMessage(text, durationSec, expression);
        }

        public void TriggerEmote(string emote, float durationSec)
        {
            LastPacketTime = Time.unscaledTime;
            _activeEmote = emote;
            _emoteUntil = Time.unscaledTime + Mathf.Clamp(durationSec, 0.4f, 6.0f);
        }

        public void ReceiveVoiceChunk(int sessionId, int chunkIndex, int totalChunks, int sampleRate, int sampleCount, byte[] chunkData)
        {
            LastPacketTime = Time.unscaledTime;
            if (chunkData == null || chunkData.Length == 0 || totalChunks <= 0 || totalChunks > 32 || chunkIndex < 0 || chunkIndex >= totalChunks)
                return;

            // 新语音会话或超时重置接收缓冲
            if (sessionId != _voiceRxSessionId || _voiceRxChunks == null || _voiceRxTotalChunks != totalChunks ||
                Time.unscaledTime - _voiceRxStartedAt > 8.0f)
            {
                _voiceRxSessionId = sessionId;
                _voiceRxTotalChunks = totalChunks;
                _voiceRxReceivedCount = 0;
                _voiceRxSampleRate = Mathf.Clamp(sampleRate, 8000, 48000);
                _voiceRxSampleCount = Mathf.Max(1, sampleCount);
                _voiceRxChunks = new byte[totalChunks][];
                _voiceRxStartedAt = Time.unscaledTime;
                _voice?.NotifyVoiceIncoming(2.5f);
            }

            if (_voiceRxChunks[chunkIndex] == null)
            {
                _voiceRxChunks[chunkIndex] = chunkData;
                _voiceRxReceivedCount++;
            }

            if (_voiceRxReceivedCount >= _voiceRxTotalChunks)
            {
                int totalLen = 0;
                for (int i = 0; i < _voiceRxTotalChunks; i++)
                {
                    if (_voiceRxChunks[i] == null) return;
                    totalLen += _voiceRxChunks[i].Length;
                }

                byte[] combined = new byte[totalLen];
                int pos = 0;
                for (int i = 0; i < _voiceRxTotalChunks; i++)
                {
                    Buffer.BlockCopy(_voiceRxChunks[i], 0, combined, pos, _voiceRxChunks[i].Length);
                    pos += _voiceRxChunks[i].Length;
                }

                int sr = _voiceRxSampleRate;
                int sc = _voiceRxSampleCount;
                _voiceRxChunks = null;
                _voiceRxSessionId = -1;

                float[] decoded = AdpcmCodec.DecodeImaAdpcm(combined, sc);
                if (decoded != null && decoded.Length > 0)
                {
                    _voice?.TryPlayPcmSamples(decoded, 1, sr, null, out _);
                }
            }
        }

        public void ApplyRemoteLightState(bool lit, ushort itemId, bool playSfx = false)
        {
            bool prevLit = _remoteLightLit;
            Item prevPrefab = _remoteLightPrefab;

            Item resolved = null;
            if (lit && itemId > 0)
            {
                if (_remoteLightItemId == itemId && _remoteLightPrefab != null)
                {
                    resolved = _remoteLightPrefab;
                }
                else
                {
                    try { ItemDatabase.TryGetItem(itemId, out resolved); } catch { resolved = null; }
                }
            }

            _remoteLightLit = lit;
            _remoteLightItemId = lit ? itemId : (ushort)0;
            _remoteLightPrefab = lit ? resolved : null;
            _lightRig?.SetState(_remoteLightLit && !_ghostMode, _remoteLightPrefab);

            if (playSfx && prevLit != lit)
            {
                CompanionLightRig.PlayToggleSfx(resolved ?? prevPrefab, lit, transform.position);
            }
        }

        private void TickRemoteLightTeamAura(float dt)
        {
            if (!_remoteLightLit || _ghostMode || _remoteLightPrefab == null)
            {
                _remoteLightAuraAccumDt = 0f;
                return;
            }

            _remoteLightAuraAccumDt += dt;
            if (_remoteLightAuraAccumDt < 0.25f) return;
            float stepDt = _remoteLightAuraAccumDt;
            _remoteLightAuraAccumDt = 0f;

            Character local = StateSampler.TryGetLocalCharacter();
            if (local == null || local.inAirport || local.data == null || local.data.dead || local.refs == null || local.refs.afflictions == null)
                return;

            var effects = CompanionInventory.CollectEffectsForPrefab(_remoteLightPrefab, out float maxRadius, out _);
            if (effects.Count == 0) return;

            float dist = Vector3.Distance(transform.position, local.Center);
            if (dist > maxRadius) return;

            CharacterAfflictions aff = local.refs.afflictions;
            for (int i = 0; i < effects.Count; i++)
            {
                LanternStatusEffect eff = effects[i];
                if (dist > eff.Radius || eff.ReducePerSec <= 0f) continue;
                try
                {
                    float cur = Mathf.Max(0f, aff.GetCurrentStatus(eff.StatusType));
                    if (cur > 0.001f)
                    {
                        float delta = Mathf.Min(cur, eff.ReducePerSec * stepDt);
                        aff.SubtractStatus(eff.StatusType, delta, false, true);
                    }
                }
                catch { }
            }
        }

        public void SetGhostMode(bool enabled)
        {
            _ghostMode = enabled;
            _ghostOverlay.SetActive(_visual != null ? _visual.Root : null, enabled, _bodyColor);
            _lightRig?.SetState(_remoteLightLit && !_ghostMode, _remoteLightPrefab);
        }

        public void ResetForSceneChange()
        {
            _hasPose = false;
            _hasFullRot = false;
            _remoteIsStunned = false;
            _simStunActive = false;
            _simIsOptimistic = false;
            _simStunEndsAt = 0f;
            _activeEmote = null;
            _emoteUntil = 0f;
            _voiceRxChunks = null;
            _voiceRxSessionId = -1;
            _voiceRxReceivedCount = 0;
            _peakShadingAligned = false;
            _remoteLightLit = false;
            _remoteLightItemId = 0;
            _remoteLightPrefab = null;
            _remoteLightAuraAccumDt = 0f;
            _lightRig?.SetState(false, null);
            _bubble?.HideImmediately();
            _bubbleDepthPass?.ClearBubblePending();
        }

        public void TickInCutscene(float dt, Vector3 pos, Quaternion rot, string expression, Camera cutsceneCam)
        {
            float safeDt = Mathf.Clamp(dt, 0.0001f, 0.1f);
            _bobTime += safeDt;
            _simStunActive = false;
            SetGhostMode(false);
            Vector3 prev = transform.position;
            transform.position = pos;
            transform.rotation = rot;
            _anchor.localPosition = Vector3.zero;
            _anchor.localRotation = Quaternion.identity;
            if (_visual != null && _visual.Root != null)
            {
                CutsceneCompanionDirector.EnsureVisibleToCutsceneCamera(_visual.Root, cutsceneCam, _log);
            }
            if (!string.IsNullOrEmpty(expression)) _visual?.SetExpression(expression);
            _visual?.Tick(safeDt, (pos - prev) / safeDt, cutsceneCam);
            TickRemoteBubble(cutsceneCam, isCutscene: true, safeDt);
        }

        public void Tick(float dt, Camera mainCam, Character ownerCharacter = null)
        {
            if (!_hasPose) return;
            float safeDt = Mathf.Clamp(dt, 0.0001f, 0.1f);
            _bobTime += safeDt;

            Vector3 prev = transform.position;

            if (_simStunActive && Time.unscaledTime >= _simStunEndsAt)
            {
                _simStunActive = false;
                _simIsOptimistic = false;
            }

            bool stunPoseActive = _simStunActive || _remoteIsStunned;
            if (_simStunActive)
            {
                // 轻量本地弹道+地形反弹推演，并向属主 20Hz 权威位姿柔和纠偏（零瞬移/低延迟）
                int terrainMask = CompanionController.ResolveTerrainMask();
                _simVel += Physics.gravity * safeDt;
                _simVel *= Mathf.Exp(-0.22f * safeDt);
                Vector3 nextPos = transform.position + _simVel * safeDt;
                Vector3 step = nextPos - transform.position;
                float stepDist = step.magnitude;
                if (stepDist > 0.001f && Physics.SphereCast(transform.position, 0.18f, step / stepDist, out RaycastHit hit, stepDist + 0.04f, terrainMask, QueryTriggerInteraction.Ignore))
                {
                    nextPos = hit.point + hit.normal * 0.20f;
                    Vector3 reflected = Vector3.Reflect(_simVel, hit.normal);
                    _simVel = reflected * 0.45f;
                    _simAngVel *= 0.72f;
                }

                if (!_simIsOptimistic)
                {
                    // 属主权威确认中：高权重追踪属主 20Hz 位置与 3D 翻滚四元数
                    float posGain = 1f - Mathf.Exp(-14f * safeDt);
                    transform.position = Vector3.Lerp(nextPos, _targetPos, posGain);
                    if (_hasFullRot)
                    {
                        transform.rotation = Quaternion.Slerp(transform.rotation, _targetRot, 1f - Mathf.Exp(-16f * safeDt));
                    }
                    else
                    {
                        float angDeg = _simAngVel.magnitude * Mathf.Rad2Deg * safeDt;
                        if (angDeg > 0.1f) transform.rotation = Quaternion.AngleAxis(angDeg, _simAngVel.normalized) * transform.rotation;
                    }
                }
                else
                {
                    // 投掷端 0ms 乐观预判窗口（最长 1.15s，一旦属主回包确认即刻转正；若被属主拒收则自动平顺归位）
                    transform.position = nextPos;
                    float angDeg = _simAngVel.magnitude * Mathf.Rad2Deg * safeDt;
                    if (angDeg > 0.1f)
                    {
                        transform.rotation = Quaternion.AngleAxis(angDeg, _simAngVel.normalized) * transform.rotation;
                    }
                }
            }
            else
            {
                float posRate = _remoteIsStunned ? 20f : 12f;
                float rotRate = _remoteIsStunned ? 18f : 10f;
                transform.position = Vector3.Lerp(transform.position, _targetPos, 1f - Mathf.Exp(-posRate * safeDt));
                Quaternion desiredRot = _hasFullRot ? _targetRot : Quaternion.Euler(0f, _targetYaw, 0f);
                transform.rotation = Quaternion.Slerp(transform.rotation, desiredRot, 1f - Mathf.Exp(-rotRate * safeDt));
            }

            if (stunPoseActive)
            {
                _anchor.localPosition = Vector3.zero;
                _anchor.localRotation = Quaternion.identity;
            }
            else
            {
                float extraY = 0f;
                float extraYaw = 0f;
                if (!string.IsNullOrEmpty(_activeEmote) && Time.unscaledTime < _emoteUntil)
                {
                    if (_activeEmote == "spin" || _activeEmote == "cheer") extraYaw = (_bobTime * 360f) % 360f;
                    if (_activeEmote == "hop" || _activeEmote == "cheer") extraY = Mathf.Abs(Mathf.Sin(_bobTime * 10f)) * 0.22f;
                }

                _anchor.localPosition = new Vector3(0f, Mathf.Sin(_bobTime * 2.1f) * 0.05f + extraY, 0f);
                _anchor.localRotation = Quaternion.Euler(0f, extraYaw, 0f);
            }

            if (!_peakShadingAligned && !_ghostMode && _visual != null && _visual.Root != null)
            {
                Character refPlayer = ownerCharacter != null ? ownerCharacter : StateSampler.TryGetLocalCharacter();
                if (refPlayer != null)
                {
                    _peakShadingAligned = ShaderHelper.TryAlignVisualWithPeakPlayer(_visual.Root, refPlayer, allowCastShadows: true, _log);
                }
            }

            _visual?.Tick(safeDt, (transform.position - prev) / safeDt, mainCam);
            if (_ghostMode) _ghostOverlay.Tick(safeDt, _bodyColor);
            _lightRig?.Tick(safeDt, mainCam, suppressVisualGlow: false);
            TickRemoteLightTeamAura(safeDt);
            TickRemoteBubble(mainCam, isCutscene: false, safeDt);
        }

        private void TickRemoteBubble(Camera activeCam, bool isCutscene, float dt)
        {
            if (_bubble == null)
            {
                _bubbleDepthPass?.ClearBubblePending();
                return;
            }

            int terrainMask = CompanionController.ResolveTerrainMask();
            Vector3 worldCenter = _anchor != null ? _anchor.position : transform.position;
            bool wantWorldDepthBubble = _config == null || _config.BubbleWorldDepthMode.Value;
            Color sampledEnvTint = _bubbleDepthPass != null
                ? _bubbleDepthPass.LightingSampler.SampleLightingTint(worldCenter, terrainMask, isCutscene, dt)
                : Color.white;
            Vector3 bubbleAnchor = worldCenter + Vector3.up * ComputeBubbleHeightOffset();

            _bubble.Tick(
                activeCam,
                pinnedNormalizedScreenPos: null,
                depthPass: _bubbleDepthPass,
                useWorldDepthMode: wantWorldDepthBubble,
                worldBubbleAnchorOverride: bubbleAnchor,
                hudEnvTint: sampledEnvTint,
                isCutscene: isCutscene,
                shadowOccludeMask: terrainMask,
                dt: dt);
        }

        private void OnDestroy()
        {
            _lightRig?.Dispose();
            _lightRig = null;
            _bubbleDepthPass?.Dispose();
            _bubbleDepthPass = null;
            _ghostOverlay.Dispose();
            _visual?.Dispose();
            if (_hitVfxMat != null)
            {
                UnityEngine.Object.Destroy(_hitVfxMat);
                _hitVfxMat = null;
            }
        }
    }
}
