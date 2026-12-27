# TeamQuests

A server + client mod for **SPT 5.0** that lets a squad of players share quest progress.

> **Beta** — expect rough edges. Back up `SPT_Runtime/user/profiles` before first use.

## Features

- **In-game squad management** — a new **Squad** tab in the Tasks screen. Invite any player on your server, accept or decline invites in a popup, kick members (leader only) and leave a squad. The UI language follows the game language (Chinese or English).
- **Follow the leader** — when you accept an invite, your quest state is backed up and aligned to the leader's current progress. Dialogue / conversation quests (quests with trader conversations / `GlobalVariableValue` conditions) are kept per player, so everyone can still follow their own dialogues and story choices.
- **Sync mode (squad leader can switch it in the Squad tab)** — **Personal dialogues** (default): dialogue-class quests stay per player and ending quests are personal (each player picks their own ending). **Full sync**: dialogue-class quests and dialogue/story variables follow the leader too — the whole squad shares the same story state and ending.
- **Live sharing while in a squad** — quest actions are mirrored to teammates on the server: quests are auto-accepted for teammates who have them unlocked, objective counters take the highest value, completed objectives are shared, finished quests are completed for each player (everyone gets their own rewards), and failed quests are shared. The client plugin hot-refreshes the quest book in the main menu — no relogging needed.
- **In-raid progress via Fika** — when playing together in a Fika 3.0 session, Fika's built-in shared quest progression broadcasts kills / items / locations live (turn on `client.sharedQuestProgression` in the fika-server config, see below). After a raid the server reconciles the reported progress so teammate progress never regresses.
- **Clean exit** — when you leave a squad you choose to keep the squad progress or restore your pre-join snapshot. If you get kicked or the squad dissolves, you are asked on your next login.

## Requirements

- **SPT 5.0.x** (server mod, installed in `SPT_Runtime/user/mods/TeamQuests/`)
- **Client plugin** (`BepInEx/plugins/TeamQuests/TeamQuests.Client.dll`) — every squad member should have the **same client version**
- Optional: **Fika 3.0** for in-raid live sharing

## Installation

1. **Back up `SPT_Runtime/user/profiles`.**
2. Extract the archive into your SPT install folder (the folder that contains `SPT_Runtime/` and `BepInEx/`). The archive contains `SPT_Runtime/user/mods/TeamQuests/` and `BepInEx/plugins/TeamQuests/`.
3. Optional — for Fika in-raid sharing, open `SPT_Runtime/user/mods/fika-server/assets/configs/fika.jsonc` and set `"sharedQuestProgression": true` in the `client` section.
4. Start the server. Server log lines are tagged `[TeamQuests]`.

## Usage

1. Open the **Tasks** screen and switch to the **小队** (Squad) tab next to the quest tabs.
2. Invite another player from the list of profiles on the server. They get a popup to accept or decline.
3. Once in a squad, quest progress is shared automatically.

## Configuration

`SPT_Runtime/user/mods/TeamQuests/config.json`:

| Setting | Default | Description |
| --- | --- | --- |
| `enabled` | `true` | Master switch for quest sharing |
| `logSync` | `true` | Log sync actions to the server console |
| `teams` | `[]` | Optional seed teams (`{ "name", "members": [profileId...] }`). Squads are normally managed in game and stored in `teams.json` next to the DLL. |

## Good to know

- **Dialogues are per player by default.** In Personal dialogues mode, story / conversation quests stay with each player (their non-dialogue objectives are still shared). Switch the squad to Full sync if you want dialogues and story variables to follow the leader.
- **Endings** — with the default mode each player picks their own ending (ending quests are not mirrored). With Full sync the squad shares the ending (everyone is credited with the same ending, rewards included).
- **The mod edits profiles** — teammate quest state is written to their profiles on the server. Pre-join state is backed up by the mod, but keep your own backups.
- **Everyone should use the same client plugin version.**
- Beta: the squad tab UI supports Chinese and English (auto-detected from the game language). SPT 4.x is not supported.

## Building from source

Requires the .NET 10 SDK and a local SPT 5.0 installation (game assemblies are referenced from your own installation and are not redistributed in this repository).

```powershell
# server -> dist/server/TeamQuests.dll (+ config.json)
dotnet build Server/TeamQuests.csproj -c Release -p:SptServerDir="C:\SPT\SPT_Runtime"
# client -> dist/client/TeamQuests.Client.dll
dotnet build Client/TeamQuests.Client.csproj -c Release -p:TarkovDir="C:\SPT"
```

Package layout: `TeamQuests.dll` + `config.json` → `SPT_Runtime/user/mods/TeamQuests/`; `TeamQuests.Client.dll` → `BepInEx/plugins/TeamQuests/`.

## License

MIT — see [LICENSE](LICENSE).
