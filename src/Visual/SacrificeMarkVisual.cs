using System;
using System.Reflection;
using UnityEngine;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 伴侣牺牲常驻印记（真实前臂骨骼父子绑定 · 宽距悬浮防穿模 · 零碰撞体 · 纯星尘无光翼 · URP 兼容）：
    /// 1) 骨骼绑定：优先挂载在真实渲染前臂骨骼（Hand 骨骼父级 / Elbow_L / Elbow_R）前臂中段偏下（56% 处），
    ///    与前臂中心轴严格同轴，彻底规避手腕伸出/垂落弯折导致的倾斜穿模，第一/第三人称均 0 抖动、0 延迟；
    /// 2) 适中悬浮环绕：半径取 11.6cm ~ 13.6cm 的精致悬浮空隙，不贴肉吃模也不大范围遮挡视野与准心；
    /// 3) 两段式叙事视觉：
    ///    - 阶段一 · 同行融合期（牺牲复活 -> 点燃下一处篝火前）「灵流双环 · 星点环绕」：
    ///      双层交错悬浮光环（内层伴侣流光环 11.6cm 微幅呼吸 + 外层暖金倾斜轨环 13.6cm 逆向旋绕）
    ///      + 3 颗绕外轨公转的精致星点，配合肩背后侧零星流光微尘，传递「伴侣化光护体、同息共脉」的活态感；
    ///    - 阶段二 · 篝火重聚后铭刻期（点燃篝火重聚 -> 本局结束）「余烬静环 · 孤星守望」：
    ///      伴侣归来后外层旋轨与多余星点收敛隐去，化作一道水平平稳悬浮在手臂周围的温润暖金单环（12.0cm）
    ///      + 1 颗慢速绕环漫游的「余烬星锚」微光星点 + 极稀疏篝火余尘，作为本局曾以命相护的静默誓约纪念。
    /// </summary>
    public sealed class SacrificeMarkVisual : IDisposable
    {
        private const float InnerHaloRadius = 0.124f;
        private const float OuterHaloRadius = 0.144f;
        private const float ReunitedSingleScale = 1.15f; // 0.124 * 1.15 = 14.26cm，与双环外轨同级悬浮余量，爬舱不穿模
        private const float ReunitedMoteRadius = 0.150f;

        private static readonly MethodInfo GetBodypartMethod =
            typeof(Character).GetMethod("GetBodypart", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private static Mesh _sharedInnerRingMesh;
        private static Mesh _sharedOuterRingMesh;
        private static Mesh _sharedMoteMesh;
        private static Texture2D _sharedGlowTex;

        private sealed class ArmHaloRig
        {
            public Transform ParentBone;
            public GameObject RootGo;
            public Vector3 BaseLocalPos;
            public Vector3 LocalAxis;
            public float LocalPerWorldMeter;
            public Transform InnerRingTf;
            public GameObject OuterRingGo;
            public Transform OuterRingTf;
            public GameObject[] MoteGos;
            public Transform[] MoteTfs;
            public float SpinSign;
        }

        private readonly bool _isLocalPlayer;
        private Character _boundCharacter;
        private CustomizationRefs _boundCutsceneScout;
        private bool _active;
        private bool _isMergedPhase;
        private Color _companionColor = new Color(0.42f, 0.80f, 0.96f, 1f);
        private float _animTime;

        private ArmHaloRig _leftArm;
        private ArmHaloRig _rightArm;
        private Transform _torsoBone;
        private GameObject _stardustGo;
        private ParticleSystem _stardustPs;
        private ParticleSystem.Particle[] _particleBuf;

        private Material _innerMat;
        private Material _outerMat;
        private Material _moteMat;
        private Material _stardustMat;

        public bool IsActive => _active;
        public bool IsMergedPhase => _isMergedPhase;

        public SacrificeMarkVisual(bool isLocalPlayer)
        {
            _isLocalPlayer = isLocalPlayer;
        }

        public static void PrewarmSharedAssets()
        {
            EnsureSharedAssets();
        }

        public void SetState(Character character, bool active, bool isMergedPhase, Color companionColor)
        {
            _active = active && character != null;
            _isMergedPhase = isMergedPhase;
            companionColor.a = 1f;
            _companionColor = companionColor;

            if (!_active)
            {
                DestroyAttachments();
                _boundCharacter = null;
                return;
            }

            if (_boundCharacter != character || !AreAttachmentsIntact())
            {
                BindToCharacterSkeleton(character);
            }

            SetVisualObjectsActive(true);
            ApplyStageLook(_animTime);
            AnimateArmRig(_leftArm, _animTime);
            AnimateArmRig(_rightArm, _animTime);
        }

        /// <summary>
        /// 将牺牲印记直接挂载到登机过场替身（CustomizationRefs）的前臂与胸椎渲染骨骼上，
        /// 确保登机离开过场隐藏真实局内角色后，印记依然完整保留在过场动画中。
        /// </summary>
        public void SetCutsceneTarget(CustomizationRefs scoutRef, bool active, bool isMergedPhase, Color companionColor)
        {
            _active = active && scoutRef != null;
            _isMergedPhase = isMergedPhase;
            companionColor.a = 1f;
            _companionColor = companionColor;

            if (!_active)
            {
                DestroyAttachments();
                _boundCharacter = null;
                _boundCutsceneScout = null;
                return;
            }

            if (_boundCutsceneScout != scoutRef || !AreAttachmentsIntact())
            {
                BindToCustomizationRef(scoutRef);
            }

            SetVisualObjectsActive(true);
            ApplyStageLook(_animTime);
            AnimateArmRig(_leftArm, _animTime);
            AnimateArmRig(_rightArm, _animTime);
        }

        public void TickCutscene(float dt, Camera cutsceneCam = null)
        {
            if (!_active) return;
            if (_boundCutsceneScout == null)
            {
                SetVisualObjectsActive(false);
                return;
            }

            bool scoutVisible = IsCutsceneScoutVisible(_boundCutsceneScout);
            if (!scoutVisible)
            {
                SetVisualObjectsActive(false);
                return;
            }

            if (!AreAttachmentsIntact())
            {
                BindToCustomizationRef(_boundCutsceneScout);
            }

            float safeDt = Mathf.Clamp(dt, 0.0001f, 0.1f);
            _animTime += safeDt;

            // 过场中每帧同步更新骨骼缩放补偿，并在骨骼归零或距离机舱镜头过近（如门口爬舱替身停在镜头旁）时自动隐藏，彻底杜绝屏幕边缘巨型光环！
            bool leftVisible = UpdateCutsceneArmRigVisibility(_leftArm, cutsceneCam);
            bool rightVisible = UpdateCutsceneArmRigVisibility(_rightArm, cutsceneCam);
            if (leftVisible) AnimateArmRig(_leftArm, _animTime);
            if (rightVisible) AnimateArmRig(_rightArm, _animTime);

            bool anyArmVisible = leftVisible || rightVisible;
            if (_stardustGo != null)
            {
                if (_torsoBone != null && TryComputeSafeCompensatedScale(_torsoBone, out Vector3 dustScale))
                {
                    _stardustGo.transform.localScale = dustScale;
                }
                if (_stardustGo.activeSelf != anyArmVisible) _stardustGo.SetActive(anyArmVisible);
            }
            if (_stardustPs != null)
            {
                if (anyArmVisible && !_stardustPs.isPlaying) _stardustPs.Play();
                else if (!anyArmVisible && _stardustPs.isPlaying) _stardustPs.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                if (anyArmVisible && cutsceneCam != null)
                {
                    CullNearCameraParticles(cutsceneCam.transform.position, 0.52f);
                }
            }

            ApplyStageLook(_animTime);
        }

        private static bool IsCutsceneScoutVisible(CustomizationRefs scoutRef)
        {
            if (scoutRef == null || scoutRef.gameObject == null || !scoutRef.gameObject.activeInHierarchy)
                return false;
            Vector3 ls = scoutRef.transform.lossyScale;
            if (Mathf.Min(Mathf.Abs(ls.x), Mathf.Min(Mathf.Abs(ls.y), Mathf.Abs(ls.z))) < 0.002f)
                return false;
            SkinnedMeshRenderer smr = scoutRef.mainRenderer;
            if (smr != null && (!smr.enabled || !smr.gameObject.activeInHierarchy))
                return false;
            return true;
        }

        private bool UpdateCutsceneArmRigVisibility(ArmHaloRig rig, Camera cutsceneCam)
        {
            if (rig == null || rig.RootGo == null || rig.ParentBone == null) return false;

            if (!rig.ParentBone.gameObject.activeInHierarchy ||
                !TryComputeSafeCompensatedScale(rig.ParentBone, out Vector3 compScale))
            {
                SetArmRigVisible(rig, false);
                return false;
            }

            rig.RootGo.transform.localScale = compScale;

            // 防御：若世界缩放异常或紧贴过场镜头（< 0.48m，常见于切到机舱内镜时门口的爬舱替身刚好卡在镜头边缘），立即隐藏
            Vector3 finalWorldScale = rig.RootGo.transform.lossyScale;
            float maxAxis = Mathf.Max(Mathf.Abs(finalWorldScale.x), Mathf.Max(Mathf.Abs(finalWorldScale.y), Mathf.Abs(finalWorldScale.z)));
            if (maxAxis > 1.65f || maxAxis < 0.25f)
            {
                SetArmRigVisible(rig, false);
                return false;
            }

            if (cutsceneCam != null)
            {
                Vector3 toRing = rig.RootGo.transform.position - cutsceneCam.transform.position;
                float dist = toRing.magnitude;
                if (dist < 0.36f || Vector3.Dot(toRing, cutsceneCam.transform.forward) < 0.05f)
                {
                    SetArmRigVisible(rig, false);
                    return false;
                }
            }

            SetArmRigVisible(rig, true);
            return true;
        }

        public void UpdateColor(Color companionColor)
        {
            companionColor.a = 1f;
            _companionColor = companionColor;
            if (_active)
            {
                ApplyStageLook(_animTime);
            }
        }

        public void Tick(Character character, Camera mainCam, float dt)
        {
            if (!_active) return;

            if (character == null || character.data == null || character.data.dead)
            {
                SetVisualObjectsActive(false);
                return;
            }

            if (_boundCharacter != character || !AreAttachmentsIntact())
            {
                BindToCharacterSkeleton(character);
            }

            SetVisualObjectsActive(true);

            float safeDt = Mathf.Clamp(dt, 0.0001f, 0.1f);
            _animTime += safeDt;

            AnimateArmRig(_leftArm, _animTime);
            AnimateArmRig(_rightArm, _animTime);

            // 本地第一人称仅剔除飘到镜头前过近的微尘粒子，绝不改发射器骨骼位置
            if (_isLocalPlayer && _stardustPs != null && mainCam != null)
            {
                CullNearCameraParticles(mainCam.transform.position, 0.46f);
            }

            ApplyStageLook(_animTime);
        }

        private void AnimateArmRig(ArmHaloRig rig, float t)
        {
            if (rig == null || rig.RootGo == null) return;

            // 每帧同步父骨骼的动态缩放补偿，杜绝动画缩放导致光环失控放大或压扁
            if (rig.ParentBone != null && TryComputeSafeCompensatedScale(rig.ParentBone, out Vector3 compScale))
            {
                rig.RootGo.transform.localScale = compScale;
            }

            // 极轻柔的沿前臂轴向悬浮呼吸（±5~6mm），强化「悬浮在手臂周围」而非硬绑手镯的轻盈感
            float bobSpeed = _isMergedPhase ? 2.0f : 1.05f;
            float bobMeters = (_isMergedPhase ? 0.005f : 0.006f) * Mathf.Sin(t * bobSpeed + (rig.SpinSign > 0f ? 0f : 1.1f));
            rig.RootGo.transform.localPosition = rig.BaseLocalPos + rig.LocalAxis * (bobMeters * rig.LocalPerWorldMeter);

            if (_isMergedPhase)
            {
                // 阶段一 · 同行融合期「灵流双环 · 星点环绕」
                if (rig.InnerRingTf != null)
                {
                    float breatheScale = 1.0f + 0.020f * Mathf.Sin(t * 2.4f);
                    rig.InnerRingTf.localScale = Vector3.one * breatheScale;
                    float wobX = Mathf.Sin(t * 1.45f) * 4.5f;
                    float wobZ = Mathf.Cos(t * 1.15f) * 4.0f * rig.SpinSign;
                    rig.InnerRingTf.localRotation = Quaternion.Euler(wobX, (t * 20f * rig.SpinSign) % 360f, wobZ);
                }

                Quaternion outerRot = Quaternion.identity;
                if (rig.OuterRingTf != null)
                {
                    float outerYaw = (t * 46f * -rig.SpinSign) % 360f;
                    outerRot = Quaternion.Euler(15f, outerYaw, -9f * rig.SpinSign);
                    rig.OuterRingTf.localRotation = outerRot;
                    rig.OuterRingTf.localScale = Vector3.one;
                }

                if (rig.MoteTfs != null)
                {
                    float baseDeg = t * 58f * rig.SpinSign;
                    for (int i = 0; i < rig.MoteTfs.Length; i++)
                    {
                        Transform mtf = rig.MoteTfs[i];
                        if (mtf == null) continue;
                        float rad = (baseDeg + i * 120f) * Mathf.Deg2Rad;
                        Vector3 onRing = new Vector3(Mathf.Cos(rad) * OuterHaloRadius, 0f, Mathf.Sin(rad) * OuterHaloRadius);
                        mtf.localPosition = outerRot * onRing;
                        mtf.localRotation = Quaternion.Euler(0f, (t * 140f + i * 60f) % 360f, 0f);
                        float pulse = 0.88f + 0.24f * Mathf.Sin(t * 3.6f + i * 2.1f);
                        mtf.localScale = Vector3.one * pulse;
                    }
                }
            }
            else
            {
                // 阶段二 · 篝火重聚后铭刻期「余烬静环 · 孤星守望」：
                // 单环取与双环外轨同级的宽裕悬浮半径（~14.3cm），攀爬/登机双臂撑起时依然零穿模
                if (rig.InnerRingTf != null)
                {
                    float calmScale = ReunitedSingleScale + 0.010f * Mathf.Sin(t * 0.95f);
                    rig.InnerRingTf.localScale = Vector3.one * calmScale;
                    rig.InnerRingTf.localRotation = Quaternion.Euler(0f, (t * 6f * rig.SpinSign) % 360f, 0f);
                }

                // 仅留第 0 颗「余烬星锚」绕平稳单环外侧极缓巡游
                if (rig.MoteTfs != null && rig.MoteTfs.Length > 0 && rig.MoteTfs[0] != null)
                {
                    Transform anchor = rig.MoteTfs[0];
                    float rad = (t * 18f * rig.SpinSign) * Mathf.Deg2Rad;
                    float yWave = 0.005f * Mathf.Sin(t * 1.4f);
                    anchor.localPosition = new Vector3(Mathf.Cos(rad) * ReunitedMoteRadius, yWave, Mathf.Sin(rad) * ReunitedMoteRadius);
                    anchor.localRotation = Quaternion.Euler(0f, (t * 55f) % 360f, 0f);
                    float emberPulse = 0.82f + 0.16f * Mathf.Sin(t * 1.8f);
                    anchor.localScale = Vector3.one * emberPulse;
                }
            }
        }

        private bool AreAttachmentsIntact()
        {
            bool leftOk = _leftArm != null && _leftArm.RootGo != null && _leftArm.ParentBone != null;
            bool rightOk = _rightArm != null && _rightArm.RootGo != null && _rightArm.ParentBone != null;
            bool dustOk = _stardustGo != null && _torsoBone != null;
            return leftOk || rightOk || dustOk;
        }

        private void BindToCharacterSkeleton(Character ch)
        {
            DestroyAttachments();
            _boundCharacter = ch;
            if (ch == null) return;

            EnsureSharedAssets();
            EnsureMaterials();

            Transform leftHand = ResolveRenderedBone(ch, BodypartType.Hand_L, new[] { "hand_l", "hand.l", "l_hand", "lefthand" });
            Transform leftElbow = ResolveRenderedBone(ch, BodypartType.Elbow_L, new[] { "elbow_l", "elbow.l", "forearm_l", "lowerarm_l", "l_forearm" });

            Transform rightHand = ResolveRenderedBone(ch, BodypartType.Hand_R, new[] { "hand_r", "hand.r", "r_hand", "righthand" });
            Transform rightElbow = ResolveRenderedBone(ch, BodypartType.Elbow_R, new[] { "elbow_r", "elbow.r", "forearm_r", "lowerarm_r", "r_forearm" });

            _torsoBone = ResolveRenderedBone(ch, BodypartType.Torso, new[] { "torso", "chest", "upperchest", "spine_2", "spine2", "spine" });
            if (_torsoBone == null)
                _torsoBone = ResolveRenderedBone(ch, BodypartType.Mid, new[] { "mid", "spine_1", "spine1", "hip" });

            _leftArm = AttachArmHalo("PeakCompanion_LeftArmHalo", leftHand, leftElbow, spinSign: 1f);
            _rightArm = AttachArmHalo("PeakCompanion_RightArmHalo", rightHand, rightElbow, spinSign: -1f);

            if (_torsoBone != null)
            {
                AttachStardustToTorsoBone(_torsoBone, ch, fallbackBackDir: null);
            }
        }

        private void BindToCustomizationRef(CustomizationRefs scoutRef)
        {
            DestroyAttachments();
            _boundCharacter = null;
            _boundCutsceneScout = scoutRef;
            if (scoutRef == null) return;

            EnsureSharedAssets();
            EnsureMaterials();

            SkinnedMeshRenderer smr = scoutRef.mainRenderer;
            if (smr == null)
            {
                smr = scoutRef.GetComponentInChildren<SkinnedMeshRenderer>(true);
            }

            Transform leftHand = ResolveBoneFromSmr(smr, new[] { "hand_l", "hand.l", "l_hand", "lefthand" });
            Transform leftElbow = ResolveBoneFromSmr(smr, new[] { "elbow_l", "elbow.l", "forearm_l", "lowerarm_l", "l_forearm" });
            Transform rightHand = ResolveBoneFromSmr(smr, new[] { "hand_r", "hand.r", "r_hand", "righthand" });
            Transform rightElbow = ResolveBoneFromSmr(smr, new[] { "elbow_r", "elbow.r", "forearm_r", "lowerarm_r", "r_forearm" });

            _torsoBone = ResolveBoneFromSmr(smr, new[] { "torso", "chest", "upperchest", "spine_2", "spine2", "spine" });
            if (_torsoBone == null)
                _torsoBone = ResolveBoneFromSmr(smr, new[] { "mid", "spine_1", "spine1", "hip" });

            _leftArm = AttachArmHalo("PeakCompanion_CutsceneLeftArmHalo", leftHand, leftElbow, spinSign: 1f);
            _rightArm = AttachArmHalo("PeakCompanion_CutsceneRightArmHalo", rightHand, rightElbow, spinSign: -1f);

            if (_torsoBone != null)
            {
                Vector3 backDir = -scoutRef.transform.forward;
                AttachStardustToTorsoBone(_torsoBone, null, fallbackBackDir: backDir.sqrMagnitude > 0.001f ? (Vector3?)backDir.normalized : null);
            }
        }

        private static Transform ResolveBoneFromSmr(SkinnedMeshRenderer smr, string[] nameHints)
        {
            if (smr == null || smr.bones == null || nameHints == null) return null;
            Transform[] bones = smr.bones;
            for (int i = 0; i < bones.Length; i++)
            {
                Transform b = bones[i];
                if (b == null) continue;
                string bn = b.name.ToLowerInvariant();
                for (int h = 0; h < nameHints.Length; h++)
                {
                    if (bn == nameHints[h] || bn.Contains(nameHints[h]))
                        return b;
                }
            }
            return null;
        }

        private ArmHaloRig AttachArmHalo(string name, Transform handBone, Transform elbowBone, float spinSign)
        {
            Transform parentBone = null;
            Vector3 localToDistal = Vector3.up;
            float alongDistLocal = 0.10f;
            float localPerWorld = 1f;

            // 优先挂在真实前臂骨骼（Hand 骨骼的直接父级），handBone.localPosition 即精确无弯折的前臂中心轴！
            if (handBone != null && handBone.parent != null && handBone.localPosition.sqrMagnitude > 0.00001f)
            {
                float worldLen = Vector3.Distance(handBone.parent.position, handBone.position);
                if (worldLen >= 0.06f && worldLen <= 0.85f)
                {
                    parentBone = handBone.parent;
                    Vector3 rawLocal = handBone.localPosition;
                    float localLen = rawLocal.magnitude;
                    localToDistal = rawLocal / localLen;
                    localPerWorld = localLen / worldLen;
                    // 落在前臂中段偏下（肘到腕 56% 处），略微远离双手持握道具与中心准心，第一/第三人称均清晰不挡眼
                    alongDistLocal = localLen * 0.56f;
                }
            }

            // 次优：使用显式解析出的 Elbow_L / Elbow_R 前臂骨骼并指向 Hand 骨骼
            if (parentBone == null && elbowBone != null && handBone != null)
            {
                Vector3 rawLocal = elbowBone.InverseTransformPoint(handBone.position);
                float localLen = rawLocal.magnitude;
                float worldLen = Vector3.Distance(elbowBone.position, handBone.position);
                if (localLen > 0.001f && worldLen >= 0.05f)
                {
                    parentBone = elbowBone;
                    localToDistal = rawLocal / localLen;
                    localPerWorld = localLen / worldLen;
                    alongDistLocal = localLen * 0.56f;
                }
            }

            // 兜底：若角色骨骼层级特殊，退回手骨并沿朝向父骨骼反推一段，大半径悬浮依旧不穿模
            if (parentBone == null && handBone != null)
            {
                parentBone = handBone;
                Transform refParent = elbowBone ?? handBone.parent;
                if (refParent != null)
                {
                    Vector3 rawLocal = handBone.InverseTransformPoint(refParent.position);
                    float localLen = rawLocal.magnitude;
                    float worldLen = Vector3.Distance(handBone.position, refParent.position);
                    if (localLen > 0.001f && worldLen > 0.001f)
                    {
                        localToDistal = rawLocal / localLen;
                        localPerWorld = localLen / worldLen;
                        alongDistLocal = Mathf.Clamp(worldLen * 0.36f, 0.07f, 0.12f) * localPerWorld;
                    }
                }
            }

            if (parentBone == null) return null;

            var root = new GameObject(name);
            root.transform.SetParent(parentBone, worldPositionStays: false);

            Vector3 baseLocalPos = localToDistal * alongDistLocal;
            root.transform.localPosition = baseLocalPos;
            root.transform.localRotation = Quaternion.FromToRotation(Vector3.up, localToDistal);
            root.transform.localScale = ComputeCompensatedLocalScale(parentBone);

            var innerGo = new GameObject("InnerFloatingHalo");
            innerGo.transform.SetParent(root.transform, false);
            var imf = innerGo.AddComponent<MeshFilter>();
            imf.sharedMesh = _sharedInnerRingMesh;
            var imr = innerGo.AddComponent<MeshRenderer>();
            imr.sharedMaterial = _innerMat;
            imr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            imr.receiveShadows = false;

            var outerGo = new GameObject("OuterOrbitalHalo");
            outerGo.transform.SetParent(root.transform, false);
            var omf = outerGo.AddComponent<MeshFilter>();
            omf.sharedMesh = _sharedOuterRingMesh;
            var omr = outerGo.AddComponent<MeshRenderer>();
            omr.sharedMaterial = _outerMat;
            omr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            omr.receiveShadows = false;

            var moteGos = new GameObject[3];
            var moteTfs = new Transform[3];
            for (int i = 0; i < 3; i++)
            {
                var mgo = new GameObject($"OrbitalMote_{i}");
                mgo.transform.SetParent(root.transform, false);
                var mmf = mgo.AddComponent<MeshFilter>();
                mmf.sharedMesh = _sharedMoteMesh;
                var mmr = mgo.AddComponent<MeshRenderer>();
                mmr.sharedMaterial = _moteMat;
                mmr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                mmr.receiveShadows = false;
                moteGos[i] = mgo;
                moteTfs[i] = mgo.transform;
            }

            return new ArmHaloRig
            {
                ParentBone = parentBone,
                RootGo = root,
                BaseLocalPos = baseLocalPos,
                LocalAxis = localToDistal,
                LocalPerWorldMeter = Mathf.Clamp(localPerWorld, 0.01f, 200f),
                InnerRingTf = innerGo.transform,
                OuterRingGo = outerGo,
                OuterRingTf = outerGo.transform,
                MoteGos = moteGos,
                MoteTfs = moteTfs,
                SpinSign = spinSign,
            };
        }

        private void AttachStardustToTorsoBone(Transform torsoBone, Character ch, Vector3? fallbackBackDir)
        {
            _stardustGo = new GameObject("PeakCompanion_SparseStardust");
            _stardustGo.transform.SetParent(torsoBone, worldPositionStays: false);

            // 仅零星悬浮星尘粒子（无光翼、无背片，不与任何玩家背部翅膀/装扮冲突）
            Vector3 worldBack = fallbackBackDir.HasValue ? fallbackBackDir.Value : Vector3.back;
            if (ch != null && ch.data != null && ch.data.lookDirection_Flat.sqrMagnitude > 0.001f)
            {
                worldBack = -ch.data.lookDirection_Flat.normalized;
            }
            float backMeters = _isLocalPlayer ? 0.30f : 0.22f;
            Vector3 localBack = torsoBone.InverseTransformDirection(worldBack * backMeters + Vector3.up * 0.06f);
            _stardustGo.transform.localPosition = localBack;
            _stardustGo.transform.localRotation = Quaternion.identity;
            _stardustGo.transform.localScale = ComputeCompensatedLocalScale(torsoBone);

            _stardustPs = _stardustGo.AddComponent<ParticleSystem>();
            var main = _stardustPs.main;
            main.loop = true;
            main.playOnAwake = true;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = new ParticleSystem.MinMaxCurve(1.0f, 1.55f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.07f, 0.20f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.030f, 0.062f);
            main.gravityModifier = -0.09f;
            main.maxParticles = 44;

            var em = _stardustPs.emission;
            em.enabled = true;
            em.rateOverTime = 8.0f;

            var shape = _stardustPs.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.26f;

            var colOverLife = _stardustPs.colorOverLifetime;
            colOverLife.enabled = true;
            var grad = new Gradient();
            grad.SetKeys(
                new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.22f), new GradientAlphaKey(0.85f, 0.72f), new GradientAlphaKey(0f, 1f) });
            colOverLife.color = new ParticleSystem.MinMaxGradient(grad);

            var rend = _stardustGo.GetComponent<ParticleSystemRenderer>();
            if (rend != null && _stardustMat != null)
            {
                rend.sharedMaterial = _stardustMat;
                rend.renderMode = ParticleSystemRenderMode.Billboard;
                rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                rend.receiveShadows = false;
            }

            _particleBuf = new ParticleSystem.Particle[44];
        }

        private static Transform ResolveRenderedBone(Character ch, BodypartType partType, string[] nameHints)
        {
            if (ch == null) return null;

            Transform bodypartTf = null;
            try
            {
                if (GetBodypartMethod != null && GetBodypartMethod.Invoke(ch, new object[] { partType }) is Bodypart bp && bp != null)
                {
                    bodypartTf = bp.transform;
                }
            }
            catch { }

            try
            {
                SkinnedMeshRenderer smr = ch.refs != null ? ch.refs.mainRenderer : null;
                if (smr != null && smr.bones != null && smr.bones.Length > 0)
                {
                    Transform[] bones = smr.bones;

                    if (nameHints != null && nameHints.Length > 0)
                    {
                        for (int i = 0; i < bones.Length; i++)
                        {
                            Transform b = bones[i];
                            if (b == null) continue;
                            string bn = b.name.ToLowerInvariant();
                            for (int h = 0; h < nameHints.Length; h++)
                            {
                                if (bn == nameHints[h] || bn.Contains(nameHints[h]))
                                    return b;
                            }
                        }
                    }

                    if (bodypartTf != null)
                    {
                        Transform closest = null;
                        float bestSq = 0.09f;
                        Vector3 bpPos = bodypartTf.position;
                        for (int i = 0; i < bones.Length; i++)
                        {
                            Transform b = bones[i];
                            if (b == null) continue;
                            float sq = (b.position - bpPos).sqrMagnitude;
                            if (sq < bestSq)
                            {
                                bestSq = sq;
                                closest = b;
                            }
                        }
                        if (closest != null) return closest;
                    }
                }
            }
            catch { }

            return bodypartTf;
        }

        private static bool TryComputeSafeCompensatedScale(Transform parentBone, out Vector3 compensated)
        {
            compensated = Vector3.one;
            if (parentBone == null) return false;
            Vector3 ls = parentBone.lossyScale;
            float ax = Mathf.Abs(ls.x);
            float ay = Mathf.Abs(ls.y);
            float az = Mathf.Abs(ls.z);
            // 任意轴塌缩近零（如隐藏/缩小的过场替身）时视为无效，绝不做 1/0.001 放大！
            if (ax < 0.002f || ay < 0.002f || az < 0.002f) return false;
            compensated = new Vector3(
                Mathf.Clamp(1f / ax, 0.01f, 150f),
                Mathf.Clamp(1f / ay, 0.01f, 150f),
                Mathf.Clamp(1f / az, 0.01f, 150f));
            return true;
        }

        private static Vector3 ComputeCompensatedLocalScale(Transform parentBone)
        {
            return TryComputeSafeCompensatedScale(parentBone, out Vector3 scale) ? scale : Vector3.one;
        }

        private void ApplyStageLook(float t)
        {
            float pulseSpeed = _isMergedPhase ? 2.5f : 0.95f;
            float pulse = 0.5f + 0.5f * Mathf.Sin(t * pulseSpeed);

            Color warmGold = new Color(1.0f, 0.87f, 0.48f, 1f);
            Color emberGold = new Color(0.98f, 0.78f, 0.38f, 1f);
            Color brightPartner = Color.Lerp(_companionColor, Color.white, 0.24f);

            if (_innerMat != null)
            {
                Color c = _isMergedPhase
                    ? Color.Lerp(brightPartner, warmGold, 0.24f + pulse * 0.20f)
                    : Color.Lerp(emberGold, brightPartner, 0.30f);
                c.a = _isMergedPhase ? Mathf.Lerp(0.80f, 0.95f, pulse) : Mathf.Lerp(0.48f, 0.64f, pulse);
                ShaderHelper.ApplyColor(_innerMat, c);
            }

            if (_outerMat != null)
            {
                Color g = Color.Lerp(warmGold, Color.white, 0.28f * pulse);
                g.a = Mathf.Lerp(0.72f, 0.92f, pulse);
                ShaderHelper.ApplyColor(_outerMat, g);
            }

            if (_moteMat != null)
            {
                Color m = _isMergedPhase
                    ? Color.Lerp(brightPartner, Color.white, 0.45f + 0.25f * pulse)
                    : Color.Lerp(emberGold, Color.white, 0.30f + 0.20f * pulse);
                m.a = _isMergedPhase ? Mathf.Lerp(0.86f, 1.0f, pulse) : Mathf.Lerp(0.62f, 0.82f, pulse);
                ShaderHelper.ApplyColor(_moteMat, m);
            }

            if (_stardustPs != null)
            {
                var main = _stardustPs.main;
                Color dustA = _isMergedPhase
                    ? new Color(brightPartner.r, brightPartner.g, brightPartner.b, 0.88f)
                    : new Color(emberGold.r, emberGold.g, emberGold.b, 0.48f);
                Color dustB = _isMergedPhase
                    ? new Color(1.0f, 0.90f, 0.54f, 0.90f)
                    : new Color(brightPartner.r, brightPartner.g, brightPartner.b, 0.44f);
                main.startColor = new ParticleSystem.MinMaxGradient(dustA, dustB);
                main.startSize = _isMergedPhase
                    ? new ParticleSystem.MinMaxCurve(0.030f, 0.062f)
                    : new ParticleSystem.MinMaxCurve(0.022f, 0.042f);

                var em = _stardustPs.emission;
                em.rateOverTime = _isMergedPhase ? 8.0f : 2.0f;
            }
        }

        private void CullNearCameraParticles(Vector3 camPos, float minDist)
        {
            if (_stardustPs == null || _particleBuf == null) return;
            float minDistSq = minDist * minDist;
            int count = _stardustPs.GetParticles(_particleBuf);
            bool modified = false;
            for (int i = 0; i < count; i++)
            {
                if ((_particleBuf[i].position - camPos).sqrMagnitude < minDistSq)
                {
                    _particleBuf[i].remainingLifetime = 0f;
                    modified = true;
                }
            }
            if (modified)
            {
                _stardustPs.SetParticles(_particleBuf, count);
            }
        }

        private void SetArmRigVisible(ArmHaloRig rig, bool visible)
        {
            if (rig == null || rig.RootGo == null) return;
            if (rig.RootGo.activeSelf != visible) rig.RootGo.SetActive(visible);
            if (!visible) return;

            // 阶段一展示双环 + 3 颗星点；阶段二收敛为平稳单环 + 1 颗余烬星锚
            if (rig.OuterRingGo != null && rig.OuterRingGo.activeSelf != _isMergedPhase)
            {
                rig.OuterRingGo.SetActive(_isMergedPhase);
            }
            if (rig.MoteGos != null)
            {
                for (int i = 0; i < rig.MoteGos.Length; i++)
                {
                    GameObject mgo = rig.MoteGos[i];
                    if (mgo == null) continue;
                    bool showMote = i == 0 || _isMergedPhase;
                    if (mgo.activeSelf != showMote) mgo.SetActive(showMote);
                }
            }
        }

        private void SetVisualObjectsActive(bool visible)
        {
            SetArmRigVisible(_leftArm, visible);
            SetArmRigVisible(_rightArm, visible);

            if (_stardustGo != null && _stardustGo.activeSelf != visible) _stardustGo.SetActive(visible);

            if (_stardustPs != null)
            {
                if (visible && !_stardustPs.isPlaying) _stardustPs.Play();
                else if (!visible && _stardustPs.isPlaying) _stardustPs.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            }
        }

        private void EnsureMaterials()
        {
            if (_innerMat == null) _innerMat = CreateMarkRingMaterial(new Color(0.55f, 0.88f, 1f, 0.9f));
            if (_outerMat == null) _outerMat = CreateMarkRingMaterial(new Color(1.0f, 0.88f, 0.50f, 0.85f));
            if (_moteMat == null) _moteMat = CreateMarkRingMaterial(new Color(1.0f, 0.95f, 0.78f, 0.95f));
            if (_stardustMat == null) _stardustMat = CreateStardustMaterial(_sharedGlowTex);
        }

        private void DestroyAttachments()
        {
            if (_leftArm != null && _leftArm.RootGo != null) UnityEngine.Object.Destroy(_leftArm.RootGo);
            if (_rightArm != null && _rightArm.RootGo != null) UnityEngine.Object.Destroy(_rightArm.RootGo);
            if (_stardustGo != null) { UnityEngine.Object.Destroy(_stardustGo); _stardustGo = null; }
            _leftArm = null;
            _rightArm = null;
            _stardustPs = null;
            _torsoBone = null;
        }

        private static void EnsureSharedAssets()
        {
            if (_sharedInnerRingMesh == null)
                _sharedInnerRingMesh = BuildTorusMesh("SacrificeInnerHalo", majorRadius: InnerHaloRadius, tubeRadius: 0.0052f, radialSegs: 32, tubularSegs: 8);
            if (_sharedOuterRingMesh == null)
                _sharedOuterRingMesh = BuildTorusMesh("SacrificeOuterHalo", majorRadius: OuterHaloRadius, tubeRadius: 0.0034f, radialSegs: 36, tubularSegs: 6);
            if (_sharedMoteMesh == null)
                _sharedMoteMesh = BuildStarMoteMesh("SacrificeStarMote", radius: 0.0105f);
            if (_sharedGlowTex == null)
                _sharedGlowTex = BuildSoftSparkTexture();
        }

        private static Mesh BuildTorusMesh(string name, float majorRadius, float tubeRadius, int radialSegs, int tubularSegs)
        {
            var mesh = new Mesh { name = name };
            int vertCount = (radialSegs + 1) * (tubularSegs + 1);
            var verts = new Vector3[vertCount];
            var norms = new Vector3[vertCount];
            var tris = new int[radialSegs * tubularSegs * 6];

            int v = 0;
            for (int i = 0; i <= radialSegs; i++)
            {
                float u = (i / (float)radialSegs) * Mathf.PI * 2f;
                float cu = Mathf.Cos(u);
                float su = Mathf.Sin(u);

                for (int j = 0; j <= tubularSegs; j++)
                {
                    float w = (j / (float)tubularSegs) * Mathf.PI * 2f;
                    float cw = Mathf.Cos(w);
                    float sw = Mathf.Sin(w);

                    float r = majorRadius + tubeRadius * cw;
                    verts[v] = new Vector3(r * cu, tubeRadius * sw, r * su);
                    norms[v] = new Vector3(cw * cu, sw, cw * su).normalized;
                    v++;
                }
            }

            int t = 0;
            int stride = tubularSegs + 1;
            for (int i = 0; i < radialSegs; i++)
            {
                for (int j = 0; j < tubularSegs; j++)
                {
                    int a = i * stride + j;
                    int b = (i + 1) * stride + j;
                    int c = (i + 1) * stride + (j + 1);
                    int d = i * stride + (j + 1);

                    tris[t++] = a;
                    tris[t++] = b;
                    tris[t++] = d;
                    tris[t++] = b;
                    tris[t++] = c;
                    tris[t++] = d;
                }
            }

            mesh.vertices = verts;
            mesh.normals = norms;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Mesh BuildStarMoteMesh(string name, float radius)
        {
            float yRadius = radius * 1.35f;
            var mesh = new Mesh { name = name };
            mesh.vertices = new[]
            {
                new Vector3(0f, yRadius, 0f),     // 0: top
                new Vector3(radius, 0f, 0f),      // 1: +X
                new Vector3(0f, 0f, radius),      // 2: +Z
                new Vector3(-radius, 0f, 0f),     // 3: -X
                new Vector3(0f, 0f, -radius),     // 4: -Z
                new Vector3(0f, -yRadius, 0f),    // 5: bottom
            };
            mesh.triangles = new[]
            {
                0, 2, 1,  0, 3, 2,  0, 4, 3,  0, 1, 4,
                5, 1, 2,  5, 2, 3,  5, 3, 4,  5, 4, 1,
            };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Texture2D BuildSoftSparkTexture()
        {
            const int size = 32;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            float half = (size - 1) * 0.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - half) / half;
                    float dy = (y - half) / half;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    float core = Mathf.Clamp01(1f - d);
                    float a = core * core;
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                }
            }
            tex.Apply(false, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            return tex;
        }

        private static Material CreateMarkRingMaterial(Color color)
        {
            Shader s = Shader.Find("Sprites/Default")
                ?? Shader.Find("Universal Render Pipeline/Unlit");
            if (s == null) return null;
            var mat = new Material(s);
            ShaderHelper.ApplyColor(mat, color);
            return mat;
        }

        private static Material CreateStardustMaterial(Texture2D glowTex)
        {
            Shader s = Shader.Find("Sprites/Default")
                ?? Shader.Find("Universal Render Pipeline/Particles/Unlit")
                ?? Shader.Find("Universal Render Pipeline/Unlit");
            if (s == null) return null;
            var mat = new Material(s);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", glowTex);
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", glowTex);
            ShaderHelper.ApplyColor(mat, Color.white);
            return mat;
        }

        public void Dispose()
        {
            _active = false;
            _boundCharacter = null;
            DestroyAttachments();
            if (_innerMat != null) { UnityEngine.Object.Destroy(_innerMat); _innerMat = null; }
            if (_outerMat != null) { UnityEngine.Object.Destroy(_outerMat); _outerMat = null; }
            if (_moteMat != null) { UnityEngine.Object.Destroy(_moteMat); _moteMat = null; }
            if (_stardustMat != null) { UnityEngine.Object.Destroy(_stardustMat); _stardustMat = null; }
        }
    }
}
