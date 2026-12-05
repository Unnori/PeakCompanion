using System;
using BepInEx.Logging;
using UnityEngine;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 可选 Live2D (Spout2) 伴侣外观模式：
    /// - 将 VTube Studio 等 Spout2 发送端输出的透明背景 Live2D 实时画面裁剪后，
    ///   以清爽透明双面立绘板呈现在《PEAK》3D 世界中（无赛博全息/扫描线/故障撕裂，完全贴合原版清新风格）；
    /// - 在 Spout2 尚未连接或临时断开时，自动启用轻量内置默认 3D 小鱼替身占位，保证伴侣不凭空消失，
    ///   发送端上线瞬间无缝切回实时 Live2D 画面；
    /// - 完全兼容 C 键贴屏、投掷/飞回、中键巡检、死亡灵魂相随幽灵态与直升机登机过场动画。
    /// </summary>
    public sealed class SpoutLive2DVisual : ICompanionVisual
    {
        private readonly Spout2Receiver _spout;
        private readonly ManualLogSource _log;

        private GameObject _root;
        private GameObject _quadGo;
        private Transform _quadTransform;
        private Renderer _quadRenderer;
        private Material _material;

        // Spout2 未启动时的温和占位替身（内置小鱼），发送端一连上立刻隐藏
        private GameObject _standbyAnchor;
        private ICompanionVisual _standbyVisual;
        private Color _standbyColor = new Color(0.55f, 0.84f, 0.98f, 1f);

        private float _baseHeight = 0.62f;
        private float _animTime;
        private bool _showingLiveQuad;
        private bool _worldQuadSuppressed;

        public string ModeId => "live2d_spout2";
        public bool IsBuilt => _root != null;
        public Transform Root => _root != null ? _root.transform : null;
        public bool IsLiveFeedReady => _spout != null && _spout.IsLive && _spout.FullBodyTexture != null;
        public float WorldBaseHeight => _baseHeight;

        public SpoutLive2DVisual(Spout2Receiver spout, Color standbyColor, ManualLogSource log)
        {
            _spout = spout;
            _standbyColor = standbyColor;
            _log = log;
        }

        public bool Build(Transform parent, float scale)
        {
            Dispose();
            // Live2D 人形/半身立绘在 3D 空间需要略高于小团子的垂直尺寸才清晰可读
            _baseHeight = Mathf.Clamp(scale * 1.95f, 0.34f, 1.85f);

            _root = new GameObject("SpoutLive2DVisual");
            _root.transform.SetParent(parent, false);
            _root.transform.localPosition = Vector3.zero;
            _root.transform.localRotation = Quaternion.identity;

            _quadGo = GameObject.CreatePrimitive(PrimitiveType.Quad);
            _quadGo.name = "Live2DQuad";
            _quadGo.transform.SetParent(_root.transform, false);
            _quadGo.transform.localPosition = Vector3.zero;
            _quadTransform = _quadGo.transform;

            ShaderHelper.StripAllColliders(_quadGo);

            _material = ShaderHelper.CreateTransparentTextureMaterial(Texture2D.whiteTexture, _log);
            _quadRenderer = _quadGo.GetComponent<Renderer>();
            if (_quadRenderer != null)
            {
                _quadRenderer.sharedMaterial = _material;
                _quadRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                _quadRenderer.receiveShadows = false;
            }

            // 准备无信号时的内置小鱼替身，避免用户尚未打开 VTube Studio 时伴侣变成空气
            _standbyAnchor = new GameObject("Live2DStandbyFish");
            _standbyAnchor.transform.SetParent(_root.transform, false);
            if (GlbVisualLoader.HasEmbeddedDefaultFish())
            {
                var fish = GlbVisualLoader.CreateBuiltInFish(_log);
                fish.SetBaseColor(_standbyColor);
                if (fish.Build(_standbyAnchor.transform, scale))
                {
                    _standbyVisual = fish;
                }
                else
                {
                    fish.Dispose();
                }
            }

            ApplyLiveVisibility(false);
            UpdateQuadScale();
            _log?.LogInfo("[Visual:Live2D] 已就绪（Spout2 实时透明画面模式，未连接时自动以默认小鱼占位）。");
            return true;
        }

        public void SetBaseColor(Color color)
        {
            color.a = 1f;
            _standbyColor = color;
            if (_standbyVisual is GlbVisualLoader gv)
            {
                gv.SetBaseColor(color);
            }
        }

        public void SetWorldQuadSuppressed(bool suppressed)
        {
            if (_worldQuadSuppressed == suppressed) return;
            _worldQuadSuppressed = suppressed;
            ApplyLiveVisibility(IsLiveFeedReady);
        }

        public void Tick(float deltaTime, Vector3 velocity, Camera mainCamera)
        {
            if (_root == null) return;
            _animTime += deltaTime;

            bool liveReady = IsLiveFeedReady;
            if (liveReady != _showingLiveQuad)
            {
                ApplyLiveVisibility(liveReady);
            }

            if (liveReady)
            {
                if (!_worldQuadSuppressed)
                {
                    BindTextureIfNeeded(_spout.FullBodyTexture);
                    UpdateQuadScale();

                    if (mainCamera != null)
                    {
                        // 始终温和面向当前镜头（支持局内主相机与登机过场镜头）
                        Vector3 toCam = _root.transform.position - mainCamera.transform.position;
                        if (toCam.sqrMagnitude > 0.0001f)
                        {
                            _root.transform.rotation = Quaternion.LookRotation(toCam.normalized, Vector3.up);
                        }
                    }

                    // 轻柔的漂浮呼吸与移动微倾，保持 Live2D 清晰可读不过度晃晕
                    float sway = Mathf.Sin(_animTime * 1.9f) * 2.2f;
                    float tilt = mainCamera != null
                        ? Mathf.Clamp(-Vector3.Dot(velocity, mainCamera.transform.right) * 1.8f, -8f, 8f)
                        : 0f;
                    if (_quadTransform != null)
                    {
                        _quadTransform.localRotation = Quaternion.Euler(0f, 0f, sway + tilt);
                    }
                }
            }
            else if (_standbyVisual != null)
            {
                _root.transform.localRotation = Quaternion.identity;
                _standbyVisual.Tick(deltaTime, velocity, mainCamera);
            }
        }

        public void SetExpression(string expression)
        {
            _standbyVisual?.SetExpression(expression);
        }

        public void Dispose()
        {
            if (_standbyVisual != null)
            {
                _standbyVisual.Dispose();
                _standbyVisual = null;
            }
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
            _quadGo = null;
            _quadTransform = null;
            _quadRenderer = null;
            _standbyAnchor = null;
            _showingLiveQuad = false;
        }

        private void ApplyLiveVisibility(bool live)
        {
            _showingLiveQuad = live;
            bool showWorldQuad = live && !_worldQuadSuppressed;
            if (_quadGo != null && _quadGo.activeSelf != showWorldQuad)
            {
                _quadGo.SetActive(showWorldQuad);
            }
            if (_standbyAnchor != null && _standbyAnchor.activeSelf == live)
            {
                _standbyAnchor.SetActive(!live);
            }
        }

        private void BindTextureIfNeeded(Texture tex)
        {
            if (tex == null) return;
            // 若处于幽灵覆层（GhostEffectOverlay）下，渲染器材质会被临时替换为幽灵材质，同步更新当前渲染器材质贴图
            if (_material != null)
            {
                if (_material.HasProperty("_BaseMap") && _material.GetTexture("_BaseMap") != tex)
                    _material.SetTexture("_BaseMap", tex);
                if (_material.HasProperty("_MainTex") && _material.GetTexture("_MainTex") != tex)
                    _material.SetTexture("_MainTex", tex);
            }
            if (_quadRenderer != null && _quadRenderer.sharedMaterial != null && _quadRenderer.sharedMaterial != _material)
            {
                Material activeMat = _quadRenderer.sharedMaterial;
                if (activeMat.HasProperty("_BaseMap") && activeMat.GetTexture("_BaseMap") != tex)
                    activeMat.SetTexture("_BaseMap", tex);
                if (activeMat.HasProperty("_MainTex") && activeMat.GetTexture("_MainTex") != tex)
                    activeMat.SetTexture("_MainTex", tex);
            }
        }

        private void UpdateQuadScale()
        {
            if (_quadTransform == null) return;
            float aspect = _spout != null ? Mathf.Clamp(_spout.BodyAspect, 0.35f, 1.8f) : 0.78f;
            _quadTransform.localScale = new Vector3(_baseHeight * aspect, _baseHeight, 1f);
        }
    }
}
