using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 可逆半透明幽灵微光覆层（「灵魂相随」死亡态专用）：
    /// - 优先复用《PEAK》原版 PlayerGhost 的真实幽灵着色器/材质模板，保留伴侣贴图并驱动原版 _PlayerColor / _Opacity；
    /// - 仅在主菜单或场景尚未载入 PlayerGhost 资产时轻量回退至透明着色器；
    /// - 玩家复活或关闭预览时 100% 还原原材质并销毁临时材质，零内存泄漏。
    /// </summary>
    internal sealed class GhostEffectOverlay : IDisposable
    {
        private static Material _cachedNativeGhostTemplate;
        private static float _nextGhostTemplateSearchAt;

        private readonly List<RendererEntry> _entries = new List<RendererEntry>();
        private readonly List<Material> _ghostMaterials = new List<Material>();
        private Transform _boundRoot;
        private bool _active;
        private bool _usingNativeGhostMaterial;
        private float _pulseTime;

        private sealed class RendererEntry
        {
            public Renderer Renderer;
            public Material[] OriginalMaterials;
        }

        public bool IsActive => _active;

        private static Material TryResolveNativePlayerGhostMaterial()
        {
            if (_cachedNativeGhostTemplate != null && _cachedNativeGhostTemplate.shader != null)
                return _cachedNativeGhostTemplate;
            if (Time.unscaledTime < _nextGhostTemplateSearchAt)
                return null;

            _nextGhostTemplateSearchAt = Time.unscaledTime + 2.0f;
            try
            {
                PlayerGhost liveGhost = Character.localCharacter != null ? Character.localCharacter.Ghost : null;
                Material m = ExtractGhostMaterial(liveGhost);
                if (m != null)
                {
                    _cachedNativeGhostTemplate = m;
                    return m;
                }

                PlayerGhost[] allGhosts = Resources.FindObjectsOfTypeAll<PlayerGhost>();
                for (int i = 0; i < allGhosts.Length; i++)
                {
                    m = ExtractGhostMaterial(allGhosts[i]);
                    if (m != null)
                    {
                        _cachedNativeGhostTemplate = m;
                        return m;
                    }
                }
            }
            catch { }

            return null;
        }

        private static Material ExtractGhostMaterial(PlayerGhost ghost)
        {
            if (ghost == null || ghost.PlayerRenderers == null) return null;
            for (int i = 0; i < ghost.PlayerRenderers.Length; i++)
            {
                Renderer r = ghost.PlayerRenderers[i];
                if (r != null && r.sharedMaterial != null && r.sharedMaterial.shader != null)
                {
                    return r.sharedMaterial;
                }
            }
            return null;
        }

        public void SetActive(Transform root, bool enabled, Color baseColor)
        {
            if (!enabled || root == null)
            {
                RestoreAndClear();
                return;
            }

            if (_active && _boundRoot == root)
            {
                UpdateTint(baseColor, _pulseTime);
                return;
            }

            RestoreAndClear();
            _boundRoot = root;
            _active = true;

            Material nativeGhostTemplate = TryResolveNativePlayerGhostMaterial();
            _usingNativeGhostMaterial = nativeGhostTemplate != null;

            Shader fallbackShader = _usingNativeGhostMaterial
                ? nativeGhostTemplate.shader
                : (Shader.Find("Universal Render Pipeline/Unlit") ??
                   Shader.Find("Sprites/Default") ??
                   Shader.Find("UI/Default"));
            if (fallbackShader == null) return;

            bool isUrpUnlit = !_usingNativeGhostMaterial &&
                              fallbackShader.name.IndexOf("Universal Render Pipeline/Unlit", StringComparison.OrdinalIgnoreCase) >= 0;

            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer) continue;

                Material[] orig = r.sharedMaterials;
                if (orig == null || orig.Length == 0) continue;

                Material[] swapped = new Material[orig.Length];
                for (int m = 0; m < orig.Length; m++)
                {
                    Material src = orig[m];
                    Material gm = _usingNativeGhostMaterial
                        ? new Material(nativeGhostTemplate)
                        : new Material(fallbackShader);
                    Texture tex = null;
                    if (src != null)
                    {
                        if (src.HasProperty("_BaseTexture")) tex = src.GetTexture("_BaseTexture");
                        if (tex == null && src.HasProperty("_BaseMap")) tex = src.GetTexture("_BaseMap");
                        if (tex == null && src.HasProperty("_MainTex")) tex = src.GetTexture("_MainTex");
                    }
                    if (tex != null)
                    {
                        if (gm.HasProperty("_BaseTexture")) gm.SetTexture("_BaseTexture", tex);
                        if (gm.HasProperty("_BaseMap")) gm.SetTexture("_BaseMap", tex);
                        if (gm.HasProperty("_MainTex")) gm.SetTexture("_MainTex", tex);
                    }

                    if (isUrpUnlit)
                    {
                        if (gm.HasProperty("_Surface")) gm.SetFloat("_Surface", 1f);
                        if (gm.HasProperty("_Blend")) gm.SetFloat("_Blend", 0f);
                        if (gm.HasProperty("_SrcBlend")) gm.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                        if (gm.HasProperty("_DstBlend")) gm.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                        if (gm.HasProperty("_ZWrite")) gm.SetFloat("_ZWrite", 0f);
                        if (gm.HasProperty("_Cull")) gm.SetFloat("_Cull", 2f);
                        gm.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                        gm.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
                    }

                    swapped[m] = gm;
                    _ghostMaterials.Add(gm);
                }

                _entries.Add(new RendererEntry { Renderer = r, OriginalMaterials = orig });
                r.sharedMaterials = swapped;
            }

            UpdateTint(baseColor, _pulseTime);
        }

        public void Tick(float dt, Color baseColor)
        {
            if (!_active) return;
            _pulseTime += Mathf.Clamp(dt, 0.0001f, 0.1f);
            UpdateTint(baseColor, _pulseTime);
        }

        private void UpdateTint(Color baseColor, float t)
        {
            if (_ghostMaterials.Count == 0) return;
            float pulse = 0.5f + 0.5f * Mathf.Sin(t * 2.1f);
            Color spectral = Color.Lerp(baseColor, new Color(0.74f, 0.94f, 1.0f, 1f), 0.56f);
            spectral.a = Mathf.Lerp(0.46f, 0.66f, pulse);
            for (int i = 0; i < _ghostMaterials.Count; i++)
            {
                Material gm = _ghostMaterials[i];
                if (gm == null) continue;
                if (gm.HasProperty("_PlayerColor")) gm.SetColor("_PlayerColor", spectral);
                if (gm.HasProperty("_Opacity")) gm.SetFloat("_Opacity", spectral.a);
                ShaderHelper.ApplyColor(gm, spectral);
            }
        }

        public void RestoreAndClear()
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                RendererEntry e = _entries[i];
                if (e.Renderer != null && e.OriginalMaterials != null)
                {
                    try { e.Renderer.sharedMaterials = e.OriginalMaterials; } catch { }
                }
            }
            _entries.Clear();

            for (int i = 0; i < _ghostMaterials.Count; i++)
            {
                if (_ghostMaterials[i] != null) UnityEngine.Object.Destroy(_ghostMaterials[i]);
            }
            _ghostMaterials.Clear();

            _boundRoot = null;
            _active = false;
        }

        public void Dispose()
        {
            RestoreAndClear();
        }
    }

    internal static class ShaderHelper
    {
        private static readonly string[] LitShaderCandidates =
        {
            "Universal Render Pipeline/Lit",
            "Universal Render Pipeline/Simple Lit",
            "Universal Render Pipeline/Unlit",
            "Sprites/Default",
            "UI/Default"
        };

        private static readonly string[] TransparentShaderCandidates =
        {
            "Sprites/Default",
            "Universal Render Pipeline/Unlit",
            "UI/Default"
        };

        private static Material _cachedPeakStylizedTemplate;
        private static bool _peakTemplateSearched;
        private static float _nextPeakTemplateSearchAt;

        public static Material CreateOpaqueMaterial(Color color, Color? emissionColor, ManualLogSource log)
        {
            Shader shader = FindFirstShader(LitShaderCandidates);
            if (shader == null)
            {
                log?.LogWarning("[Visual] 未找到 URP/Sprites 着色器，尝试回退内置默认材质。");
                shader = Shader.Find("Hidden/InternalErrorShader");
            }

            Material mat = new Material(shader);
            ApplyColor(mat, color);

            if (emissionColor.HasValue)
            {
                if (mat.HasProperty("_EmissionColor"))
                {
                    mat.EnableKeyword("_EMISSION");
                    mat.SetColor("_EmissionColor", emissionColor.Value);
                }
            }

            // 对齐《PEAK》柔和哑光手绘质感，避免塑料高光与生硬环境反射
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0.08f);
            if (mat.HasProperty("_SpecularHighlights")) mat.SetFloat("_SpecularHighlights", 0f);
            if (mat.HasProperty("_EnvironmentReflections")) mat.SetFloat("_EnvironmentReflections", 0f);
            mat.EnableKeyword("_SPECULARHIGHLIGHTS_OFF");
            mat.EnableKeyword("_ENVIRONMENTREFLECTIONS_OFF");

            return mat;
        }

        /// <summary>
        /// 在进入游戏场景后，从玩家装扮/原版物品中探测《PEAK》原生的风格化 URP 材质模板，
        /// 将伴侣不透明网格的着色器、光照渐变与渲染层与玩家对齐，并开启阴影接收使其真正融入世界氛围。
        /// 仅原位切换 material.shader 并保留原有贴图对象引用，100% 兼容小鱼分色换色与幽灵覆层。
        /// </summary>
        public static bool TryAlignVisualWithPeakPlayer(Transform visualRoot, Character referencePlayer, bool allowCastShadows, ManualLogSource log)
        {
            if (visualRoot == null || referencePlayer == null) return false;

            // 1) 对齐玩家渲染层与 URP 光照探针 / 光照层掩码（伴侣无碰撞体，不会引发任何物理碰撞）
            int playerLayer = referencePlayer.gameObject.layer;
            uint playerRenderingLayerMask = 0u;
            bool hasPlayerRenderProps = false;
            var playerLightProbeUsage = UnityEngine.Rendering.LightProbeUsage.BlendProbes;
            var playerReflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.BlendProbes;
            try
            {
                if (referencePlayer.refs != null && referencePlayer.refs.mainRenderer != null)
                {
                    Renderer mr = referencePlayer.refs.mainRenderer;
                    playerLayer = mr.gameObject.layer;
                    playerRenderingLayerMask = mr.renderingLayerMask;
                    playerLightProbeUsage = mr.lightProbeUsage;
                    playerReflectionProbeUsage = mr.reflectionProbeUsage;
                    hasPlayerRenderProps = true;
                }
            }
            catch { }

            Camera mainCam = Camera.main;
            if (mainCam == null || (mainCam.cullingMask & (1 << playerLayer)) != 0)
            {
                ApplyLayerRecursive(visualRoot, playerLayer);
            }

            // 2) 查找《PEAK》原生风格化着色器模板（严格限定 W/Peak_Standard 等原生着色器，绝不误采普通 URP/Lit）
            Material template = ResolvePeakNativeTemplate(referencePlayer);

            Renderer[] renderers = visualRoot.GetComponentsInChildren<Renderer>(true);
            int alignedMatCount = 0;
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer) continue;

                bool isTransparentQuad = IsTransparentOrSpriteRenderer(r);
                if (isTransparentQuad)
                {
                    // 透明 2D 立绘 / Live2D Quad 禁止投射与接收阴影，避免地上出现整块灰色矩形影
                    r.receiveShadows = false;
                    r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    continue;
                }

                // 开启真实阴影接收并对齐玩家的 URP 光照层与光照探针设置
                r.receiveShadows = true;
                r.shadowCastingMode = allowCastShadows
                    ? UnityEngine.Rendering.ShadowCastingMode.On
                    : UnityEngine.Rendering.ShadowCastingMode.Off;
                if (hasPlayerRenderProps)
                {
                    try
                    {
                        if (playerRenderingLayerMask != 0u) r.renderingLayerMask = playerRenderingLayerMask;
                        r.lightProbeUsage = playerLightProbeUsage;
                        r.reflectionProbeUsage = playerReflectionProbeUsage;
                    }
                    catch { }
                }

                Material[] mats = r.sharedMaterials;
                if (mats == null) continue;
                for (int m = 0; m < mats.Length; m++)
                {
                    Material mat = mats[m];
                    if (mat == null) continue;
                    // 跳过透明混合材质（如 2D 立绘透明片、幽灵临时材质）
                    if (mat.renderQueue >= (int)UnityEngine.Rendering.RenderQueue.Transparent) continue;
                    if (mat.shader != null && mat.shader.name.IndexOf("Sprites/Default", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                    if (template != null && template.shader != null && mat.shader != template.shader)
                    {
                        AdoptPeakShaderOnMaterial(mat, template);
                        alignedMatCount++;
                    }
                    else
                    {
                        // 即使暂未命中原生模板，也保持哑光无高光参数融入世界氛围
                        if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
                        if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0.08f);
                        if (mat.HasProperty("_SpecularHighlights")) mat.SetFloat("_SpecularHighlights", 0f);
                        if (mat.HasProperty("_EnvironmentReflections")) mat.SetFloat("_EnvironmentReflections", 0f);
                        mat.EnableKeyword("_SPECULARHIGHLIGHTS_OFF");
                        mat.EnableKeyword("_ENVIRONMENTREFLECTIONS_OFF");
                    }
                }
            }

            if (alignedMatCount > 0 && template != null)
            {
                log?.LogInfo($"[Visual:PeakAlign] 伴侣渲染已对齐《PEAK》原生风格：layer={playerLayer}，renderMask={playerRenderingLayerMask}，shader={template.shader.name}，mats={alignedMatCount}");
            }
            return template != null;
        }

        public static void SetCompanionShadowCasting(Transform visualRoot, bool castShadows)
        {
            if (visualRoot == null) return;
            var mode = castShadows
                ? UnityEngine.Rendering.ShadowCastingMode.On
                : UnityEngine.Rendering.ShadowCastingMode.Off;
            Renderer[] renderers = visualRoot.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer) continue;
                if (IsTransparentOrSpriteRenderer(r))
                {
                    if (r.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.Off)
                        r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    continue;
                }
                if (r.shadowCastingMode != mode) r.shadowCastingMode = mode;
            }
        }

        private static bool IsTransparentOrSpriteRenderer(Renderer r)
        {
            if (r == null) return false;
            Material[] mats = r.sharedMaterials;
            if (mats == null || mats.Length == 0) return false;
            for (int i = 0; i < mats.Length; i++)
            {
                Material m = mats[i];
                if (m == null) continue;
                if (m.renderQueue >= (int)UnityEngine.Rendering.RenderQueue.Transparent) return true;
                if (m.shader != null)
                {
                    string n = m.shader.name ?? string.Empty;
                    if (n.IndexOf("Sprites/Default", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("UI/Default", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
            return false;
        }

        private static void ApplyLayerRecursive(Transform root, int layer)
        {
            if (root == null || layer < 0 || layer > 31) return;
            if (root.gameObject.layer != layer) root.gameObject.layer = layer;
            for (int i = 0; i < root.childCount; i++)
            {
                ApplyLayerRecursive(root.GetChild(i), layer);
            }
        }

        private static Material ResolvePeakNativeTemplate(Character referencePlayer)
        {
            if (_cachedPeakStylizedTemplate != null && _cachedPeakStylizedTemplate.shader != null)
                return _cachedPeakStylizedTemplate;
            if (_peakTemplateSearched && Time.unscaledTime < _nextPeakTemplateSearchAt)
                return null;

            _peakTemplateSearched = true;
            _nextPeakTemplateSearchAt = Time.unscaledTime + 2.0f;

            // 优先 1：从 ItemDatabase 采集最干净的《PEAK》原生 W/Peak_Standard 风格化材质（背包/提灯/椰子等）
            try
            {
                string[] probeItems = { "Backpack", "Lantern", "Coconut", "CoconutHalf", "Marshmallow", "RopeSpool" };
                for (int i = 0; i < probeItems.Length; i++)
                {
                    if (ItemDatabase.TryGetItem(probeItems[i], out Item item) && item != null)
                    {
                        Material cand = FindCleanTexturedOpaqueMaterial(item.gameObject);
                        if (cand != null)
                        {
                            _cachedPeakStylizedTemplate = cand;
                            return cand;
                        }
                    }
                }
                for (ushort id = 0; id < 200; id++)
                {
                    if (ItemDatabase.TryGetItem(id, out Item item) && item != null)
                    {
                        Material cand = FindCleanTexturedOpaqueMaterial(item.gameObject);
                        if (cand != null)
                        {
                            _cachedPeakStylizedTemplate = cand;
                            return cand;
                        }
                    }
                }
            }
            catch { }

            // 优先 2：从玩家帽子/饰品采集原生 W/Peak_Standard 材质
            try
            {
                if (referencePlayer != null && referencePlayer.refs != null)
                {
                    CustomizationRefs crefs = referencePlayer.refs.customization != null
                        ? referencePlayer.refs.customization.GetComponent<CustomizationRefs>()
                        : null;
                    if (crefs != null && crefs.playerHats != null)
                    {
                        for (int i = 0; i < crefs.playerHats.Length; i++)
                        {
                            if (crefs.playerHats[i] == null) continue;
                            Material cand = ValidatePeakTemplateMaterial(crefs.playerHats[i].sharedMaterial);
                            if (cand != null)
                            {
                                _cachedPeakStylizedTemplate = cand;
                                return cand;
                            }
                        }
                    }
                }
            }
            catch { }

            // 优先 3：直接查找已载入内存的《PEAK》原生 W/Peak_Standard 着色器构造干净模板
            try
            {
                Shader peakStd = Shader.Find("W/Peak_Standard");
                if (peakStd != null)
                {
                    var synth = new Material(peakStd) { name = "PeakCompanion_PeakStandardTemplate" };
                    _cachedPeakStylizedTemplate = synth;
                    return synth;
                }
            }
            catch { }

            // 兜底 4：玩家角色本体 W/Character
            try
            {
                if (referencePlayer != null && referencePlayer.refs != null && referencePlayer.refs.mainRenderer != null)
                {
                    Material bodyMat = referencePlayer.refs.mainRenderer.sharedMaterial;
                    if (bodyMat != null && bodyMat.shader != null && IsPeakNativeStylizedShader(bodyMat.shader.name))
                    {
                        _cachedPeakStylizedTemplate = bodyMat;
                        return bodyMat;
                    }
                }
            }
            catch { }

            return null;
        }

        private static bool IsPeakNativeStylizedShader(string shaderName)
        {
            if (string.IsNullOrEmpty(shaderName)) return false;
            return string.Equals(shaderName, "W/Peak_Standard", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(shaderName, "W/Character", StringComparison.OrdinalIgnoreCase);
        }

        private static Material FindCleanTexturedOpaqueMaterial(GameObject root)
        {
            if (root == null) return null;
            Renderer[] rends = root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < rends.Length; i++)
            {
                if (rends[i] == null || rends[i] is ParticleSystemRenderer) continue;
                Material cand = ValidatePeakTemplateMaterial(rends[i].sharedMaterial);
                if (cand != null) return cand;
            }
            return null;
        }

        private static Material ValidatePeakTemplateMaterial(Material mat)
        {
            if (mat == null || mat.shader == null) return null;
            if (mat.renderQueue >= (int)UnityEngine.Rendering.RenderQueue.Transparent) return null;
            string sname = mat.shader.name ?? string.Empty;
            // 严格只接受《PEAK》原生 W/Peak_Standard（带 _BaseTexture，享受原版昼夜/群系阴影与雾效曲线），
            // 绝不接受普通 Universal Render Pipeline/Lit 冒充模板导致静默跳过！
            if (!string.Equals(sname, "W/Peak_Standard", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!mat.HasProperty("_BaseTexture") && !mat.HasProperty("_MainTex") && !mat.HasProperty("_BaseMap"))
                return null;
            return mat;
        }

        private static void AdoptPeakShaderOnMaterial(Material mat, Material template)
        {
            if (mat == null || template == null || template.shader == null) return;

            Texture origTex = null;
            if (mat.HasProperty("_BaseTexture")) origTex = mat.GetTexture("_BaseTexture");
            if (origTex == null && mat.HasProperty("_BaseMap")) origTex = mat.GetTexture("_BaseMap");
            if (origTex == null && mat.HasProperty("_MainTex")) origTex = mat.GetTexture("_MainTex");

            Color origColor = Color.white;
            if (mat.HasProperty("_BaseColor")) origColor = mat.GetColor("_BaseColor");
            else if (mat.HasProperty("_Color")) origColor = mat.GetColor("_Color");
            else if (mat.HasProperty("_Tint")) origColor = mat.GetColor("_Tint");

            bool hadAlphaClip = mat.IsKeywordEnabled("_ALPHATEST_ON");
            bool hadEmission = mat.IsKeywordEnabled("_EMISSION");
            Color origEmission = mat.HasProperty("_EmissionColor") ? mat.GetColor("_EmissionColor") : Color.black;
            float origCutoff = mat.HasProperty("_Cutoff") ? mat.GetFloat("_Cutoff") : 0.5f;
            float origCull = mat.HasProperty("_Cull") ? mat.GetFloat("_Cull") : -1f;

            // 先继承原版模板的风格化光照与雾效参数，再彻底清理模板附带的 UV2/高亮/覆雪/叠层纹理，回填伴侣自身贴图与原色
            mat.CopyPropertiesFromMaterial(template);
            mat.shader = template.shader;
            mat.CopyPropertiesFromMaterial(template);

            // 禁用所有可能破坏小鱼 UV0 贴图映射、叠加绿顶/雪顶/三平面纹理或常亮交互描边的模板关键字
            string[] keywordsToDisable =
            {
                "_INTERACTABLE_ON",
                "_USEUV2_ON",
                "_USETOPCOLOR_ON",
                "_USELOCALTOPCOLOR_ON",
                "_TRIPLANAR1_ON", "_TRIPLANAR2_ON", "_TRIPLANAR3_ON", "_TRIPLANAR4_ON",
                "_TRIPLANAR1ON_ON", "_TRIPLANAR2ON_ON", "_TRIPLANAR3ON_ON", "_TRIPLANAR4ON_ON",
                "_TOPTRIPLANAR1ON_ON", "_TOPTRIPLANAR2ON_ON",
                "_FLIP1_ON", "_FLIP2_ON", "_FLIPHEIGHTMASK_ON", "_FLIPCAVITYMAP_ON"
            };
            for (int i = 0; i < keywordsToDisable.Length; i++)
            {
                mat.DisableKeyword(keywordsToDisable[i]);
            }

            // 清空模板自带的辅助叠加层纹理与颜色，防止背包/椰子杂色纹理串印
            string[] extraTexProps = { "_Texture1", "_Texture2", "_Texture3", "_Texture4" };
            for (int i = 0; i < extraTexProps.Length; i++)
            {
                if (mat.HasProperty(extraTexProps[i])) mat.SetTexture(extraTexProps[i], null);
            }
            string[] extraColorProps = { "_TopColor", "_Color1", "_Color2", "_Color3", "_Color4" };
            for (int i = 0; i < extraColorProps.Length; i++)
            {
                if (mat.HasProperty(extraColorProps[i])) mat.SetColor(extraColorProps[i], Color.clear);
            }

            // 若原始材质为无贴图纯色材质，必须用白贴图覆盖，确保 W/Peak_Standard 正确显色；有贴图则完整保留原 Texture2D 引用以兼容分色换色
            Texture texToUse = origTex != null ? origTex : Texture2D.whiteTexture;
            if (mat.HasProperty("_BaseTexture")) mat.SetTexture("_BaseTexture", texToUse);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", texToUse);
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", texToUse);

            if (mat.HasProperty("_BaseTexAmount")) mat.SetFloat("_BaseTexAmount", 1f);
            if (mat.HasProperty("_Brightness")) mat.SetFloat("_Brightness", 1f);
            if (mat.HasProperty("_Tint")) mat.SetColor("_Tint", origColor);
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", origColor);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", origColor);

            // 清除可能从角色/道具模板带入的特殊渲染开关（UV2/交互常亮/覆雪/肤色混合/顶点色/第一人称幽灵隐身）
            string[] zeroFloats =
            {
                "_UseUV2", "_UseTopColor", "_UseLocalTopColor", "_UseSkinTone",
                "_VertexColorAmount", "_HueStr", "_HueStr1",
                "_VertexGhost", "_Interactable", "_INTERACTABLE",
                "_StatusGlow", "_Glow", "_Clip", "_Petrify", "_Desaturate", "_Spin",
                "_AddSpecular", "_BaseMetallic", "_Metallic",
                "_Triplanar1On", "_Triplanar2On", "_Triplanar3On", "_Triplanar4On",
                "_TopDown1On", "_TopDown2On", "_TopDown3On",
                "_UseHeightMask1", "_UseHeightMask2", "_UseHeightMask3", "_UseHeightMask4",
                "_SpecularHighlights", "_EnvironmentReflections"
            };
            for (int i = 0; i < zeroFloats.Length; i++)
            {
                if (mat.HasProperty(zeroFloats[i])) mat.SetFloat(zeroFloats[i], 0f);
            }

            if (mat.HasProperty("_SkinColor")) mat.SetColor("_SkinColor", Color.white);
            if (mat.HasProperty("_Opacity")) mat.SetFloat("_Opacity", 1f);
            if (mat.HasProperty("_BaseSmooth")) mat.SetFloat("_BaseSmooth", 0.08f);
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0.08f);
            if (origCull >= 0f && mat.HasProperty("_Cull")) mat.SetFloat("_Cull", origCull);

            if (hadEmission && origEmission.maxColorComponent > 0.01f && mat.HasProperty("_EmissionColor"))
            {
                mat.EnableKeyword("_EMISSION");
                mat.SetColor("_EmissionColor", origEmission);
            }
            else
            {
                mat.DisableKeyword("_EMISSION");
                if (mat.HasProperty("_EmissionColor")) mat.SetColor("_EmissionColor", Color.black);
            }

            if (hadAlphaClip)
            {
                if (mat.HasProperty("_AlphaClip")) mat.SetFloat("_AlphaClip", 1f);
                if (mat.HasProperty("_Cutoff")) mat.SetFloat("_Cutoff", origCutoff);
                mat.EnableKeyword("_ALPHATEST_ON");
            }
            else
            {
                mat.DisableKeyword("_ALPHATEST_ON");
                if (mat.HasProperty("_AlphaClip")) mat.SetFloat("_AlphaClip", 0f);
            }
        }

        public static Material CreateTransparentTextureMaterial(Texture2D texture, ManualLogSource log)
        {
            Shader shader = FindFirstShader(TransparentShaderCandidates);
            if (shader == null)
            {
                log?.LogWarning("[Visual] 未找到透明贴图着色器，Billboard 可能无法透明显示。");
                shader = Shader.Find("Hidden/InternalErrorShader");
            }

            Material mat = new Material(shader);
            if (mat.HasProperty("_BaseMap"))
                mat.SetTexture("_BaseMap", texture);
            if (mat.HasProperty("_MainTex"))
                mat.SetTexture("_MainTex", texture);
            ApplyColor(mat, Color.white);

            // URP Unlit 透明模式参数配置
            if (shader != null && shader.name.IndexOf("Universal Render Pipeline/Unlit", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f); // Transparent
                if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", 0f);     // Alpha
                if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
                if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 0f);       // Double-sided
                mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
            }

            return mat;
        }

        public static void ApplyColor(Material mat, Color color)
        {
            if (mat == null) return;
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
            if (mat.HasProperty("_Tint")) mat.SetColor("_Tint", color);
        }

        public static void StripAllColliders(GameObject root)
        {
            if (root == null) return;
            var colliders = root.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                if (colliders[i] != null)
                {
                    UnityEngine.Object.Destroy(colliders[i]);
                }
            }
        }

        private static Shader FindFirstShader(string[] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                Shader s = Shader.Find(names[i]);
                if (s != null) return s;
            }
            return null;
        }
    }
}
