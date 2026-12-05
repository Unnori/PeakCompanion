using System;
using BepInEx.Logging;
using Peak;
using PeakCompanion.Core;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 从《PEAK》原版照明预制体（Torch / Lantern / FaerieLantern / Candle）直接读取的真实光源与迷雾驱散参数。
    /// </summary>
    internal struct CompanionLightProfile
    {
        public Color Color;
        public float Intensity;
        public float Range;
        public int CullingMask;
        public int RenderingLayerMask;
        public AnimationCurve FlickerCurve;
        public float FlickerSpeed;
        public float GloomProtectRadius;
        public float GloomVisualRadius;
        public float GloomFalloff;
        public bool IsCandle;
        public bool IsFaerie;
        public bool IsTorch;
    }

    /// <summary>
    /// 伴侣随身照明组件（本地伴侣与联机远端队友伴侣共用同一套实现）：
    /// 1) 1:1 继承原版火把 / 提灯 / 仙子提灯 / 蜡烛的真实 URP 点光源色温、强度、范围、摇曳曲线与光层；
    /// 2) 完整驱动 Peak.GloomSafeZone 并自动跨场景注册到 FogSafeZoneManager；
    /// 3) 不在伴侣脸部叠放高过曝火焰/光晕粒子（避免遮挡伴侣本体与视野），由真实点光源与原版道具图标自然呈现照明氛围。
    /// </summary>
    internal sealed class CompanionLightRig : IDisposable
    {
        private readonly ManualLogSource _log;
        private readonly string _tag;
        private GameObject _rootGo;
        private Light _pointLight;
        private UniversalAdditionalLightData _urpLightData;
        private GloomSafeZone _gloomZone;
        private FogSafeZoneManager _registeredFogMgr;

        private CompanionLightProfile _profile;
        private bool _lit;
        private float _rampFactor;
        private float _flickerPhase;
        private Item _configuredPrefab;
        private bool _hasLoggedProfileOnce;

        public bool IsLit => _lit;

        public CompanionLightRig(Transform parent, string tag, ManualLogSource log)
        {
            _tag = string.IsNullOrWhiteSpace(tag) ? "Local" : tag;
            _log = log;
            _flickerPhase = UnityEngine.Random.Range(0f, 100f);
            Build(parent);
        }

        public static CompanionLightProfile ResolveProfile(Item prefab)
        {
            var profile = new CompanionLightProfile
            {
                Color = new Color(1.0f, 0.80f, 0.48f, 1f),
                Intensity = 12.0f,
                Range = 16.0f,
                CullingMask = ~0,
                RenderingLayerMask = -1,
                FlickerCurve = null,
                FlickerSpeed = 1.6f,
                GloomProtectRadius = 6.5f,
                GloomVisualRadius = 6.5f,
                GloomFalloff = 4.5f,
                IsCandle = false,
                IsFaerie = false,
                IsTorch = false
            };

            if (prefab == null) return profile;

            try
            {
                string lowName = (prefab.name ?? string.Empty).ToLowerInvariant();
                Lantern lantern = prefab.GetComponentInChildren<Lantern>(true);
                Action_Torch actionTorch = prefab.GetComponentInChildren<Action_Torch>(true);
                Candle candle = prefab.GetComponentInChildren<Candle>(true);
                ItemTorch itemTorch = prefab.GetComponentInChildren<ItemTorch>(true);

                profile.IsFaerie = ItemInspector.IsFaerieLanternPrefab(prefab);
                profile.IsTorch = itemTorch != null || actionTorch != null || lowName.Contains("torch");
                profile.IsCandle = candle != null && lantern == null;

                Light srcLight = null;
                if (lantern != null && lantern.lanternLight != null) srcLight = lantern.lanternLight;
                if (srcLight == null && actionTorch != null && actionTorch.torchLight != null) srcLight = actionTorch.torchLight;
                if (srcLight == null) srcLight = prefab.GetComponentInChildren<Light>(true);

                if (srcLight != null && srcLight.color.maxColorComponent > 0.05f)
                {
                    profile.Color = srcLight.color;
                }
                else if (profile.IsFaerie)
                {
                    profile.Color = new Color(0.60f, 0.95f, 1.0f, 1f);
                }
                else if (profile.IsTorch)
                {
                    profile.Color = new Color(1.0f, 0.66f, 0.30f, 1f);
                }

                float rawInt = 0f;
                if (lantern != null && lantern.lightIntensity > 0.05f) rawInt = lantern.lightIntensity;
                else if (actionTorch != null && actionTorch.lightIntensity > 0.05f) rawInt = actionTorch.lightIntensity;
                else if (srcLight != null && srcLight.intensity > 0.05f) rawInt = srcLight.intensity;

                if (rawInt > 0.05f)
                    profile.Intensity = rawInt;

                if (srcLight != null && srcLight.range > 0.5f)
                    profile.Range = srcLight.range;

                if (srcLight != null)
                {
                    if (srcLight.cullingMask != 0) profile.CullingMask = srcLight.cullingMask;
                    try
                    {
                        var srcUrp = srcLight.GetComponent<UniversalAdditionalLightData>();
                        if (srcUrp != null && (int)srcUrp.renderingLayers != 0)
                        {
                            profile.RenderingLayerMask = (int)srcUrp.renderingLayers;
                        }
                    }
                    catch { }
                }

                if (lantern != null && lantern.lightCurve != null && lantern.lightCurve.length >= 2)
                {
                    profile.FlickerCurve = lantern.lightCurve;
                    profile.FlickerSpeed = lantern.lightSpeed > 0.05f ? lantern.lightSpeed : 1.6f;
                }
                else if (actionTorch != null && actionTorch.lightCurve != null && actionTorch.lightCurve.length >= 2)
                {
                    profile.FlickerCurve = actionTorch.lightCurve;
                    profile.FlickerSpeed = actionTorch.lightSpeed > 0.05f ? actionTorch.lightSpeed : 1.6f;
                }

                GloomSafeZone prefZone = prefab.GetComponentInChildren<GloomSafeZone>(true);
                if (prefZone != null)
                {
                    profile.GloomProtectRadius = prefZone.statusProtectionRadius > 0.1f ? prefZone.statusProtectionRadius : profile.GloomProtectRadius;
                    profile.GloomVisualRadius = prefZone.visualRadius > 0.1f ? prefZone.visualRadius : profile.GloomVisualRadius;
                    profile.GloomFalloff = prefZone.falloff > 0.25f ? prefZone.falloff : 4.5f;
                    profile.IsCandle = prefZone.isCandle;
                }
            }
            catch { }

            return profile;
        }

        public static void PlayToggleSfx(Item prefab, bool lit, Vector3 worldPos)
        {
            if (prefab == null) return;
            try
            {
                Lantern lantern = prefab.GetComponentInChildren<Lantern>(true);
                if (lantern != null)
                {
                    SFX_Instance sfx = lit ? lantern.lightSFX : lantern.snuffSFX;
                    if (sfx != null)
                    {
                        sfx.Play(worldPos);
                        return;
                    }
                }
                Candle candle = prefab.GetComponentInChildren<Candle>(true);
                if (candle != null)
                {
                    SFX_Instance sfx = lit ? candle.lightSFX : candle.snuffSFX;
                    if (sfx != null)
                    {
                        sfx.Play(worldPos);
                    }
                }
            }
            catch { }
        }

        private void Build(Transform parent)
        {
            if (parent == null) return;

            _rootGo = new GameObject($"CompanionLightRig_{_tag}");
            _rootGo.transform.SetParent(parent, false);
            _rootGo.transform.localPosition = new Vector3(0f, 0.06f, 0f);
            _rootGo.transform.localRotation = Quaternion.identity;
            _rootGo.transform.localScale = Vector3.one;

            _pointLight = _rootGo.AddComponent<Light>();
            _pointLight.type = LightType.Point;
            _pointLight.renderMode = LightRenderMode.ForcePixel;
            _pointLight.shadows = LightShadows.None;
            _pointLight.color = new Color(1.0f, 0.80f, 0.48f, 1f);
            _pointLight.range = 16.0f;
            _pointLight.intensity = 0f;
            _pointLight.cullingMask = ~0;
            _pointLight.enabled = false;

            try
            {
                _urpLightData = _rootGo.GetComponent<UniversalAdditionalLightData>()
                    ?? _rootGo.AddComponent<UniversalAdditionalLightData>();
                if (_urpLightData != null)
                {
                    _urpLightData.usePipelineSettings = true;
                }
            }
            catch { _urpLightData = null; }

            try
            {
                _gloomZone = _rootGo.AddComponent<GloomSafeZone>();
                _gloomZone.statusProtectionRadius = 6.5f;
                _gloomZone.visualRadius = 6.5f;
                _gloomZone.falloff = 4.5f;
                _gloomZone.isCandle = false;
                _gloomZone.isLit = false;
            }
            catch
            {
                _gloomZone = null;
            }
        }

        public void SetState(bool lit, Item prefab)
        {
            bool prefabChanged = prefab != _configuredPrefab;
            if (prefabChanged || (lit && !_hasLoggedProfileOnce))
            {
                _configuredPrefab = prefab;
                _profile = ResolveProfile(prefab);
                ApplyProfileStaticProperties();
                if (lit)
                {
                    _hasLoggedProfileOnce = true;
                    _log?.LogInfo(
                        $"[Visual:Light:{_tag}] 伴侣照明已对齐原版参数：item={(prefab != null ? prefab.name : "Default")}, intensity={_profile.Intensity:F1}, range={_profile.Range:F1}, gloom=({_profile.GloomVisualRadius:F1}m/falloff={_profile.GloomFalloff:F1})");
                }
            }

            if (_lit != lit)
            {
                _lit = lit;
                if (_lit)
                {
                    if (_pointLight != null) _pointLight.enabled = true;
                    EnsureRegisteredWithFogManager();
                    if (_gloomZone != null)
                    {
                        try { _gloomZone.isLit = true; } catch { }
                    }
                }
                else
                {
                    _rampFactor = 0f;
                    if (_pointLight != null)
                    {
                        _pointLight.intensity = 0f;
                        _pointLight.enabled = false;
                    }
                    if (_gloomZone != null)
                    {
                        try { _gloomZone.isLit = false; } catch { }
                    }
                }
            }
            else if (_lit)
            {
                if (_pointLight != null && !_pointLight.enabled) _pointLight.enabled = true;
                EnsureRegisteredWithFogManager();
                if (_gloomZone != null)
                {
                    try { _gloomZone.isLit = true; } catch { }
                }
            }
        }

        public void Tick(float dt, Camera activeCam, bool suppressVisualGlow = false)
        {
            if (!_lit || _pointLight == null) return;

            float safeDt = Mathf.Clamp(dt, 0.0001f, 0.1f);
            _flickerPhase += safeDt;
            _rampFactor = Mathf.MoveTowards(_rampFactor, 1f, safeDt * 2.8f);

            EnsureRegisteredWithFogManager();

            float flickerMul = EvaluateFlickerMultiplier();
            _pointLight.intensity = _profile.Intensity * _rampFactor * flickerMul;
            if (!_pointLight.enabled) _pointLight.enabled = true;
        }

        private float EvaluateFlickerMultiplier()
        {
            if (_profile.FlickerCurve != null && _profile.FlickerCurve.length >= 2)
            {
                try
                {
                    float v = _profile.FlickerCurve.Evaluate(Time.time * _profile.FlickerSpeed);
                    if (!float.IsNaN(v) && !float.IsInfinity(v) && v > 0.05f)
                    {
                        return v;
                    }
                }
                catch { }
            }

            float wave =
                Mathf.Sin(_flickerPhase * 6.7f) * 0.045f +
                Mathf.Sin(_flickerPhase * 15.3f + 1.1f) * 0.025f;
            return 1.0f + wave;
        }

        private void ApplyProfileStaticProperties()
        {
            if (_pointLight != null)
            {
                _pointLight.color = _profile.Color;
                _pointLight.range = _profile.Range;
                _pointLight.cullingMask = _profile.CullingMask != 0 ? _profile.CullingMask : ~0;
                if (_urpLightData != null && _profile.RenderingLayerMask > 0)
                {
                    try { _urpLightData.renderingLayers = (uint)_profile.RenderingLayerMask; } catch { }
                }
            }

            if (_gloomZone != null)
            {
                try
                {
                    _gloomZone.statusProtectionRadius = _profile.GloomProtectRadius;
                    _gloomZone.visualRadius = _profile.GloomVisualRadius;
                    _gloomZone.falloff = Mathf.Max(0.25f, _profile.GloomFalloff);
                    _gloomZone.isCandle = _profile.IsCandle;
                }
                catch { }
            }
        }

        private void EnsureRegisteredWithFogManager()
        {
            if (_gloomZone == null) return;
            try
            {
                FogSafeZoneManager mgr = FogSafeZoneManager.instance;
                if (mgr != null && mgr != _registeredFogMgr)
                {
                    if (mgr.fogSafeZonesArray != null && !mgr.fogSafeZonesArray.Contains(_gloomZone))
                    {
                        mgr.fogSafeZonesArray.Add(_gloomZone);
                    }
                    _registeredFogMgr = mgr;
                }
            }
            catch { }
        }

        private void UnregisterFromFogManager()
        {
            if (_gloomZone == null) return;
            try
            {
                if (_registeredFogMgr != null && _registeredFogMgr.fogSafeZonesArray != null)
                {
                    _registeredFogMgr.fogSafeZonesArray.Remove(_gloomZone);
                }
                if (FogSafeZoneManager.instance != null && FogSafeZoneManager.instance.fogSafeZonesArray != null)
                {
                    FogSafeZoneManager.instance.fogSafeZonesArray.Remove(_gloomZone);
                }
            }
            catch { }
            _registeredFogMgr = null;
        }

        public void Dispose()
        {
            _lit = false;
            if (_gloomZone != null)
            {
                try { _gloomZone.isLit = false; } catch { }
            }
            UnregisterFromFogManager();

            if (_rootGo != null)
            {
                UnityEngine.Object.Destroy(_rootGo);
                _rootGo = null;
            }
            _pointLight = null;
            _urpLightData = null;
            _gloomZone = null;
        }
    }
}
