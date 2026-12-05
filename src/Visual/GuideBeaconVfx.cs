using System;
using UnityEngine;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 伴侣实地飞行带路时的原生视觉信标：
    /// 100% 复用《PEAK》原版 PointPinger.pointPrefab（原版标点网格、外环 SpriteRenderer、着色器与 pingSound 音效），
    /// 彻底摒弃手写 128x128 像素圆环贴图与双粒子系统；本地克隆并停用原版 PointPing 脚本以避免误触发玩家自身指路抬手动作。
    /// </summary>
    public sealed class GuideBeaconVfx : MonoBehaviour
    {
        private GameObject _beaconGo;
        private MeshRenderer _pingMeshRenderer;
        private SpriteRenderer _pingRingRenderer;
        private Material _pingMaterial;
        private SFX_Instance _pingSound;
        private Vector2 _minMaxScale = new Vector2(0.35f, 1.35f);
        private float _sizeOfFrustum = 0.045f;

        private bool _active;
        private float _animTime;
        private Vector3 _surfacePos;
        private Vector3 _surfaceNormal = Vector3.up;

        public bool IsActive => _active;

        public void Initialize()
        {
            TryEnsureNativeBeacon();
        }

        private bool TryEnsureNativeBeacon()
        {
            if (_beaconGo != null) return true;

            try
            {
                Character local = Character.localCharacter;
                PointPinger pinger = local != null
                    ? (local.GetComponent<PointPinger>() ?? local.GetComponentInChildren<PointPinger>(true))
                    : null;
                GameObject prefab = pinger != null ? pinger.pointPrefab : null;
                if (prefab == null) return false;

                GameObject clone = Instantiate(prefab);
                clone.name = "PeakCompanion_NativePointBeacon";
                DontDestroyOnLoad(clone);

                PointPing nativePing = clone.GetComponent<PointPing>();
                if (nativePing != null)
                {
                    _pingMeshRenderer = nativePing.renderer;
                    _pingRingRenderer = nativePing.ringRenderer;
                    _pingSound = nativePing.pingSound;
                    if (nativePing.minMaxScale.y > 0.01f) _minMaxScale = nativePing.minMaxScale;
                    if (nativePing.sizeOfFrustum > 0.001f) _sizeOfFrustum = nativePing.sizeOfFrustum;
                    // 停用并移除原版脚本，避免 PointPing.Go() 篡改本地玩家 CharacterAnimations.point 导致玩家不自觉抬手指路
                    DestroyImmediate(nativePing);
                }

                if (_pingMeshRenderer == null)
                    _pingMeshRenderer = clone.GetComponentInChildren<MeshRenderer>(true);
                if (_pingRingRenderer == null)
                    _pingRingRenderer = clone.GetComponentInChildren<SpriteRenderer>(true);

                // 对齐原版 PointPinger.ReceivePoint_Rpc：复用玩家主材质并开启原版 _Ping 标识
                if (_pingMeshRenderer != null && local.refs != null && local.refs.mainRenderer != null && local.refs.mainRenderer.sharedMaterial != null)
                {
                    _pingMaterial = Instantiate(local.refs.mainRenderer.sharedMaterial);
                    int pingId = Shader.PropertyToID("_Ping");
                    if (_pingMaterial.HasProperty(pingId)) _pingMaterial.SetFloat(pingId, 1f);
                    _pingMeshRenderer.material = _pingMaterial;
                }

                ShaderHelper.StripAllColliders(clone);
                clone.SetActive(false);
                _beaconGo = clone;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void ShowAt(Vector3 surfacePos, Vector3 surfaceNormal)
        {
            _surfacePos = surfacePos;
            _surfaceNormal = surfaceNormal.sqrMagnitude > 0.001f ? surfaceNormal.normalized : Vector3.up;
            _active = true;
            _animTime = 0f;

            if (!TryEnsureNativeBeacon() || _beaconGo == null) return;

            PositionBeaconTransform(arrived: false);
            if (!_beaconGo.activeSelf) _beaconGo.SetActive(true);
        }

        public void Hide()
        {
            _active = false;
            if (_beaconGo != null && _beaconGo.activeSelf)
            {
                _beaconGo.SetActive(false);
            }
        }

        public void EmitFlightTrail(Vector3 worldPos, int count = 2)
        {
            // 保留调用签名兼容；伴侣本体移动即具备清晰视觉轨迹，不再在屏幕中额外堆叠自定义粒子
        }

        public void EmitArrivalBurst(Vector3 surfacePos)
        {
            _surfacePos = surfacePos;
            if (!TryEnsureNativeBeacon()) return;
            try
            {
                _pingSound?.Play(surfacePos);
            }
            catch { }
        }

        public void Tick(float dt, bool arrived)
        {
            if (!_active) return;
            if (_beaconGo == null && !TryEnsureNativeBeacon()) return;
            if (!_beaconGo.activeSelf) _beaconGo.SetActive(true);

            _animTime += Mathf.Clamp(dt, 0.0001f, 0.1f);
            PositionBeaconTransform(arrived);
        }

        private void PositionBeaconTransform(bool arrived)
        {
            if (_beaconGo == null) return;

            _beaconGo.transform.position = _surfacePos + _surfaceNormal * 0.04f;

            // 沿用原版 PointPing 视锥距离缩放与呼吸脉动，保证远近均清晰可见且贴合岩石法线
            Camera cam = Camera.main;
            float baseScale = 0.72f;
            if (cam != null)
            {
                float dist = Vector3.Distance(cam.transform.position, _surfacePos);
                float frustumHeight = 2f * dist * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
                baseScale = Mathf.Clamp(frustumHeight * _sizeOfFrustum, _minMaxScale.x, _minMaxScale.y);
            }

            float pulse = 1f + Mathf.Sin(_animTime * (arrived ? 3.6f : 2.2f)) * (arrived ? 0.10f : 0.05f);
            _beaconGo.transform.localScale = Vector3.one * (baseScale * pulse);

            Vector3 lookForward = -_surfaceNormal;
            if (lookForward.sqrMagnitude < 0.001f) lookForward = Vector3.down;
            Vector3 refUp = Mathf.Abs(Vector3.Dot(lookForward.normalized, Vector3.up)) > 0.92f ? Vector3.forward : Vector3.up;
            _beaconGo.transform.rotation = Quaternion.LookRotation(lookForward.normalized, refUp);

            if (_pingRingRenderer != null)
            {
                Color c = Color.Lerp(
                    new Color(1.00f, 0.88f, 0.46f, 0.92f),
                    new Color(0.55f, 0.94f, 1.00f, 0.92f),
                    0.5f + 0.5f * Mathf.Sin(_animTime * 2.0f));
                _pingRingRenderer.color = c;
            }
        }

        private void OnDestroy()
        {
            if (_pingMaterial != null) { Destroy(_pingMaterial); _pingMaterial = null; }
            if (_beaconGo != null) { Destroy(_beaconGo); _beaconGo = null; }
            _pingMeshRenderer = null;
            _pingRingRenderer = null;
            _pingSound = null;
        }
    }
}
