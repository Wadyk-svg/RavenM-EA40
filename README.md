# RavenM (EA40+ Port + Direct IP)

Community port of the **RavenM** multiplayer mod (originally by [iliadsh/RavenM](https://github.com/iliadsh/RavenM)) updated for **Ravenfield Early Access Build 40 (EA40)** with added **Direct IP / LAN** support.

## What's Changed
- **EA40 API Compatibility**: Updated UI, game mode, weapon/vehicle slot, and mutator configuration hooks (`InstantActionConfigMenu`, `TeamInfo.vehicleSlot`/`turretSlot`, `WeaponCollectionInfo`, `GameModeParameters`, `MutatorEntryData`, `ConfigurationData`, `Destructible.Shatter`).
- **Safe Patch Loading**: Switched from monolithic `Harmony.PatchAll` to per-class patching with isolated error logging and null-safety guards during mod loading.
- **Direct IP / LAN Mode (`DirectNetTransport`)**: Automatically activates when Steam is not initialized (useful for LAN, Radmin VPN, ZeroTier, or local multi-instance testing).
- **UI Convenience**: Added a clickable **`RAVENM (M)`** button on the `PLAY → INSTANT ACTION` screen.

## Installation (Players)
1. Install **BepInEx 5.4.x (x64)** into your Ravenfield root folder (*BepInEx 6 is not supported*).
2. Download `RavenM-v0.7-EA40.zip` from the **Releases** page and extract it into your Ravenfield root folder so the file is located at:
   `BepInEx/plugins/RavenM.dll`
3. Launch Ravenfield, go to **`PLAY`** (`INSTANT ACTION`), and click **`RAVENM (M)`** (or press **`M`**).

## Network Modes
- **Steam Mode (Default on Steam)**: Uses Steam Matchmaking lobbies, Steam Networking Sockets (P2P/Relay), automatic Steam Workshop mod syncing, and Steam VOIP.
- **Direct IP / LAN Mode (Non-Steam / Offline)**: Uses built-in TCP (`NoDelay`) transport.
  - **Host**: `RAVENM (M)` → `HOST` → set port (default `7777`) → `START`.
  - **Client**: `RAVENM (M)` → `JOIN` → `DIRECT CONNECT` → enter `IP:Port` (e.g. `127.0.0.1:7777`) → `CONNECT`.

## Building from Source
1. Copy the game's managed DLLs from `ravenfield_Data/Managed/` into `RavenM/libs/`.
2. Run:
   ```bash
   dotnet build RavenM/RavenM.csproj -c Release
   ```
3. Output will be at `RavenM/bin/Release/net46/RavenM.dll`.

## Credits & License
Based on [iliadsh/RavenM](https://github.com/iliadsh/RavenM) by ABigPickle.  
Licensed under the **MIT License** — see [LICENSE](LICENSE).
