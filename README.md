# Goat over IP

> *Goat Summons over IP as a Service*

Play **Cult of the Lamb** online with a friend — no split screen, no Steam Remote Play, and no fighting over the camera. The host plays as **the Lamb**, your friend joins as **the Goat**, and you each get your own screen to run the cult and go on crusades together.

> **Early Alpha Warning**
> Goat over IP is in **early alpha (`0.1.0-alpha`)**. Things can break, desync, or behave weirdly — especially in areas that haven't been live-tested yet (see [What's Been Tested](#whats-been-tested)).
> - **Back up your save** before hosting a cult you care about.
> - **Both players must use the exact same version** of the mod.
> - Built for **Cult of the Lamb** (Base Game + Woolhaven DLC, Steam/PC) with **BepInEx 5**.

---

## What You Can Do

- **Your own camera & freedom around camp** — Walk around the cult independently instead of being tethered together. Open your own menus without freezing your partner; the world only pauses when you both pause.
- **One shared cult** — Indoctrinate different newcomers side by side, construct buildings, gather resources, and manage followers together. Everything saves on the host's PC.
- **Crusade together** — Ready up at any dungeon gate to head in with matching rooms, props, and loot. Pick your own weapons and curses, fight side by side, revive each other if knocked out, and move between rooms together (or trigger a 3-second pull countdown).
- **Decide together** — When one of you opens a choice of two tarot cards, both of you see it. The one who opened it chooses, and the other can press left or right to ask for a card. Weapons, curses and relics one of you looks at also show up on the other screen, without stopping anyone.
- **Split up across locations** — Visit the Temple or overworld hubs (Pilgrim's Passage, Lonely Shack, Spore Grotto, etc.) on your own, use **Warp to Partner** outside combat, or send a quick **Join Temple** prompt when starting a Sermon or Ritual.
- **Drop in mid-crusade & quick Resync** — If your friend joins late or gets disconnected during a run, they can jump straight into your active dungeon room with the map already uncovered. If anything ever looks out of sync, hit **Resync** in the `F8` menu without reloading the whole game.
- **Easy Steam Friends invites (or Direct IP)** — Invite a friend through the Steam overlay with zero port forwarding, or connect over LAN / Tailscale / Direct IP.

---

## How to Play With a Friend

### 1. Install the mod on both PCs
Both players need **BepInEx 5.4.23.6 (x64)** and the `GoatOverIP` plugin folder inside their `Cult of the Lamb` game folder:
- **First-time setup:** Extract `GoatOverIP-v0.1.0-alpha-ForFriend.zip` right next to `Cult Of The Lamb.exe`.
- **Updating an existing install:** Close the game and replace only `BepInEx/plugins/GoatOverIP/`. Don't copy saves or the host's config folder.
- You should see three files inside `BepInEx\plugins\GoatOverIP\`:
  - `GoatOverIP.Plugin.dll`
  - `GoatOverIP.Core.dll`
  - `LiteNetLib.dll`

#### On a Mac
1. Extract `GoatOverIP-v0.1.0-alpha-macOS.zip` right next to `Cult Of The Lamb.app`.
2. In Steam, open the game's **Properties → Launch Options** and enter the full path to the script in quotes, followed by `%command%`:
   `"/Users/YOU/Library/Application Support/Steam/steamapps/common/Cult of the Lamb/run_bepinex.sh" %command%`
3. Launch the game. On most Mac keyboards the menu key is **`fn` + `F8`**.

On Apple Silicon, the automated two-player trial ran over local UDP up to the first boss, then stalled because the boss kill was never recorded. Steam lobbies, Mac-with-Windows play and Intel Macs have not been tested.

### 2. Connect via Steam Friends *(recommended — no port forwarding)*
1. **Host:** Launch Cult of the Lamb through Steam, load your save into your cult (or a hub), press **`F8`**, stay on the **`Steam Friends/P2P`** tab, and click **`Host Steam Lobby (Friends)`**.
2. Click **`Invite Friend`** to invite them through Steam, or **`Copy Lobby Code`** and send them the code.
3. **Friend:** Launch Cult of the Lamb through Steam, then either **accept the Steam invite** (joins automatically) or press **`F8`**, paste the **Lobby Code**, and click **`Join`**.
   - Stay on the title screen while the host's cult loads — you'll spawn in as the Goat automatically.

### 3. Or connect via Direct IP / LAN / Tailscale
1. **Host:** Load your save → press **`F8`** → switch to **`Direct IP / LAN`** → click **`Host UDP`** (default port `7777` UDP).
2. **Friend:** Press **`F8`** → **`Direct IP / LAN`** → enter the host's LAN or Tailscale IP and port `7777` → click **`Join UDP`**.

### Handy In-Game Controls (`F8` Menu)
- **`F8`** — Show or collapse the Goat over IP panel (rebindable in the BepInEx config).
- **`Warp to Partner`** — Teleport straight to your partner when you're in different non-combat areas.
- **`Resync`** *(guest)* — Refresh doors, gear, inventory, followers, structures, dialogue, and time from the host without rejoining.

---

## What's Been Tested

Because this is an early alpha, here's an honest breakdown of what we've actually seen working in a live two-player run vs. what's implemented in code and still needs live testing:

- **Tested live:** verified across two running copies of the game via our automated local UDP co-op trial.
- **Built, needs live testing:** implemented against the game's code (with unit tests where possible), but not yet verified end-to-end in-game.

| Area | Tested live | Built, needs live testing |
|---|---|---|
| **Newcomers** | Both players indoctrinating different newcomers at once; preventing double-claims; matching names, looks & traits | Rescued, bought, and DLC newcomers |
| **Followers** | Matching follower roster on both screens | Work routines, needs, illness, ageing, death, and jobs assigned by either player |
| **Buildings** | Guest placing buildings that appear once for the host | Upgrades, moving, farming, cooking, ranching, decorations |
| **Shared cult** | Resources, flags, counters, difficulty, rejoining cleanly | Quests, doctrines, cult upgrades, DLC progression |
| **Crusades** | Matching rooms & props, entering together, doors, weapons, curses, regular enemies, kills, knockouts & paid revives, mid-run rejoin, both players dying, results screen, returning home, adventure map & floor 2 rejoin | Boss fights & rewards, tarot cards, relics, shops, chests, dungeons 2–4, Woolhaven dungeons |
| **Story** | Shared dialogue choices, Leshy's first encounter, first death | Endings, credits, all other story scenes |
| **Ceremonies** | — | Sermons, rituals, weddings, funerals, and other temple ceremonies |
| **Split locations** | — | One player at camp while the other visits the Temple or a hub |
| **Networking** | Direct IP / local UDP | Steam Friends lobbies & invites in `0.1.0-alpha` |

### Known Quirks & Limitations
- Static room traps and companion/helper creatures simulate locally on each PC and can drift slightly.
- A few visual-only effects only show up for the player who triggered them (ceremony particles, thrown heavy weapons, some relic effects, boss camera zooms).
- Joining mid-fight won't show enemy projectiles that were already mid-air.
- When the host is away from camp, followers walk to jobs on the guest's screen without playing their work animation.
- When the host runs a ceremony solo, the cult clock pauses for both players.
- Stacking two floor paths on the same tile isn't refunded, and two players cleaning the exact same weed/poop on the same frame can both receive the drop.
- Disconnecting mid-purchase can lose that single item.

---

## To Do

- **Prompts for both players.** As in local co-op, whoever stands at something first (a follower, a shop, "Convert") keeps its prompt, and the partner sees nothing. Online that looks like a bug. Instead:
  - both players see the prompt when they are close enough;
  - the first press claims it, and the host decides who was first, so nothing is bought or converted twice;
  - meanwhile the partner sees "Lamb is using this" (or Goat);
  - afterwards both get the prompt back, if the thing can still be used;
  - for hold-to-confirm actions the claim starts with holding and ends with letting go.
  - Test: both press at the same moment on a follower, a shop and "Convert".

---

## Building & Testing From Source (For Developers)

Requires the .NET SDK and a local Steam install of Cult of the Lamb with BepInEx 5. Override the game path with `-p:GameDir="..."` if your install isn't at the default location.

```powershell
# Build & deploy to BepInEx/plugins/GoatOverIP
dotnet build GoatOverIP.slnx -c Release
dotnet test  GoatOverIP.slnx -c Release

# Launch two local muted game windows on one PC for manual testing
powershell -ExecutionPolicy Bypass -File .\scripts\launch-dual.ps1
powershell -ExecutionPolicy Bypass -File .\scripts\launch-dual.ps1 -AutoStart -QuickStart

# Run the automated two-player co-op trial (close the game first; uses an in-memory cult)
powershell -ExecutionPolicy Bypass -File .\scripts\test-coop.ps1

# Package a ready-to-extract zip for a friend in dist/
powershell -ExecutionPolicy Bypass -File .\scripts\package-for-friend.ps1
```

On macOS, `scripts/package-mac.sh` builds against the Mac game, downloads BepInEx for macOS, and writes `dist/GoatOverIP-v0.1.0-alpha-macOS.zip`. It does not change the game folder. The PowerShell scripts are Windows-only.

Dual-instance launches are muted automatically (normal Steam launches keep your audio settings). The automated trial uses a temporary test plugin (`tests/Live`) that is never bundled into the friend zip, disables local input in the two test windows, writes logs to `logs/trial-*`, and exercises the *Tested live* steps over local UDP.
