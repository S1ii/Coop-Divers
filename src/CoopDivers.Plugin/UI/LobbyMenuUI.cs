using System;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Plugin.Bootstrap;
using CoopDivers.Plugin.Transport;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoopDivers.Plugin.UI;

/// <summary>
/// High-contrast, dark-navy Co-op Lobby, Steam Invite, Roster, Chat, Party HUD, and Diagnostics UI (toggle F8).
/// </summary>
public sealed class LobbyMenuUI
{
    private readonly CoopRuntimeBehaviour _runtime;
    private Rect _windowRect = new(24, 24, 480, 540);
    private int _activeTab;
    private string _directIp = "127.0.0.1";
    private string _portText = ProtocolConstants.DefaultUdpPort.ToString();
    private string _lobbyIdInput = string.Empty;
    private string _playerNameInput = string.Empty;
    private string _chatInput = string.Empty;
    private Vector2 _chatScroll;
    private Vector2 _diagScroll;
    private int _seenChatCount;
    private double _lastChatToastTime = -100.0;

    private GUIStyle? _windowStyle;
    private GUIStyle? _boxStyle;
    private GUIStyle? _buttonStyle;
    private GUIStyle? _tabActiveStyle;
    private GUIStyle? _labelStyle;
    private GUIStyle? _headerStyle;
    private GUIStyle? _fieldStyle;
    private Texture2D? _texBg;
    private Texture2D? _texPanel;
    private Texture2D? _texBtn;
    private Texture2D? _texBtnHover;
    private Texture2D? _texAccent;

    public bool IsVisible { get; set; }
    public int ActiveTab { get => _activeTab; set => _activeTab = Mathf.Clamp(value, 0, 2); }

    public LobbyMenuUI(CoopRuntimeBehaviour runtime)
    {
        _runtime = runtime;
        _playerNameInput = runtime.DefaultPlayerName;
    }

    private void EnsureStyles()
    {
        if (_windowStyle != null && _texBg != null) return;

        _texBg = MakeSolid(new Color(0.04f, 0.09f, 0.16f, 0.94f));
        _texPanel = MakeSolid(new Color(0.07f, 0.14f, 0.24f, 0.92f));
        _texBtn = MakeSolid(new Color(0.11f, 0.23f, 0.38f, 0.96f));
        _texBtnHover = MakeSolid(new Color(0.16f, 0.34f, 0.54f, 0.98f));
        _texAccent = MakeSolid(new Color(0.13f, 0.48f, 0.68f, 0.98f));

        _windowStyle = new GUIStyle(GUI.skin.window)
        {
            fontSize = 14,
            fontStyle = FontStyle.Bold,
            padding = new RectOffset(14, 14, 28, 14)
        };
        _windowStyle.normal.background = _texBg;
        _windowStyle.onNormal.background = _texBg;
        _windowStyle.normal.textColor = new Color(0.35f, 0.88f, 1f);
        _windowStyle.onNormal.textColor = new Color(0.35f, 0.88f, 1f);

        _boxStyle = new GUIStyle(GUI.skin.box)
        {
            fontSize = 13,
            fontStyle = FontStyle.Bold,
            alignment = TextAnchor.UpperLeft,
            padding = new RectOffset(10, 10, 8, 8)
        };
        _boxStyle.normal.background = _texBg;
        _boxStyle.normal.textColor = new Color(0.35f, 0.88f, 1f);

        _buttonStyle = new GUIStyle(GUI.skin.button)
        {
            fontSize = 13,
            fontStyle = FontStyle.Bold,
            padding = new RectOffset(10, 10, 6, 6)
        };
        _buttonStyle.normal.background = _texBtn;
        _buttonStyle.hover.background = _texBtnHover;
        _buttonStyle.active.background = _texAccent;
        _buttonStyle.normal.textColor = Color.white;
        _buttonStyle.hover.textColor = Color.white;

        _tabActiveStyle = new GUIStyle(_buttonStyle);
        _tabActiveStyle.normal.background = _texAccent;
        _tabActiveStyle.hover.background = _texAccent;

        _labelStyle = new GUIStyle(GUI.skin.label)
        {
            fontSize = 13,
            richText = true,
            wordWrap = true
        };
        _labelStyle.normal.textColor = new Color(0.93f, 0.96f, 1f);

        _headerStyle = new GUIStyle(_labelStyle)
        {
            fontStyle = FontStyle.Bold
        };
        _headerStyle.normal.textColor = new Color(1f, 0.86f, 0.38f);

        _fieldStyle = new GUIStyle(GUI.skin.textField)
        {
            fontSize = 13,
            padding = new RectOffset(6, 6, 4, 4)
        };
        _fieldStyle.normal.background = _texPanel;
        _fieldStyle.focused.background = _texPanel;
        _fieldStyle.normal.textColor = Color.white;
        _fieldStyle.focused.textColor = Color.white;
    }

    private static Texture2D MakeSolid(Color c)
    {
        var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
        tex.SetPixel(0, 0, c);
        tex.Apply();
        tex.hideFlags = HideFlags.HideAndDontSave;
        return tex;
    }

    public void OnUpdate()
    {
        if (SilentBackgroundMode.IsActive) return;
        if (Input.GetKeyDown(KeyCode.F8))
            IsVisible = !IsVisible;
    }

    public void OnGUI()
    {
        EnsureStyles();
        var scene = SceneManager.GetActiveScene().name ?? string.Empty;
        bool onTitle = scene.IndexOf("Title", StringComparison.OrdinalIgnoreCase) >= 0;

        if (!IsVisible)
        {
            DrawCompactPill(onTitle);
            if (_runtime.Session.IsConnected)
            {
                DrawPartyHud();
                DrawOffscreenTeammateIndicators();
                DrawDownedBanner();
                DrawLiveChatToast();
            }
            return;
        }

        _windowRect = GUI.Window(202612, _windowRect, DrawWindow, "Coop Divers v2 (Unity 6 Mono) — F8", _windowStyle);

        // On gameplay scenes keep the compact bottom-left Party HUD; on Title skip duplicating roster while Lobby window is open
        if (_runtime.Session.IsConnected && !onTitle)
        {
            DrawPartyHud();
            DrawOffscreenTeammateIndicators();
            DrawDownedBanner();
        }
    }

    private void DrawOffscreenTeammateIndicators()
    {
        if (!Singleton<InGameManager>.hasInstance || Camera.main == null) return;
        var cam = Camera.main;
        var localPos = _runtime.DiverSync.LastLocalPosition;
        var localId = _runtime.Session.LocalPeerId;

        foreach (var kv in _runtime.DiverSync.Ledger.Divers)
        {
            if (kv.Key == localId || kv.Value.IsDead) continue;
            if (kv.Value.SceneName.StartsWith("DR_", StringComparison.OrdinalIgnoreCase)) continue;

            var worldPos = new Vector3(kv.Value.X, kv.Value.Y, localPos.z);
            var sp = cam.WorldToScreenPoint(worldPos);
            bool onScreen = sp.z > 0f && sp.x >= 24f && sp.x <= Screen.width - 24f && sp.y >= 24f && sp.y <= Screen.height - 24f;
            if (onScreen) continue;

            float guiX = Mathf.Clamp(sp.x, 75f, Screen.width - 145f);
            float guiY = Mathf.Clamp(Screen.height - sp.y, 55f, Screen.height - 45f);
            float dist = Vector2.Distance(new Vector2(localPos.x, localPos.y), new Vector2(kv.Value.X, kv.Value.Y));
            string arrow = sp.x < 24f ? "◀ " : (sp.x > Screen.width - 24f ? " ▶" : (sp.y < 24f ? "▼ " : "▲ "));
            string name = _runtime.Session.Peers.TryGetValue(kv.Key, out var pi) ? pi.Name : $"Peer#{kv.Key.Value}";
            string tag = kv.Value.IsDowned ? $"<color=#FF5555>{arrow}{name} DOWN! {dist:F0}m</color>" : $"<color=#5CE1FF>{arrow}{name} {dist:F0}m</color>";
            var r = new Rect(guiX - 70f, guiY - 14f, 150f, 26f);
            GUI.Box(r, string.Empty, _boxStyle);
            GUI.Label(new Rect(r.x + 6f, r.y + 3f, r.width - 12f, 22f), tag, _labelStyle);
        }
    }

    private void DrawDownedBanner()
    {
        if (!_runtime.DiverSync.IsLocalDowned) return;
        var r = new Rect((Screen.width - 460f) * 0.5f, 18f, 460f, 52f);
        GUI.Box(r, string.Empty, _boxStyle);
        GUI.Label(new Rect(r.x + 12f, r.y + 6f, r.width - 24f, 42f),
            $"<b><color=#FF5555>OUT OF OXYGEN — DOWNED!</color></b>\nTeammate can swim close to revive you ({_runtime.DiverSync.LocalDownedTimeRemaining:F0}s)",
            _labelStyle);
    }

    private void DrawLiveChatToast()
    {
        var log = _runtime.Session.ChatHistory;
        double now = Time.unscaledTimeAsDouble;
        if (log.Count > _seenChatCount)
        {
            _seenChatCount = log.Count;
            _lastChatToastTime = now;
        }
        if (log.Count == 0 || now - _lastChatToastTime > 8.0) return;

        int shown = 0;
        float baseY = Screen.height - (30 + _runtime.Session.Peers.Count * 22) - 40f;
        for (int i = log.Count - 1; i >= 0 && shown < 2; i--)
        {
            var (sender, text) = log[i];
            var r = new Rect(14f, baseY - shown * 24f, 345f, 22f);
            GUI.Box(r, string.Empty, _boxStyle);
            GUI.Label(new Rect(r.x + 8f, r.y + 2f, r.width - 16f, 20f), $"<b><color=#5CE1FF>{sender}:</color></b> {text}", _labelStyle);
            shown++;
        }
    }

    private void DrawCompactPill(bool onTitle)
    {
        var rect = onTitle ? new Rect(20, 20, 240, 36) : new Rect(14, 14, 210, 30);
        string label = _runtime.Session.IsConnected
            ? $"Co-op: {_runtime.Session.Peers.Count}P ({_runtime.Session.Role}) [F8]"
            : (onTitle ? "Open Co-op Lobby [F8]" : "Co-op [F8]");

        if (GUI.Button(rect, label, _buttonStyle))
            IsVisible = true;
    }

    private void DrawPartyHud()
    {
        var peers = _runtime.Session.Peers;
        if (peers.Count <= 1) return;

        float h = 30 + peers.Count * 22;
        bool inDive = Singleton<InGameManager>.hasInstance;
        // In Blue Hole, place Party HUD top-left under the [F8] pill so it never touches the bottom-left Oxygen/Depth gauge!
        // On Boat / Sushi Bar / Farm, keep bottom-left (clear of top-left Gold counter & bottom-center Sushi menu).
        float boxY = inDive ? 50f : Screen.height - h - 14f;
        var box = new Rect(14, boxY, 345, h);
        GUI.Box(box, "Co-op Party", _boxStyle);
        float y = box.y + 26;
        foreach (var p in peers.Values)
        {
            string tag = p.IsHost ? "<color=#FFD95A>[H]</color>" : "<color=#5CE1FF>[C]</color>";
            string o2 = string.Empty;
            if (inDive && _runtime.DiverSync.Ledger.Divers.TryGetValue(p.PeerId, out var st) && st.MaxOxygen > 0)
                o2 = st.IsDowned ? " <color=#FF5555>DOWNED!</color>" : $" <color=#7CFFB2>{st.Oxygen:F0} O2</color>";
            string shortScene = p.CurrentScene.Replace("DR_BlueHole_", "BH_");
            string activity = _runtime.MinigameSync.PeerActivities.TryGetValue(p.PeerId, out var act) && !string.IsNullOrEmpty(act)
                ? $" <color=#FFD95A>[{act}]</color>"
                : string.Empty;
            GUI.Label(new Rect(box.x + 10, y, box.width - 20, 22), $"{tag} {p.Name}{o2}{activity} | {shortScene}", _labelStyle);
            y += 22;
        }
    }

    private void DrawWindow(int id)
    {
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Lobby", _activeTab == 0 ? _tabActiveStyle : _buttonStyle)) _activeTab = 0;
        if (GUILayout.Button("Chat", _activeTab == 1 ? _tabActiveStyle : _buttonStyle)) _activeTab = 1;
        if (GUILayout.Button("Diagnostics", _activeTab == 2 ? _tabActiveStyle : _buttonStyle)) _activeTab = 2;
        if (GUILayout.Button("X", _buttonStyle, GUILayout.Width(32))) IsVisible = false;
        GUILayout.EndHorizontal();

        GUILayout.Space(8);
        GUILayout.Label($"<b>Status:</b> {_runtime.LastStatus}", _labelStyle);
        GUILayout.Space(4);

        if (_activeTab == 0) DrawLobbyTab();
        else if (_activeTab == 1) DrawChatTab();
        else DrawDiagnosticsTab();

        GUI.DragWindow(new Rect(0, 0, 10000, 28));
    }

    private void DrawLobbyTab()
    {
        var session = _runtime.Session;

        GUILayout.BeginHorizontal();
        GUILayout.Label("Name:", _labelStyle, GUILayout.Width(55));
        _playerNameInput = GUILayout.TextField(_playerNameInput, 32, _fieldStyle);
        GUILayout.EndHorizontal();

        if (session.Role == SessionRole.Offline)
        {
            GUILayout.Space(8);
            bool steamOk = SteamNetworkingTransport.IsSteamAvailable();
            GUILayout.Label(steamOk ? "Steam Lobby (Recommended — No Port Forward)" : "Steam Unavailable (Use Direct UDP)", _headerStyle);

            GUI.enabled = steamOk;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Host Steam (Friends)", _buttonStyle))
                _runtime.HostSteamLobby(_playerNameInput, ELobbyType.k_ELobbyTypeFriendsOnly);
            if (GUILayout.Button("Host Steam (Public)", _buttonStyle))
                _runtime.HostSteamLobby(_playerNameInput, ELobbyType.k_ELobbyTypePublic);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Lobby ID:", _labelStyle, GUILayout.Width(68));
            _lobbyIdInput = GUILayout.TextField(_lobbyIdInput, _fieldStyle);
            if (GUILayout.Button("Join", _buttonStyle, GUILayout.Width(68)))
                _runtime.JoinSteamLobby(_lobbyIdInput, _playerNameInput);
            GUILayout.EndHorizontal();
            GUI.enabled = true;

            GUILayout.Space(10);
            GUILayout.Label("Direct UDP / LAN", _headerStyle);
            GUILayout.BeginHorizontal();
            GUILayout.Label("IP:", _labelStyle, GUILayout.Width(28));
            _directIp = GUILayout.TextField(_directIp, _fieldStyle, GUILayout.Width(140));
            GUILayout.Label("Port:", _labelStyle, GUILayout.Width(38));
            _portText = GUILayout.TextField(_portText, _fieldStyle, GUILayout.Width(72));
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            int port = int.TryParse(_portText, out int p) ? p : ProtocolConstants.DefaultUdpPort;
            if (GUILayout.Button("Host UDP", _buttonStyle))
                _runtime.HostUdp(port, _playerNameInput);
            if (GUILayout.Button("Join UDP", _buttonStyle))
                _runtime.JoinUdp(_directIp, port, _playerNameInput);
            GUILayout.EndHorizontal();
        }
        else
        {
            GUILayout.Label($"Role: <b>{session.Role}</b> | Endpoint: <color=#5CE1FF>{session.Transport.EndpointSummary}</color>", _labelStyle);

            if (session.Transport is SteamNetworkingTransport steamTr && steamTr.CurrentLobbyId.IsValid())
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Invite Steam Friend", _buttonStyle))
                    steamTr.OpenSteamInviteOverlay();
                if (GUILayout.Button("Copy Lobby ID", _buttonStyle))
                    GUIUtility.systemCopyBuffer = steamTr.CurrentLobbyId.m_SteamID.ToString();
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(8);
            GUILayout.Label($"Players ({session.Peers.Count}/{session.Settings.MaxPlayers})", _headerStyle);
            foreach (var member in session.Peers.Values)
            {
                string ready = member.IsReady ? "<color=#7CFFB2>[READY]</color>" : "<color=#FFCC66>[WAIT]</color>";
                string save = member.SaveSynced ? " <color=#5CE1FF>[SAVE]</color>" : "";
                string roleTag = member.IsHost ? " <color=#FFD95A>(Host)</color>" : "";
                GUILayout.Label($"  • <b>{member.Name}</b>{roleTag} {ready}{save} — {member.CurrentScene} ({member.PingMs}ms)", _labelStyle);
            }

            GUILayout.Space(8);
            if (session.Role == SessionRole.Host)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Sync Save to Clients", _buttonStyle))
                    _runtime.SyncHostSaveToAllClients();
                if (GUILayout.Button(_runtime.TimePause.GlobalPaused ? "Resume World" : "Pause World", _buttonStyle))
                    _runtime.TimePause.SetHostGlobalPause(!_runtime.TimePause.GlobalPaused);
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.Label($"Boss HP Scale: <b>+{session.Settings.BossHpScalePerExtraPlayer * 100f:F0}%</b> / extra player", _labelStyle);
                if (GUILayout.Button("Cycle", _buttonStyle, GUILayout.Width(68)))
                {
                    session.Settings.BossHpScalePerExtraPlayer = session.Settings.BossHpScalePerExtraPlayer switch
                    {
                        <= 0.01f => 0.5f,
                        <= 0.55f => 1.0f,
                        _ => 0f
                    };
                    session.BroadcastLobbyState();
                }
                GUILayout.EndHorizontal();
            }
            else if (session.Peers.TryGetValue(session.LocalPeerId, out var me))
            {
                if (GUILayout.Button(me.IsReady ? "Set Not Ready" : "Set Ready", _buttonStyle))
                    session.SetLocalReady(!me.IsReady);
            }

            GUILayout.Space(10);
            if (GUILayout.Button("Disconnect / Leave Lobby", _buttonStyle))
                _runtime.DisconnectSession("User left lobby");
        }
    }

    private void DrawChatTab()
    {
        _chatScroll = GUILayout.BeginScrollView(_chatScroll, GUILayout.Height(350));
        foreach (var (sender, text) in _runtime.Session.ChatHistory)
            GUILayout.Label($"<color=#5CE1FF><b>{sender}:</b></color> {text}", _labelStyle);
        GUILayout.EndScrollView();

        GUILayout.BeginHorizontal();
        _chatInput = GUILayout.TextField(_chatInput, _fieldStyle);
        if (GUILayout.Button("Send", _buttonStyle, GUILayout.Width(70)) && !string.IsNullOrWhiteSpace(_chatInput))
        {
            _runtime.Session.SendChat(_chatInput);
            _chatInput = string.Empty;
        }
        GUILayout.EndHorizontal();
    }

    private void DrawDiagnosticsTab()
    {
        var reg = _runtime.PatchRegistry;
        GUILayout.Label($"Unity: <b>{Application.unityVersion}</b> | Scene: <color=#5CE1FF>{SceneManager.GetActiveScene().name}</color>", _labelStyle);
        GUILayout.Label($"Patches: <color=#7CFFB2><b>{reg.TotalPatchedMethods} bound</b></color> | Failed modules: <b>{reg.FailedModules}</b>", _labelStyle);
        GUILayout.Label($"Packets: TX={_runtime.Session.PacketsSent}  RX={_runtime.Session.PacketsReceived}", _labelStyle);
        GUILayout.Label($"Tracked: Fish={_runtime.FishSync.TrackedFishCount}  Bosses={_runtime.BossSync.TrackedBossCount} (SA types: {_runtime.BossSync.DiscoveredSaBossTypes})", _labelStyle);
        GUILayout.Label($"SaveSync: {_runtime.HubAndSaveSync.LastSaveSyncStatus}", _labelStyle);

        GUILayout.Space(6);
        GUILayout.Label("HarmonyX Patch Modules", _headerStyle);
        _diagScroll = GUILayout.BeginScrollView(_diagScroll, GUILayout.Height(250));
        foreach (var r in reg.Reports)
        {
            string icon = r.Success ? "<color=#7CFFB2>[OK]</color>" : "<color=#FF5555>[FAIL]</color>";
            GUILayout.Label($"{icon} <b>{r.ModuleName}</b>: {r.PatchCount} patch(es) {r.Error}", _labelStyle);
        }
        GUILayout.EndScrollView();
    }
}
