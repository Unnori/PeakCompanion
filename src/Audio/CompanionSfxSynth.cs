using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Audio;
using Zorro.Core;

namespace PeakCompanion.Audio
{
    /// <summary>
    /// 伴侣 3D 场景化音效播放器（100% 复用《PEAK》原生 SFX_Player 对象池与原生 SFX_Instance 拟音资产）：
    /// - 彻底移除历史遗留的 48kHz 正弦波/三和弦程序合成器与每伴侣 4 个手工 AudioSource；
    /// - 直接调度游戏内原生 SFX_Instance（PointPing / NicksButtonSFX / SettingsUICell / Campfire 等）经由
    ///   SFX_Player.instance.PlaySFX(...) 播放，天然融入《PEAK》原版混音器与有机拟音声场；
    /// - 保留玩家向 assets/talk/*.wav 放入自定义短语音采样的可选扩展（未放入时 0 额外 AudioSource 开销）。
    /// </summary>
    public sealed class CompanionSfxSynth : MonoBehaviour
    {
        private static SFX_Instance _nativeClickSfx;
        private static SFX_Instance _nativeHoverSfx;
        private static SFX_Instance _nativePingSfx;
        private static SFX_Instance _nativeFadeInSfx;
        private static SFX_Instance _nativeSqueakSfx;
        private static SFX_Instance _nativeMoraleSfx;
        private static SFX_Instance _nativeCampfireStartSfx;
        private static float _nextBankScanAt = -99f;

        private AudioSource _customTalkSource;
        private ManualLogSource _log;
        private readonly List<AudioClip> _customTalkClips = new List<AudioClip>();
        private bool _enabled = true;
        private float _volume = 0.72f;
        private float _lastBlipTime = -99f;

        public void Initialize(string pluginDir, bool enabled, float volume, ManualLogSource log)
        {
            _log = log;
            _enabled = enabled;
            _volume = Mathf.Clamp01(volume);

            TryLoadCustomTalkClips(pluginDir);
            EnsureNativeBankResolved(force: false);
        }

        public void ApplySettings(bool enabled, float volume)
        {
            _enabled = enabled;
            _volume = Mathf.Clamp01(volume);
            if (_customTalkSource != null)
            {
                _customTalkSource.volume = Mathf.Clamp01(_volume * 0.42f);
                TryBindGameMixer(_customTalkSource);
            }
        }

        public void PlayBubblePop()
        {
            if (!_enabled) return;
            EnsureNativeBankResolved(force: false);
            SFX_Instance sfx = _nativeClickSfx ?? _nativePingSfx ?? _nativeFadeInSfx ?? _nativeHoverSfx;
            if (PlayNativeSfx(sfx, transform.position, transform, volumeScale: 0.42f, pitch: 1.08f, pitchVar: 0.04f, spatialBlend: 0.65f))
            {
                _lastBlipTime = Time.unscaledTime;
            }
        }

        public void PlayPttStartCue()
        {
            if (!_enabled) return;
            EnsureNativeBankResolved(force: false);
            SFX_Instance sfx = _nativeClickSfx ?? _nativePingSfx ?? _nativeFadeInSfx;
            PlayNativeSfx(sfx, transform.position, null, volumeScale: 0.46f, pitch: 1.18f, pitchVar: 0.01f, spatialBlend: 0f);
        }

        public void PlayPttEndCue()
        {
            if (!_enabled) return;
            EnsureNativeBankResolved(force: false);
            SFX_Instance sfx = _nativeHoverSfx ?? _nativeClickSfx ?? _nativePingSfx;
            PlayNativeSfx(sfx, transform.position, null, volumeScale: 0.40f, pitch: 0.96f, pitchVar: 0.01f, spatialBlend: 0f);
        }

        public void PlayPttCancelCue()
        {
            if (!_enabled) return;
            EnsureNativeBankResolved(force: false);
            SFX_Instance sfx = _nativeHoverSfx ?? _nativeClickSfx ?? _nativeFadeInSfx;
            PlayNativeSfx(sfx, transform.position, null, volumeScale: 0.34f, pitch: 0.78f, pitchVar: 0.01f, spatialBlend: 0f);
        }

        /// <summary>
        /// 逐字气泡打字音：优先播放用户自定义 assets/talk/*.wav；默认直接调度原版轻柔 UI/拟音 SFX_Instance，零正弦蜂鸣。
        /// </summary>
        public void PlayCharacterBlip(char ch, string expression)
        {
            if (!_enabled) return;
            if (char.IsWhiteSpace(ch) || char.IsPunctuation(ch) || char.IsSymbol(ch))
                return;

            float now = Time.unscaledTime;
            if (now - _lastBlipTime < 0.095f) return;
            _lastBlipTime = now;

            float exprPitch = 1.0f;
            string norm = (expression ?? string.Empty).Trim().ToLowerInvariant();
            if (norm == "happy" || norm == "excited" || norm == "cheer") exprPitch = 1.07f;
            else if (norm == "surprised") exprPitch = 1.12f;
            else if (norm == "worried" || norm == "nervous" || norm == "sad") exprPitch = 0.92f;
            else if (norm == "angry" || norm == "mad" || norm == "annoyed") exprPitch = 0.87f;
            else if (norm == "thinking" || norm == "scout") exprPitch = 0.97f;

            if (_customTalkClips.Count > 0)
            {
                AudioSource src = EnsureCustomTalkSource();
                if (src == null || src.isPlaying) return;
                TryBindGameMixer(src);
                src.clip = _customTalkClips[Math.Abs((int)ch) % _customTalkClips.Count];
                src.pitch = exprPitch * UnityEngine.Random.Range(0.98f, 1.02f);
                src.volume = Mathf.Clamp01(_volume * 0.42f);
                src.Play();
                return;
            }

            EnsureNativeBankResolved(force: false);
            SFX_Instance blipSfx = _nativeHoverSfx ?? _nativeFadeInSfx ?? _nativeClickSfx ?? _nativeSqueakSfx;
            float charOffset = 0.94f + (Math.Abs((int)ch) % 7) * 0.025f;
            PlayNativeSfx(blipSfx, transform.position, transform, volumeScale: 0.20f, pitch: exprPitch * charOffset, pitchVar: 0.02f, spatialBlend: 0.75f);
        }

        public void PlaySacrificeGather()
        {
            if (!_enabled) return;
            EnsureNativeBankResolved(force: false);
            SFX_Instance sfx = _nativeCampfireStartSfx ?? _nativeMoraleSfx ?? _nativePingSfx ?? _nativeFadeInSfx;
            PlayNativeSfx(sfx, transform.position, transform, volumeScale: 0.68f, pitch: 0.92f, pitchVar: 0.02f, spatialBlend: 0.45f);
        }

        public void PlaySacrificeReviveChord()
        {
            if (!_enabled) return;
            EnsureNativeBankResolved(force: false);
            SFX_Instance sfx = _nativeMoraleSfx ?? _nativeCampfireStartSfx ?? _nativePingSfx ?? _nativeClickSfx;
            PlayNativeSfx(sfx, transform.position, transform, volumeScale: 0.78f, pitch: 1.04f, pitchVar: 0.02f, spatialBlend: 0.30f);
        }

        public void PlayReunionChime()
        {
            if (!_enabled) return;
            EnsureNativeBankResolved(force: false);
            SFX_Instance sfx = _nativeMoraleSfx ?? _nativePingSfx ?? _nativeFadeInSfx ?? _nativeClickSfx;
            PlayNativeSfx(sfx, transform.position, transform, volumeScale: 0.62f, pitch: 1.12f, pitchVar: 0.02f, spatialBlend: 0.50f);
        }

        private bool PlayNativeSfx(
            SFX_Instance sfx,
            Vector3 position,
            Transform follow,
            float volumeScale,
            float pitch,
            float pitchVar,
            float spatialBlend)
        {
            if (sfx == null || SFX_Player.instance == null) return false;
            try
            {
                SFX_Settings baseSet = sfx.settings;
                var ov = new SFX_Settings
                {
                    volume = baseSet != null ? Mathf.Clamp(baseSet.volume, 0.25f, 1f) : 0.8f,
                    volume_Variation = 0.04f,
                    pitch = Mathf.Clamp(pitch, 0.55f, 1.65f),
                    pitch_Variation = Mathf.Clamp(pitchVar, 0f, 0.12f),
                    spatialBlend = Mathf.Clamp01(spatialBlend),
                    dopplerLevel = 0f,
                    range = baseSet != null && baseSet.range > 4f ? baseSet.range : 22f,
                    cooldown = 0f
                };
                SFX_Player.instance.PlaySFX(sfx, position, follow, ov, Mathf.Clamp01(_volume * volumeScale), false);
                return true;
            }
            catch
            {
                try
                {
                    sfx.Play(position, follow);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        private static bool HasMinimumNativeBank =>
            _nativeClickSfx != null && _nativeHoverSfx != null && _nativePingSfx != null && _nativeMoraleSfx != null;

        private static void EnsureNativeBankResolved(bool force)
        {
            if (!force && HasMinimumNativeBank) return;
            float now = Time.unscaledTime;
            if (!force && now < _nextBankScanAt) return;
            _nextBankScanAt = now + 4.0f;

            // 1) 从场景/预制体中的原版组件直接提取真实 SFX_Instance 引用
            try
            {
                if (_nativeClickSfx == null || _nativeHoverSfx == null)
                {
                    var btns = Resources.FindObjectsOfTypeAll<NicksButtonSFX>();
                    for (int i = 0; i < btns.Length; i++)
                    {
                        if (btns[i] == null) continue;
                        if (_nativeClickSfx == null && IsPlayableSfx(btns[i].sfxClick)) _nativeClickSfx = btns[i].sfxClick;
                        if (_nativeHoverSfx == null && IsPlayableSfx(btns[i].sfxHover)) _nativeHoverSfx = btns[i].sfxHover;
                        if (_nativeClickSfx != null && _nativeHoverSfx != null) break;
                    }
                }
            }
            catch { }

            try
            {
                if (_nativeFadeInSfx == null)
                {
                    var cells = Resources.FindObjectsOfTypeAll<SettingsUICell>();
                    for (int i = 0; i < cells.Length; i++)
                    {
                        if (cells[i] != null && IsPlayableSfx(cells[i].fadeInSFX))
                        {
                            _nativeFadeInSfx = cells[i].fadeInSFX;
                            break;
                        }
                    }
                }
            }
            catch { }

            try
            {
                if (_nativePingSfx == null)
                {
                    var pings = Resources.FindObjectsOfTypeAll<PointPing>();
                    for (int i = 0; i < pings.Length; i++)
                    {
                        if (pings[i] != null && IsPlayableSfx(pings[i].pingSound))
                        {
                            _nativePingSfx = pings[i].pingSound;
                            break;
                        }
                    }
                }
            }
            catch { }

            try
            {
                if (_nativeMoraleSfx == null || _nativeCampfireStartSfx == null)
                {
                    var fires = Resources.FindObjectsOfTypeAll<Campfire>();
                    for (int i = 0; i < fires.Length; i++)
                    {
                        Campfire cf = fires[i];
                        if (cf == null) continue;
                        if (_nativeMoraleSfx == null && cf.moraleBoost != null)
                        {
                            for (int k = 0; k < cf.moraleBoost.Length; k++)
                            {
                                if (IsPlayableSfx(cf.moraleBoost[k])) { _nativeMoraleSfx = cf.moraleBoost[k]; break; }
                            }
                        }
                        if (_nativeCampfireStartSfx == null && cf.fireStart != null)
                        {
                            for (int k = 0; k < cf.fireStart.Length; k++)
                            {
                                if (IsPlayableSfx(cf.fireStart[k])) { _nativeCampfireStartSfx = cf.fireStart[k]; break; }
                            }
                        }
                        if (_nativeMoraleSfx != null && _nativeCampfireStartSfx != null) break;
                    }
                }
            }
            catch { }

            try
            {
                if (_nativeSqueakSfx == null)
                {
                    var bongs = Resources.FindObjectsOfTypeAll<Action_AskBingBong>();
                    for (int i = 0; i < bongs.Length; i++)
                    {
                        if (bongs[i] != null && IsPlayableSfx(bongs[i].squeak))
                        {
                            _nativeSqueakSfx = bongs[i].squeak;
                            break;
                        }
                    }
                }
            }
            catch { }

            // 2) 轻量名称兜底：若某个组件在当前场景尚未实例化，从已加载的原生 SFX_Instance 资产里按名补齐
            if (!HasMinimumNativeBank)
            {
                try
                {
                    var allSfx = Resources.FindObjectsOfTypeAll<SFX_Instance>();
                    for (int i = 0; i < allSfx.Length; i++)
                    {
                        SFX_Instance s = allSfx[i];
                        if (!IsPlayableSfx(s)) continue;
                        string n = (s.name ?? string.Empty).ToLowerInvariant();
                        if (_nativeClickSfx == null && (n.Contains("click") || n.Contains("select") || n.Contains("pop")))
                            _nativeClickSfx = s;
                        if (_nativeHoverSfx == null && (n.Contains("hover") || n.Contains("tick") || n.Contains("tap")))
                            _nativeHoverSfx = s;
                        if (_nativePingSfx == null && n.Contains("ping"))
                            _nativePingSfx = s;
                        if (_nativeMoraleSfx == null && (n.Contains("morale") || n.Contains("chime") || n.Contains("revive")))
                            _nativeMoraleSfx = s;
                    }
                }
                catch { }
            }
        }

        private static bool IsPlayableSfx(SFX_Instance sfx)
        {
            if (sfx == null || sfx.clips == null || sfx.clips.Length == 0) return false;
            for (int i = 0; i < sfx.clips.Length; i++)
            {
                if (sfx.clips[i] != null) return true;
            }
            return false;
        }

        public static AudioMixerGroup ResolveGameMixerGroup()
        {
            try
            {
                if (SFX_Player.instance != null && SFX_Player.instance.defaultMixerGroup != null)
                    return SFX_Player.instance.defaultMixerGroup;
            }
            catch { }

            try
            {
                StaticReferences sr = SingletonAsset<StaticReferences>.Instance;
                if (sr != null && sr.masterMixerGroup != null)
                    return sr.masterMixerGroup;
            }
            catch { }

            return null;
        }

        public static void ConfigureSpatialGameSource(AudioSource src, float volume)
        {
            if (src == null) return;
            src.playOnAwake = false;
            src.loop = false;
            src.spatialBlend = 0.82f;
            src.rolloffMode = AudioRolloffMode.Logarithmic;
            src.minDistance = 1.5f;
            src.maxDistance = 22.0f;
            src.dopplerLevel = 0.0f;
            src.reverbZoneMix = 0.42f;
            src.spread = 50f;
            src.volume = Mathf.Clamp01(volume);
            TryBindGameMixer(src);
        }

        public static void TryBindGameMixer(AudioSource src)
        {
            if (src == null || src.outputAudioMixerGroup != null) return;
            AudioMixerGroup grp = ResolveGameMixerGroup();
            if (grp != null)
            {
                src.outputAudioMixerGroup = grp;
            }
        }

        private AudioSource EnsureCustomTalkSource()
        {
            if (_customTalkSource != null) return _customTalkSource;
            var go = new GameObject("CompanionCustomTalkSource");
            go.transform.SetParent(transform, false);
            go.transform.localPosition = Vector3.zero;
            _customTalkSource = go.AddComponent<AudioSource>();
            ConfigureSpatialGameSource(_customTalkSource, _volume * 0.42f);
            return _customTalkSource;
        }

        private void TryLoadCustomTalkClips(string pluginDir)
        {
            if (string.IsNullOrWhiteSpace(pluginDir)) return;
            string talkDir = Path.Combine(pluginDir, "assets", "talk");
            if (!Directory.Exists(talkDir)) return;

            try
            {
                string[] files = Directory.GetFiles(talkDir, "*.wav");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < files.Length && _customTalkClips.Count < 16; i++)
                {
                    byte[] bytes = File.ReadAllBytes(files[i]);
                    if (CompanionVoiceOutput.TryDecodePcm16Wav(bytes, out float[] samples, out int ch, out int sr, out _))
                    {
                        int frames = samples.Length / ch;
                        if (frames <= 0 || frames > sr * 2) continue;
                        ApplyEdgeDeClick(samples, ch, sr);
                        AudioClip clip = AudioClip.Create("TalkBlip_" + Path.GetFileNameWithoutExtension(files[i]), frames, ch, sr, false);
                        clip.SetData(samples, 0);
                        _customTalkClips.Add(clip);
                    }
                }
                if (_customTalkClips.Count > 0)
                {
                    _log?.LogInfo($"[Audio] 已从 assets/talk/ 加载 {_customTalkClips.Count} 个自定义气泡语音采样。");
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Audio] 加载自定义气泡音效跳过: {ex.Message}");
            }
        }

        private static void ApplyEdgeDeClick(float[] samples, int channels, int sampleRate)
        {
            int frames = samples.Length / Math.Max(1, channels);
            int fadeFrames = Math.Min(frames / 4, Math.Max(16, (int)(sampleRate * 0.004f)));
            for (int f = 0; f < fadeFrames; f++)
            {
                float k = 0.5f * (1f - Mathf.Cos(Mathf.PI * f / fadeFrames));
                for (int c = 0; c < channels; c++)
                {
                    samples[f * channels + c] *= k;
                    samples[(frames - 1 - f) * channels + c] *= k;
                }
            }
        }

        private void OnDestroy()
        {
            for (int i = 0; i < _customTalkClips.Count; i++)
            {
                if (_customTalkClips[i] != null) UnityEngine.Object.Destroy(_customTalkClips[i]);
            }
            _customTalkClips.Clear();
        }
    }
}
