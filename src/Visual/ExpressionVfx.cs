using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 小鱼表情切换时的轻量化 3D 风格化粒子特效（零外部贴图依赖，程序化生成柔和光斑与星芒）：
    /// - happy：暖金 + 樱粉漂浮光点
    /// - excited / cheer：缤纷暖金星爆礼花
    /// - worried / nervous / warn：天蓝焦虑汗滴水花
    /// - surprised：亮白暖金惊叹放射光星
    /// - thinking / scout：淡紫 + 冰蓝轻盈思考气泡
    /// </summary>
    public sealed class ExpressionVfx : MonoBehaviour
    {
        private ParticleSystem _ps;
        private ParticleSystemRenderer _renderer;
        private Material _mat;
        private Texture2D _sparkTex;
        private float _lastBurstTime = -99f;
        private string _lastBurstExpr = "neutral";

        public void Initialize()
        {
            if (_ps != null) return;

            var go = new GameObject("ExpressionVfxParticles");
            go.transform.SetParent(transform, false);
            go.transform.localPosition = new Vector3(0f, 0.14f, 0.05f);

            _ps = go.AddComponent<ParticleSystem>();
            _ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

            var main = _ps.main;
            main.loop = false;
            main.playOnAwake = false;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.65f, 1.15f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.35f, 0.9f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.055f, 0.115f);
            main.maxParticles = 64;

            var emission = _ps.emission;
            emission.enabled = false;

            var shape = _ps.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.18f;

            var colOverLife = _ps.colorOverLifetime;
            colOverLife.enabled = true;
            var grad = new Gradient();
            grad.SetKeys(
                new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.14f), new GradientAlphaKey(0.85f, 0.72f), new GradientAlphaKey(0f, 1f) });
            colOverLife.color = new ParticleSystem.MinMaxGradient(grad);

            var sizeOverLife = _ps.sizeOverLifetime;
            sizeOverLife.enabled = true;
            var sizeCurve = new AnimationCurve(
                new Keyframe(0f, 0.25f),
                new Keyframe(0.22f, 1.15f),
                new Keyframe(1f, 0.15f));
            sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, sizeCurve);

            _sparkTex = BuildSoftStarTexture(64);
            _mat = CreateParticleMaterial(_sparkTex);

            _renderer = go.GetComponent<ParticleSystemRenderer>();
            if (_renderer != null)
            {
                _renderer.renderMode = ParticleSystemRenderMode.Billboard;
                _renderer.sharedMaterial = _mat;
                _renderer.shadowCastingMode = ShadowCastingMode.Off;
                _renderer.receiveShadows = false;
            }
        }

        public void PlayForExpression(string expression, bool force = false)
        {
            if (_ps == null) Initialize();
            if (_ps == null) return;

            string norm = string.IsNullOrWhiteSpace(expression) ? "neutral" : expression.Trim().ToLowerInvariant();
            if (norm == "neutral") return;

            float now = Time.unscaledTime;
            if (!force && norm == _lastBurstExpr && now - _lastBurstTime < 0.75f)
                return;
            if (!force && now - _lastBurstTime < 0.22f)
                return;

            _lastBurstTime = now;
            _lastBurstExpr = norm;

            var main = _ps.main;
            var shape = _ps.shape;

            switch (norm)
            {
                case "happy":
                    main.gravityModifier = -0.18f;
                    main.startLifetime = new ParticleSystem.MinMaxCurve(0.75f, 1.25f);
                    main.startSpeed = new ParticleSystem.MinMaxCurve(0.28f, 0.65f);
                    main.startSize = new ParticleSystem.MinMaxCurve(0.065f, 0.12f);
                    main.startColor = new ParticleSystem.MinMaxGradient(
                        new Color(1.00f, 0.85f, 0.34f, 1f),
                        new Color(1.00f, 0.64f, 0.78f, 1f));
                    shape.shapeType = ParticleSystemShapeType.Sphere;
                    shape.radius = 0.20f;
                    _ps.Emit(12);
                    break;

                case "excited":
                case "cheer":
                    main.gravityModifier = -0.10f;
                    main.startLifetime = new ParticleSystem.MinMaxCurve(0.80f, 1.35f);
                    main.startSpeed = new ParticleSystem.MinMaxCurve(0.55f, 1.25f);
                    main.startSize = new ParticleSystem.MinMaxCurve(0.075f, 0.145f);
                    main.startColor = new ParticleSystem.MinMaxGradient(
                        new Color(1.00f, 0.90f, 0.30f, 1f),
                        new Color(0.45f, 0.92f, 1.00f, 1f));
                    shape.shapeType = ParticleSystemShapeType.Sphere;
                    shape.radius = 0.16f;
                    _ps.Emit(18);
                    break;

                case "worried":
                case "nervous":
                case "warn":
                    main.gravityModifier = 0.42f;
                    main.startLifetime = new ParticleSystem.MinMaxCurve(0.55f, 0.95f);
                    main.startSpeed = new ParticleSystem.MinMaxCurve(0.42f, 0.88f);
                    main.startSize = new ParticleSystem.MinMaxCurve(0.055f, 0.10f);
                    main.startColor = new ParticleSystem.MinMaxGradient(
                        new Color(0.52f, 0.84f, 1.00f, 1f),
                        new Color(0.78f, 0.94f, 1.00f, 1f));
                    shape.shapeType = ParticleSystemShapeType.Hemisphere;
                    shape.radius = 0.18f;
                    _ps.Emit(10);
                    break;

                case "surprised":
                    main.gravityModifier = 0.0f;
                    main.startLifetime = new ParticleSystem.MinMaxCurve(0.42f, 0.72f);
                    main.startSpeed = new ParticleSystem.MinMaxCurve(0.85f, 1.55f);
                    main.startSize = new ParticleSystem.MinMaxCurve(0.07f, 0.135f);
                    main.startColor = new ParticleSystem.MinMaxGradient(
                        new Color(1.00f, 0.96f, 0.65f, 1f),
                        new Color(1.00f, 1.00f, 1.00f, 1f));
                    shape.shapeType = ParticleSystemShapeType.Sphere;
                    shape.radius = 0.12f;
                    _ps.Emit(14);
                    break;

                case "thinking":
                case "scout":
                    main.gravityModifier = -0.22f;
                    main.startLifetime = new ParticleSystem.MinMaxCurve(0.90f, 1.45f);
                    main.startSpeed = new ParticleSystem.MinMaxCurve(0.18f, 0.42f);
                    main.startSize = new ParticleSystem.MinMaxCurve(0.05f, 0.095f);
                    main.startColor = new ParticleSystem.MinMaxGradient(
                        new Color(0.76f, 0.70f, 1.00f, 1f),
                        new Color(0.58f, 0.92f, 1.00f, 1f));
                    shape.shapeType = ParticleSystemShapeType.Sphere;
                    shape.radius = 0.20f;
                    _ps.Emit(9);
                    break;

                case "angry":
                case "mad":
                case "annoyed":
                    main.gravityModifier = -0.26f;
                    main.startLifetime = new ParticleSystem.MinMaxCurve(0.45f, 0.80f);
                    main.startSpeed = new ParticleSystem.MinMaxCurve(0.72f, 1.40f);
                    main.startSize = new ParticleSystem.MinMaxCurve(0.065f, 0.125f);
                    main.startColor = new ParticleSystem.MinMaxGradient(
                        new Color(1.00f, 0.30f, 0.22f, 1f),
                        new Color(1.00f, 0.62f, 0.18f, 1f));
                    shape.shapeType = ParticleSystemShapeType.Sphere;
                    shape.radius = 0.15f;
                    _ps.Emit(14);
                    break;
            }
        }

        /// <summary>
        /// 玩家按 C 抱住小鱼且正在驱寒/降温或提灯/阳伞贴贴生效时，释放清晰可见但不遮挡主视野的暖金或清凉星光微粒。
        /// </summary>
        public void PlayThermalPulse(bool warming, bool enhanced)
        {
            if (_ps == null) Initialize();
            if (_ps == null) return;

            var main = _ps.main;
            var shape = _ps.shape;

            main.gravityModifier = warming ? -0.28f : 0.06f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.85f, 1.35f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.22f, 0.52f);
            main.startSize = enhanced
                ? new ParticleSystem.MinMaxCurve(0.078f, 0.138f)
                : new ParticleSystem.MinMaxCurve(0.062f, 0.112f);
            main.startColor = warming
                ? new ParticleSystem.MinMaxGradient(
                    new Color(1.00f, 0.76f, 0.28f, 0.96f),
                    new Color(1.00f, 0.92f, 0.56f, 0.96f))
                : new ParticleSystem.MinMaxGradient(
                    new Color(0.52f, 0.94f, 1.00f, 0.96f),
                    new Color(0.86f, 0.99f, 1.00f, 0.96f));
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.18f;
            _ps.Emit(enhanced ? 14 : 9);
        }

        /// <summary>
        /// 玩家按 C 贴贴且站稳触发回气加速（+10% / +20%）时，在伴侣周围飘起轻盈的翠金回气息微粒。
        /// </summary>
        public void PlayHugRegenPulse()
        {
            if (_ps == null) Initialize();
            if (_ps == null) return;

            var main = _ps.main;
            var shape = _ps.shape;

            main.gravityModifier = -0.24f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.75f, 1.20f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.20f, 0.44f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.056f, 0.102f);
            main.startColor = new ParticleSystem.MinMaxGradient(
                new Color(0.48f, 0.96f, 0.66f, 0.94f),
                new Color(1.00f, 0.90f, 0.48f, 0.94f));
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.17f;
            _ps.Emit(8);
        }

        private static Texture2D BuildSoftStarTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            float half = size * 0.5f;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float nx = ((x + 0.5f) - half) / half;
                    float ny = ((y + 0.5f) - half) / half;
                    float r = Mathf.Sqrt(nx * nx + ny * ny);
                    float glow = Mathf.Clamp01(1f - r);
                    glow = glow * glow;

                    // 柔和四角星芒叠加圆形光晕
                    float ax = Mathf.Abs(nx);
                    float ay = Mathf.Abs(ny);
                    float star = Mathf.Clamp01(1f - (Mathf.Pow(ax, 0.55f) + Mathf.Pow(ay, 0.55f)) * 0.85f);
                    float a = Mathf.Clamp01(glow * 0.78f + star * 0.65f);
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                }
            }
            tex.Apply();
            return tex;
        }

        private static Material CreateParticleMaterial(Texture2D tex)
        {
            // Sprites/Default 在 Unity 6 URP 中原生支持粒子顶点色 + 平滑 Alpha 混合且永不缺 Shader 变体
            Shader shader =
                Shader.Find("Sprites/Default") ??
                Shader.Find("Universal Render Pipeline/Particles/Unlit") ??
                Shader.Find("Particles/Standard Unlit") ??
                Shader.Find("Unlit/Transparent");

            var mat = new Material(shader);
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", tex);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", tex);
            if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f);
            if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", 0f);
            if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.SetOverrideTag("RenderType", "Transparent");
            mat.renderQueue = (int)RenderQueue.Transparent;
            return mat;
        }

        private void OnDestroy()
        {
            if (_mat != null) { UnityEngine.Object.Destroy(_mat); _mat = null; }
            if (_sparkTex != null) { UnityEngine.Object.Destroy(_sparkTex); _sparkTex = null; }
        }
    }
}
