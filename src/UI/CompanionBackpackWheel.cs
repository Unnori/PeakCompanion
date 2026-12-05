using System;
using BepInEx.Logging;
using PeakCompanion.Core;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace PeakCompanion.UI
{
    /// <summary>
    /// 100% 复刻《PEAK》原生背包轮盘体验的小鱼 1 格背包 UI：
    /// - 直接在运行时克隆 GUIManager.instance.backpackWheel 的原生 Canvas 预制体与艺术素材、字体、悬停动效；
    /// - 剥离原版 BackpackWheel/BackpackWheelSlice 脚本避免干扰原版背包逻辑，仅保留 2 个清晰扇区：
    ///   1) 伴侣 1 格槽位（上侧主扇区）：支持放入 / 取出 / 互换，且手持物品图标会像原版背包一样平滑飞入槽位；
    ///   2) 立即使用（下侧副扇区，仅包内有物时显示）：点击或松手立刻让小鱼使用包内道具；
    /// - 同时兼容「按住交互键滑向扇区松手即执行」（完全一致的原版肌肉记忆）与「打开后点击选择」。
    /// </summary>
    public sealed class CompanionBackpackWheel : MonoBehaviour
    {
        private const int SliceNone = 0;
        private const int SliceSlot = 1;
        private const int SliceUse = 2;

        private CompanionInventory _inventory;
        private ManualLogSource _log;

        private GameObject _wheelRoot;
        private TextMeshProUGUI _chosenText;
        private RawImage _heldIcon;
        private Transform _slotIconTarget;
        private RawImage _slotIconImage;
        private GameObject _slotFuelBarGo;
        private Image _slotFuelBarFill;
        private bool _slotFuelBarIsNative;
        private GameObject _slotSliceGo;
        private Button _slotSliceBtn;
        private RawImage _useIconImage;
        private GameObject _useSliceGo;

        private bool _isOpen;
        private float _openedAt;
        private KeyCode _holdKey = KeyCode.C;
        private bool _wasHoldingKey;
        private int _hoveredSlice = SliceNone;
        private float _pendingConfirmUntil;
        private CursorLockMode _prevLockMode;
        private bool _prevCursorVisible;
        private PeakNativeModalWindow _modalWindow;

        public bool IsOpen => _isOpen;

        public void Initialize(CompanionInventory inventory, ManualLogSource log)
        {
            _inventory = inventory;
            _log = log;
            if (_modalWindow == null)
            {
                _modalWindow = gameObject.GetComponent<PeakNativeModalWindow>() ?? gameObject.AddComponent<PeakNativeModalWindow>();
            }
        }

        public bool TryOpen(KeyCode holdKey)
        {
            if (_isOpen) return true;
            if (!EnsureClonedWheel()) return false;

            _holdKey = holdKey;
            _wasHoldingKey = InputKeyHelper.GetKey(holdKey);
            _openedAt = Time.unscaledTime;
            _hoveredSlice = SliceNone;

            _prevLockMode = Cursor.lockState;
            _prevCursorVisible = Cursor.visible;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;

            RefreshVisualState();
            _wheelRoot.SetActive(true);
            _isOpen = true;
            _modalWindow?.BindPanel(_wheelRoot);
            _modalWindow?.SetModalOpen(true);

            // 居中放置手持物品图标起点
            if (_heldIcon != null)
                _heldIcon.transform.localPosition = Vector3.zero;

            return true;
        }

        public void Close()
        {
            if (!_isOpen) return;
            _isOpen = false;
            _hoveredSlice = SliceNone;
            _pendingConfirmUntil = 0f;
            _modalWindow?.SetModalOpen(false);
            if (_wheelRoot != null) _wheelRoot.SetActive(false);

            Cursor.lockState = _prevLockMode;
            Cursor.visible = _prevCursorVisible;
        }

        private void Update()
        {
            if (!_isOpen) return;
            if (_wheelRoot == null)
            {
                Close();
                return;
            }

            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            UpdateWheelFuelBar();

            // Esc 或右键取消关闭
            if (InputKeyHelper.GetKeyDown(KeyCode.Escape) || Input.GetMouseButtonDown(1))
            {
                Close();
                return;
            }

            // 玩家走远自动关闭（与原版 BackpackWheel 6m 逻辑一致）
            Character local = StateSampler.TryGetLocalCharacter();
            if (local == null || local.data == null || local.data.dead || local.data.passedOut ||
                Vector3.Distance(local.Center, transform.position) > 6.5f)
            {
                Close();
                return;
            }

            // 复刻原版 BackpackWheel：仅当手持物允许入包且悬停到伴侣槽位时，手持物品图标才平滑飞入槽位中心！
            if (_heldIcon != null && _heldIcon.enabled)
            {
                Item heldNow = local.data.currentItem;
                bool canStoreHeldNow = heldNow != null && CompanionInventory.CanStoreHeldItem(local, heldNow, out _);
                if (_hoveredSlice == SliceSlot && _slotIconTarget != null && canStoreHeldNow)
                {
                    _heldIcon.transform.position = Vector3.Lerp(
                        _heldIcon.transform.position,
                        _slotIconTarget.position,
                        Mathf.Clamp01(Time.unscaledDeltaTime * 20f));
                }
                else
                {
                    _heldIcon.transform.localPosition = Vector3.Lerp(
                        _heldIcon.transform.localPosition,
                        Vector3.zero,
                        Mathf.Clamp01(Time.unscaledDeltaTime * 20f));
                }
            }

            // 兼容原版按住-滑选-松手释放机制 + 轻按打开后点击选择
            bool holdingNow = InputKeyHelper.GetKey(_holdKey);
            if (_wasHoldingKey && !holdingNow)
            {
                _wasHoldingKey = false;
                if (_hoveredSlice != SliceNone)
                {
                    if (ExecuteSliceAction(_hoveredSlice))
                    {
                        Close();
                    }
                    return;
                }

                // 若按住时间已超过 0.55s 且刻意停在中心空白处松手，则视作取消关闭；
                // 若刚弹开轮盘就立刻松手（想用鼠标点选），则保持轮盘打开供点击。
                if (Time.unscaledTime - _openedAt > 0.55f)
                {
                    Close();
                    return;
                }
            }
            else if (!_wasHoldingKey && InputKeyHelper.GetKeyDown(_holdKey) && Time.unscaledTime - _openedAt > 0.15f)
            {
                Close();
            }
        }

        private bool EnsureClonedWheel()
        {
            if (_wheelRoot != null) return true;

            try
            {
                GUIManager gui = GUIManager.instance;
                if (gui == null || gui.backpackWheel == null)
                {
                    _log?.LogWarning("[BagWheel] GUIManager.backpackWheel 尚未就绪，暂回退基础弹窗。");
                    return false;
                }

                BackpackWheel srcWheel = gui.backpackWheel;
                GameObject clone = Instantiate(srcWheel.gameObject, srcWheel.transform.parent);
                clone.name = "PeakCompanion_BackpackWheel";
                clone.SetActive(false);

                BackpackWheel clonedBw = clone.GetComponent<BackpackWheel>();
                if (clonedBw == null || clonedBw.slices == null || clonedBw.slices.Length < 2)
                {
                    Destroy(clone);
                    return false;
                }

                _chosenText = clonedBw.chosenItemText;
                _heldIcon = clonedBw.currentlyHeldItem;

                if (clonedBw.fuelGauge != null) clonedBw.fuelGauge.SetActive(false);
                if (clonedBw.jetpackSlice != null) clonedBw.jetpackSlice.gameObject.SetActive(false);

                // slices[1]（原版顶部 1 号物品扇区）-> 小鱼 1 格物品槽位
                // slices[0]（原版底部背起扇区）-> 小鱼立即使用扇区（仅包内有物时显示）
                BackpackWheelSlice slotSlice = clonedBw.slices[1];
                BackpackWheelSlice useSlice = clonedBw.slices[0];

                for (int i = 0; i < clonedBw.slices.Length; i++)
                {
                    if (clonedBw.slices[i] == null) continue;
                    bool keep = (i == 0 || i == 1);
                    clonedBw.slices[i].gameObject.SetActive(keep);
                }

                if (slotSlice != null)
                {
                    _slotSliceGo = slotSlice.gameObject;
                    _slotSliceBtn = slotSlice.button;
                    _slotIconImage = slotSlice.image;
                    _slotIconTarget = ResolveIconTargetTransform(slotSlice.transform, slotSlice.image);
                    BuildWheelFuelBar(_slotIconImage);
                    AttachSliceEvents(_slotSliceGo, slotSlice.button, SliceSlot);
                }

                if (useSlice != null)
                {
                    _useSliceGo = useSlice.gameObject;
                    _useIconImage = useSlice.image;
                    AttachSliceEvents(_useSliceGo, useSlice.button, SliceUse);
                }

                // 彻底移除原版脚本，避免调用原生 BackpackReference 导致误操作或自动关闭
                foreach (BackpackWheelSlice oldSlice in clone.GetComponentsInChildren<BackpackWheelSlice>(true))
                {
                    DestroyImmediate(oldSlice);
                }
                DestroyImmediate(clonedBw);

                _wheelRoot = clone;
                _log?.LogInfo("[BagWheel] 已成功克隆《PEAK》原生背包轮盘用于小鱼 1 格背包。");
                return true;
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[BagWheel] 克隆原生背包轮盘失败: {ex.Message}");
                return false;
            }
        }

        private static Transform ResolveIconTargetTransform(Transform sliceTf, RawImage fallbackImg)
        {
            try
            {
                if (sliceTf != null && sliceTf.childCount > 0)
                {
                    Transform c0 = sliceTf.GetChild(0);
                    if (c0 != null && c0.childCount > 0) return c0.GetChild(0);
                }
            }
            catch { }
            return fallbackImg != null ? fallbackImg.transform : sliceTf;
        }

        private void AttachSliceEvents(GameObject sliceGo, Button btn, int sliceId)
        {
            if (btn != null)
            {
                btn.onClick.RemoveAllListeners();
                btn.interactable = true;
                btn.onClick.AddListener(() => OnSliceClick(sliceId));
            }

            var proxy = sliceGo.AddComponent<CompanionWheelSliceProxy>();
            proxy.Init(this, sliceId, handleClick: btn == null);

            if (btn != null && btn.gameObject != sliceGo)
            {
                var btnProxy = btn.gameObject.AddComponent<CompanionWheelSliceProxy>();
                btnProxy.Init(this, sliceId, handleClick: false);
            }
        }

        internal void OnSliceHover(int sliceId)
        {
            _hoveredSlice = sliceId;
            UpdateChosenPromptText();
        }

        internal void OnSliceExit(int sliceId)
        {
            if (_hoveredSlice == sliceId)
            {
                _hoveredSlice = SliceNone;
                UpdateChosenPromptText();
            }
        }

        internal void OnSliceClick(int sliceId)
        {
            if (ExecuteSliceAction(sliceId))
            {
                Close();
            }
        }

        private void BuildWheelFuelBar(RawImage iconImg)
        {
            if (iconImg == null) return;
            _slotFuelBarIsNative = false;

            // 优先直接克隆《PEAK》原生 InventoryItemUI.fuelBar（完整保留原版美术、材质、配色与 Image.fillAmount 驱动）
            try
            {
                if (TryFindNativeFuelBarTemplate(out GameObject srcBar, out Image srcFill))
                {
                    GameObject cloneBar = Instantiate(srcBar, iconImg.transform, false);
                    cloneBar.name = "CompanionWheelNativeFuelBar";

                    RectTransform barRt = cloneBar.GetComponent<RectTransform>();
                    if (barRt != null)
                    {
                        float nativeH = Mathf.Clamp(barRt.sizeDelta.y > 1f ? barRt.sizeDelta.y : 10f, 8f, 16f);
                        barRt.anchorMin = new Vector2(0.08f, 0f);
                        barRt.anchorMax = new Vector2(0.92f, 0f);
                        barRt.pivot = new Vector2(0.5f, 1f);
                        barRt.anchoredPosition = new Vector2(0f, -4f);
                        barRt.sizeDelta = new Vector2(0f, nativeH);
                        barRt.localScale = Vector3.one;
                        barRt.localRotation = Quaternion.identity;
                    }

                    foreach (Graphic g in cloneBar.GetComponentsInChildren<Graphic>(true))
                    {
                        if (g != null) g.raycastTarget = false;
                    }

                    Image clonedFill = ResolveClonedFuelFill(srcBar.transform, srcFill.transform, cloneBar.transform);
                    if (clonedFill != null)
                    {
                        _slotFuelBarGo = cloneBar;
                        _slotFuelBarFill = clonedFill;
                        _slotFuelBarIsNative = true;
                        _slotFuelBarGo.SetActive(false);
                        return;
                    }

                    Destroy(cloneBar);
                }
            }
            catch { }

            // 仅在 GUIManager.items 模板尚未就绪时使用轻量兜底条（配色同步原版 fuelBarFill）
            try
            {
                var bgGo = new GameObject("CompanionWheelFuelBar", typeof(RectTransform), typeof(Image));
                bgGo.transform.SetParent(iconImg.transform, false);
                RectTransform bgRt = bgGo.GetComponent<RectTransform>();
                bgRt.anchorMin = new Vector2(0.10f, 0f);
                bgRt.anchorMax = new Vector2(0.90f, 0f);
                bgRt.pivot = new Vector2(0.5f, 1f);
                bgRt.anchoredPosition = new Vector2(0f, -4f);
                bgRt.sizeDelta = new Vector2(0f, 9f);
                Image bgImg = bgGo.GetComponent<Image>();
                bgImg.color = CompanionInventory.GetVanillaDurabilityBgColor();
                bgImg.raycastTarget = false;

                var fillGo = new GameObject("Fill", typeof(RectTransform), typeof(Image));
                fillGo.transform.SetParent(bgGo.transform, false);
                RectTransform fillRt = fillGo.GetComponent<RectTransform>();
                fillRt.anchorMin = new Vector2(0f, 0f);
                fillRt.anchorMax = new Vector2(1f, 1f);
                fillRt.offsetMin = new Vector2(1.5f, 1.5f);
                fillRt.offsetMax = new Vector2(-1.5f, -1.5f);
                Image fillImg = fillGo.GetComponent<Image>();
                fillImg.color = CompanionInventory.GetVanillaDurabilityFillColor(1f);
                fillImg.raycastTarget = false;

                _slotFuelBarGo = bgGo;
                _slotFuelBarFill = fillImg;
                _slotFuelBarGo.SetActive(false);
            }
            catch { }
        }

        private static bool TryFindNativeFuelBarTemplate(out GameObject fuelBar, out Image fuelFill)
        {
            fuelBar = null;
            fuelFill = null;
            GUIManager gui = GUIManager.instance;
            if (gui == null || gui.items == null) return false;
            for (int i = 0; i < gui.items.Length; i++)
            {
                InventoryItemUI slot = gui.items[i];
                if (slot != null && slot.fuelBar != null && slot.fuelBarFill != null)
                {
                    fuelBar = slot.fuelBar;
                    fuelFill = slot.fuelBarFill;
                    return true;
                }
            }
            return false;
        }

        private static Image ResolveClonedFuelFill(Transform srcRoot, Transform srcFill, Transform clonedRoot)
        {
            if (srcRoot == null || srcFill == null || clonedRoot == null) return null;
            if (srcFill == srcRoot) return clonedRoot.GetComponent<Image>();

            var indices = new System.Collections.Generic.List<int>();
            Transform cur = srcFill;
            while (cur != null && cur != srcRoot)
            {
                indices.Add(cur.GetSiblingIndex());
                cur = cur.parent;
            }
            if (cur == srcRoot)
            {
                Transform target = clonedRoot;
                for (int i = indices.Count - 1; i >= 0; i--)
                {
                    int idx = indices[i];
                    if (idx < 0 || idx >= target.childCount) { target = null; break; }
                    target = target.GetChild(idx);
                }
                if (target != null)
                {
                    Image img = target.GetComponent<Image>();
                    if (img != null) return img;
                }
            }

            foreach (Image img in clonedRoot.GetComponentsInChildren<Image>(true))
            {
                if (img != null && img.type == Image.Type.Filled) return img;
            }
            return null;
        }

        private void UpdateWheelFuelBar()
        {
            if (_slotFuelBarGo == null || _slotFuelBarFill == null) return;
            if (_inventory == null || !_inventory.HasItem || !_inventory.TryGetStoredDurabilityRatio(out float ratio))
            {
                if (_slotFuelBarGo.activeSelf) _slotFuelBarGo.SetActive(false);
                return;
            }

            if (!_slotFuelBarGo.activeSelf) _slotFuelBarGo.SetActive(true);
            float clamped = Mathf.Clamp01(ratio);
            if (_slotFuelBarIsNative && _slotFuelBarFill.type == Image.Type.Filled)
            {
                // 1:1 对齐原版 InventoryItemUI.TrySetFuel：仅更新 fillAmount，不覆写原版材质色
                _slotFuelBarFill.fillAmount = clamped;
                return;
            }

            RectTransform rt = _slotFuelBarFill.rectTransform;
            rt.anchorMin = new Vector2(0f, 0f);
            rt.anchorMax = new Vector2(clamped, 1f);
            rt.offsetMin = new Vector2(1.5f, 1.5f);
            rt.offsetMax = new Vector2(-1.5f, -1.5f);
            _slotFuelBarFill.color = CompanionInventory.GetVanillaDurabilityFillColor(clamped);
        }

        private void RefreshVisualState()
        {
            Character local = StateSampler.TryGetLocalCharacter();
            Item held = local != null && local.data != null ? local.data.currentItem : null;

            // 中央手持物品图标（同步原版烹饪熟度色泽）
            if (_heldIcon != null)
            {
                if (CompanionInventory.ResolveItemIconAndTint(held, held != null ? held.data : null, out Texture2D heldTex, out Color heldTint))
                {
                    _heldIcon.texture = heldTex;
                    _heldIcon.color = heldTint;
                    _heldIcon.enabled = true;
                }
                else
                {
                    _heldIcon.enabled = false;
                }
            }

            bool hasStored = _inventory != null && _inventory.HasItem;
            bool holding = held != null;
            bool canStoreHeld = !holding || CompanionInventory.CanStoreHeldItem(local, held, out _);
            BodyAttachmentSummary attSummary = BodyAttachmentHelper.Inspect(local);
            bool canPluckFromWheel = !hasStored && attSummary.TotalCount > 0;

            // 顶部主扇区：伴侣 1 格槽位（1:1 同步原版 BackpackWheelSlice.get_canInteract、烹饪染色与实时耐久条）
            if (_slotSliceGo != null) _slotSliceGo.SetActive(true);
            if (_slotSliceBtn != null)
            {
                _slotSliceBtn.interactable = hasStored || (holding && canStoreHeld);
            }
            Texture2D storedTex = null;
            Color storedTint = Color.white;
            bool hasStoredIcon = hasStored && _inventory.GetStoredItemIconAndTint(out storedTex, out storedTint);

            if (_slotIconImage != null)
            {
                if (hasStoredIcon)
                {
                    _slotIconImage.texture = storedTex;
                    _slotIconImage.color = storedTint;
                    _slotIconImage.enabled = true;
                }
                else
                {
                    _slotIconImage.enabled = false;
                }
            }
            UpdateWheelFuelBar();

            // 底部副扇区：包内有物时显示「立即使用/交还玩家」；若包空但玩家身上挂着刺/箭/蜱虫/仙人球，则显示「拔除身上附着物」
            if (_useSliceGo != null)
            {
                _useSliceGo.SetActive(hasStored || canPluckFromWheel);
                if (hasStoredIcon && _useIconImage != null)
                {
                    _useIconImage.texture = storedTex;
                    bool isPlayerOnly = _inventory.CurrentItemInfo != null && _inventory.CurrentItemInfo.Category == "player_only";
                    Color actionTint = isPlayerOnly
                        ? new Color(1.00f, 0.88f, 0.66f, 1f)
                        : new Color(0.78f, 1.00f, 0.82f, 1f);
                    _useIconImage.color = storedTint * actionTint;
                    _useIconImage.enabled = true;
                }
                else if (_useIconImage != null)
                {
                    _useIconImage.enabled = false;
                }
            }

            UpdateChosenPromptText();
        }

        private void UpdateChosenPromptText()
        {
            if (_chosenText == null) return;

            Character local = StateSampler.TryGetLocalCharacter();
            Item held = local != null && local.data != null ? local.data.currentItem : null;
            bool holding = held != null;
            bool canStoreHeld = !holding || CompanionInventory.CanStoreHeldItem(local, held, out _);
            bool hasStored = _inventory != null && _inventory.HasItem;
            string storedName = hasStored ? (_inventory.CurrentItemInfo?.Name ?? Loc.T("物品", "Item")) : string.Empty;
            string heldName = holding ? CompanionInventory.GetSafeItemNameStatic(held) : string.Empty;

            if (_hoveredSlice == SliceSlot)
            {
                if (!hasStored && holding)
                {
                    _chosenText.text = canStoreHeld
                        ? FormatNativeAction("STASHITEM", Loc.F("放入 {0}", "STASH {0}", heldName), heldName)
                        : Loc.F("不可存入：{0}", "CANNOT STASH: {0}", heldName);
                }
                else if (hasStored && !holding)
                {
                    _chosenText.text = FormatNativeAction("TAKEITEM", Loc.F("取出 {0}", "TAKE {0}", storedName), storedName);
                }
                else if (hasStored && holding)
                {
                    _chosenText.text = canStoreHeld
                        ? Loc.F("互换：{0} ⇄ {1}", "SWAP {0} ⇄ {1}", heldName, storedName)
                        : FormatNativeAction("TAKEITEM", Loc.F("取出 {0}", "TAKE {0}", storedName), storedName);
                }
                else
                {
                    _chosenText.text = Loc.F("{0}背包 · 空", "{1} BAG · EMPTY", Loc.Name, Loc.NameUpper);
                }
            }
            else if (_hoveredSlice == SliceUse && hasStored)
            {
                if (_pendingConfirmUntil > Time.unscaledTime && _inventory.RequiresConfirmationForCurrent)
                {
                    _chosenText.text = Loc.F(
                        "⚠ 再次点击确认「{0}」",
                        "⚠ CLICK AGAIN TO CONFIRM '{0}'",
                        storedName);
                }
                else
                {
                    _chosenText.text = _inventory.GetQuickUseWheelLabel();
                }
            }
            else if (_hoveredSlice == SliceUse && !hasStored)
            {
                BodyAttachmentSummary att = BodyAttachmentHelper.Inspect(local);
                if (att.TotalCount > 0)
                {
                    string detail = string.Join(Loc.IsChinese ? "、" : ", ", att.ToCompactLabels());
                    _chosenText.text = Loc.F("让{0}拔除：{2}", "PLUCK WITH {1}: {2}", Loc.Name, Loc.NameUpper, detail);
                }
                else
                {
                    _chosenText.text = Loc.F("{0}背包 · 空", "{1} BAG · EMPTY", Loc.Name, Loc.NameUpper);
                }
            }
            else
            {
                _chosenText.text = hasStored
                    ? Loc.F("{0}背包：{1}", "{2} BAG: {1}", Loc.Name, storedName, Loc.NameUpper)
                    : (holding && !canStoreHeld
                        ? Loc.F("{0}背包 · 「{1}」不可存入", "{2} BAG · '{1}' CANNOT STASH", Loc.Name, heldName, Loc.NameUpper)
                        : Loc.F("{0}背包 · 滑向上方放入", "{1} BAG · MOVE UP TO STASH", Loc.Name, Loc.NameUpper));
            }
        }

        private static string FormatNativeAction(string localizedKey, string fallback, string itemName)
        {
            try
            {
                string tmpl = LocalizedText.GetText(localizedKey, true);
                if (!string.IsNullOrWhiteSpace(tmpl) && tmpl.Contains("#"))
                {
                    return tmpl.Replace("#", itemName);
                }
            }
            catch { }
            return fallback;
        }

        private bool ExecuteSliceAction(int sliceId)
        {
            if (_inventory == null) return true;
            Character local = StateSampler.TryGetLocalCharacter();
            Vector3 dropPos = local != null ? local.Head + Vector3.forward * 0.8f : transform.position;
            Item held = local != null && local.data != null ? local.data.currentItem : null;
            bool holding = held != null;
            bool canStoreHeld = !holding || CompanionInventory.CanStoreHeldItem(local, held, out _);

            if (sliceId == SliceSlot)
            {
                _pendingConfirmUntil = 0f;
                if (!_inventory.HasItem)
                {
                    if (!holding) return true;
                    if (_inventory.TryStoreFromPlayer(local, out string msg))
                    {
                        var ctrl = GetComponent<CompanionController>();
                        ctrl?.TriggerEmote("hop", 0.65f, 0.7f);
                        _inventory.RaiseFeedback(msg, "happy");
                    }
                    else
                    {
                        _inventory.RaiseFeedback(msg, "worried");
                    }
                }
                else if (holding && canStoreHeld)
                {
                    if (_inventory.TrySwapWithPlayer(local, dropPos, out string msg))
                    {
                        _inventory.RaiseFeedback(msg, "happy");
                    }
                    else
                    {
                        _inventory.RaiseFeedback(msg, "worried");
                    }
                }
                else
                {
                    if (_inventory.TryWithdrawToPlayer(local, dropPos, out string msg))
                    {
                        _inventory.RaiseFeedback(msg, "happy");
                    }
                    else
                    {
                        _inventory.RaiseFeedback(msg, "worried");
                    }
                }
                return true;
            }
            else if (sliceId == SliceUse && _inventory.HasItem)
            {
                // 高危/高代价道具（侦察长号角、献祭、传送）：轮盘内两步点击确认，防误触！
                bool needsConfirm = _inventory.RequiresConfirmationForCurrent;
                bool isConfirmed = !needsConfirm || Time.unscaledTime <= _pendingConfirmUntil;
                if (needsConfirm && !isConfirmed)
                {
                    _pendingConfirmUntil = Time.unscaledTime + 6.0f;
                    if (_chosenText != null)
                    {
                        string storedName = _inventory.CurrentItemInfo?.Name ?? Loc.T("物品", "Item");
                        _chosenText.text = Loc.F(
                            "⚠ 危险/高代价道具！再次点击「使用」以确认触发「{0}」",
                            "⚠ HIGH-RISK ITEM! Click USE again within 6s to confirm '{0}'",
                            storedName);
                    }
                    if (_useIconImage != null)
                    {
                        _useIconImage.color = new Color(1.00f, 0.42f, 0.36f, 1f);
                    }
                    return false;
                }

                _pendingConfirmUntil = 0f;
                var ctrl = GetComponent<CompanionController>();
                bool useFreshPing = ctrl != null && ctrl.RecentPingAgeSec <= 8.0f;
                Vector3? pp = useFreshPing ? ctrl.RecentPingPoint : null;
                Vector3? pn = useFreshPing ? ctrl.RecentPingNormal : null;
                if (_inventory.TryUseStoredItem(local, "player", pp, pn, out Vector3? moveSpot, out string msg, confirmed: isConfirmed))
                {
                    if (moveSpot.HasValue && ctrl != null) ctrl.FlyToSpotBriefly(moveSpot.Value);
                    _inventory.RaiseFeedback(msg, "happy");
                }
                else
                {
                    _inventory.RaiseFeedback(msg, "worried");
                }
                return true;
            }
            else if (sliceId == SliceUse && !_inventory.HasItem)
            {
                var ctrl = GetComponent<CompanionController>();
                CompanionBalanceRules rules = _inventory.CurrentBalanceRules;
                if (BodyAttachmentHelper.TryRemoveAll(local, "player", ctrl, rules, _log, out _, out string attMsg))
                {
                    _inventory.RaiseFeedback(attMsg, "happy");
                }
                else
                {
                    _inventory.RaiseFeedback(attMsg, "worried");
                }
                return true;
            }
            return true;
        }

        private void OnDestroy()
        {
            Close();
            if (_wheelRoot != null)
            {
                Destroy(_wheelRoot);
                _wheelRoot = null;
            }
        }

        private sealed class CompanionWheelSliceProxy : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler, IPointerClickHandler
        {
            private CompanionBackpackWheel _owner;
            private int _sliceId;
            private bool _handleClick;

            public void Init(CompanionBackpackWheel owner, int sliceId, bool handleClick)
            {
                _owner = owner;
                _sliceId = sliceId;
                _handleClick = handleClick;
            }

            public void OnPointerEnter(PointerEventData eventData)
            {
                _owner?.OnSliceHover(_sliceId);
            }

            public void OnPointerExit(PointerEventData eventData)
            {
                _owner?.OnSliceExit(_sliceId);
            }

            public void OnPointerClick(PointerEventData eventData)
            {
                if (_handleClick && eventData != null && eventData.button == PointerEventData.InputButton.Left)
                {
                    _owner?.OnSliceClick(_sliceId);
                }
            }
        }
    }
}
