using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 某一帧 3D 世界坐标处的完整光照场快照：
    /// 供 5x5 细分曲面平面伴侣按顶点法线逐点计算方向光、上下半球环境反光与周边篝火/提灯点光源照亮，
    /// 彻底消除传统 2D 纸片“整体单色染色”的扁平贴纸感。
    /// </summary>
    public struct EnvironmentLightField
    {
        public Color SkyAmbient;
        public Color EquatorAmbient;
        public Color GroundAmbient;

        public bool HasSun;
        public Vector3 ToSunDir;
        public Color SunColor;

        public int LocalLightCount;
        public Vector3 LightPos0, LightPos1, LightPos2, LightPos3;
        public Vector3 LightFwd0, LightFwd1, LightFwd2, LightFwd3;
        public Color LightCol0, LightCol1, LightCol2, LightCol3;
        public float LightRange0, LightRange1, LightRange2, LightRange3;
        public float LightSpotCos0, LightSpotCos1, LightSpotCos2, LightSpotCos3; // <= -1 表示点光源

        public Color FogColor;
        public float FogFactor;
        public float ShadowFactor; // 0.14 = 阴影内, 1.0 = 直晒阳光

        public Color AverageTint;
    }

    /// <summary>
    /// 平面伴侣（Live2D / 2D 纸片人）与世界气泡实时环境光照及大气雾效采样器（v0.11.2 真实感重调）：
    /// - 区分天空/地平线/地面三段半球环境光 + LightProbe，结合主方向太阳/月光（带多点山体阴影检测）
    ///   以及附近最多 4 盏动态点光源/聚光灯（篝火、提灯、仙子提灯、火把、信号弹）；
    /// - 内置贴合《PEAK》后处理 ACES 影调的柔和压白曲线与更真实的暗部下限（黄昏/洞穴/黑夜不再泛白出戏），
    ///   并支持按顶点世界坐标与柔和曲面法线输出逐顶点 3D 方向受光；
    /// - 同步采样 Unity 原生雾与《PEAK》高度雾/迷雾参数。
    /// </summary>
    public sealed class EnvironmentLightingSampler
    {
        // 全局共享场景光源缓存与固定 LightProbe 采样方向：消除多人 N 倍 FindObjectsByType<Light> 与每帧堆数组 GC！
        private static readonly Vector3[] ProbeDirs =
        {
            Vector3.up,
            Vector3.forward,
            -Vector3.forward,
            Vector3.right,
            -Vector3.right,
            Vector3.down
        };

        private static Light[] _sharedSceneLights = Array.Empty<Light>();
        private static Light _sharedCachedSun;
        private static float _sharedNextLightScanAt = -999f;
        private static int _sharedLastSceneHandle = int.MinValue;

        private readonly Color[] _probeEvals = new Color[6];
        private float _smoothedShadowFactor = 1f;
        private Color _smoothedLightTint = Color.white;
        private Color _smoothedSkyAmbient = Color.white;
        private Color _smoothedEquatorAmbient = Color.white;
        private Color _smoothedGroundAmbient = Color.gray;
        private bool _hasSample;

        /// <summary>
        /// 采样完整 3D 光照场（半球环境光 + 方向主光 + 周边 4 盏最近动态火光/提灯 + 雾效），
        /// 供 5x5 细分平面伴侣进行逐顶点真实 3D 光影交互。
        /// </summary>
        public EnvironmentLightField SampleLightingField(Vector3 worldPos, float cameraDistance, int shadowOccludeMask, bool isCutscene, float dt)
        {
            float safeDt = Mathf.Clamp(dt, 0.0005f, 0.1f);
            EnsureSharedSceneLightsFresh();

            // 1) 三段半球环境光（天空 / 地平线 / 地面反光）+ LightProbe 融合
            SampleHemisphereAmbient(worldPos, out Color rawSky, out Color rawEq, out Color rawGround);

            if (!_hasSample)
            {
                _smoothedSkyAmbient = rawSky;
                _smoothedEquatorAmbient = rawEq;
                _smoothedGroundAmbient = rawGround;
            }
            else
            {
                float ambK = 1f - Mathf.Exp(-7.0f * safeDt);
                _smoothedSkyAmbient = Color.Lerp(_smoothedSkyAmbient, rawSky, ambK);
                _smoothedEquatorAmbient = Color.Lerp(_smoothedEquatorAmbient, rawEq, ambK);
                _smoothedGroundAmbient = Color.Lerp(_smoothedGroundAmbient, rawGround, ambK);
            }

            // 2) 主方向光（太阳/月亮）+ 山体/洞穴/树冠阴影采样（中心 + 头顶双射线平滑判断）
            Light sun = ResolveMainDirectionalLight();
            bool hasSun = false;
            Vector3 toSunDir = Vector3.up;
            Color sunColor = Color.black;

            if (sun != null && sun.enabled && sun.gameObject.activeInHierarchy && sun.intensity > 0.01f)
            {
                hasSun = true;
                toSunDir = -sun.transform.forward;
                if (toSunDir.sqrMagnitude < 0.0001f) toSunDir = Vector3.up;
                toSunDir.Normalize();

                float targetShadow = 1.0f;
                if (!isCutscene)
                {
                    try
                    {
                        if (toSunDir.y <= -0.06f)
                        {
                            // 太阳已落至地平线下方（夜晚/深黄昏）
                            targetShadow = 0.08f;
                        }
                        else
                        {
                            bool hitCenter = Physics.Raycast(
                                worldPos + Vector3.up * 0.06f,
                                toSunDir,
                                52f,
                                shadowOccludeMask,
                                QueryTriggerInteraction.Ignore);
                            bool hitUpper = Physics.Raycast(
                                worldPos + Vector3.up * 0.28f,
                                toSunDir,
                                52f,
                                shadowOccludeMask,
                                QueryTriggerInteraction.Ignore);

                            if (hitCenter && hitUpper) targetShadow = 0.12f;
                            else if (hitCenter || hitUpper) targetShadow = 0.48f;
                            else targetShadow = 1.0f;
                        }
                    }
                    catch { targetShadow = 1.0f; }
                }

                if (!_hasSample)
                {
                    _smoothedShadowFactor = targetShadow;
                }
                else
                {
                    _smoothedShadowFactor = Mathf.MoveTowards(_smoothedShadowFactor, targetShadow, safeDt * 4.2f);
                }

                float clampedSunInt = Mathf.Clamp(sun.intensity, 0f, 2.2f);
                sunColor = sun.color * (clampedSunInt * 0.64f * _smoothedShadowFactor);
            }
            else
            {
                _smoothedShadowFactor = Mathf.MoveTowards(_smoothedShadowFactor, 0.15f, safeDt * 4.2f);
            }

            // 3) 收集周边影响力最强的最多 4 盏动态点光源 / 聚光灯（篝火、提灯、仙子提灯、火把、信号弹）
            var field = new EnvironmentLightField
            {
                SkyAmbient = _smoothedSkyAmbient,
                EquatorAmbient = _smoothedEquatorAmbient,
                GroundAmbient = _smoothedGroundAmbient,
                HasSun = hasSun,
                ToSunDir = toSunDir,
                SunColor = sunColor,
                ShadowFactor = _smoothedShadowFactor,
                LightSpotCos0 = -2f,
                LightSpotCos1 = -2f,
                LightSpotCos2 = -2f,
                LightSpotCos3 = -2f
            };

            float s0 = 0f, s1 = 0f, s2 = 0f, s3 = 0f;
            Color localSum = Color.black;

            Light[] lights = _sharedSceneLights;
            for (int i = 0; i < lights.Length; i++)
            {
                Light l = lights[i];
                if (l == null || !l.enabled || !l.gameObject.activeInHierarchy) continue;
                if (l.type != LightType.Point && l.type != LightType.Spot) continue;
                if (l.intensity <= 0.01f || l.range <= 0.1f) continue;

                Vector3 lPos = l.transform.position;
                Vector3 delta = worldPos - lPos;
                float sqrDist = delta.sqrMagnitude;
                float maxRange = l.range * 1.25f;
                if (sqrDist >= maxRange * maxRange) continue;

                float dist = Mathf.Sqrt(sqrDist);
                float ratio = Mathf.Clamp01(1f - dist / maxRange);
                float atten = ratio * ratio;

                float spotCos = -2f;
                Vector3 lFwd = l.transform.forward;
                if (l.type == LightType.Spot && dist > 0.05f)
                {
                    float halfSpotDeg = Mathf.Max(6f, l.spotAngle * 0.56f);
                    spotCos = Mathf.Cos(halfSpotDeg * Mathf.Deg2Rad);
                    float cosAng = Vector3.Dot(lFwd, delta / dist);
                    if (cosAng <= spotCos) continue;
                    atten *= Mathf.Clamp01((cosAng - spotCos) / Mathf.Max(0.05f, 1f - spotCos));
                }

                float effInt = Mathf.Min(l.intensity, 6.0f);
                Color contrib = l.color * (effInt * 0.72f);
                float score = contrib.maxColorComponent * atten;
                localSum += contrib * atten;

                // 插入前 4 强光源槽位
                if (score > s0)
                {
                    ShiftLightSlot(ref field, 3, 2, ref s3, s2);
                    ShiftLightSlot(ref field, 2, 1, ref s2, s1);
                    ShiftLightSlot(ref field, 1, 0, ref s1, s0);
                    WriteLightSlot(ref field, 0, lPos, lFwd, contrib, maxRange, spotCos);
                    s0 = score;
                }
                else if (score > s1)
                {
                    ShiftLightSlot(ref field, 3, 2, ref s3, s2);
                    ShiftLightSlot(ref field, 2, 1, ref s2, s1);
                    WriteLightSlot(ref field, 1, lPos, lFwd, contrib, maxRange, spotCos);
                    s1 = score;
                }
                else if (score > s2)
                {
                    ShiftLightSlot(ref field, 3, 2, ref s3, s2);
                    WriteLightSlot(ref field, 2, lPos, lFwd, contrib, maxRange, spotCos);
                    s2 = score;
                }
                else if (score > s3)
                {
                    WriteLightSlot(ref field, 3, lPos, lFwd, contrib, maxRange, spotCos);
                    s3 = score;
                }
            }

            int count = 0;
            if (s0 > 0.001f) count = 1;
            if (s1 > 0.001f) count = 2;
            if (s2 > 0.001f) count = 3;
            if (s3 > 0.001f) count = 4;
            field.LocalLightCount = count;

            // 4) 大气雾与高度雾
            SampleFog(worldPos, cameraDistance, out Color fogCol, out float fogFac);
            field.FogColor = fogCol;
            field.FogFactor = fogFac;

            // 5) 合成中心平均色调（供 HUD / 气泡 / 侧边贴贴与兜底使用）
            Color avgAmb = _smoothedSkyAmbient * 0.42f + _smoothedEquatorAmbient * 0.40f + _smoothedGroundAmbient * 0.18f;
            Color avgRaw = avgAmb + sunColor * 0.85f + localSum;
            Color targetAvg = ApplyPeakFilmicTone(avgRaw);

            if (!_hasSample)
            {
                _smoothedLightTint = targetAvg;
                _hasSample = true;
            }
            else
            {
                float lerpK = 1f - Mathf.Exp(-7.5f * safeDt);
                _smoothedLightTint = Color.Lerp(_smoothedLightTint, targetAvg, lerpK);
                _smoothedLightTint.a = 1f;
            }

            field.AverageTint = _smoothedLightTint;
            return field;
        }

        /// <summary>
        /// 兼容旧接口：返回中心位置的平滑环境着色（供气泡、侧边贴贴与兜底使用）。
        /// </summary>
        public Color SampleLightingTint(Vector3 worldPos, int shadowOccludeMask, bool isCutscene, float dt)
        {
            EnvironmentLightField field = SampleLightingField(worldPos, 1.0f, shadowOccludeMask, isCutscene, dt);
            return field.AverageTint;
        }

        /// <summary>
        /// 按 3D 顶点位置与柔和曲面法线计算真实方向受光（含上下半球反光、主方向太阳/阴影包覆、最近 4 盏火光方向照亮与雾效融入）。
        /// </summary>
        public static Color EvaluateVertexLighting(
            Vector3 vertexWorldPos,
            Vector3 vertexWorldNormal,
            in EnvironmentLightField field,
            bool applyCpuFog)
        {
            Vector3 n = vertexWorldNormal.sqrMagnitude > 0.0001f ? vertexWorldNormal.normalized : Vector3.up;

            // 1) 三段半球环境光（头顶接天空色、中段接地平线、下摆接地面岩石/草地反光）
            Color amb = n.y >= 0f
                ? Color.Lerp(field.EquatorAmbient, field.SkyAmbient, Mathf.Clamp01(n.y))
                : Color.Lerp(field.EquatorAmbient, field.GroundAmbient, Mathf.Clamp01(-n.y));

            // 2) 主方向太阳/月光（半兰伯特柔和包裹，既呈现真实的左右明暗体积感，又不会在逆光时把脸切死黑）
            Color direct = Color.black;
            if (field.HasSun)
            {
                float ndotl = Vector3.Dot(n, field.ToSunDir);
                float wrap = Mathf.Clamp01((ndotl + 0.42f) / 1.42f);
                // 轻微二次陡度，凸显手绘风格化明暗交界感
                float shaped = wrap * (0.48f + 0.52f * wrap);
                direct = field.SunColor * shaped;
            }

            // 3) 附近最多 4 盏动态火光/提灯/信号弹（靠火那一侧暖亮，背火那一侧保留暗夜冷调！）
            Color local = Color.black;
            for (int i = 0; i < field.LocalLightCount; i++)
            {
                ReadLightSlot(in field, i, out Vector3 lPos, out Vector3 lFwd, out Color lCol, out float maxRange, out float spotCos);
                Vector3 toLight = lPos - vertexWorldPos;
                float sqrDist = toLight.sqrMagnitude;
                if (sqrDist >= maxRange * maxRange) continue;

                float dist = Mathf.Sqrt(sqrDist);
                Vector3 lDir = dist > 0.001f ? (toLight / dist) : Vector3.up;
                float ratio = Mathf.Clamp01(1f - dist / maxRange);
                float atten = ratio * ratio;

                if (spotCos > -1.5f)
                {
                    float cosAng = Vector3.Dot(lFwd, -lDir);
                    if (cosAng <= spotCos) continue;
                    atten *= Mathf.Clamp01((cosAng - spotCos) / Mathf.Max(0.05f, 1f - spotCos));
                }

                float lWrap = Mathf.Clamp01((Vector3.Dot(n, lDir) + 0.35f) / 1.35f);
                local += lCol * (atten * (0.35f + 0.65f * lWrap));
            }

            Color lit = ApplyPeakFilmicTone(amb + direct + local);

            if (applyCpuFog && field.FogFactor > 0.01f)
            {
                lit = Color.Lerp(lit, field.FogColor, field.FogFactor * 0.78f);
            }

            lit.a = 1f;
            return lit;
        }

        /// <summary>
        /// 将原始线性光强映射为贴合《PEAK》后处理 ACES 影调的柔和着色：
        /// - 暗谷/黄昏/黑夜真实压暗（下限 0.11~0.16，不再发白出戏）；
        /// - 强光柔和压白（上限 0.94），让 Live2D 的纯白衣领/发饰不再比游戏里的日光岩石更刺眼！
        /// </summary>
        private static Color ApplyPeakFilmicTone(Color raw)
        {
            float r = Mathf.Max(0f, raw.r);
            float g = Mathf.Max(0f, raw.g);
            float b = Mathf.Max(0f, raw.b);

            // 温和 Reinhard 压白，防止过曝并匹配 PEAK 经过 ACES 后处理的漫反射反照率区间
            r = (r * 0.96f) / (1f + r * 0.24f);
            g = (g * 0.96f) / (1f + g * 0.24f);
            b = (b * 0.96f) / (1f + b * 0.24f);

            // 限制最大亮度至 0.94（贴近游戏内白衣/白雪经后处理后的实际屏幕亮度）
            float maxC = Mathf.Max(r, Mathf.Max(g, b));
            if (maxC > 0.94f)
            {
                float k = 0.94f / maxC;
                r *= k;
                g *= k;
                b *= k;
            }

            // 极暗夜/深洞下的微弱夜色可读底光（足够看清轮廓但绝不泛白成贴纸）
            r = Mathf.Max(r, 0.10f);
            g = Mathf.Max(g, 0.12f);
            b = Mathf.Max(b, 0.16f);

            // 96% 跟随环境真实色调，仅留 4% 原色保真，避免彻底丢失角色固有色
            Color toned = new Color(r, g, b, 1f);
            toned = Color.Lerp(Color.white, toned, 0.96f);
            toned.a = 1f;
            return toned;
        }

        private static void ShiftLightSlot(ref EnvironmentLightField f, int dst, int src, ref float dstScore, float srcScore)
        {
            ReadLightSlot(in f, src, out Vector3 p, out Vector3 fw, out Color c, out float r, out float sc);
            WriteLightSlot(ref f, dst, p, fw, c, r, sc);
            dstScore = srcScore;
        }

        private static void WriteLightSlot(ref EnvironmentLightField f, int idx, Vector3 pos, Vector3 fwd, Color col, float range, float spotCos)
        {
            switch (idx)
            {
                case 0: f.LightPos0 = pos; f.LightFwd0 = fwd; f.LightCol0 = col; f.LightRange0 = range; f.LightSpotCos0 = spotCos; break;
                case 1: f.LightPos1 = pos; f.LightFwd1 = fwd; f.LightCol1 = col; f.LightRange1 = range; f.LightSpotCos1 = spotCos; break;
                case 2: f.LightPos2 = pos; f.LightFwd2 = fwd; f.LightCol2 = col; f.LightRange2 = range; f.LightSpotCos2 = spotCos; break;
                case 3: f.LightPos3 = pos; f.LightFwd3 = fwd; f.LightCol3 = col; f.LightRange3 = range; f.LightSpotCos3 = spotCos; break;
            }
        }

        private static void ReadLightSlot(in EnvironmentLightField f, int idx, out Vector3 pos, out Vector3 fwd, out Color col, out float range, out float spotCos)
        {
            switch (idx)
            {
                case 0: pos = f.LightPos0; fwd = f.LightFwd0; col = f.LightCol0; range = f.LightRange0; spotCos = f.LightSpotCos0; break;
                case 1: pos = f.LightPos1; fwd = f.LightFwd1; col = f.LightCol1; range = f.LightRange1; spotCos = f.LightSpotCos1; break;
                case 2: pos = f.LightPos2; fwd = f.LightFwd2; col = f.LightCol2; range = f.LightRange2; spotCos = f.LightSpotCos2; break;
                default: pos = f.LightPos3; fwd = f.LightFwd3; col = f.LightCol3; range = f.LightRange3; spotCos = f.LightSpotCos3; break;
            }
        }

        /// <summary>
        /// 采样当前距离与高度对应的大气雾系数（0 = 无雾，1 = 浓雾）与雾色，
        /// 同时兼容 Unity RenderSettings 雾效与《PEAK》高度雾全局着色器参数。
        /// </summary>
        public static void SampleFog(Vector3 worldPos, float cameraDistance, out Color fogColor, out float fogFactor)
        {
            fogColor = RenderSettings.fogColor;
            fogFactor = 0f;

            if (RenderSettings.fog && cameraDistance > 0.2f)
            {
                switch (RenderSettings.fogMode)
                {
                    case FogMode.Linear:
                    {
                        float start = RenderSettings.fogStartDistance;
                        float end = Mathf.Max(start + 0.5f, RenderSettings.fogEndDistance);
                        fogFactor = Mathf.Clamp01((cameraDistance - start) / (end - start));
                        break;
                    }
                    case FogMode.Exponential:
                    {
                        float f = Mathf.Exp(-RenderSettings.fogDensity * cameraDistance);
                        fogFactor = Mathf.Clamp01(1f - f);
                        break;
                    }
                    default: // ExponentialSquared
                    {
                        float d = RenderSettings.fogDensity * cameraDistance;
                        float f = Mathf.Exp(-(d * d));
                        fogFactor = Mathf.Clamp01(1f - f);
                        break;
                    }
                }
            }

            // 若《PEAK》激活了高度雾/迷雾层全局参数，补充真实高度雾融合
            try
            {
                float hFogAmt = Shader.GetGlobalFloat("_HeightFogAmount");
                if (hFogAmt <= 0.0001f) hFogAmt = Shader.GetGlobalFloat("HeightFogAmount");
                if (hFogAmt > 0.01f && cameraDistance > 1.2f)
                {
                    Color hColor = Shader.GetGlobalColor("_HeightFogColor");
                    if (hColor.maxColorComponent < 0.001f) hColor = Shader.GetGlobalColor("HeightFogColor");
                    if (hColor.maxColorComponent < 0.001f) hColor = fogColor;

                    float hFactor = Mathf.Clamp01(hFogAmt * Mathf.Clamp01((cameraDistance - 1.2f) / 22f));
                    if (hFactor > fogFactor)
                    {
                        fogColor = Color.Lerp(fogColor, hColor, 0.72f);
                        fogFactor = hFactor;
                    }
                }
            }
            catch { }

            fogFactor = Mathf.Clamp(fogFactor, 0f, 0.88f);
        }

        private void SampleHemisphereAmbient(Vector3 worldPos, out Color sky, out Color equator, out Color ground)
        {
            float ambInt = Mathf.Clamp(RenderSettings.ambientIntensity, 0.25f, 1.35f);
            switch (RenderSettings.ambientMode)
            {
                case AmbientMode.Trilight:
                    sky = RenderSettings.ambientSkyColor * ambInt;
                    equator = RenderSettings.ambientEquatorColor * ambInt;
                    ground = RenderSettings.ambientGroundColor * ambInt;
                    break;
                case AmbientMode.Flat:
                    Color flat = RenderSettings.ambientLight * ambInt;
                    sky = flat * 1.06f;
                    equator = flat;
                    ground = flat * 0.72f;
                    break;
                default:
                    Color fallback = RenderSettings.ambientLight.maxColorComponent > 0.01f
                        ? RenderSettings.ambientLight * ambInt
                        : RenderSettings.ambientSkyColor * (0.72f * ambInt);
                    sky = fallback * 1.08f;
                    equator = fallback;
                    ground = fallback * 0.70f;
                    break;
            }

            // 结合真实 LightProbes 上/中/下三向采样（复用静态方向数组与实例缓冲，每帧 0 字节 GC 分配）
            try
            {
                LightProbes.GetInterpolatedProbe(worldPos, null, out SphericalHarmonicsL2 sh);
                sh.Evaluate(ProbeDirs, _probeEvals);
                Color pSky = _probeEvals[0];
                Color pEq = (_probeEvals[1] + _probeEvals[2] + _probeEvals[3] + _probeEvals[4]) * 0.25f;
                Color pGround = _probeEvals[5];
                if (pSky.maxColorComponent > 0.01f || pEq.maxColorComponent > 0.01f)
                {
                    sky = Color.Lerp(sky, pSky, 0.65f);
                    equator = Color.Lerp(equator, pEq, 0.65f);
                    ground = Color.Lerp(ground, pGround, 0.65f);
                }
            }
            catch { }

            // 适度衰减纯环境光系数，使阴影区与直晒区呈现类似 3D 角色的自然反差
            sky *= 0.86f;
            equator *= 0.84f;
            ground *= 0.80f;
        }

        private static void EnsureSharedSceneLightsFresh()
        {
            float now = Time.unscaledTime;
            int sceneHandle = SceneManager.GetActiveScene().handle;
            if (sceneHandle == _sharedLastSceneHandle && now < _sharedNextLightScanAt)
                return;

            _sharedLastSceneHandle = sceneHandle;
            _sharedNextLightScanAt = now + 0.60f;
            try
            {
                _sharedSceneLights = UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None);
            }
            catch
            {
                _sharedSceneLights = Array.Empty<Light>();
            }

            _sharedCachedSun = RenderSettings.sun;
            if (_sharedCachedSun == null || !_sharedCachedSun.enabled)
            {
                float bestInt = 0f;
                for (int i = 0; i < _sharedSceneLights.Length; i++)
                {
                    Light l = _sharedSceneLights[i];
                    if (l != null && l.enabled && l.type == LightType.Directional && l.intensity > bestInt)
                    {
                        bestInt = l.intensity;
                        _sharedCachedSun = l;
                    }
                }
            }
        }

        private static Light ResolveMainDirectionalLight()
        {
            if (RenderSettings.sun != null && RenderSettings.sun.enabled && RenderSettings.sun.gameObject.activeInHierarchy)
            {
                return RenderSettings.sun;
            }
            return _sharedCachedSun;
        }
    }
}
