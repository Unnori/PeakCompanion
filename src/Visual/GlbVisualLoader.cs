using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx.Logging;
using PeakCompanion.UI;
using UnityEngine;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 3D glTF 2.0 (.glb) 伴侣渲染器，同时承载：
    /// 1) 内置默认「小鱼」（嵌入式 default_fish.glb）：零外部文件依赖，自带 5 个表情 BlendShape、
    ///    胸鳍/尾鳍灵动游动动画，以及「只换蓝主色、完整保留白色肚皮/白帽/白鳍底/金边与面部」的精准分色换色；
    /// 2) 玩家自导自定义 .glb 模型：同样自动支持 BlendShape 表情驱动与 Wing_L/Wing_R 摆动（保留原作者贴图配色）。
    /// </summary>
    public sealed class GlbVisualLoader : ICompanionVisual
    {
        private const string EmbeddedFishResourceName = "PeakCompanion.default_fish.glb";
        private static IGlbModelImporter _registeredImporter;
        private static byte[] _cachedEmbeddedFishBytes;

        private readonly string _modelsDir;
        private readonly string _fileName;
        private readonly byte[] _embeddedBytes;
        private readonly string _embeddedName;
        private readonly bool _isBuiltInFish;
        private readonly bool _enableSelectiveRecolor;
        private readonly ManualLogSource _log;

        private GameObject _root;
        private Transform _animPivot;
        private Transform _wingL;
        private Transform _wingR;
        private Quaternion _wingLBaseRot = Quaternion.identity;
        private Quaternion _wingRBaseRot = Quaternion.identity;
        private Transform _tailPivot;

        private readonly List<BlendShapeEntry> _blendShapes = new List<BlendShapeEntry>();
        private readonly List<RecolorTextureEntry> _recolorTextures = new List<RecolorTextureEntry>();
        private readonly List<UnityEngine.Object> _ownedAssets = new List<UnityEngine.Object>();

        private string _currentExpression = "neutral";
        private bool _hasAppliedColor;
        private Color _currentBaseColor = new Color(0.36f, 0.49f, 0.78f, 1f);
        private float _animTime;
        private float _finPhase;
        private float _tailPhase;
        private float _smoothedFinRate = 1.55f;
        private float _smoothedFinAmp = 6.2f;

        public string ModeId => _isBuiltInFish ? "placeholder" : "glb";
        public bool IsBuilt => _root != null;
        public Transform Root => _root != null ? _root.transform : null;
        public bool IsBuiltInFish => _isBuiltInFish;
        public int BlendShapeCount => _blendShapes.Count;
        public string LastError { get; private set; }
        public string LastSummary { get; private set; }

        private sealed class BlendShapeEntry
        {
            public SkinnedMeshRenderer Renderer;
            public int Index;
            public string NameLower;
            public float CurrentWeight;
            public float TargetWeight;
        }

        private sealed class RecolorTextureEntry
        {
            public Texture2D Texture;
            public Color32[] OriginalPixels;
            public Color32[] WorkBuffer;
        }

        public static void RegisterImporter(IGlbModelImporter importer)
        {
            _registeredImporter = importer;
        }

        public static bool HasEmbeddedDefaultFish()
        {
            return TryGetEmbeddedFishBytes() != null;
        }

        public static GlbVisualLoader CreateBuiltInFish(ManualLogSource log)
        {
            byte[] bytes = TryGetEmbeddedFishBytes();
            return new GlbVisualLoader(bytes, "DefaultFish", isBuiltInFish: true, enableSelectiveRecolor: true, log: log);
        }

        public GlbVisualLoader(string modelsDir, string fileName, ManualLogSource log)
        {
            _modelsDir = modelsDir;
            _fileName = string.IsNullOrWhiteSpace(fileName) ? "companion.glb" : fileName.Trim();
            _isBuiltInFish = false;
            _enableSelectiveRecolor = false;
            _log = log;
        }

        private GlbVisualLoader(byte[] embeddedBytes, string embeddedName, bool isBuiltInFish, bool enableSelectiveRecolor, ManualLogSource log)
        {
            _embeddedBytes = embeddedBytes;
            _embeddedName = embeddedName;
            _isBuiltInFish = isBuiltInFish;
            _enableSelectiveRecolor = enableSelectiveRecolor;
            _log = log;
        }

        public bool Build(Transform parent, float scale)
        {
            Dispose();
            LastError = null;
            LastSummary = null;

            if (_registeredImporter == null)
            {
                LastError = Loc.T("运行时 GLB 解析器未注册，已回退。", "Runtime GLB importer not registered; fell back.");
                _log?.LogInfo($"[Visual:GLB] {LastError}");
                return false;
            }

            string targetPath = null;
            if (_embeddedBytes == null)
            {
                targetPath = ResolveGlbPath();
                if (string.IsNullOrEmpty(targetPath))
                {
                    LastError = Loc.F("未在 models/ 目录找到 {0}（或任意 .glb 文件），已回退至内置默认 3D 外观。", "Could not find {0} (or any .glb) in models/, falling back to built-in default 3D look.", _fileName);
                    _log?.LogInfo($"[Visual:GLB] {LastError}");
                    return false;
                }
            }

            _root = new GameObject(_isBuiltInFish ? "DefaultFishVisual" : "GlbVisual");
            _root.transform.SetParent(parent, false);
            _root.transform.localPosition = Vector3.zero;
            _root.transform.localRotation = Quaternion.identity;
            _root.transform.localScale = Vector3.one * Mathf.Clamp(scale, 0.1f, 2.0f);

            var pivotGo = new GameObject("AnimPivot");
            pivotGo.transform.SetParent(_root.transform, false);
            pivotGo.transform.localPosition = Vector3.zero;
            pivotGo.transform.localRotation = Quaternion.identity;
            pivotGo.transform.localScale = Vector3.one;
            _animPivot = pivotGo.transform;

            try
            {
                GameObject loaded;
                string infoOrError;
                bool ok = _embeddedBytes != null
                    ? _registeredImporter.TryLoadGlbBytes(_embeddedBytes, _embeddedName, _animPivot, out loaded, out infoOrError)
                    : _registeredImporter.TryLoadGlb(targetPath, _animPivot, out loaded, out infoOrError);

                if (ok && loaded != null)
                {
                    ShaderHelper.StripAllColliders(_root);
                    CollectOwnedAssetsAndRig(loaded.transform);

                    LastSummary = _isBuiltInFish
                        ? Loc.F("内置默认 3D 模型 · {0}", "Built-in Default 3D · {0}", infoOrError)
                        : (!string.IsNullOrWhiteSpace(infoOrError)
                            ? $"{Path.GetFileName(targetPath)} · {infoOrError}"
                            : Path.GetFileName(targetPath));

                    if (_hasAppliedColor && _enableSelectiveRecolor)
                    {
                        ApplySelectiveRecolor(_currentBaseColor);
                    }
                    ApplyExpressionTargets(_currentExpression);

                    _log?.LogInfo(_isBuiltInFish
                        ? $"[Visual:Fish] 已加载内置默认小鱼：{infoOrError}（表情形态键={_blendShapes.Count}，可换色贴图={_recolorTextures.Count}）"
                        : $"[Visual:GLB] 成功加载模型：{targetPath} | {LastSummary}");
                    return true;
                }

                LastError = infoOrError ?? Loc.T("解析 .glb 失败", "Failed to parse .glb");
                _log?.LogWarning($"[Visual:GLB] 加载模型失败: {LastError}，自动回退。");
            }
            catch (Exception ex)
            {
                LastError = Loc.F("解析 .glb 异常：{0}", "GLB parse error: {0}", ex.Message);
                _log?.LogWarning($"[Visual:GLB] 加载模型异常: {ex.Message}，自动回退。");
            }

            Dispose();
            return false;
        }

        public void SetBaseColor(Color color)
        {
            color.a = 1f;
            bool changed = !_hasAppliedColor || ColorDistance(color, _currentBaseColor) > 0.012f;
            _currentBaseColor = color;
            _hasAppliedColor = true;

            if (_enableSelectiveRecolor && _root != null && changed)
            {
                ApplySelectiveRecolor(color);
            }
        }

        public void SetExpression(string expression)
        {
            _currentExpression = string.IsNullOrWhiteSpace(expression)
                ? "neutral"
                : expression.Trim().ToLowerInvariant();
            ApplyExpressionTargets(_currentExpression);
        }

        public void Tick(float deltaTime, Vector3 velocity, Camera mainCamera)
        {
            if (_root == null || _animPivot == null) return;
            float dt = Mathf.Clamp(deltaTime, 0.0001f, 0.1f);
            _animTime += dt;

            // 1. 平滑驱动表情 BlendShape 权重
            for (int i = 0; i < _blendShapes.Count; i++)
            {
                BlendShapeEntry e = _blendShapes[i];
                if (e.Renderer == null) continue;
                if (Mathf.Abs(e.CurrentWeight - e.TargetWeight) > 0.05f)
                {
                    e.CurrentWeight = Mathf.Lerp(e.CurrentWeight, e.TargetWeight, Mathf.Clamp01(dt * 11f));
                    if (Mathf.Abs(e.CurrentWeight - e.TargetWeight) <= 0.1f)
                        e.CurrentWeight = e.TargetWeight;
                    e.Renderer.SetBlendShapeWeight(e.Index, e.CurrentWeight);
                }
            }

            // 2. 速度感知倾斜 + 柔和呼吸感 + 平滑相位积分驱动鱼鳍（杜绝 _animTime * 动态频率 的相位跳变与高频抖动）
            float speed = velocity.magnitude;
            bool isExcited = _currentExpression == "excited" || _currentExpression == "cheer";
            bool isAngry = _currentExpression == "angry" || _currentExpression == "mad" || _currentExpression == "annoyed";
            bool isHappy = _currentExpression == "happy";

            // 平时保持舒缓缓慢的轻摇节奏；兴奋时欢快多扇，生气时短促气鼓鼓地拍鳍
            float targetFinRate = isExcited
                ? 4.85f
                : (isAngry
                    ? 3.70f
                    : (isHappy
                        ? 2.25f + Mathf.Clamp(speed * 0.14f, 0f, 0.55f)
                        : 1.55f + Mathf.Clamp(speed * 0.15f, 0f, 0.70f)));
            float targetFinAmp = isExcited
                ? 15.0f
                : (isAngry
                    ? 12.5f
                    : (isHappy
                        ? 8.5f + Mathf.Clamp(speed * 0.45f, 0f, 2.5f)
                        : 6.2f + Mathf.Clamp(speed * 0.45f, 0f, 2.8f)));

            _smoothedFinRate = Mathf.Lerp(_smoothedFinRate, targetFinRate, 1f - Mathf.Exp(-4.2f * dt));
            _smoothedFinAmp = Mathf.Lerp(_smoothedFinAmp, targetFinAmp, 1f - Mathf.Exp(-5.0f * dt));

            _finPhase = (_finPhase + dt * _smoothedFinRate) % (Mathf.PI * 2f);
            _tailPhase = (_tailPhase + dt * (_smoothedFinRate * 0.82f)) % (Mathf.PI * 2f);

            float breath = Mathf.Sin(_animTime * (isAngry ? 4.4f : 2.0f)) * (isAngry ? 0.032f : 0.022f);
            float puff = isAngry ? 1.045f : 1.0f;
            _animPivot.localScale = new Vector3((1f - breath * 0.35f) * puff, (1f + breath) * puff, (1f - breath * 0.35f) * puff);

            Vector3 localVel = _root.transform.parent != null
                ? _root.transform.parent.InverseTransformDirection(velocity)
                : velocity;
            float pitch = Mathf.Clamp(localVel.z * 4.0f, -15f, 15f) + (isAngry ? 5.5f : 0f);
            float roll = Mathf.Clamp(-localVel.x * 5.0f, -18f, 18f) + (isAngry ? Mathf.Sin(_animTime * 20f) * 3.2f : 0f);
            float yawSway = Mathf.Sin(_animTime * 1.45f) * 2.4f;
            Quaternion targetTilt = Quaternion.Euler(pitch, yawSway, roll);
            _animPivot.localRotation = Quaternion.Slerp(_animPivot.localRotation, targetTilt, 1f - Mathf.Exp(-7.5f * dt));

            // 3. 胸鳍舒缓扇动（Wing_L / Wing_R 自带肩部支点）
            float finAngle = Mathf.Sin(_finPhase) * _smoothedFinAmp;
            if (_wingL != null)
                _wingL.localRotation = _wingLBaseRot * Quaternion.Euler(0f, finAngle * 0.22f, finAngle);
            if (_wingR != null)
                _wingR.localRotation = _wingRBaseRot * Quaternion.Euler(0f, -finAngle * 0.22f, -finAngle);

            // 4. 尾鳍轻摆（围绕尾巴根部支点左右摇曳）
            if (_tailPivot != null)
            {
                float tailAmp = isExcited ? 13.0f : (isAngry ? 10.5f : (5.8f + Mathf.Clamp(speed * 0.55f, 0f, 4.0f)));
                float tailAngle = Mathf.Sin(_tailPhase + 0.7f) * tailAmp;
                _tailPivot.localRotation = Quaternion.Euler(0f, tailAngle, 0f);
            }
        }

        public void Dispose()
        {
            _blendShapes.Clear();
            _recolorTextures.Clear();
            _wingL = null;
            _wingR = null;
            _tailPivot = null;
            _animPivot = null;

            if (_root != null)
            {
                UnityEngine.Object.Destroy(_root);
                _root = null;
            }

            for (int i = 0; i < _ownedAssets.Count; i++)
            {
                if (_ownedAssets[i] != null) UnityEngine.Object.Destroy(_ownedAssets[i]);
            }
            _ownedAssets.Clear();
        }

        private void CollectOwnedAssetsAndRig(Transform loadedRoot)
        {
            var seenObjects = new HashSet<UnityEngine.Object>();
            var seenTextures = new HashSet<Texture2D>();
            var tailParts = new List<Transform>();

            // 遍历所有子节点，记录胸鳍、尾鳍
            foreach (Transform t in loadedRoot.GetComponentsInChildren<Transform>(true))
            {
                if (t == null) continue;
                string n = t.name;
                if (string.Equals(n, "Wing_L", StringComparison.OrdinalIgnoreCase))
                {
                    _wingL = t;
                    _wingLBaseRot = t.localRotation;
                }
                else if (string.Equals(n, "Wing_R", StringComparison.OrdinalIgnoreCase))
                {
                    _wingR = t;
                    _wingRBaseRot = t.localRotation;
                }
                else if (string.Equals(n, "Tail Stem", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(n, "Tail Fluke L", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(n, "Tail Fluke R", StringComparison.OrdinalIgnoreCase))
                {
                    tailParts.Add(t);
                }
            }

            // 为尾鳍组创建一个位于尾巴根部 (0, -0.18, -0.22) 的轻摆支点，保持静止外观完全不变
            if (tailParts.Count > 0 && tailParts[0].parent != null)
            {
                Transform commonParent = tailParts[0].parent;
                var pivotObj = new GameObject("TailPivot");
                pivotObj.transform.SetParent(commonParent, false);
                pivotObj.transform.localPosition = new Vector3(0f, -0.18f, -0.22f);
                pivotObj.transform.localRotation = Quaternion.identity;
                pivotObj.transform.localScale = Vector3.one;

                for (int i = 0; i < tailParts.Count; i++)
                {
                    if (tailParts[i].parent == commonParent)
                    {
                        tailParts[i].SetParent(pivotObj.transform, worldPositionStays: true);
                    }
                }
                _tailPivot = pivotObj.transform;
            }

            // 收集所有网格、材质、BlendShape 以及支持选择性换色的贴图
            foreach (MeshFilter mf in loadedRoot.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf != null && mf.sharedMesh != null && seenObjects.Add(mf.sharedMesh))
                    _ownedAssets.Add(mf.sharedMesh);
            }

            foreach (Renderer r in loadedRoot.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;

                if (r is SkinnedMeshRenderer smr && smr.sharedMesh != null)
                {
                    Mesh m = smr.sharedMesh;
                    if (seenObjects.Add(m)) _ownedAssets.Add(m);

                    int count = m.blendShapeCount;
                    for (int s = 0; s < count; s++)
                    {
                        string shapeName = m.GetBlendShapeName(s);
                        if (string.IsNullOrWhiteSpace(shapeName)) continue;
                        _blendShapes.Add(new BlendShapeEntry
                        {
                            Renderer = smr,
                            Index = s,
                            NameLower = shapeName.Trim().ToLowerInvariant(),
                            CurrentWeight = 0f,
                            TargetWeight = 0f
                        });
                    }
                }

                Material mat = r.sharedMaterial;
                if (mat == null) continue;
                if (seenObjects.Add(mat)) _ownedAssets.Add(mat);

                Texture2D baseTex = null;
                if (mat.HasProperty("_BaseMap")) baseTex = mat.GetTexture("_BaseMap") as Texture2D;
                if (baseTex == null && mat.HasProperty("_MainTex")) baseTex = mat.GetTexture("_MainTex") as Texture2D;

                if (baseTex != null)
                {
                    if (seenObjects.Add(baseTex)) _ownedAssets.Add(baseTex);

                    // 选择性换色：仅对身体皮肤与鱼鳍/织物色卡换蓝主色，严格跳过面部（眼睛/高光/腮红/嘴巴）
                    if (_enableSelectiveRecolor && !IsFaceOrNonRecolorMaterial(mat.name, baseTex.name) && seenTextures.Add(baseTex))
                    {
                        try
                        {
                            Color32[] orig = baseTex.GetPixels32();
                            if (orig != null && orig.Length > 0)
                            {
                                _recolorTextures.Add(new RecolorTextureEntry
                                {
                                    Texture = baseTex,
                                    OriginalPixels = orig,
                                    WorkBuffer = new Color32[orig.Length]
                                });
                            }
                        }
                        catch (Exception ex)
                        {
                            _log?.LogWarning($"[Visual:Fish] 贴图 {baseTex.name} 不可读，跳过换色缓存: {ex.Message}");
                        }
                    }
                }
            }
        }

        private void ApplyExpressionTargets(string expr)
        {
            if (_blendShapes.Count == 0) return;

            string canonical = MapExpressionToShapeName(expr);
            for (int i = 0; i < _blendShapes.Count; i++)
            {
                BlendShapeEntry e = _blendShapes[i];
                e.TargetWeight = (!string.IsNullOrEmpty(canonical) && e.NameLower == canonical) ? 100f : 0f;
            }
        }

        private string MapExpressionToShapeName(string expr)
        {
            switch (expr)
            {
                case "happy":
                    return HasShape("happy") ? "happy" : null;
                case "excited":
                case "cheer":
                    if (HasShape("excited")) return "excited";
                    return HasShape("happy") ? "happy" : null;
                case "worried":
                case "nervous":
                case "warn":
                    return HasShape("worried") ? "worried" : null;
                case "surprised":
                    return HasShape("surprised") ? "surprised" : null;
                case "thinking":
                case "scout":
                    return HasShape("thinking") ? "thinking" : null;
                case "angry":
                case "mad":
                case "annoyed":
                    // 自定义 GLB 若含 angry 形态键则直驱；内置 5 键小鱼回退至皱眉 worried 并配合鼓鳃急扇鳍动画
                    if (HasShape("angry")) return "angry";
                    return HasShape("worried") ? "worried" : null;
                default:
                    return null; // neutral -> 所有形态键归零
            }
        }

        private bool HasShape(string nameLower)
        {
            for (int i = 0; i < _blendShapes.Count; i++)
            {
                if (_blendShapes[i].NameLower == nameLower) return true;
            }
            return false;
        }

        /// <summary>
        /// 精准 HSV 蓝主色选区换色：
        /// - 只对默认小鱼原始蓝主色（H ∈ [180°..247°]、S >= 0.21，平滑羽化）进行目标色重映射；
        /// - 100% 完整保留白色肚皮、白肚阴影、白色扇贝帽、白色鳍底、暖金蝴蝶结刺绣与面部眼睛腮红。
        /// </summary>
        private void ApplySelectiveRecolor(Color targetColor)
        {
            if (_recolorTextures.Count == 0) return;

            Color.RGBToHSV(targetColor, out float targetH, out float targetS, out float targetV);
            const float refH = 0.618f; // 原始小鱼主蓝 ~222.5°
            const float refS = 0.52f;
            const float refV = 0.78f;
            float vScale = Mathf.Clamp(targetV / refV, 0.52f, 1.22f);
            float vFactor = 1f + (vScale - 1f) * 0.78f;

            for (int t = 0; t < _recolorTextures.Count; t++)
            {
                RecolorTextureEntry entry = _recolorTextures[t];
                if (entry.Texture == null || entry.OriginalPixels == null) continue;

                Color32[] src = entry.OriginalPixels;
                Color32[] dst = entry.WorkBuffer;

                for (int i = 0; i < src.Length; i++)
                {
                    Color32 px = src[i];
                    if (px.a == 0 || (px.r == 0 && px.g == 0 && px.b == 0))
                    {
                        dst[i] = px;
                        continue;
                    }

                    float r = px.r * (1f / 255f);
                    float g = px.g * (1f / 255f);
                    float b = px.b * (1f / 255f);

                    RgbToHsvFast(r, g, b, out float h, out float s, out float v);

                    // 蓝主色平滑遮罩：白肚(S<=0.14)、白帽(S<=0.18)、浅紫帽影(H>=0.685)、金边(H≈0.11) 全部严格为 0
                    float hueIn = SmoothStep(0.50f, 0.56f, h) * (1f - SmoothStep(0.645f, 0.685f, h));
                    float satIn = SmoothStep(0.21f, 0.34f, s);
                    float mask = hueIn * satIn;

                    if (mask <= 0.001f)
                    {
                        dst[i] = px;
                        continue;
                    }

                    float newH = (targetH + (h - refH) * 0.35f + 1f) % 1f;
                    float newS = Mathf.Clamp01(targetS * (s / refS));
                    float newV = Mathf.Clamp01(v * vFactor);

                    HsvToRgbFast(newH, newS, newV, out float nr, out float ng, out float nb);

                    float fr = r + (nr - r) * mask;
                    float fg = g + (ng - g) * mask;
                    float fb = b + (nb - b) * mask;

                    dst[i] = new Color32(
                        (byte)Mathf.Clamp(Mathf.RoundToInt(fr * 255f), 0, 255),
                        (byte)Mathf.Clamp(Mathf.RoundToInt(fg * 255f), 0, 255),
                        (byte)Mathf.Clamp(Mathf.RoundToInt(fb * 255f), 0, 255),
                        px.a);
                }

                entry.Texture.SetPixels32(dst);
                entry.Texture.Apply(updateMipmaps: true, makeNoLongerReadable: false);
            }
        }

        private static bool IsFaceOrNonRecolorMaterial(string matName, string texName)
        {
            string combined = ((matName ?? "") + " " + (texName ?? "")).ToLowerInvariant();
            return combined.Contains("face") || combined.Contains("eye") ||
                   combined.Contains("cheek") || combined.Contains("mouth");
        }

        private static void RgbToHsvFast(float r, float g, float b, out float h, out float s, out float v)
        {
            float max = r > g ? (r > b ? r : b) : (g > b ? g : b);
            float min = r < g ? (r < b ? r : b) : (g < b ? g : b);
            float d = max - min;
            v = max;
            s = max > 1e-5f ? d / max : 0f;
            if (d < 1e-5f)
            {
                h = 0f;
                return;
            }

            if (max == r) h = ((g - b) / d) % 6f;
            else if (max == g) h = ((b - r) / d) + 2f;
            else h = ((r - g) / d) + 4f;

            h *= (1f / 6f);
            if (h < 0f) h += 1f;
        }

        private static void HsvToRgbFast(float h, float s, float v, out float r, out float g, out float b)
        {
            float h6 = ((h % 1f + 1f) % 1f) * 6f;
            float c = v * s;
            float x = c * (1f - Mathf.Abs((h6 % 2f) - 1f));
            float m = v - c;
            float r1, g1, b1;
            int seg = (int)h6;
            switch (seg)
            {
                case 0: r1 = c; g1 = x; b1 = 0f; break;
                case 1: r1 = x; g1 = c; b1 = 0f; break;
                case 2: r1 = 0f; g1 = c; b1 = x; break;
                case 3: r1 = 0f; g1 = x; b1 = c; break;
                case 4: r1 = x; g1 = 0f; b1 = c; break;
                default: r1 = c; g1 = 0f; b1 = x; break;
            }
            r = Mathf.Clamp01(r1 + m);
            g = Mathf.Clamp01(g1 + m);
            b = Mathf.Clamp01(b1 + m);
        }

        private static float SmoothStep(float e0, float e1, float x)
        {
            float t = Mathf.Clamp01((x - e0) / (e1 - e0));
            return t * t * (3f - 2f * t);
        }

        private static float ColorDistance(Color a, Color b)
        {
            float dr = a.r - b.r;
            float dg = a.g - b.g;
            float db = a.b - b.b;
            return Mathf.Sqrt(dr * dr + dg * dg + db * db);
        }

        private static byte[] TryGetEmbeddedFishBytes()
        {
            if (_cachedEmbeddedFishBytes != null) return _cachedEmbeddedFishBytes;
            try
            {
                Assembly asm = typeof(GlbVisualLoader).Assembly;
                using (Stream s = asm.GetManifestResourceStream(EmbeddedFishResourceName))
                {
                    if (s == null) return null;
                    using (var ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        _cachedEmbeddedFishBytes = ms.ToArray();
                        return _cachedEmbeddedFishBytes;
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        private string ResolveGlbPath()
        {
            if (string.IsNullOrEmpty(_modelsDir) || !Directory.Exists(_modelsDir)) return null;
            string preferred = Path.Combine(_modelsDir, _fileName);
            if (File.Exists(preferred)) return preferred;

            try
            {
                string[] anyGlb = Directory.GetFiles(_modelsDir, "*.glb", SearchOption.TopDirectoryOnly);
                return anyGlb.Length > 0 ? anyGlb[0] : null;
            }
            catch
            {
                return null;
            }
        }
    }
}
