using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Logging;
using UnityEngine;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 2D 立绘纸片人模式：运行时从 BepInEx/plugins/PeakCompanion/assets/ 加载表情 PNG，贴在面向主相机的无碰撞 Quad 上。
    /// </summary>
    public sealed class BillboardVisual : ICompanionVisual
    {
        private readonly string _assetsDir;
        private readonly ManualLogSource _log;
        private readonly Dictionary<string, Texture2D> _textures = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);

        private GameObject _root;
        private GameObject _quadGo;
        private Transform _quadTransform;
        private Material _material;
        private Texture2D _currentTexture;
        private float _currentAspect = 1f;
        private float _baseScale = 0.55f;
        private float _animTime;
        private bool _worldQuadSuppressed;

        public string ModeId => "billboard";
        public bool IsBuilt => _root != null;
        public Transform Root => _root != null ? _root.transform : null;
        public Texture2D CurrentTexture => _currentTexture;
        public float CurrentAspect => _currentAspect;
        public float WorldBaseHeight => _baseScale;

        public BillboardVisual(string assetsDir, ManualLogSource log)
        {
            _assetsDir = assetsDir;
            _log = log;
        }

        public bool Build(Transform parent, float scale)
        {
            Dispose();
            _baseScale = Mathf.Clamp(scale * 1.45f, 0.25f, 2.0f);

            LoadAllPngs();
            Texture2D initial = PickTexture("neutral");
            if (initial == null)
            {
                _log?.LogInfo($"[Visual:Billboard] 目录 {_assetsDir} 中未找到可用 PNG 立绘，将自动回退到 placeholder。");
                return false;
            }

            _root = new GameObject("BillboardVisual");
            _root.transform.SetParent(parent, false);
            _root.transform.localPosition = Vector3.zero;
            _root.transform.localRotation = Quaternion.identity;

            GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.name = "SpriteQuad";
            quad.transform.SetParent(_root.transform, false);
            quad.transform.localPosition = Vector3.zero;
            _quadGo = quad;
            _quadTransform = quad.transform;
            if (_worldQuadSuppressed)
            {
                _quadGo.SetActive(false);
            }

            ShaderHelper.StripAllColliders(_root);

            _material = ShaderHelper.CreateTransparentTextureMaterial(initial, _log);
            var renderer = quad.GetComponent<Renderer>();
            if (renderer != null)
            {
                renderer.sharedMaterial = _material;
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
            }

            ApplyTexture(initial);
            _log?.LogInfo($"[Visual:Billboard] 已加载 {_textures.Count} 张本地立绘 PNG（目录：{_assetsDir}）。");
            return true;
        }

        public void SetWorldQuadSuppressed(bool suppressed)
        {
            _worldQuadSuppressed = suppressed;
            if (_quadGo != null && _quadGo.activeSelf == suppressed)
            {
                _quadGo.SetActive(!suppressed);
            }
        }

        public void Tick(float deltaTime, Vector3 velocity, Camera mainCamera)
        {
            if (_root == null || _quadTransform == null) return;
            _animTime += deltaTime;
            if (_worldQuadSuppressed) return;

            if (mainCamera != null)
            {
                Vector3 toCam = _root.transform.position - mainCamera.transform.position;
                if (toCam.sqrMagnitude > 0.0001f)
                {
                    _root.transform.rotation = Quaternion.LookRotation(toCam.normalized, Vector3.up);
                }
            }

            float sway = Mathf.Sin(_animTime * 2.2f) * 3.0f;
            _quadTransform.localRotation = Quaternion.Euler(0f, 0f, sway);
        }

        public void SetExpression(string expression)
        {
            if (_material == null) return;
            Texture2D tex = PickTexture(expression);
            if (tex != null)
            {
                ApplyTexture(tex);
            }
        }

        public void Dispose()
        {
            if (_root != null)
            {
                UnityEngine.Object.Destroy(_root);
                _root = null;
            }
            if (_material != null)
            {
                UnityEngine.Object.Destroy(_material);
                _material = null;
            }
            foreach (var kv in _textures)
            {
                if (kv.Value != null) UnityEngine.Object.Destroy(kv.Value);
            }
            _textures.Clear();
            _quadGo = null;
            _quadTransform = null;
            _currentTexture = null;
            _worldQuadSuppressed = false;
        }

        private void LoadAllPngs()
        {
            if (string.IsNullOrEmpty(_assetsDir) || !Directory.Exists(_assetsDir)) return;

            try
            {
                string[] files = Directory.GetFiles(_assetsDir, "*.png", SearchOption.TopDirectoryOnly);
                for (int i = 0; i < files.Length; i++)
                {
                    string file = files[i];
                    try
                    {
                        byte[] bytes = File.ReadAllBytes(file);
                        Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                        if (ImageConversion.LoadImage(tex, bytes, false))
                        {
                            tex.wrapMode = TextureWrapMode.Clamp;
                            tex.filterMode = FilterMode.Bilinear;
                            tex.ignoreMipmapLimit = true;
                            tex.anisoLevel = 4;
                            string key = Path.GetFileNameWithoutExtension(file);
                            _textures[key] = tex;
                        }
                        else
                        {
                            UnityEngine.Object.Destroy(tex);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log?.LogWarning($"[Visual:Billboard] 读取立绘失败 {file}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Visual:Billboard] 扫描立绘目录失败 {_assetsDir}: {ex.Message}");
            }
        }

        private Texture2D PickTexture(string expression)
        {
            if (_textures.Count == 0) return null;
            string key = string.IsNullOrWhiteSpace(expression) ? string.Empty : expression.Trim();
            if (!string.IsNullOrEmpty(key) && _textures.TryGetValue(key, out Texture2D exact))
                return exact;
            if ((key.Equals("angry", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("mad", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("annoyed", StringComparison.OrdinalIgnoreCase)) &&
                _textures.TryGetValue("worried", out Texture2D worriedFallback))
            {
                return worriedFallback;
            }
            if (_textures.TryGetValue("neutral", out Texture2D neutral))
                return neutral;
            if (_textures.TryGetValue("default", out Texture2D def))
                return def;
            foreach (var kv in _textures)
                return kv.Value;
            return null;
        }

        private void ApplyTexture(Texture2D tex)
        {
            if (_material == null || tex == null || _quadTransform == null) return;
            _currentTexture = tex;
            if (_material.HasProperty("_BaseMap")) _material.SetTexture("_BaseMap", tex);
            if (_material.HasProperty("_MainTex")) _material.SetTexture("_MainTex", tex);

            float aspect = tex.height > 0 ? (float)tex.width / tex.height : 1f;
            _currentAspect = Mathf.Clamp(aspect, 0.35f, 2.5f);
            _quadTransform.localScale = new Vector3(_baseScale * _currentAspect, _baseScale, 1f);
        }
    }
}
