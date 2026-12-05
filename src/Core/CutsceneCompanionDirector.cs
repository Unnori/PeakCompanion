using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using PeakCompanion.Network;
using PeakCompanion.UI;
using PeakCompanion.Visual;
using UnityEngine;

namespace PeakCompanion.Core
{
    public enum CutscenePreviewVariant
    {
        NormalNoScoutmaster = 0,
        NormalWithScoutmaster = 1,
        HiddenScoutmasterChase = 2
    }

    public enum CutsceneStageKind
    {
        None = 0,
        NormalBoarding = 1,
        WithScoutmasterBoarding = 2,
        HiddenScoutmasterChase = 3
    }

    /// <summary>
    /// 过场角色在真实 3D 世界空间中的躯干锚点（供 CompanionController 以与正常局内一致的自然身侧伴飞与避障驱动，彻底告别生硬锁死头部）。
    /// </summary>
    public struct CutsceneScoutAnchor
    {
        public CustomizationRefs ActiveRef;
        public Vector3 BodyCenter;
        public Vector3 WorldForward;
        public Vector3 WorldRight;
        public bool IsCabinSeat;
        public bool IsHiddenChase;
        public bool ScoutVisibleInCam;
        public int SeatIndex;
        public Camera CutsceneCam;
    }

    /// <summary>
    /// 登机离开过场导演与三版本 1:1 无结算本地实机预览控制器：
    /// 1) 完整覆盖《PEAK》原版三套实机 3D 结局演出：
    ///    - 普通结局（不带队长，EndCutscene + scoutmaster=false）；
    ///    - 带队长登机结局（EndCutscene + scoutmaster=true）；
    ///    - 队长追上来的隐藏动画（EndCutsceneFinal -> 原生动画事件无缝衔接带队长登机 ContinueFinalCutscene）；
    /// 2) 实机同台共镜：小鱼（含 3D/2D/Live2D、气泡、TTS 与动作表情）与真实玩家替身、牺牲印记共享同一实机镜头与灯光；
    /// 3) 安全无结算本地预览：临时激活山顶分段与真实环境光/特殊日摆件、以同父级克隆体 1:1 播放并切管过场 AudioListener，
    ///    拦截 OpenEndscreen 绝不修改存档/成就/胜负，支持 Space 推进至起飞、T 实时测试说话与动作、Esc 随时无损还原。
    /// </summary>
    public sealed class CutsceneCompanionDirector : MonoBehaviour
    {
        public static CutsceneCompanionDirector Instance { get; private set; }

        private static readonly BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly FieldInfo EndCutsceneField = typeof(PeakHandler).GetField("endCutscene", AnyInstance);
        private static readonly FieldInfo EndCutsceneFinalField = typeof(PeakHandler).GetField("endCutsceneFinal", AnyInstance);
        private static readonly FieldInfo EndCutsceneFinalSpecialDayField = typeof(PeakHandler).GetField("endCutsceneFinalSpecialDay", AnyInstance);
        private static readonly FieldInfo NormalSpecialDayField = typeof(PeakHandler).GetField("normalSpecialDay", AnyInstance);
        private static readonly FieldInfo EndCutsceneAnimatorField = typeof(PeakHandler).GetField("endCutsceneAnimator", AnyInstance);
        private static readonly FieldInfo FinalCutsceneAnimField = typeof(PeakHandler).GetField("finalCutsceneAnim", AnyInstance);
        private static readonly FieldInfo FirstCutsceneScoutField = typeof(PeakHandler).GetField("firstCutsceneScout", AnyInstance);
        private static readonly FieldInfo CutsceneScoutRefsField = typeof(PeakHandler).GetField("cutsceneScoutRefs", AnyInstance);
        private static readonly FieldInfo FinalCutsceneScoutRefsField = typeof(PeakHandler).GetField("finalCutsceneScoutRefs", AnyInstance);
        private static readonly FieldInfo SecondsUntilEndscreenField = typeof(PeakHandler).GetField("secondsUntilEndscreen", AnyInstance);
        private static readonly FieldInfo ScoutmasterField = typeof(PeakHandler).GetField("scoutmaster", AnyInstance);
        private static readonly FieldInfo FlareBoxField = typeof(PeakHandler).GetField("flareBox", AnyInstance);
        private static readonly FieldInfo EnableOnFinalField = typeof(PeakHandler).GetField("enableOnEndCutsceneFinal", AnyInstance);
        private static readonly FieldInfo DisableOnFinalField = typeof(PeakHandler).GetField("disableOnEndCutsceneFinal", AnyInstance);
        private static readonly FieldInfo FinalDayNightProfileField = typeof(PeakHandler).GetField("finalCutsceneDayNightProfile", AnyInstance);

        private sealed class CutsceneCharacterBinding
        {
            public int ActorKey;
            public bool IsLocal;
            public int SeatIndex;
            public Character CharacterRef;
            public CustomizationRefs BoardingRef;
            public Transform BoardingTorso;
            public CustomizationRefs SeatRef;
            public Transform SeatTorso;
            public CustomizationRefs FinalRef;
            public Transform FinalTorso;
            public CustomizationRefs LastSelectedRef;
            public readonly List<SacrificeMarkVisual> Marks = new List<SacrificeMarkVisual>();
        }

        private struct SavedActiveState
        {
            public GameObject Go;
            public bool WasActive;
        }

        private sealed class PreviewSnapshot
        {
            public readonly List<Camera> DisabledCameras = new List<Camera>();
            public readonly List<AudioListener> DisabledListeners = new List<AudioListener>();
            public readonly List<Renderer> DisabledCharacterRenderers = new List<Renderer>();
            public readonly List<SavedActiveState> SavedObjectStates = new List<SavedActiveState>();
            public readonly HashSet<GameObject> TrackedObjects = new HashSet<GameObject>();
            public AudioListener TempAddedListener;
            public bool SavedDayNightProfile;
            public DayNightProfile PrevDayNightProfile;
            public GameObject LetterboxGo;
            public bool LetterboxWasActive;
            public Canvas HudCanvas;
            public bool HudWasEnabled;
            public CursorLockMode CursorLock;
            public bool CursorVisible;

            public void RecordActiveStateOnce(GameObject go)
            {
                if (go == null || !TrackedObjects.Add(go)) return;
                SavedObjectStates.Add(new SavedActiveState
                {
                    Go = go,
                    WasActive = go.activeSelf
                });
            }
        }

        private CompanionController _companion;
        private ManualLogSource _log;

        private PeakHandler _activeHandler;
        private bool _isCutsceneActive;
        private CutsceneStageKind _activeStageKind = CutsceneStageKind.None;
        private float _cutsceneStartedAt;
        private bool _isDebugPreview;
        private CutscenePreviewVariant _previewVariant = CutscenePreviewVariant.NormalNoScoutmaster;
        private bool _previewForceMark;
        private bool _previewInHiddenPart1;
        private bool _previewTakeoffTriggered;
        private GameObject _previewEndClone;
        private GameObject _previewFinalClone;
        private Animator _previewEndAnimator;
        private PreviewSnapshot _previewSnapshot;
        private Coroutine _previewLifecycleCoroutine;
        private Camera _cachedCutsceneCam;
        private GUIStyle _previewBannerStyle;
        private Texture2D _previewBannerBg;
        private bool _diagLoggedForCutscene;
        private readonly Dictionary<int, CutsceneCharacterBinding> _bindings = new Dictionary<int, CutsceneCharacterBinding>();

        /// <summary>
        /// 仅在真实通关过场激活阶段时触发（调试预览不触发），供 Plugin 推送实时事件给桌宠。
        /// 参数：(stageKey, humanSummary)
        /// </summary>
        public event Action<string, string> OnRealCutsceneStageEntered;

        public bool IsCutsceneActive => _isCutsceneActive;
        public bool IsDebugPreviewActive => _isDebugPreview;
        public CutscenePreviewVariant ActivePreviewVariant => _previewVariant;
        public CutsceneStageKind ActiveStageKind => _activeStageKind;
        public Camera ActiveCutsceneCamera => ResolveCutsceneCamera();

        public void Initialize(CompanionController companion, ManualLogSource log)
        {
            Instance = this;
            _companion = companion;
            _log = log;
        }

        public void OnCutscenePrepared(PeakHandler ph)
        {
            if (_isDebugPreview) return;
            ClearBindings();
            _activeHandler = ph;
            _isCutsceneActive = ph != null;
            _activeStageKind = CutsceneStageKind.None;
            _cutsceneStartedAt = Time.unscaledTime;
            _cachedCutsceneCam = null;
            _diagLoggedForCutscene = false;
            _log?.LogInfo($"[Cutscene] PrepareEndCutscene 前置重置完成（handler={(ph != null ? ph.name : "null")}），等待绑定过场替身。");
        }

        public void OnCutsceneScoutBound(PeakHandler ph, Character ch, CustomizationRefs scoutRef)
        {
            if (_isDebugPreview) return;
            if (ph == null || ch == null || scoutRef == null) return;
            if (!_isCutsceneActive || _activeHandler != ph)
            {
                OnCutscenePrepared(ph);
            }

            int actorKey = GetActorKey(ch);
            if (!_bindings.TryGetValue(actorKey, out CutsceneCharacterBinding binding))
            {
                binding = new CutsceneCharacterBinding
                {
                    ActorKey = actorKey,
                    IsLocal = ch.IsLocal,
                    SeatIndex = _bindings.Count,
                    CharacterRef = ch
                };
                _bindings[actorKey] = binding;
            }
            else
            {
                binding.CharacterRef = ch;
                if (ch.IsLocal) binding.IsLocal = true;
            }

            Transform torsoTf = ResolveScoutTorsoTransform(scoutRef);

            CustomizationRefs firstRef = GetField<CustomizationRefs>(ph, FirstCutsceneScoutField);
            CustomizationRefs[] seatRefs = GetField<CustomizationRefs[]>(ph, CutsceneScoutRefsField);
            CustomizationRefs[] finalRefs = GetField<CustomizationRefs[]>(ph, FinalCutsceneScoutRefsField);

            if (scoutRef == firstRef)
            {
                binding.BoardingRef = scoutRef;
                binding.BoardingTorso = torsoTf;
            }
            else if (TryFindIndex(seatRefs, scoutRef, out int seatIdx))
            {
                binding.SeatRef = scoutRef;
                binding.SeatTorso = torsoTf;
                binding.SeatIndex = seatIdx;
            }
            else if (TryFindIndex(finalRefs, scoutRef, out int finalIdx))
            {
                binding.FinalRef = scoutRef;
                binding.FinalTorso = torsoTf;
                binding.SeatIndex = finalIdx;
            }
            else if (binding.SeatRef == null)
            {
                binding.SeatRef = scoutRef;
                binding.SeatTorso = torsoTf;
            }
        }

        /// <summary>
        /// 在 EndCutscene / EndCutsceneFinal / ContinueFinalCutscene / EndCutsceneTakeoff 激活对应过场舞台后调用：
        /// 绝不清空已有替身绑定表，刷新高优相机、重挂前臂印记，并在真实通关时通知桌宠实时入镜。
        /// </summary>
        public void OnCutsceneStageActivated(PeakHandler ph, string stageName)
        {
            if (_isDebugPreview || ph == null) return;

            _activeHandler = ph;
            _isCutsceneActive = true;
            _cutsceneStartedAt = Time.unscaledTime;
            _cachedCutsceneCam = null;
            _diagLoggedForCutscene = false;

            GameObject smGo = GetField<GameObject>(ph, ScoutmasterField);
            bool hasScoutmaster = smGo != null && smGo.activeSelf;

            if (string.Equals(stageName, "EndCutsceneFinal", StringComparison.Ordinal))
            {
                _activeStageKind = CutsceneStageKind.HiddenScoutmasterChase;
            }
            else if (string.Equals(stageName, "ContinueFinalCutscene", StringComparison.Ordinal) || hasScoutmaster)
            {
                _activeStageKind = CutsceneStageKind.WithScoutmasterBoarding;
            }
            else
            {
                _activeStageKind = CutsceneStageKind.NormalBoarding;
            }

            // 在对应过场根节点激活后再挂载前臂印记，确保 SkinnedMeshRenderer 骨骼已进入真实世界缩放
            AttachMarksForActiveBindings();

            Camera cam = ResolveCutsceneCamera();
            _log?.LogInfo(
                $"[Cutscene] 实机过场舞台已激活：stage={stageName}, kind={_activeStageKind}, bindings={_bindings.Count}, " +
                $"scoutmaster={hasScoutmaster}, cam={(cam != null ? $"{cam.name} (depth={cam.depth:0.#}, mask=0x{cam.cullingMask:X})" : "null")}");

            // 真实通关过场期间主动通知桌宠：你现在正实时出现在实机 3D 镜头里，可以自由说话、切表情、做动作！
            EmitRealCutsceneStageNotice(stageName, hasScoutmaster);
        }

        private void EmitRealCutsceneStageNotice(string stageName, bool hasScoutmaster)
        {
            if (OnRealCutsceneStageEntered == null) return;
            if (string.Equals(stageName, "EndCutsceneFinal", StringComparison.Ordinal))
            {
                OnRealCutsceneStageEntered.Invoke(
                    "hidden_scoutmaster_chase",
                    "隐藏结局实机过场已开始：童军队长正从后方追上山顶！你此刻正陪玩家一起出现在实机 3D 镜头里，可直接用 peak_say 开口反应并附带表情和动作，不受影响。");
            }
            else if (string.Equals(stageName, "ContinueFinalCutscene", StringComparison.Ordinal))
            {
                OnRealCutsceneStageEntered.Invoke(
                    "boarding_with_scoutmaster",
                    "隐藏结局已转入登机过场：玩家正带着童军队长一起登上直升机！你正在机舱实机 3D 镜头中陪飞，可直接用 peak_say 庆祝并配动作表情。");
            }
            else if (string.Equals(stageName, "EndCutsceneTakeoff", StringComparison.Ordinal))
            {
                OnRealCutsceneStageEntered.Invoke(
                    "takeoff_finale",
                    "结算页已关闭，直升机正拉升起飞驶向日落！你已重新现身实机机舱镜头里，可以自由说句告别或庆祝台词并做动作。");
            }
            else
            {
                string smDesc = hasScoutmaster ? "（带童军队长同乘）" : "（普通结局，无童军队长）";
                OnRealCutsceneStageEntered.Invoke(
                    hasScoutmaster ? "boarding_with_scoutmaster" : "boarding_normal",
                    $"登顶登机实机过场已开始{smDesc}！你此刻正陪玩家出现在直升机实机 3D 镜头里，可直接用 peak_say 欢呼说话并配动作表情，不受影响。");
            }
        }

        public void OnCutsceneDestroyed(PeakHandler ph)
        {
            if (ph != null && ph == _activeHandler)
            {
                if (_isDebugPreview)
                {
                    StopDebugPreviewAndRestore();
                }
                else
                {
                    EndCutsceneTracking();
                }
            }
        }

        public bool TryStartDebugCutscenePreview(bool forceMarkPreview, out string feedback)
        {
            return TryStartDebugCutscenePreview(CutscenePreviewVariant.NormalNoScoutmaster, forceMarkPreview, out feedback);
        }

        public bool TryStartDebugCutscenePreview(CutscenePreviewVariant variant, bool forceMarkPreview, out string feedback)
        {
            if (_isDebugPreview)
            {
                feedback = Loc.T("过场预览正在播放中，按 Esc 可随时退出返回局内。", "Cutscene preview is already running; press Esc to return.");
                return false;
            }

            Character local = StateSampler.TryGetLocalCharacter();
            if (local == null || local.data == null)
            {
                feedback = Loc.T("当前尚未进入角色场景，请先进入一局地图再预览结局过场。", "Not in a character scene yet; enter a run first.");
                return false;
            }
            if (local.inAirport)
            {
                feedback = Loc.T("机场大厅没有山顶结局过场资源，请先开一局进入海滩/爬山地图后再点击预览。", "Airport has no summit cutscene; start a run (Beach) first.");
                return false;
            }

            PeakHandler ph = FindScenePeakHandler();
            if (ph == null)
            {
                feedback = Loc.T("当前场景未找到山顶过场组件（PeakHandler），请确认已进入爬山地图。", "PeakHandler not found in current scene.");
                return false;
            }

            GameObject endCutsceneSrc = GetField<GameObject>(ph, EndCutsceneField);
            GameObject endCutsceneFinalSrc = GetField<GameObject>(ph, EndCutsceneFinalField);
            if (endCutsceneSrc == null)
            {
                feedback = Loc.T("当前场景的 PeakHandler 缺少 endCutscene 过场物体，无法预览。", "PeakHandler.endCutscene is missing.");
                return false;
            }
            if (variant == CutscenePreviewVariant.HiddenScoutmasterChase && endCutsceneFinalSrc == null)
            {
                feedback = Loc.T("当前场景的 PeakHandler 缺少 endCutsceneFinal（队长追上来隐藏动画）物体，无法预览此版本。", "PeakHandler.endCutsceneFinal is missing in this scene.");
                return false;
            }

            PreviewSnapshot snap = new PreviewSnapshot
            {
                CursorLock = Cursor.lockState,
                CursorVisible = Cursor.visible
            };

            GameObject tempInactiveHolder = null;
            try
            {
                // 1) 与原版 Character.RPCEndGame() + PeakHandler.PrepareEndCutscene() 对齐：
                //    临时激活山顶分段（segments[4] 与 segments[3].parent），确保即使从海滩预览也有 100% 真实山顶地形、云海与摆件！
                //    退出预览时按原状精准还原，零残留。
                ActivatePeakBackdropSafely(snap);

                // 确保原本活跃的 PeakSequence 不会被误触
                GameObject peakSeq = GetField<GameObject>(ph, typeof(PeakHandler).GetField("peakSequence", AnyInstance));
                if (peakSeq != null && peakSeq.activeSelf)
                {
                    snap.RecordActiveStateOnce(peakSeq);
                    peakSeq.SetActive(false);
                }

                // 2) 安全隐藏当前活体玩家渲染器（绝不 SetActive(false) 角色 Animator 物体，彻底避免 Animation Rigging Burst 崩溃！）
                if (Character.AllCharacters != null)
                {
                    for (int i = 0; i < Character.AllCharacters.Count; i++)
                    {
                        Character ch = Character.AllCharacters[i];
                        if (ch == null || ch.refs == null || ch.refs.animator == null) continue;
                        Renderer[] rends = ch.refs.animator.GetComponentsInChildren<Renderer>(false);
                        for (int r = 0; r < rends.Length; r++)
                        {
                            if (rends[r] != null && rends[r].enabled)
                            {
                                rends[r].enabled = false;
                                snap.DisabledCharacterRenderers.Add(rends[r]);
                            }
                        }
                    }
                }

                // 3) 在隐藏容器中克隆同父级过场实体（1:1 继承 PeakHandler 坐标、旋转、缩放与光照上下文，不弄脏原版节点）
                tempInactiveHolder = new GameObject("PeakCompanion_PreviewBuildHolder");
                tempInactiveHolder.SetActive(false);

                bool withScoutmaster = variant != CutscenePreviewVariant.NormalNoScoutmaster;
                bool startInHidden = variant == CutscenePreviewVariant.HiddenScoutmasterChase;

                GameObject endClone = CloneCutsceneHierarchy(
                    endCutsceneSrc,
                    tempInactiveHolder.transform,
                    "PeakCompanion_Preview_EndCutscene",
                    keepFinalTrigger: false);

                GameObject finalClone = null;
                if (startInHidden)
                {
                    finalClone = CloneCutsceneHierarchy(
                        endCutsceneFinalSrc,
                        tempInactiveHolder.transform,
                        "PeakCompanion_Preview_EndCutsceneFinal",
                        keepFinalTrigger: true);
                }

                // 校验初始舞台内存在可用相机，找不到则安全中止
                GameObject initialStageGo = startInHidden ? finalClone : endClone;
                Camera initialCam = FindBestCameraInHierarchy(initialStageGo, includeInactive: true);
                if (initialCam == null)
                {
                    Destroy(endClone);
                    if (finalClone != null) Destroy(finalClone);
                    Destroy(tempInactiveHolder);
                    RestorePreviewSnapshot(snap);
                    feedback = Loc.T("过场资源中未找到可用实机相机，已取消预览。", "No cutscene camera found inside cutscene hierarchy.");
                    return false;
                }

                // 挂回与原版完全一致的父级（此时保持 inactive，等换装和队长配置完毕后再激活）
                AttachCloneToOriginalParent(endClone, endCutsceneSrc);
                if (finalClone != null) AttachCloneToOriginalParent(finalClone, endCutsceneFinalSrc);
                Destroy(tempInactiveHolder);
                tempInactiveHolder = null;

                // 4) 收集局内角色并配置 Alone 标志、替身换装与绑定表（与真实通关共享同一套绑定结构）
                List<Character> players = CollectPreviewCharacters(local);
                bool isAlone = players.Count <= 1;
                ApplyAloneFlag(endClone, isAlone);
                if (finalClone != null) ApplyAloneFlag(finalClone, isAlone);

                ClearBindings();
                _activeHandler = ph;
                _isDebugPreview = true;
                _previewVariant = variant;
                _previewForceMark = forceMarkPreview;
                _previewInHiddenPart1 = startInHidden;
                _previewTakeoffTriggered = false;
                _isCutsceneActive = true;
                _activeStageKind = startInHidden
                    ? CutsceneStageKind.HiddenScoutmasterChase
                    : (withScoutmaster ? CutsceneStageKind.WithScoutmasterBoarding : CutsceneStageKind.NormalBoarding);
                _cutsceneStartedAt = Time.unscaledTime;
                _previewEndClone = endClone;
                _previewFinalClone = finalClone;
                _previewEndAnimator = MapComponentInClone(endCutsceneSrc.transform, endClone.transform, GetField<Animator>(ph, EndCutsceneAnimatorField));
                if (_previewEndAnimator == null) _previewEndAnimator = endClone.GetComponentInChildren<Animator>(true);
                _previewSnapshot = snap;

                // 映射并换装登机段替身（firstCutsceneScout + cutsceneScoutRefs）
                CustomizationRefs srcFirst = GetField<CustomizationRefs>(ph, FirstCutsceneScoutField);
                CustomizationRefs[] srcSeats = GetField<CustomizationRefs[]>(ph, CutsceneScoutRefsField);
                CustomizationRefs clonedFirst = MapComponentInClone(endCutsceneSrc.transform, endClone.transform, srcFirst);
                CustomizationRefs[] clonedSeats = MapComponentsInClone(endCutsceneSrc.transform, endClone.transform, srcSeats);

                if (clonedFirst != null && players.Count > 0)
                {
                    ApplyPreviewScoutCosmeticsAndBind(players[0], clonedFirst, slotKind: 0, seatIndex: 0);
                }
                BindScoutArrayInClone(players, clonedSeats, slotKind: 1);

                // 映射并换装隐藏段替身（finalCutsceneScoutRefs）
                if (finalClone != null)
                {
                    CustomizationRefs[] srcFinals = GetField<CustomizationRefs[]>(ph, FinalCutsceneScoutRefsField);
                    CustomizationRefs[] clonedFinals = MapComponentsInClone(endCutsceneFinalSrc.transform, finalClone.transform, srcFinals);
                    BindScoutArrayInClone(players, clonedFinals, slotKind: 2);
                }

                // 兜底防版本层级变动
                if (_bindings.Count == 0 && players.Count > 0)
                {
                    CustomizationRefs[] fallbackRefs = initialStageGo.GetComponentsInChildren<CustomizationRefs>(true);
                    int boundCount = 0;
                    for (int i = 0; i < fallbackRefs.Length && boundCount < players.Count; i++)
                    {
                        if (fallbackRefs[i] == null) continue;
                        fallbackRefs[i].gameObject.SetActive(true);
                        ApplyPreviewScoutCosmeticsAndBind(players[boundCount], fallbackRefs[i], startInHidden ? 2 : 1, boundCount);
                        boundCount++;
                    }
                }

                // 5) 精准设置队长（scoutmaster）显隐：兼容 scoutmaster 在 endCutscene 内或外两种层级
                GameObject srcScoutmaster = GetField<GameObject>(ph, ScoutmasterField);
                ApplyPreviewScoutmasterVisibility(ph, endCutsceneSrc, endClone, finalClone, srcScoutmaster, withScoutmaster, snap);

                // 6) 若是「队长追上来」隐藏动画，1:1 复现 PeakHandler.EndCutsceneFinal() 的环境摆件、信号弹箱与昼夜光照配置
                if (startInHidden)
                {
                    ApplyHiddenStageEnvironment(ph, endCutsceneFinalSrc, finalClone, snap, active: true);
                }

                // 7) 禁用外部屏幕相机与外部 AudioListener（将听觉监听切到过场实机相机上，海滩预览也能听清山顶风声/直升机/伴侣 TTS！）
                Camera[] liveCams = Camera.allCameras;
                for (int i = 0; i < liveCams.Length; i++)
                {
                    Camera c = liveCams[i];
                    if (c == null || !c.enabled || c.targetTexture != null) continue;
                    if (c.transform.IsChildOf(endClone.transform) || (finalClone != null && c.transform.IsChildOf(finalClone.transform)))
                        continue;
                    c.enabled = false;
                    snap.DisabledCameras.Add(c);
                }

                DisableExternalAudioListeners(snap, endClone.transform, finalClone != null ? finalClone.transform : null);

                // 8) 激活当前阶段舞台与相机
                if (startInHidden)
                {
                    endClone.SetActive(false);
                    finalClone.SetActive(true);
                }
                else
                {
                    endClone.SetActive(true);
                }

                ActivatePreviewStageCameraAndAudio(initialStageGo, snap);
                AttachMarksForActiveBindings();

                // 9) 切换宽银幕黑边与隐藏局内 HUD（退出预览时精准还原）
                if (GUIManager.instance != null)
                {
                    if (GUIManager.instance.letterboxCanvas != null)
                    {
                        snap.LetterboxGo = GUIManager.instance.letterboxCanvas.gameObject;
                        snap.LetterboxWasActive = snap.LetterboxGo.activeSelf;
                        snap.LetterboxGo.SetActive(true);
                    }
                    if (GUIManager.instance.hudCanvas != null)
                    {
                        snap.HudCanvas = GUIManager.instance.hudCanvas;
                        snap.HudWasEnabled = snap.HudCanvas.enabled;
                        snap.HudCanvas.enabled = false;
                    }
                }

                float cabinSec = 13.0f;
                try
                {
                    float raw = GetField<float>(ph, SecondsUntilEndscreenField);
                    if (raw > 2f) cabinSec = Mathf.Clamp(raw, 8f, 20f);
                }
                catch { }

                _previewLifecycleCoroutine = StartCoroutine(DebugPreviewLifecycleRoutine(cabinSec));

                string label = GetPreviewVariantLabel(variant);
                _log?.LogInfo(
                    $"[CutscenePreview] 已启动 1:1 实机过场预览：variant={variant}（{label}），forceMark={forceMarkPreview}，scouts={_bindings.Count}，cam={(_cachedCutsceneCam != null ? _cachedCutsceneCam.name : "null")}。");
                feedback = Loc.F(
                    "已启动「{0}」实机预览（Space 跳下一段/起飞，T 测小鱼说话动作，Esc 随时返回）。",
                    "Started '{0}' live preview (Space: next/takeoff, T: test fish speech & emote, Esc: exit).",
                    label);
                return true;
            }
            catch (Exception ex)
            {
                if (tempInactiveHolder != null) Destroy(tempInactiveHolder);
                _log?.LogWarning($"[CutscenePreview] 启动过场预览异常: {ex.Message}");
                _previewSnapshot = snap;
                StopDebugPreviewAndRestore();
                feedback = Loc.F("启动过场预览失败：{0}", "Failed to start cutscene preview: {0}", ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 在隐藏动画预览中，由原版 FinalCutsceneTrigger 动画事件（经 EndCutscenePatch 拦截）或用户按 Space 调用：
        /// 1:1 镜像 PeakHandler.ContinueFinalCutscene()，无缝切换至带队长登机过场！
        /// </summary>
        public void OnPreviewFinalCutsceneContinueRequested()
        {
            if (!_isDebugPreview || !_previewInHiddenPart1) return;
            if (_previewEndClone == null || _activeHandler == null)
            {
                StopDebugPreviewAndRestore();
                return;
            }

            _previewInHiddenPart1 = false;
            _previewTakeoffTriggered = false;
            _activeStageKind = CutsceneStageKind.WithScoutmasterBoarding;
            _cutsceneStartedAt = Time.unscaledTime;
            _cachedCutsceneCam = null;
            _diagLoggedForCutscene = false;

            if (_previewFinalClone != null)
            {
                _previewFinalClone.SetActive(false);
            }

            // 1:1 复原隐藏段专属开关数组（mirror PeakHandler.ContinueFinalCutscene）
            ApplyHiddenStageEnvironment(_activeHandler, null, null, _previewSnapshot, active: false);

            _previewEndClone.SetActive(true);
            ActivatePreviewStageCameraAndAudio(_previewEndClone, _previewSnapshot);
            AttachMarksForActiveBindings();

            _log?.LogInfo("[CutscenePreview] 隐藏动画第一段结束，已无缝衔接至第二段（带队长登机）。");
        }

        public void TriggerPreviewTakeoffOrAdvance()
        {
            if (!_isDebugPreview) return;
            if (_previewInHiddenPart1)
            {
                OnPreviewFinalCutsceneContinueRequested();
                return;
            }
            if (!_previewTakeoffTriggered)
            {
                _previewTakeoffTriggered = true;
                if (_previewEndAnimator != null)
                {
                    try { _previewEndAnimator.SetBool("Next", true); } catch { }
                }
                _log?.LogInfo("[CutscenePreview] 已触发原版直升机起飞尾声（endCutsceneAnimator Next=true）。");
                return;
            }
            StopDebugPreviewAndRestore();
        }

        public void StopDebugPreviewAndRestore()
        {
            if (_previewLifecycleCoroutine != null)
            {
                try { StopCoroutine(_previewLifecycleCoroutine); } catch { }
                _previewLifecycleCoroutine = null;
            }

            PreviewSnapshot snap = _previewSnapshot;
            _previewSnapshot = null;

            GameObject endClone = _previewEndClone;
            GameObject finalClone = _previewFinalClone;
            _previewEndClone = null;
            _previewFinalClone = null;
            _previewEndAnimator = null;

            _isDebugPreview = false;
            _previewForceMark = false;
            _previewInHiddenPart1 = false;
            _previewTakeoffTriggered = false;

            // 先清理挂载在克隆替身上的印记，再销毁克隆体、恢复原场景与相机/音频/昼夜状态
            EndCutsceneTracking();

            if (endClone != null)
            {
                try { Destroy(endClone); } catch { }
            }
            if (finalClone != null)
            {
                try { Destroy(finalClone); } catch { }
            }

            RestorePreviewSnapshot(snap);
            _log?.LogInfo("[CutscenePreview] 已退出实机过场预览并无损还原局内场景、相机、音频与昼夜状态。");
        }

        private void RestorePreviewSnapshot(PreviewSnapshot snap)
        {
            if (snap == null) return;
            try
            {
                if (snap.TempAddedListener != null)
                {
                    Destroy(snap.TempAddedListener);
                    snap.TempAddedListener = null;
                }

                if (snap.SavedDayNightProfile && DayNightManager.instance != null && snap.PrevDayNightProfile != null)
                {
                    try { DayNightManager.instance.BlendProfiles(snap.PrevDayNightProfile); } catch { }
                }

                for (int i = snap.SavedObjectStates.Count - 1; i >= 0; i--)
                {
                    SavedActiveState st = snap.SavedObjectStates[i];
                    if (st.Go != null) st.Go.SetActive(st.WasActive);
                }

                for (int i = 0; i < snap.DisabledCharacterRenderers.Count; i++)
                {
                    if (snap.DisabledCharacterRenderers[i] != null)
                        snap.DisabledCharacterRenderers[i].enabled = true;
                }

                for (int i = 0; i < snap.DisabledCameras.Count; i++)
                {
                    if (snap.DisabledCameras[i] != null)
                        snap.DisabledCameras[i].enabled = true;
                }

                for (int i = 0; i < snap.DisabledListeners.Count; i++)
                {
                    if (snap.DisabledListeners[i] != null)
                        snap.DisabledListeners[i].enabled = true;
                }

                if (snap.LetterboxGo != null) snap.LetterboxGo.SetActive(snap.LetterboxWasActive);
                if (snap.HudCanvas != null) snap.HudCanvas.enabled = snap.HudWasEnabled;

                Cursor.lockState = snap.CursorLock;
                Cursor.visible = snap.CursorVisible;
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[CutscenePreview] 复原场景与相机状态时遇到小异常: {ex.Message}");
            }
        }

        private IEnumerator DebugPreviewLifecycleRoutine(float cabinSeconds)
        {
            // 若以隐藏过场第一段起播，给足安全兜底超时（正常情况下由原生 FinalCutsceneTrigger 自动提前转段）
            float hiddenStart = Time.unscaledTime;
            while (_isDebugPreview && _previewInHiddenPart1)
            {
                if (Time.unscaledTime - hiddenStart >= 36f)
                {
                    OnPreviewFinalCutsceneContinueRequested();
                    break;
                }
                yield return null;
            }

            // 登机 + 机舱入座段：播满原版 secondsUntilEndscreen 后自动切入原版直升机起飞离场（Next=true）
            float boardingStart = Time.unscaledTime;
            while (_isDebugPreview && !_previewTakeoffTriggered)
            {
                if (Time.unscaledTime - boardingStart >= cabinSeconds)
                {
                    _previewTakeoffTriggered = true;
                    if (_previewEndAnimator != null)
                    {
                        try { _previewEndAnimator.SetBool("Next", true); } catch { }
                    }
                    break;
                }
                yield return null;
            }

            // 播完 9 秒直升机起飞驶向日落尾声后自动退出，期间可随时按 Esc 提前结束
            float takeoffStart = Time.unscaledTime;
            while (_isDebugPreview && Time.unscaledTime - takeoffStart < 9.5f)
            {
                yield return null;
            }

            if (_isDebugPreview)
            {
                StopDebugPreviewAndRestore();
            }
        }

        /// <summary>
        /// 解析本地玩家在当前过场实机镜头中的 3D 躯干参考系（绝不锁死头部），
        /// 交给 CompanionController 按正常局内的身侧偏移、平滑阻尼伴飞、避障与自由动作来自然驱动小鱼。
        /// </summary>
        public bool TryResolveLocalScoutAnchor(
            Character local,
            bool mergedWithPlayer,
            out bool showCompanion,
            out CutsceneScoutAnchor anchor)
        {
            showCompanion = false;
            anchor = default;

            if (!_isCutsceneActive || local == null) return false;
            if (!IsAnyCutsceneObjectActive())
            {
                if (!_isDebugPreview && Time.unscaledTime - _cutsceneStartedAt > 1.0f) EndCutsceneTracking();
                return false;
            }

            Camera cutsceneCam = ResolveCutsceneCamera();

            // 若伴侣当前正处于牺牲融合态且尚未在篝火重聚：过场中不现身实体，但手臂印记仍完整保留在替身上
            if (mergedWithPlayer)
            {
                showCompanion = false;
                anchor.CutsceneCam = cutsceneCam;
                return true;
            }

            if (!_bindings.TryGetValue(-1, out CutsceneCharacterBinding binding))
            {
                foreach (var kv in _bindings)
                {
                    if (kv.Value != null && kv.Value.IsLocal) { binding = kv.Value; break; }
                }
            }

            if (binding == null)
            {
                showCompanion = false;
                anchor.CutsceneCam = cutsceneCam;
                return true;
            }

            showCompanion = TryBuildBindingAnchor(binding, cutsceneCam, out anchor);
            return true;
        }

        public bool TryComputeRemoteCompanionPose(
            int actorNumber,
            float dt,
            out Vector3 position,
            out Quaternion rotation,
            out string expression,
            float companionBottomBelowPivot = 0.13f)
        {
            position = Vector3.zero;
            rotation = Quaternion.identity;
            expression = "neutral";

            if (!_isCutsceneActive || !IsAnyCutsceneObjectActive()) return false;
            if (!_bindings.TryGetValue(actorNumber, out CutsceneCharacterBinding binding) || binding == null)
                return false;

            Camera cam = ResolveCutsceneCamera();
            if (!TryBuildBindingAnchor(binding, cam, out CutsceneScoutAnchor anchor))
                return false;

            float sideSign = (anchor.SeatIndex % 2 == 0) ? 1f : -1f;
            float sideDist = anchor.IsCabinSeat ? 0.56f : 0.78f;
            float upDist = anchor.IsCabinSeat ? 0.22f : 0.30f;
            float fwdDist = anchor.IsCabinSeat ? 0.18f : 0.22f;
            float elapsed = Mathf.Max(0f, Time.unscaledTime - _cutsceneStartedAt);
            float bob = Mathf.Sin(elapsed * 2.4f + anchor.SeatIndex * 1.3f) * 0.045f;

            position = anchor.BodyCenter
                + anchor.WorldRight * (sideDist * sideSign)
                + anchor.WorldForward * fwdDist
                + Vector3.up * (upDist + bob);

            Vector3 lookDir = anchor.WorldForward;
            if (cam != null)
            {
                Vector3 toCam = Vector3.ProjectOnPlane(cam.transform.position - position, Vector3.up);
                if (toCam.sqrMagnitude > 0.001f)
                    lookDir = Vector3.Slerp(anchor.WorldForward, toCam.normalized, 0.35f);
            }
            rotation = lookDir.sqrMagnitude > 0.001f
                ? Quaternion.LookRotation(lookDir.normalized, Vector3.up)
                : Quaternion.identity;
            return true;
        }

        private bool TryBuildBindingAnchor(
            CutsceneCharacterBinding binding,
            Camera cutsceneCam,
            out CutsceneScoutAnchor anchor)
        {
            anchor = default;

            SelectBestVisibleCutsceneScout(
                binding,
                cutsceneCam,
                out CustomizationRefs activeRef,
                out Transform torsoBone,
                out int shotKind,
                out bool scoutVisibleInCam);

            if (activeRef == null && torsoBone == null) return false;
            if (!TryResolveScoutBodyFrame(activeRef, torsoBone, out Vector3 bodyCenter, out Vector3 worldFwd, out Vector3 worldRight))
                return false;

            binding.LastSelectedRef = activeRef;
            anchor = new CutsceneScoutAnchor
            {
                ActiveRef = activeRef,
                BodyCenter = bodyCenter,
                WorldForward = worldFwd,
                WorldRight = worldRight,
                IsCabinSeat = shotKind == 1,
                IsHiddenChase = shotKind == 2,
                ScoutVisibleInCam = scoutVisibleInCam,
                SeatIndex = binding.SeatIndex,
                CutsceneCam = cutsceneCam
            };

            float elapsed = Mathf.Max(0f, Time.unscaledTime - _cutsceneStartedAt);
            if (!_diagLoggedForCutscene && binding.IsLocal && elapsed > 0.35f)
            {
                _diagLoggedForCutscene = true;
                string camStr = cutsceneCam != null ? $"{cutsceneCam.name}@{cutsceneCam.transform.position:F2}" : "null";
                _log?.LogInfo($"[CutsceneDiag] stage={_activeStageKind}, shotKind={shotKind}, visible={scoutVisibleInCam}, bodyCenter={bodyCenter:F2}, fwd={worldFwd:F2}, cam={camStr}");
            }

            return true;
        }

        // shotKind: 0 = BoardingRef, 1 = SeatRef, 2 = FinalRef
        private static void SelectBestVisibleCutsceneScout(
            CutsceneCharacterBinding binding,
            Camera cutsceneCam,
            out CustomizationRefs chosenRef,
            out Transform chosenTorso,
            out int shotKind,
            out bool chosenVisibleInCam)
        {
            chosenRef = null;
            chosenTorso = null;
            shotKind = 1;
            chosenVisibleInCam = false;

            float bestScore = float.PositiveInfinity;
            EvaluateScoutCandidate(binding.FinalRef, binding.FinalTorso, 2, binding.LastSelectedRef, cutsceneCam, ref chosenRef, ref chosenTorso, ref shotKind, ref chosenVisibleInCam, ref bestScore);
            EvaluateScoutCandidate(binding.SeatRef, binding.SeatTorso, 1, binding.LastSelectedRef, cutsceneCam, ref chosenRef, ref chosenTorso, ref shotKind, ref chosenVisibleInCam, ref bestScore);
            EvaluateScoutCandidate(binding.BoardingRef, binding.BoardingTorso, 0, binding.LastSelectedRef, cutsceneCam, ref chosenRef, ref chosenTorso, ref shotKind, ref chosenVisibleInCam, ref bestScore);

            if (chosenRef == null)
            {
                if (binding.FinalRef != null && binding.FinalRef.gameObject.activeInHierarchy)
                {
                    chosenRef = binding.FinalRef; chosenTorso = binding.FinalTorso; shotKind = 2;
                }
                else if (binding.SeatRef != null && binding.SeatRef.gameObject.activeInHierarchy)
                {
                    chosenRef = binding.SeatRef; chosenTorso = binding.SeatTorso; shotKind = 1;
                }
                else if (binding.BoardingRef != null && binding.BoardingRef.gameObject.activeInHierarchy)
                {
                    chosenRef = binding.BoardingRef; chosenTorso = binding.BoardingTorso; shotKind = 0;
                }
            }
        }

        private static void EvaluateScoutCandidate(
            CustomizationRefs scoutRef,
            Transform torsoTf,
            int candKind,
            CustomizationRefs prevSelected,
            Camera cam,
            ref CustomizationRefs bestRef,
            ref Transform bestTorso,
            ref int bestKind,
            ref bool bestVisible,
            ref float bestScore)
        {
            if (scoutRef == null || !scoutRef.gameObject.activeInHierarchy) return;
            if (scoutRef.mainRenderer != null && !scoutRef.mainRenderer.enabled) return;

            Vector3 probePos = torsoTf != null
                ? torsoTf.position
                : (scoutRef.mainRenderer != null ? scoutRef.mainRenderer.bounds.center : scoutRef.transform.position);

            bool inView = true;
            float score = candKind == 0 ? 1.0f : 0.9f;
            if (cam != null)
            {
                Vector3 vp = cam.WorldToViewportPoint(probePos);
                bool inFront = vp.z > 0.25f && vp.z < 75f;
                inView = inFront && vp.x >= -0.06f && vp.x <= 1.06f && vp.y >= -0.06f && vp.y <= 1.06f;
                if (!inView)
                {
                    score = 100f + Mathf.Abs(vp.x - 0.5f) + Mathf.Abs(vp.y - 0.5f);
                }
                else
                {
                    float dx = vp.x - 0.5f;
                    float dy = vp.y - 0.5f;
                    score = (dx * dx + dy * dy) + (vp.z * 0.012f);
                    // 滞回偏置：已在镜头内稳定选中的替身给予轻微加权，杜绝临界帧在两个替身间来回抖切
                    if (ReferenceEquals(scoutRef, prevSelected))
                    {
                        score -= 0.14f;
                    }
                }
            }

            if (score < bestScore)
            {
                bestScore = score;
                bestRef = scoutRef;
                bestTorso = torsoTf;
                bestKind = candKind;
                bestVisible = inView;
            }
        }

        private static bool TryResolveScoutBodyFrame(
            CustomizationRefs scoutRef,
            Transform torsoBone,
            out Vector3 bodyCenter,
            out Vector3 worldFwd,
            out Vector3 worldRight)
        {
            bodyCenter = Vector3.zero;
            worldFwd = Vector3.forward;
            worldRight = Vector3.right;

            if (scoutRef == null && torsoBone == null) return false;

            // 1) 锚定在角色真实躯干/胸口中心（绝不追踪头冠/帽子包围盒顶，角色点头挥手时伴侣不会跟着乱甩）
            if (torsoBone != null && (scoutRef == null || torsoBone != scoutRef.transform))
            {
                bodyCenter = torsoBone.position;
            }
            else if (scoutRef != null && scoutRef.mainRenderer != null && scoutRef.mainRenderer.enabled && scoutRef.mainRenderer.gameObject.activeInHierarchy)
            {
                bodyCenter = scoutRef.mainRenderer.bounds.center;
            }
            else if (scoutRef != null)
            {
                bodyCenter = scoutRef.transform.position + Vector3.up * 0.85f;
            }
            else
            {
                bodyCenter = torsoBone.position;
            }

            // 2) 以真实世界水平面（Vector3.up）构造前向与右向，完全不受过场相机倾斜或旋转干扰！
            Vector3 rawFwd = Vector3.zero;
            if (scoutRef != null)
            {
                rawFwd = Vector3.ProjectOnPlane(scoutRef.transform.forward, Vector3.up);
            }
            if (rawFwd.sqrMagnitude < 0.001f && torsoBone != null)
            {
                rawFwd = Vector3.ProjectOnPlane(torsoBone.forward, Vector3.up);
            }
            if (rawFwd.sqrMagnitude < 0.001f)
            {
                rawFwd = Vector3.forward;
            }

            worldFwd = rawFwd.normalized;
            worldRight = Vector3.Cross(Vector3.up, worldFwd);
            if (worldRight.sqrMagnitude < 0.001f) worldRight = Vector3.right;
            else worldRight.Normalize();
            return true;
        }

        private void Update()
        {
            if (!_isCutsceneActive) return;

            if (_isDebugPreview)
            {
                if (InputKeyHelper.GetKeyDown(KeyCode.Escape) || InputKeyHelper.GetKeyDown(KeyCode.Backspace))
                {
                    StopDebugPreviewAndRestore();
                    return;
                }
                if (InputKeyHelper.GetKeyDown(KeyCode.Space))
                {
                    TriggerPreviewTakeoffOrAdvance();
                    return;
                }
                if (InputKeyHelper.GetKeyDown(KeyCode.T))
                {
                    _companion?.TriggerCutsceneLiveTest(_activeStageKind);
                }
            }

            float dt = Mathf.Clamp(Time.deltaTime, 0.0001f, 0.1f);
            Camera activeCam = ResolveCutsceneCamera();
            foreach (var kv in _bindings)
            {
                CutsceneCharacterBinding b = kv.Value;
                if (b == null) continue;
                for (int i = 0; i < b.Marks.Count; i++)
                {
                    b.Marks[i]?.TickCutscene(dt, activeCam);
                }
            }

            if (!_isDebugPreview && Time.unscaledTime - _cutsceneStartedAt > 2.0f && !IsAnyCutsceneObjectActive())
            {
                EndCutsceneTracking();
            }
        }

        private void OnGUI()
        {
            if (!_isDebugPreview) return;

            if (_previewBannerStyle == null)
            {
                _previewBannerBg = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _previewBannerBg.SetPixel(0, 0, new Color(0.08f, 0.12f, 0.17f, 0.84f));
                _previewBannerBg.Apply();

                _previewBannerStyle = new GUIStyle(GUI.skin.box)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = 13,
                    fontStyle = FontStyle.Bold,
                    padding = new RectOffset(14, 14, 6, 6)
                };
                _previewBannerStyle.normal.textColor = new Color(1f, 0.94f, 0.72f, 1f);
                _previewBannerStyle.normal.background = _previewBannerBg;
            }

            string stageText = _previewInHiddenPart1
                ? Loc.T("队长追上来（隐藏段）", "Scoutmaster Chase (Part 1)")
                : (_previewTakeoffTriggered
                    ? Loc.T("直升机起飞离场", "Helicopter Takeoff")
                    : GetPreviewVariantLabel(_previewVariant));
            string spaceHint = _previewInHiddenPart1
                ? Loc.T("Space 切带队长登机", "Space: Boarding")
                : (_previewTakeoffTriggered
                    ? Loc.T("Space 结束", "Space: Finish")
                    : Loc.T("Space 触发起飞", "Space: Takeoff"));

            string text = Loc.F(
                "实机预览：{0}（无结算） | {1} | T 测小鱼说话动作 | Esc 退出",
                "Live Preview: {0} (No Settlement) | {1} | T: Test Speech/Emote | Esc: Exit",
                stageText,
                spaceHint);
            float width = Mathf.Min(Screen.width - 36f, 700f);
            GUI.Box(new Rect((Screen.width - width) * 0.5f, 16f, width, 34f), text, _previewBannerStyle);
        }

        private bool IsAnyCutsceneObjectActive()
        {
            if (_isDebugPreview)
            {
                return (_previewEndClone != null && _previewEndClone.activeInHierarchy) ||
                       (_previewFinalClone != null && _previewFinalClone.activeInHierarchy);
            }
            if (_activeHandler == null) return false;
            GameObject c1 = GetField<GameObject>(_activeHandler, EndCutsceneField);
            GameObject c2 = GetField<GameObject>(_activeHandler, EndCutsceneFinalField);
            return (c1 != null && c1.activeInHierarchy) || (c2 != null && c2.activeInHierarchy);
        }

        private Camera ResolveCutsceneCamera()
        {
            // 始终实时挑选激活舞台内 depth 最高的可用屏幕相机，避免多机位切换时卡死在首台缓存相机！
            GameObject activeRoot = ResolveActiveCutsceneStageRoot();
            if (activeRoot != null)
            {
                Camera bestInStage = FindBestCameraInHierarchy(activeRoot, includeInactive: false);
                if (bestInStage != null)
                {
                    _cachedCutsceneCam = bestInStage;
                    return bestInStage;
                }
            }

            // 兜底：从全场景已激活屏幕相机中选 depth 最高的相机
            Camera[] all = Camera.allCameras;
            Camera bestGlobal = null;
            float bestDepth = float.NegativeInfinity;
            for (int i = 0; i < all.Length; i++)
            {
                Camera c = all[i];
                if (c == null || !c.enabled || c.targetTexture != null || !c.gameObject.activeInHierarchy) continue;
                if (c.depth >= bestDepth)
                {
                    bestDepth = c.depth;
                    bestGlobal = c;
                }
            }
            if (bestGlobal != null)
            {
                _cachedCutsceneCam = bestGlobal;
                return bestGlobal;
            }

            if (_cachedCutsceneCam != null && _cachedCutsceneCam.enabled && _cachedCutsceneCam.gameObject.activeInHierarchy)
                return _cachedCutsceneCam;

            return Camera.main;
        }

        private GameObject ResolveActiveCutsceneStageRoot()
        {
            if (_isDebugPreview)
            {
                if (_previewFinalClone != null && _previewFinalClone.activeInHierarchy) return _previewFinalClone;
                if (_previewEndClone != null && _previewEndClone.activeInHierarchy) return _previewEndClone;
                return null;
            }
            if (_activeHandler == null) return null;
            GameObject c2 = GetField<GameObject>(_activeHandler, EndCutsceneFinalField);
            if (c2 != null && c2.activeInHierarchy) return c2;
            GameObject c1 = GetField<GameObject>(_activeHandler, EndCutsceneField);
            if (c1 != null && c1.activeInHierarchy) return c1;
            return null;
        }

        private void ActivatePeakBackdropSafely(PreviewSnapshot snap)
        {
            try
            {
                if (!MapHandler.Exists || MapHandler.Instance == null || MapHandler.Instance.segments == null)
                    return;

                var segs = MapHandler.Instance.segments;
                // 对齐 PeakHandler.PrepareEndCutscene(): segments[3].segmentParent.transform.parent
                if (segs.Length > 3 && segs[3] != null && segs[3].segmentParent != null && segs[3].segmentParent.transform.parent != null)
                {
                    GameObject mapRoot = segs[3].segmentParent.transform.parent.gameObject;
                    snap.RecordActiveStateOnce(mapRoot);
                    if (!mapRoot.activeSelf) mapRoot.SetActive(true);
                }
                // 对齐 MapHandler.ForceEnablePeak(): segments[4].segmentParent
                if (segs.Length > 4 && segs[4] != null && segs[4].segmentParent != null)
                {
                    GameObject peakSeg = segs[4].segmentParent;
                    snap.RecordActiveStateOnce(peakSeg);
                    if (!peakSeg.activeSelf) peakSeg.SetActive(true);
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[CutscenePreview] 激活山顶背景分段跳过小异常: {ex.Message}");
            }
        }

        private static GameObject CloneCutsceneHierarchy(GameObject src, Transform inactiveParent, string cloneName, bool keepFinalTrigger)
        {
            GameObject clone = Instantiate(src, src.transform.position, src.transform.rotation, inactiveParent);
            clone.name = cloneName;
            clone.SetActive(false);

            if (!keepFinalTrigger)
            {
                foreach (Peak.FinalCutsceneTrigger trig in clone.GetComponentsInChildren<Peak.FinalCutsceneTrigger>(true))
                {
                    if (trig != null) Destroy(trig);
                }
            }
            foreach (AnimatedMouth mouth in clone.GetComponentsInChildren<AnimatedMouth>(true))
            {
                if (mouth != null) mouth.enabled = false;
            }
            return clone;
        }

        private static void AttachCloneToOriginalParent(GameObject clone, GameObject src)
        {
            if (clone == null || src == null) return;
            clone.transform.SetParent(src.transform.parent, false);
            clone.transform.localPosition = src.transform.localPosition;
            clone.transform.localRotation = src.transform.localRotation;
            clone.transform.localScale = src.transform.localScale;
        }

        private static void ApplyAloneFlag(GameObject root, bool isAlone)
        {
            if (root == null) return;
            EndCutsceneScoutHelper[] anims = root.GetComponentsInChildren<EndCutsceneScoutHelper>(true);
            for (int i = 0; i < anims.Length; i++)
            {
                if (anims[i] != null) anims[i].alone = isAlone;
            }
        }

        private void BindScoutArrayInClone(List<Character> players, CustomizationRefs[] clonedRefs, int slotKind)
        {
            if (clonedRefs == null) return;
            for (int i = 0; i < clonedRefs.Length; i++)
            {
                CustomizationRefs r = clonedRefs[i];
                if (r == null) continue;
                if (i < players.Count)
                {
                    r.gameObject.SetActive(true);
                    ApplyPreviewScoutCosmeticsAndBind(players[i], r, slotKind, seatIndex: i);
                }
                else
                {
                    r.gameObject.SetActive(false);
                }
            }
        }

        private void ApplyPreviewScoutmasterVisibility(
            PeakHandler ph,
            GameObject endSrc,
            GameObject endClone,
            GameObject finalClone,
            GameObject srcScoutmaster,
            bool showScoutmaster,
            PreviewSnapshot snap)
        {
            if (srcScoutmaster == null) return;

            bool mappedInsideClone = false;
            GameObject endSm = MapGameObjectInClone(endSrc.transform, endClone.transform, srcScoutmaster);
            if (endSm != null)
            {
                endSm.SetActive(showScoutmaster);
                mappedInsideClone = true;
            }

            if (finalClone != null)
            {
                GameObject finalSrc = GetField<GameObject>(ph, EndCutsceneFinalField);
                if (finalSrc != null)
                {
                    GameObject finalSm = MapGameObjectInClone(finalSrc.transform, finalClone.transform, srcScoutmaster);
                    if (finalSm != null)
                    {
                        finalSm.SetActive(showScoutmaster);
                        mappedInsideClone = true;
                    }
                }
            }

            // 若 scoutmaster 是与 endCutscene 平级的兄弟节点（挂在 PeakHandler 下），记录原状态并在预览期间切换
            if (!mappedInsideClone)
            {
                snap.RecordActiveStateOnce(srcScoutmaster);
                srcScoutmaster.SetActive(showScoutmaster);
            }
        }

        private void ApplyHiddenStageEnvironment(
            PeakHandler ph,
            GameObject finalSrc,
            GameObject finalClone,
            PreviewSnapshot snap,
            bool active)
        {
            if (ph == null || snap == null) return;
            try
            {
                if (active)
                {
                    GameObject finalSpecial = GetField<GameObject>(ph, EndCutsceneFinalSpecialDayField);
                    if (finalSpecial != null)
                    {
                        snap.RecordActiveStateOnce(finalSpecial);
                        finalSpecial.SetActive(true);
                    }
                    GameObject normalSpecial = GetField<GameObject>(ph, NormalSpecialDayField);
                    if (normalSpecial != null)
                    {
                        snap.RecordActiveStateOnce(normalSpecial);
                        normalSpecial.SetActive(false);
                    }

                    DayNightProfile targetProfile = GetField<DayNightProfile>(ph, FinalDayNightProfileField);
                    if (DayNightManager.instance != null && targetProfile != null)
                    {
                        if (!snap.SavedDayNightProfile)
                        {
                            snap.PrevDayNightProfile = DayNightManager.instance.currentProfile;
                            snap.SavedDayNightProfile = true;
                        }
                        DayNightManager.instance.BlendProfiles(targetProfile);
                    }

                    bool hideFlare = Ascents.currentAscent >= 4;
                    Animator srcFinalAnim = GetField<Animator>(ph, FinalCutsceneAnimField);
                    Animator clonedFinalAnim = (finalSrc != null && finalClone != null)
                        ? MapComponentInClone(finalSrc.transform, finalClone.transform, srcFinalAnim)
                        : null;
                    if (clonedFinalAnim == null && finalClone != null)
                        clonedFinalAnim = finalClone.GetComponentInChildren<Animator>(true);
                    if (clonedFinalAnim != null)
                    {
                        try { clonedFinalAnim.SetBool("HideFlare", hideFlare); } catch { }
                    }

                    GameObject flareBox = GetField<GameObject>(ph, FlareBoxField);
                    if (flareBox != null)
                    {
                        GameObject clonedFlare = (finalSrc != null && finalClone != null)
                            ? MapGameObjectInClone(finalSrc.transform, finalClone.transform, flareBox)
                            : null;
                        if (clonedFlare != null)
                        {
                            clonedFlare.SetActive(!hideFlare);
                        }
                        else
                        {
                            snap.RecordActiveStateOnce(flareBox);
                            flareBox.SetActive(!hideFlare);
                        }
                    }
                }

                GameObject[] enableArr = GetField<GameObject[]>(ph, EnableOnFinalField);
                if (enableArr != null)
                {
                    for (int i = 0; i < enableArr.Length; i++)
                    {
                        GameObject go = enableArr[i];
                        if (go == null) continue;
                        snap.RecordActiveStateOnce(go);
                        go.SetActive(active);
                    }
                }

                GameObject[] disableArr = GetField<GameObject[]>(ph, DisableOnFinalField);
                if (disableArr != null)
                {
                    for (int i = 0; i < disableArr.Length; i++)
                    {
                        GameObject go = disableArr[i];
                        if (go == null) continue;
                        snap.RecordActiveStateOnce(go);
                        go.SetActive(!active);
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[CutscenePreview] 应用隐藏结局环境参数时跳过小异常: {ex.Message}");
            }
        }

        private void DisableExternalAudioListeners(PreviewSnapshot snap, Transform excludeA, Transform excludeB)
        {
            if (snap == null) return;
            try
            {
                AudioListener[] allListeners = FindObjectsByType<AudioListener>(FindObjectsSortMode.None);
                for (int i = 0; i < allListeners.Length; i++)
                {
                    AudioListener al = allListeners[i];
                    if (al == null || !al.enabled) continue;
                    if (excludeA != null && al.transform.IsChildOf(excludeA)) continue;
                    if (excludeB != null && al.transform.IsChildOf(excludeB)) continue;
                    al.enabled = false;
                    snap.DisabledListeners.Add(al);
                }
            }
            catch { }
        }

        private void ActivatePreviewStageCameraAndAudio(GameObject stageRoot, PreviewSnapshot snap)
        {
            if (stageRoot == null) return;
            Camera stageCam = FindBestCameraInHierarchy(stageRoot, includeInactive: true);
            if (stageCam != null)
            {
                stageCam.gameObject.SetActive(true);
                stageCam.enabled = true;
                if (stageCam.depth < 50f) stageCam.depth = 50f;
                _cachedCutsceneCam = stageCam;
                _diagLoggedForCutscene = false;

                // 确保当前激活舞台有且仅有 1 个位于过场相机处的 AudioListener
                if (snap != null && snap.TempAddedListener != null)
                {
                    Destroy(snap.TempAddedListener);
                    snap.TempAddedListener = null;
                }

                AudioListener[] stageListeners = stageRoot.GetComponentsInChildren<AudioListener>(true);
                bool hasActiveStageListener = false;
                for (int i = 0; i < stageListeners.Length; i++)
                {
                    AudioListener al = stageListeners[i];
                    if (al == null) continue;
                    if (!hasActiveStageListener && al.gameObject.activeInHierarchy)
                    {
                        al.enabled = true;
                        hasActiveStageListener = true;
                    }
                    else
                    {
                        al.enabled = false;
                    }
                }

                if (!hasActiveStageListener && snap != null)
                {
                    snap.TempAddedListener = stageCam.gameObject.AddComponent<AudioListener>();
                }
            }
        }

        public static string GetPreviewVariantLabel(CutscenePreviewVariant variant)
        {
            switch (variant)
            {
                case CutscenePreviewVariant.NormalWithScoutmaster:
                    return Loc.T("带队长结局（登机）", "With Scoutmaster");
                case CutscenePreviewVariant.HiddenScoutmasterChase:
                    return Loc.T("队长追上来（隐藏）", "Scoutmaster Chase");
                default:
                    return Loc.T("普通结局（无队长）", "Normal (No Scoutmaster)");
            }
        }

        // slotKind: 0 = BoardingRef, 1 = SeatRef, 2 = FinalRef
        private void ApplyPreviewScoutCosmeticsAndBind(Character ch, CustomizationRefs scoutRef, int slotKind, int seatIndex)
        {
            if (ch == null || scoutRef == null) return;
            try
            {
                if (ch.refs != null && ch.refs.customization != null)
                {
                    ch.refs.customization.SetCustomizationForRef(scoutRef);
                }
                if (ch.data != null && ch.data.isSkeleton)
                {
                    scoutRef.SetSkeleton(true, false);
                }
                if (scoutRef.sashRenderer != null)
                {
                    BadgeUnlocker.SetBadges(ch, scoutRef.sashRenderer);
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[CutscenePreview] 替身换装跳过小异常: {ex.Message}");
            }

            int actorKey = GetActorKey(ch);
            if (!_bindings.TryGetValue(actorKey, out CutsceneCharacterBinding binding))
            {
                binding = new CutsceneCharacterBinding
                {
                    ActorKey = actorKey,
                    IsLocal = ch.IsLocal,
                    SeatIndex = seatIndex,
                    CharacterRef = ch
                };
                _bindings[actorKey] = binding;
            }
            else if (binding.CharacterRef == null)
            {
                binding.CharacterRef = ch;
            }

            Transform torsoTf = ResolveScoutTorsoTransform(scoutRef);
            if (slotKind == 0)
            {
                binding.BoardingRef = scoutRef;
                binding.BoardingTorso = torsoTf;
            }
            else if (slotKind == 2)
            {
                binding.FinalRef = scoutRef;
                binding.FinalTorso = torsoTf;
                binding.SeatIndex = seatIndex;
            }
            else
            {
                binding.SeatRef = scoutRef;
                binding.SeatTorso = torsoTf;
                binding.SeatIndex = seatIndex;
            }
        }

        /// <summary>
        /// 防御过场相机剔除小鱼图层：逐个检查 visualRoot 下所有激活渲染器，
        /// 只要有任意渲染器不在 cutsceneCam.cullingMask 内，即统一切至过场相机可见层（优先 Default=0）。
        /// </summary>
        public static void EnsureVisibleToCutsceneCamera(Transform visualRoot, Camera cutsceneCam, ManualLogSource log = null)
        {
            if (visualRoot == null || cutsceneCam == null) return;
            int mask = cutsceneCam.cullingMask;
            if (mask == 0) return;

            bool anyHidden = false;
            int hiddenLayer = -1;
            Renderer[] rends = visualRoot.GetComponentsInChildren<Renderer>(false);
            for (int i = 0; i < rends.Length; i++)
            {
                Renderer r = rends[i];
                if (r == null || !r.enabled) continue;
                int layer = r.gameObject.layer;
                if ((mask & (1 << layer)) == 0)
                {
                    anyHidden = true;
                    hiddenLayer = layer;
                    break;
                }
            }

            if (!anyHidden)
            {
                int rootLayer = visualRoot.gameObject.layer;
                if ((mask & (1 << rootLayer)) != 0) return;
                hiddenLayer = rootLayer;
            }

            int targetLayer = (mask & 1) != 0 ? 0 : -1;
            if (targetLayer < 0)
            {
                for (int bit = 0; bit < 32; bit++)
                {
                    if ((mask & (1 << bit)) != 0)
                    {
                        targetLayer = bit;
                        break;
                    }
                }
            }
            if (targetLayer < 0) return;

            SetLayerRecursive(visualRoot, targetLayer);
            log?.LogInfo($"[Cutscene] 过场相机「{cutsceneCam.name}」剔除了图层 {hiddenLayer}（mask=0x{mask:X}），已自动切至可见图层 {targetLayer}。");
        }

        private static void SetLayerRecursive(Transform root, int layer)
        {
            if (root == null) return;
            root.gameObject.layer = layer;
            int count = root.childCount;
            for (int i = 0; i < count; i++)
            {
                SetLayerRecursive(root.GetChild(i), layer);
            }
        }

        private void AttachMarksForActiveBindings()
        {
            bool isFinalStageActive = _isDebugPreview
                ? _previewInHiddenPart1
                : (_activeHandler != null &&
                   GetField<GameObject>(_activeHandler, EndCutsceneFinalField) is GameObject c2 &&
                   c2.activeInHierarchy);

            foreach (var kv in _bindings)
            {
                CutsceneCharacterBinding b = kv.Value;
                if (b == null) continue;

                for (int i = 0; i < b.Marks.Count; i++)
                {
                    b.Marks[i]?.Dispose();
                }
                b.Marks.Clear();

                if (b.CharacterRef == null) continue;
                if (!TryResolveMarkForCharacter(b.CharacterRef, out bool isMergedPhase, out Color markColor)) continue;

                if (isFinalStageActive)
                {
                    TryAttachCutsceneMark(b, b.FinalRef, isMergedPhase, markColor);
                }
                else
                {
                    TryAttachCutsceneMark(b, b.BoardingRef, isMergedPhase, markColor);
                    TryAttachCutsceneMark(b, b.SeatRef, isMergedPhase, markColor);
                }
            }
        }

        private static void TryAttachCutsceneMark(CutsceneCharacterBinding b, CustomizationRefs scoutRef, bool isMergedPhase, Color markColor)
        {
            if (b == null || scoutRef == null) return;
            var mark = new SacrificeMarkVisual(isLocalPlayer: false);
            mark.SetCutsceneTarget(scoutRef, active: true, isMergedPhase: isMergedPhase, companionColor: markColor);
            b.Marks.Add(mark);
        }

        private static List<Character> CollectPreviewCharacters(Character local)
        {
            var result = new List<Character>();
            if (local != null) result.Add(local);
            if (Character.AllCharacters != null)
            {
                for (int i = 0; i < Character.AllCharacters.Count; i++)
                {
                    Character c = Character.AllCharacters[i];
                    if (c == null || c == local || c.isBot || c.isScoutmaster) continue;
                    result.Add(c);
                }
            }
            return result;
        }

        private static Camera FindBestCameraInHierarchy(GameObject root, bool includeInactive)
        {
            if (root == null) return null;
            Camera[] cams = root.GetComponentsInChildren<Camera>(includeInactive);
            Camera bestActive = null;
            float bestActiveDepth = float.NegativeInfinity;
            Camera bestAny = null;
            float bestAnyDepth = float.NegativeInfinity;
            Camera fallback = null;

            for (int i = 0; i < cams.Length; i++)
            {
                Camera c = cams[i];
                if (c == null) continue;
                if (c.targetTexture == null)
                {
                    if (c.enabled && c.gameObject.activeInHierarchy && c.depth >= bestActiveDepth)
                    {
                        bestActiveDepth = c.depth;
                        bestActive = c;
                    }
                    if (c.depth >= bestAnyDepth)
                    {
                        bestAnyDepth = c.depth;
                        bestAny = c;
                    }
                }
                else if (fallback == null)
                {
                    fallback = c;
                }
            }
            return bestActive ?? (includeInactive ? (bestAny ?? fallback) : null);
        }

        private static GameObject MapGameObjectInClone(Transform srcRoot, Transform cloneRoot, GameObject srcGo)
        {
            if (srcRoot == null || cloneRoot == null || srcGo == null) return null;
            if (!TryGetRelativePath(srcRoot, srcGo.transform, out string relPath)) return null;
            Transform targetTf = string.IsNullOrEmpty(relPath) ? cloneRoot : cloneRoot.Find(relPath);
            return targetTf != null ? targetTf.gameObject : null;
        }

        private static T MapComponentInClone<T>(Transform srcRoot, Transform cloneRoot, T srcComp) where T : Component
        {
            if (srcRoot == null || cloneRoot == null || srcComp == null) return null;
            if (!TryGetRelativePath(srcRoot, srcComp.transform, out string relPath)) return null;
            Transform targetTf = string.IsNullOrEmpty(relPath) ? cloneRoot : cloneRoot.Find(relPath);
            return targetTf != null ? targetTf.GetComponent<T>() : null;
        }

        private static T[] MapComponentsInClone<T>(Transform srcRoot, Transform cloneRoot, T[] srcArr) where T : Component
        {
            if (srcArr == null || srcArr.Length == 0) return Array.Empty<T>();
            T[] mapped = new T[srcArr.Length];
            for (int i = 0; i < srcArr.Length; i++)
            {
                mapped[i] = MapComponentInClone(srcRoot, cloneRoot, srcArr[i]);
            }
            return mapped;
        }

        private static bool TryGetRelativePath(Transform root, Transform target, out string path)
        {
            path = null;
            if (root == null || target == null) return false;
            if (target == root)
            {
                path = string.Empty;
                return true;
            }
            var parts = new List<string>();
            Transform cur = target;
            while (cur != null && cur != root)
            {
                parts.Add(cur.name);
                cur = cur.parent;
            }
            if (cur != root) return false;
            parts.Reverse();
            path = string.Join("/", parts);
            return true;
        }

        private bool TryResolveMarkForCharacter(Character ch, out bool isMergedPhase, out Color color)
        {
            isMergedPhase = false;
            color = _companion != null ? _companion.CurrentBaseColor : new Color(0.42f, 0.80f, 0.96f, 1f);

            if (ch.IsLocal)
            {
                CompanionRescueDirector rd = _companion != null ? _companion.RescueDirector : null;
                if (rd != null && rd.HasActiveSacrificeMark)
                {
                    isMergedPhase = rd.SacrificeMarkIsMergedPhase;
                    return true;
                }
                if (_isDebugPreview && _previewForceMark)
                {
                    isMergedPhase = rd != null && rd.DebugMarkPreviewMode == 1;
                    return true;
                }
                return false;
            }

            if (ch.photonView != null && PhotonSync.Instance != null)
            {
                return PhotonSync.Instance.TryGetRemoteSacrificeMark(ch.photonView.OwnerActorNr, out isMergedPhase, out color);
            }
            return false;
        }

        private static Transform ResolveScoutTorsoTransform(CustomizationRefs scoutRef)
        {
            if (scoutRef == null) return null;

            SkinnedMeshRenderer smr = scoutRef.mainRenderer ?? scoutRef.GetComponentInChildren<SkinnedMeshRenderer>(true);
            if (smr != null && smr.bones != null)
            {
                Transform spineFallback = null;
                Transform hipFallback = null;
                for (int i = 0; i < smr.bones.Length; i++)
                {
                    Transform b = smr.bones[i];
                    if (b == null) continue;
                    string n = b.name.ToLowerInvariant();
                    if (n.Contains("chest") || n.Contains("torso") || n.Contains("upperbody"))
                        return b;
                    if (spineFallback == null && n.Contains("spine"))
                        spineFallback = b;
                    if (hipFallback == null && (n.Contains("hip") || n.Contains("pelvis")))
                        hipFallback = b;
                }
                if (spineFallback != null) return spineFallback;
                if (hipFallback != null) return hipFallback;
            }
            return scoutRef.transform;
        }

        private static PeakHandler FindScenePeakHandler()
        {
            PeakHandler[] all = Resources.FindObjectsOfTypeAll<PeakHandler>();
            for (int i = 0; i < all.Length; i++)
            {
                PeakHandler ph = all[i];
                if (ph != null && ph.gameObject != null && ph.gameObject.scene.IsValid())
                    return ph;
            }
            return null;
        }

        private static int GetActorKey(Character ch)
        {
            if (ch == null) return 0;
            if (ch.IsLocal) return -1;
            return ch.photonView != null ? ch.photonView.OwnerActorNr : ch.GetInstanceID();
        }

        private static bool TryFindIndex<T>(T[] arr, T target, out int index) where T : class
        {
            index = -1;
            if (arr == null || target == null) return false;
            for (int i = 0; i < arr.Length; i++)
            {
                if (ReferenceEquals(arr[i], target))
                {
                    index = i;
                    return true;
                }
            }
            return false;
        }

        private static T GetField<T>(object obj, FieldInfo fi)
        {
            if (obj == null || fi == null) return default;
            try
            {
                object val = fi.GetValue(obj);
                return val is T typed ? typed : default;
            }
            catch { return default; }
        }

        private void EndCutsceneTracking()
        {
            _isCutsceneActive = false;
            _activeStageKind = CutsceneStageKind.None;
            _activeHandler = null;
            _cachedCutsceneCam = null;
            ClearBindings();
        }

        private void ClearBindings()
        {
            foreach (var kv in _bindings)
            {
                CutsceneCharacterBinding b = kv.Value;
                if (b == null) continue;
                for (int i = 0; i < b.Marks.Count; i++)
                {
                    b.Marks[i]?.Dispose();
                }
                b.Marks.Clear();
            }
            _bindings.Clear();
        }

        private void OnDestroy()
        {
            if (_isDebugPreview)
            {
                StopDebugPreviewAndRestore();
            }
            else
            {
                EndCutsceneTracking();
            }
            if (_previewBannerBg != null)
            {
                Destroy(_previewBannerBg);
                _previewBannerBg = null;
            }
            if (Instance == this) Instance = null;
        }
    }
}
