using System;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using PeakCompanion.Audio;

namespace PeakCompanion.Patches
{
    /// <summary>
    /// 旁路挂钩联机队友 CharacterVoiceHandler.OnAudioFilterRead，
    /// 按角色物理隔离采集每位队友的语音音轨（音频线程零 Unity API 调用，零干扰原版播放）。
    /// </summary>
    [HarmonyPatch(typeof(CharacterVoiceHandler), "OnAudioFilterRead")]
    internal static class RemoteVoiceCapturePatch
    {
        [HarmonyPostfix]
        private static void OnFilterReadPostfix(CharacterVoiceHandler __instance, float[] data, int channels)
        {
            try
            {
                GameVoiceCapture.OnRemoteVoiceFilterRead(__instance, data, channels);
            }
            catch
            {
                // 音频线程绝不向外抛异常
            }
        }
    }

    /// <summary>
    /// 动态旁路挂钩 Photon.Voice.Unity.MicWrapper.Read(float[])（Unity Microphone 后端），
    /// 直接复用游戏原生已打开的麦克风流采集本地玩家语音（零麦克风设备抢占、零额外 DLL 编译依赖）。
    /// </summary>
    [HarmonyPatch]
    internal static class LocalMicCapturePatch
    {
        private static PropertyInfo _samplingRateProp;
        private static PropertyInfo _channelsProp;

        [HarmonyPrepare]
        private static bool Prepare()
        {
            Type t = AccessTools.TypeByName("Photon.Voice.Unity.MicWrapper");
            if (t == null) return false;
            MethodInfo m = AccessTools.Method(t, "Read", new[] { typeof(float[]) });
            if (m == null) return false;
            _samplingRateProp = AccessTools.Property(t, "SamplingRate");
            _channelsProp = AccessTools.Property(t, "Channels");
            return true;
        }

        [HarmonyTargetMethod]
        private static MethodBase TargetMethod()
        {
            Type t = AccessTools.TypeByName("Photon.Voice.Unity.MicWrapper");
            return t != null ? AccessTools.Method(t, "Read", new[] { typeof(float[]) }) : null;
        }

        [HarmonyPostfix]
        private static void OnMicReadPostfix(object __instance, float[] buffer, bool __result)
        {
            if (!__result || __instance == null || buffer == null || buffer.Length == 0) return;
            GameVoiceCapture.NotePhotonLocalMicHeartbeat();
            if (!GameVoiceCapture.ShouldCaptureLocalMicFrames) return;
            try
            {
                int sr = 48000;
                int ch = 1;
                if (_samplingRateProp != null && _samplingRateProp.GetValue(__instance) is int s && s >= 8000)
                    sr = s;
                if (_channelsProp != null && _channelsProp.GetValue(__instance) is int c && c >= 1 && c <= 8)
                    ch = c;

                GameVoiceCapture.OnLocalMicRead(buffer, sr, ch);
            }
            catch
            {
                // 采音旁路绝不干扰游戏原生语音发送
            }
        }
    }

    /// <summary>
    /// 动态旁路挂钩 Photon.Voice.Windows.WindowsAudioInPusher.push(IntPtr, int)（Windows 端 Photon Voice 默认原生 WASAPI 麦克风后端），
    /// 解决此前仅挂钩 Unity MicWrapper 导致 Windows 多人模式下本地玩家采音始终为 0 的问题。
    /// 原始缓冲为 16-bit signed PCM，使用线程局部复用数组避免原生音频回调线程产生 GC 抖动。
    /// </summary>
    [HarmonyPatch]
    internal static class WindowsAudioInPusherCapturePatch
    {
        private static PropertyInfo _samplingRateProp;
        private static PropertyInfo _channelsProp;

        [ThreadStatic]
        private static short[] _pcmScratch;

        [HarmonyPrepare]
        private static bool Prepare()
        {
            Type t = AccessTools.TypeByName("Photon.Voice.Windows.WindowsAudioInPusher");
            if (t == null) return false;
            MethodInfo m = AccessTools.Method(t, "push", new[] { typeof(IntPtr), typeof(int) });
            if (m == null) return false;
            _samplingRateProp = AccessTools.Property(t, "SamplingRate");
            _channelsProp = AccessTools.Property(t, "Channels");
            return true;
        }

        [HarmonyTargetMethod]
        private static MethodBase TargetMethod()
        {
            Type t = AccessTools.TypeByName("Photon.Voice.Windows.WindowsAudioInPusher");
            return t != null ? AccessTools.Method(t, "push", new[] { typeof(IntPtr), typeof(int) }) : null;
        }

        [HarmonyPostfix]
        private static void OnWindowsPushPostfix(object __instance, IntPtr buf, int lenBytes)
        {
            if (__instance == null || buf == IntPtr.Zero || lenBytes < 2) return;
            GameVoiceCapture.NotePhotonLocalMicHeartbeat();
            if (!GameVoiceCapture.ShouldCaptureLocalMicFrames) return;

            try
            {
                int sampleCount = lenBytes / 2;
                if (sampleCount <= 0 || sampleCount > 192000) return;

                short[] scratch = _pcmScratch;
                if (scratch == null || scratch.Length < sampleCount)
                {
                    scratch = new short[Math.Max(sampleCount, 4096)];
                    _pcmScratch = scratch;
                }

                Marshal.Copy(buf, scratch, 0, sampleCount);

                int sr = 48000;
                int ch = 1;
                if (_samplingRateProp != null && _samplingRateProp.GetValue(__instance) is int s && s >= 8000)
                    sr = s;
                if (_channelsProp != null && _channelsProp.GetValue(__instance) is int c && c >= 1 && c <= 8)
                    ch = c;

                GameVoiceCapture.OnLocalMicPcm16(scratch, sampleCount, sr, ch);
            }
            catch
            {
                // 采音旁路绝不干扰游戏原生 WASAPI 采集
            }
        }
    }
}
