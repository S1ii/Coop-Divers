using System;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Plugin.Bootstrap;
using CoopDivers.Plugin.Sync;
using CoopDivers.Plugin.Transport;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoopDivers.Plugin.UI;

/// <summary>
/// Clean, responsive Co-op Lobby, Steam Invite, Roster, Chat, HUD, and Diagnostics UI (toggle with F8).
/// </summary>
public sealed class LobbyMenuUI
{
    private readonly CoopRuntimeBehaviour _runtime;
    private Rect _windowRect = new(24, 24, 460, 520);
    private int _activeTab;
    private string _directIp = "127.0.0.1";
    private string _portText = ProtocolConstants.DefaultUdpPort.ToString();
    private string _lobbyIdInput = string.Empty;
    private string _playerNameInput = string.Empty;
    private string _chatInput = string.Empty;
    private Vector2 _chatScroll;
    private Vector2 _diagScroll;

    public bool IsVisible { get; set; }

    public LobbyMenuUI(CoopRuntimeBehaviour runtime)
    {
        _runtime = runtime;
        _playerNameInput = runtime.DefaultPlayerName;
    }

    public void OnUpdate()
    {
        if (SilentBackgroundMode.IsActive) return;
        if (Input.GetKeyDown(KeyCode.F8))
            IsVisible = !IsVisible;
    }

    public void OnGUI()
    {
        if (SilentBackgroundMode.IsActive) return;

        var scene = SceneManager.GetActiveScene().name ?? string.Empty;
        if (!IsVisible)
        {
            DrawCompactPill(scene);
            if (_runtime.Session.IsConnected)
                DrawPartyHud();
            return;
        }

        _windowRect = GUI.Window(202612, _windowRect, DrawWindow, $"Coop Divers v2 (Unity 6 Mono) — F8");
        if (_runtime.Session.IsConnected)
            DrawPartyHud();
    }

    private void DrawCompactPill(string scene)
    {
        bool onTitle = scene.IndexOf("Title", StringComparison.OrdinalIgnoreCase) >= 0;
        var rect = onTitle ? new Rect(20, 20, 230, 36) : new Rect(14, 14, 185, 28);
        string label = _runtime.Session.IsConnected
            ? $"Co-op: {_runtime.Session.Peers.Count}P ({_runtime.Session.Role}) [F8]"
            : (onTitle ? "Open Co-op Lobby [F8]" : "Co-op [F8]");

        if (GUI.Button(rect, label))
            IsVisible = true;
    }

    private void DrawPartyHud()
    {
        var peers = _runtime.Session.Peers;
        if (peers.Count <= 1) return;

        float h = 26 + peers.Count * 24;
        var box = new Rect(Screen.width - 260, 14, 246, h);
        GUI.Box(box, "Co-op Party");
        float y = box.y + 22;
        foreach (var p in peers.Values)
        {
            string tag = p.IsHost ? "[H]" : "[C]";
            string o2 = string.Empty;
            if (_runtime.DiverSync.Ledger.Divers.TryGetValue(p.PeerId, out var st) && st.MaxOxygen > 0)
                o2 = st.IsDowned ? " DOWNED!" : $" O2:{st.Oxygen:F0}";
            GUI.Label(new Rect(box.x + 8, y, box.width - 16, 22), $"{tag} {p.Name}{o2} | {p.CurrentScene}");
            y += 22;
        }
    }

    private void DrawWindow(int id)
    {
        GUILayout.BeginHorizontal();
        if (GUILayout.Toggle(_activeTab == 0, "Lobby", "Button")) _activeTab = 0;
        if (GUILayout.Toggle(_activeTab == 1, "Chat", "Button")) _activeTab = 1;
        if (GUILayout.Toggle(_activeTab == 2, "Diagnostics", "Button")) _activeTab = 2;
        if (GUILayout.Button("X", GUILayout.Width(28))) IsVisible = false;
        GUILayout.EndHorizontal();

        GUILayout.Space(6);
        GUILayout.Label($"Status: {_runtime.LastStatus}");
        GUILayout.Space(4);

        if (_activeTab == 0) DrawLobbyTab();
        else if (_activeTab == 1) DrawChatTab();
        else DrawDiagnosticsTab();

        GUI.DragWindow(new Rect(0, 0, 10000, 24));
    }

    private void DrawLobbyTab()
    {
        var session = _runtime.Session;

        GUILayout.BeginHorizontal();
        GUILayout.Label("Name:", GUILayout.Width(55));
        _playerNameInput = GUILayout.TextField(_playerNameInput, 32);
        GUILayout.EndHorizontal();

        if (session.Role == SessionRole.Offline)
        {
            GUILayout.Space(6);
            bool steamOk = SteamNetworkingTransport.IsSteamAvailable();
            GUILayout.Label(steamOk ? "=== Steam Lobby (Recommended — No Port Forward) ===" : "=== Steam Unavailable (Use Direct UDP) ===");

            GUI.enabled = steamOk;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Host Steam (Friends)"))
                _runtime.HostSteamLobby(_playerNameInput, ELobbyType.k_ELobbyTypeFriendsOnly);
            if (GUILayout.Button("Host Steam (Public)"))
                _runtime.HostSteamLobby(_playerNameInput, ELobbyType.k_ELobbyTypePublic);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Lobby ID:", GUILayout.Width(65));
            _lobbyIdInput = GUILayout.TextField(_lobbyIdInput);
            if (GUILayout.Button("Join", GUILayout.Width(65)))
                _runtime.JoinSteamLobby(_lobbyIdInput, _playerNameInput);
            GUILayout.EndHorizontal();
            GUI.enabled = true;

            GUILayout.Space(8);
            GUILayout.Label("=== Direct UDP / LAN ===");
            GUILayout.BeginHorizontal();
            GUILayout.Label("IP:", GUILayout.Width(26));
            _directIp = GUILayout.TextField(_directIp, GUILayout.Width(130));
            GUILayout.Label("Port:", GUILayout.Width(36));
            _portText = GUILayout.TextField(_portText, GUILayout.Width(65));
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            int port = int.TryParse(_portText, out int p) ? p : ProtocolConstants.DefaultUdpPort;
            if (GUILayout.Button("Host UDP"))
                _runtime.HostUdp(port, _playerNameInput);
            if (GUILayout.Button("Join UDP"))
                _runtime.JoinUdp(_directIp, port, _playerNameInput);
            GUILayout.EndHorizontal();
        }
        else
        {
            GUILayout.Label($"Role: {session.Role} | Endpoint: {session.Transport.EndpointSummary}");

            if (session.Transport is SteamNetworkingTransport steamTr && steamTr.CurrentLobbyId.IsValid())
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Invite Steam Friend"))
                    steamTr.OpenSteamInviteOverlay();
                if (GUILayout.Button("Copy Lobby ID"))
                    GUIUtility.systemCopyBuffer = steamTr.CurrentLobbyId.m_SteamID.ToString();
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(6);
            GUILayout.Label($"Players ({session.Peers.Count}/{session.Settings.MaxPlayers}):");
            foreach (var member in session.Peers.Values)
            {
                string ready = member.IsReady ? "[READY]" : "[...]";
                string save = member.SaveSynced ? "[SAVE OK]" : "";
                GUILayout.Label($"  • {member.Name} {(member.IsHost ? "(Host)" : "")} {ready} {save} — {member.CurrentScene} ({member.PingMs}ms)");
            }

            GUILayout.Space(6);
            if (session.Role == SessionRole.Host)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Sync Save to Clients"))
                    _runtime.SyncHostSaveToAllClients();
                if (GUILayout.Button(_runtime.TimePause.GlobalPaused ? "Resume World" : "Pause World"))
                    _runtime.TimePause.SetHostGlobalPause(!_runtime.TimePause.GlobalPaused);
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.Label($"Boss HP Scale: +{session.Settings.BossHpScalePerExtraPlayer * 100f:F0}%/player");
                if (GUILayout.Button("Cycle", GUILayout.Width(65)))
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
                if (GUILayout.Button(me.IsReady ? "Set Not Ready" : "Set Ready"))
                    session.SetLocalReady(!me.IsReady);
            }

            GUILayout.Space(8);
            if (GUILayout.Button("Disconnect / Leave Lobby"))
                _runtime.DisconnectSession("User left lobby");
        }
    }

    private void DrawChatTab()
    {
        _chatScroll = GUILayout.BeginScrollView(_chatScroll, GUILayout.Height(330));
        foreach (var (sender, text) in _runtime.Session.ChatHistory)
            GUILayout.Label($"<b>{sender}:</b> {text}");
        GUILayout.EndScrollView();

        GUILayout.BeginHorizontal();
        _chatInput = GUILayout.TextField(_chatInput);
        if (GUILayout.Button("Send", GUILayout.Width(65)) && !string.IsNullOrWhiteSpace(_chatInput))
        {
            _runtime.Session.SendChat(_chatInput);
            _chatInput = string.Empty;
        }
        GUILayout.EndHorizontal();
    }

    private void DrawDiagnosticsTab()
    {
        var reg = _runtime.PatchRegistry;
        GUILayout.Label($"Unity: {Application.unityVersion} | Scene: {SceneManager.GetActiveScene().name}");
        GUILayout.Label($"Patches: {reg.TotalPatchedMethods} bound | Failed modules: {reg.FailedModules}");
        GUILayout.Label($"Packets: TX={_runtime.Session.PacketsSent} RX={_runtime.Session.PacketsReceived}");
        GUILayout.Label($"Tracked: Fish={_runtime.FishSync.TrackedFishCount} Bosses={_runtime.BossSync.TrackedBossCount} (SA types: {_runtime.BossSync.DiscoveredSaBossTypes})");
        GUILayout.Label($"SaveSync: {_runtime.HubAndSaveSync.LastSaveSyncStatus}");

        _diagScroll = GUILayout.BeginScrollView(_diagScroll, GUILayout.Height(250));
        foreach (var r in reg.Reports)
        {
            string icon = r.Success ? "[OK]" : "[FAIL]";
            GUILayout.Label($"{icon} {r.ModuleName}: {r.PatchCount} patch(es) {r.Error}");
        }
        GUILayout.EndScrollView();
    }
}
