using System;
using BepInEx.Logging;
using UnityEngine;

namespace PeakCompanion.Audio
{
    /// <summary>
    /// 伴侣头顶独立 3D 发声通道（完全独立于玩家的 Photon Voice Recorder，绝不抢占玩家麦克风）。
    /// v0.1 已完整挂载 3D AudioSource 与 16-bit PCM WAV 解码播放入口，供 v0.2 TTS 与联机队友端同步播放直接接入。
    /// </summary>
    public sealed class CompanionVoiceOutput : MonoBehaviour
    {
        private AudioSource _source;
        private AudioClip _activeClip;
        private ManualLogSource _log;
        private bool _enabled = true;
        private float _volume = 0.85f;
        private float _suppressBlipsUntil;

        public bool IsPlaying => _source != null && _source.isPlaying;
        public bool ShouldSuppressBubbleBlips => IsPlaying || Time.unscaledTime < _suppressBlipsUntil;

        public void NotifyVoiceIncoming(float graceSec = 2.5f)
        {
            if (!_enabled) return;
            _suppressBlipsUntil = Mathf.Max(_suppressBlipsUntil, Time.unscaledTime + Mathf.Clamp(graceSec, 0.3f, 8.0f));
        }

        public void Initialize(bool enabled, float volume, ManualLogSource log)
        {
            _enabled = enabled;
            _volume = Mathf.Clamp01(volume);
            _log = log;

            _source = gameObject.GetComponent<AudioSource>();
            if (_source == null)
                _source = gameObject.AddComponent<AudioSource>();

            CompanionSfxSynth.ConfigureSpatialGameSource(_source, _volume);
            // 伴侣人声 TTS 通道设为 Unity 最高声道优先级 (0)，防止联机风声/脚步/绳索/环境音效过多时被引擎虚拟化静默截断！
            _source.priority = 0;
        }

        public void ApplySettings(bool enabled, float volume)
        {
            _enabled = enabled;
            _volume = Mathf.Clamp01(volume);
            if (_source != null)
            {
                _source.volume = _volume;
                CompanionSfxSynth.TryBindGameMixer(_source);
                if (!_enabled && _source.isPlaying)
                {
                    _source.Stop();
                }
            }
        }

        public bool TryPlayWavBase64(string wavBase64, float? volumeOverride, out string error)
        {
            error = null;
            if (!_enabled)
            {
                error = "游戏内独立语音输出已在配置中禁用。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(wavBase64))
            {
                error = "audioWavBase64 为空。";
                return false;
            }

            try
            {
                byte[] bytes = Convert.FromBase64String(wavBase64);
                return TryPlayWavBytes(bytes, volumeOverride, out error);
            }
            catch (Exception ex)
            {
                error = $"Base64 解码失败: {ex.Message}";
                return false;
            }
        }

        public bool TryPlayWavBytes(byte[] wavBytes, float? volumeOverride, out string error)
        {
            error = null;
            if (!_enabled || _source == null)
            {
                error = "游戏内语音 AudioSource 未就绪或已禁用。";
                return false;
            }

            if (!TryDecodePcm16Wav(wavBytes, out float[] samples, out int channels, out int sampleRate, out error))
            {
                return false;
            }

            return TryPlayPcmSamples(samples, channels, sampleRate, volumeOverride, out error);
        }

        public bool TryPlayPcmSamples(float[] samples, int channels, int sampleRate, float? volumeOverride, out string error)
        {
            error = null;
            if (!_enabled || _source == null)
            {
                error = "游戏内语音 AudioSource 未就绪或已禁用。";
                return false;
            }
            if (samples == null || samples.Length == 0 || channels <= 0 || sampleRate <= 0)
            {
                error = "PCM 音频样本为空或参数无效。";
                return false;
            }

            try
            {
                StopAndReleaseClip("new_clip");
                // 在末尾追加 60ms 极短静音尾垫，防止 Unity AudioSource 播放结束或重采样边界硬切最后半个音节
                int tailFrames = Mathf.Clamp(Mathf.RoundToInt(sampleRate * 0.06f), 0, sampleRate / 4);
                int srcFrameCount = samples.Length / channels;
                int paddedFrameCount = srcFrameCount + tailFrames;
                float[] paddedSamples = samples;
                if (tailFrames > 0)
                {
                    paddedSamples = new float[paddedFrameCount * channels];
                    Array.Copy(samples, 0, paddedSamples, 0, srcFrameCount * channels);
                }

                _activeClip = AudioClip.Create("PeakCompanionVoice", paddedFrameCount, channels, sampleRate, false);
                _activeClip.SetData(paddedSamples, 0);

                CompanionSfxSynth.TryBindGameMixer(_source);
                _source.priority = 0;
                _source.volume = volumeOverride.HasValue ? Mathf.Clamp01(volumeOverride.Value) : _volume;
                _source.clip = _activeClip;
                _source.Play();
                float clipSec = srcFrameCount / (float)sampleRate;
                _suppressBlipsUntil = Time.unscaledTime + Mathf.Clamp(clipSec + 0.45f, 0.5f, 35f);
                _log?.LogInfo($"[Audio:Voice] 播放伴侣语音（时长={clipSec:F2}s, {sampleRate}Hz, {channels}ch, src={gameObject.name}）");
                return true;
            }
            catch (Exception ex)
            {
                error = $"创建或播放游戏内语音 AudioClip 失败: {ex.Message}";
                _log?.LogWarning($"[Audio] {error}");
                return false;
            }
        }

        public void StopAndReleaseClip(string reason = null)
        {
            if (_source != null && _source.isPlaying)
            {
                float playedSec = _source.time;
                float totalSec = _activeClip != null ? _activeClip.length : 0f;
                if (totalSec > 0.25f && playedSec < totalSec - 0.15f)
                {
                    _log?.LogInfo($"[Audio:Voice] 中途停止伴侣语音（进度={playedSec:F2}s/{totalSec:F2}s, reason={reason ?? "unspecified"}, src={gameObject.name}）");
                }
                _source.Stop();
            }
            if (_source != null)
                _source.clip = null;
            if (_activeClip != null)
            {
                UnityEngine.Object.Destroy(_activeClip);
                _activeClip = null;
            }
        }

        private void OnDestroy()
        {
            StopAndReleaseClip();
        }

        /// <summary>
        /// 轻量级 RIFF/WAVE 解码器（兼容标准 16-bit PCM、32-bit IEEE Float、WAVE_FORMAT_EXTENSIBLE，
        /// 以及硅基流动 CosyVoice2 / 流式 TTS 常见的 0xFFFFFFFF 未知长度 data 块）。
        /// </summary>
        public static bool TryDecodePcm16Wav(byte[] wav, out float[] samples, out int channels, out int sampleRate, out string error)
        {
            samples = null;
            channels = 1;
            sampleRate = 16000;
            error = null;

            if (wav == null || wav.Length < 44)
            {
                error = "WAV 数据长度不足 44 字节。";
                return false;
            }

            if (wav[0] != 'R' || wav[1] != 'I' || wav[2] != 'F' || wav[3] != 'F' ||
                wav[8] != 'W' || wav[9] != 'A' || wav[10] != 'V' || wav[11] != 'E')
            {
                error = "不是有效的 RIFF/WAVE 头。";
                return false;
            }

            int pos = 12;
            int bitsPerSample = 16;
            ushort audioFormat = 1;
            int dataOffset = -1;
            int dataSize = 0;

            while (pos + 8 <= wav.Length)
            {
                string chunkId = System.Text.Encoding.ASCII.GetString(wav, pos, 4);
                uint rawChunkSize = BitConverter.ToUInt32(wav, pos + 4);
                pos += 8;

                if (chunkId == "data")
                {
                    dataOffset = pos;
                    int remaining = wav.Length - pos;
                    // 流式 TTS（如硅基流动 CosyVoice2 / OpenAI 流式 WAV）常把 data 块头写成 0xFFFFFFFF / 0x7FFFFFFF / 0，
                    // 或仅写入首片分块长度（后续紧跟剩余 PCM 而非合法 RIFF 元数据块），此时统一取全部剩余有效字节，防止音频中途被截断！
                    bool partialStreamingChunkHeader =
                        rawChunkSize > 0u &&
                        rawChunkSize < (uint)remaining &&
                        (remaining - (int)rawChunkSize) >= 16 &&
                        !LooksLikeKnownTrailingRiffChunk(wav, pos + (int)rawChunkSize);
                    if (rawChunkSize == 0u ||
                        rawChunkSize == 0xFFFFFFFFu ||
                        rawChunkSize >= 0x7FFFFF00u ||
                        rawChunkSize > (uint)remaining ||
                        partialStreamingChunkHeader)
                    {
                        dataSize = remaining;
                    }
                    else
                    {
                        dataSize = (int)rawChunkSize;
                    }
                    break;
                }

                if (rawChunkSize > (uint)(wav.Length - pos))
                {
                    break;
                }

                int chunkSize = (int)rawChunkSize;
                if (chunkId == "fmt " && chunkSize >= 16)
                {
                    audioFormat = BitConverter.ToUInt16(wav, pos);
                    channels = BitConverter.ToInt16(wav, pos + 2);
                    sampleRate = BitConverter.ToInt32(wav, pos + 4);
                    bitsPerSample = BitConverter.ToInt16(wav, pos + 14);
                    if (audioFormat == 0xFFFE && chunkSize >= 40)
                    {
                        // WAVE_FORMAT_EXTENSIBLE: SubFormat 前 2 字节即为真实格式码（1=PCM, 3=IEEE Float）
                        audioFormat = BitConverter.ToUInt16(wav, pos + 24);
                    }
                }

                pos += chunkSize + (chunkSize & 1);
            }

            bool isPcm16 = audioFormat == 1 && bitsPerSample == 16;
            bool isPcm8 = audioFormat == 1 && bitsPerSample == 8;
            bool isFloat32 = audioFormat == 3 && bitsPerSample == 32;
            if (!isPcm16 && !isPcm8 && !isFloat32)
            {
                error = $"不支持的 WAV 编码格式（format={audioFormat}, bits={bitsPerSample}）。";
                return false;
            }
            if (channels <= 0 || channels > 2 || sampleRate < 8000 || sampleRate > 96000)
            {
                error = $"无效采样参数（channels={channels}, sampleRate={sampleRate}）。";
                return false;
            }
            int bytesPerSample = bitsPerSample / 8;
            int blockAlign = Math.Max(1, channels * bytesPerSample);
            dataSize -= dataSize % blockAlign;
            if (dataOffset < 0 || dataSize < blockAlign)
            {
                error = "未找到 WAV data 块。";
                return false;
            }

            int sampleCount = dataSize / bytesPerSample;
            samples = new float[sampleCount];
            if (isPcm16)
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    short s = BitConverter.ToInt16(wav, dataOffset + i * 2);
                    samples[i] = s / 32768f;
                }
            }
            else if (isFloat32)
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    float f = BitConverter.ToSingle(wav, dataOffset + i * 4);
                    samples[i] = float.IsNaN(f) || float.IsInfinity(f) ? 0f : Mathf.Clamp(f, -1f, 1f);
                }
            }
            else // 8-bit unsigned PCM
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    samples[i] = (wav[dataOffset + i] - 128) / 128f;
                }
            }
            return true;
        }

        private static bool LooksLikeKnownTrailingRiffChunk(byte[] wav, int offset)
        {
            if (wav == null || offset < 0 || offset + 8 > wav.Length) return false;
            string tag = System.Text.Encoding.ASCII.GetString(wav, offset, 4);
            return tag == "LIST" || tag == "fact" || tag == "cue " || tag == "smpl" ||
                   tag == "JUNK" || tag == "id3 " || tag == "ID3 " || tag == "PEAK" ||
                   tag == "bext" || tag == "DISP" || tag == "inst" || tag == "plst" ||
                   tag == "labl" || tag == "note" || tag == "ltxt";
        }
    }
}
