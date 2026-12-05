using UnityEngine;

namespace PeakCompanion.UI
{
    /// <summary>
    /// 轻量《PEAK》原生 MenuWindow 适配器：
    /// 直接注册至 MenuWindow.AllActiveWindows，使原版 GUIManager.UpdateWindowStatus()
    /// 原生负责解锁鼠标并屏蔽角色视角/攀爬/误点输入，彻底告别反射修改 windowShowingCursor/windowBlockingInput。
    /// </summary>
    internal sealed class PeakNativeModalWindow : MenuWindow
    {
        private GameObject _panelTarget;
        private bool _registeredOpen;

        public override bool openOnStart => false;
        public override bool selectOnOpen => false;
        public override bool closeOnPause => false;
        public override bool closeOnUICancel => false;
        public override bool blocksPlayerInput => true;
        public override bool showCursorWhileOpen => true;
        public override bool autoHideOnClose => false;
        public override GameObject panel => _panelTarget != null ? _panelTarget : gameObject;

        public void BindPanel(GameObject panelGo)
        {
            _panelTarget = panelGo;
        }

        protected override void Start()
        {
            // 不自动执行 MenuWindow.StartClosed()，避免隐藏共享宿主或外部受控面板
        }

        protected override void Update()
        {
            // 仅作为 MenuWindow.AllActiveWindows 原生状态注册体；Esc 优先级由各面板控制器与 PeakPauseInterceptPatch 协同处理
        }

        public void SetModalOpen(bool open)
        {
            if (_registeredOpen == open) return;
            _registeredOpen = open;

            try
            {
                if (MenuWindow.AllActiveWindows == null) return;
                if (open)
                {
                    if (!MenuWindow.AllActiveWindows.Contains(this))
                        MenuWindow.AllActiveWindows.Add(this);
                }
                else
                {
                    MenuWindow.AllActiveWindows.Remove(this);
                }
            }
            catch { }
        }

        private void OnDisable()
        {
            SetModalOpen(false);
        }
    }
}
