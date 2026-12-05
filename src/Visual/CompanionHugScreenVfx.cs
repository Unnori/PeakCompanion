using System;
using UnityEngine;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// 克隆《PEAK》原版 GUIManager.heatSVFX（暖宝宝柔暖金光）与 GUIManager.sunscreenSVFX（防晒喷雾清凉白雾）
    /// 呈现 C 键贴贴时的克制型屏幕边缘视觉反馈：
    /// - 100% 复用游戏原版 ScreenVFX 材质与挂载层级，零新增文字、不遮挡主视野；
    /// - 克隆体销毁原 ScreenVFX 脚本并实例化独立 Material，仅平滑驱动 _Intensity，与玩家自带的真暖宝宝/真防晒零冲突；
    /// - 自动尊重游戏原版光敏模式（GUIManager.photosensitivity），非活跃时立即 SetActive(false) 保持零 GPU 开销。
    /// </summary>
    public sealed class CompanionHugScreenVfx
    {
        private static readonly int IntensityPropId = Shader.PropertyToID("_Intensity");

        private sealed class ClonedLayer
        {
            public GameObject Root;
            public Material MaterialInstance;
            public float CurrentIntensity;

            public void Apply(float targetIntensity, float dt)
            {
                if (Root == null || MaterialInstance == null) return;

                float speed = targetIntensity > CurrentIntensity ? 1.55f : 1.85f;
                CurrentIntensity = Mathf.MoveTowards(CurrentIntensity, Mathf.Clamp01(targetIntensity), dt * speed);

                if (CurrentIntensity <= 0.002f)
                {
                    CurrentIntensity = 0f;
                    MaterialInstance.SetFloat(IntensityPropId, 0f);
                    if (Root.activeSelf) Root.SetActive(false);
                    return;
                }

                if (!Root.activeSelf) Root.SetActive(true);
                MaterialInstance.SetFloat(IntensityPropId, CurrentIntensity);
            }

            public void Dispose()
            {
                if (MaterialInstance != null)
                {
                    UnityEngine.Object.Destroy(MaterialInstance);
                    MaterialInstance = null;
                }
                if (Root != null)
                {
                    UnityEngine.Object.Destroy(Root);
                    Root = null;
                }
                CurrentIntensity = 0f;
            }
        }

        private GUIManager _boundGui;
        private ClonedLayer _warmLayer;
        private ClonedLayer _coolLayer;

        public void Tick(float warmTargetIntensity, float coolTargetIntensity, float dt)
        {
            if (dt <= 0f) return;

            GUIManager gui = GUIManager.instance;
            if (gui == null)
            {
                if (_boundGui != null) Dispose();
                return;
            }

            if (_boundGui != gui)
            {
                Dispose();
                _boundGui = gui;
            }

            bool needWarm = warmTargetIntensity > 0.002f || (_warmLayer != null && _warmLayer.CurrentIntensity > 0.002f);
            bool needCool = coolTargetIntensity > 0.002f || (_coolLayer != null && _coolLayer.CurrentIntensity > 0.002f);

            if (!needWarm && !needCool) return;

            float photoScale = gui.photosensitivity ? 0.35f : 1f;

            if (needWarm)
            {
                if (_warmLayer == null && gui.heatSVFX != null)
                {
                    _warmLayer = CloneFromNative(gui.heatSVFX, "PeakCompanion_HugWarmSVFX");
                }
                _warmLayer?.Apply(warmTargetIntensity * photoScale, dt);
            }

            if (needCool)
            {
                if (_coolLayer == null && gui.sunscreenSVFX != null)
                {
                    _coolLayer = CloneFromNative(gui.sunscreenSVFX, "PeakCompanion_HugCoolSVFX");
                }
                _coolLayer?.Apply(coolTargetIntensity * photoScale, dt);
            }
        }

        private static ClonedLayer CloneFromNative(ScreenVFX template, string cloneName)
        {
            if (template == null || template.gameObject == null) return null;
            try
            {
                Transform parent = template.transform.parent;
                GameObject clone = UnityEngine.Object.Instantiate(template.gameObject, parent, false);
                clone.name = cloneName;
                clone.transform.localPosition = template.transform.localPosition;
                clone.transform.localRotation = template.transform.localRotation;
                clone.transform.localScale = template.transform.localScale;

                // 销毁克隆体上的原版 ScreenVFX 组件，杜绝被 DOTween 或原版 GUIManager 流程误触
                ScreenVFX[] scripts = clone.GetComponentsInChildren<ScreenVFX>(true);
                for (int i = 0; i < scripts.Length; i++)
                {
                    if (scripts[i] != null) UnityEngine.Object.DestroyImmediate(scripts[i]);
                }

                Renderer rend = clone.GetComponentInChildren<Renderer>(true);
                if (rend == null || rend.sharedMaterial == null)
                {
                    UnityEngine.Object.Destroy(clone);
                    return null;
                }

                Material matCopy = new Material(rend.sharedMaterial)
                {
                    name = cloneName + "_Mat"
                };
                matCopy.SetFloat(IntensityPropId, 0f);
                rend.sharedMaterial = matCopy;
                clone.SetActive(false);

                return new ClonedLayer
                {
                    Root = clone,
                    MaterialInstance = matCopy,
                    CurrentIntensity = 0f
                };
            }
            catch (Exception)
            {
                return null;
            }
        }

        public void Dispose()
        {
            _warmLayer?.Dispose();
            _warmLayer = null;
            _coolLayer?.Dispose();
            _coolLayer = null;
            _boundGui = null;
        }
    }
}
