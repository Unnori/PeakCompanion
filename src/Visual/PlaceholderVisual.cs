using System;
using BepInEx.Logging;
using UnityEngine;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 应急纯几何兜底小鱼（仅在内置 default_fish.glb 无法读取时启用，无碰撞体，URP 兼容材质）。
    /// </summary>
    public sealed class PlaceholderVisual : ICompanionVisual
    {
        private readonly ManualLogSource _log;
        private GameObject _root;
        private Transform _bodyTransform;
        private Transform _leftFin;
        private Transform _rightFin;
        private Material _bodyMat;
        private Material _accentMat;
        private Material _eyeMat;
        private float _baseScale = 0.38f;
        private float _animTime;
        private Color _baseBodyColor = new Color(0.55f, 0.84f, 0.98f, 1f);
        private Color _targetBodyColor = new Color(0.55f, 0.84f, 0.98f, 1f);
        private Color _targetAccentColor = new Color(0.98f, 0.88f, 0.52f, 1f);
        private string _lastExpression = "neutral";

        public string ModeId => "placeholder";
        public bool IsBuilt => _root != null;
        public Transform Root => _root != null ? _root.transform : null;
        public Color BaseBodyColor => _baseBodyColor;

        public PlaceholderVisual(ManualLogSource log)
        {
            _log = log;
        }

        public bool Build(Transform parent, float scale)
        {
            Dispose();
            _baseScale = Mathf.Clamp(scale, 0.15f, 1.5f);

            _root = new GameObject("PlaceholderVisual");
            _root.transform.SetParent(parent, false);
            _root.transform.localPosition = Vector3.zero;
            _root.transform.localRotation = Quaternion.identity;
            _root.transform.localScale = Vector3.one * _baseScale;

            _bodyMat = ShaderHelper.CreateOpaqueMaterial(
                _targetBodyColor,
                new Color(0.14f, 0.28f, 0.38f, 1f),
                _log);
            _accentMat = ShaderHelper.CreateOpaqueMaterial(
                _targetAccentColor,
                new Color(0.25f, 0.20f, 0.08f, 1f),
                _log);
            _eyeMat = ShaderHelper.CreateOpaqueMaterial(
                new Color(0.10f, 0.12f, 0.18f, 1f),
                null,
                _log);

            // 主体球团
            GameObject body = CreatePart(PrimitiveType.Sphere, "Body", _root.transform,
                Vector3.zero, new Vector3(1.0f, 0.86f, 0.95f), _bodyMat);
            _bodyTransform = body.transform;

            // 两侧装饰小翼/小色块
            GameObject leftFin = CreatePart(PrimitiveType.Capsule, "LeftAccent", body.transform,
                new Vector3(-0.52f, 0.02f, -0.02f), new Vector3(0.24f, 0.22f, 0.24f), _accentMat);
            leftFin.transform.localRotation = Quaternion.Euler(0f, 0f, 55f);
            _leftFin = leftFin.transform;

            GameObject rightFin = CreatePart(PrimitiveType.Capsule, "RightAccent", body.transform,
                new Vector3(0.52f, 0.02f, -0.02f), new Vector3(0.24f, 0.22f, 0.24f), _accentMat);
            rightFin.transform.localRotation = Quaternion.Euler(0f, 0f, -55f);
            _rightFin = rightFin.transform;

            // 头顶呆毛/小光点
            CreatePart(PrimitiveType.Sphere, "CrownDot", body.transform,
                new Vector3(0f, 0.56f, 0.05f), new Vector3(0.22f, 0.22f, 0.22f), _accentMat);

            // 双眼（朝向 +Z）
            CreatePart(PrimitiveType.Sphere, "EyeLeft", body.transform,
                new Vector3(-0.19f, 0.10f, 0.44f), new Vector3(0.14f, 0.18f, 0.10f), _eyeMat);
            CreatePart(PrimitiveType.Sphere, "EyeRight", body.transform,
                new Vector3(0.19f, 0.10f, 0.44f), new Vector3(0.14f, 0.18f, 0.10f), _eyeMat);

            ShaderHelper.StripAllColliders(_root);
            return true;
        }

        public void Tick(float deltaTime, Vector3 velocity, Camera mainCamera)
        {
            if (_root == null || _bodyTransform == null) return;
            _animTime += deltaTime;

            // 轻柔呼吸伸缩
            float breath = Mathf.Sin(_animTime * 2.6f) * 0.04f;
            _bodyTransform.localScale = new Vector3(1.0f - breath * 0.5f, 0.86f + breath, 0.95f - breath * 0.5f);

            // 装饰小翼轻扇
            float flap = Mathf.Sin(_animTime * 4.2f) * 10f;
            if (_leftFin != null) _leftFin.localRotation = Quaternion.Euler(0f, 0f, 55f + flap);
            if (_rightFin != null) _rightFin.localRotation = Quaternion.Euler(0f, 0f, -55f - flap);

            // 按水平速度轻微倾斜
            Vector3 localVel = _root.transform.parent != null
                ? _root.transform.parent.InverseTransformDirection(velocity)
                : velocity;
            float pitch = Mathf.Clamp(localVel.z * 5.0f, -18f, 18f);
            float roll = Mathf.Clamp(-localVel.x * 6.0f, -22f, 22f);
            Quaternion targetTilt = Quaternion.Euler(pitch, 0f, roll);
            _bodyTransform.localRotation = Quaternion.Slerp(_bodyTransform.localRotation, targetTilt, Mathf.Clamp01(deltaTime * 8f));
        }

        public void SetBaseColor(Color color)
        {
            color.a = 1f;
            _baseBodyColor = color;
            ApplyPalette(_lastExpression);
        }

        public void SetExpression(string expression)
        {
            _lastExpression = string.IsNullOrWhiteSpace(expression) ? "neutral" : expression.Trim().ToLowerInvariant();
            ApplyPalette(_lastExpression);
        }

        private void ApplyPalette(string key)
        {
            // 保留玩家专属主色，仅在表情变化时微调明度与装饰色（小翼/头顶点）
            _targetBodyColor = _baseBodyColor;
            switch (key)
            {
                case "happy":
                case "cheer":
                case "excited":
                    _targetBodyColor = Color.Lerp(_baseBodyColor, Color.white, 0.12f);
                    _targetAccentColor = new Color(1.0f, 0.86f, 0.36f, 1f);
                    break;
                case "worried":
                case "nervous":
                case "warn":
                    _targetBodyColor = Color.Lerp(_baseBodyColor, new Color(0.45f, 0.52f, 0.72f, 1f), 0.18f);
                    _targetAccentColor = new Color(1.0f, 0.50f, 0.40f, 1f);
                    break;
                case "thinking":
                case "scout":
                    _targetAccentColor = new Color(0.76f, 0.68f, 1.0f, 1f);
                    break;
                case "surprised":
                    _targetBodyColor = Color.Lerp(_baseBodyColor, Color.white, 0.16f);
                    _targetAccentColor = new Color(1.0f, 0.64f, 0.82f, 1f);
                    break;
                case "angry":
                case "mad":
                case "annoyed":
                    _targetBodyColor = Color.Lerp(_baseBodyColor, new Color(1.0f, 0.36f, 0.28f, 1f), 0.24f);
                    _targetAccentColor = new Color(1.0f, 0.28f, 0.22f, 1f);
                    break;
                default:
                    _targetAccentColor = ComputeHarmoniousAccent(_baseBodyColor);
                    break;
            }

            ShaderHelper.ApplyColor(_bodyMat, _targetBodyColor);
            if (_bodyMat != null && _bodyMat.HasProperty("_EmissionColor"))
                _bodyMat.SetColor("_EmissionColor", _targetBodyColor * 0.24f);

            ShaderHelper.ApplyColor(_accentMat, _targetAccentColor);
            if (_accentMat != null && _accentMat.HasProperty("_EmissionColor"))
                _accentMat.SetColor("_EmissionColor", _targetAccentColor * 0.24f);
        }

        private static Color ComputeHarmoniousAccent(Color body)
        {
            Color.RGBToHSV(body, out float h, out float s, out float v);
            float accentH = (h + 0.12f) % 1f;
            float accentS = Mathf.Clamp(s * 0.65f + 0.2f, 0.25f, 0.78f);
            float accentV = Mathf.Clamp(Mathf.Max(v, 0.88f), 0.82f, 1f);
            Color c = Color.HSVToRGB(accentH, accentS, accentV);
            c.a = 1f;
            return c;
        }

        public void Dispose()
        {
            if (_root != null)
            {
                UnityEngine.Object.Destroy(_root);
                _root = null;
            }
            if (_bodyMat != null) { UnityEngine.Object.Destroy(_bodyMat); _bodyMat = null; }
            if (_accentMat != null) { UnityEngine.Object.Destroy(_accentMat); _accentMat = null; }
            if (_eyeMat != null) { UnityEngine.Object.Destroy(_eyeMat); _eyeMat = null; }
        }

        private static GameObject CreatePart(PrimitiveType primitive, string name, Transform parent,
            Vector3 localPos, Vector3 localScale, Material mat)
        {
            GameObject go = GameObject.CreatePrimitive(primitive);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = localScale;
            var col = go.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.Destroy(col);
            var renderer = go.GetComponent<Renderer>();
            if (renderer != null && mat != null)
            {
                renderer.sharedMaterial = mat;
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
            }
            return go;
        }
    }
}
