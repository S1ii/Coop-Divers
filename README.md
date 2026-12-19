# Coop Divers v2 (Unity 6 Mono Rewrite)

Clean-slate co-op multiplayer rewrite for **Dave the Diver** (`Unity 6000.0.83f1 Mono`, `netstandard2.1`) built on **BepInEx 6 Mono** + **HarmonyX** + **SteamNetworkingSockets / SteamMatchmaking** (2–4+ players).

## Architecture

```text
CoopDivers.sln
├── src/CoopDivers.Core/        # Pure .NET (netstandard2.1), zero Unity/BepInEx deps
│   ├── Protocol/               # Versioned binary framing (DTD2) + typed packets
│   ├── Transport/              # ITransport, UdpMultiPeerTransport (N-player), SimulatedNetwork
│   ├── Session/                # CoopSession (Host/Client, 2..8 players, lobby, chat, heartbeat)
│   └── World/                  # Authoritative ledgers: SceneRoadmap (split-depth union),
│                               # WorldInteraction, Fish, Boss (HP scaling), SushiBar, Diver, SaveBundle (SHA-256)
├── src/CoopDivers.Plugin/      # Unity 6 Mono BepInEx 6 plugin
│   ├── Bootstrap/              # Plugin, CoopRuntimeBehaviour, HarmonyPatchRegistry, SilentBackgroundMode, LiveTestBridge
│   ├── Transport/              # SteamNetworkingTransport (Steam Lobbies + Valve SDR Relay + Invite Overlay)
│   ├── UI/                     # LobbyMenuUI (F8 Lobby, Steam Invite, Direct UDP, Roster, Chat, HUD, Diagnostics)
│   └── Sync/                   # TimePause, Scene, Diver/Avatar/Revive, World, Fish, Boss (Classic + SA), SushiBar, Save, Story
└── tests/
    ├── CoopDivers.Core.Tests/  # Fast xUnit unit + multi-peer simulation + real UDP tests
    └── CoopDivers.E2E/         # One-command silent background live-game E2E test runner (run-e2e.ps1)
```

## Quick Start

### 1. Prerequisites
- Licensed Steam copy of **Dave the Diver** (Unity 6 Mono build).
- **BepInEx 6 Bleeding Edge (`BepInEx-Unity.Mono-win-x64`)** extracted into the game folder.
- `.NET 8+ SDK`.

### 2. Build & Deploy
```powershell
dotnet build src/CoopDivers.Plugin/CoopDivers.Plugin.csproj -c Release -p:DeployPlugin=true
```

### 3. Run Fast Unit & Multi-Peer Tests
```powershell
dotnet test tests/CoopDivers.Core.Tests/CoopDivers.Core.Tests.csproj
```

### 4. Run Full Silent Background Live-Game E2E Tests
Launches the real `DaveTheDiver.exe` silently & hidden in the background, verifies all HarmonyX patches (including dynamic `SABossBase` controllers), hosts a live 3-player session, exchanges chat & transforms with 2 real UDP clients, and cleans up automatically:
```powershell
.\tests\CoopDivers.E2E\run-e2e.ps1
```

### 5. Play Co-op
1. Launch **Dave the Diver** via Steam.
2. Press **`F8`** (or click **Open Co-op Lobby [F8]** on the title screen).
3. Click **Host Steam (Friends)** -> **Invite Steam Friend** (or share Lobby ID / use Direct UDP).
