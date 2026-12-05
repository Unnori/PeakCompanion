using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx.Logging;
using PeakCompanion.Config;
using PeakCompanion.Core;
using PeakCompanion.UI;
using UnityEngine;

namespace PeakCompanion.Audio
{
    public enum PttLocalCueKind
    {
        Start,
        EndDispatched,
        EndQuickTap,
        EndEmpty,
        Cancel,
        BridgeOffline,
        NoMicrophone
    }

    public readonly struct PttLocalCue
    {
        public readonly PttLocalCueKind Kind;
        public readonly string SessionId;
        public readonly string KeyLabel;
        public readonly int SegmentCount;
        public readonly float HoldSec;
        public readonly bool WorldSupportsSession;

        public PttLocalCue(
            PttLocalCueKind kind,
            string sessionId,
            string keyLabel,
            int segmentCount = 0,
            float holdSec = 0f,
            bool worldSupportsSession = false)
        {
            Kind = kind;
            SessionId = sessionId ?? string.Empty;
            KeyLabel = keyLabel ?? string.Empty;
            SegmentCount = segmentCount;
            HoldSec = holdSec;
            WorldSupportsSession = worldSupportsSession;
        }
    }

    /// <summary>
    /// 《PEAK》双模语音采音管线：
    /// 1) 真正的按键通话（Push-to-Talk，单人 & 多人全场景可用）：
    ///    - 按下瞬间零门限开闸（对齐 Desktop Pet hold 模式：无起说音量门限、不丢轻声、不因短停顿中断）；
    ///    - 优先零冲突复用游戏已在跑的 Photon 麦克风流（带 0.25s 预卷防切首字），单人/离线或 Photon 未推流时
    ///      无缝按需拉起 UnityEngine.Microphone（自动跟随 PEAK 设置内选定的麦克风，松手保留 0.5s 热态后自动释放）；
    ///    - 按住说话期间，长句遇短停顿（>=0.55s）即抢先分片送桌宠 STT 识别并实时回显文字预览，松手后合并整段
    ///      与背景历史音轨一并直推唤醒伴侣；按 Esc 可随时取消；
    /// 2) 多人房间后台按人分轨 VAD 旁听（单人模式自动休眠零开销）：
    ///    - 本地玩家与每位联机队友物理隔离各自独立音轨（零串音），持续沉淀到桌宠分音轨历史队列，
    ///      与按键通话和游戏事件流无缝共存。
    /// </summary>
    public sealed class GameVoiceCapture
    {
        public static GameVoiceCapture ActiveInstance { get; private set; }

        private const int TargetSampleRate = 16000;
        private const int PreRollSamples = (TargetSampleRate * 35) / 100;   // 0.35s 后台 VAD 预卷防切首字
        private const int PttPreRollSamples = (TargetSampleRate * 25) / 100; // 0.25s 按键通话预卷
        private const int MinSpeechSamples = (TargetSampleRate * 42) / 100; // 0.42s 后台 VAD 最短成句
        private const int MaxUtteranceSamples = TargetSampleRate * 11;      // 11.0s 后台 VAD 最长单段
        private const int SilenceHangSamples = (TargetSampleRate * 72) / 100; // 0.72s 后台 VAD 停顿断句
        private const int StartConfirmSamples = (TargetSampleRate * 11) / 100; // 0.11s 后台 VAD 起说确认

        // 按键通话（PTT）参数（对齐 Desktop Pet hold + dispatchSilenceMs 体验）
        private const int PttMinFinalSamples = (TargetSampleRate * 16) / 100;      // 0.16s 极短指令（如“拉我”）也能发出
        private const int PttEarlyMinSamples = (TargetSampleRate * 75) / 100;      // 0.75s 以上才允许按住期间抢先分片识别
        private const int PttEarlySilenceSamples = (TargetSampleRate * 55) / 100;  // 0.55s 停顿即后台抢先送 STT
        private const int PttEarlyMaxSamples = (TargetSampleRate * 85) / 10;       // 8.5s 连续说话自动无缝切片
        private const int PttLegacyMaxSamples = TargetSampleRate * 22;             // 旧版桌宠未重启时单段上限 22s
        private const float PttMaxHoldSeconds = 60.0f;                             // 防止卡键无限录音
        private const float UnityMicWarmKeepSec = 0.50f;                           // 松手后热保留 0.5s（对齐 Desktop Pet MIC_RELEASE_MS）
        private const float PhotonFreshWindowSec = 0.25f;                          // Photon 麦流活跃判定窗
        private const float PhotonFallbackWatchdogSec = 0.11f;                     // 按下后 110ms 无 Photon 帧则自动切 Unity Mic
        private const float MinAudibleFalloff = 0.05f;                             // 低于原版 5% 衰减（约 185m）视为不可听，直接跳过采集
        private const float ActiveSpeechDistanceHysteresisMeters = 3.0f;           // 正在说话的队友在距离边界处保留 3m 迟滞，避免腰斩半句话

        private static readonly FieldInfo VoiceTransmittingField =
            typeof(CharacterVoiceHandler).GetField("transmitting", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo VoiceCurrentlyTransmittingField =
            typeof(CharacterVoiceHandler).GetField("m_currentlyTransmitting", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo VoiceRecorderField =
            typeof(CharacterVoiceHandler).GetField("m_Recorder", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo VoiceFalloffField =
            typeof(CharacterVoiceHandler).GetField("_lastMeasuredFalloff", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo VoiceAudioSourceField =
            typeof(CharacterVoiceHandler).GetField("m_source", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly PropertyInfo VoiceAudioSourceProp =
            typeof(CharacterVoiceHandler).GetProperty("audioSource", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo VoiceSetMicDeviceField =
            typeof(CharacterVoiceHandler).GetField("m_setMicrophoneDevice", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static PropertyInfo _recorderTransmitEnabledProp;
        private static bool _recorderPropChecked;
        private static bool _peakHandlerChecked;
        private static PropertyInfo _peakHandlerInstanceProp;
        private static FieldInfo _peakHandlerCinematicField;

        private readonly struct RemoteTrackCandidate
        {
            public readonly CharacterVoiceHandler Handler;
            public readonly Character Character;
            public readonly float DistanceMeters;
            public readonly float SortScoreMeters;
            public readonly float Falloff;

            public RemoteTrackCandidate(
                CharacterVoiceHandler handler,
                Character character,
                float distanceMeters,
                float sortScoreMeters,
                float falloff)
            {
                Handler = handler;
                Character = character;
                DistanceMeters = distanceMeters;
                SortScoreMeters = sortScoreMeters;
                Falloff = falloff;
            }
        }

        private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
        {
            public static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();
            public bool Equals(T x, T y) => ReferenceEquals(x, y);
            public int GetHashCode(T obj) => obj == null ? 0 : RuntimeHelpers.GetHashCode(obj);
        }

        /// <summary>
        /// 轻量线性重采样器（任意源采样率/声道 -> 16kHz 单声道）。
        /// </summary>
        private sealed class LinearMonoResampler
        {
            private double _pos;
            private float _lastMono;
            private bool _hasLast;

            public void Reset()
            {
                _pos = 0.0;
                _lastMono = 0f;
                _hasLast = false;
            }

            public int Process(float[] data, int channels, int sampleRate, float gain, int sampleLength, out float[] resampled, out float rms)
            {
                resampled = null;
                rms = 0f;
                if (data == null || data.Length == 0 || channels <= 0) return 0;
                int len = sampleLength > 0 && sampleLength <= data.Length ? sampleLength : data.Length;
                int sr = sampleRate >= 8000 && sampleRate <= 192000 ? sampleRate : 48000;
                int frames = len / channels;
                if (frames <= 0) return 0;

                double step = (double)sr / TargetSampleRate;
                int estOut = (int)(frames / step) + 4;
                resampled = new float[Math.Max(16, estOut)];

                double sumSq = 0.0;
                int produced = 0;
                double pos = _pos;

                while (pos < frames)
                {
                    int idx0 = (int)pos;
                    double frac = pos - idx0;
                    float s0 = idx0 < 0
                        ? (_hasLast ? _lastMono : ReadMono(data, 0, channels))
                        : ReadMono(data, idx0, channels);
                    int idx1 = Math.Min(frames - 1, idx0 + 1);
                    float s1 = ReadMono(data, idx1, channels);
                    float sample = (float)(s0 + (s1 - s0) * frac) * gain;
                    if (sample > 1f) sample = 1f;
                    else if (sample < -1f) sample = -1f;

                    if (produced < resampled.Length)
                    {
                        resampled[produced++] = sample;
                    }
                    sumSq += sample * sample;
                    pos += step;
                }

                _pos = pos - frames;
                _lastMono = ReadMono(data, frames - 1, channels);
                _hasLast = true;

                if (produced > 0)
                {
                    rms = (float)Math.Sqrt(sumSq / produced);
                }
                return produced;
            }

            private static float ReadMono(float[] data, int frameIdx, int channels)
            {
                int baseIdx = frameIdx * channels;
                if (channels == 1) return data[baseIdx];
                float sum = 0f;
                for (int c = 0; c < channels; c++)
                {
                    sum += data[baseIdx + c];
                }
                return sum / channels;
            }
        }

        private sealed class SpeakerTrackVad
        {
            public readonly object Sync = new object();

            // 主线程刷新的只读元信息（音频线程绝不调用 Unity API）
            public volatile bool Enabled;
            public volatile string SpeakerRole = "teammate";
            public volatile string SpeakerId = string.Empty;
            public volatile string SpeakerName = string.Empty;
            public volatile float DistanceMeters;
            public volatile float Falloff = 1f;
            public volatile int InputSampleRate = 48000;

            private readonly LinearMonoResampler _resampler = new LinearMonoResampler();

            // 预卷环形缓冲
            private readonly float[] _preRoll = new float[PreRollSamples];
            private int _preRollWrite;
            private int _preRollCount;

            // 当前活跃语句样本缓冲
            private readonly List<float> _utterance = new List<float>(TargetSampleRate * 4);
            private bool _inSpeech;
            private int _confirmRunSamples;
            private int _silenceRunSamples;
            private int _speechActiveSamples;
            private long _lastFrameTicksUtc;

            public bool IsInSpeech => _inSpeech;

            public void PushInterleavedFrames(float[] data, int channels, int sampleRate, float inputGain, ConcurrentQueue<VoiceUtterancePayload> outQueue, int sampleLength = -1)
            {
                if (!Enabled || data == null || data.Length == 0 || channels <= 0) return;

                float startThresh = SpeakerRole == "player" ? 0.016f : 0.015f;
                float holdThresh = SpeakerRole == "player" ? 0.009f : 0.0085f;

                lock (Sync)
                {
                    if (!Enabled) return;
                    Interlocked.Exchange(ref _lastFrameTicksUtc, DateTime.UtcNow.Ticks);

                    int produced = _resampler.Process(data, channels, sampleRate, inputGain, sampleLength, out float[] resampled, out float rms);
                    if (produced <= 0) return;

                    if (!_inSpeech)
                    {
                        for (int i = 0; i < produced; i++)
                        {
                            _preRoll[_preRollWrite] = resampled[i];
                            _preRollWrite = (_preRollWrite + 1) % PreRollSamples;
                            if (_preRollCount < PreRollSamples) _preRollCount++;
                        }

                        if (rms >= startThresh)
                        {
                            _confirmRunSamples += produced;
                            if (_confirmRunSamples >= StartConfirmSamples)
                            {
                                _inSpeech = true;
                                _silenceRunSamples = 0;
                                _speechActiveSamples = _confirmRunSamples;
                                _utterance.Clear();

                                int startIdx = (_preRollWrite - _preRollCount + PreRollSamples) % PreRollSamples;
                                for (int i = 0; i < _preRollCount; i++)
                                {
                                    _utterance.Add(_preRoll[(startIdx + i) % PreRollSamples]);
                                }
                                _preRollCount = 0;
                                _preRollWrite = 0;
                            }
                        }
                        else
                        {
                            _confirmRunSamples = 0;
                        }
                    }
                    else
                    {
                        for (int i = 0; i < produced; i++)
                        {
                            _utterance.Add(resampled[i]);
                        }

                        if (rms >= holdThresh)
                        {
                            _speechActiveSamples += produced;
                            _silenceRunSamples = 0;
                        }
                        else
                        {
                            _silenceRunSamples += produced;
                        }

                        if (_utterance.Count >= MaxUtteranceSamples || _silenceRunSamples >= SilenceHangSamples)
                        {
                            FlushLocked(outQueue);
                        }
                    }
                }
            }

            public void FlushIfIdle(long nowTicksUtc, double idleSeconds, ConcurrentQueue<VoiceUtterancePayload> outQueue)
            {
                if (!_inSpeech) return;
                long last = Interlocked.Read(ref _lastFrameTicksUtc);
                if (last <= 0) return;
                if ((nowTicksUtc - last) < TimeSpan.FromSeconds(idleSeconds).Ticks) return;

                lock (Sync)
                {
                    if (_inSpeech)
                    {
                        FlushLocked(outQueue);
                    }
                }
            }

            public void ForceFlushOrReset(bool emitIfValid, ConcurrentQueue<VoiceUtterancePayload> outQueue)
            {
                lock (Sync)
                {
                    if (_inSpeech && emitIfValid)
                    {
                        FlushLocked(outQueue);
                    }
                    else
                    {
                        ResetLocked();
                    }
                }
            }

            private bool FlushLocked(ConcurrentQueue<VoiceUtterancePayload> outQueue)
            {
                int total = _utterance.Count;
                int speech = _speechActiveSamples;
                int minTotal = MinSpeechSamples;
                int minSpeech = (TargetSampleRate * 26) / 100;
                bool emitted = false;

                if (total >= minTotal && speech >= minSpeech)
                {
                    int keepTrail = (TargetSampleRate * 16) / 100;
                    int trimTail = Math.Max(0, _silenceRunSamples - keepTrail);
                    int finalCount = Math.Max(minTotal, total - trimTail);
                    if (finalCount > total) finalCount = total;

                    float peak = 0f;
                    for (int i = 0; i < finalCount; i++)
                    {
                        float a = Math.Abs(_utterance[i]);
                        if (a > peak) peak = a;
                    }

                    if (peak >= 0.018f)
                    {
                        float agc = peak < 0.65f ? Math.Min(6.5f, 0.72f / peak) : 1f;
                        byte[] wavBytes = EncodePcm16MonoWav(_utterance, finalCount, agc, TargetSampleRate);
                        int durationMs = (int)Math.Round(finalCount * 1000.0 / TargetSampleRate);
                        long seq = Interlocked.Increment(ref _globalSeq);

                        outQueue.Enqueue(new VoiceUtterancePayload
                        {
                            UtteranceId = $"utt_{seq}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                            SpeakerRole = SpeakerRole,
                            SpeakerId = SpeakerId,
                            SpeakerName = SpeakerName,
                            DistanceMeters = (float)Math.Round(DistanceMeters, 1),
                            DurationMs = durationMs,
                            Transcript = null,
                            AudioWavBase64 = Convert.ToBase64String(wavBytes),
                            SampleRate = TargetSampleRate,
                            ForceWake = false
                        });
                        emitted = true;
                    }
                }

                ResetLocked();
                return emitted;
            }

            private void ResetLocked()
            {
                _utterance.Clear();
                _inSpeech = false;
                _confirmRunSamples = 0;
                _silenceRunSamples = 0;
                _speechActiveSamples = 0;
                _preRollCount = 0;
                _preRollWrite = 0;
            }
        }

        /// <summary>
        /// 按键通话（Push-to-Talk）专用零门限录音器：
        /// - 始终维护 0.25s 预卷，按下即无门限录下每一帧，绝不吃首字、绝不因轻声被 VAD 丢弃；
        /// - 当桌宠支持 PTT 会话时，按住期间遇短停顿（>=0.55s）即抢先分片送 STT 提前识别，松手立刻合并提交；
        /// - 当桌宠为旧版未重启时，自动降级为松手一次性提交完整音频，向后 100% 兼容。
        /// </summary>
        private sealed class PttSessionRecorder
        {
            private readonly object _sync = new object();
            private readonly LinearMonoResampler _photonResampler = new LinearMonoResampler();
            private readonly LinearMonoResampler _unityResampler = new LinearMonoResampler();

            private readonly float[] _preRoll = new float[PttPreRollSamples];
            private int _preRollWrite;
            private int _preRollCount;

            private readonly List<float> _buffer = new List<float>(TargetSampleRate * 6);
            private bool _active;
            private bool _allowEarlyDispatch;
            private string _sessionId = string.Empty;
            private string _speakerId = "player:local";
            private string _speakerName = "玩家";
            private int _segmentSeq;
            private int _emittedSegments;
            private int _silenceRunSamples;
            private int _activeVoiceSamples;
            private float _segmentPeak;
            private bool _heardAnyAudioInSession;
            private bool _receivedAnyFrameInSession;

            private volatile float _liveLevel;
            private volatile bool _heardAnyFlag;

            public float LiveLevel => _liveLevel;
            public bool HeardAnyAudio => _heardAnyFlag;
            public bool ReceivedAnyFrame
            {
                get { lock (_sync) return _receivedAnyFrameInSession; }
            }

            public void BeginSession(string sessionId, string speakerId, string speakerName, bool allowEarlyDispatch, bool copyPreRoll)
            {
                lock (_sync)
                {
                    _active = true;
                    _allowEarlyDispatch = allowEarlyDispatch;
                    _sessionId = sessionId ?? string.Empty;
                    _speakerId = string.IsNullOrWhiteSpace(speakerId) ? "player:local" : speakerId;
                    _speakerName = string.IsNullOrWhiteSpace(speakerName) ? "玩家" : speakerName;
                    _segmentSeq = 0;
                    _emittedSegments = 0;
                    _silenceRunSamples = 0;
                    _activeVoiceSamples = 0;
                    _segmentPeak = 0f;
                    _heardAnyAudioInSession = false;
                    _receivedAnyFrameInSession = false;
                    _heardAnyFlag = false;
                    _liveLevel = 0f;
                    _buffer.Clear();
                    _unityResampler.Reset();

                    if (copyPreRoll && _preRollCount > 0)
                    {
                        int startIdx = (_preRollWrite - _preRollCount + PttPreRollSamples) % PttPreRollSamples;
                        for (int i = 0; i < _preRollCount; i++)
                        {
                            float s = _preRoll[(startIdx + i) % PttPreRollSamples];
                            _buffer.Add(s);
                            float a = Math.Abs(s);
                            if (a > _segmentPeak) _segmentPeak = a;
                        }
                        if (_segmentPeak >= 0.012f)
                        {
                            _heardAnyAudioInSession = true;
                            _heardAnyFlag = true;
                        }
                    }
                    _preRollCount = 0;
                    _preRollWrite = 0;
                }
            }

            public void FeedPreRollFromPhoton(float[] data, int channels, int sampleRate, int sampleLength)
            {
                if (data == null || data.Length == 0 || channels <= 0) return;
                lock (_sync)
                {
                    if (_active) return;
                    int produced = _photonResampler.Process(data, channels, sampleRate, 1.0f, sampleLength, out float[] resampled, out _);
                    for (int i = 0; i < produced; i++)
                    {
                        _preRoll[_preRollWrite] = resampled[i];
                        _preRollWrite = (_preRollWrite + 1) % PttPreRollSamples;
                        if (_preRollCount < PttPreRollSamples) _preRollCount++;
                    }
                }
            }

            public void PushFrames(float[] data, int channels, int sampleRate, int sampleLength, bool fromUnityMic, ConcurrentQueue<VoiceUtterancePayload> outQueue)
            {
                if (data == null || data.Length == 0 || channels <= 0) return;
                lock (_sync)
                {
                    if (!_active) return;
                    LinearMonoResampler resampler = fromUnityMic ? _unityResampler : _photonResampler;
                    int produced = resampler.Process(data, channels, sampleRate, 1.0f, sampleLength, out float[] resampled, out float rms);
                    if (produced <= 0) return;

                    _receivedAnyFrameInSession = true;

                    float chunkPeak = 0f;
                    for (int i = 0; i < produced; i++)
                    {
                        float s = resampled[i];
                        _buffer.Add(s);
                        float a = Math.Abs(s);
                        if (a > chunkPeak) chunkPeak = a;
                    }
                    if (chunkPeak > _segmentPeak) _segmentPeak = chunkPeak;

                    // 感知对数音量映射（-52dBFS ~ -8dBFS -> 0.0 ~ 1.0），让 HUD 波形条对正常说话和轻声都有顺滑反应
                    float db = rms <= 1e-5f ? -100f : (float)(20.0 * Math.Log10(rms));
                    float norm = Mathf.Clamp01((db + 52f) / 42f);
                    // 快升慢降平滑
                    float prev = _liveLevel;
                    _liveLevel = norm >= prev ? (prev * 0.25f + norm * 0.75f) : (prev * 0.72f + norm * 0.28f);

                    if (rms >= 0.009f || chunkPeak >= 0.018f)
                    {
                        _activeVoiceSamples += produced;
                        _silenceRunSamples = 0;
                        _heardAnyAudioInSession = true;
                        _heardAnyFlag = true;
                    }
                    else
                    {
                        _silenceRunSamples += produced;
                    }

                    if (_allowEarlyDispatch)
                    {
                        bool pauseReady = _buffer.Count >= PttEarlyMinSamples &&
                                          _activeVoiceSamples >= (TargetSampleRate * 22) / 100 &&
                                          _segmentPeak >= 0.012f &&
                                          _silenceRunSamples >= PttEarlySilenceSamples;
                        bool maxReady = _buffer.Count >= PttEarlyMaxSamples;
                        if (pauseReady || maxReady)
                        {
                            EmitBufferLocked(outQueue, isFinal: false, trimTrailingSilence: pauseReady);
                        }
                    }
                    else if (_buffer.Count >= PttLegacyMaxSamples)
                    {
                        EmitBufferLocked(outQueue, isFinal: false, trimTrailingSilence: false);
                    }
                }
            }

            public int EndSession(ConcurrentQueue<VoiceUtterancePayload> outQueue, out bool heardAnyAudio)
            {
                lock (_sync)
                {
                    if (!_active)
                    {
                        heardAnyAudio = false;
                        return 0;
                    }

                    if (_buffer.Count >= PttMinFinalSamples && _segmentPeak >= 0.006f)
                    {
                        EmitBufferLocked(outQueue, isFinal: true, trimTrailingSilence: true);
                    }

                    int emitted = _emittedSegments;
                    heardAnyAudio = _heardAnyAudioInSession || emitted > 0;
                    ResetLocked();
                    return emitted;
                }
            }

            public void CancelSession()
            {
                lock (_sync)
                {
                    ResetLocked();
                }
            }

            public void ClearAll()
            {
                lock (_sync)
                {
                    ResetLocked();
                    _preRollCount = 0;
                    _preRollWrite = 0;
                    _photonResampler.Reset();
                    _unityResampler.Reset();
                }
            }

            private void EmitBufferLocked(ConcurrentQueue<VoiceUtterancePayload> outQueue, bool isFinal, bool trimTrailingSilence)
            {
                int total = _buffer.Count;
                if (total < PttMinFinalSamples || _segmentPeak < 0.006f)
                {
                    _buffer.Clear();
                    _silenceRunSamples = 0;
                    _activeVoiceSamples = 0;
                    _segmentPeak = 0f;
                    return;
                }

                int finalCount = total;
                if (trimTrailingSilence)
                {
                    int keepTrail = (TargetSampleRate * 14) / 100;
                    int trimTail = Math.Max(0, _silenceRunSamples - keepTrail);
                    finalCount = Math.Max(PttMinFinalSamples, total - trimTail);
                    if (finalCount > total) finalCount = total;
                }

                float peak = 0f;
                for (int i = 0; i < finalCount; i++)
                {
                    float a = Math.Abs(_buffer[i]);
                    if (a > peak) peak = a;
                }

                if (peak >= 0.006f)
                {
                    float agc = peak < 0.65f ? Math.Min(9.0f, 0.72f / peak) : 1f;
                    byte[] wavBytes = EncodePcm16MonoWav(_buffer, finalCount, agc, TargetSampleRate);
                    int durationMs = (int)Math.Round(finalCount * 1000.0 / TargetSampleRate);
                    long seq = Interlocked.Increment(ref _globalSeq);
                    int segIdx = _segmentSeq++;
                    _emittedSegments++;

                    outQueue.Enqueue(new VoiceUtterancePayload
                    {
                        UtteranceId = $"ptt_{seq}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                        SpeakerRole = "player",
                        SpeakerId = _speakerId,
                        SpeakerName = _speakerName,
                        DistanceMeters = 0f,
                        DurationMs = durationMs,
                        Transcript = null,
                        AudioWavBase64 = Convert.ToBase64String(wavBytes),
                        SampleRate = TargetSampleRate,
                        ForceWake = true,
                        PttSessionId = _allowEarlyDispatch ? _sessionId : null,
                        PttSegmentIndex = _allowEarlyDispatch ? (int?)segIdx : null,
                        PttFinal = _allowEarlyDispatch ? (bool?)isFinal : null
                    });
                }

                _buffer.Clear();
                _silenceRunSamples = 0;
                _activeVoiceSamples = 0;
                _segmentPeak = 0f;
            }

            private void ResetLocked()
            {
                _active = false;
                _buffer.Clear();
                _silenceRunSamples = 0;
                _activeVoiceSamples = 0;
                _segmentPeak = 0f;
                _heardAnyAudioInSession = false;
                _receivedAnyFrameInSession = false;
                _heardAnyFlag = false;
                _liveLevel = 0f;
                _segmentSeq = 0;
                _emittedSegments = 0;
                _sessionId = string.Empty;
            }
        }

        private static long _globalSeq;
        private static long _pttSessionSeq;

        private readonly CompanionConfig _config;
        private readonly Func<bool> _isBridgeConnectedFn;
        private readonly ManualLogSource _log;

        private readonly SpeakerTrackVad _localTrack = new SpeakerTrackVad();
        private readonly PttSessionRecorder _pttRecorder = new PttSessionRecorder();
        private readonly ConcurrentDictionary<CharacterVoiceHandler, SpeakerTrackVad> _remoteTracks =
            new ConcurrentDictionary<CharacterVoiceHandler, SpeakerTrackVad>(ReferenceComparer<CharacterVoiceHandler>.Instance);
        private readonly List<RemoteTrackCandidate> _remoteCandidates = new List<RemoteTrackCandidate>(16);
        private readonly HashSet<CharacterVoiceHandler> _selectedHandlers =
            new HashSet<CharacterVoiceHandler>(ReferenceComparer<CharacterVoiceHandler>.Instance);
        private readonly HashSet<CharacterVoiceHandler> _mutedHandlers =
            new HashSet<CharacterVoiceHandler>(ReferenceComparer<CharacterVoiceHandler>.Instance);
        private readonly HashSet<CharacterVoiceHandler> _aliveHandlers =
            new HashSet<CharacterVoiceHandler>(ReferenceComparer<CharacterVoiceHandler>.Instance);
        private readonly ConcurrentQueue<VoiceUtterancePayload> _completedQueue = new ConcurrentQueue<VoiceUtterancePayload>();

        private volatile bool _started;
        private volatile bool _captureActive;
        private volatile bool _multiplayerReady;
        private volatile bool _wantLocalScope;
        private volatile bool _localCaptureAllowed;
        private volatile bool _remoteCaptureAllowed;
        private volatile int _enabledRemoteCount;
        private volatile bool _pttPreRollArmed;
        private volatile bool _worldSupportsPttSession;
        private volatile bool _worldSttConfigured = true;
        private long _lastPhotonLocalMicTicksUtc;
        private int _loggedLocalBackend;

        // 按需 UnityEngine.Microphone 兜底采音（单人/离线或 Photon 未推流时零延迟接管）
        private string _unityMicDevice;
        private AudioClip _unityMicClip;
        private int _unityMicLastPos;
        private float[] _unityMicReadBuf;
        private volatile bool _unityMicActive;
        private float _unityMicWarmUntil;
        private bool _pttStartedWithUnityMic;

        [ThreadStatic]
        private static float[] _pcmFloatScratch;

        internal static bool IsLocalCaptureReady
        {
            get
            {
                GameVoiceCapture inst = ActiveInstance;
                return inst != null && inst._captureActive && inst._localCaptureAllowed;
            }
        }

        internal static bool ShouldCaptureLocalMicFrames
        {
            get
            {
                GameVoiceCapture inst = ActiveInstance;
                if (inst == null || !inst._started) return false;
                if (inst._pushToWakeHeld) return !inst._unityMicActive;
                return (inst._captureActive && inst._localCaptureAllowed) || inst._pttPreRollArmed;
            }
        }

        private float _nextMetaRefreshAt;
        private bool _wasCaptureActive;
        private int _emittedCount;
        private string _lastSpeakerName = string.Empty;
        private string _statusSummary;

        // 按键通话（Push-to-Talk）状态
        private volatile bool _pushToWakeHeld;
        private bool _pttCancelledUntilRelease;
        private string _activePttSessionId = string.Empty;
        private string _activePttKeyLabel = "Mouse5";
        private float _pushToWakeDownAt;
        private float _lastManualWakeAt = -10f;
        private float _lastOfflineCueAt = -10f;
        private string _resolvedLocalSpeakerId = "player:local";
        private string _resolvedLocalSpeakerName = "玩家";

        public bool IsActive => _captureActive || _pushToWakeHeld;
        public bool IsPushToWakeHeld => _pushToWakeHeld;
        public float CurrentPttLevel => _pushToWakeHeld ? _pttRecorder.LiveLevel : 0f;
        public bool HasHeardPttAudio => _pushToWakeHeld && _pttRecorder.HeardAnyAudio;
        public float PttHoldDurationSec => _pushToWakeHeld ? Mathf.Max(0f, Time.unscaledTime - _pushToWakeDownAt) : 0f;
        public string ActivePttSessionId => _activePttSessionId;
        public string ActivePttKeyLabel => _activePttKeyLabel;
        public bool WorldSupportsPttSession => _worldSupportsPttSession;
        public bool WorldSttConfigured => _worldSttConfigured;
        public string CaptureScope => _config != null ? (_config.VoiceCaptureScope.Value ?? "all").Trim().ToLowerInvariant() : "all";
        public int ActiveTrackCount => (_localCaptureAllowed ? 1 : 0) + CountEnabledRemoteTracks();
        public int EmittedUtteranceCount => _emittedCount;
        public string LastSpeakerName => _lastSpeakerName;
        public string StatusSummary => string.IsNullOrEmpty(_statusSummary) ? Loc.T("待机", "Standby") : _statusSummary;

        public event Action<VoiceUtterancePayload> OnUtteranceCaptured;
        public event Action<VoicePttStatePayload> OnPttStateChanged;
        public event Action<string, string> OnManualWakeRequested;
        public event Action<PttLocalCue> OnPttLocalCue;

        public GameVoiceCapture(CompanionConfig config, Func<bool> isBridgeConnectedFn, ManualLogSource log)
        {
            _config = config;
            _isBridgeConnectedFn = isBridgeConnectedFn;
            _log = log;
        }

        public void SetWorldCapabilities(bool pttSession, bool sttConfigured)
        {
            _worldSupportsPttSession = pttSession;
            _worldSttConfigured = sttConfigured;
            _log?.LogInfo($"[Audio:VoiceCapture] 已同步桌宠语音能力：pttSession={pttSession}, sttConfigured={sttConfigured}");
        }

        public void ResetWorldCapabilities()
        {
            _worldSupportsPttSession = false;
            _worldSttConfigured = true;
        }

        public static bool TryConsumeEscape()
        {
            GameVoiceCapture inst = ActiveInstance;
            if (inst == null || !inst._pushToWakeHeld) return false;
            inst.CancelActivePtt("escape");
            return true;
        }

        public void StartCapture()
        {
            _started = true;
            ActiveInstance = this;
            _nextMetaRefreshAt = 0f;
            _log?.LogInfo($"[Audio:VoiceCapture] 语音采音管线已就绪（enabled={_config?.EnableVoiceCapture.Value}, scope={CaptureScope}, pttKey={_config?.VoicePushToWakeKey.Value}；按键通话支持单人/多人全场景，后台分轨旁听仅多人激活）。");
        }

        public void StopCapture()
        {
            _started = false;
            if (_pushToWakeHeld)
            {
                CancelActivePtt("stopped", notifyBridge: false);
            }
            _pushToWakeHeld = false;
            _pttCancelledUntilRelease = false;
            _pttPreRollArmed = false;
            _captureActive = false;
            _localCaptureAllowed = false;
            _remoteCaptureAllowed = false;
            if (ActiveInstance == this) ActiveInstance = null;

            ReleaseUnityMicImmediate();
            _pttRecorder.ClearAll();

            _localTrack.Enabled = false;
            _localTrack.ForceFlushOrReset(emitIfValid: false, _completedQueue);
            foreach (var kv in _remoteTracks)
            {
                kv.Value.Enabled = false;
                kv.Value.ForceFlushOrReset(emitIfValid: false, _completedQueue);
            }
            _remoteTracks.Clear();
            while (_completedQueue.TryDequeue(out _)) { }
            _statusSummary = Loc.T("已停止", "Stopped");
        }

        public void EmitUtterance(VoiceUtterancePayload payload)
        {
            if (payload == null) return;
            OnUtteranceCaptured?.Invoke(payload);
        }

        internal static void NotePhotonLocalMicHeartbeat()
        {
            GameVoiceCapture inst = ActiveInstance;
            if (inst == null) return;
            Interlocked.Exchange(ref inst._lastPhotonLocalMicTicksUtc, DateTime.UtcNow.Ticks);
        }

        /// <summary>
        /// 必须在 Unity 主线程 Update 中调用：刷新说话人音轨、处理按键通话与按需 Unity 麦克风轮询、派发已完成的语音片段。
        /// </summary>
        public void Tick()
        {
            if (!_started) return;

            float now = Time.unscaledTime;
            if (now >= _nextMetaRefreshAt)
            {
                _nextMetaRefreshAt = now + 0.25f;
                RefreshSpeakerTracksOnMainThread();
            }
            else if (_multiplayerReady && _wantLocalScope)
            {
                UpdateLocalTransmittingFast(StateSampler.TryGetLocalCharacter());
            }

            PollPushToTalkHotkey(now);

            // 若当前 PTT 正在使用 Unity Microphone 兜底，则每帧读取增量样本
            if (_pushToWakeHeld)
            {
                if (_unityMicActive)
                {
                    PumpUnityMicSamples();
                }
                else if (!_pttStartedWithUnityMic &&
                         !_pttRecorder.ReceivedAnyFrame &&
                         (now - _pushToWakeDownAt) >= PhotonFallbackWatchdogSec)
                {
                    // 多人房间里 Photon 录音器未推流时，110ms 自动无缝接管 Unity 麦克风
                    if (TryEnsureUnityMicRunning(out string dev))
                    {
                        _pttStartedWithUnityMic = true;
                        _log?.LogInfo($"[Audio:PTT] Photon 本地麦流未活跃，已自动无缝切换至 Unity 麦克风采集（{dev ?? "系统默认"}）。");
                    }
                }
            }
            else if (_unityMicActive && now >= _unityMicWarmUntil)
            {
                ReleaseUnityMicImmediate();
            }

            // 后台分轨音频流中止时超时落盘最后一句
            if (_captureActive)
            {
                long utcNow = DateTime.UtcNow.Ticks;
                if (!_pushToWakeHeld)
                {
                    _localTrack.FlushIfIdle(utcNow, 0.80, _completedQueue);
                }
                foreach (var kv in _remoteTracks)
                {
                    kv.Value.FlushIfIdle(utcNow, 0.85, _completedQueue);
                }
            }

            int budget = 8;
            while (budget-- > 0 && _completedQueue.TryDequeue(out VoiceUtterancePayload utt))
            {
                if (utt == null || string.IsNullOrEmpty(utt.AudioWavBase64)) continue;
                _emittedCount++;
                _lastSpeakerName = utt.SpeakerName ?? utt.SpeakerId;
                _log?.LogInfo(
                    $"[Audio:VoiceCapture] 发送语音片段 | role={utt.SpeakerRole} | speaker={utt.SpeakerName} | dur={utt.DurationMs}ms | forceWake={utt.ForceWake} | ptt={utt.PttSessionId ?? "-"}#{utt.PttSegmentIndex?.ToString() ?? "-"} | wavB64={utt.AudioWavBase64.Length}");
                OnUtteranceCaptured?.Invoke(utt);
            }
        }

        private void PollPushToTalkHotkey(float now)
        {
            if (_config == null || !_config.EnableVoiceCapture.Value)
            {
                if (_pushToWakeHeld) CancelActivePtt("capture_disabled");
                _pttPreRollArmed = false;
                return;
            }

            KeyCode ptwKey = InputKeyHelper.ParseKey(_config.VoicePushToWakeKey.Value, KeyCode.None);
            if (ptwKey == KeyCode.None)
            {
                if (_pushToWakeHeld) CancelActivePtt("key_unbound");
                _pttPreRollArmed = false;
                return;
            }

            if (CompanionSettingsUI.IsAnyPanelOpen || CompanionInventory.AnyBagMenuOpen)
            {
                if (_pushToWakeHeld) EndActivePtt(now);
                _pttPreRollArmed = false;
                return;
            }

            HotkeyBinding panelHotkey = InputKeyHelper.ParseHotkey(
                _config.PanelToggleHotkey.Value,
                new HotkeyBinding { Alt = true, Key = KeyCode.C });
            if (InputKeyHelper.IsHotkeyModifierSuppressingPlainKey(ptwKey, panelHotkey))
            {
                return;
            }

            bool bridgeOnline = _isBridgeConnectedFn != null && _isBridgeConnectedFn();
            _pttPreRollArmed = bridgeOnline && _multiplayerReady;

            if (_pttCancelledUntilRelease)
            {
                if (!InputKeyHelper.GetKey(ptwKey))
                {
                    _pttCancelledUntilRelease = false;
                }
                return;
            }

            if (!_pushToWakeHeld && InputKeyHelper.GetKeyDown(ptwKey))
            {
                string keyLabel = InputKeyHelper.FormatKeyName(ptwKey);
                _activePttKeyLabel = keyLabel;

                if (!bridgeOnline)
                {
                    if (now - _lastOfflineCueAt >= 1.5f)
                    {
                        _lastOfflineCueAt = now;
                        OnPttLocalCue?.Invoke(new PttLocalCue(PttLocalCueKind.BridgeOffline, string.Empty, keyLabel));
                    }
                    return;
                }

                StartActivePtt(now, keyLabel);
                return;
            }

            if (_pushToWakeHeld)
            {
                if (InputKeyHelper.GetKeyDown(KeyCode.Escape))
                {
                    CancelActivePtt("escape");
                    return;
                }

                if (!bridgeOnline)
                {
                    CancelActivePtt("bridge_lost", notifyBridge: false);
                    OnPttLocalCue?.Invoke(new PttLocalCue(PttLocalCueKind.BridgeOffline, string.Empty, _activePttKeyLabel));
                    return;
                }

                if (!InputKeyHelper.GetKey(ptwKey) || (now - _pushToWakeDownAt) >= PttMaxHoldSeconds)
                {
                    EndActivePtt(now);
                }
            }
        }

        private void StartActivePtt(float now, string keyLabel)
        {
            RefreshLocalSpeakerIdentity();

            // 重置后台本地 VAD 缓冲，避免按键说话期间被后台轨道重复录成两份
            _localTrack.ForceFlushOrReset(emitIfValid: false, _completedQueue);

            long sidSeq = Interlocked.Increment(ref _pttSessionSeq);
            string sessionId = $"ptt_{sidSeq}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            bool usePhoton = IsPhotonLocalMicFresh();

            _pttStartedWithUnityMic = false;
            if (!usePhoton)
            {
                if (!TryEnsureUnityMicRunning(out string devName))
                {
                    _log?.LogWarning("[Audio:PTT] 无法开启麦克风：系统未检测到可用录音设备。");
                    OnPttLocalCue?.Invoke(new PttLocalCue(PttLocalCueKind.NoMicrophone, sessionId, keyLabel));
                    return;
                }
                _pttStartedWithUnityMic = true;
                _log?.LogInfo($"[Audio:PTT] 按键通话开始（Unity 麦克风：{devName ?? "系统默认"}，session={sessionId}）。");
            }
            else
            {
                // 如果之前残留着热态 Unity 麦，立刻关掉避免与 Photon 双轨重录
                if (_unityMicActive) ReleaseUnityMicImmediate();
                _log?.LogInfo($"[Audio:PTT] 按键通话开始（复用 Photon 麦流 + 0.25s 预卷，session={sessionId}）。");
            }

            _activePttSessionId = sessionId;
            _pushToWakeDownAt = now;
            _pushToWakeHeld = true;

            _pttRecorder.BeginSession(
                sessionId,
                _resolvedLocalSpeakerId,
                _resolvedLocalSpeakerName,
                allowEarlyDispatch: _worldSupportsPttSession,
                copyPreRoll: usePhoton);

            UpdateLocalTransmittingFast(StateSampler.TryGetLocalCharacter());

            OnPttLocalCue?.Invoke(new PttLocalCue(
                PttLocalCueKind.Start,
                sessionId,
                keyLabel,
                segmentCount: 0,
                holdSec: 0f,
                worldSupportsSession: _worldSupportsPttSession));

            if (_worldSupportsPttSession)
            {
                OnPttStateChanged?.Invoke(new VoicePttStatePayload
                {
                    SessionId = sessionId,
                    Phase = "start",
                    SpeakerRole = "player",
                    SpeakerId = _resolvedLocalSpeakerId,
                    SpeakerName = _resolvedLocalSpeakerName
                });
            }
        }

        private void EndActivePtt(float now)
        {
            if (!_pushToWakeHeld) return;

            // 先把松手前最后一帧 Unity 麦克风采样完整吃进来，绝不丢尾字
            if (_unityMicActive)
            {
                PumpUnityMicSamples();
                _unityMicWarmUntil = now + UnityMicWarmKeepSec;
            }

            string sessionId = _activePttSessionId;
            string keyLabel = _activePttKeyLabel;
            float holdSec = Mathf.Max(0f, now - _pushToWakeDownAt);
            bool worldSupportsSession = _worldSupportsPttSession;

            _pushToWakeHeld = false;
            _activePttSessionId = string.Empty;

            int emittedSegments = _pttRecorder.EndSession(_completedQueue, out bool heardAnyAudio);
            UpdateLocalTransmittingFast(StateSampler.TryGetLocalCharacter());

            bool isQuickTap = emittedSegments == 0 && !heardAnyAudio && holdSec <= 0.45f;

            // 先把刚落盘的最后一片语音从队列立刻发出，确保它在 ptt_state(end) 之前到达桥接
            FlushCompletedQueueNow();

            if (worldSupportsSession)
            {
                OnPttStateChanged?.Invoke(new VoicePttStatePayload
                {
                    SessionId = sessionId,
                    Phase = "end",
                    SpeakerRole = "player",
                    SpeakerId = _resolvedLocalSpeakerId,
                    SpeakerName = _resolvedLocalSpeakerName,
                    SegmentCount = emittedSegments,
                    QuickTap = isQuickTap,
                    HoldMs = (int)Math.Round(holdSec * 1000f)
                });
            }
            else if (emittedSegments == 0 && holdSec <= 0.65f && (now - _lastManualWakeAt) >= 1.2f)
            {
                // 向后兼容未重启的旧版桌宠 World：短按直推历史缓存
                _lastManualWakeAt = now;
                OnManualWakeRequested?.Invoke(_resolvedLocalSpeakerId, _resolvedLocalSpeakerName);
            }

            if (emittedSegments > 0)
            {
                _log?.LogInfo($"[Audio:PTT] 松开通话键（{keyLabel}, {holdSec:F2}s），已发送 {emittedSegments} 段音频等待桌宠识别推送。");
                OnPttLocalCue?.Invoke(new PttLocalCue(
                    PttLocalCueKind.EndDispatched,
                    sessionId,
                    keyLabel,
                    segmentCount: emittedSegments,
                    holdSec: holdSec,
                    worldSupportsSession: worldSupportsSession));
            }
            else if (isQuickTap)
            {
                _log?.LogInfo($"[Audio:PTT] 轻按通话键（{keyLabel}, {holdSec:F2}s），请求推送近期语音缓存。");
                OnPttLocalCue?.Invoke(new PttLocalCue(
                    PttLocalCueKind.EndQuickTap,
                    sessionId,
                    keyLabel,
                    segmentCount: 0,
                    holdSec: holdSec,
                    worldSupportsSession: worldSupportsSession));
            }
            else
            {
                _log?.LogInfo($"[Audio:PTT] 松开通话键（{keyLabel}, {holdSec:F2}s），本次未检测到有效语音。");
                OnPttLocalCue?.Invoke(new PttLocalCue(
                    PttLocalCueKind.EndEmpty,
                    sessionId,
                    keyLabel,
                    segmentCount: 0,
                    holdSec: holdSec,
                    worldSupportsSession: worldSupportsSession));
            }
        }

        private void CancelActivePtt(string reason, bool notifyBridge = true)
        {
            if (!_pushToWakeHeld) return;

            string sessionId = _activePttSessionId;
            string keyLabel = _activePttKeyLabel;
            float holdSec = Mathf.Max(0f, Time.unscaledTime - _pushToWakeDownAt);

            _pushToWakeHeld = false;
            _activePttSessionId = string.Empty;
            if (reason == "escape")
            {
                _pttCancelledUntilRelease = true;
            }

            _pttRecorder.CancelSession();
            if (_unityMicActive)
            {
                _unityMicWarmUntil = Time.unscaledTime + UnityMicWarmKeepSec;
            }
            UpdateLocalTransmittingFast(StateSampler.TryGetLocalCharacter());

            if (notifyBridge && _worldSupportsPttSession && !string.IsNullOrEmpty(sessionId))
            {
                OnPttStateChanged?.Invoke(new VoicePttStatePayload
                {
                    SessionId = sessionId,
                    Phase = "cancel",
                    SpeakerRole = "player",
                    SpeakerId = _resolvedLocalSpeakerId,
                    SpeakerName = _resolvedLocalSpeakerName,
                    HoldMs = (int)Math.Round(holdSec * 1000f)
                });
            }

            _log?.LogInfo($"[Audio:PTT] 已取消本次按键通话（reason={reason}, hold={holdSec:F2}s）。");
            OnPttLocalCue?.Invoke(new PttLocalCue(
                PttLocalCueKind.Cancel,
                sessionId,
                keyLabel,
                segmentCount: 0,
                holdSec: holdSec,
                worldSupportsSession: _worldSupportsPttSession));
        }

        private void FlushCompletedQueueNow()
        {
            int guard = 16;
            while (guard-- > 0 && _completedQueue.TryDequeue(out VoiceUtterancePayload utt))
            {
                if (utt == null || string.IsNullOrEmpty(utt.AudioWavBase64)) continue;
                _emittedCount++;
                _lastSpeakerName = utt.SpeakerName ?? utt.SpeakerId;
                _log?.LogInfo(
                    $"[Audio:VoiceCapture] 发送语音片段 | role={utt.SpeakerRole} | speaker={utt.SpeakerName} | dur={utt.DurationMs}ms | forceWake={utt.ForceWake} | ptt={utt.PttSessionId ?? "-"}#{utt.PttSegmentIndex?.ToString() ?? "-"} | wavB64={utt.AudioWavBase64.Length}");
                OnUtteranceCaptured?.Invoke(utt);
            }
        }

        private bool IsPhotonLocalMicFresh()
        {
            long last = Interlocked.Read(ref _lastPhotonLocalMicTicksUtc);
            if (last <= 0) return false;
            double ageSec = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - last).TotalSeconds;
            return ageSec >= -0.5 && ageSec <= PhotonFreshWindowSec;
        }

        private string ResolvePreferredUnityMicDevice()
        {
            string[] devices;
            try
            {
                devices = Microphone.devices;
            }
            catch
            {
                return null;
            }
            if (devices == null || devices.Length == 0) return null;

            // 优先匹配《PEAK》游戏音频设置里玩家选择的麦克风（零额外程序集依赖，反射安全读取）
            try
            {
                string wanted = null;
                Character local = StateSampler.TryGetLocalCharacter();
                CharacterVoiceHandler vh = local?.refs?.voice;
                if (vh != null && VoiceSetMicDeviceField != null && VoiceSetMicDeviceField.GetValue(vh) is string devId && !string.IsNullOrWhiteSpace(devId))
                {
                    wanted = devId.Trim();
                }

                if (string.IsNullOrWhiteSpace(wanted) && GameHandler.Instance != null)
                {
                    PropertyInfo shProp = GameHandler.Instance.GetType().GetProperty("SettingsHandler", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    object sh = shProp?.GetValue(GameHandler.Instance);
                    if (sh != null)
                    {
                        MethodInfo getSet = sh.GetType().GetMethod("GetSetting", BindingFlags.Instance | BindingFlags.Public);
                        if (getSet != null && getSet.IsGenericMethodDefinition)
                        {
                            object ms = getSet.MakeGenericMethod(typeof(MicrophoneSetting)).Invoke(sh, null);
                            if (ms != null)
                            {
                                FieldInfo valField = ms.GetType().GetField("Value", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                                object valObj = valField?.GetValue(ms);
                                if (valObj != null)
                                {
                                    string nm = valObj.GetType().GetField("name")?.GetValue(valObj) as string;
                                    string id = valObj.GetType().GetField("id")?.GetValue(valObj) as string;
                                    wanted = !string.IsNullOrWhiteSpace(nm) ? nm.Trim() : (id ?? string.Empty).Trim();
                                }
                            }
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(wanted))
                {
                    for (int i = 0; i < devices.Length; i++)
                    {
                        if (string.Equals(devices[i], wanted, StringComparison.OrdinalIgnoreCase))
                            return devices[i];
                    }
                    for (int i = 0; i < devices.Length; i++)
                    {
                        if (!string.IsNullOrEmpty(devices[i]) &&
                            devices[i].IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
                            return devices[i];
                    }
                }
            }
            catch { }

            return devices[0];
        }

        private bool TryEnsureUnityMicRunning(out string deviceName)
        {
            deviceName = _unityMicDevice;
            try
            {
                if (_unityMicActive && _unityMicClip != null && Microphone.IsRecording(_unityMicDevice))
                {
                    int curPos = Microphone.GetPosition(_unityMicDevice);
                    if (curPos >= 0) _unityMicLastPos = curPos;
                    return true;
                }

                ReleaseUnityMicImmediate();

                string[] devices = Microphone.devices;
                if (devices == null || devices.Length == 0)
                {
                    deviceName = null;
                    return false;
                }

                string target = ResolvePreferredUnityMicDevice();
                int reqFreq = TargetSampleRate;
                try
                {
                    Microphone.GetDeviceCaps(target, out int minFreq, out int maxFreq);
                    if (minFreq > 0 && maxFreq > 0)
                    {
                        if (reqFreq < minFreq || reqFreq > maxFreq)
                            reqFreq = Mathf.Clamp(48000, minFreq, maxFreq);
                    }
                }
                catch { }

                AudioClip clip = Microphone.Start(target, true, 10, reqFreq);
                if (clip == null)
                {
                    // 回退系统默认设备（传 null）
                    target = null;
                    clip = Microphone.Start(null, true, 10, TargetSampleRate);
                }
                if (clip == null)
                {
                    deviceName = null;
                    return false;
                }

                _unityMicDevice = target;
                _unityMicClip = clip;
                _unityMicLastPos = 0;
                _unityMicActive = true;
                _unityMicWarmUntil = Time.unscaledTime + 30f;
                deviceName = target;
                return true;
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Audio:PTT] 启动 Unity 麦克风失败: {ex.Message}");
                ReleaseUnityMicImmediate();
                deviceName = null;
                return false;
            }
        }

        private void PumpUnityMicSamples()
        {
            if (!_unityMicActive || _unityMicClip == null) return;
            try
            {
                int pos = Microphone.GetPosition(_unityMicDevice);
                if (pos < 0 || pos == _unityMicLastPos) return;

                int clipFrames = _unityMicClip.samples;
                int channels = Math.Max(1, _unityMicClip.channels);
                int freq = _unityMicClip.frequency >= 8000 ? _unityMicClip.frequency : TargetSampleRate;
                if (clipFrames <= 0) return;

                int deltaFrames = pos > _unityMicLastPos
                    ? (pos - _unityMicLastPos)
                    : ((clipFrames - _unityMicLastPos) + pos);

                // 防极端卡顿单帧读出超过整段循环缓冲
                if (deltaFrames <= 0 || deltaFrames > clipFrames)
                {
                    _unityMicLastPos = pos;
                    return;
                }

                if (pos > _unityMicLastPos)
                {
                    ReadUnityClipSlice(_unityMicLastPos, deltaFrames, channels, freq);
                }
                else
                {
                    int tailFrames = clipFrames - _unityMicLastPos;
                    if (tailFrames > 0)
                        ReadUnityClipSlice(_unityMicLastPos, tailFrames, channels, freq);
                    if (pos > 0)
                        ReadUnityClipSlice(0, pos, channels, freq);
                }

                _unityMicLastPos = pos;
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Audio:PTT] 读取 Unity 麦克风采样异常: {ex.Message}");
            }
        }

        private void ReadUnityClipSlice(int offsetFrames, int frameCount, int channels, int sampleRate)
        {
            int sampleCount = frameCount * channels;
            int maxClipSamples = _unityMicClip.samples * channels;
            if (sampleCount <= 0 || sampleCount > maxClipSamples) return;
            if (_unityMicReadBuf == null || _unityMicReadBuf.Length < sampleCount || _unityMicReadBuf.Length > maxClipSamples)
            {
                _unityMicReadBuf = new float[Math.Min(maxClipSamples, Math.Max(sampleCount, 2048))];
            }
            if (_unityMicClip.GetData(_unityMicReadBuf, offsetFrames))
            {
                _pttRecorder.PushFrames(_unityMicReadBuf, channels, sampleRate, sampleCount, fromUnityMic: true, _completedQueue);
            }
        }

        private void ReleaseUnityMicImmediate()
        {
            _unityMicActive = false;
            try
            {
                if (Microphone.IsRecording(_unityMicDevice))
                {
                    Microphone.End(_unityMicDevice);
                }
            }
            catch { }

            if (_unityMicClip != null)
            {
                try { UnityEngine.Object.Destroy(_unityMicClip); } catch { }
                _unityMicClip = null;
            }
            _unityMicLastPos = 0;
            _unityMicDevice = null;
        }

        private void RefreshLocalSpeakerIdentity()
        {
            Character local = StateSampler.TryGetLocalCharacter();
            _resolvedLocalSpeakerId = "player:local";
            if (local != null && !string.IsNullOrWhiteSpace(local.characterName))
            {
                _resolvedLocalSpeakerName = local.characterName.Trim();
            }
            else if (string.IsNullOrWhiteSpace(_resolvedLocalSpeakerName))
            {
                _resolvedLocalSpeakerName = "玩家";
            }
        }

        /// <summary>
        /// 由 Harmony Postfix（Photon.Voice.Unity.MicWrapper.Read）调用：采集本地玩家麦克风。
        /// </summary>
        internal static void OnLocalMicRead(float[] buffer, int sampleRate, int channels)
        {
            GameVoiceCapture inst = ActiveInstance;
            if (inst == null || !inst._started) return;
            if (Interlocked.CompareExchange(ref inst._loggedLocalBackend, 1, 0) == 0)
            {
                inst._log?.LogInfo($"[Audio:VoiceCapture] 本地玩家麦克风已接入 Unity MicWrapper 后端（{sampleRate}Hz, {channels}ch）。");
            }
            inst.HandlePhotonLocalMicFrames(buffer, channels, sampleRate, buffer.Length);
        }

        /// <summary>
        /// 由 Harmony Postfix（Photon.Voice.Windows.WindowsAudioInPusher.push）调用：采集 Windows 原生 WASAPI 本地玩家麦克风（16-bit PCM）。
        /// </summary>
        internal static void OnLocalMicPcm16(short[] samples, int sampleCount, int sampleRate, int channels)
        {
            GameVoiceCapture inst = ActiveInstance;
            if (inst == null || !inst._started) return;
            if (samples == null || sampleCount <= 0 || sampleCount > samples.Length) return;

            if (Interlocked.CompareExchange(ref inst._loggedLocalBackend, 2, 0) == 0)
            {
                inst._log?.LogInfo($"[Audio:VoiceCapture] 本地玩家麦克风已接入 WindowsAudioInPusher 原生 WASAPI 后端（{sampleRate}Hz, {channels}ch）。");
            }

            float[] fbuf = _pcmFloatScratch;
            if (fbuf == null || fbuf.Length < sampleCount)
            {
                fbuf = new float[Math.Max(sampleCount, 4096)];
                _pcmFloatScratch = fbuf;
            }
            for (int i = 0; i < sampleCount; i++)
            {
                fbuf[i] = samples[i] * (1f / 32768f);
            }
            inst.HandlePhotonLocalMicFrames(fbuf, channels, sampleRate, sampleCount);
        }

        private void HandlePhotonLocalMicFrames(float[] fbuf, int channels, int sampleRate, int sampleCount)
        {
            if (_pushToWakeHeld)
            {
                if (!_unityMicActive)
                {
                    _pttRecorder.PushFrames(fbuf, channels, sampleRate, sampleCount, fromUnityMic: false, _completedQueue);
                }
                return;
            }

            if (_pttPreRollArmed)
            {
                _pttRecorder.FeedPreRollFromPhoton(fbuf, channels, sampleRate, sampleCount);
            }

            if (_captureActive && _localCaptureAllowed)
            {
                _localTrack.PushInterleavedFrames(fbuf, channels, sampleRate, 1.0f, _completedQueue, sampleCount);
            }
        }

        /// <summary>
        /// 由 Harmony Postfix（CharacterVoiceHandler.OnAudioFilterRead）在 Unity 音频线程调用：
        /// 天然按 CharacterVoiceHandler 隔离每位联机队友的独立音轨，零串音、零 Unity API 调用。
        /// </summary>
        internal static void OnRemoteVoiceFilterRead(CharacterVoiceHandler handler, float[] data, int channels)
        {
            GameVoiceCapture inst = ActiveInstance;
            if (inst == null || handler == null || !inst._captureActive || !inst._remoteCaptureAllowed) return;
            if (!inst._remoteTracks.TryGetValue(handler, out SpeakerTrackVad track) || !track.Enabled) return;

            float falloff = track.Falloff;
            if (falloff < MinAudibleFalloff) return;
            float invFalloff = falloff >= 0.18f ? Math.Min(3.8f, 1.0f / falloff) : 3.8f;
            track.PushInterleavedFrames(data, channels, track.InputSampleRate, invFalloff, inst._completedQueue);
        }

        private void RefreshSpeakerTracksOnMainThread()
        {
            bool cfgEnabled = _config != null && _config.EnableVoiceCapture.Value;
            bool bridgeOnline = _isBridgeConnectedFn != null && _isBridgeConnectedFn();
            int roomPlayers = CompanionBalancePolicy.DetectRoomPlayerCount();
            bool isMultiplayer = roomPlayers > 1;
            Character local = StateSampler.TryGetLocalCharacter();
            RefreshLocalSpeakerIdentity();

            KeyCode ptwKey = _config != null ? InputKeyHelper.ParseKey(_config.VoicePushToWakeKey.Value, KeyCode.None) : KeyCode.None;
            string ptwLabel = ptwKey == KeyCode.None ? Loc.T("关", "Off") : InputKeyHelper.FormatKeyName(ptwKey);

            if (!cfgEnabled)
            {
                SetInactiveState(Loc.T("已关闭", "Disabled"));
                return;
            }
            if (!bridgeOnline)
            {
                SetInactiveState(Loc.T("等待桥接连接", "Waiting for bridge"));
                return;
            }
            if (!isMultiplayer)
            {
                SetPassiveMultiplayerInactive(
                    _pushToWakeHeld
                        ? Loc.F("按键通话中 ({0})", "Push-to-Talk ({0})", ptwLabel)
                        : (ptwKey != KeyCode.None
                            ? Loc.F("单人待机 · 按住 {0} 通话", "Solo · Hold {0} to talk", ptwLabel)
                            : Loc.T("单人待机", "Solo standby")));
                return;
            }
            if (local == null)
            {
                SetPassiveMultiplayerInactive(
                    _pushToWakeHeld
                        ? Loc.F("按键通话中 ({0})", "Push-to-Talk ({0})", ptwLabel)
                        : Loc.T("等待进入场景", "Waiting for scene"));
                return;
            }

            string scope = CaptureScope;
            bool wantLocal = scope != "teammates";
            bool wantTeammates = scope != "player";
            _multiplayerReady = true;
            _wantLocalScope = wantLocal;

            // 1) 更新本地玩家后台音轨（尊重原版按键说话 transmitting 状态；按键通话期间不重复入后台轨）
            _localTrack.SpeakerRole = "player";
            _localTrack.SpeakerId = _resolvedLocalSpeakerId;
            _localTrack.SpeakerName = _resolvedLocalSpeakerName;
            _localTrack.DistanceMeters = 0f;
            _localTrack.Falloff = 1f;
            UpdateLocalTransmittingFast(local);

            // 2) 扫描联机队友 CharacterVoiceHandler：按 PEAK 原版衰减/静音与听距截断 + 40 人大房 Top-K 最近优先裁剪
            _remoteCaptureAllowed = wantTeammates;
            int outSampleRate = AudioSettings.outputSampleRate;
            if (outSampleRate < 8000 || outSampleRate > 192000) outSampleRate = 48000;

            float maxDist = _config != null ? Mathf.Clamp(_config.TeammateVoiceMaxDistance.Value, 0f, 200f) : 50f;
            int maxTracks = _config != null ? Mathf.Clamp(_config.MaxActiveTeammateVoiceTracks.Value, 1, 12) : 6;
            bool isCinematic = IsPeakCinematicPlaying();
            Vector3 listenerPos = MainCamera.instance != null ? MainCamera.instance.transform.position : local.Center;

            _aliveHandlers.Clear();
            _selectedHandlers.Clear();
            _mutedHandlers.Clear();
            _remoteCandidates.Clear();
            int totalRemoteTeammates = 0;

            if (wantTeammates && Character.AllCharacters != null)
            {
                for (int i = 0; i < Character.AllCharacters.Count; i++)
                {
                    Character c = Character.AllCharacters[i];
                    if (c == null || c.IsLocal || c.isBot || c.isScoutmaster) continue;
                    CharacterVoiceHandler vh = c.refs != null ? c.refs.voice : null;
                    if (vh == null) continue;

                    totalRemoteTeammates++;
                    _aliveHandlers.Add(vh);

                    AudioSource src = ReadAudioSource(vh);
                    bool mutedOrSilent = !vh.isActiveAndEnabled || (src != null && (src.mute || src.volume <= 0.01f));
                    if (mutedOrSilent)
                    {
                        _mutedHandlers.Add(vh);
                        continue;
                    }

                    // 跟随 PEAK 原版 CharacterVoiceTransformProvider.GetVoicePosition 同步后的真实声源位置（自动兼容幽灵形态）
                    Vector3 voicePos = vh.transform != null ? vh.transform.position : c.Center;
                    float dist = Vector3.Distance(listenerPos, voicePos);
                    float rawFalloff = isCinematic ? 1f : ReadFloatField(vh, VoiceFalloffField, -1f);
                    if (rawFalloff < 0f)
                    {
                        rawFalloff = ComputeVanillaVoiceFalloff(dist);
                    }

                    bool wasInSpeech = _remoteTracks.TryGetValue(vh, out SpeakerTrackVad existingTrack) && existingTrack.IsInSpeech;
                    float effectiveMaxDist = maxDist > 0.5f
                        ? (wasInSpeech ? maxDist + ActiveSpeechDistanceHysteresisMeters : maxDist)
                        : 0f;
                    bool withinRange = isCinematic ||
                        ((effectiveMaxDist <= 0f || dist <= effectiveMaxDist) && rawFalloff >= MinAudibleFalloff);
                    if (!withinRange) continue;

                    // 正在说话的队友在排序时给予 3m 迟滞优先权，避免刚好卡在 Top-K 边界时切段
                    float sortScore = wasInSpeech ? Math.Max(0f, dist - ActiveSpeechDistanceHysteresisMeters) : dist;
                    _remoteCandidates.Add(new RemoteTrackCandidate(vh, c, dist, sortScore, rawFalloff));
                }

                if (_remoteCandidates.Count > 1)
                {
                    _remoteCandidates.Sort((a, b) => a.SortScoreMeters.CompareTo(b.SortScoreMeters));
                }

                int take = Math.Min(maxTracks, _remoteCandidates.Count);
                for (int i = 0; i < take; i++)
                {
                    RemoteTrackCandidate cand = _remoteCandidates[i];
                    _selectedHandlers.Add(cand.Handler);
                    SpeakerTrackVad track = _remoteTracks.GetOrAdd(cand.Handler, _ => new SpeakerTrackVad());

                    int actorNr = cand.Character.photonView != null ? cand.Character.photonView.OwnerActorNr : cand.Character.GetInstanceID();
                    string cname = !string.IsNullOrWhiteSpace(cand.Character.characterName)
                        ? cand.Character.characterName.Trim()
                        : $"队友#{actorNr}";

                    track.SpeakerRole = "teammate";
                    track.SpeakerId = $"actor:{actorNr}";
                    track.SpeakerName = cname;
                    track.DistanceMeters = cand.DistanceMeters;
                    track.Falloff = cand.Falloff;
                    track.InputSampleRate = outSampleRate;
                    track.Enabled = true;
                }
            }

            foreach (var kv in _remoteTracks)
            {
                if (!_aliveHandlers.Contains(kv.Key))
                {
                    kv.Value.Enabled = false;
                    kv.Value.ForceFlushOrReset(emitIfValid: true, _completedQueue);
                    _remoteTracks.TryRemove(kv.Key, out _);
                }
                else if (!_selectedHandlers.Contains(kv.Key))
                {
                    if (kv.Value.Enabled)
                    {
                        kv.Value.Enabled = false;
                        kv.Value.ForceFlushOrReset(emitIfValid: !_mutedHandlers.Contains(kv.Key), _completedQueue);
                    }
                }
            }

            int enabledRemote = CountEnabledRemoteTracks();
            _enabledRemoteCount = enabledRemote;
            _captureActive = _localCaptureAllowed || (_remoteCaptureAllowed && enabledRemote > 0);
            if (!_wasCaptureActive && _captureActive)
            {
                _wasCaptureActive = true;
                string rangeDesc = maxDist > 0.5f ? $"<={Mathf.RoundToInt(maxDist)}m" : "vanilla_falloff";
                _log?.LogInfo($"[Audio:VoiceCapture] 已进入多人房间（{roomPlayers}人），启动按人分轨 STT 采集（本地={_localCaptureAllowed}，活跃队友轨={enabledRemote}/{totalRemoteTeammates}，上限={maxTracks}，听距={rangeDesc}）。");
            }
            string rangeTag = maxDist > 0.5f ? $"<={Mathf.RoundToInt(maxDist)}m" : Loc.T("原版衰减", "vanilla");
            string remoteTag = totalRemoteTeammates > enabledRemote
                ? $"{enabledRemote}/{totalRemoteTeammates} ({rangeTag})"
                : $"{enabledRemote} ({rangeTag})";
            _statusSummary = Loc.F(
                "采集中 | {0}人 | 本机 {1} | 队友 {2}",
                "Active | {0}p | Local {1} | Allies {2}",
                roomPlayers,
                _pushToWakeHeld
                    ? Loc.T("按键通话中", "PTT")
                    : (_localCaptureAllowed ? Loc.T("开", "ON") : Loc.T("静音/PTT", "Mute/PTT")),
                remoteTag);
        }

        private void UpdateLocalTransmittingFast(Character local)
        {
            bool localTransmitting = local != null && ResolveLocalTransmitting(local);
            bool prevLocalEnabled = _localTrack.Enabled;
            // 按键通话期间由 _pttRecorder 独占本地人声，后台 _localTrack 暂停以避免重复转写同一句话
            bool nextEnabled = _multiplayerReady && _wantLocalScope && localTransmitting && !_pushToWakeHeld;
            _localTrack.Enabled = nextEnabled;
            _localCaptureAllowed = nextEnabled;
            _captureActive = _multiplayerReady && (_localCaptureAllowed || (_remoteCaptureAllowed && _enabledRemoteCount > 0));

            if (prevLocalEnabled && !nextEnabled && !_pushToWakeHeld && _localTrack.IsInSpeech)
            {
                _localTrack.ForceFlushOrReset(emitIfValid: true, _completedQueue);
            }
        }

        private void SetPassiveMultiplayerInactive(string reason)
        {
            if (_wasCaptureActive)
            {
                _wasCaptureActive = false;
                _localTrack.Enabled = false;
                _localTrack.ForceFlushOrReset(emitIfValid: false, _completedQueue);
                foreach (var kv in _remoteTracks)
                {
                    kv.Value.Enabled = false;
                    kv.Value.ForceFlushOrReset(emitIfValid: false, _completedQueue);
                }
            }
            _multiplayerReady = false;
            _wantLocalScope = false;
            _captureActive = false;
            _localCaptureAllowed = false;
            _remoteCaptureAllowed = false;
            _statusSummary = reason;
        }

        private void SetInactiveState(string reason)
        {
            if (_pushToWakeHeld)
            {
                CancelActivePtt("inactive", notifyBridge: false);
            }
            SetPassiveMultiplayerInactive(reason);
        }

        private static bool ResolveLocalTransmitting(Character local)
        {
            try
            {
                CharacterVoiceHandler vh = local?.refs?.voice;
                if (vh == null) return true;

                bool sawAnyFlag = false;
                if (VoiceTransmittingField != null && VoiceTransmittingField.GetValue(vh) is bool tx)
                {
                    sawAnyFlag = true;
                    if (tx) return true;
                }
                if (VoiceCurrentlyTransmittingField != null && VoiceCurrentlyTransmittingField.GetValue(vh) is bool curTx)
                {
                    sawAnyFlag = true;
                    if (curTx) return true;
                }
                if (VoiceRecorderField != null)
                {
                    object rec = VoiceRecorderField.GetValue(vh);
                    if (rec != null)
                    {
                        if (!_recorderPropChecked)
                        {
                            _recorderPropChecked = true;
                            _recorderTransmitEnabledProp = rec.GetType().GetProperty("TransmitEnabled", BindingFlags.Instance | BindingFlags.Public);
                        }
                        if (_recorderTransmitEnabledProp != null && _recorderTransmitEnabledProp.GetValue(rec) is bool recTx)
                        {
                            sawAnyFlag = true;
                            if (recTx) return true;
                        }
                    }
                }
                return !sawAnyFlag;
            }
            catch { }
            return true;
        }

        private static float ReadFloatField(object obj, FieldInfo fi, float fallback)
        {
            try
            {
                if (obj != null && fi != null && fi.GetValue(obj) is float v) return v;
            }
            catch { }
            return fallback;
        }

        private static AudioSource ReadAudioSource(CharacterVoiceHandler vh)
        {
            if (vh == null) return null;
            try
            {
                if (VoiceAudioSourceField != null && VoiceAudioSourceField.GetValue(vh) is AudioSource src && src != null)
                    return src;
                if (VoiceAudioSourceProp != null && VoiceAudioSourceProp.GetValue(vh) is AudioSource psrc && psrc != null)
                    return psrc;
            }
            catch { }
            return null;
        }

        private static float ComputeVanillaVoiceFalloff(float distMeters)
        {
            // 与 PEAK 原版 CharacterVoiceHandler.Update() 保持逐项一致
            float t = Mathf.InverseLerp(10f, 1000f, distMeters);
            return Mathf.Clamp01(1f - Mathf.Log(Mathf.Lerp(1f, 10f, t)));
        }

        private static bool IsPeakCinematicPlaying()
        {
            try
            {
                if (!_peakHandlerChecked)
                {
                    _peakHandlerChecked = true;
                    Type phType = typeof(Character).Assembly.GetType("PeakHandler");
                    if (phType != null)
                    {
                        _peakHandlerCinematicField = phType.GetField("isPlayingCinematic", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        Type baseType = phType.BaseType;
                        while (baseType != null && _peakHandlerInstanceProp == null)
                        {
                            _peakHandlerInstanceProp = baseType.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                            baseType = baseType.BaseType;
                        }
                    }
                }
                if (_peakHandlerInstanceProp == null || _peakHandlerCinematicField == null) return false;
                object inst = _peakHandlerInstanceProp.GetValue(null);
                if (inst == null || (inst is UnityEngine.Object uo && uo == null)) return false;
                return _peakHandlerCinematicField.GetValue(inst) is bool b && b;
            }
            catch
            {
                return false;
            }
        }

        private int CountEnabledRemoteTracks()
        {
            int n = 0;
            foreach (var kv in _remoteTracks)
            {
                if (kv.Value != null && kv.Value.Enabled) n++;
            }
            return n;
        }

        private static byte[] EncodePcm16MonoWav(List<float> samples, int count, float gain, int sampleRate)
        {
            int dataBytes = count * 2;
            byte[] wav = new byte[44 + dataBytes];

            // RIFF header
            wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
            WriteInt32LE(wav, 4, 36 + dataBytes);
            wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';

            // fmt chunk
            wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
            WriteInt32LE(wav, 16, 16);
            WriteInt16LE(wav, 20, 1);              // PCM
            WriteInt16LE(wav, 22, 1);              // Mono
            WriteInt32LE(wav, 24, sampleRate);
            WriteInt32LE(wav, 28, sampleRate * 2); // ByteRate
            WriteInt16LE(wav, 32, 2);              // BlockAlign
            WriteInt16LE(wav, 34, 16);             // BitsPerSample

            // data chunk
            wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
            WriteInt32LE(wav, 40, dataBytes);

            int offset = 44;
            for (int i = 0; i < count; i++)
            {
                float s = samples[i] * gain;
                if (s > 1f) s = 1f;
                else if (s < -1f) s = -1f;
                short pcm = (short)Math.Round(s * 32767f);
                wav[offset++] = (byte)(pcm & 0xFF);
                wav[offset++] = (byte)((pcm >> 8) & 0xFF);
            }

            return wav;
        }

        private static void WriteInt32LE(byte[] buf, int pos, int val)
        {
            buf[pos] = (byte)(val & 0xFF);
            buf[pos + 1] = (byte)((val >> 8) & 0xFF);
            buf[pos + 2] = (byte)((val >> 16) & 0xFF);
            buf[pos + 3] = (byte)((val >> 24) & 0xFF);
        }

        private static void WriteInt16LE(byte[] buf, int pos, short val)
        {
            buf[pos] = (byte)(val & 0xFF);
            buf[pos + 1] = (byte)((val >> 8) & 0xFF);
        }
    }
}
