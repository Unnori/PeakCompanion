using System.IO;
using BepInEx.Logging;
using PeakCompanion.Config;
using PeakCompanion.UI;
using UnityEngine;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 负责根据配置创建伴侣外观并执行 live2d_spout2 / glb -> billboard -> placeholder 安全降级链，
    /// 并统一托管可选的 Spout2 D3D11 实时接收器（未启用时零句柄零开销）。
    /// </summary>
    public sealed class CompanionVisualManager
    {
        private readonly string _assetsDir;
        private readonly string _modelsDir;
        private readonly ManualLogSource _log;
        private ICompanionVisual _active;
        private readonly GhostEffectOverlay _ghostOverlay = new GhostEffectOverlay();
        private Spout2Receiver _spoutReceiver;
        private bool _ghostMode;
        private bool _peakShadingAligned;
        private bool _lastCastShadows = true;
        private bool _wantPortraitBubble;

        public string AssetsDir => _assetsDir;
        public string ModelsDir => _modelsDir;
        public string ActiveMode => _active != null ? _active.ModeId : "none";
        public string RequestedMode { get; private set; } = "placeholder";
        public string CurrentExpression { get; private set; } = "neutral";
        public Color CurrentBaseColor { get; private set; } = new Color(0.55f, 0.84f, 0.98f, 1f);
        public bool IsGhostMode => _ghostMode;
        public string LastLoadSummary { get; private set; } = string.Empty;
        public string LastLoadError { get; private set; } = string.Empty;
        public Spout2Receiver SpoutReceiver => _spoutReceiver;
        public bool IsLive2DModeRequested => RequestedMode == "live2d_spout2" || RequestedMode == "live2d";
        public bool IsSpoutWanted => IsLive2DModeRequested || _wantPortraitBubble;
        public bool IsLive2DFeedActive => _active is SpoutLive2DVisual l2d && l2d.IsLiveFeedReady;
        public bool IsBillboardActive => _active is BillboardVisual bb && bb.CurrentTexture != null;
        /// <summary>
        /// 仅平面伴侣（已接入实时画面的 Live2D 与 2D 纸片人）启用高清屏幕覆盖与屏幕侧边固定贴贴；
        /// 内置默认小鱼、自定义 3D .glb 以及 Live2D 未连上时的 3D 占位小鱼均保持原版 3D 贴脸逻辑。
        /// </summary>
        public bool UsesScreenSideAttach => IsLive2DFeedActive || IsBillboardActive;
        public Texture LivePortraitTexture =>
            _wantPortraitBubble && _spoutReceiver != null && _spoutReceiver.IsLive
                ? _spoutReceiver.PortraitTexture
                : null;

        public bool TryGetActiveFlatFeed(out Texture texture, out float aspect, out float worldHeight)
        {
            if (_active is SpoutLive2DVisual l2d && l2d.IsLiveFeedReady && _spoutReceiver != null)
            {
                texture = _spoutReceiver.FullBodyTexture;
                aspect = Mathf.Clamp(_spoutReceiver.BodyAspect, 0.35f, 1.8f);
                worldHeight = l2d.WorldBaseHeight;
                return texture != null;
            }
            if (_active is BillboardVisual bb && bb.CurrentTexture != null)
            {
                texture = bb.CurrentTexture;
                aspect = bb.CurrentAspect;
                worldHeight = bb.WorldBaseHeight;
                return true;
            }
            texture = null;
            aspect = 1f;
            worldHeight = 0.5f;
            return false;
        }

        public void SetFlatWorldQuadSuppressed(bool suppressLive2D, bool suppressBillboard)
        {
            if (_active is SpoutLive2DVisual l2d)
            {
                l2d.SetWorldQuadSuppressed(suppressLive2D);
            }
            else if (_active is BillboardVisual bb)
            {
                bb.SetWorldQuadSuppressed(suppressBillboard);
            }
        }

        public CompanionVisualManager(string pluginDir, ManualLogSource log)
        {
            _assetsDir = Path.Combine(pluginDir, "assets");
            _modelsDir = Path.Combine(pluginDir, "models");
            _log = log;
        }

        public Spout2Receiver EnsureSpoutReceiver()
        {
            if (_spoutReceiver == null)
            {
                _spoutReceiver = new Spout2Receiver(_log);
            }
            return _spoutReceiver;
        }

        public void SyncSpoutConfig(CompanionConfig cfg)
        {
            if (cfg == null) return;
            bool isLive2DVisual = IsLive2DModeRequested;
            _wantPortraitBubble = isLive2DVisual
                ? cfg.Live2DBubblePortrait.Value
                : cfg.Live2DBubblePortraitWithOtherModels.Value;

            if (!IsSpoutWanted)
            {
                _spoutReceiver?.UpdateConnection(false);
                return;
            }

            Spout2Receiver sp = EnsureSpoutReceiver();
            sp.WantedSender = cfg.SpoutSenderName.Value ?? string.Empty;
            sp.FlipY = cfg.SpoutFlipY.Value;
            sp.BodyZoom = cfg.SpoutBodyZoom.Value;
            sp.BodyCenterX = cfg.SpoutBodyCenterX.Value;
            sp.BodyCenterY = cfg.SpoutBodyCenterY.Value;
            sp.BodyAspect = cfg.SpoutBodyAspect.Value;
            sp.PortraitZoom = cfg.SpoutPortraitZoom.Value;
            sp.PortraitCenterX = cfg.SpoutPortraitCenterX.Value;
            sp.PortraitCenterY = cfg.SpoutPortraitCenterY.Value;
        }

        public void EnsureDirectories()
        {
            try
            {
                if (!Directory.Exists(_assetsDir)) Directory.CreateDirectory(_assetsDir);
                if (!Directory.Exists(_modelsDir)) Directory.CreateDirectory(_modelsDir);
            }
            catch (System.Exception ex)
            {
                _log?.LogWarning($"[Visual] 创建资源目录失败：{ex.Message}");
            }
        }

        public void Rebuild(Transform parent, string mode, string glbFileName, float scale)
        {
            DisposeActiveVisualOnly();
            RequestedMode = string.IsNullOrWhiteSpace(mode) ? "placeholder" : mode.Trim().ToLowerInvariant();
            if (RequestedMode == "live2d") RequestedMode = "live2d_spout2";
            LastLoadError = string.Empty;
            LastLoadSummary = string.Empty;

            if (RequestedMode == "live2d_spout2")
            {
                Spout2Receiver sp = EnsureSpoutReceiver();
                var l2d = new SpoutLive2DVisual(sp, CurrentBaseColor, _log);
                if (l2d.Build(parent, scale))
                {
                    _active = l2d;
                    _active.SetExpression(CurrentExpression);
                    LastLoadSummary = sp.IsLive
                        ? Loc.F("Live2D (Spout2) 已接入：{0} ({1}×{2})", "Live2D (Spout2) live: {0} ({1}x{2})", sp.ActiveSenderName, sp.SourceWidth, sp.SourceHeight)
                        : Loc.T("Live2D (Spout2) 等待 VTube Studio 输出", "Live2D (Spout2) waiting for VTube Studio");
                    _log?.LogInfo("[Visual] 当前外观模式：live2d_spout2（可选 Live2D Spout2 透明画面）。");
                    return;
                }
                l2d.Dispose();
            }
            else if (RequestedMode == "glb")
            {
                var glb = new GlbVisualLoader(_modelsDir, glbFileName, _log);
                if (glb.Build(parent, scale))
                {
                    _active = glb;
                    _active.SetExpression(CurrentExpression);
                    LastLoadSummary = Loc.F("3D 模型：{0}", "3D Model: {0}", glb.LastSummary);
                    return;
                }
                LastLoadError = glb.LastError ?? Loc.T("未找到可用的 .glb 模型，已回退。", "No usable .glb model found; fell back.");
                glb.Dispose();

                // 回退至 billboard
                var bbFallback = new BillboardVisual(_assetsDir, _log);
                if (bbFallback.Build(parent, scale))
                {
                    _active = bbFallback;
                    _active.SetExpression(CurrentExpression);
                    LastLoadSummary = Loc.T("GLB 未生效，已回退至 2D 立绘。", "GLB unavailable; fell back to 2D sprite.");
                    return;
                }
                bbFallback.Dispose();
            }
            else if (RequestedMode == "billboard")
            {
                var bb = new BillboardVisual(_assetsDir, _log);
                if (bb.Build(parent, scale))
                {
                    _active = bb;
                    _active.SetExpression(CurrentExpression);
                    LastLoadSummary = Loc.T("2D 立绘模式 · assets/", "2D Sprite · assets/");
                    return;
                }
                LastLoadError = Loc.T("assets/ 目录未找到 .png 表情立绘，已回退至默认模型。", "No .png sprites in assets/; fell back to default model.");
                bb.Dispose();
            }

            // 默认零外部依赖形象：内置默认 3D 模型（自带 5 个表情形态键 + 仅换主色保留白色肚皮/白帽/金边）
            if (GlbVisualLoader.HasEmbeddedDefaultFish())
            {
                var fish = GlbVisualLoader.CreateBuiltInFish(_log);
                fish.SetBaseColor(CurrentBaseColor);
                if (fish.Build(parent, scale))
                {
                    _active = fish;
                    _active.SetExpression(CurrentExpression);
                    LastLoadSummary = fish.LastSummary;
                    _log?.LogInfo($"[Visual] 当前外观模式：内置默认 3D 模型（配置值：{RequestedMode}）。");
                    return;
                }
                fish.Dispose();
            }

            // 应急几何兜底（正常不会走到此处）
            var placeholder = new PlaceholderVisual(_log);
            placeholder.Build(parent, scale);
            placeholder.SetBaseColor(CurrentBaseColor);
            _active = placeholder;
            _active.SetExpression(CurrentExpression);
            LastLoadSummary = Loc.T("备用几何伴侣模型", "Fallback geometric companion");
            _log?.LogInfo($"[Visual] 当前外观模式：{_active.ModeId}（配置值：{RequestedMode}）。");
        }

        public void SetBaseColor(Color color)
        {
            color.a = 1f;
            CurrentBaseColor = color;
            if (_active is GlbVisualLoader gv)
            {
                gv.SetBaseColor(color);
            }
            else if (_active is PlaceholderVisual pv)
            {
                pv.SetBaseColor(color);
            }
            else if (_active is SpoutLive2DVisual l2d)
            {
                l2d.SetBaseColor(color);
            }
        }

        public void SyncPeakWorldRendering(Character referencePlayer, bool allowCastShadows)
        {
            Transform root = _active != null ? _active.Root : null;
            if (root == null || referencePlayer == null) return;

            if (!_peakShadingAligned && !_ghostMode)
            {
                _peakShadingAligned = ShaderHelper.TryAlignVisualWithPeakPlayer(root, referencePlayer, allowCastShadows, _log);
                _lastCastShadows = allowCastShadows;
            }
            else if (_lastCastShadows != allowCastShadows)
            {
                _lastCastShadows = allowCastShadows;
                ShaderHelper.SetCompanionShadowCasting(root, allowCastShadows);
            }
        }

        public bool TryMeasureVisualBounds(Transform pivotRoot, out float bottomBelowPivot, out float totalHeight)
        {
            bottomBelowPivot = 0.13f;
            totalHeight = 0.26f;
            Transform root = _active != null ? _active.Root : null;
            if (root == null || pivotRoot == null) return false;

            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(false);
            bool hasAny = false;
            Bounds combined = default;
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || !r.enabled || r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer)
                    continue;
                Bounds b = r.bounds;
                if (b.size.sqrMagnitude < 0.000001f) continue;
                if (!hasAny)
                {
                    combined = b;
                    hasAny = true;
                }
                else
                {
                    combined.Encapsulate(b);
                }
            }

            if (!hasAny)
            {
                if (_active is SpoutLive2DVisual l2d && l2d.IsLiveFeedReady)
                {
                    totalHeight = Mathf.Clamp(l2d.WorldBaseHeight, 0.22f, 2.5f);
                    bottomBelowPivot = totalHeight * 0.5f;
                    return true;
                }
                if (_active is BillboardVisual bb && bb.CurrentTexture != null)
                {
                    totalHeight = Mathf.Clamp(bb.WorldBaseHeight, 0.22f, 2.5f);
                    bottomBelowPivot = totalHeight * 0.5f;
                    return true;
                }
                return false;
            }
            bottomBelowPivot = Mathf.Clamp(pivotRoot.position.y - combined.min.y, 0.02f, 2.5f);
            totalHeight = Mathf.Clamp(combined.size.y, 0.08f, 4.0f);
            return true;
        }

        public void SetGhostMode(bool enabled)
        {
            _ghostMode = enabled;
            Transform root = _active != null ? _active.Root : null;
            _ghostOverlay.SetActive(root, enabled, CurrentBaseColor);
        }

        public void TickSpout(bool needFullBody, bool needPortrait, bool forceConnect = false)
        {
            bool wanted = forceConnect || IsSpoutWanted;
            if (!wanted)
            {
                _spoutReceiver?.UpdateConnection(false);
                return;
            }

            Spout2Receiver sp = EnsureSpoutReceiver();
            sp.UpdateConnection(true);
            if (sp.IsLive)
            {
                bool body = needFullBody || IsLive2DModeRequested;
                bool portrait = needPortrait || _wantPortraitBubble;
                sp.RenderCrops(body, portrait);
                if (IsLive2DModeRequested)
                {
                    LastLoadSummary = Loc.F("Live2D (Spout2) 已接入：{0} ({1}×{2})", "Live2D (Spout2) live: {0} ({1}x{2})", sp.ActiveSenderName, sp.SourceWidth, sp.SourceHeight);
                }
            }
            else if (IsLive2DModeRequested)
            {
                LastLoadSummary = string.IsNullOrEmpty(sp.Problem)
                    ? Loc.T("Live2D (Spout2) 等待发送端上线", "Live2D (Spout2) waiting for sender")
                    : Loc.F("Live2D (Spout2) 等待中：{0}", "Live2D (Spout2) waiting: {0}", sp.Problem);
            }
        }

        public void Tick(float deltaTime, Vector3 velocity, Camera mainCamera)
        {
            _active?.Tick(deltaTime, velocity, mainCamera);
            if (_ghostMode)
            {
                Transform root = _active != null ? _active.Root : null;
                if (root != null && !_ghostOverlay.IsActive)
                {
                    _ghostOverlay.SetActive(root, true, CurrentBaseColor);
                }
                _ghostOverlay.Tick(deltaTime, CurrentBaseColor);
            }
        }

        public void SetExpression(string expression)
        {
            CurrentExpression = string.IsNullOrWhiteSpace(expression) ? "neutral" : expression.Trim().ToLowerInvariant();
            _active?.SetExpression(CurrentExpression);
        }

        private void DisposeActiveVisualOnly()
        {
            _peakShadingAligned = false;
            _lastCastShadows = true;
            _ghostOverlay.RestoreAndClear();
            if (_active != null)
            {
                _active.Dispose();
                _active = null;
            }
        }

        public void Dispose()
        {
            DisposeActiveVisualOnly();
            if (_spoutReceiver != null)
            {
                _spoutReceiver.Dispose();
                _spoutReceiver = null;
            }
        }
    }
}
