using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx.Logging;
using Newtonsoft.Json.Linq;
using PeakCompanion.UI;
using UnityEngine;
using UnityEngine.Rendering;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 零外部依赖的纯 C# glTF 2.0 (.glb) 运行时加载器。
    /// 仅依赖游戏自带 Newtonsoft.Json + UnityEngine.Mesh + ImageConversion，支持内嵌 PNG/JPG 贴图、
    /// 层级节点、顶点色、法线与 URP Lit/Transparent/AlphaClip 材质。
    /// </summary>
    public sealed class RuntimeGlbImporter : IGlbModelImporter
    {
        private const uint GlbMagic = 0x46546C67; // "glTF"
        private const uint ChunkTypeJson = 0x4E4F534A; // "JSON"
        private const uint ChunkTypeBin = 0x004E4942;  // "BIN\0"

        private readonly ManualLogSource _log;

        public RuntimeGlbImporter(ManualLogSource log)
        {
            _log = log;
        }

        public bool TryLoadGlb(string filePath, Transform parent, out GameObject loadedRoot, out string infoOrError)
        {
            loadedRoot = null;
            infoOrError = null;

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                infoOrError = Loc.T("指定的 .glb 文件不存在。", "Specified .glb file not found.");
                return false;
            }

            byte[] fileBytes;
            try
            {
                fileBytes = File.ReadAllBytes(filePath);
            }
            catch (Exception ex)
            {
                infoOrError = Loc.F("读取文件失败：{0}", "Failed to read file: {0}", ex.Message);
                return false;
            }

            return ParseGlbInternal(
                fileBytes,
                Path.GetFileNameWithoutExtension(filePath),
                Path.GetDirectoryName(filePath),
                parent,
                out loadedRoot,
                out infoOrError);
        }

        public bool TryLoadGlbBytes(byte[] fileBytes, string displayName, Transform parent, out GameObject loadedRoot, out string infoOrError)
        {
            return ParseGlbInternal(
                fileBytes,
                string.IsNullOrWhiteSpace(displayName) ? "Embedded" : displayName.Trim(),
                null,
                parent,
                out loadedRoot,
                out infoOrError);
        }

        private bool ParseGlbInternal(byte[] fileBytes, string displayName, string baseDir, Transform parent, out GameObject loadedRoot, out string infoOrError)
        {
            loadedRoot = null;
            infoOrError = null;

            if (fileBytes == null || fileBytes.Length < 20)
            {
                infoOrError = Loc.T("文件过小，不是有效的 .glb 文件。", "File too small to be a valid .glb.");
                return false;
            }

            uint magic = BitConverter.ToUInt32(fileBytes, 0);
            uint version = BitConverter.ToUInt32(fileBytes, 4);
            if (magic != GlbMagic)
            {
                infoOrError = Loc.T("文件头不是 glTF Binary (.glb)。", "Invalid glTF Binary (.glb) header.");
                return false;
            }
            if (version != 2)
            {
                infoOrError = Loc.F("仅支持 glTF 2.0（当前版本 {0}）。", "Only glTF 2.0 is supported (found v{0}).", version);
                return false;
            }

            JObject json = null;
            byte[] binChunk = null;

            int offset = 12;
            while (offset + 8 <= fileBytes.Length)
            {
                uint chunkLen = BitConverter.ToUInt32(fileBytes, offset);
                uint chunkType = BitConverter.ToUInt32(fileBytes, offset + 4);
                offset += 8;
                if (offset + chunkLen > fileBytes.Length) break;

                if (chunkType == ChunkTypeJson && json == null)
                {
                    string jsonStr = Encoding.UTF8.GetString(fileBytes, offset, (int)chunkLen).TrimEnd('\0', ' ', '\t', '\r', '\n');
                    json = JObject.Parse(jsonStr);
                }
                else if (chunkType == ChunkTypeBin && binChunk == null)
                {
                    binChunk = new byte[chunkLen];
                    Buffer.BlockCopy(fileBytes, offset, binChunk, 0, (int)chunkLen);
                }

                offset += (int)chunkLen;
            }

            if (json == null)
            {
                infoOrError = Loc.T(".glb 缺少 JSON 数据块。", ".glb is missing JSON chunk.");
                return false;
            }

            if (HasExtension(json["extensionsRequired"] as JArray, "KHR_draco_mesh_compression") ||
                HasExtension(json["extensionsUsed"] as JArray, "KHR_draco_mesh_compression"))
            {
                infoOrError = Loc.T("此 .glb 使用了 Draco 压缩，请在导出时关闭 Draco 压缩。", "Draco compression is unsupported; re-export without Draco.");
                return false;
            }

            // 解析所有 Buffer（支持 BIN 块与 base64 data URI）
            var buffers = ResolveBuffers(json["buffers"] as JArray, binChunk, baseDir);
            var bufferViews = json["bufferViews"] as JArray ?? new JArray();
            var accessors = json["accessors"] as JArray ?? new JArray();
            var imagesArr = json["images"] as JArray ?? new JArray();
            var samplersArr = json["samplers"] as JArray ?? new JArray();
            var texturesArr = json["textures"] as JArray ?? new JArray();
            var materialsArr = json["materials"] as JArray ?? new JArray();
            var meshesArr = json["meshes"] as JArray ?? new JArray();
            var nodesArr = json["nodes"] as JArray ?? new JArray();

            var loadedTextures = LoadTextures(imagesArr, samplersArr, texturesArr, bufferViews, buffers);
            var loadedMaterials = LoadMaterials(materialsArr, loadedTextures);

            var rootGo = new GameObject(displayName + "_GLB");
            rootGo.transform.SetParent(parent, false);
            rootGo.transform.localPosition = Vector3.zero;
            rootGo.transform.localRotation = Quaternion.identity;
            rootGo.transform.localScale = Vector3.one;

            int meshCount = 0;
            int totalTriangles = 0;
            int totalBlendShapes = 0;

            try
            {
                var rootNodeIndices = ResolveSceneRootNodes(json, nodesArr);
                for (int i = 0; i < rootNodeIndices.Count; i++)
                {
                    BuildNodeRecursive(
                        rootNodeIndices[i],
                        rootGo.transform,
                        nodesArr,
                        meshesArr,
                        accessors,
                        bufferViews,
                        buffers,
                        loadedMaterials,
                        ref meshCount,
                        ref totalTriangles,
                        ref totalBlendShapes);
                }

                if (meshCount == 0)
                {
                    UnityEngine.Object.Destroy(rootGo);
                    infoOrError = Loc.T("该 .glb 未包含可渲染的三角形网格。", "No renderable triangle meshes found in .glb.");
                    return false;
                }

                loadedRoot = rootGo;
                infoOrError = totalBlendShapes > 0
                    ? Loc.F("{0} 网格 · {1:N0} 面 · {2} 贴图 · {3} 表情键", "{0} meshes · {1:N0} tris · {2} tex · {3} shapes", meshCount, totalTriangles, loadedTextures.Count, totalBlendShapes)
                    : Loc.F("{0} 网格 · {1:N0} 面 · {2} 贴图", "{0} meshes · {1:N0} tris · {2} tex", meshCount, totalTriangles, loadedTextures.Count);
                return true;
            }
            catch (Exception ex)
            {
                UnityEngine.Object.Destroy(rootGo);
                infoOrError = Loc.F("解析 .glb 失败：{0}", "Failed to parse .glb: {0}", ex.Message);
                return false;
            }
        }

        private static bool HasExtension(JArray arr, string ext)
        {
            if (arr == null) return false;
            for (int i = 0; i < arr.Count; i++)
            {
                if (string.Equals(arr[i]?.Value<string>(), ext, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static List<byte[]> ResolveBuffers(JArray buffersArr, byte[] binChunk, string baseDir)
        {
            var result = new List<byte[]>();
            if (buffersArr == null || buffersArr.Count == 0)
            {
                if (binChunk != null) result.Add(binChunk);
                return result;
            }

            for (int i = 0; i < buffersArr.Count; i++)
            {
                JObject b = buffersArr[i] as JObject;
                string uri = b?.Value<string>("uri");
                if (string.IsNullOrEmpty(uri))
                {
                    result.Add(i == 0 ? binChunk : null);
                }
                else if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    int comma = uri.IndexOf(',');
                    result.Add(comma > 0 ? Convert.FromBase64String(uri.Substring(comma + 1)) : null);
                }
                else if (!string.IsNullOrEmpty(baseDir))
                {
                    string extPath = Path.Combine(baseDir, Uri.UnescapeDataString(uri));
                    result.Add(File.Exists(extPath) ? File.ReadAllBytes(extPath) : null);
                }
                else
                {
                    result.Add(null);
                }
            }
            return result;
        }

        private Dictionary<int, Texture2D> LoadTextures(JArray imagesArr, JArray samplersArr, JArray texturesArr, JArray bufferViews, List<byte[]> buffers)
        {
            var imageCache = new Dictionary<int, Texture2D>();
            for (int i = 0; i < imagesArr.Count; i++)
            {
                JObject img = imagesArr[i] as JObject;
                if (img == null) continue;

                byte[] imgBytes = null;
                if (img["bufferView"] != null)
                {
                    int bvIdx = img.Value<int>("bufferView");
                    if (TryGetBufferViewSlice(bufferViews, buffers, bvIdx, out byte[] src, out int off, out int len, out _))
                    {
                        imgBytes = new byte[len];
                        Buffer.BlockCopy(src, off, imgBytes, 0, len);
                    }
                }
                else if (img["uri"] != null)
                {
                    string uri = img.Value<string>("uri");
                    if (!string.IsNullOrEmpty(uri) && uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        int comma = uri.IndexOf(',');
                        if (comma > 0) imgBytes = Convert.FromBase64String(uri.Substring(comma + 1));
                    }
                }

                if (imgBytes == null || imgBytes.Length == 0) continue;
                try
                {
                    var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true);
                    if (ImageConversion.LoadImage(tex, imgBytes, false))
                    {
                        tex.name = img.Value<string>("name") ?? $"GlbImage_{i}";
                        tex.wrapMode = TextureWrapMode.Repeat;
                        tex.filterMode = FilterMode.Bilinear;
                        imageCache[i] = tex;
                    }
                    else
                    {
                        UnityEngine.Object.Destroy(tex);
                    }
                }
                catch (Exception ex)
                {
                    _log?.LogWarning($"[GLB] 解码内嵌贴图 #{i} 失败: {ex.Message}");
                }
            }

            var texMap = new Dictionary<int, Texture2D>();
            for (int i = 0; i < texturesArr.Count; i++)
            {
                JObject t = texturesArr[i] as JObject;
                if (t?["source"] == null) continue;
                int srcIdx = t.Value<int>("source");
                if (imageCache.TryGetValue(srcIdx, out Texture2D tex))
                {
                    if (t["sampler"] != null)
                    {
                        int sampIdx = t.Value<int>("sampler");
                        if (sampIdx >= 0 && sampIdx < samplersArr.Count && samplersArr[sampIdx] is JObject samp)
                        {
                            if (samp["wrapS"] != null) tex.wrapModeU = MapWrapMode(samp.Value<int>("wrapS"));
                            if (samp["wrapT"] != null) tex.wrapModeV = MapWrapMode(samp.Value<int>("wrapT"));
                            if (samp["magFilter"] != null && samp.Value<int>("magFilter") == 9728)
                                tex.filterMode = FilterMode.Point;
                        }
                    }
                    texMap[i] = tex;
                }
            }
            return texMap;
        }

        private static TextureWrapMode MapWrapMode(int glWrap)
        {
            switch (glWrap)
            {
                case 33071: return TextureWrapMode.Clamp;
                case 33648: return TextureWrapMode.Mirror;
                default: return TextureWrapMode.Repeat;
            }
        }

        private List<Material> LoadMaterials(JArray materialsArr, Dictionary<int, Texture2D> textures)
        {
            var list = new List<Material>();
            for (int i = 0; i < materialsArr.Count; i++)
            {
                JObject m = materialsArr[i] as JObject;
                Color baseColor = Color.white;
                Texture2D baseMap = null;
                Texture2D emissionMap = null;
                Color emissionColor = Color.black;
                float metallic = 0f;
                float roughness = 0.65f;
                string alphaMode = m?.Value<string>("alphaMode") ?? "OPAQUE";
                float alphaCutoff = m?["alphaCutoff"] != null ? m.Value<float>("alphaCutoff") : 0.5f;
                bool doubleSided = m?["doubleSided"] != null && m.Value<bool>("doubleSided");

                JObject pbr = m?["pbrMetallicRoughness"] as JObject;
                if (pbr != null)
                {
                    if (pbr["baseColorFactor"] is JArray bcf && bcf.Count >= 3)
                    {
                        baseColor = new Color(
                            bcf[0].Value<float>(),
                            bcf[1].Value<float>(),
                            bcf[2].Value<float>(),
                            bcf.Count >= 4 ? bcf[3].Value<float>() : 1f);
                    }
                    if (pbr["baseColorTexture"]?["index"] != null)
                    {
                        textures.TryGetValue(pbr["baseColorTexture"].Value<int>("index"), out baseMap);
                    }
                    if (pbr["metallicFactor"] != null) metallic = Mathf.Clamp01(pbr.Value<float>("metallicFactor"));
                    if (pbr["roughnessFactor"] != null) roughness = Mathf.Clamp01(pbr.Value<float>("roughnessFactor"));
                }

                if (m?["emissiveFactor"] is JArray ef && ef.Count >= 3)
                {
                    emissionColor = new Color(ef[0].Value<float>(), ef[1].Value<float>(), ef[2].Value<float>(), 1f);
                }
                if (m?["emissiveTexture"]?["index"] != null)
                {
                    textures.TryGetValue(m["emissiveTexture"].Value<int>("index"), out emissionMap);
                }

                Material mat = CreateUrpMaterial(baseColor, baseMap, emissionColor, emissionMap, metallic, roughness, alphaMode, alphaCutoff, doubleSided);
                mat.name = m?.Value<string>("name") ?? $"GlbMat_{i}";
                list.Add(mat);
            }
            return list;
        }

        private Material CreateUrpMaterial(
            Color baseColor, Texture2D baseMap,
            Color emissionColor, Texture2D emissionMap,
            float metallic, float roughness,
            string alphaMode, float alphaCutoff, bool doubleSided)
        {
            bool isBlend = string.Equals(alphaMode, "BLEND", StringComparison.OrdinalIgnoreCase);
            bool isMask = string.Equals(alphaMode, "MASK", StringComparison.OrdinalIgnoreCase);

            Material mat = ShaderHelper.CreateOpaqueMaterial(baseColor, null, _log);
            if (baseMap != null)
            {
                if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", baseMap);
                if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", baseMap);
            }

            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", Mathf.Min(metallic, 0.15f));
            // 柔和哑光质感，贴合《PEAK》手绘世界氛围，避免刺眼塑料高光
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", Mathf.Clamp(1f - roughness, 0.04f, 0.16f));

            if (emissionMap != null || emissionColor.maxColorComponent > 0.01f)
            {
                if (mat.HasProperty("_EmissionColor"))
                {
                    mat.EnableKeyword("_EMISSION");
                    mat.SetColor("_EmissionColor", emissionColor.maxColorComponent > 0.01f ? emissionColor : Color.white);
                }
                if (emissionMap != null && mat.HasProperty("_EmissionMap"))
                {
                    mat.SetTexture("_EmissionMap", emissionMap);
                }
            }

            if (doubleSided && mat.HasProperty("_Cull"))
            {
                mat.SetFloat("_Cull", 0f);
            }

            if (isMask)
            {
                if (mat.HasProperty("_AlphaClip")) mat.SetFloat("_AlphaClip", 1f);
                if (mat.HasProperty("_Cutoff")) mat.SetFloat("_Cutoff", alphaCutoff);
                mat.EnableKeyword("_ALPHATEST_ON");
                mat.renderQueue = (int)RenderQueue.AlphaTest;
            }
            else if (isBlend)
            {
                if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f);
                if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", 0f);
                if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
                mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.renderQueue = (int)RenderQueue.Transparent;
            }

            return mat;
        }

        private static List<int> ResolveSceneRootNodes(JObject json, JArray nodesArr)
        {
            var roots = new List<int>();
            JArray scenes = json["scenes"] as JArray;
            int sceneIdx = json["scene"] != null ? json.Value<int>("scene") : 0;
            if (scenes != null && sceneIdx >= 0 && sceneIdx < scenes.Count)
            {
                JArray sceneNodes = scenes[sceneIdx]?["nodes"] as JArray;
                if (sceneNodes != null)
                {
                    for (int i = 0; i < sceneNodes.Count; i++)
                        roots.Add(sceneNodes[i].Value<int>());
                    return roots;
                }
            }

            // 无 scene 声明时回退为所有未被作为子节点的节点
            var childSet = new HashSet<int>();
            for (int i = 0; i < nodesArr.Count; i++)
            {
                if (nodesArr[i]?["children"] is JArray ch)
                {
                    for (int j = 0; j < ch.Count; j++) childSet.Add(ch[j].Value<int>());
                }
            }
            for (int i = 0; i < nodesArr.Count; i++)
            {
                if (!childSet.Contains(i)) roots.Add(i);
            }
            return roots;
        }

        private void BuildNodeRecursive(
            int nodeIdx, Transform parent, JArray nodesArr, JArray meshesArr,
            JArray accessors, JArray bufferViews, List<byte[]> buffers, List<Material> materials,
            ref int meshCount, ref int totalTriangles, ref int totalBlendShapes)
        {
            if (nodeIdx < 0 || nodeIdx >= nodesArr.Count) return;
            JObject node = nodesArr[nodeIdx] as JObject;
            if (node == null) return;

            var go = new GameObject(node.Value<string>("name") ?? $"Node_{nodeIdx}");
            go.transform.SetParent(parent, false);
            ApplyNodeTransform(go.transform, node);

            if (node["mesh"] != null)
            {
                int meshIdx = node.Value<int>("mesh");
                if (meshIdx >= 0 && meshIdx < meshesArr.Count && meshesArr[meshIdx] is JObject meshObj)
                {
                    BuildMeshPrimitives(go.transform, meshObj, accessors, bufferViews, buffers, materials, ref meshCount, ref totalTriangles, ref totalBlendShapes);
                }
            }

            if (node["children"] is JArray children)
            {
                for (int i = 0; i < children.Count; i++)
                {
                    BuildNodeRecursive(
                        children[i].Value<int>(), go.transform, nodesArr, meshesArr,
                        accessors, bufferViews, buffers, materials,
                        ref meshCount, ref totalTriangles, ref totalBlendShapes);
                }
            }
        }

        private static void ApplyNodeTransform(Transform t, JObject node)
        {
            if (node["matrix"] is JArray mArr && mArr.Count == 16)
            {
                // glTF 列主序 4x4 矩阵，转换 X 镜像（右手系 -> Unity 左手系）
                var m = new Matrix4x4();
                for (int col = 0; col < 4; col++)
                {
                    for (int row = 0; row < 4; row++)
                    {
                        m[row, col] = mArr[col * 4 + row].Value<float>();
                    }
                }
                Matrix4x4 flip = Matrix4x4.Scale(new Vector3(-1f, 1f, 1f));
                Matrix4x4 u = flip * m * flip;
                t.localPosition = new Vector3(u.m03, u.m13, u.m23);
                Vector3 colX = new Vector3(u.m00, u.m10, u.m20);
                Vector3 colY = new Vector3(u.m01, u.m11, u.m21);
                Vector3 colZ = new Vector3(u.m02, u.m12, u.m22);
                t.localScale = new Vector3(colX.magnitude, colY.magnitude, colZ.magnitude);
                if (colZ.sqrMagnitude > 0.00001f && colY.sqrMagnitude > 0.00001f)
                    t.localRotation = Quaternion.LookRotation(colZ.normalized, colY.normalized);
                return;
            }

            if (node["translation"] is JArray tr && tr.Count >= 3)
            {
                t.localPosition = new Vector3(-tr[0].Value<float>(), tr[1].Value<float>(), tr[2].Value<float>());
            }
            if (node["rotation"] is JArray rot && rot.Count >= 4)
            {
                t.localRotation = new Quaternion(rot[0].Value<float>(), -rot[1].Value<float>(), -rot[2].Value<float>(), rot[3].Value<float>());
            }
            if (node["scale"] is JArray sc && sc.Count >= 3)
            {
                t.localScale = new Vector3(sc[0].Value<float>(), sc[1].Value<float>(), sc[2].Value<float>());
            }
        }

        private void BuildMeshPrimitives(
            Transform nodeTransform, JObject meshObj,
            JArray accessors, JArray bufferViews, List<byte[]> buffers, List<Material> materials,
            ref int meshCount, ref int totalTriangles, ref int totalBlendShapes)
        {
            JArray primitives = meshObj["primitives"] as JArray;
            if (primitives == null) return;
            JArray targetNames = meshObj["extras"]?["targetNames"] as JArray;

            for (int p = 0; p < primitives.Count; p++)
            {
                JObject prim = primitives[p] as JObject;
                if (prim == null) continue;

                int mode = prim["mode"] != null ? prim.Value<int>("mode") : 4; // 4 = TRIANGLES
                if (mode != 4) continue;

                JObject attrs = prim["attributes"] as JObject;
                if (attrs?["POSITION"] == null) continue;

                Vector3[] verts = ReadVec3Accessor(attrs.Value<int>("POSITION"), accessors, bufferViews, buffers, mirrorX: true);
                if (verts == null || verts.Length == 0) continue;

                Vector3[] normals = attrs["NORMAL"] != null
                    ? ReadVec3Accessor(attrs.Value<int>("NORMAL"), accessors, bufferViews, buffers, mirrorX: true)
                    : null;

                Vector2[] uvs = attrs["TEXCOORD_0"] != null
                    ? ReadVec2Accessor(attrs.Value<int>("TEXCOORD_0"), accessors, bufferViews, buffers, flipV: true)
                    : null;

                Color[] colors = attrs["COLOR_0"] != null
                    ? ReadColorAccessor(attrs.Value<int>("COLOR_0"), accessors, bufferViews, buffers)
                    : null;

                int[] indices;
                if (prim["indices"] != null)
                {
                    indices = ReadIndicesAccessor(prim.Value<int>("indices"), accessors, bufferViews, buffers);
                }
                else
                {
                    indices = new int[verts.Length];
                    for (int i = 0; i < verts.Length; i++) indices[i] = i;
                }

                if (indices == null || indices.Length < 3) continue;

                // X 轴镜像后翻转三角形绕序 (i0, i2, i1) 保证法线朝外
                int triLen = (indices.Length / 3) * 3;
                int[] unityIndices = new int[triLen];
                for (int i = 0; i < triLen; i += 3)
                {
                    unityIndices[i] = indices[i];
                    unityIndices[i + 1] = indices[i + 2];
                    unityIndices[i + 2] = indices[i + 1];
                }

                var mesh = new Mesh { name = meshObj.Value<string>("name") ?? $"GlbMesh_{meshCount}" };
                if (verts.Length > 65535) mesh.indexFormat = IndexFormat.UInt32;
                mesh.vertices = verts;
                if (normals != null && normals.Length == verts.Length) mesh.normals = normals;
                if (uvs != null && uvs.Length == verts.Length) mesh.uv = uvs;
                if (colors != null && colors.Length == verts.Length) mesh.colors = colors;
                mesh.triangles = unityIndices;
                if (normals == null || normals.Length != verts.Length) mesh.RecalculateNormals();

                // 支持 glTF 2.0 Morph Targets (BlendShapes)：用于表情切换（happy / worried / surprised / thinking / excited 等）
                int addedShapes = 0;
                if (prim["targets"] is JArray targets && targets.Count > 0)
                {
                    var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int t = 0; t < targets.Count; t++)
                    {
                        JObject targ = targets[t] as JObject;
                        if (targ?["POSITION"] == null) continue;

                        Vector3[] dPos = ReadVec3Accessor(targ.Value<int>("POSITION"), accessors, bufferViews, buffers, mirrorX: true);
                        if (dPos == null || dPos.Length != verts.Length) continue;

                        Vector3[] dNorm = targ["NORMAL"] != null
                            ? ReadVec3Accessor(targ.Value<int>("NORMAL"), accessors, bufferViews, buffers, mirrorX: true)
                            : null;
                        if (dNorm != null && dNorm.Length != verts.Length) dNorm = null;

                        string shapeName = (targetNames != null && t < targetNames.Count && !string.IsNullOrWhiteSpace(targetNames[t]?.Value<string>()))
                            ? targetNames[t].Value<string>().Trim()
                            : $"Shape_{t}";
                        if (!usedNames.Add(shapeName)) shapeName = $"{shapeName}_{t}";

                        mesh.AddBlendShapeFrame(shapeName, 100f, dPos, dNorm, null);
                        addedShapes++;
                    }
                    totalBlendShapes += addedShapes;
                }

                mesh.RecalculateBounds();

                int matIdx = prim["material"] != null ? prim.Value<int>("material") : -1;
                Material resolvedMat = (matIdx >= 0 && matIdx < materials.Count && materials[matIdx] != null)
                    ? materials[matIdx]
                    : ShaderHelper.CreateOpaqueMaterial(Color.white, null, _log);

                var primGo = new GameObject($"Prim_{p}");
                primGo.transform.SetParent(nodeTransform, false);

                if (addedShapes > 0)
                {
                    var smr = primGo.AddComponent<SkinnedMeshRenderer>();
                    smr.sharedMesh = mesh;
                    smr.sharedMaterial = resolvedMat;
                    smr.rootBone = primGo.transform;
                    smr.localBounds = mesh.bounds;
                    smr.updateWhenOffscreen = true;
                    smr.shadowCastingMode = ShadowCastingMode.On;
                    smr.receiveShadows = true;
                }
                else
                {
                    var mf = primGo.AddComponent<MeshFilter>();
                    mf.sharedMesh = mesh;
                    var mr = primGo.AddComponent<MeshRenderer>();
                    mr.sharedMaterial = resolvedMat;
                    mr.shadowCastingMode = ShadowCastingMode.On;
                    mr.receiveShadows = true;
                }

                meshCount++;
                totalTriangles += triLen / 3;
            }
        }

        private static bool TryGetBufferViewSlice(
            JArray bufferViews, List<byte[]> buffers, int bvIdx,
            out byte[] data, out int byteOffset, out int byteLength, out int byteStride)
        {
            data = null;
            byteOffset = 0;
            byteLength = 0;
            byteStride = 0;

            if (bvIdx < 0 || bvIdx >= bufferViews.Count) return false;
            JObject bv = bufferViews[bvIdx] as JObject;
            if (bv == null) return false;

            int bufIdx = bv.Value<int>("buffer");
            if (bufIdx < 0 || bufIdx >= buffers.Count || buffers[bufIdx] == null) return false;

            data = buffers[bufIdx];
            byteOffset = bv["byteOffset"] != null ? bv.Value<int>("byteOffset") : 0;
            byteLength = bv.Value<int>("byteLength");
            byteStride = bv["byteStride"] != null ? bv.Value<int>("byteStride") : 0;
            return byteOffset >= 0 && byteLength >= 0 && byteOffset + byteLength <= data.Length;
        }

        private static bool TryResolveAccessor(
            int accessorIdx, JArray accessors, JArray bufferViews, List<byte[]> buffers,
            out byte[] data, out int baseOffset, out int count, out int compType, out int stride, out string accType)
        {
            data = null;
            baseOffset = 0;
            count = 0;
            compType = 0;
            stride = 0;
            accType = null;

            if (accessorIdx < 0 || accessorIdx >= accessors.Count) return false;
            JObject acc = accessors[accessorIdx] as JObject;
            if (acc == null || acc["bufferView"] == null) return false;

            int bvIdx = acc.Value<int>("bufferView");
            if (!TryGetBufferViewSlice(bufferViews, buffers, bvIdx, out data, out int bvOff, out _, out int bvStride))
                return false;

            int accOff = acc["byteOffset"] != null ? acc.Value<int>("byteOffset") : 0;
            count = acc.Value<int>("count");
            compType = acc.Value<int>("componentType");
            accType = acc.Value<string>("type") ?? "SCALAR";
            baseOffset = bvOff + accOff;

            int elemSize = ComponentByteSize(compType) * TypeComponentCount(accType);
            stride = bvStride > 0 ? bvStride : elemSize;
            return count > 0 && elemSize > 0 && baseOffset + (count - 1) * stride + elemSize <= data.Length;
        }

        private static Vector3[] ReadVec3Accessor(int idx, JArray accessors, JArray bufferViews, List<byte[]> buffers, bool mirrorX)
        {
            if (idx < 0 || idx >= accessors.Count) return null;
            JObject acc = accessors[idx] as JObject;
            if (acc == null) return null;

            int count = acc.Value<int>("count");
            int compType = acc.Value<int>("componentType");
            if (count <= 0 || compType != 5126) return null; // FLOAT

            var arr = new Vector3[count];

            // 1. 若存在基础 bufferView，先读入基础数据；若无 bufferView（glTF 2.0 稀疏访问器常见于 Morph Target），默认全零初始化
            if (acc["bufferView"] != null)
            {
                if (!TryResolveAccessor(idx, accessors, bufferViews, buffers, out byte[] data, out int off, out _, out _, out int stride, out _))
                    return null;

                for (int i = 0; i < count; i++)
                {
                    int o = off + i * stride;
                    float x = BitConverter.ToSingle(data, o);
                    float y = BitConverter.ToSingle(data, o + 4);
                    float z = BitConverter.ToSingle(data, o + 8);
                    arr[i] = new Vector3(mirrorX ? -x : x, y, z);
                }
            }
            else if (acc["sparse"] == null)
            {
                return null;
            }

            // 2. 支持 glTF 2.0 Sparse Accessor（Blender 导出 Morph Target 形态键时默认采用稀疏增量）
            if (acc["sparse"] is JObject sparse)
            {
                int sparseCount = sparse.Value<int>("count");
                JObject indicesObj = sparse["indices"] as JObject;
                JObject valuesObj = sparse["values"] as JObject;
                if (sparseCount > 0 && indicesObj?["bufferView"] != null && valuesObj?["bufferView"] != null)
                {
                    int idxBv = indicesObj.Value<int>("bufferView");
                    int idxOffExtra = indicesObj["byteOffset"] != null ? indicesObj.Value<int>("byteOffset") : 0;
                    int idxCompType = indicesObj.Value<int>("componentType");
                    int valBv = valuesObj.Value<int>("bufferView");
                    int valOffExtra = valuesObj["byteOffset"] != null ? valuesObj.Value<int>("byteOffset") : 0;

                    if (TryGetBufferViewSlice(bufferViews, buffers, idxBv, out byte[] iData, out int iBvOff, out _, out int iStride) &&
                        TryGetBufferViewSlice(bufferViews, buffers, valBv, out byte[] vData, out int vBvOff, out _, out int vStride))
                    {
                        int iElemSize = ComponentByteSize(idxCompType);
                        int iStep = iStride > 0 ? iStride : iElemSize;
                        int vStep = vStride > 0 ? vStride : 12;
                        int iBase = iBvOff + idxOffExtra;
                        int vBase = vBvOff + valOffExtra;

                        for (int k = 0; k < sparseCount; k++)
                        {
                            int io = iBase + k * iStep;
                            int vo = vBase + k * vStep;
                            if (io + iElemSize > iData.Length || vo + 12 > vData.Length) break;

                            int targetIndex;
                            if (idxCompType == 5123) targetIndex = BitConverter.ToUInt16(iData, io);
                            else if (idxCompType == 5125) targetIndex = (int)BitConverter.ToUInt32(iData, io);
                            else if (idxCompType == 5121) targetIndex = iData[io];
                            else continue;

                            if (targetIndex < 0 || targetIndex >= count) continue;

                            float x = BitConverter.ToSingle(vData, vo);
                            float y = BitConverter.ToSingle(vData, vo + 4);
                            float z = BitConverter.ToSingle(vData, vo + 8);
                            arr[targetIndex] = new Vector3(mirrorX ? -x : x, y, z);
                        }
                    }
                }
            }

            return arr;
        }

        private static Vector2[] ReadVec2Accessor(int idx, JArray accessors, JArray bufferViews, List<byte[]> buffers, bool flipV)
        {
            if (!TryResolveAccessor(idx, accessors, bufferViews, buffers, out byte[] data, out int off, out int count, out int compType, out int stride, out _))
                return null;

            var arr = new Vector2[count];
            for (int i = 0; i < count; i++)
            {
                int o = off + i * stride;
                float u, v;
                if (compType == 5126)
                {
                    u = BitConverter.ToSingle(data, o);
                    v = BitConverter.ToSingle(data, o + 4);
                }
                else if (compType == 5123)
                {
                    u = BitConverter.ToUInt16(data, o) / 65535f;
                    v = BitConverter.ToUInt16(data, o + 2) / 65535f;
                }
                else if (compType == 5121)
                {
                    u = data[o] / 255f;
                    v = data[o + 1] / 255f;
                }
                else return null;

                arr[i] = new Vector2(u, flipV ? (1f - v) : v);
            }
            return arr;
        }

        private static Color[] ReadColorAccessor(int idx, JArray accessors, JArray bufferViews, List<byte[]> buffers)
        {
            if (!TryResolveAccessor(idx, accessors, bufferViews, buffers, out byte[] data, out int off, out int count, out int compType, out int stride, out string accType))
                return null;

            int comps = TypeComponentCount(accType);
            if (comps < 3) return null;

            var arr = new Color[count];
            int cSize = ComponentByteSize(compType);
            for (int i = 0; i < count; i++)
            {
                int o = off + i * stride;
                float r = ReadNormalizedComponent(data, o, compType);
                float g = ReadNormalizedComponent(data, o + cSize, compType);
                float b = ReadNormalizedComponent(data, o + cSize * 2, compType);
                float a = comps >= 4 ? ReadNormalizedComponent(data, o + cSize * 3, compType) : 1f;
                arr[i] = new Color(r, g, b, a);
            }
            return arr;
        }

        private static int[] ReadIndicesAccessor(int idx, JArray accessors, JArray bufferViews, List<byte[]> buffers)
        {
            if (!TryResolveAccessor(idx, accessors, bufferViews, buffers, out byte[] data, out int off, out int count, out int compType, out int stride, out _))
                return null;

            var arr = new int[count];
            for (int i = 0; i < count; i++)
            {
                int o = off + i * stride;
                if (compType == 5123) arr[i] = BitConverter.ToUInt16(data, o);
                else if (compType == 5125) arr[i] = (int)BitConverter.ToUInt32(data, o);
                else if (compType == 5121) arr[i] = data[o];
                else return null;
            }
            return arr;
        }

        private static float ReadNormalizedComponent(byte[] data, int offset, int compType)
        {
            if (compType == 5126) return BitConverter.ToSingle(data, offset);
            if (compType == 5123) return BitConverter.ToUInt16(data, offset) / 65535f;
            if (compType == 5121) return data[offset] / 255f;
            return 1f;
        }

        private static int ComponentByteSize(int compType)
        {
            switch (compType)
            {
                case 5120:
                case 5121: return 1;
                case 5122:
                case 5123: return 2;
                case 5125:
                case 5126: return 4;
                default: return 0;
            }
        }

        private static int TypeComponentCount(string type)
        {
            switch (type)
            {
                case "SCALAR": return 1;
                case "VEC2": return 2;
                case "VEC3": return 3;
                case "VEC4": return 4;
                case "MAT2": return 4;
                case "MAT3": return 9;
                case "MAT4": return 16;
                default: return 0;
            }
        }
    }
}
