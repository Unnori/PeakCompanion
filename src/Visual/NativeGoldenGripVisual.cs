using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 复用《PEAK》原版手臂与四指抓握手部网格，构建开箱即用的「半透明金色光灵抓手」：
    /// - 运行时直接从玩家本机游戏内存读取《PEAK》原生 Hand / Chubby Hand 网格，零外置模型文件依赖、无版权分发风险；
    /// - 渲染采用双层金色半透明光灵方案：
    ///   1) 内层（URP/Lit Transparent + ZWrite=1 + Back Cull）：保留原版圆润四指立体光影与柔和金色半透明质感，彻底消除手指内部互穿叠影；
    ///      若原网格可读，自动剥离前臂顶部硬切面封盖并重算纵向渐变 UV，使上端手臂自然渐隐消散进光带；
    ///   2) 外层（Additive 流动金光壳）：沿法线微扩一层柔光轮廓，带自上而下流动的金光纹理，并随 4 段风化裂解从暖金渐变为炽橙闪烁；
    ///   3) 顶部袖口柔和金环光晕 + 上浮微尘粒子，使光灵手臂自然从伴侣的金色微光中伸出。
    /// </summary>
    internal sealed class NativeGoldenGripVisual : IDisposable
    {
        private const string PrimarySpikeHandResource = "0_items/climbingspikehammered_shitty hand";
        private const float TargetArmHeightMeters = 0.46f;

        private static Mesh _cachedNativeMesh;
        private static string _cachedNativeKind; // "hand" | "chubby_hand" | "ghost_hand"
        private static bool _nativeLookupAttempted;
        private static float _nextLookupRetryAt;

        private readonly ManualLogSource _log;

        private GameObject _rootGo;
        private Transform _handPivot;
        private Mesh _clonedCoreMesh;
        private Mesh _clonedAuraMesh;
        private Texture2D _coreGradTex;
        private Texture2D _auraFlowTex;
        private Material _coreMat;
        private Material _auraMat;
        private Material _cuffGlowMat;
        private ParticleSystem _spiritMotes;
        private Material _motesMat;
        private Transform _cuffHaloTf;

        private Vector3 _baseLocalScale = Vector3.one;
        private Quaternion _baseLocalRot = Quaternion.identity;
        private float _uvFlowOffset;
        private bool _built;

        public GameObject Root => _rootGo;
        public string ActiveMeshLabel { get; private set; } = string.Empty;
        public bool IsBuilt => _built && _rootGo != null;

        public NativeGoldenGripVisual(ManualLogSource log)
        {
            _log = log;
        }

        public bool Build(Transform parent, Character referencePlayer)
        {
            Dispose();
            if (parent == null) return false;

            if (!TryResolveNativeHandMesh(out Mesh srcMesh, out string meshKind))
            {
                _log?.LogWarning("[GripRescue:GoldenHand] 暂未在游戏内存中定位到《PEAK》原版手部网格，已回退默认光翼。");
                return false;
            }

            try
            {
                _rootGo = new GameObject("NativeGoldenGripHandRoot");
                _rootGo.transform.SetParent(parent, false);
                _rootGo.transform.localPosition = Vector3.zero;
                _rootGo.transform.localRotation = Quaternion.identity;
                _rootGo.transform.localScale = Vector3.one;

                var pivotGo = new GameObject("HandPivot");
                pivotGo.transform.SetParent(_rootGo.transform, false);
                _handPivot = pivotGo.transform;

                // 计算归一化缩放与朝向：
                // - "hand" (ClimbingSpikeHand): +Y 向上延伸前臂，+Z 为掌心与卷曲指尖开口 -> 绕 Y 转 180° 朝向玩家 (-Z)，微微前倾 12°
                // - "chubby_hand": 沿 Z 轴延伸 (-9.24 前臂 -> +3.00 指尖) -> 绕 X 转 90° + 绕 Y 转 180° 指尖向下、掌心迎向玩家
                // - "ghost_hand": +Y 延伸 -> 绕 Y 转 180°
                Bounds rawBounds = srcMesh.bounds;
                bool alongZ = meshKind == "chubby_hand";
                float rawLen = alongZ ? Mathf.Max(0.01f, rawBounds.size.z) : Mathf.Max(0.01f, rawBounds.size.y);
                float normScale = TargetArmHeightMeters / rawLen;

                Quaternion meshRot = alongZ
                    ? Quaternion.Euler(96f, 180f, 0f)
                    : Quaternion.Euler(18f, 180f, 0f);

                // 把抓握凹槽中心精确对齐到 _handPivot 原点 (0, 0, 0)
                Vector3 rawPivotOffset;
                if (meshKind == "hand")
                {
                    // Hand 的 (0,0,0) 本身就在抓握凹槽中心，仅微调 X/Z 居中
                    rawPivotOffset = new Vector3(-rawBounds.center.x * 0.45f, 0.05f * rawLen, -rawBounds.center.z * 0.2f);
                }
                else if (alongZ)
                {
                    // Chubby Hand 指尖在 max.z，抓握掌心约在距指尖 22% 处
                    float palmZ = Mathf.Lerp(rawBounds.max.z, rawBounds.min.z, 0.22f);
                    rawPivotOffset = new Vector3(-rawBounds.center.x, -rawBounds.center.y, -palmZ);
                }
                else
                {
                    float palmY = Mathf.Lerp(rawBounds.min.y, rawBounds.max.y, 0.16f);
                    rawPivotOffset = new Vector3(-rawBounds.center.x, -palmY, -rawBounds.center.z);
                }

                // 准备内层与外层网格（支持可读网格重算渐隐 UV + 剥离顶部切口，也 100% 兼容不可读网格零报错）
                bool hasCustomFadeUv = false;
                Mesh coreMesh = srcMesh;
                Mesh auraMesh = srcMesh;

                if (srcMesh.isReadable)
                {
                    if (TryBuildReadableSpiritMeshes(srcMesh, alongZ, rawLen, out _clonedCoreMesh, out _clonedAuraMesh))
                    {
                        coreMesh = _clonedCoreMesh;
                        auraMesh = _clonedAuraMesh;
                        hasCustomFadeUv = true;
                    }
                }

                _coreGradTex = BuildCoreGoldenTexture(withTopFade: hasCustomFadeUv);
                _auraFlowTex = BuildAuraFlowTexture(withTopFade: hasCustomFadeUv);

                _coreMat = CreateGoldenTranslucentCoreMaterial(_coreGradTex);
                _auraMat = CreateGoldenAdditiveAuraMaterial(_auraFlowTex);

                // 1) 内层半透明金色实体（带 ZWrite=1，杜绝手指内部自叠穿帮）
                var coreGo = new GameObject("GoldenHandCore");
                coreGo.transform.SetParent(_handPivot, false);
                coreGo.transform.localRotation = meshRot;
                coreGo.transform.localScale = Vector3.one * normScale;
                coreGo.transform.localPosition = meshRot * (rawPivotOffset * normScale);

                var coreMf = coreGo.AddComponent<MeshFilter>();
                coreMf.sharedMesh = coreMesh;
                var coreMr = coreGo.AddComponent<MeshRenderer>();
                coreMr.sharedMaterial = _coreMat;
                coreMr.shadowCastingMode = ShadowCastingMode.Off;
                coreMr.receiveShadows = false;

                // 2) 外层微扩金色光灵辉光壳（Additive 流动金光，营造神圣通透边缘光）
                var auraGo = new GameObject("GoldenHandAuraShell");
                auraGo.transform.SetParent(_handPivot, false);
                auraGo.transform.localRotation = meshRot;
                float auraScaleMul = hasCustomFadeUv ? 1.0f : 1.045f;
                auraGo.transform.localScale = Vector3.one * (normScale * auraScaleMul);
                auraGo.transform.localPosition = meshRot * (rawPivotOffset * normScale);

                var auraMf = auraGo.AddComponent<MeshFilter>();
                auraMf.sharedMesh = auraMesh;
                var auraMr = auraGo.AddComponent<MeshRenderer>();
                auraMr.sharedMaterial = _auraMat;
                auraMr.shadowCastingMode = ShadowCastingMode.Off;
                auraMr.receiveShadows = false;

                // 3) 上臂消散光晕环与上浮金色光尘，让半透明手臂平滑融入伴侣本体微光
                BuildCuffHaloAndMotes(_handPivot, TargetArmHeightMeters * 0.72f, hasCustomFadeUv);

                // 对齐玩家渲染层，确保不被相机剔除
                if (referencePlayer != null)
                {
                    int playerLayer = referencePlayer.gameObject.layer;
                    try
                    {
                        if (referencePlayer.refs != null && referencePlayer.refs.mainRenderer != null)
                            playerLayer = referencePlayer.refs.mainRenderer.gameObject.layer;
                    }
                    catch { }
                    Camera mainCam = Camera.main;
                    if (mainCam == null || (mainCam.cullingMask & (1 << playerLayer)) != 0)
                    {
                        ApplyLayerRecursive(_rootGo.transform, playerLayer);
                    }
                }

                _baseLocalScale = _handPivot.localScale;
                _baseLocalRot = _handPivot.localRotation;
                _built = true;
                ActiveMeshLabel = $"{srcMesh.name} ({meshKind}, readable={srcMesh.isReadable})";
                UpdateVisual(stress: 0f, flicker: 1f, time: Time.unscaledTime, dt: 0.016f);

                _log?.LogInfo($"[GripRescue:GoldenHand] 已构建《PEAK》原版半透明金色抓手：{ActiveMeshLabel}, scale={normScale:F4}");
                return true;
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[GripRescue:GoldenHand] 构建原版金色抓手失败: {ex.Message}");
                Dispose();
                return false;
            }
        }

        /// <summary>
        /// 驱动金色半透明呼吸感、自上而下的流光纹理，以及 4 段风化裂解时的暖金 -> 炽橙预警过渡。
        /// </summary>
        public void UpdateVisual(float stress, float flicker, float time, float dt)
        {
            if (!_built || _rootGo == null) return;

            float s = Mathf.Clamp01(stress);
            float f = Mathf.Clamp01(flicker);
            float breathe = 0.5f + 0.5f * Mathf.Sin(time * (3.4f + s * 6.5f));

            // 颜色梯度：稳固期清透琥珀暖金 -> 裂解期深琥珀橙 -> 极限期警示橙红金（避开过亮浅米色防 Bloom 过曝）
            Color coreGold = s < 0.01f
                ? new Color(0.96f, 0.72f, 0.18f, 1f)
                : (s < 0.65f
                    ? Color.Lerp(new Color(0.96f, 0.70f, 0.16f, 1f), new Color(0.96f, 0.46f, 0.12f, 1f), s / 0.65f)
                    : Color.Lerp(new Color(0.96f, 0.46f, 0.12f, 1f), new Color(0.94f, 0.24f, 0.10f, 1f), (s - 0.65f) / 0.35f));

            Color rimGold = Color.Lerp(coreGold, new Color(1.00f, 0.88f, 0.48f, 1f), 0.38f);

            // 1) 内层清透淡金（低透明度 0.22~0.28 + 克制自发光，不触发刺眼 Bloom 白糊，也不遮挡后方景物）
            if (_coreMat != null)
            {
                float coreAlpha = Mathf.Lerp(0.22f, 0.28f, breathe) * Mathf.Lerp(0.42f, 1.0f, f);
                Color baseCol = new Color(coreGold.r, coreGold.g, coreGold.b, coreAlpha);
                ShaderHelper.ApplyColor(_coreMat, baseCol);
                if (_coreMat.HasProperty("_EmissionColor"))
                {
                    float emBoost = (0.22f + 0.08f * breathe + s * 0.26f) * f;
                    _coreMat.SetColor("_EmissionColor", coreGold * emBoost);
                }
            }

            // 2) 外层极轻柔 Additive 流动金光轮廓（避免整臂发白）
            if (_auraMat != null)
            {
                _uvFlowOffset = (_uvFlowOffset + Mathf.Clamp(dt, 0.0001f, 0.1f) * (0.38f + s * 0.65f)) % 1f;
                float auraAlpha = (0.06f + 0.04f * breathe + s * 0.06f) * f;
                Color auraCol = new Color(rimGold.r, rimGold.g, rimGold.b, auraAlpha);
                ShaderHelper.ApplyColor(_auraMat, auraCol);
                if (_auraMat.HasProperty("_BaseMap"))
                    _auraMat.SetTextureOffset("_BaseMap", new Vector2(0f, _uvFlowOffset));
                if (_auraMat.HasProperty("_MainTex"))
                    _auraMat.SetTextureOffset("_MainTex", new Vector2(0f, _uvFlowOffset));
            }

            // 3) 顶部消散光环同步色温与柔和旋转
            if (_cuffGlowMat != null)
            {
                Color cuffCol = new Color(rimGold.r, rimGold.g, rimGold.b, (0.14f + 0.08f * breathe) * f);
                ShaderHelper.ApplyColor(_cuffGlowMat, cuffCol);
            }
            if (_cuffHaloTf != null)
            {
                _cuffHaloTf.Rotate(0f, dt * (50f + s * 130f), 0f, Space.Self);
                float ringPulse = 1f + Mathf.Sin(time * 4.2f) * 0.07f;
                _cuffHaloTf.localScale = new Vector3(0.145f * ringPulse, 0.008f, 0.145f * ringPulse);
            }

            // 4) 极轻微的握力呼吸微动（紧握感 + 裂解期发力轻抖）
            if (_handPivot != null)
            {
                float squeeze = 1f + Mathf.Sin(time * (3.0f + s * 10f)) * (0.012f + s * 0.018f);
                _handPivot.localScale = new Vector3(_baseLocalScale.x * squeeze, _baseLocalScale.y, _baseLocalScale.z * squeeze);
                float strainTilt = Mathf.Sin(time * (18f + s * 22f)) * (0.6f + s * 3.8f);
                _handPivot.localRotation = _baseLocalRot * Quaternion.Euler(0f, 0f, strainTilt);
            }
        }

        /// <summary>
        /// 日常「拉一把」专用柔和光灵渲染：复用同一套《PEAK》原版手部网格，
        /// 但采用伴侣主题色与清透浅暖白混合调色（无炽橙裂解特效），与每局限 1 次的绝境抓手清晰区分。
        /// </summary>
        public void UpdateFriendlyVisual(Color companionColor, bool isPulling, float time, float dt)
        {
            if (!_built || _rootGo == null) return;

            float breathe = 0.5f + 0.5f * Mathf.Sin(time * (isPulling ? 7.2f : 3.2f));
            Color softTint = Color.Lerp(companionColor, new Color(0.90f, 0.96f, 1.0f, 1f), 0.36f);
            Color rimTint = Color.Lerp(softTint, Color.white, 0.45f);

            if (_coreMat != null)
            {
                float coreAlpha = isPulling
                    ? Mathf.Lerp(0.30f, 0.38f, breathe)
                    : Mathf.Lerp(0.20f, 0.27f, breathe);
                ShaderHelper.ApplyColor(_coreMat, new Color(softTint.r, softTint.g, softTint.b, coreAlpha));
                if (_coreMat.HasProperty("_EmissionColor"))
                {
                    float emBoost = isPulling ? (0.34f + 0.14f * breathe) : (0.18f + 0.07f * breathe);
                    _coreMat.SetColor("_EmissionColor", softTint * emBoost);
                }
            }

            if (_auraMat != null)
            {
                _uvFlowOffset = (_uvFlowOffset + Mathf.Clamp(dt, 0.0001f, 0.1f) * (isPulling ? 0.85f : 0.32f)) % 1f;
                float auraAlpha = isPulling ? (0.11f + 0.05f * breathe) : (0.05f + 0.03f * breathe);
                ShaderHelper.ApplyColor(_auraMat, new Color(rimTint.r, rimTint.g, rimTint.b, auraAlpha));
                if (_auraMat.HasProperty("_BaseMap"))
                    _auraMat.SetTextureOffset("_BaseMap", new Vector2(0f, _uvFlowOffset));
                if (_auraMat.HasProperty("_MainTex"))
                    _auraMat.SetTextureOffset("_MainTex", new Vector2(0f, _uvFlowOffset));
            }

            if (_cuffGlowMat != null)
            {
                ShaderHelper.ApplyColor(_cuffGlowMat, new Color(rimTint.r, rimTint.g, rimTint.b, isPulling ? 0.24f : 0.14f));
            }
            if (_cuffHaloTf != null)
            {
                _cuffHaloTf.Rotate(0f, dt * (isPulling ? 95f : 42f), 0f, Space.Self);
                float ringPulse = 1f + Mathf.Sin(time * 3.8f) * 0.06f;
                _cuffHaloTf.localScale = new Vector3(0.14f * ringPulse, 0.008f, 0.14f * ringPulse);
            }

            if (_motesMat != null)
            {
                ShaderHelper.ApplyColor(_motesMat, new Color(rimTint.r, rimTint.g, rimTint.b, isPulling ? 0.92f : 0.65f));
            }
            if (_spiritMotes != null)
            {
                var main = _spiritMotes.main;
                main.startColor = new ParticleSystem.MinMaxGradient(
                    new Color(rimTint.r, rimTint.g, rimTint.b, 0.85f),
                    new Color(softTint.r, softTint.g, softTint.b, 0.55f));
                var emission = _spiritMotes.emission;
                emission.rateOverTime = isPulling ? 26f : 11f;
            }

            if (_handPivot != null)
            {
                float reachWave = isPulling
                    ? Mathf.Sin(time * 14f) * 2.0f
                    : Mathf.Sin(time * 3.4f) * 5.5f;
                float squeeze = isPulling ? (1f + Mathf.Sin(time * 11f) * 0.025f) : (1f + Mathf.Sin(time * 2.8f) * 0.01f);
                _handPivot.localScale = new Vector3(_baseLocalScale.x * squeeze, _baseLocalScale.y, _baseLocalScale.z * squeeze);
                _handPivot.localRotation = _baseLocalRot * Quaternion.Euler(reachWave, 0f, 0f);
            }
        }

        private static bool TryResolveNativeHandMesh(out Mesh mesh, out string kind)
        {
            if (_cachedNativeMesh != null)
            {
                mesh = _cachedNativeMesh;
                kind = _cachedNativeKind;
                return true;
            }

            if (_nativeLookupAttempted && Time.unscaledTime < _nextLookupRetryAt)
            {
                mesh = null;
                kind = null;
                return false;
            }
            _nativeLookupAttempted = true;
            _nextLookupRetryAt = Time.unscaledTime + 2.0f;

            // 优先级 1：直接加载《PEAK》内置岩钉手预制体里的原版抓握手（Hand，1,536 三角面，天生向下抓握弧度！）
            try
            {
                GameObject spikeHandPrefab = Resources.Load<GameObject>(PrimarySpikeHandResource);
                if (spikeHandPrefab != null)
                {
                    MeshFilter[] mfs = spikeHandPrefab.GetComponentsInChildren<MeshFilter>(true);
                    Mesh best = null;
                    for (int i = 0; i < mfs.Length; i++)
                    {
                        Mesh m = mfs[i] != null ? mfs[i].sharedMesh : null;
                        if (m == null || m.vertexCount < 300) continue;
                        if (string.Equals(m.name, "Hand", StringComparison.OrdinalIgnoreCase))
                        {
                            best = m;
                            break;
                        }
                        if (best == null || m.vertexCount > best.vertexCount) best = m;
                    }
                    if (best != null)
                    {
                        _cachedNativeMesh = best;
                        _cachedNativeKind = "hand";
                        mesh = best;
                        kind = "hand";
                        return true;
                    }
                }
            }
            catch { }

            // 优先级 2：扫描已加载内存中的原生 Hand / Chubby Hand 网格
            try
            {
                Mesh[] loaded = Resources.FindObjectsOfTypeAll<Mesh>();
                Mesh chubbyFallback = null;
                Mesh ghostFallback = null;
                for (int i = 0; i < loaded.Length; i++)
                {
                    Mesh m = loaded[i];
                    if (m == null) continue;
                    string n = m.name ?? string.Empty;
                    if (string.Equals(n, "Hand", StringComparison.OrdinalIgnoreCase) && m.vertexCount >= 500)
                    {
                        _cachedNativeMesh = m;
                        _cachedNativeKind = "hand";
                        mesh = m;
                        kind = "hand";
                        return true;
                    }
                    if (chubbyFallback == null &&
                        string.Equals(n, "Chubby Hand", StringComparison.OrdinalIgnoreCase) &&
                        m.vertexCount >= 300)
                    {
                        chubbyFallback = m;
                    }
                    if (ghostFallback == null &&
                        n.IndexOf("GhostHand", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        m.vertexCount >= 80)
                    {
                        ghostFallback = m;
                    }
                }

                if (chubbyFallback != null)
                {
                    _cachedNativeMesh = chubbyFallback;
                    _cachedNativeKind = "chubby_hand";
                    mesh = chubbyFallback;
                    kind = "chubby_hand";
                    return true;
                }

                // 优先级 3：从 ItemDatabase 任意带第一人称手持模型道具上提取 Chubby Hand
                Mesh fromItemDb = TryFindChubbyHandInItemDatabase();
                if (fromItemDb != null)
                {
                    _cachedNativeMesh = fromItemDb;
                    _cachedNativeKind = "chubby_hand";
                    mesh = fromItemDb;
                    kind = "chubby_hand";
                    return true;
                }

                if (ghostFallback != null)
                {
                    _cachedNativeMesh = ghostFallback;
                    _cachedNativeKind = "ghost_hand";
                    mesh = ghostFallback;
                    kind = "ghost_hand";
                    return true;
                }
            }
            catch { }

            mesh = null;
            kind = null;
            return false;
        }

        private static Mesh TryFindChubbyHandInItemDatabase()
        {
            string[] probeNames = { "Coconut", "Marshmallow", "RopeSpool", "Lantern", "Bandages", "Airplane Food" };
            for (int i = 0; i < probeNames.Length; i++)
            {
                try
                {
                    if (ItemDatabase.TryGetItem(probeNames[i], out Item item) && item != null)
                    {
                        Mesh m = ExtractChubbyHandFromObject(item.gameObject);
                        if (m != null) return m;
                    }
                }
                catch { }
            }

            for (ushort id = 0; id < 80; id++)
            {
                try
                {
                    if (ItemDatabase.TryGetItem(id, out Item item) && item != null)
                    {
                        Mesh m = ExtractChubbyHandFromObject(item.gameObject);
                        if (m != null) return m;
                    }
                }
                catch { }
            }
            return null;
        }

        private static Mesh ExtractChubbyHandFromObject(GameObject root)
        {
            if (root == null) return null;
            MeshFilter[] mfs = root.GetComponentsInChildren<MeshFilter>(true);
            for (int i = 0; i < mfs.Length; i++)
            {
                Mesh m = mfs[i] != null ? mfs[i].sharedMesh : null;
                if (m != null && m.name != null &&
                    m.name.IndexOf("Chubby Hand", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    m.vertexCount >= 300)
                {
                    return m;
                }
            }
            return null;
        }

        /// <summary>
        /// 若原版网格在运行时可读，克隆并：
        /// 1) 剥离前臂最顶端的扁平圆盘封盖，防止半透明状态下露出断臂切面；
        /// 2) 写入沿手臂纵轴 0..1 归一化的渐隐 UV（指尖 0 -> 上臂 1），使上臂自然消散在光雾中；
        /// 3) 沿顶点法线轻微外扩生成第二层外轮廓辉光壳。
        /// </summary>
        private static bool TryBuildReadableSpiritMeshes(
            Mesh src,
            bool alongZ,
            float rawLen,
            out Mesh coreMesh,
            out Mesh auraMesh)
        {
            coreMesh = null;
            auraMesh = null;

            Vector3[] verts = src.vertices;
            if (verts == null || verts.Length < 12) return false;
            Vector3[] norms = src.normals;
            if (norms == null || norms.Length != verts.Length)
            {
                norms = new Vector3[verts.Length];
            }

            Bounds b = src.bounds;
            float minAxis = alongZ ? b.min.z : b.min.y;
            float maxAxis = alongZ ? b.max.z : b.max.y;
            float span = Mathf.Max(0.001f, maxAxis - minAxis);

            Vector2[] spiritUvs = new Vector2[verts.Length];
            float[] heights = new float[verts.Length];
            Vector3[] inflatedVerts = new Vector3[verts.Length];
            float inflateAmt = rawLen * 0.015f;

            for (int i = 0; i < verts.Length; i++)
            {
                Vector3 v = verts[i];
                // alongZ (Chubby Hand): 指尖在 max.z (h=0)，前臂顶在 min.z (h=1)
                // !alongZ (Hand): 指尖在 min.y (h=0)，前臂顶在 max.y (h=1)
                float h = alongZ
                    ? Mathf.Clamp01((maxAxis - v.z) / span)
                    : Mathf.Clamp01((v.y - minAxis) / span);
                heights[i] = h;

                float angle = alongZ
                    ? Mathf.Atan2(v.y - b.center.y, v.x - b.center.x)
                    : Mathf.Atan2(v.z - b.center.z, v.x - b.center.x);
                float u = (angle / (Mathf.PI * 2f)) + 0.5f;
                spiritUvs[i] = new Vector2(u, h);

                Vector3 n = norms[i];
                if (n.sqrMagnitude < 0.001f) n = (v - b.center).normalized;
                inflatedVerts[i] = v + n.normalized * inflateAmt;
            }

            // 过滤掉位于前臂最顶端的扁平切口封盖三角面（三顶点均 h > 0.985 且法线几乎竖直）
            int[] rawTris = src.triangles;
            var filteredTris = new List<int>(rawTris.Length);
            for (int i = 0; i + 2 < rawTris.Length; i += 3)
            {
                int a = rawTris[i];
                int bIdx = rawTris[i + 1];
                int c = rawTris[i + 2];
                if (heights[a] > 0.982f && heights[bIdx] > 0.982f && heights[c] > 0.982f)
                {
                    continue;
                }
                filteredTris.Add(a);
                filteredTris.Add(bIdx);
                filteredTris.Add(c);
            }

            if (filteredTris.Count < 30)
            {
                filteredTris.Clear();
                filteredTris.AddRange(rawTris);
            }

            int[] finalTris = filteredTris.ToArray();

            coreMesh = new Mesh { name = "PeakGoldenGripCore" };
            coreMesh.vertices = verts;
            coreMesh.uv = spiritUvs;
            coreMesh.triangles = finalTris;
            if (src.normals != null && src.normals.Length == verts.Length)
                coreMesh.normals = norms;
            else
                coreMesh.RecalculateNormals();
            coreMesh.RecalculateBounds();

            auraMesh = new Mesh { name = "PeakGoldenGripAura" };
            auraMesh.vertices = inflatedVerts;
            auraMesh.uv = spiritUvs;
            auraMesh.triangles = finalTris;
            auraMesh.normals = coreMesh.normals;
            auraMesh.RecalculateBounds();

            return true;
        }

        private static Texture2D BuildCoreGoldenTexture(bool withTopFade)
        {
            const int w = 64;
            const int h = 128;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: false);
            tex.wrapModeU = TextureWrapMode.Repeat;
            tex.wrapModeV = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            var px = new Color[w * h];
            for (int y = 0; y < h; y++)
            {
                float v = y / (float)(h - 1); // 0=指尖, 1=前臂上端
                float topFade = 1f;
                if (withTopFade)
                {
                    // 前臂 72%~100% 平滑消散至全透明，无断臂硬切口
                    if (v > 0.70f)
                    {
                        float t = Mathf.Clamp01((v - 0.70f) / 0.30f);
                        topFade = Mathf.Pow(1f - t, 1.85f);
                    }
                }

                // 指尖和手掌略更温暖明亮，前臂过渡为柔和鎏金
                float tipBright = Mathf.Lerp(1.0f, 0.86f, Mathf.Clamp01(v * 1.4f));

                for (int x = 0; x < w; x++)
                {
                    float u = x / (float)w;
                    float streak = 0.94f + 0.06f * Mathf.Sin(u * Mathf.PI * 10f + v * 5.0f);
                    float lum = tipBright * streak;
                    px[y * w + x] = new Color(lum, lum * 0.96f, lum * 0.84f, topFade);
                }
            }
            tex.SetPixels(px);
            tex.Apply(false, false);
            return tex;
        }

        private static Texture2D BuildAuraFlowTexture(bool withTopFade)
        {
            const int w = 64;
            const int h = 128;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: false);
            tex.wrapModeU = TextureWrapMode.Repeat;
            tex.wrapModeV = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Bilinear;

            var px = new Color[w * h];
            for (int y = 0; y < h; y++)
            {
                float v = y / (float)(h - 1);
                float edgeMask = 1f;
                if (withTopFade && v > 0.68f)
                {
                    float t = Mathf.Clamp01((v - 0.68f) / 0.32f);
                    edgeMask = Mathf.Pow(1f - t, 1.7f);
                }
                for (int x = 0; x < w; x++)
                {
                    float u = x / (float)w;
                    float wave1 = 0.5f + 0.5f * Mathf.Sin((u * 6f + v * 4f) * Mathf.PI * 2f);
                    float wave2 = 0.5f + 0.5f * Mathf.Sin((u * 3f - v * 2f) * Mathf.PI * 2f);
                    float alpha = (0.48f + 0.34f * wave1 + 0.18f * wave2) * edgeMask;
                    px[y * w + x] = new Color(1f, 0.97f, 0.86f, Mathf.Clamp01(alpha));
                }
            }
            tex.SetPixels(px);
            tex.Apply(false, false);
            return tex;
        }

        private static Material CreateGoldenTranslucentCoreMaterial(Texture2D tex)
        {
            // 《PEAK》打包版裁剪了 URP/Lit 的透明变体；改用已在游戏内实测 100% 真透明的 URP/Particles/Unlit（兜底 URP/Unlit）
            Shader sh =
                Shader.Find("Universal Render Pipeline/Particles/Unlit") ??
                Shader.Find("Universal Render Pipeline/Unlit") ??
                Shader.Find("Sprites/Default");

            var mat = new Material(sh);
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", tex);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", tex);

            // Alpha 透明混合 + ZWrite=0 + Back-Face Cull：
            // 100% 真正淡金半透明、绝不写入深度缓冲（彻底不裁切后方 2D/Live2D 伴侣），同时保留外表面平滑轮廓！
            if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f);
            if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", 0f);
            if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
            if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", (float)CullMode.Back);
            if (mat.HasProperty("_AlphaClip")) mat.SetFloat("_AlphaClip", 0f);

            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.DisableKeyword("_ALPHATEST_ON");
            mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            mat.SetOverrideTag("RenderType", "Transparent");
            mat.renderQueue = (int)RenderQueue.Transparent;

            ShaderHelper.ApplyColor(mat, new Color(0.98f, 0.76f, 0.22f, 0.25f));
            return mat;
        }

        private static Material CreateGoldenAdditiveAuraMaterial(Texture2D tex)
        {
            Shader sh =
                Shader.Find("Universal Render Pipeline/Particles/Unlit") ??
                Shader.Find("Universal Render Pipeline/Unlit") ??
                Shader.Find("Particles/Standard Unlit") ??
                Shader.Find("Sprites/Default");

            var mat = new Material(sh);
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", tex);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", tex);

            if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f);
            if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", 2f); // Additive
            if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)BlendMode.One);
            if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
            if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", (float)CullMode.Back);

            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.SetOverrideTag("RenderType", "Transparent");
            mat.renderQueue = (int)RenderQueue.Transparent + 2;

            ShaderHelper.ApplyColor(mat, new Color(1.0f, 0.86f, 0.44f, 0.08f));
            return mat;
        }

        private void BuildCuffHaloAndMotes(Transform pivot, float cuffHeight, bool hasTopFade)
        {
            // 若原版网格不可读（未能做顶部平滑渐隐），用一圈轻柔发光金环柔化前臂顶部袖口过渡
            if (!hasTopFade)
            {
                GameObject ring = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                ring.name = "SpiritCuffHalo";
                ring.transform.SetParent(pivot, false);
                ring.transform.localPosition = new Vector3(0f, cuffHeight * 0.96f, 0.10f);
                ring.transform.localRotation = Quaternion.Euler(18f, 0f, 0f);
                ring.transform.localScale = new Vector3(0.145f, 0.008f, 0.145f);
                ShaderHelper.StripAllColliders(ring);

                Shader sh = Shader.Find("Universal Render Pipeline/Particles/Unlit") ??
                            Shader.Find("Universal Render Pipeline/Unlit") ??
                            Shader.Find("Sprites/Default");
                _cuffGlowMat = new Material(sh);
                if (_cuffGlowMat.HasProperty("_Surface")) _cuffGlowMat.SetFloat("_Surface", 1f);
                if (_cuffGlowMat.HasProperty("_SrcBlend")) _cuffGlowMat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                if (_cuffGlowMat.HasProperty("_DstBlend")) _cuffGlowMat.SetFloat("_DstBlend", (float)BlendMode.One);
                if (_cuffGlowMat.HasProperty("_ZWrite")) _cuffGlowMat.SetFloat("_ZWrite", 0f);
                _cuffGlowMat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                _cuffGlowMat.renderQueue = (int)RenderQueue.Transparent + 3;
                ShaderHelper.ApplyColor(_cuffGlowMat, new Color(1f, 0.92f, 0.56f, 0.40f));

                var r = ring.GetComponent<Renderer>();
                if (r != null)
                {
                    r.sharedMaterial = _cuffGlowMat;
                    r.shadowCastingMode = ShadowCastingMode.Off;
                    r.receiveShadows = false;
                }
                _cuffHaloTf = ring.transform;
            }

            // 环绕金色手臂飘散的柔和金光微尘
            var motesGo = new GameObject("GoldenSpiritMotes");
            motesGo.transform.SetParent(pivot, false);
            motesGo.transform.localPosition = new Vector3(0f, cuffHeight * 0.55f, 0.06f);
            _spiritMotes = motesGo.AddComponent<ParticleSystem>();

            var main = _spiritMotes.main;
            main.loop = true;
            main.playOnAwake = true;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.65f, 1.35f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.12f, 0.42f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.025f, 0.058f);
            main.startColor = new ParticleSystem.MinMaxGradient(
                new Color(1.0f, 0.95f, 0.68f, 0.85f),
                new Color(1.0f, 0.74f, 0.24f, 0.65f));
            main.gravityModifier = -0.06f; // 微微上浮的光灵星尘
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = 36;

            var emission = _spiritMotes.emission;
            emission.enabled = true;
            emission.rateOverTime = 16f;

            var shape = _spiritMotes.shape;
            shape.shapeType = ParticleSystemShapeType.ConeVolume;
            shape.angle = 0f;
            shape.radius = 0.14f;
            shape.length = cuffHeight * 0.9f;
            shape.rotation = new Vector3(-90f, 0f, 0f);

            var sol = _spiritMotes.sizeOverLifetime;
            sol.enabled = true;
            sol.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(
                new Keyframe(0f, 0.2f),
                new Keyframe(0.25f, 1f),
                new Keyframe(1f, 0f)));

            var rend = _spiritMotes.GetComponent<ParticleSystemRenderer>();
            if (rend != null)
            {
                Shader psh = Shader.Find("Universal Render Pipeline/Particles/Unlit") ??
                             Shader.Find("Particles/Standard Unlit") ??
                             Shader.Find("Sprites/Default");
                if (psh != null)
                {
                    _motesMat = new Material(psh);
                    if (_motesMat.HasProperty("_Surface")) _motesMat.SetFloat("_Surface", 1f);
                    if (_motesMat.HasProperty("_SrcBlend")) _motesMat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                    if (_motesMat.HasProperty("_DstBlend")) _motesMat.SetFloat("_DstBlend", (float)BlendMode.One);
                    if (_motesMat.HasProperty("_ZWrite")) _motesMat.SetFloat("_ZWrite", 0f);
                    _motesMat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                    ShaderHelper.ApplyColor(_motesMat, new Color(1f, 0.90f, 0.48f, 0.9f));
                    rend.sharedMaterial = _motesMat;
                }
                rend.shadowCastingMode = ShadowCastingMode.Off;
                rend.receiveShadows = false;
            }
        }

        private static void ApplyLayerRecursive(Transform root, int layer)
        {
            if (root == null || layer < 0 || layer > 31) return;
            root.gameObject.layer = layer;
            for (int i = 0; i < root.childCount; i++)
            {
                ApplyLayerRecursive(root.GetChild(i), layer);
            }
        }

        public void Dispose()
        {
            _built = false;
            _handPivot = null;
            _cuffHaloTf = null;
            _spiritMotes = null;
            if (_rootGo != null)
            {
                UnityEngine.Object.Destroy(_rootGo);
                _rootGo = null;
            }
            if (_clonedCoreMesh != null) { UnityEngine.Object.Destroy(_clonedCoreMesh); _clonedCoreMesh = null; }
            if (_clonedAuraMesh != null) { UnityEngine.Object.Destroy(_clonedAuraMesh); _clonedAuraMesh = null; }
            if (_coreGradTex != null) { UnityEngine.Object.Destroy(_coreGradTex); _coreGradTex = null; }
            if (_auraFlowTex != null) { UnityEngine.Object.Destroy(_auraFlowTex); _auraFlowTex = null; }
            if (_coreMat != null) { UnityEngine.Object.Destroy(_coreMat); _coreMat = null; }
            if (_auraMat != null) { UnityEngine.Object.Destroy(_auraMat); _auraMat = null; }
            if (_cuffGlowMat != null) { UnityEngine.Object.Destroy(_cuffGlowMat); _cuffGlowMat = null; }
            if (_motesMat != null) { UnityEngine.Object.Destroy(_motesMat); _motesMat = null; }
        }
    }
}
