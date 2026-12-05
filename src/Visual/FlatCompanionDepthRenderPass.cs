using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// Unity 6 URP 后处理后原生高清 + 硬件深度遮挡渲染通道（单例 URP Pass 调度 + 共享基础资源 + 按需懒建）：
    /// - 全场无论单人还是 4 人联机，仅挂载 1 个全局 SharedUrpPassCoordinator（单次 beginCameraRendering 与单次 EnqueuePass），
    ///   共享单位 Quad 网格、地面接触阴影贴图与跨分辨率深度遮罩材质；
    /// - 远端队友伴侣若只展示说话气泡，完全不创建 5x6 曲面网格、阴影材质与多余光照采样器；
    /// - 保留原生 1:1 批量合批直出与低 RenderScale 跨分辨率硬件 Z-Buffer 遮罩合成，确保立绘与中文气泡全屏锐利且真实被草木/岩石/玩家遮挡。
    /// </summary>
    public sealed class FlatCompanionDepthRenderPass : IDisposable
    {
        private const int GridCols = 4; // 5 顶点宽
        private const int GridRows = 5; // 6 顶点高（底部加密用于柔化羽化）
        private static readonly float[] RowV = { 0.00f, 0.055f, 0.135f, 0.42f, 0.71f, 1.00f };

        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly FieldInfo UnjitteredProjField = typeof(UniversalCameraData).GetField("m_ProjectionMatrix", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly Matrix4x4 FullscreenOrthoMatrix = Matrix4x4.Ortho(-0.5f, 0.5f, -0.5f, 0.5f, 0.1f, 2.0f);
        private static readonly Matrix4x4 FullscreenQuadMatrix = Matrix4x4.Translate(new Vector3(0f, 0f, -1f));
        private static readonly Matrix4x4 MaskEdgePadMatrix = Matrix4x4.Scale(new Vector3(1.024f, 1.024f, 1f));

        // 全局共享资源与单例 URP Pass 调度器（末个实例 Dispose 时自动解绑销毁，完全兼容 F6 热重载）
        private static readonly List<FlatCompanionDepthRenderPass> ActiveInstances = new List<FlatCompanionDepthRenderPass>();
        private static readonly List<DirectDrawCommand> SharedDirectDrawBatch = new List<DirectDrawCommand>(12);
        private static SharedUrpPassCoordinator _sharedCoordinator;
        private static bool _sharedHooked;
        private static Mesh _sharedSimpleQuadMesh;
        private static Texture2D _sharedShadowTexture;
        private static Material _sharedDepthMaskWriteMaterial;
        private static Material _sharedMaskMultiplyMaterial;
        private static Material _sharedPremulCompositeMaterial;
        private static MaterialPropertyBlock _sharedBlitMpb;

        private struct DirectDrawCommand
        {
            public Mesh Mesh;
            public Material Material;
            public Matrix4x4 ModelMatrix;
        }

        private sealed class DirectBatchPassData
        {
            public List<DirectDrawCommand> Draws;
            public Matrix4x4 ViewMatrix;
            public Matrix4x4 ProjectionMatrix;
        }

        private sealed class LowResDepthDrawPassData
        {
            public Mesh Mesh;
            public Material Material;
            public Matrix4x4 ModelMatrix;
            public Matrix4x4 ViewMatrix;
            public Matrix4x4 ProjectionMatrix;
        }

        private sealed class CrispAndMaskPassData
        {
            public Mesh Mesh;
            public Material DrawMaterial;
            public Matrix4x4 ModelMatrix;
            public Matrix4x4 ViewMatrix;
            public Matrix4x4 ProjectionMatrix;

            public Mesh QuadMesh;
            public Material MaskMultiplyMaterial;
            public TextureHandle MaskTexture;
            public MaterialPropertyBlock Mpb;
        }

        private sealed class CompositePassData
        {
            public Mesh QuadMesh;
            public Material CompositeMaterial;
            public TextureHandle SourceTexture;
            public MaterialPropertyBlock Mpb;
        }

        private sealed class SharedUrpPassCoordinator : ScriptableRenderPass
        {
            public SharedUrpPassCoordinator()
            {
                renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing;
                requiresIntermediateTexture = true;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                RecordSharedRenderGraph(renderGraph, frameData);
            }

            [Obsolete("URP Compatibility Mode fallback when RenderGraph is disabled")]
            public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
            {
                ExecuteSharedLegacy(context, ref renderingData);
            }
        }

        private static Matrix4x4 GetProjectionMatrixNoJitterSafe(UniversalCameraData cameraData)
        {
            if (UnjitteredProjField != null)
            {
                try
                {
                    if (UnjitteredProjField.GetValue(cameraData) is Matrix4x4 m && m != Matrix4x4.zero)
                    {
                        return m;
                    }
                }
                catch { }
            }
            return cameraData.camera != null ? cameraData.camera.projectionMatrix : cameraData.GetProjectionMatrix(0);
        }

        private readonly ManualLogSource _log;
        private readonly string _passTag;
        private EnvironmentLightingSampler _lightingSampler;
        private EnvironmentLightingSampler _bubbleLightingSampler;

        private Mesh _companionMesh;
        private Vector3[] _companionLocalVerts;
        private Vector2[] _companionUvs;
        private Color[] _companionVertexColors;
        private bool _companionUsesVertexColor;
        private bool _companionAssetsBuilt;
        private bool _bubbleAssetsBuilt;

        private Material _material;
        private Material _bubbleMaterial;
        private Material _shadowMaterial;
        private bool _hasPendingShadow;
        private Matrix4x4 _shadowModelMatrix = Matrix4x4.identity;

        private bool _registered;
        private bool _disposed;

        private bool _hasPendingCompanion;
        private Camera _companionCamera;
        private Matrix4x4 _companionModelMatrix = Matrix4x4.identity;
        private Vector3 _companionWorldPos;
        private Vector3 _companionScale = Vector3.one;
        private float _companionSwayRollDeg;
        private bool _companionHasRotOverride;
        private float _smoothVelTiltDeg;

        private bool _hasPendingBubble;
        private Camera _bubbleCamera;
        private Matrix4x4 _bubbleModelMatrix = Matrix4x4.identity;
        private Vector3 _bubbleQuadCenter;
        private Vector3 _bubbleScale = Vector3.one;

        private Camera _lastPreparedCamera;
        private float _animTime;

        private int _lastHardwareRenderFrame = -999;
        private bool _hardwareDepthRejected;
        private bool _loggedHardwareModeOnce;
        private bool _loggedFallbackOnce;
        private bool _loggedMismatchFailOnce;

        public bool IsHardwareDepthRenderingActive => !_disposed && !_hardwareDepthRejected && (Time.frameCount - _lastHardwareRenderFrame) <= 2;
        public bool ShouldUseOverlayFallback => _disposed || _hardwareDepthRejected;
        public EnvironmentLightingSampler LightingSampler => _lightingSampler ?? (_lightingSampler = new EnvironmentLightingSampler());

        public FlatCompanionDepthRenderPass(ManualLogSource log, string passTag = null)
        {
            _log = log;
            _passTag = string.IsNullOrWhiteSpace(passTag) ? string.Empty : ("_" + passTag.Trim());
            EnsureSharedAssetsBuilt();
            RegisterInstance();
        }

        private void RegisterInstance()
        {
            if (_registered || _disposed) return;
            _registered = true;
            if (!ActiveInstances.Contains(this))
                ActiveInstances.Add(this);
            EnsureSharedHooked();
        }

        private static void EnsureSharedHooked()
        {
            if (_sharedHooked || ActiveInstances.Count == 0) return;
            if (_sharedCoordinator == null)
                _sharedCoordinator = new SharedUrpPassCoordinator();
            RenderPipelineManager.beginCameraRendering += OnSharedBeginCameraRendering;
            _sharedHooked = true;
        }

        private static void EnsureSharedAssetsBuilt()
        {
            if (_sharedBlitMpb == null)
                _sharedBlitMpb = new MaterialPropertyBlock();

            if (_sharedSimpleQuadMesh == null)
            {
                _sharedSimpleQuadMesh = new Mesh
                {
                    name = "PeakCompanion_SimpleDepthQuad",
                    hideFlags = HideFlags.DontUnloadUnusedAsset
                };
                _sharedSimpleQuadMesh.vertices = new[]
                {
                    new Vector3(-0.5f, -0.5f, 0f),
                    new Vector3( 0.5f, -0.5f, 0f),
                    new Vector3(-0.5f,  0.5f, 0f),
                    new Vector3( 0.5f,  0.5f, 0f)
                };
                _sharedSimpleQuadMesh.normals = new[]
                {
                    Vector3.back, Vector3.back, Vector3.back, Vector3.back
                };
                _sharedSimpleQuadMesh.uv = new[]
                {
                    new Vector2(0f, 0f),
                    new Vector2(1f, 0f),
                    new Vector2(0f, 1f),
                    new Vector2(1f, 1f)
                };
                _sharedSimpleQuadMesh.triangles = new[] { 0, 2, 1, 2, 3, 1 };
                _sharedSimpleQuadMesh.RecalculateBounds();
            }

            if (_sharedDepthMaskWriteMaterial == null)
            {
                Shader particlesShader = Shader.Find("Universal Render Pipeline/Particles/Unlit");
                if (particlesShader != null)
                {
                    _sharedDepthMaskWriteMaterial = CreateParticlesBlendMaterial(
                        particlesShader,
                        "PeakCompanion_DepthMaskWriteMat",
                        BlendMode.One,
                        BlendMode.Zero,
                        BlendMode.One,
                        BlendMode.Zero);

                    _sharedMaskMultiplyMaterial = CreateParticlesBlendMaterial(
                        particlesShader,
                        "PeakCompanion_MaskMultiplyMat",
                        BlendMode.Zero,
                        BlendMode.SrcAlpha,
                        BlendMode.Zero,
                        BlendMode.SrcAlpha);

                    _sharedPremulCompositeMaterial = CreateParticlesBlendMaterial(
                        particlesShader,
                        "PeakCompanion_PremulCompositeMat",
                        BlendMode.One,
                        BlendMode.OneMinusSrcAlpha,
                        BlendMode.Zero,
                        BlendMode.One);
                }
            }
        }

        private void EnsureCompanionAssetsBuilt()
        {
            if (_companionAssetsBuilt || _disposed) return;
            _companionAssetsBuilt = true;
            EnsureSharedAssetsBuilt();

            int colsV = GridCols + 1;
            int rowsV = GridRows + 1;
            int vCount = colsV * rowsV;
            _companionLocalVerts = new Vector3[vCount];
            _companionUvs = new Vector2[vCount];
            _companionVertexColors = new Color[vCount];
            Vector3[] norms = new Vector3[vCount];

            for (int r = 0; r < rowsV; r++)
            {
                float v = RowV[r];
                float y = v - 0.5f;
                for (int c = 0; c < colsV; c++)
                {
                    float u = (float)c / GridCols;
                    float x = u - 0.5f;
                    int idx = r * colsV + c;
                    _companionLocalVerts[idx] = new Vector3(x, y, 0f);
                    _companionUvs[idx] = new Vector2(u, v);
                    _companionVertexColors[idx] = Color.white;
                    norms[idx] = Vector3.back;
                }
            }

            int[] tris = new int[GridCols * GridRows * 6];
            int ti = 0;
            for (int r = 0; r < GridRows; r++)
            {
                for (int c = 0; c < GridCols; c++)
                {
                    int bl = r * colsV + c;
                    int br = bl + 1;
                    int tl = bl + colsV;
                    int tr = tl + 1;
                    tris[ti++] = bl;
                    tris[ti++] = tl;
                    tris[ti++] = br;
                    tris[ti++] = tl;
                    tris[ti++] = tr;
                    tris[ti++] = br;
                }
            }

            _companionMesh = new Mesh
            {
                name = "PeakCompanion_SubdividedLitQuad",
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };
            _companionMesh.MarkDynamic();
            _companionMesh.vertices = _companionLocalVerts;
            _companionMesh.normals = norms;
            _companionMesh.uv = _companionUvs;
            _companionMesh.colors = _companionVertexColors;
            _companionMesh.triangles = tris;
            _companionMesh.RecalculateBounds();

            Shader compShader = Shader.Find("Universal Render Pipeline/Particles/Unlit");
            if (compShader != null)
            {
                _material = CreateParticlesUnlitMaterial(compShader, "PeakCompanion_FlatLitDepthMat");
                _companionUsesVertexColor = true;
            }
            else
            {
                Shader spShader = Shader.Find("Sprites/Default");
                if (spShader != null)
                {
                    _material = CreateTransparentDepthMaterial(spShader, "PeakCompanion_FlatSpriteDepthMat");
                    _companionUsesVertexColor = true;
                }
                else
                {
                    Shader fallbackShader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("UI/Default");
                    if (fallbackShader != null)
                    {
                        _material = CreateTransparentDepthMaterial(fallbackShader, "PeakCompanion_FlatFallbackDepthMat");
                        _companionUsesVertexColor = false;
                    }
                }
            }

            Shader shadowShader =
                Shader.Find("Universal Render Pipeline/Particles/Unlit") ??
                Shader.Find("Sprites/Default") ??
                Shader.Find("Universal Render Pipeline/Unlit") ??
                Shader.Find("UI/Default");
            if (shadowShader != null)
            {
                bool useParticles = shadowShader.name.IndexOf("Particles/Unlit", StringComparison.OrdinalIgnoreCase) >= 0;
                if (_sharedShadowTexture == null)
                    _sharedShadowTexture = BuildRadialShadowTexture(64);
                _shadowMaterial = useParticles
                    ? CreateParticlesUnlitMaterial(shadowShader, "PeakCompanion_GroundShadowMat")
                    : CreateTransparentDepthMaterial(shadowShader, "PeakCompanion_GroundShadowMat");
                if (_shadowMaterial != null && _sharedShadowTexture != null)
                {
                    if (_shadowMaterial.HasProperty("_BaseMap")) _shadowMaterial.SetTexture("_BaseMap", _sharedShadowTexture);
                    if (_shadowMaterial.HasProperty("_MainTex")) _shadowMaterial.SetTexture("_MainTex", _sharedShadowTexture);
                }
            }
        }

        private void EnsureBubbleAssetsBuilt()
        {
            if (_bubbleAssetsBuilt || _disposed) return;
            _bubbleAssetsBuilt = true;
            EnsureSharedAssetsBuilt();

            Shader bubbleShader =
                Shader.Find("Universal Render Pipeline/Particles/Unlit") ??
                Shader.Find("Sprites/Default") ??
                Shader.Find("Universal Render Pipeline/Unlit") ??
                Shader.Find("UI/Default");
            if (bubbleShader != null)
            {
                bool useParticles = bubbleShader.name.IndexOf("Particles/Unlit", StringComparison.OrdinalIgnoreCase) >= 0;
                _bubbleMaterial = useParticles
                    ? CreateParticlesUnlitMaterial(bubbleShader, "PeakCompanion_BubbleDepthMat")
                    : CreateTransparentDepthMaterial(bubbleShader, "PeakCompanion_BubbleDepthMat");
            }
        }

        private static Texture2D BuildRadialShadowTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                name = "PeakCompanion_SoftGroundShadow",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };
            Color[] pixels = new Color[size * size];
            float invHalf = 2f / (size - 1);
            for (int y = 0; y < size; y++)
            {
                float ny = y * invHalf - 1f;
                for (int x = 0; x < size; x++)
                {
                    float nx = x * invHalf - 1f;
                    float r2 = nx * nx + ny * ny;
                    float a = r2 >= 1f ? 0f : Mathf.Exp(-3.4f * r2) * (1f - r2);
                    pixels[y * size + x] = new Color(0.05f, 0.07f, 0.11f, Mathf.Clamp01(a));
                }
            }
            tex.SetPixels(pixels);
            tex.Apply(false, true);
            return tex;
        }

        private static Material CreateParticlesUnlitMaterial(Shader shader, string name)
        {
            return CreateParticlesBlendMaterial(
                shader,
                name,
                BlendMode.SrcAlpha,
                BlendMode.OneMinusSrcAlpha,
                BlendMode.One,
                BlendMode.OneMinusSrcAlpha);
        }

        private static Material CreateParticlesBlendMaterial(
            Shader shader,
            string name,
            BlendMode srcColor,
            BlendMode dstColor,
            BlendMode srcAlpha,
            BlendMode dstAlpha)
        {
            var mat = new Material(shader)
            {
                name = name,
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };
            if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f); // Transparent
            if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", 0f);     // Alpha
            if (mat.HasProperty("_ColorMode")) mat.SetFloat("_ColorMode", 0f); // Multiply
            if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)srcColor);
            if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)dstColor);
            if (mat.HasProperty("_SrcBlendAlpha")) mat.SetFloat("_SrcBlendAlpha", (float)srcAlpha);
            if (mat.HasProperty("_DstBlendAlpha")) mat.SetFloat("_DstBlendAlpha", (float)dstAlpha);
            if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
            if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 0f);       // Double-sided
            if (mat.HasProperty("_SoftParticlesEnabled")) mat.SetFloat("_SoftParticlesEnabled", 0f);
            if (mat.HasProperty("_CameraFadingEnabled")) mat.SetFloat("_CameraFadingEnabled", 0f);
            if (mat.HasProperty("_DistortionEnabled")) mat.SetFloat("_DistortionEnabled", 0f);
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", Texture2D.whiteTexture);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", Texture2D.whiteTexture);
            mat.SetOverrideTag("RenderType", "Transparent");
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            mat.DisableKeyword("_ALPHAMODULATE_ON");
            mat.DisableKeyword("_COLOROVERLAY_ON");
            mat.DisableKeyword("_COLORCOLOR_ON");
            mat.DisableKeyword("_COLORADDSUBDIFF_ON");
            mat.DisableKeyword("_SOFTPARTICLES_ON");
            mat.DisableKeyword("_FADING_ON");
            mat.DisableKeyword("FOG_LINEAR");
            mat.DisableKeyword("FOG_EXP");
            mat.DisableKeyword("FOG_EXP2");
            mat.renderQueue = (int)RenderQueue.Transparent;
            ShaderHelper.ApplyColor(mat, Color.white);
            return mat;
        }

        private static Material CreateTransparentDepthMaterial(Shader shader, string name)
        {
            var mat = new Material(shader)
            {
                name = name,
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };

            bool isUrpUnlit = shader.name.IndexOf("Universal Render Pipeline/Unlit", StringComparison.OrdinalIgnoreCase) >= 0;
            if (isUrpUnlit)
            {
                if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f); // Transparent
                if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", 0f);     // Alpha
                if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                if (mat.HasProperty("_SrcBlendAlpha")) mat.SetFloat("_SrcBlendAlpha", (float)BlendMode.One);
                if (mat.HasProperty("_DstBlendAlpha")) mat.SetFloat("_DstBlendAlpha", (float)BlendMode.OneMinusSrcAlpha);
                if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
                if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 0f);       // Double-sided
                mat.SetOverrideTag("RenderType", "Transparent");
                mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.renderQueue = (int)RenderQueue.Transparent;
            }
            ShaderHelper.ApplyColor(mat, Color.white);
            return mat;
        }

        /// <summary>
        /// 更新本帧世界空间平面伴侣的 3D 变换、逐顶点真实方向光/火光/阴影、腰部底边柔化羽化与地面投影。
        /// 支持传入 worldRotationOverride（受击物理眩晕翻滚/落地倒伏/抛掷飞出时由真实 3D 物理刚体驱动朝向，不再死盯镜头）。
        /// </summary>
        public void PrepareWorldQuad(
            Texture texture,
            float aspect,
            Vector3 worldCenterPos,
            float worldHeight,
            Camera activeCam,
            Vector3 velocity,
            float extraRollDeg,
            bool ghostMode,
            Color baseColor,
            bool isCutscene,
            int shadowOccludeMask,
            float dt,
            Color? extraTint = null,
            bool featherBottomEdge = true,
            Quaternion? worldRotationOverride = null,
            bool suppressGroundShadow = false)
        {
            if (_disposed || texture == null || activeCam == null)
            {
                ClearCompanionPending();
                return;
            }
            EnsureCompanionAssetsBuilt();
            if (_material == null || _companionMesh == null)
            {
                ClearCompanionPending();
                return;
            }

            float safeDt = Mathf.Clamp(dt, 0.0001f, 0.1f);
            _animTime += safeDt;

            Vector3 toQuad = worldCenterPos - activeCam.transform.position;
            float dist = toQuad.magnitude;
            if (dist < 0.12f || dist > 45f)
            {
                ClearCompanionPending();
                return;
            }

            Vector3 forwardDir = toQuad / dist;
            float sway = Mathf.Sin(_animTime * 1.9f) * 1.6f;
            float rawVelTilt = Mathf.Clamp(-Vector3.Dot(velocity, activeCam.transform.right) * 1.35f, -6.5f, 6.5f);
            if (Mathf.Abs(rawVelTilt) < 0.12f) rawVelTilt = 0f;
            _smoothVelTiltDeg = Mathf.Lerp(_smoothVelTiltDeg, rawVelTilt, 1f - Mathf.Exp(-9.5f * safeDt));

            float combinedRollDeg = sway + _smoothVelTiltDeg + extraRollDeg;
            Quaternion finalRot = worldRotationOverride.HasValue
                ? worldRotationOverride.Value
                : ComputeUprightStandeeRotation(forwardDir, activeCam.transform.up, combinedRollDeg);

            float safeAspect = Mathf.Clamp(aspect, 0.35f, 1.85f);
            float safeHeight = Mathf.Clamp(worldHeight, 0.22f, 2.4f);
            Vector3 scale = new Vector3(safeHeight * safeAspect, safeHeight, 1f);

            _companionWorldPos = worldCenterPos;
            _companionScale = scale;
            _companionSwayRollDeg = combinedRollDeg;
            _companionHasRotOverride = worldRotationOverride.HasValue;
            _companionModelMatrix = Matrix4x4.TRS(worldCenterPos, finalRot, scale);
            TrackActiveCamera(activeCam);
            _companionCamera = activeCam;

            // 2) 采样真实 3D 光照场（半球环境光 + 太阳/山体阴影 + 周边 4 盏篝火/提灯 + 大气雾）
            EnvironmentLightField lightField = LightingSampler.SampleLightingField(worldCenterPos, dist, shadowOccludeMask, isCutscene, safeDt);
            bool materialUsesUrpFog = _material.shader != null &&
                _material.shader.name.IndexOf("Universal Render Pipeline/", StringComparison.OrdinalIgnoreCase) >= 0;
            if (materialUsesUrpFog)
            {
                SyncFogKeywords(_material);
            }
            bool applyCpuFog = !materialUsesUrpFog || !RenderSettings.fog;

            float distFade = dist <= 30f ? 1f : Mathf.Clamp01(1f - (dist - 30f) / 14f);
            Color modTint = extraTint ?? Color.white;
            bool isLinearSpace = QualitySettings.activeColorSpace == ColorSpace.Linear;

            if (_companionUsesVertexColor)
            {
                // 逐顶点计算温和曲面法线与 3D 方向受光 + 底部腰线柔化羽化（双面翻滚时自动翻转法线朝向当前可见面！）
                Vector3 quadRight = finalRot * Vector3.right;
                Vector3 quadUp = finalRot * Vector3.up;
                Vector3 quadBack = -(finalRot * Vector3.forward);
                if (Vector3.Dot(quadBack, -forwardDir) < 0f)
                {
                    quadBack = -quadBack;
                }

                float ghostPulse = ghostMode ? (0.5f + 0.5f * Mathf.Sin(_animTime * 2.1f)) : 1f;
                Color spectral = ghostMode ? Color.Lerp(baseColor, new Color(0.76f, 0.95f, 1.0f, 1f), 0.62f) : Color.white;
                float baseAlpha = ghostMode ? Mathf.Lerp(0.50f, 0.72f, ghostPulse) * distFade : distFade;

                int colsV = GridCols + 1;
                int rowsV = GridRows + 1;
                for (int r = 0; r < rowsV; r++)
                {
                    float v = RowV[r];
                    float ny = (v - 0.5f) * 2f; // -1..+1
                    // 底部 13.5% 柔化羽化：让半身 Live2D 的腰线自然融进空气/草丛，不再出现生硬水平黑刀口
                    float bottomFade = 1f;
                    if (featherBottomEdge)
                    {
                        if (r == 0) bottomFade = 0.0f;
                        else if (r == 1) bottomFade = 0.52f;
                        else bottomFade = 1.0f;
                    }

                    for (int c = 0; c < colsV; c++)
                    {
                        int idx = r * colsV + c;
                        float u = (float)c / GridCols;
                        float nx = (u - 0.5f) * 2f; // -1..+1

                        Vector3 localV = _companionLocalVerts[idx];
                        Vector3 worldV = _companionModelMatrix.MultiplyPoint3x4(localV);

                        // 柔和球面法线：左右微鼓承接斜射阳光与提灯火光，头顶略朝上承接天空与正午日光
                        Vector3 domedNormal = (quadBack * 0.88f + quadRight * (nx * 0.58f) + quadUp * (ny * 0.34f + 0.16f)).normalized;
                        Color vLit = EnvironmentLightingSampler.EvaluateVertexLighting(worldV, domedNormal, in lightField, applyCpuFog);
                        vLit *= modTint;

                        if (ghostMode)
                        {
                            vLit = Color.Lerp(vLit, spectral, 0.72f);
                        }

                        // 底部四角再略微柔收，使半身轮廓更圆润自然
                        float cornerFade = (featherBottomEdge && r == 1 && (c == 0 || c == GridCols)) ? 0.72f : 1f;
                        float alpha = Mathf.Clamp01(baseAlpha * bottomFade * cornerFade);

                        Color upload = isLinearSpace ? vLit.linear : vLit;
                        upload.a = alpha;
                        _companionVertexColors[idx] = upload;
                    }
                }
                _companionMesh.colors = _companionVertexColors;
                ShaderHelper.ApplyColor(_material, Color.white);
            }
            else
            {
                Color finalColor = lightField.AverageTint * modTint;
                if (applyCpuFog && lightField.FogFactor > 0.02f)
                {
                    finalColor = Color.Lerp(finalColor, lightField.FogColor, lightField.FogFactor * 0.68f);
                }
                if (ghostMode)
                {
                    float pulse = 0.5f + 0.5f * Mathf.Sin(_animTime * 2.1f);
                    Color spectral = Color.Lerp(baseColor, new Color(0.76f, 0.95f, 1.0f, 1f), 0.62f);
                    finalColor = Color.Lerp(finalColor, spectral, 0.72f);
                    finalColor.a = Mathf.Lerp(0.50f, 0.72f, pulse) * distFade;
                }
                else
                {
                    finalColor.a = distFade;
                }
                ShaderHelper.ApplyColor(_material, finalColor);
            }

            if (_material.HasProperty("_BaseMap") && _material.GetTexture("_BaseMap") != texture)
                _material.SetTexture("_BaseMap", texture);
            if (_material.HasProperty("_MainTex") && _material.GetTexture("_MainTex") != texture)
                _material.SetTexture("_MainTex", texture);

            // 3) 真实 3D 地面接触阴影投影：向脚下地形/岩石/草地投射柔和接触影，瞬间建立空间落地锚点！（贴地倒伏时关闭悬空投影）
            if (suppressGroundShadow)
            {
                _hasPendingShadow = false;
            }
            else
            {
                UpdateGroundContactShadow(worldCenterPos, safeHeight, safeAspect, distFade, ghostMode, isCutscene, shadowOccludeMask, in lightField);
            }

            _hasPendingCompanion = true;
            RegisterInstance();
        }

        private void UpdateGroundContactShadow(
            Vector3 worldCenterPos,
            float quadHeight,
            float quadAspect,
            float distFade,
            bool ghostMode,
            bool isCutscene,
            int shadowOccludeMask,
            in EnvironmentLightField lightField)
        {
            _hasPendingShadow = false;
            if (ghostMode || isCutscene || _shadowMaterial == null || _sharedSimpleQuadMesh == null || distFade <= 0.05f)
                return;

            try
            {
                Vector3 rayStart = worldCenterPos + Vector3.up * 0.06f;
                float maxDrop = 4.2f;
                if (!Physics.Raycast(rayStart, Vector3.down, out RaycastHit hit, maxDrop, shadowOccludeMask, QueryTriggerInteraction.Ignore))
                    return;

                float heightAbove = Mathf.Max(0f, hit.distance - quadHeight * 0.35f);
                float heightFade = 1f - Mathf.Clamp01(heightAbove / 3.4f);
                heightFade *= heightFade;
                if (heightFade <= 0.02f) return;

                // 日照越强投影越清晰，身处深阴影/黑夜时柔和减淡避免地上出现违和黑圈
                float lightStrength = Mathf.Lerp(0.28f, 1.0f, Mathf.Clamp01(lightField.ShadowFactor));
                float ambLuma = lightField.AverageTint.r * 0.3f + lightField.AverageTint.g * 0.59f + lightField.AverageTint.b * 0.11f;
                float nightAtten = Mathf.Clamp01((ambLuma - 0.12f) / 0.45f);
                float shadowAlpha = 0.44f * heightFade * lightStrength * Mathf.Lerp(0.25f, 1.0f, nightAtten) * distFade;
                if (shadowAlpha <= 0.015f) return;

                Vector3 n = hit.normal.sqrMagnitude > 0.001f ? hit.normal.normalized : Vector3.up;
                Vector3 pos = hit.point + n * 0.026f;
                Quaternion rot = Quaternion.FromToRotation(Vector3.back, n);
                float radius = Mathf.Clamp(quadHeight * quadAspect * 0.72f, 0.28f, 0.88f) * (1f + heightAbove * 0.16f);

                _shadowModelMatrix = Matrix4x4.TRS(pos, rot, new Vector3(radius, radius, 1f));
                ShaderHelper.ApplyColor(_shadowMaterial, new Color(1f, 1f, 1f, shadowAlpha));
                _hasPendingShadow = true;
            }
            catch
            {
                _hasPendingShadow = false;
            }
        }

        /// <summary>
        /// 更新本帧世界空间说话气泡（离屏高精度烘焙 RT）的 3D 位置、真实深度遮挡与柔和环境光雾融入。
        /// 适用于所有伴侣外观（3D 小鱼、自定义 .glb、Live2D 与 2D 纸片人）。
        /// </summary>
        public void PrepareBubbleQuad(
            Texture bubbleRt,
            float rtAspect,
            Vector3 bubbleBottomWorldPos,
            Camera activeCam,
            float fadeAlpha,
            bool isCutscene,
            int shadowOccludeMask,
            float dt)
        {
            if (_disposed || bubbleRt == null || activeCam == null || fadeAlpha <= 0.005f)
            {
                ClearBubblePending();
                return;
            }
            EnsureBubbleAssetsBuilt();
            if (_bubbleMaterial == null || _sharedSimpleQuadMesh == null)
            {
                ClearBubblePending();
                return;
            }

            Vector3 camPos = activeCam.transform.position;
            Vector3 toAnchor = bubbleBottomWorldPos - camPos;
            float dist = toAnchor.magnitude;
            if (dist < 0.16f || dist > 28f)
            {
                ClearBubblePending();
                return;
            }

            float safeAspect = Mathf.Clamp(rtAspect, 1.0f, 3.6f);
            float worldW = Mathf.Clamp(0.68f + dist * 0.125f, 0.62f, 2.35f);
            float worldH = worldW / safeAspect;

            Vector3 quadCenter = bubbleBottomWorldPos + Vector3.up * (worldH * 0.5f);
            Vector3 toCenter = quadCenter - camPos;
            float centerDist = toCenter.magnitude;
            if (centerDist < 0.14f)
            {
                ClearBubblePending();
                return;
            }

            Quaternion faceRot = Quaternion.LookRotation(toCenter / centerDist, activeCam.transform.up);
            _bubbleQuadCenter = quadCenter;
            _bubbleScale = new Vector3(worldW, worldH, 1f);
            _bubbleModelMatrix = Matrix4x4.TRS(quadCenter, faceRot, _bubbleScale);
            TrackActiveCamera(activeCam);
            _bubbleCamera = activeCam;

            float safeDt = Mathf.Clamp(dt, 0.0001f, 0.1f);
            if (_bubbleLightingSampler == null) _bubbleLightingSampler = new EnvironmentLightingSampler();
            Color rawLit = _bubbleLightingSampler.SampleLightingTint(quadCenter, shadowOccludeMask, isCutscene, safeDt);
            Color readableLit = new Color(
                Mathf.Max(rawLit.r, 0.36f),
                Mathf.Max(rawLit.g, 0.38f),
                Mathf.Max(rawLit.b, 0.44f),
                1f);
            Color bubbleTint = Color.Lerp(Color.white, readableLit, 0.82f);

            EnvironmentLightingSampler.SampleFog(quadCenter, centerDist, out Color fogColor, out float fogFactor);
            SyncFogKeywords(_bubbleMaterial);
            if (fogFactor > 0.02f && !RenderSettings.fog)
            {
                bubbleTint = Color.Lerp(bubbleTint, fogColor, fogFactor * 0.55f);
            }

            float distFade = centerDist <= 22f ? 1f : Mathf.Clamp01(1f - (centerDist - 22f) / 6f);
            bubbleTint.a = Mathf.Clamp01(fadeAlpha) * distFade;

            if (_bubbleMaterial.HasProperty("_BaseMap") && _bubbleMaterial.GetTexture("_BaseMap") != bubbleRt)
                _bubbleMaterial.SetTexture("_BaseMap", bubbleRt);
            if (_bubbleMaterial.HasProperty("_MainTex") && _bubbleMaterial.GetTexture("_MainTex") != bubbleRt)
                _bubbleMaterial.SetTexture("_MainTex", bubbleRt);
            ShaderHelper.ApplyColor(_bubbleMaterial, bubbleTint);

            _hasPendingBubble = true;
            RegisterInstance();
        }

        private void TrackActiveCamera(Camera activeCam)
        {
            if (_lastPreparedCamera != activeCam)
            {
                _lastPreparedCamera = activeCam;
                _hardwareDepthRejected = false;
                _loggedFallbackOnce = false;
                _loggedMismatchFailOnce = false;
            }
        }

        public void ClearPending()
        {
            ClearCompanionPending();
            ClearBubblePending();
        }

        public void ClearCompanionPending()
        {
            _hasPendingCompanion = false;
            _hasPendingShadow = false;
            _companionCamera = null;
        }

        public void ClearBubblePending()
        {
            _hasPendingBubble = false;
            _bubbleCamera = null;
        }

        private static void SyncFogKeywords(Material mat)
        {
            if (mat == null) return;
            if (!RenderSettings.fog)
            {
                mat.DisableKeyword("FOG_LINEAR");
                mat.DisableKeyword("FOG_EXP");
                mat.DisableKeyword("FOG_EXP2");
                return;
            }

            switch (RenderSettings.fogMode)
            {
                case FogMode.Linear:
                    mat.EnableKeyword("FOG_LINEAR");
                    mat.DisableKeyword("FOG_EXP");
                    mat.DisableKeyword("FOG_EXP2");
                    break;
                case FogMode.Exponential:
                    mat.DisableKeyword("FOG_LINEAR");
                    mat.EnableKeyword("FOG_EXP");
                    mat.DisableKeyword("FOG_EXP2");
                    break;
                default:
                    mat.DisableKeyword("FOG_LINEAR");
                    mat.DisableKeyword("FOG_EXP");
                    mat.EnableKeyword("FOG_EXP2");
                    break;
            }
        }

        private static Quaternion ComputeUprightStandeeRotation(Vector3 forwardDir, Vector3 camUp, float rollDeg)
        {
            // 正常悬停/跟随状态：柔和柱面直立朝向——水平面向镜头但俯仰倾角限制在 ±26°，
            // 让 2D 伴侣在 3D 场景中保持挺拔立体的空间站姿，不再俯视/仰视时平躺像贴纸。
            Vector3 horiz = new Vector3(forwardDir.x, 0f, forwardDir.z);
            float horizLen = horiz.magnitude;
            if (horizLen > 0.12f)
            {
                Vector3 horizDir = horiz / horizLen;
                float rawPitchRad = Mathf.Atan2(forwardDir.y, horizLen);
                float clampedPitchRad = Mathf.Clamp(rawPitchRad, -26f * Mathf.Deg2Rad, 26f * Mathf.Deg2Rad);
                float pitchBlend = Mathf.Clamp01((horizLen - 0.12f) / 0.25f);
                float usePitch = Mathf.Lerp(rawPitchRad * 0.65f, clampedPitchRad, pitchBlend);
                Vector3 uprightDir = (horizDir * Mathf.Cos(usePitch) + Vector3.up * Mathf.Sin(usePitch)).normalized;
                Quaternion faceRot = Quaternion.LookRotation(uprightDir, Vector3.up);
                return faceRot * Quaternion.Euler(0f, 0f, rollDeg);
            }
            Quaternion fallbackRot = Quaternion.LookRotation(forwardDir, camUp);
            return fallbackRot * Quaternion.Euler(0f, 0f, rollDeg);
        }

        private void RefreshMatricesForFinalCamera(Camera camera)
        {
            if (camera == null) return;
            Vector3 camPos = camera.transform.position;
            Vector3 camUp = camera.transform.up;

            if (_hasPendingCompanion && camera == _companionCamera && !_companionHasRotOverride)
            {
                Vector3 toQuad = _companionWorldPos - camPos;
                float dist = toQuad.magnitude;
                if (dist >= 0.12f)
                {
                    Quaternion rot = ComputeUprightStandeeRotation(toQuad / dist, camUp, _companionSwayRollDeg);
                    _companionModelMatrix = Matrix4x4.TRS(_companionWorldPos, rot, _companionScale);
                }
            }

            if (_hasPendingBubble && camera == _bubbleCamera)
            {
                Vector3 toBubble = _bubbleQuadCenter - camPos;
                float dist = toBubble.magnitude;
                if (dist >= 0.14f)
                {
                    Quaternion rot = Quaternion.LookRotation(toBubble / dist, camUp);
                    _bubbleModelMatrix = Matrix4x4.TRS(_bubbleQuadCenter, rot, _bubbleScale);
                }
            }
        }

        private bool WantsCamera(Camera camera)
        {
            if (_disposed || camera == null) return false;
            bool wantCompanion = _hasPendingCompanion && camera == _companionCamera && _material != null && _companionMesh != null;
            bool wantBubble = _hasPendingBubble && camera == _bubbleCamera && _bubbleMaterial != null;
            return wantCompanion || wantBubble;
        }

        private static void OnSharedBeginCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            if (camera == null || ActiveInstances.Count == 0 || _sharedCoordinator == null) return;

            bool anyWant = false;
            for (int i = 0; i < ActiveInstances.Count; i++)
            {
                FlatCompanionDepthRenderPass inst = ActiveInstances[i];
                if (inst == null || !inst.WantsCamera(camera)) continue;
                inst.RefreshMatricesForFinalCamera(camera);
                anyWant = true;
            }
            if (!anyWant) return;

            try
            {
                UniversalAdditionalCameraData uacd = camera.GetUniversalAdditionalCameraData();
                if (uacd != null && uacd.scriptableRenderer != null)
                {
                    uacd.scriptableRenderer.EnqueuePass(_sharedCoordinator);
                }
            }
            catch { }
        }

        private static void RecordSharedRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            if (_sharedSimpleQuadMesh == null || ActiveInstances.Count == 0) return;

            UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
            if (cameraData == null || cameraData.camera == null) return;
            Camera cam = cameraData.camera;

            bool anyForCam = false;
            for (int i = 0; i < ActiveInstances.Count; i++)
            {
                if (ActiveInstances[i] != null && ActiveInstances[i].WantsCamera(cam))
                {
                    anyForCam = true;
                    break;
                }
            }
            if (!anyForCam) return;

            UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
            if (resourceData == null) return;

            TextureHandle colorTarget = resourceData.activeColorTexture;
            TextureHandle rawDepth = resourceData.isActiveTargetBackBuffer
                ? resourceData.activeDepthTexture
                : (resourceData.cameraDepth.IsValid() ? resourceData.cameraDepth : resourceData.activeDepthTexture);

            if (!colorTarget.IsValid() || !rawDepth.IsValid())
            {
                for (int i = 0; i < ActiveInstances.Count; i++)
                {
                    FlatCompanionDepthRenderPass inst = ActiveInstances[i];
                    if (inst == null || !inst.WantsCamera(cam)) continue;
                    inst._hardwareDepthRejected = true;
                    inst.LogFallbackOnce("color/depth TextureHandle 无效");
                }
                return;
            }

            TextureDesc colorDesc = renderGraph.GetTextureDesc(colorTarget);
            TextureDesc depthDesc = renderGraph.GetTextureDesc(rawDepth);
            bool sizeOrMsaaMismatch =
                colorDesc.width != depthDesc.width ||
                colorDesc.height != depthDesc.height ||
                colorDesc.msaaSamples != depthDesc.msaaSamples;

            Matrix4x4 viewMat = cameraData.GetViewMatrix(0);
            Matrix4x4 projMatDepth = cameraData.GetProjectionMatrix(0);
            Matrix4x4 projMatClean = GetProjectionMatrixNoJitterSafe(cameraData);

            if (!sizeOrMsaaMismatch)
            {
                SharedDirectDrawBatch.Clear();
                for (int i = 0; i < ActiveInstances.Count; i++)
                {
                    FlatCompanionDepthRenderPass inst = ActiveInstances[i];
                    if (inst == null || !inst.WantsCamera(cam)) continue;
                    inst._hardwareDepthRejected = false;
                    inst._lastHardwareRenderFrame = Time.frameCount;

                    bool drawCompanion = inst._hasPendingCompanion && cam == inst._companionCamera && inst._material != null && inst._companionMesh != null;
                    bool drawShadow = drawCompanion && inst._hasPendingShadow && inst._shadowMaterial != null;
                    bool drawBubble = inst._hasPendingBubble && cam == inst._bubbleCamera && inst._bubbleMaterial != null;

                    if (drawShadow)
                        SharedDirectDrawBatch.Add(new DirectDrawCommand { Mesh = _sharedSimpleQuadMesh, Material = inst._shadowMaterial, ModelMatrix = inst._shadowModelMatrix });
                    if (drawCompanion)
                        SharedDirectDrawBatch.Add(new DirectDrawCommand { Mesh = inst._companionMesh, Material = inst._material, ModelMatrix = inst._companionModelMatrix });
                    if (drawBubble)
                        SharedDirectDrawBatch.Add(new DirectDrawCommand { Mesh = _sharedSimpleQuadMesh, Material = inst._bubbleMaterial, ModelMatrix = inst._bubbleModelMatrix });

                    if (!inst._loggedHardwareModeOnce)
                    {
                        inst._loggedHardwareModeOnce = true;
                        inst._log?.LogInfo(
                            $"[Visual:FlatDepthPass] 已激活共享 1:1 硬件深度遮挡通道（{colorDesc.width}x{colorDesc.height}, msaa={colorDesc.msaaSamples}, tag={inst._passTag}）");
                    }
                }

                if (SharedDirectDrawBatch.Count == 0) return;

                using (var builder = renderGraph.AddRasterRenderPass<DirectBatchPassData>("PeakCompanion_SharedFlatDepthPass", out DirectBatchPassData passData))
                {
                    passData.Draws = SharedDirectDrawBatch;
                    passData.ViewMatrix = viewMat;
                    passData.ProjectionMatrix = projMatClean;

                    builder.SetRenderAttachment(colorTarget, 0, AccessFlags.Write);
                    builder.SetRenderAttachmentDepth(rawDepth, AccessFlags.Read);
                    builder.AllowPassCulling(false);

                    builder.SetRenderFunc(static (DirectBatchPassData data, RasterGraphContext ctx) =>
                    {
                        ctx.cmd.SetViewProjectionMatrices(data.ViewMatrix, data.ProjectionMatrix);
                        List<DirectDrawCommand> draws = data.Draws;
                        for (int i = 0; i < draws.Count; i++)
                        {
                            DirectDrawCommand d = draws[i];
                            if (d.Mesh != null && d.Material != null)
                            {
                                ctx.cmd.DrawMesh(d.Mesh, d.ModelMatrix, d.Material, 0, 0);
                            }
                        }
                    });
                }
                return;
            }

            if (resourceData.isActiveTargetBackBuffer ||
                _sharedDepthMaskWriteMaterial == null ||
                _sharedMaskMultiplyMaterial == null ||
                _sharedPremulCompositeMaterial == null)
            {
                for (int i = 0; i < ActiveInstances.Count; i++)
                {
                    FlatCompanionDepthRenderPass inst = ActiveInstances[i];
                    if (inst == null || !inst.WantsCamera(cam)) continue;
                    inst._hardwareDepthRejected = true;
                    inst.LogFallbackOnce($"color({colorDesc.width}x{colorDesc.height}, msaa={colorDesc.msaaSamples}) != depth({depthDesc.width}x{depthDesc.height}, msaa={depthDesc.msaaSamples}), backBuffer={resourceData.isActiveTargetBackBuffer}");
                }
                return;
            }

            GraphicsFormat crispFormat = ResolveCrispLayerFormat(colorDesc.format);
            for (int i = 0; i < ActiveInstances.Count; i++)
            {
                FlatCompanionDepthRenderPass inst = ActiveInstances[i];
                if (inst == null || !inst.WantsCamera(cam)) continue;

                try
                {
                    bool drawCompanion = inst._hasPendingCompanion && cam == inst._companionCamera && inst._material != null && inst._companionMesh != null;
                    bool drawShadow = drawCompanion && inst._hasPendingShadow && inst._shadowMaterial != null;
                    bool drawBubble = inst._hasPendingBubble && cam == inst._bubbleCamera && inst._bubbleMaterial != null;

                    if (drawShadow)
                    {
                        RecordLowResDepthLayer(
                            renderGraph, colorTarget, rawDepth, depthDesc,
                            viewMat, projMatDepth, _sharedSimpleQuadMesh, inst._shadowModelMatrix, inst._shadowMaterial,
                            "Shadow" + inst._passTag);
                    }
                    if (drawCompanion)
                    {
                        RecordCrispDepthMaskedLayer(
                            renderGraph, colorTarget, rawDepth, colorDesc, depthDesc, crispFormat,
                            viewMat, projMatDepth, projMatClean, inst._companionMesh, inst._companionModelMatrix, inst._material,
                            "Companion" + inst._passTag);
                    }
                    if (drawBubble)
                    {
                        RecordCrispDepthMaskedLayer(
                            renderGraph, colorTarget, rawDepth, colorDesc, depthDesc, crispFormat,
                            viewMat, projMatDepth, projMatClean, _sharedSimpleQuadMesh, inst._bubbleModelMatrix, inst._bubbleMaterial,
                            "Bubble" + inst._passTag);
                    }

                    inst._hardwareDepthRejected = false;
                    inst._lastHardwareRenderFrame = Time.frameCount;
                    if (!inst._loggedHardwareModeOnce)
                    {
                        inst._loggedHardwareModeOnce = true;
                        inst._log?.LogInfo(
                            $"[Visual:FlatDepthPass] 已激活共享跨分辨率硬件深度遮罩通道（{depthDesc.width}x{depthDesc.height} -> {colorDesc.width}x{colorDesc.height}[{crispFormat}], tag={inst._passTag}）");
                    }
                }
                catch (Exception ex)
                {
                    if (!inst._loggedMismatchFailOnce)
                    {
                        inst._loggedMismatchFailOnce = true;
                        inst._log?.LogWarning($"[Visual:FlatDepthPass] 跨分辨率硬件深度遮罩通道异常，将安全回退覆盖层: {ex.Message}");
                    }
                    inst._hardwareDepthRejected = true;
                    inst.LogFallbackOnce($"深度遮罩合成异常: {ex.Message}");
                }
            }
        }

        private static GraphicsFormat ResolveCrispLayerFormat(GraphicsFormat colorFmt)
        {
            if (SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, GraphicsFormatUsage.Render) &&
                SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, GraphicsFormatUsage.Sample))
            {
                return GraphicsFormat.R16G16B16A16_SFloat;
            }
            return GraphicsFormatUtility.IsSRGBFormat(colorFmt)
                ? GraphicsFormat.R8G8B8A8_SRGB
                : GraphicsFormat.R8G8B8A8_UNorm;
        }

        private static void RecordLowResDepthLayer(
            RenderGraph renderGraph,
            TextureHandle colorTarget,
            TextureHandle rawDepth,
            TextureDesc depthDesc,
            Matrix4x4 viewMat,
            Matrix4x4 projMat,
            Mesh mesh,
            Matrix4x4 modelMat,
            Material drawMat,
            string tag)
        {
            TextureDesc lowDesc = new TextureDesc(depthDesc.width, depthDesc.height)
            {
                name = "PeakCompanion_LowRes_" + tag,
                slices = 1,
                dimension = TextureDimension.Tex2D,
                msaaSamples = depthDesc.msaaSamples,
                bindTextureMS = false,
                clearBuffer = true,
                clearColor = Color.clear,
                discardBuffer = false,
                useDynamicScale = false,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                format = GraphicsFormat.R8G8B8A8_UNorm
            };
            TextureHandle lowLayer = renderGraph.CreateTexture(lowDesc);

            using (var builder = renderGraph.AddRasterRenderPass<LowResDepthDrawPassData>("PeakCompanion_DepthDraw_" + tag, out LowResDepthDrawPassData pData))
            {
                pData.Mesh = mesh;
                pData.Material = drawMat;
                pData.ModelMatrix = modelMat;
                pData.ViewMatrix = viewMat;
                pData.ProjectionMatrix = projMat;

                builder.SetRenderAttachment(lowLayer, 0, AccessFlags.Write);
                builder.SetRenderAttachmentDepth(rawDepth, AccessFlags.Read);
                builder.AllowPassCulling(false);

                builder.SetRenderFunc(static (LowResDepthDrawPassData data, RasterGraphContext ctx) =>
                {
                    ctx.cmd.SetViewProjectionMatrices(data.ViewMatrix, data.ProjectionMatrix);
                    ctx.cmd.DrawMesh(data.Mesh, data.ModelMatrix, data.Material, 0, 0);
                });
            }

            RecordPremulCompositePass(renderGraph, colorTarget, lowLayer, tag);
        }

        private static void RecordCrispDepthMaskedLayer(
            RenderGraph renderGraph,
            TextureHandle colorTarget,
            TextureHandle rawDepth,
            TextureDesc colorDesc,
            TextureDesc depthDesc,
            GraphicsFormat crispFormat,
            Matrix4x4 viewMat,
            Matrix4x4 projMatDepth,
            Matrix4x4 projMatClean,
            Mesh drawMesh,
            Matrix4x4 modelMat,
            Material drawMat,
            string tag)
        {
            TextureDesc maskDesc = new TextureDesc(depthDesc.width, depthDesc.height)
            {
                name = "PeakCompanion_VisMask_" + tag,
                slices = 1,
                dimension = TextureDimension.Tex2D,
                msaaSamples = depthDesc.msaaSamples,
                bindTextureMS = false,
                clearBuffer = true,
                clearColor = Color.clear,
                discardBuffer = false,
                useDynamicScale = false,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                format = GraphicsFormat.R8G8B8A8_UNorm
            };
            TextureHandle visMask = renderGraph.CreateTexture(maskDesc);

            using (var builder = renderGraph.AddRasterRenderPass<LowResDepthDrawPassData>("PeakCompanion_DepthMask_" + tag, out LowResDepthDrawPassData mData))
            {
                mData.Mesh = _sharedSimpleQuadMesh;
                mData.Material = _sharedDepthMaskWriteMaterial;
                mData.ModelMatrix = modelMat * MaskEdgePadMatrix;
                mData.ViewMatrix = viewMat;
                mData.ProjectionMatrix = projMatDepth;

                builder.SetRenderAttachment(visMask, 0, AccessFlags.Write);
                builder.SetRenderAttachmentDepth(rawDepth, AccessFlags.Read);
                builder.AllowPassCulling(false);

                builder.SetRenderFunc(static (LowResDepthDrawPassData data, RasterGraphContext ctx) =>
                {
                    ctx.cmd.SetViewProjectionMatrices(data.ViewMatrix, data.ProjectionMatrix);
                    ctx.cmd.DrawMesh(data.Mesh, data.ModelMatrix, data.Material, 0, 0);
                });
            }

            TextureDesc crispDesc = new TextureDesc(colorDesc.width, colorDesc.height)
            {
                name = "PeakCompanion_Crisp_" + tag,
                slices = 1,
                dimension = TextureDimension.Tex2D,
                msaaSamples = colorDesc.msaaSamples,
                bindTextureMS = false,
                clearBuffer = true,
                clearColor = Color.clear,
                discardBuffer = false,
                useDynamicScale = false,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                format = crispFormat
            };
            TextureHandle crispLayer = renderGraph.CreateTexture(crispDesc);

            using (var builder = renderGraph.AddRasterRenderPass<CrispAndMaskPassData>("PeakCompanion_CrispMask_" + tag, out CrispAndMaskPassData cData))
            {
                cData.Mesh = drawMesh;
                cData.DrawMaterial = drawMat;
                cData.ModelMatrix = modelMat;
                cData.ViewMatrix = viewMat;
                cData.ProjectionMatrix = projMatClean;

                cData.QuadMesh = _sharedSimpleQuadMesh;
                cData.MaskMultiplyMaterial = _sharedMaskMultiplyMaterial;
                cData.MaskTexture = visMask;
                cData.Mpb = _sharedBlitMpb;

                builder.SetRenderAttachment(crispLayer, 0, AccessFlags.Write);
                builder.UseTexture(visMask, AccessFlags.Read);
                builder.AllowPassCulling(false);

                builder.SetRenderFunc(static (CrispAndMaskPassData data, RasterGraphContext ctx) =>
                {
                    ctx.cmd.SetViewProjectionMatrices(data.ViewMatrix, data.ProjectionMatrix);
                    ctx.cmd.DrawMesh(data.Mesh, data.ModelMatrix, data.DrawMaterial, 0, 0);

                    RTHandle maskRt = data.MaskTexture;
                    Texture maskTex = maskRt;
                    if (maskTex != null)
                    {
                        ctx.cmd.SetViewProjectionMatrices(Matrix4x4.identity, FullscreenOrthoMatrix);
                        data.Mpb.Clear();
                        data.Mpb.SetTexture(BaseMapId, maskTex);
                        data.Mpb.SetTexture(MainTexId, maskTex);
                        ctx.cmd.DrawMesh(data.QuadMesh, FullscreenQuadMatrix, data.MaskMultiplyMaterial, 0, 0, data.Mpb);
                    }
                });
            }

            RecordPremulCompositePass(renderGraph, colorTarget, crispLayer, tag);
        }

        private static void RecordPremulCompositePass(
            RenderGraph renderGraph,
            TextureHandle colorTarget,
            TextureHandle sourceLayer,
            string tag)
        {
            using (var builder = renderGraph.AddRasterRenderPass<CompositePassData>("PeakCompanion_Composite_" + tag, out CompositePassData compData))
            {
                compData.QuadMesh = _sharedSimpleQuadMesh;
                compData.CompositeMaterial = _sharedPremulCompositeMaterial;
                compData.SourceTexture = sourceLayer;
                compData.Mpb = _sharedBlitMpb;

                builder.SetRenderAttachment(colorTarget, 0, AccessFlags.Write);
                builder.UseTexture(sourceLayer, AccessFlags.Read);
                builder.AllowPassCulling(false);

                builder.SetRenderFunc(static (CompositePassData data, RasterGraphContext ctx) =>
                {
                    RTHandle srcRt = data.SourceTexture;
                    Texture srcTex = srcRt;
                    if (srcTex == null) return;

                    ctx.cmd.SetViewProjectionMatrices(Matrix4x4.identity, FullscreenOrthoMatrix);
                    data.Mpb.Clear();
                    data.Mpb.SetTexture(BaseMapId, srcTex);
                    data.Mpb.SetTexture(MainTexId, srcTex);
                    ctx.cmd.DrawMesh(data.QuadMesh, FullscreenQuadMatrix, data.CompositeMaterial, 0, 0, data.Mpb);
                });
            }
        }

        private static void ExecuteSharedLegacy(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            if (_sharedSimpleQuadMesh == null || ActiveInstances.Count == 0) return;
            Camera cam = renderingData.cameraData.camera;
            if (cam == null) return;

            CommandBuffer cmd = CommandBufferPool.Get("PeakCompanion_SharedFlatDepthPass");
            try
            {
                bool drewAny = false;
                Matrix4x4 viewMat = renderingData.cameraData.GetViewMatrix(0);
                Matrix4x4 projMat = renderingData.cameraData.GetProjectionMatrix(0);

                for (int i = 0; i < ActiveInstances.Count; i++)
                {
                    FlatCompanionDepthRenderPass inst = ActiveInstances[i];
                    if (inst == null || !inst.WantsCamera(cam)) continue;

                    if (!drewAny)
                    {
                        cmd.SetViewProjectionMatrices(viewMat, projMat);
                        drewAny = true;
                    }

                    bool drawCompanion = inst._hasPendingCompanion && cam == inst._companionCamera && inst._material != null && inst._companionMesh != null;
                    bool drawShadow = drawCompanion && inst._hasPendingShadow && inst._shadowMaterial != null;
                    bool drawBubble = inst._hasPendingBubble && cam == inst._bubbleCamera && inst._bubbleMaterial != null;

                    if (drawShadow) cmd.DrawMesh(_sharedSimpleQuadMesh, inst._shadowModelMatrix, inst._shadowMaterial, 0, 0);
                    if (drawCompanion) cmd.DrawMesh(inst._companionMesh, inst._companionModelMatrix, inst._material, 0, 0);
                    if (drawBubble) cmd.DrawMesh(_sharedSimpleQuadMesh, inst._bubbleModelMatrix, inst._bubbleMaterial, 0, 0);
                    inst._lastHardwareRenderFrame = Time.frameCount;
                }

                if (drewAny)
                    context.ExecuteCommandBuffer(cmd);
            }
            finally
            {
                CommandBufferPool.Release(cmd);
            }
        }

        private void LogFallbackOnce(string detail)
        {
            if (_loggedFallbackOnce) return;
            _loggedFallbackOnce = true;
            _log?.LogInfo($"[Visual:FlatDepthPass] 当前相机目标暂不满足直接深度绑定（{detail}），已无缝切回智能避开手持物的屏幕覆盖渲染。");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ClearPending();

            if (_registered)
            {
                ActiveInstances.Remove(this);
                _registered = false;
            }

            if (_companionMesh != null)
            {
                UnityEngine.Object.Destroy(_companionMesh);
                _companionMesh = null;
            }
            if (_material != null)
            {
                UnityEngine.Object.Destroy(_material);
                _material = null;
            }
            if (_bubbleMaterial != null)
            {
                UnityEngine.Object.Destroy(_bubbleMaterial);
                _bubbleMaterial = null;
            }
            if (_shadowMaterial != null)
            {
                UnityEngine.Object.Destroy(_shadowMaterial);
                _shadowMaterial = null;
            }

            if (ActiveInstances.Count == 0)
            {
                if (_sharedHooked)
                {
                    RenderPipelineManager.beginCameraRendering -= OnSharedBeginCameraRendering;
                    _sharedHooked = false;
                }
                _sharedCoordinator = null;
                SharedDirectDrawBatch.Clear();

                if (_sharedDepthMaskWriteMaterial != null) { UnityEngine.Object.Destroy(_sharedDepthMaskWriteMaterial); _sharedDepthMaskWriteMaterial = null; }
                if (_sharedMaskMultiplyMaterial != null) { UnityEngine.Object.Destroy(_sharedMaskMultiplyMaterial); _sharedMaskMultiplyMaterial = null; }
                if (_sharedPremulCompositeMaterial != null) { UnityEngine.Object.Destroy(_sharedPremulCompositeMaterial); _sharedPremulCompositeMaterial = null; }
                if (_sharedSimpleQuadMesh != null) { UnityEngine.Object.Destroy(_sharedSimpleQuadMesh); _sharedSimpleQuadMesh = null; }
                if (_sharedShadowTexture != null) { UnityEngine.Object.Destroy(_sharedShadowTexture); _sharedShadowTexture = null; }
            }
        }
    }
}
