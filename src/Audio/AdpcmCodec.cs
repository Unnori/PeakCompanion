using System;
using UnityEngine;

namespace PeakCompanion.Audio
{
    /// <summary>
    /// 零外部依赖的纯 C# 音频降采样 + 4-bit IMA ADPCM（4:1 压缩）编解码器：
    /// - 本地播放保留完整原始 WAV 音质；
    /// - 联机广播给队友前降至 12kHz 单声道并做 4:1 IMA ADPCM 压缩（约 6 KB/秒，10 秒语音仅 ~60 KB），
    ///   配合 8 KB 分片节流发送，既清晰听得懂又绝不引起 Photon 拥塞或队友卡顿。
    /// </summary>
    public static class AdpcmCodec
    {
        private static readonly int[] IndexTable =
        {
            -1, -1, -1, -1, 2, 4, 6, 8,
            -1, -1, -1, -1, 2, 4, 6, 8
        };

        private static readonly int[] StepTable =
        {
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
            19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
            50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
            130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
            337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
            876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
            2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
            5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
            15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
        };

        /// <summary>
        /// 将任意声道/采样率浮点音频混音为单声道并线性重采样至目标采样率（如 12000 Hz）。
        /// </summary>
        public static short[] DownmixAndResampleToPcm16(float[] samples, int channels, int srcSampleRate, int dstSampleRate, int maxSeconds = 24)
        {
            if (samples == null || samples.Length == 0 || channels <= 0 || srcSampleRate <= 0 || dstSampleRate <= 0)
                return Array.Empty<short>();

            int srcFrames = samples.Length / channels;
            if (srcFrames <= 0) return Array.Empty<short>();

            int dstFrames = Mathf.Max(1, (int)Math.Round(srcFrames * (dstSampleRate / (double)srcSampleRate)));
            int maxFrames = dstSampleRate * Mathf.Clamp(maxSeconds, 2, 30);
            if (dstFrames > maxFrames) dstFrames = maxFrames;

            var pcm = new short[dstFrames];
            double ratio = (double)srcSampleRate / dstSampleRate;

            for (int i = 0; i < dstFrames; i++)
            {
                double srcPos = i * ratio;
                int i0 = (int)srcPos;
                if (i0 >= srcFrames) i0 = srcFrames - 1;
                int i1 = i0 + 1 < srcFrames ? i0 + 1 : i0;
                float frac = (float)(srcPos - i0);

                float s0 = ReadMonoSample(samples, channels, i0);
                float s1 = ReadMonoSample(samples, channels, i1);
                float val = Mathf.Clamp(s0 + (s1 - s0) * frac, -1f, 1f);
                pcm[i] = (short)Mathf.RoundToInt(val * 32767f);
            }

            return pcm;
        }

        private static float ReadMonoSample(float[] samples, int channels, int frameIndex)
        {
            int idx = frameIndex * channels;
            if (channels == 1) return samples[idx];
            float sum = 0f;
            for (int c = 0; c < channels; c++) sum += samples[idx + c];
            return sum / channels;
        }

        /// <summary>
        /// 编码 16-bit 单声道 PCM 为 4-bit IMA ADPCM（每 2 个采样占 1 字节，压缩率 4:1）。
        /// </summary>
        public static byte[] EncodeImaAdpcm(short[] pcm)
        {
            if (pcm == null || pcm.Length == 0) return Array.Empty<byte>();

            int outLen = (pcm.Length + 1) / 2;
            var encoded = new byte[outLen];

            int predictor = 0;
            int stepIndex = 0;
            int step = StepTable[0];

            for (int i = 0; i < pcm.Length; i++)
            {
                int diff = pcm[i] - predictor;
                int sign = 0;
                if (diff < 0)
                {
                    sign = 8;
                    diff = -diff;
                }

                int delta = 0;
                int vpdiff = step >> 3;
                if (diff >= step) { delta |= 4; diff -= step; vpdiff += step; }
                step >>= 1;
                if (diff >= step) { delta |= 2; diff -= step; vpdiff += step; }
                step >>= 1;
                if (diff >= step) { delta |= 1; vpdiff += step; }

                if (sign != 0) predictor -= vpdiff;
                else predictor += vpdiff;

                if (predictor > 32767) predictor = 32767;
                else if (predictor < -32768) predictor = -32768;

                int nibble = delta | sign;
                stepIndex += IndexTable[nibble];
                if (stepIndex < 0) stepIndex = 0;
                else if (stepIndex > 88) stepIndex = 88;
                step = StepTable[stepIndex];

                int byteIdx = i >> 1;
                if ((i & 1) == 0) encoded[byteIdx] = (byte)(nibble & 0x0F);
                else encoded[byteIdx] |= (byte)((nibble & 0x0F) << 4);
            }

            return encoded;
        }

        /// <summary>
        /// 解码 4-bit IMA ADPCM 为 [-1, 1] 浮点音频样本。
        /// </summary>
        public static float[] DecodeImaAdpcm(byte[] adpcm, int sampleCount)
        {
            if (adpcm == null || adpcm.Length == 0 || sampleCount <= 0)
                return Array.Empty<float>();

            int maxPossible = adpcm.Length * 2;
            int count = Mathf.Min(sampleCount, maxPossible);
            var samples = new float[count];

            int predictor = 0;
            int stepIndex = 0;
            int step = StepTable[0];

            for (int i = 0; i < count; i++)
            {
                byte b = adpcm[i >> 1];
                int nibble = (i & 1) == 0 ? (b & 0x0F) : ((b >> 4) & 0x0F);

                int vpdiff = step >> 3;
                if ((nibble & 4) != 0) vpdiff += step;
                if ((nibble & 2) != 0) vpdiff += step >> 1;
                if ((nibble & 1) != 0) vpdiff += step >> 2;

                if ((nibble & 8) != 0) predictor -= vpdiff;
                else predictor += vpdiff;

                if (predictor > 32767) predictor = 32767;
                else if (predictor < -32768) predictor = -32768;

                stepIndex += IndexTable[nibble];
                if (stepIndex < 0) stepIndex = 0;
                else if (stepIndex > 88) stepIndex = 88;
                step = StepTable[stepIndex];

                samples[i] = predictor / 32768f;
            }

            return samples;
        }
    }
}
