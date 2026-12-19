using System;
using System.Collections.Generic;
using System.Text;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Plugin.Bootstrap;
using CoopDivers.Plugin.Transport;
using DR.Title;
using Steamworks;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace CoopDivers.Plugin.UI;

/// <summary>
/// 100% native Dave the Diver pixel-art uGUI interface (ZERO legacy OnGUI / IMGUI!).
/// - Injects a real native "Кооператив / Co-op" button directly into DR_Title's TitleManager menu stack.
/// - Renders a centered pixel-beveled ocean-teal Lobby/Chat/Diagnostics modal matching Dave's native popups.
/// - Renders an ultra-clean unified Party HUD with pixel O2 bars, native [F8] keycap, radio chat toast,
///   off-screen underwater teammate chevron badges, and Co-op Downed alert banner.
/// </summary>
public sealed class LobbyMenuUI
{
    private sealed class PartyRowWidgets
    {
        public GameObject Root = null!;
        public Image RolePip = null!;
        public TextMeshProUGUI NameText = null!;
        public TextMeshProUGUI RightText = null!;
        public GameObject O2BarRoot = null!;
        public Image O2Fill = null!;
    }

    private sealed class OffscreenArrowWidget
    {
        public GameObject Root = null!;
        public RectTransform Rect = null!;
        public Image Bg = null!;
        public TextMeshProUGUI Label = null!;
    }

    private readonly CoopRuntimeBehaviour _runtime;
    private GameObject? _canvasRoot;
    private Canvas? _canvas;

    // Native Title button injection tracking
    private TitleManager? _injectedTitleManager;
    private TitleMenuButton? _injectedCoopButton;
    private bool _fontRefreshedAfterLoad;

    // Modal widgets
    private GameObject _modalRoot = null!;
    private Image _tabLobbyImg = null!;
    private Image _tabChatImg = null!;
    private Image _tabDiagImg = null!;
    private TextMeshProUGUI _statusText = null!;

    private GameObject _lobbyTabRoot = null!;
    private GameObject _offlineSection = null!;
    private GameObject _onlineSection = null!;
    private TMP_InputField _nameInput = null!;
    private TMP_InputField _lobbyIdInput = null!;
    private TMP_InputField _ipInput = null!;
    private TMP_InputField _portInput = null!;
    private Button _hostSteamFriendsBtn = null!;
    private Button _hostSteamPublicBtn = null!;
    private Button _joinSteamBtn = null!;
    private TextMeshProUGUI _steamHeader = null!;

    private TextMeshProUGUI _onlineRoleText = null!;
    private GameObject _steamInviteRow = null!;
    private RectTransform _rosterBoxRect = null!;
    private TextMeshProUGUI _rosterHeaderText = null!;
    private TextMeshProUGUI _rosterBodyText = null!;
    private GameObject _hostControlsRoot = null!;
    private GameObject _hostTitleLaunchRow = null!;
    private Button _btnTitleContinue = null!;
    private RectTransform _btnTitleContinueRect = null!;
    private RectTransform _btnTitleNewRect = null!;
    private RectTransform _btnTitleLoadRect = null!;
    private GameObject _hostInGameRow = null!;
    private GameObject _clientControlsRoot = null!;
    private TextMeshProUGUI _clientWaitHint = null!;
    private TextMeshProUGUI _pauseBtnText = null!;
    private TextMeshProUGUI _bossScaleText = null!;
    private TextMeshProUGUI _readyBtnText = null!;

    private GameObject _chatTabRoot = null!;
    private TextMeshProUGUI _chatBodyText = null!;
    private TMP_InputField _chatInput = null!;

    private GameObject _diagTabRoot = null!;
    private TextMeshProUGUI _diagSummaryText = null!;
    private TextMeshProUGUI _diagModulesLeftText = null!;
    private TextMeshProUGUI _diagModulesRightText = null!;

    // In-game Party HUD widgets
    private GameObject _partyHudRoot = null!;
    private RectTransform _partyHudRect = null!;
    private TextMeshProUGUI _partyHeaderText = null!;
    private readonly List<PartyRowWidgets> _partyRows = new();

    // In-game Radio Chat Toast
    private GameObject _chatToastRoot = null!;
    private RectTransform _chatToastRect = null!;
    private TextMeshProUGUI _chatToastText = null!;
    private int _seenChatCount;
    private double _lastChatToastTime = -100.0;

    // Co-op Downed Banner
    private GameObject _downedBannerRoot = null!;
    private TextMeshProUGUI _downedBannerText = null!;

    // Co-op Lockstep Vote & Party Gate Banner (dialogues, choices, dive ready, boat extract)
    private GameObject _voteBannerRoot = null!;
    private TextMeshProUGUI _voteBannerText = null!;

    // Off-screen Teammate Arrows pool
    private readonly List<OffscreenArrowWidget> _arrowPool = new();

    private double _lastUiRefresh;
    private int _activeTab;
    private bool _isVisible;
    private DR.Save.Languages _lastLanguage;

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (_isVisible == value && _modalRoot != null && _modalRoot.activeSelf == value)
                return;
            _isVisible = value;
            if (_modalRoot != null) _modalRoot.SetActive(value);
            SetTitleInputBlocked(value);
            if (value) RefreshModalNow();
        }
    }

    private void SetTitleInputBlocked(bool blocked)
    {
        try
        {
            var tm = UnityEngine.Object.FindFirstObjectByType<TitleManager>();
            if (tm == null) return;
            var handler = HarmonyLib.AccessTools.Field(typeof(TitleManager), "handler")?.GetValue(tm);
            if (handler != null)
                HarmonyLib.AccessTools.Method(handler.GetType(), "SetEnable")?.Invoke(handler, new object[] { !blocked });
        }
        catch { }
    }

    public int ActiveTab
    {
        get => _activeTab;
        set
        {
            _activeTab = Math.Clamp(value, 0, 2);
            ApplyActiveTabVisuals();
            RefreshModalNow();
        }
    }

    public LobbyMenuUI(CoopRuntimeBehaviour runtime)
    {
        _runtime = runtime;
        _lastLanguage = CoopLocalization.CurrentLanguage;
        BuildRootCanvas();
    }

    public void OnUpdate()
    {
        if (!SilentBackgroundMode.IsActive)
        {
            if (Input.GetKeyDown(KeyCode.F8))
                IsVisible = !IsVisible;
            else if (IsVisible && Input.GetKeyDown(KeyCode.Escape))
                IsVisible = false;
        }

        var curLang = CoopLocalization.CurrentLanguage;
        if (curLang != _lastLanguage)
        {
            _lastLanguage = curLang;
            HandleLanguageChanged();
        }

        if (_canvasRoot == null)
            BuildRootCanvas();

        // Once the game's real pixel TMP_FontAsset finishes loading on DR_Title, apply it to every Coop UI label!
        if (!_fontRefreshedAfterLoad && NativeCoopTheme.GetGameFont() != null)
        {
            var f = NativeCoopTheme.GetGameFont();
            if (f != null && f.name.IndexOf("Liberation", StringComparison.OrdinalIgnoreCase) < 0)
            {
                NativeCoopTheme.RefreshFontOnTree(_canvasRoot!.transform);
                _fontRefreshedAfterLoad = true;
            }
        }

        TryInjectNativeTitleButton();

        double now = Time.unscaledTimeAsDouble;
        if (now - _lastUiRefresh >= 0.12)
        {
            _lastUiRefresh = now;
            RefreshHudAndToast(now);
            if (_isVisible)
                RefreshModalNow();
        }

        UpdateOffscreenArrows();
    }

    // Kept as a no-op so CoopRuntimeBehaviour.OnGUI doesn't render any legacy IMGUI
    public void OnGUI() { }

    private void HandleLanguageChanged()
    {
        try
        {
            string savedName = _nameInput != null ? _nameInput.text : _runtime.DefaultPlayerName;
            string savedLobbyId = _lobbyIdInput != null ? _lobbyIdInput.text : string.Empty;
            string savedIp = _ipInput != null ? _ipInput.text : "127.0.0.1";
            string savedPort = _portInput != null ? _portInput.text : ProtocolConstants.DefaultUdpPort.ToString();
            string savedChat = _chatInput != null ? _chatInput.text : string.Empty;

            NativeCoopTheme.InvalidateFontCache();
            _fontRefreshedAfterLoad = false;

            if (_canvasRoot != null)
            {
                UnityEngine.Object.Destroy(_canvasRoot);
                _canvasRoot = null;
            }
            _partyRows.Clear();
            _arrowPool.Clear();

            BuildRootCanvas();

            if (_nameInput != null && !string.IsNullOrEmpty(savedName)) _nameInput.text = savedName;
            if (_lobbyIdInput != null) _lobbyIdInput.text = savedLobbyId;
            if (_ipInput != null && !string.IsNullOrEmpty(savedIp)) _ipInput.text = savedIp;
            if (_portInput != null && !string.IsNullOrEmpty(savedPort)) _portInput.text = savedPort;
            if (_chatInput != null) _chatInput.text = savedChat;

            ApplyActiveTabVisuals();
            if (_isVisible) RefreshModalNow();

            if (_injectedCoopButton != null)
            {
                string label = NativeCoopTheme.L("Кооператив", "Co-op");
                if (_injectedCoopButton.nameText != null)
                {
                    _injectedCoopButton.nameText.SetOverride(_ => label);
                    if (_injectedCoopButton.nameText.text != null)
                        _injectedCoopButton.nameText.text.text = label;
                }
                foreach (var tmp in _injectedCoopButton.GetComponentsInChildren<TMP_Text>(true))
                    tmp.text = label;
            }
        }
        catch { }
    }

    private void BuildRootCanvas()
    {
        NativeCoopTheme.EnsureSprites();

        _canvasRoot = new GameObject("CoopDivers_NativeUI");
        _canvasRoot.hideFlags = HideFlags.HideAndDontSave;
        UnityEngine.Object.DontDestroyOnLoad(_canvasRoot);

        _canvas = _canvasRoot.AddComponent<Canvas>();
        _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        _canvas.sortingOrder = 1900;

        var scaler = _canvasRoot.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;

        _canvasRoot.AddComponent<GraphicRaycaster>();

        BuildPartyHud(_canvasRoot.transform);
        BuildChatToast(_canvasRoot.transform);
        BuildDownedBanner(_canvasRoot.transform);
        BuildVoteBanner(_canvasRoot.transform);
        BuildModalWindow(_canvasRoot.transform);

        _modalRoot.SetActive(_isVisible);
        _partyHudRoot.SetActive(false);
        _chatToastRoot.SetActive(false);
        _downedBannerRoot.SetActive(false);
        _voteBannerRoot.SetActive(false);
    }

    private void TryInjectNativeTitleButton()
    {
        var scene = SceneManager.GetActiveScene().name ?? string.Empty;
        if (scene.IndexOf("Title", StringComparison.OrdinalIgnoreCase) < 0)
        {
            _injectedTitleManager = null;
            _injectedCoopButton = null;
            return;
        }

        var tm = UnityEngine.Object.FindFirstObjectByType<TitleManager>();
        if (tm == null || tm == _injectedTitleManager || !tm.IsSceneReady || tm.buttons == null || tm.buttons.Count < 2)
            return;

        try
        {
            // Clone a visible native TitleMenuButton (right above Settings/Exit) so font, hover arrows,
            // sound effects, and keyboard/gamepad navigation are 100% indistinguishable from the base game!
            TitleMenuButton? template = null;
            int listInsertIdx = Math.Max(1, tm.buttons.Count - 2);
            for (int i = tm.buttons.Count - 1; i >= 0; i--)
            {
                if (tm.buttons[i] != null && tm.buttons[i].gameObject.activeSelf)
                {
                    template = tm.buttons[i];
                    if (i <= tm.buttons.Count - 2)
                    {
                        listInsertIdx = i;
                        break;
                    }
                }
            }
            if (template == null) return;

            var cloneGo = UnityEngine.Object.Instantiate(template.gameObject, template.transform.parent);
            cloneGo.name = "CoopDivers_TitleMenuButton";
            cloneGo.transform.SetSiblingIndex(Math.Max(1, template.transform.GetSiblingIndex()));
            cloneGo.SetActive(true);

            var menuBtn = cloneGo.GetComponent<TitleMenuButton>();
            if (menuBtn != null)
            {
                string label = NativeCoopTheme.L("Кооператив", "Co-op");
                if (menuBtn.nameText != null)
                {
                    menuBtn.nameText.SetOverride(_ => label);
                    if (menuBtn.nameText.text != null)
                        menuBtn.nameText.text.text = label;
                }
                foreach (var tmp in cloneGo.GetComponentsInChildren<TMP_Text>(true))
                    tmp.text = label;

                menuBtn.OnEventInvoke.RemoveAllListeners();
                menuBtn.OnEventInvoke.AddListener(() => IsVisible = !IsVisible);

                var btn = cloneGo.GetComponent<Button>();
                if (btn != null)
                {
                    btn.onClick = new Button.ButtonClickedEvent();
                    btn.onClick.AddListener(() => IsVisible = !IsVisible);
                }

                menuBtn.Init(tm);
                menuBtn.SetFocus(false);
                if (!tm.buttons.Contains(menuBtn))
                {
                    tm.buttons.Insert(Math.Min(listInsertIdx, tm.buttons.Count), menuBtn);
                    var maxField = HarmonyLib.AccessTools.Field(typeof(TitleManager), "m_MaxButtonCount");
                    if (maxField != null)
                        maxField.SetValue(tm, tm.buttons.Count);
                }
                _injectedCoopButton = menuBtn;
            }

            _injectedTitleManager = tm;
        }
        catch { }
    }

    // ===== IN-GAME COMPACT NATIVE PARTY HUD =====
    private void BuildPartyHud(Transform parent)
    {
        var card = NativeCoopTheme.CreateSlicedImage(parent, "CoopPartyHud", NativeCoopTheme.HudCardSprite);
        _partyHudRoot = card.gameObject;
        _partyHudRect = card.rectTransform;
        _partyHudRect.anchorMin = new Vector2(0f, 0f);
        _partyHudRect.anchorMax = new Vector2(0f, 0f);
        _partyHudRect.pivot = new Vector2(0f, 0f);
        _partyHudRect.sizeDelta = new Vector2(390f, 150f);
        _partyHudRect.anchoredPosition = new Vector2(24f, 24f);

        // Header strip with gold label + native pixel [F8] keycap button
        var header = new GameObject("Header", typeof(RectTransform));
        header.transform.SetParent(card.transform, false);
        var hrt = header.GetComponent<RectTransform>();
        hrt.anchorMin = new Vector2(0f, 1f);
        hrt.anchorMax = new Vector2(1f, 1f);
        hrt.pivot = new Vector2(0.5f, 1f);
        hrt.anchoredPosition = new Vector2(0f, -8f);
        hrt.sizeDelta = new Vector2(-24f, 28f);

        _partyHeaderText = NativeCoopTheme.CreateText(header.transform, "Title",
            NativeCoopTheme.L("ОТРЯД", "PARTY"), 20f, NativeCoopTheme.TextGold, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);
        var trt = _partyHeaderText.rectTransform;
        trt.anchorMin = new Vector2(0f, 0f);
        trt.anchorMax = new Vector2(0.78f, 1f);
        trt.offsetMin = Vector2.zero;
        trt.offsetMax = Vector2.zero;

        // Native-style [F8] keycap (matches Dave's [C]/[R]/[Tab] keycaps!)
        var keyBtn = NativeCoopTheme.CreatePixelButton(header.transform, "KeycapF8", "F8", 15f,
            () => IsVisible = !IsVisible, NativeCoopTheme.KeycapSprite, NativeCoopTheme.TextPrimary);
        var krt = keyBtn.GetComponent<RectTransform>();
        krt.anchorMin = new Vector2(1f, 0.5f);
        krt.anchorMax = new Vector2(1f, 0.5f);
        krt.pivot = new Vector2(1f, 0.5f);
        krt.sizeDelta = new Vector2(44f, 24f);
        krt.anchoredPosition = Vector2.zero;

        // Thin cyan separator line
        var sep = NativeCoopTheme.CreateSlicedImage(card.transform, "Sep", NativeCoopTheme.SolidWhiteSprite, new Color(0.17f, 0.72f, 0.85f, 0.45f));
        sep.type = Image.Type.Simple;
        var srt = sep.rectTransform;
        srt.anchorMin = new Vector2(0f, 1f);
        srt.anchorMax = new Vector2(1f, 1f);
        srt.pivot = new Vector2(0.5f, 1f);
        srt.anchoredPosition = new Vector2(0f, -38f);
        srt.sizeDelta = new Vector2(-24f, 2f);

        // Pre-allocate up to 8 member rows cleanly
        for (int i = 0; i < 8; i++)
        {
            var rowGo = new GameObject($"MemberRow_{i}", typeof(RectTransform));
            rowGo.transform.SetParent(card.transform, false);
            var rrt = rowGo.GetComponent<RectTransform>();
            rrt.anchorMin = new Vector2(0f, 1f);
            rrt.anchorMax = new Vector2(1f, 1f);
            rrt.pivot = new Vector2(0.5f, 1f);
            rrt.anchoredPosition = new Vector2(0f, -44f - i * 32f);
            rrt.sizeDelta = new Vector2(-24f, 28f);

            // Tiny pixel diamond pip (Gold = Host, Cyan = Client)
            var pip = NativeCoopTheme.CreateSlicedImage(rowGo.transform, "Pip", NativeCoopTheme.SolidWhiteSprite, NativeCoopTheme.GoldTop);
            pip.type = Image.Type.Simple;
            var prt = pip.rectTransform;
            prt.anchorMin = new Vector2(0f, 0.5f);
            prt.anchorMax = new Vector2(0f, 0.5f);
            prt.pivot = new Vector2(0.5f, 0.5f);
            prt.sizeDelta = new Vector2(9f, 9f);
            prt.anchoredPosition = new Vector2(6f, 0f);
            prt.localRotation = Quaternion.Euler(0f, 0f, 45f);

            var nameTmp = NativeCoopTheme.CreateText(rowGo.transform, "Name", "", 18f, NativeCoopTheme.TextPrimary, TextAlignmentOptions.MidlineLeft);
            var nrt = nameTmp.rectTransform;
            nrt.anchorMin = new Vector2(0f, 0f);
            nrt.anchorMax = new Vector2(0.58f, 1f);
            nrt.offsetMin = new Vector2(20f, 0f);
            nrt.offsetMax = Vector2.zero;

            // Mini O2 bar (shown in Blue Hole)
            var o2Bg = NativeCoopTheme.CreateSlicedImage(rowGo.transform, "O2Bar", NativeCoopTheme.OceanSubPanelSprite);
            var ort = o2Bg.rectTransform;
            ort.anchorMin = new Vector2(0.58f, 0.5f);
            ort.anchorMax = new Vector2(0.82f, 0.5f);
            ort.pivot = new Vector2(0.5f, 0.5f);
            ort.sizeDelta = new Vector2(0f, 12f);
            ort.anchoredPosition = Vector2.zero;

            var o2Fill = NativeCoopTheme.CreateSlicedImage(o2Bg.transform, "Fill", NativeCoopTheme.SolidWhiteSprite, NativeCoopTheme.TextCyan);
            o2Fill.type = Image.Type.Filled;
            o2Fill.fillMethod = Image.FillMethod.Horizontal;
            o2Fill.fillAmount = 1f;
            NativeCoopTheme.StretchFill(o2Fill.rectTransform, 2, 2, 2, 2);

            var rightTmp = NativeCoopTheme.CreateText(rowGo.transform, "Right", "", 16f, NativeCoopTheme.TextMuted, TextAlignmentOptions.MidlineRight);
            var rgRt = rightTmp.rectTransform;
            rgRt.anchorMin = new Vector2(0.56f, 0f);
            rgRt.anchorMax = new Vector2(1f, 1f);
            rgRt.offsetMin = Vector2.zero;
            rgRt.offsetMax = Vector2.zero;

            rowGo.SetActive(false);
            _partyRows.Add(new PartyRowWidgets
            {
                Root = rowGo,
                RolePip = pip,
                NameText = nameTmp,
                RightText = rightTmp,
                O2BarRoot = o2Bg.gameObject,
                O2Fill = o2Fill
            });
        }
    }

    private void BuildChatToast(Transform parent)
    {
        var toast = NativeCoopTheme.CreateSlicedImage(parent, "CoopChatToast", NativeCoopTheme.OceanSubPanelSprite);
        _chatToastRoot = toast.gameObject;
        _chatToastRect = toast.rectTransform;
        _chatToastRect.anchorMin = new Vector2(0f, 0f);
        _chatToastRect.anchorMax = new Vector2(0f, 0f);
        _chatToastRect.pivot = new Vector2(0f, 0f);
        _chatToastRect.sizeDelta = new Vector2(390f, 34f);

        // Cyan radio accent bar on the left edge
        var bar = NativeCoopTheme.CreateSlicedImage(toast.transform, "Accent", NativeCoopTheme.SolidWhiteSprite, NativeCoopTheme.CyanBorder);
        bar.type = Image.Type.Simple;
        var brt = bar.rectTransform;
        brt.anchorMin = new Vector2(0f, 0f);
        brt.anchorMax = new Vector2(0f, 1f);
        brt.pivot = new Vector2(0f, 0.5f);
        brt.sizeDelta = new Vector2(4f, -6f);
        brt.anchoredPosition = new Vector2(3f, 0f);

        _chatToastText = NativeCoopTheme.CreateText(toast.transform, "Msg", "", 17f, NativeCoopTheme.TextPrimary, TextAlignmentOptions.MidlineLeft);
        NativeCoopTheme.StretchFill(_chatToastText.rectTransform, 14f, 10f, 2f, 2f);
    }

    private void BuildDownedBanner(Transform parent)
    {
        var bg = NativeCoopTheme.CreateSlicedImage(parent, "CoopDownedBanner", NativeCoopTheme.OceanPanelSprite, new Color(1f, 0.9f, 0.9f, 1f));
        _downedBannerRoot = bg.gameObject;
        var rt = bg.rectTransform;
        rt.anchorMin = new Vector2(0.5f, 1f);
        rt.anchorMax = new Vector2(0.5f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.sizeDelta = new Vector2(640f, 76f);
        rt.anchoredPosition = new Vector2(0f, -28f);

        _downedBannerText = NativeCoopTheme.CreateText(bg.transform, "Text", "", 22f, NativeCoopTheme.TextDanger, TextAlignmentOptions.Center, FontStyles.Bold);
        NativeCoopTheme.StretchFill(_downedBannerText.rectTransform, 16, 16, 8, 8);
    }

    private void BuildVoteBanner(Transform parent)
    {
        var bg = NativeCoopTheme.CreateSlicedImage(parent, "CoopVoteBanner", NativeCoopTheme.OceanPanelSprite);
        _voteBannerRoot = bg.gameObject;
        var rt = bg.rectTransform;
        rt.anchorMin = new Vector2(0.5f, 1f);
        rt.anchorMax = new Vector2(0.5f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.sizeDelta = new Vector2(920f, 52f);
        rt.anchoredPosition = new Vector2(0f, -22f);

        _voteBannerText = NativeCoopTheme.CreateText(bg.transform, "Text", "", 19f, NativeCoopTheme.TextGold, TextAlignmentOptions.Center, FontStyles.Bold);
        NativeCoopTheme.StretchFill(_voteBannerText.rectTransform, 18, 18, 6, 6);
    }

    // ===== CENTERED NATIVE DAVE THE DIVER CO-OP MODAL =====
    private void BuildModalWindow(Transform parent)
    {
        // Subtle ocean scrim backdrop
        var backdrop = NativeCoopTheme.CreateSlicedImage(parent, "CoopModalBackdrop", NativeCoopTheme.SolidWhiteSprite, new Color(0.01f, 0.045f, 0.085f, 0.72f));
        backdrop.type = Image.Type.Simple;
        _modalRoot = backdrop.gameObject;
        NativeCoopTheme.StretchFill(backdrop.rectTransform);

        // Main centered ocean-teal pixel panel
        var panel = NativeCoopTheme.CreateSlicedImage(backdrop.transform, "CoopModalPanel", NativeCoopTheme.OceanPanelSprite);
        var prt = panel.rectTransform;
        prt.anchorMin = new Vector2(0.5f, 0.5f);
        prt.anchorMax = new Vector2(0.5f, 0.5f);
        prt.pivot = new Vector2(0.5f, 0.5f);
        prt.sizeDelta = new Vector2(720f, 600f);
        prt.anchoredPosition = new Vector2(0f, -10f);

        // Signature Dave the Diver two-tone gold nameplate ribbon at top center (exact match to Cobra's nameplate!)
        var ribbon = NativeCoopTheme.CreateSlicedImage(panel.transform, "GoldHeaderRibbon", NativeCoopTheme.GoldPlateSprite);
        var rrt = ribbon.rectTransform;
        rrt.anchorMin = new Vector2(0.5f, 1f);
        rrt.anchorMax = new Vector2(0.5f, 1f);
        rrt.pivot = new Vector2(0.5f, 0.5f);
        rrt.sizeDelta = new Vector2(360f, 48f);
        rrt.anchoredPosition = new Vector2(0f, 4f);

        var titleTxt = NativeCoopTheme.CreateText(ribbon.transform, "Title",
            NativeCoopTheme.L("КООПЕРАТИВ", "CO-OP DIVERS"), 26f, NativeCoopTheme.GoldTextDark, TextAlignmentOptions.Center, FontStyles.Bold);
        NativeCoopTheme.StretchFill(titleTxt.rectTransform);

        // Top tab bar + close [X] button
        var tabBar = new GameObject("TabBar", typeof(RectTransform));
        tabBar.transform.SetParent(panel.transform, false);
        var tbrt = tabBar.GetComponent<RectTransform>();
        tbrt.anchorMin = new Vector2(0f, 1f);
        tbrt.anchorMax = new Vector2(1f, 1f);
        tbrt.pivot = new Vector2(0.5f, 1f);
        tbrt.anchoredPosition = new Vector2(0f, -38f);
        tbrt.sizeDelta = new Vector2(-48f, 42f);

        var tabLobby = NativeCoopTheme.CreatePixelButton(tabBar.transform, "TabLobby", NativeCoopTheme.L("Лобби", "Lobby"), 20f, () => ActiveTab = 0);
        PlaceH(tabLobby.GetComponent<RectTransform>(), 0.00f, 0.29f);
        _tabLobbyImg = tabLobby.GetComponent<Image>();

        var tabChat = NativeCoopTheme.CreatePixelButton(tabBar.transform, "TabChat", NativeCoopTheme.L("Чат", "Chat"), 20f, () => ActiveTab = 1);
        PlaceH(tabChat.GetComponent<RectTransform>(), 0.305f, 0.595f);
        _tabChatImg = tabChat.GetComponent<Image>();

        var tabDiag = NativeCoopTheme.CreatePixelButton(tabBar.transform, "TabDiag", NativeCoopTheme.L("Диагностика", "Diagnostics"), 20f, () => ActiveTab = 2);
        PlaceH(tabDiag.GetComponent<RectTransform>(), 0.61f, 0.90f);
        _tabDiagImg = tabDiag.GetComponent<Image>();

        var closeBtn = NativeCoopTheme.CreatePixelButton(tabBar.transform, "BtnClose", "X", 20f, () => IsVisible = false, NativeCoopTheme.ButtonDangerSprite);
        PlaceH(closeBtn.GetComponent<RectTransform>(), 0.92f, 1.00f);

        // Status strip
        var statusBar = NativeCoopTheme.CreateSlicedImage(panel.transform, "StatusStrip", NativeCoopTheme.OceanSubPanelSprite);
        var sbrt = statusBar.rectTransform;
        sbrt.anchorMin = new Vector2(0f, 1f);
        sbrt.anchorMax = new Vector2(1f, 1f);
        sbrt.pivot = new Vector2(0.5f, 1f);
        sbrt.anchoredPosition = new Vector2(0f, -90f);
        sbrt.sizeDelta = new Vector2(-48f, 34f);

        _statusText = NativeCoopTheme.CreateText(statusBar.transform, "StatusText", "", 18f, NativeCoopTheme.TextCyan, TextAlignmentOptions.MidlineLeft);
        NativeCoopTheme.StretchFill(_statusText.rectTransform, 14f, 14f, 2f, 2f);

        // Content container for tabs
        var content = new GameObject("Content", typeof(RectTransform));
        content.transform.SetParent(panel.transform, false);
        var crt = content.GetComponent<RectTransform>();
        crt.anchorMin = new Vector2(0f, 0f);
        crt.anchorMax = new Vector2(1f, 1f);
        crt.offsetMin = new Vector2(24f, 20f);
        crt.offsetMax = new Vector2(-24f, -134f);

        BuildLobbyTab(content.transform);
        BuildChatTab(content.transform);
        BuildDiagnosticsTab(content.transform);

        ApplyActiveTabVisuals();
    }

    private void BuildLobbyTab(Transform parent)
    {
        _lobbyTabRoot = new GameObject("LobbyTab", typeof(RectTransform));
        _lobbyTabRoot.transform.SetParent(parent, false);
        NativeCoopTheme.StretchFill(_lobbyTabRoot.GetComponent<RectTransform>());

        // Player Name Row
        var nameRow = MakeRow(_lobbyTabRoot.transform, "NameRow", 0f, 40f);
        var nameLbl = NativeCoopTheme.CreateText(nameRow, "Lbl", NativeCoopTheme.L("Имя дайвера:", "Diver Name:"), 19f, NativeCoopTheme.TextGold, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);
        PlaceH(nameLbl.rectTransform, 0f, 0.28f);
        _nameInput = NativeCoopTheme.CreatePixelInput(nameRow, "NameInput", _runtime.DefaultPlayerName, 19f, "Diver");
        PlaceH(_nameInput.GetComponent<RectTransform>(), 0.29f, 1f);

        // --- OFFLINE SECTION ---
        _offlineSection = new GameObject("OfflineSection", typeof(RectTransform));
        _offlineSection.transform.SetParent(_lobbyTabRoot.transform, false);
        var offrt = _offlineSection.GetComponent<RectTransform>();
        offrt.anchorMin = Vector2.zero;
        offrt.anchorMax = Vector2.one;
        offrt.offsetMin = Vector2.zero;
        offrt.offsetMax = new Vector2(0f, -52f);

        var steamBox = NativeCoopTheme.CreateSlicedImage(_offlineSection.transform, "SteamBox", NativeCoopTheme.OceanSubPanelSprite);
        PlaceTopBox(steamBox.rectTransform, 0f, 166f);

        _steamHeader = NativeCoopTheme.CreateText(steamBox.transform, "SteamHdr",
            NativeCoopTheme.L("Steam Лобби (без проброса портов)", "Steam Lobby (No Port Forwarding)"), 19f, NativeCoopTheme.TextGold, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);
        PlaceTopBox(_steamHeader.rectTransform, 10f, 28f, 16f);

        var sBtnRow = MakeRow(steamBox.transform, "SteamBtns", 48f, 44f, 16f);
        _hostSteamFriendsBtn = NativeCoopTheme.CreatePixelButton(sBtnRow, "BtnSteamFriends",
            NativeCoopTheme.L("Создать (Друзья)", "Host Steam (Friends)"), 18f,
            () => _runtime.HostSteamLobby(_nameInput.text, ELobbyType.k_ELobbyTypeFriendsOnly), NativeCoopTheme.ButtonActiveSprite);
        PlaceH(_hostSteamFriendsBtn.GetComponent<RectTransform>(), 0f, 0.49f);

        _hostSteamPublicBtn = NativeCoopTheme.CreatePixelButton(sBtnRow, "BtnSteamPublic",
            NativeCoopTheme.L("Создать (Открытое)", "Host Steam (Public)"), 18f,
            () => _runtime.HostSteamLobby(_nameInput.text, ELobbyType.k_ELobbyTypePublic));
        PlaceH(_hostSteamPublicBtn.GetComponent<RectTransform>(), 0.51f, 1f);

        var sJoinRow = MakeRow(steamBox.transform, "SteamJoin", 104f, 42f, 16f);
        _lobbyIdInput = NativeCoopTheme.CreatePixelInput(sJoinRow, "LobbyIdInput", "", 18f, NativeCoopTheme.L("ID лобби Steam...", "Steam Lobby ID..."));
        PlaceH(_lobbyIdInput.GetComponent<RectTransform>(), 0f, 0.72f);
        _joinSteamBtn = NativeCoopTheme.CreatePixelButton(sJoinRow, "BtnJoinSteam", NativeCoopTheme.L("Войти", "Join"), 18f,
            () => _runtime.JoinSteamLobby(_lobbyIdInput.text, _nameInput.text));
        PlaceH(_joinSteamBtn.GetComponent<RectTransform>(), 0.74f, 1f);

        // Direct UDP Box
        var udpBox = NativeCoopTheme.CreateSlicedImage(_offlineSection.transform, "UdpBox", NativeCoopTheme.OceanSubPanelSprite);
        PlaceTopBox(udpBox.rectTransform, 180f, 160f);

        var udpHdr = NativeCoopTheme.CreateText(udpBox.transform, "UdpHdr",
            NativeCoopTheme.L("Прямое подключение UDP / LAN", "Direct UDP / LAN"), 19f, NativeCoopTheme.TextGold, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);
        PlaceTopBox(udpHdr.rectTransform, 10f, 28f, 16f);

        var udpFields = MakeRow(udpBox.transform, "UdpFields", 46f, 40f, 16f);
        _ipInput = NativeCoopTheme.CreatePixelInput(udpFields, "IpInput", "127.0.0.1", 18f, "IP Address");
        PlaceH(_ipInput.GetComponent<RectTransform>(), 0f, 0.66f);
        _portInput = NativeCoopTheme.CreatePixelInput(udpFields, "PortInput", ProtocolConstants.DefaultUdpPort.ToString(), 18f, "Port");
        PlaceH(_portInput.GetComponent<RectTransform>(), 0.68f, 1f);

        var udpBtns = MakeRow(udpBox.transform, "UdpBtns", 98f, 44f, 16f);
        var hostUdpBtn = NativeCoopTheme.CreatePixelButton(udpBtns, "BtnHostUdp", NativeCoopTheme.L("Создать UDP", "Host UDP"), 18f, () =>
        {
            int p = int.TryParse(_portInput.text, out int v) ? v : ProtocolConstants.DefaultUdpPort;
            _runtime.HostUdp(p, _nameInput.text);
        });
        PlaceH(hostUdpBtn.GetComponent<RectTransform>(), 0f, 0.49f);

        var joinUdpBtn = NativeCoopTheme.CreatePixelButton(udpBtns, "BtnJoinUdp", NativeCoopTheme.L("Подключиться UDP", "Join UDP"), 18f, () =>
        {
            int p = int.TryParse(_portInput.text, out int v) ? v : ProtocolConstants.DefaultUdpPort;
            _runtime.JoinUdp(_ipInput.text, p, _nameInput.text);
        });
        PlaceH(joinUdpBtn.GetComponent<RectTransform>(), 0.51f, 1f);

        // --- ONLINE SECTION ---
        _onlineSection = new GameObject("OnlineSection", typeof(RectTransform));
        _onlineSection.transform.SetParent(_lobbyTabRoot.transform, false);
        var onrt = _onlineSection.GetComponent<RectTransform>();
        onrt.anchorMin = Vector2.zero;
        onrt.anchorMax = Vector2.one;
        onrt.offsetMin = Vector2.zero;
        onrt.offsetMax = new Vector2(0f, -48f);

        _onlineRoleText = NativeCoopTheme.CreateText(_onlineSection.transform, "RoleInfo", "", 18f, NativeCoopTheme.TextPrimary, TextAlignmentOptions.MidlineLeft);
        PlaceTopBox(_onlineRoleText.rectTransform, 0f, 28f);

        var invRow = MakeRow(_onlineSection.transform, "SteamInviteRow", 32f, 38f);
        _steamInviteRow = invRow.gameObject;
        var btnInv = NativeCoopTheme.CreatePixelButton(invRow, "BtnSteamInvite", NativeCoopTheme.L("Пригласить друга Steam", "Invite Steam Friend"), 17f, () =>
        {
            if (_runtime.Session.Transport is SteamNetworkingTransport st) st.OpenSteamInviteOverlay();
        }, NativeCoopTheme.ButtonActiveSprite);
        PlaceH(btnInv.GetComponent<RectTransform>(), 0f, 0.58f);

        var btnCopy = NativeCoopTheme.CreatePixelButton(invRow, "BtnCopyId", NativeCoopTheme.L("Копировать ID", "Copy Lobby ID"), 17f, () =>
        {
            if (_runtime.Session.Transport is SteamNetworkingTransport st && st.CurrentLobbyId.IsValid())
                GUIUtility.systemCopyBuffer = st.CurrentLobbyId.m_SteamID.ToString();
        });
        PlaceH(btnCopy.GetComponent<RectTransform>(), 0.60f, 1f);

        // Roster Box
        var rosterBox = NativeCoopTheme.CreateSlicedImage(_onlineSection.transform, "RosterBox", NativeCoopTheme.OceanSubPanelSprite);
        _rosterBoxRect = rosterBox.rectTransform;
        PlaceTopBox(_rosterBoxRect, 76f, 168f);

        _rosterHeaderText = NativeCoopTheme.CreateText(rosterBox.transform, "RosterHdr", "", 19f, NativeCoopTheme.TextGold, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);
        PlaceTopBox(_rosterHeaderText.rectTransform, 10f, 28f, 16f);

        _rosterBodyText = NativeCoopTheme.CreateText(rosterBox.transform, "RosterBody", "", 18f, NativeCoopTheme.TextPrimary, TextAlignmentOptions.TopLeft);
        _rosterBodyText.textWrappingMode = TextWrappingModes.Normal;
        _rosterBodyText.lineSpacing = 34f;
        var rbrt = _rosterBodyText.rectTransform;
        rbrt.anchorMin = Vector2.zero;
        rbrt.anchorMax = Vector2.one;
        rbrt.offsetMin = new Vector2(16f, 10f);
        rbrt.offsetMax = new Vector2(-16f, -44f);

        // Host Controls
        _hostControlsRoot = new GameObject("HostControls", typeof(RectTransform));
        _hostControlsRoot.transform.SetParent(_onlineSection.transform, false);
        PlaceTopBox(_hostControlsRoot.GetComponent<RectTransform>(), 254f, 94f);

        // Title-screen direct game launch bar (Continue / New Game / Load Save right from Co-op Lobby!)
        var titleLaunchRow = MakeRow(_hostControlsRoot.transform, "HostTitleLaunchRow", 0f, 44f);
        _hostTitleLaunchRow = titleLaunchRow.gameObject;
        _btnTitleContinue = NativeCoopTheme.CreatePixelButton(titleLaunchRow, "BtnCoopContinue",
            NativeCoopTheme.L("Продолжить", "Continue"), 18f,
            () => _runtime.StartCoopContinue(), NativeCoopTheme.ButtonActiveSprite);
        _btnTitleContinueRect = _btnTitleContinue.GetComponent<RectTransform>();
        PlaceH(_btnTitleContinueRect, 0f, 0.36f);

        var btnTitleNew = NativeCoopTheme.CreatePixelButton(titleLaunchRow, "BtnCoopNewGame",
            NativeCoopTheme.L("Новая игра", "New Game"), 18f,
            () => _runtime.StartCoopNewGame(), NativeCoopTheme.ButtonNormalSprite);
        _btnTitleNewRect = btnTitleNew.GetComponent<RectTransform>();
        PlaceH(_btnTitleNewRect, 0.38f, 0.68f);

        var btnTitleLoad = NativeCoopTheme.CreatePixelButton(titleLaunchRow, "BtnCoopLoad",
            NativeCoopTheme.L("Загрузить", "Load"), 18f,
            () => _runtime.OpenCoopLoadSave(), NativeCoopTheme.ButtonNormalSprite);
        _btnTitleLoadRect = btnTitleLoad.GetComponent<RectTransform>();
        PlaceH(_btnTitleLoadRect, 0.70f, 1f);

        // In-game Host controls (shown once inside Boat / Blue Hole / SushiBar / Farm)
        var hRow1 = MakeRow(_hostControlsRoot.transform, "HostRow1", 0f, 42f);
        _hostInGameRow = hRow1.gameObject;
        var btnSyncSave = NativeCoopTheme.CreatePixelButton(hRow1, "BtnSyncSave", NativeCoopTheme.L("Синхр. сейв клиентам", "Sync Save to Clients"), 18f,
            () => _runtime.SyncHostSaveToAllClients());
        PlaceH(btnSyncSave.GetComponent<RectTransform>(), 0f, 0.49f);

        var btnPause = NativeCoopTheme.CreatePixelButton(hRow1, "BtnPause", NativeCoopTheme.L("Пауза мира", "Pause World"), 18f,
            () => _runtime.TimePause.SetHostGlobalPause(!_runtime.TimePause.GlobalPaused));
        PlaceH(btnPause.GetComponent<RectTransform>(), 0.51f, 1f);
        _pauseBtnText = btnPause.GetComponentInChildren<TextMeshProUGUI>();

        var hRow2 = MakeRow(_hostControlsRoot.transform, "HostRow2", 52f, 40f);
        _bossScaleText = NativeCoopTheme.CreateText(hRow2, "BossScaleLbl", "", 18f, NativeCoopTheme.TextPrimary, TextAlignmentOptions.MidlineLeft);
        PlaceH(_bossScaleText.rectTransform, 0f, 0.72f);
        var btnScale = NativeCoopTheme.CreatePixelButton(hRow2, "BtnBossScale", NativeCoopTheme.L("Изменить", "Cycle"), 17f, () =>
        {
            var s = _runtime.Session;
            s.Settings.BossHpScalePerExtraPlayer = s.Settings.BossHpScalePerExtraPlayer switch
            {
                <= 0.01f => 0.5f,
                <= 0.55f => 1.0f,
                _ => 0f
            };
            s.BroadcastLobbyState();
        });
        PlaceH(btnScale.GetComponent<RectTransform>(), 0.74f, 1f);

        // Client Controls
        _clientControlsRoot = new GameObject("ClientControls", typeof(RectTransform));
        _clientControlsRoot.transform.SetParent(_onlineSection.transform, false);
        PlaceTopBox(_clientControlsRoot.GetComponent<RectTransform>(), 254f, 92f);
        var cReadyRow = MakeRow(_clientControlsRoot.transform, "ClientReadyRow", 0f, 44f);
        var btnReady = NativeCoopTheme.CreatePixelButton(cReadyRow, "BtnReady", NativeCoopTheme.L("Готов к погружению!", "Set Ready"), 19f, () =>
        {
            if (_runtime.Session.Peers.TryGetValue(_runtime.Session.LocalPeerId, out var me))
                _runtime.Session.SetLocalReady(!me.IsReady);
        }, NativeCoopTheme.ButtonActiveSprite);
        NativeCoopTheme.StretchFill(btnReady.GetComponent<RectTransform>());
        _readyBtnText = btnReady.GetComponentInChildren<TextMeshProUGUI>();

        _clientWaitHint = NativeCoopTheme.CreateText(_clientControlsRoot.transform, "ClientWaitHint",
            NativeCoopTheme.L("Ожидание запуска игры от Хоста...", "Waiting for Host to launch the game..."),
            17f, NativeCoopTheme.TextMuted, TextAlignmentOptions.Center);
        PlaceTopBox(_clientWaitHint.rectTransform, 52f, 30f);

        // Disconnect Button at bottom
        var discBtn = NativeCoopTheme.CreatePixelButton(_onlineSection.transform, "BtnDisconnect",
            NativeCoopTheme.L("Отключиться / Выйти из лобби", "Disconnect / Leave Lobby"), 19f,
            () => _runtime.DisconnectSession("User left lobby"), NativeCoopTheme.ButtonDangerSprite);
        var drt = discBtn.GetComponent<RectTransform>();
        drt.anchorMin = new Vector2(0f, 0f);
        drt.anchorMax = new Vector2(1f, 0f);
        drt.pivot = new Vector2(0.5f, 0f);
        drt.sizeDelta = new Vector2(0f, 44f);
        drt.anchoredPosition = Vector2.zero;
    }

    private void BuildChatTab(Transform parent)
    {
        _chatTabRoot = new GameObject("ChatTab", typeof(RectTransform));
        _chatTabRoot.transform.SetParent(parent, false);
        NativeCoopTheme.StretchFill(_chatTabRoot.GetComponent<RectTransform>());

        var chatBox = NativeCoopTheme.CreateSlicedImage(_chatTabRoot.transform, "ChatLogBox", NativeCoopTheme.OceanSubPanelSprite);
        var cbrt = chatBox.rectTransform;
        cbrt.anchorMin = Vector2.zero;
        cbrt.anchorMax = Vector2.one;
        cbrt.offsetMin = new Vector2(0f, 52f);
        cbrt.offsetMax = Vector2.zero;

        _chatBodyText = NativeCoopTheme.CreateText(chatBox.transform, "ChatBody", "", 18f, NativeCoopTheme.TextPrimary, TextAlignmentOptions.TopLeft);
        _chatBodyText.textWrappingMode = TextWrappingModes.Normal;
        _chatBodyText.lineSpacing = 28f;
        NativeCoopTheme.StretchFill(_chatBodyText.rectTransform, 16f, 16f, 12f, 12f);

        var sendRow = new GameObject("SendRow", typeof(RectTransform));
        sendRow.transform.SetParent(_chatTabRoot.transform, false);
        var srrt = sendRow.GetComponent<RectTransform>();
        srrt.anchorMin = new Vector2(0f, 0f);
        srrt.anchorMax = new Vector2(1f, 0f);
        srrt.pivot = new Vector2(0.5f, 0f);
        srrt.sizeDelta = new Vector2(0f, 42f);

        _chatInput = NativeCoopTheme.CreatePixelInput(sendRow.transform, "ChatInput", "", 18f, NativeCoopTheme.L("Сообщение отряду...", "Message party..."));
        PlaceH(_chatInput.GetComponent<RectTransform>(), 0f, 0.78f);
        _chatInput.onSubmit.AddListener(txt =>
        {
            if (!string.IsNullOrWhiteSpace(txt))
            {
                _runtime.Session.SendChat(txt);
                _chatInput.text = string.Empty;
                _chatInput.ActivateInputField();
            }
        });

        var btnSend = NativeCoopTheme.CreatePixelButton(sendRow.transform, "BtnSend", NativeCoopTheme.L("Отправить", "Send"), 18f, () =>
        {
            if (!string.IsNullOrWhiteSpace(_chatInput.text))
            {
                _runtime.Session.SendChat(_chatInput.text);
                _chatInput.text = string.Empty;
            }
        }, NativeCoopTheme.ButtonActiveSprite);
        PlaceH(btnSend.GetComponent<RectTransform>(), 0.80f, 1f);
    }

    private void BuildDiagnosticsTab(Transform parent)
    {
        _diagTabRoot = new GameObject("DiagTab", typeof(RectTransform));
        _diagTabRoot.transform.SetParent(parent, false);
        NativeCoopTheme.StretchFill(_diagTabRoot.GetComponent<RectTransform>());

        var sumBox = NativeCoopTheme.CreateSlicedImage(_diagTabRoot.transform, "DiagSummaryBox", NativeCoopTheme.OceanSubPanelSprite);
        PlaceTopBox(sumBox.rectTransform, 0f, 142f);

        _diagSummaryText = NativeCoopTheme.CreateText(sumBox.transform, "DiagSummary", "", 17f, NativeCoopTheme.TextPrimary, TextAlignmentOptions.TopLeft);
        _diagSummaryText.textWrappingMode = TextWrappingModes.Normal;
        _diagSummaryText.lineSpacing = 30f;
        NativeCoopTheme.StretchFill(_diagSummaryText.rectTransform, 16f, 16f, 10f, 12f);

        var modBox = NativeCoopTheme.CreateSlicedImage(_diagTabRoot.transform, "DiagModulesBox", NativeCoopTheme.OceanSubPanelSprite);
        var mbrt = modBox.rectTransform;
        mbrt.anchorMin = Vector2.zero;
        mbrt.anchorMax = Vector2.one;
        mbrt.offsetMin = Vector2.zero;
        mbrt.offsetMax = new Vector2(0f, -152f);

        // Two-column aligned module grid (6 left + 6 right) with generous pixel line spacing
        _diagModulesLeftText = NativeCoopTheme.CreateText(modBox.transform, "DiagModulesLeft", "", 17f, NativeCoopTheme.TextPrimary, TextAlignmentOptions.TopLeft);
        _diagModulesLeftText.textWrappingMode = TextWrappingModes.Normal;
        _diagModulesLeftText.lineSpacing = 36f;
        var lrt = _diagModulesLeftText.rectTransform;
        lrt.anchorMin = new Vector2(0f, 0f);
        lrt.anchorMax = new Vector2(0.50f, 1f);
        lrt.offsetMin = new Vector2(18f, 12f);
        lrt.offsetMax = new Vector2(-8f, -14f);

        _diagModulesRightText = NativeCoopTheme.CreateText(modBox.transform, "DiagModulesRight", "", 17f, NativeCoopTheme.TextPrimary, TextAlignmentOptions.TopLeft);
        _diagModulesRightText.textWrappingMode = TextWrappingModes.Normal;
        _diagModulesRightText.lineSpacing = 36f;
        var rrt2 = _diagModulesRightText.rectTransform;
        rrt2.anchorMin = new Vector2(0.50f, 0f);
        rrt2.anchorMax = new Vector2(1f, 1f);
        rrt2.offsetMin = new Vector2(14f, 12f);
        rrt2.offsetMax = new Vector2(-14f, -14f);
    }

    private void ApplyActiveTabVisuals()
    {
        if (_lobbyTabRoot == null) return;
        _lobbyTabRoot.SetActive(_activeTab == 0);
        _chatTabRoot.SetActive(_activeTab == 1);
        _diagTabRoot.SetActive(_activeTab == 2);

        _tabLobbyImg.sprite = _activeTab == 0 ? NativeCoopTheme.ButtonActiveSprite : NativeCoopTheme.ButtonNormalSprite;
        _tabChatImg.sprite = _activeTab == 1 ? NativeCoopTheme.ButtonActiveSprite : NativeCoopTheme.ButtonNormalSprite;
        _tabDiagImg.sprite = _activeTab == 2 ? NativeCoopTheme.ButtonActiveSprite : NativeCoopTheme.ButtonNormalSprite;
    }

    private void RefreshModalNow()
    {
        if (_modalRoot == null) return;
        var session = _runtime.Session;
        _statusText.text = $"{NativeCoopTheme.L("Статус:", "Status:")} <color=#F1F8FE>{_runtime.LastStatus}</color>";

        if (_activeTab == 0)
        {
            bool offline = session.Role == SessionRole.Offline;
            _offlineSection.SetActive(offline);
            _onlineSection.SetActive(!offline);

            if (offline)
            {
                bool steamOk = SteamNetworkingTransport.IsSteamAvailable();
                _hostSteamFriendsBtn.interactable = steamOk;
                _hostSteamPublicBtn.interactable = steamOk;
                _joinSteamBtn.interactable = steamOk;
                _steamHeader.text = steamOk
                    ? NativeCoopTheme.L("Steam Лобби (рекомендуется)", "Steam Lobby (Recommended)")
                    : NativeCoopTheme.L("Steam недоступен — используйте Direct UDP", "Steam Unavailable — Use Direct UDP");
            }
            else
            {
                _onlineRoleText.text = $"{NativeCoopTheme.L("Роль:", "Role:")} <color=#FFDA52><b>{session.Role}</b></color>   |   <color=#5DE3FC>{session.Transport.EndpointSummary}</color>";
                bool hasSteamLobby = session.Transport is SteamNetworkingTransport st && st.CurrentLobbyId.IsValid();
                _steamInviteRow.SetActive(hasSteamLobby);
                if (_rosterBoxRect != null)
                    PlaceTopBox(_rosterBoxRect, hasSteamLobby ? 78f : 38f, hasSteamLobby ? 166f : 206f);

                _rosterHeaderText.text = $"{NativeCoopTheme.L("Игроки", "Players")} ({session.Peers.Count}/{session.Settings.MaxPlayers})";
                var sb = new StringBuilder();
                foreach (var m in session.Peers.Values)
                {
                    string role = m.IsHost ? $" <color=#FFDA52>[{NativeCoopTheme.L("ХОСТ", "HOST")}]</color>" : "";
                    string rdy = m.IsReady ? $" <color=#70F6B0>[{NativeCoopTheme.L("ГОТОВ", "READY")}]</color>" : $" <color=#FFCC66>[{NativeCoopTheme.L("ЖДЁТ", "WAIT")}]</color>";
                    string sav = m.SaveSynced ? $" <color=#5DE3FC>[{NativeCoopTheme.L("СЕЙВ", "SAVE")}]</color>" : "";
                    sb.AppendLine($"• <b>{m.Name}</b>{role}{rdy}{sav}  <color=#9EC7DE>— {FormatShortScene(m.CurrentScene)} ({m.PingMs}ms)</color>");
                }
                _rosterBodyText.text = sb.ToString().TrimEnd();

                bool isHost = session.Role == SessionRole.Host;
                bool onTitle = _runtime.IsOnTitleScene();
                _hostControlsRoot.SetActive(isHost);
                _clientControlsRoot.SetActive(!isHost);
                if (isHost)
                {
                    if (_hostTitleLaunchRow != null) _hostTitleLaunchRow.SetActive(onTitle);
                    if (_hostInGameRow != null) _hostInGameRow.SetActive(!onTitle);
                    if (onTitle && _btnTitleContinue != null && _btnTitleContinueRect != null && _btnTitleNewRect != null && _btnTitleLoadRect != null)
                    {
                        bool canCont = _runtime.CanContinueTitleSave();
                        _btnTitleContinue.gameObject.SetActive(canCont);
                        if (canCont)
                        {
                            PlaceH(_btnTitleContinueRect, 0f, 0.36f);
                            PlaceH(_btnTitleNewRect, 0.38f, 0.68f);
                            PlaceH(_btnTitleLoadRect, 0.70f, 1f);
                        }
                        else
                        {
                            PlaceH(_btnTitleNewRect, 0f, 0.49f);
                            PlaceH(_btnTitleLoadRect, 0.51f, 1f);
                        }
                    }
                    _pauseBtnText.text = _runtime.TimePause.GlobalPaused
                        ? NativeCoopTheme.L("Снять паузу", "Resume World")
                        : NativeCoopTheme.L("Пауза мира", "Pause World");
                    _bossScaleText.text = $"{NativeCoopTheme.L("HP боссов:", "Boss HP Scale:")} <color=#FFDA52><b>+{session.Settings.BossHpScalePerExtraPlayer * 100f:F0}%</b></color> / {NativeCoopTheme.L("игрок", "extra player")}";
                }
                else if (session.Peers.TryGetValue(session.LocalPeerId, out var me))
                {
                    _readyBtnText.text = me.IsReady
                        ? NativeCoopTheme.L("Отменить готовность", "Set Not Ready")
                        : NativeCoopTheme.L("Готов к погружению!", "Set Ready");
                    if (_clientWaitHint != null)
                        _clientWaitHint.gameObject.SetActive(onTitle);
                }
            }
        }
        else if (_activeTab == 1)
        {
            var sb = new StringBuilder();
            var hist = session.ChatHistory;
            int start = Math.Max(0, hist.Count - 14);
            for (int i = start; i < hist.Count; i++)
                sb.AppendLine($"<color=#5DE3FC><b>{hist[i].Sender}:</b></color> {hist[i].Text}");
            _chatBodyText.text = sb.Length > 0 ? sb.ToString().TrimEnd() : $"<color=#9EC7DE>{NativeCoopTheme.L("Сообщений пока нет...", "No messages yet...")}</color>";
        }
        else
        {
            var reg = _runtime.PatchRegistry;
            _diagSummaryText.text =
                $"Unity: <b>{Application.unityVersion}</b>  |  {NativeCoopTheme.L("Сцена:", "Scene:")} <color=#5DE3FC>{SceneManager.GetActiveScene().name}</color>\n" +
                $"{NativeCoopTheme.L("Патчи HarmonyX:", "HarmonyX Patches:")} <color=#70F6B0><b>{reg.TotalPatchedMethods} bound</b></color>  |  Failed: <b>{reg.FailedModules}</b>  |  SA Bosses: <b>{_runtime.BossSync.DiscoveredSaBossTypes}</b>\n" +
                $"TX={session.PacketsSent}  RX={session.PacketsReceived}  |  Fish={_runtime.FishSync.TrackedFishCount}  Bosses={_runtime.BossSync.TrackedBossCount}\n" +
                $"SaveSync: <color=#5DE3FC>{_runtime.HubAndSaveSync.LastSaveSyncStatus}</color>";

            // Two-column aligned module list (left 6 / right 6)
            var sbL = new StringBuilder();
            var sbR = new StringBuilder();
            var reports = reg.Reports;
            int split = (reports.Count + 1) / 2;
            for (int i = 0; i < reports.Count; i++)
            {
                var r = reports[i];
                string badge = r.Success ? "<color=#70F6B0>[OK]</color>" : "<color=#FF5E5E>[FAIL]</color>";
                string line = $"{badge} <b>{r.ModuleName}</b>: {r.PatchCount}";
                if (i < split) sbL.AppendLine(line);
                else sbR.AppendLine(line);
            }
            _diagModulesLeftText.text = sbL.ToString().TrimEnd();
            _diagModulesRightText.text = sbR.ToString().TrimEnd();
        }
    }

    private void RefreshHudAndToast(double now)
    {
        var session = _runtime.Session;
        var scene = SceneManager.GetActiveScene().name ?? string.Empty;
        bool onTitle = scene.IndexOf("Title", StringComparison.OrdinalIgnoreCase) >= 0;
        bool showHud = session.IsConnected && !onTitle && session.Peers.Count > 1;

        _partyHudRoot.SetActive(showHud);
        if (showHud)
        {
            bool inDive = Singleton<InGameManager>.hasInstance;
            int count = Math.Min(session.Peers.Count, _partyRows.Count);
            float cardHeight = 48f + count * 32f + 6f;
            _partyHudRect.sizeDelta = new Vector2(390f, cardHeight);

            // Unified TOP-LEFT anchoring across ALL gameplay scenes (zero overlap with bottom-left
            // native O2 dial, [Esc] Settings hint, Phone (N) badge, or Boat hull!).
            // In Sushi Bar / Farm / FishFarm, drop neatly below the native Gold counter (-112px).
            bool hasTopLeftGoldHud = scene.IndexOf("Sushi", StringComparison.OrdinalIgnoreCase) >= 0
                || scene.IndexOf("Farm", StringComparison.OrdinalIgnoreCase) >= 0;
            float partyTopY = hasTopLeftGoldHud ? -112f : -20f;
            _partyHudRect.anchorMin = new Vector2(0f, 1f);
            _partyHudRect.anchorMax = new Vector2(0f, 1f);
            _partyHudRect.pivot = new Vector2(0f, 1f);
            _partyHudRect.anchoredPosition = new Vector2(22f, partyTopY);

            _partyHeaderText.text = $"{NativeCoopTheme.L("ОТРЯД", "PARTY")} {session.Peers.Count}/{session.Settings.MaxPlayers}";

            int idx = 0;
            foreach (var p in session.Peers.Values)
            {
                if (idx >= _partyRows.Count) break;
                var row = _partyRows[idx++];
                row.Root.SetActive(true);
                row.RolePip.color = p.IsHost ? NativeCoopTheme.GoldTop : NativeCoopTheme.CyanHighlight;

                string actTag = _runtime.MinigameSync.PeerActivities.TryGetValue(p.PeerId, out var act) && !string.IsNullOrEmpty(act)
                    ? $" <color=#FFDA52>[{act}]</color>"
                    : string.Empty;
                row.NameText.text = $"{p.Name}{actTag}";

                if (inDive && _runtime.DiverSync.Ledger.Divers.TryGetValue(p.PeerId, out var st) && st.MaxOxygen > 0f)
                {
                    row.O2BarRoot.SetActive(true);
                    float pct = Mathf.Clamp01(st.Oxygen / Mathf.Max(1f, st.MaxOxygen));
                    row.O2Fill.fillAmount = st.IsDowned ? 1f : pct;
                    row.O2Fill.color = st.IsDowned || pct < 0.25f ? NativeCoopTheme.TextDanger : NativeCoopTheme.TextCyan;
                    row.RightText.text = st.IsDowned
                        ? $"<color=#FF5E5E><b>{NativeCoopTheme.L("НОКД.", "DOWN!")}</b></color>"
                        : $"<color=#70F6B0>{st.Oxygen:F0}</color>";
                }
                else
                {
                    row.O2BarRoot.SetActive(false);
                    row.RightText.text = FormatShortScene(p.CurrentScene);
                }
            }
            for (int i = idx; i < _partyRows.Count; i++)
                _partyRows[i].Root.SetActive(false);
        }

        // Auto-fading native Radio Chat Toast
        var log = session.ChatHistory;
        if (log.Count > _seenChatCount)
        {
            _seenChatCount = log.Count;
            _lastChatToastTime = now;
        }
        bool showToast = showHud && !_isVisible && log.Count > 0 && (now - _lastChatToastTime <= 8.0);
        _chatToastRoot.SetActive(showToast);
        if (showToast)
        {
            var (sender, text) = log[log.Count - 1];
            _chatToastText.text = $"<color=#5DE3FC><b>{sender}:</b></color> {text}";
            bool hasTopLeftGoldHud = scene.IndexOf("Sushi", StringComparison.OrdinalIgnoreCase) >= 0
                || scene.IndexOf("Farm", StringComparison.OrdinalIgnoreCase) >= 0;
            float partyTopY = hasTopLeftGoldHud ? -112f : -20f;
            _chatToastRect.anchorMin = new Vector2(0f, 1f);
            _chatToastRect.anchorMax = new Vector2(0f, 1f);
            _chatToastRect.pivot = new Vector2(0f, 1f);
            _chatToastRect.anchoredPosition = new Vector2(22f, partyTopY - _partyHudRect.sizeDelta.y - 8f);
        }

        // Co-op Downed Banner
        bool downed = _runtime.DiverSync.IsLocalDowned;
        _downedBannerRoot.SetActive(downed);
        if (downed)
        {
            _downedBannerText.text = CoopLocalization.F(
                "fmt_downed_banner",
                _runtime.DiverSync.LocalDownedTimeRemaining.ToString("F0"));
        }

        // Co-op Lockstep Vote & Party Gate Banner (dialogue votes / dive ready / boat return)
        string voteBanner = !string.IsNullOrEmpty(_runtime.StorySync.ActiveVoteBanner)
            ? _runtime.StorySync.ActiveVoteBanner
            : _runtime.SceneSync.ActivePartyGateBanner;
        bool showVoteBanner = showHud && !downed && !_isVisible && !string.IsNullOrEmpty(voteBanner);
        _voteBannerRoot.SetActive(showVoteBanner);
        if (showVoteBanner)
            _voteBannerText.text = voteBanner;
    }

    private void UpdateOffscreenArrows()
    {
        bool active = _runtime.Session.IsConnected && Singleton<InGameManager>.hasInstance && Camera.main != null;
        int used = 0;

        if (active)
        {
            var cam = Camera.main!;
            var localPos = _runtime.DiverSync.LastLocalPosition;
            var localId = _runtime.Session.LocalPeerId;
            float scaleX = 1920f / Math.Max(1, Screen.width);
            float scaleY = 1080f / Math.Max(1, Screen.height);

            foreach (var kv in _runtime.DiverSync.Ledger.Divers)
            {
                if (kv.Key == localId || kv.Value.IsDead) continue;
                if (kv.Value.SceneName.StartsWith("DR_", StringComparison.OrdinalIgnoreCase)) continue;

                var sp = cam.WorldToScreenPoint(new Vector3(kv.Value.X, kv.Value.Y, localPos.z));
                bool onScreen = sp.z > 0f && sp.x >= 32f && sp.x <= Screen.width - 32f && sp.y >= 32f && sp.y <= Screen.height - 32f;
                if (onScreen) continue;

                float dist = Vector2.Distance(new Vector2(localPos.x, localPos.y), new Vector2(kv.Value.X, kv.Value.Y));
                if (dist < 3.5f) continue;

                var widget = GetOrCreateArrow(used++);
                widget.Root.SetActive(true);
                string name = _runtime.Session.Peers.TryGetValue(kv.Key, out var pi) ? pi.Name : $"Peer#{kv.Key.Value}";
                string dirArrow = sp.x < 32f
                    ? "<color=#FFDA52><<</color> "
                    : (sp.x > Screen.width - 32f
                        ? " <color=#FFDA52>>></color>"
                        : (sp.y < 32f ? "<color=#FFDA52>v</color> " : "<color=#FFDA52>^</color> "));
                bool isLeftOrVert = sp.x <= Screen.width - 32f;
                string txt = isLeftOrVert
                    ? $"{dirArrow}{name} {dist:F0}m"
                    : $"{name} {dist:F0}m{dirArrow}";
                if (kv.Value.IsDowned)
                    txt = $"<color=#FF5E5E><b>{txt} !</b></color>";
                widget.Label.text = txt;
                widget.Bg.color = kv.Value.IsDowned ? new Color(1f, 0.72f, 0.72f, 1f) : Color.white;

                float refX = Mathf.Clamp(sp.x * scaleX, 125f, 1920f - 125f);
                float refY = Mathf.Clamp(sp.y * scaleY, 90f, 1080f - 90f);
                // Keep off-screen arrows clear of the top-left Party HUD card
                if (refX < 440f && refY > 1080f - 230f)
                    refX = 445f;
                widget.Rect.anchoredPosition = new Vector2(refX, refY);
            }
        }

        for (int i = used; i < _arrowPool.Count; i++)
            _arrowPool[i].Root.SetActive(false);
    }

    private OffscreenArrowWidget GetOrCreateArrow(int idx)
    {
        while (_arrowPool.Count <= idx)
        {
            var img = NativeCoopTheme.CreateSlicedImage(_canvasRoot!.transform, $"CoopArrow_{_arrowPool.Count}", NativeCoopTheme.NameplatePillSprite);
            var rt = img.rectTransform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.zero;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(215f, 36f);

            var lbl = NativeCoopTheme.CreateText(img.transform, "Lbl", "", 17f, NativeCoopTheme.TextCyan, TextAlignmentOptions.Center, FontStyles.Bold);
            NativeCoopTheme.StretchFill(lbl.rectTransform, 8f, 8f, 2f, 2f);

            _arrowPool.Add(new OffscreenArrowWidget { Root = img.gameObject, Rect = rt, Bg = img, Label = lbl });
        }
        return _arrowPool[idx];
    }

    private static string FormatShortScene(string scene)
    {
        if (string.IsNullOrEmpty(scene)) return "";
        if (scene.StartsWith("A0", StringComparison.OrdinalIgnoreCase)
            || scene.StartsWith("B0", StringComparison.OrdinalIgnoreCase)
            || scene.IndexOf("BlueHole", StringComparison.OrdinalIgnoreCase) >= 0)
            return NativeCoopTheme.L("Бездна", "Blue Hole");
        return scene switch
        {
            "DR_Title" => NativeCoopTheme.L("Меню", "Title"),
            "DR_Lobby" or "DR_Lobby_Entry" => NativeCoopTheme.L("Лодка", "Boat"),
            "DR_SushiBar" => NativeCoopTheme.L("Суши-бар", "Sushi Bar"),
            "DR_SushiBar_Branch" => NativeCoopTheme.L("Филиал", "Branch"),
            "DR_Farm" => NativeCoopTheme.L("Ферма", "Farm"),
            "DR_FishFarm" => NativeCoopTheme.L("Рыб. ферма", "Fish Farm"),
            "DR_Village" => NativeCoopTheme.L("Деревня", "Village"),
            _ => scene.Replace("DR_BlueHole_", "").Replace("DR_", "")
        };
    }

    private static RectTransform MakeRow(Transform parent, string name, float topOffset, float height, float sidePad = 0f)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        var rt = go.GetComponent<RectTransform>();
        PlaceTopBox(rt, topOffset, height, sidePad);
        return rt;
    }

    private static void PlaceTopBox(RectTransform rt, float topOffset, float height, float sidePad = 0f)
    {
        rt.anchorMin = new Vector2(0f, 1f);
        rt.anchorMax = new Vector2(1f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.anchoredPosition = new Vector2(0f, -topOffset);
        rt.sizeDelta = new Vector2(-sidePad * 2f, height);
    }

    private static void PlaceH(RectTransform rt, float xMin, float xMax)
    {
        rt.anchorMin = new Vector2(xMin, 0f);
        rt.anchorMax = new Vector2(xMax, 1f);
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;
    }
}
