# Session Entrypoint

> **Start here for every new session.** It holds only the context needed to resume development.
> The setup and repository layout are in `README.md`. The 1.0.43-era notes are in git history; tag `legacy-1.0.43` is
> the last 1.0.43 state.

## Current Goal
Two tracks:
1. **Playtest 1.1.116 end to end over USB** and fix what breaks.
2. **Stage B: a phone-only companion app**, named "Witcher Monster Slayer - Revival", published on GitHub: `companion/`, designed in `docs/phone-only-companion.md`.
   - **Done:** the app runs the server, the tile and placement services and the map index builder on the phone, with no PC.
     - The server is self-contained .NET (CoreCLR, not NativeAOT) for linux-musl-arm64. Python is Alpine's, with pyosmium.
     - `companion/runtime/seccomp_shim.c` answers the NUMA syscalls that Android's app seccomp filter would otherwise kill .NET for.
   - **Built, not yet tested on the device:** the setup checklist (Aurora, the game at 300085, Play copy or playable client), the region picker (Geofabrik), the in-app dashboard (the panel accepts its key as a cookie), self-update from GitHub Releases, release signing, and **the on-phone client build (no PC — see below)**.
     - The release key is in `local/keys/`. Without a backup of it, installed copies can never update. A build without that key is
       signed with the computer's Android debug key, so a contributor's builds install over each other (never over a published one).
     - `gradlew assembleDev` (build type `dev`, `io.github.natusanima.slayerrevival.dev`, debug key) installs beside the published app, with
       its own files. `Updates.isDev`: no self-update; `ClientBuildService.sharedClient`: Setup treats a client another copy built as
       done, so it never replaces it (no hook changes that way); the server refuses to start while the ports are taken. **Not built or
       device-tested yet.**
   - **No PC needed any more:** guided-setup step 5 builds the playable client on the phone and installs it, with no adb and no Wireless debugging: the packs come from the Google Play download, Android's own dialogs replace the Play copy, and the hook travels inside the client's APK. It compiles; **the device test is pending.**
   - **Built and installed (2026-10-05 23:08):** `local/release/Witcher-Monster-Slayer-Revival-0.1.0.apk` is the release APK with the on-phone client build (arm64 only, signed with the release key).
     - Smoke-tested on the Xiaomi: it launches, shows the new Step 3, and the server starts and stops from the new runtime.
     - The on-phone client build itself has not been run on the device yet.
     - Fixed on the way: `build_runtime.py`'s closure check skips `client/` (Android libraries the game loads, never this runtime).
     - To rebuild: `python companion/runtime/build_runtime.py`, then `cd companion; ./gradlew assembleRelease`, then copy the APK to `local/release/`. A failed runtime build deletes `local/companion/`.
   - **New (2026-10-06): the 26 packs come straight from Google Play, inside the app** (`PlayAccount`, `GoogleLoginActivity`, `PlayPacks`, `PackDownloadService`, and the guided `SetupActivity`, opened from the main screen's Setup card). It compiles; **the device test is pending** and needs a Google account that had the game.
     - Sign-in: Google's own EmbeddedSetup page in a WebView, then the AC2DM exchange, then gplayapi (`AuthHelper.build`, Pixel 9a profile). The account is forgotten when the download ends.
     - Packs: `POST https://play-fe.googleapis.com/fdfe/assetModuleDelivery` (protocol and headers from microG), smallest pack first. Each pack is verified against `assets/packs.txt` (size and SHA-256 of the originals) and lands in `files/game/packs/<pack>`: the same files `extract_packs.py` writes, so `phone_build.py --packs <that dir>` takes them as they are.
     - A refused or odd answer goes to `files/logs/play.log` (no tokens). The guided setup has a **Copy debug info** button.
   - **Done (2026-10-06): Wireless debugging is out of the client build.** `ClientBuildService` no longer uses adb. `Adb.kt`, `PairActivity`, `PairingService` and the libadb-android, sun-security and Conscrypt dependencies are gone.
     1. The packs come from `PackDownloadService.dir(this)` (checked with `PackDownloadService.complete`). `phone_build.py --packs` takes them as they are, and they are deleted once the signed client exists.
     2. The Play copy is removed with `PackageInstaller.uninstall` (`REQUEST_DELETE_PACKAGES`): Android's own dialog, which the player confirms. The client then goes in through a `PackageInstaller` session, which the player confirms too. A notification offers each confirmation when Android won't open it over another app.
     3. The hook is inside the client APK as `lib/arm64-v8a/libhook.js.so`, beside Gadget. Gadget's config (`EMBEDDED_CONFIG` in `build_client.py`) names it by a relative path. Gadget resolves a relative script path against its own folder, and reads it out of the APK when the libraries are not unpacked (checked in Frida 17.15.3's `gadget.vala`). `phone_build.py` takes `--hook`, and `assemble(..., hook=None)` leaves the PC build as it was.
     - The assembly was checked on the PC with the real inputs: the result matches the PC-built client except for the new hook entry and the config. The Kotlin side, Gadget's relative path on the phone and the two confirmations are **not yet tried on the device.**
     - **A client's hook is fixed when it is built.** A hook fix needs a rebuilt client, which needs the packs again (another Google Play download). `restart.py --hook-only` only reaches a client that `build_client.py` made on a PC. If that becomes a chore, ship a small loader as the embedded hook that fetches the real one from the app's server on 127.0.0.1, or rebuild from the installed client APK by swapping that one entry.
   - **Next:** the user tests the whole guided setup on the device from scratch (the extra-data download already works), then release v0.1.0.
   - It never distributes the game itself.

## 0.2.0 work (2026-10-07): reports, map, APKMirror, stability
One release, 0.2.0 (`appVersion`), because the hook changes raise `y`: every installed game is offered "Update the game" (the first real
in-place update, never run on a device; there is no rollback, a z bump never re-offers it). Plan and reasons: memory `twms-field-reports-2026-10`.
- **Reports and logs (the priority):** `EventLog` (`logs/events.log`, written by every service's `update()`), a flight recorder line every 15 s while the
  server runs, `DebugInfo.share` (zip in Downloads + share sheet; phone snapshot, `ApplicationExitInfo`, own logcat, all logs, masked), server log
  flags (single line, timestamps), a loopback sink (`ServerService.LOG_PORT` 18094) that writes the game hook's log to `logs/game.log`.
- **Hook (`tools/client116/hook.js`):** every install stage reports ok/FAILED; the log is mirrored to the sink; a 10 s heartbeat; 20 s after start it reads
  the previous run's exit reasons and `logcat -d -b crash` / `*:E`. A marker file `.../files/crash-test` makes it `abort()` 20 s after start (test only).
  `Script.setUnhandledExceptionCallback` and `Process.setExceptionHandler` are deliberately not used (see the memory note). **Not run on a device yet.**
- **APKMirror:** `build_client.assemble` sorts the game's APKs by content (a split set or one universal `base.apk`; extra splits ignored; fails with the
  pack count). The app accepts an install whose libraries are in a split or inside a single APK (`GameFiles`), and Setup step 2 offers Aurora or APKMirror.
  Not tested on the real APKMirror files yet: if the 1.1.116 single APK has neither `com.android.vending.splits.required` nor
  `com.android.dynamic.apk.fused.modules` in its manifest, `axml.py` needs element insertion.
- **Map:** the builder prints `PHASE`/`PROGRESS` lines (progress and ETA only after the node phase: pyosmium holds the GIL before), has `--low-memory`
  (file-backed node index; on the PC Israel took 12.3 s vs 12.0 s), exits 3/4 for out-of-memory/disk full. `Geofabrik.kt` resolves `-latest` to the dated
  file and resumes it; `MapService` keeps the download after a failed build, persists the request and failure (`Maps`), and Setup step 6 offers Try again.
  `RegionActivity` checks size, memory and disk, picks low-memory mode when RAM is short, and has a Smaller regions button. **Timings on a phone are guesses**
  (3-6 s/MB) until the Xiaomi runs Monaco and Israel: if low-memory is within ~1.3x of in-memory there, make it the default and delete `flex_mem`.
- **Stability:** `ServerService` races fixed (one lock, liveness check, no orphan after stop, "Stopped" not overwritten); Play refuses the Play-signed original;
  step 7 has Allow background running + a line per phone brand; the build checks "install unknown apps" first; install failures are explained; a pending
  confirmation has a Confirm now button (Setup and the main screen).
- **Second batch of field reports (2026-10-07), also in 0.2.0:**
  - *Mobs favour forests:* `playable_locations.sample` drew the day's places evenly from every candidate point, and a wood is a 35 m grid over its whole
    polygon, so woods filled every cell they touched (93-99% of the places around a big forest on the Israel extract, 77% near a town by woods).
    Woods now hold at most `FOREST_MAX_PER_CELL` (12 of 24) places; the rest of the cell is paths and parks. Place ids carry `PLACEMENT_VERSION` 4, and the
    legacy golden in `test_placement_policy` was changed on purpose. A scheduled placement policy keeps its own spread. The limit is a knob: 8 gives
    36-57% forest near the same towns; towns with few mapped footways stay short of places whatever the draw does (the clearance from streets is policy).
    The limit is now a dashboard setting (Tuning page, `woods.maxPlaces`, see below); `FOREST_MAX_PER_CELL` is only its default.
  - *Wolven armor showed "0%":* `Effects.GetEffect` (0x194E178) builds `Dummy(power 0)` for effect ids 0, 42-55, 60, 62, 63, 66, 68, 73, 77-79 and 81; only 70 and
    71 keep the row's power. The armor now uses 71 (`Reconstruction.ExtraIngredientEffect`); `test_item_effects_keep_their_power_in_the_client_descriptions`
    checks every item effect against that list.
  - *The game build's notification never went away:* `ClientBuildService.finish` detached the ongoing, spinning notification. The outcome is now an ordinary one
    (static icon, swipeable, tap clears it); the pack and map outcomes got the static icon too.
  - *Region list:* Geofabrik names every US state `us/texas` (Georgia alone is "Georgia"), parents them to North America, and the ids with a slash became
    sub-folders (a US state's map was built into `maps/us/`, which `Maps.selected` never searched, so the server ran without a map). Names are made readable, states are listed under United States of America, ids are flat
    (`us-georgia`), and the Polish and Norwegian names lose their `<br />`.
  - *Daily "On the Path" (walk 1 km), "no reward":* the real server pays 75 gold, shows 75 and returns the new wallet total (walk 10 x 100 m, claim; a second claim is
    refused). The wiki says 50 before May 2022. The likely cause of "walked it, nothing paid": the client counts the walk done as it happens but reports it in
    steps of 100 m (RPC 27), so its claim can reach the server a step behind (or after a lost report) and was refused. A distance daily is now paid on the
    client's claim unless the profile's movement is protected (`PlayerService.WalkedEnough`; RPC 27 already takes any delta, so nothing new is trusted); a protected
    profile still counts only the server's own fixes. `test_distance_claim_is_paid_ahead_of_the_reports_unless_protected`. Every claim (paid / refused and why,
    with progress) and every distance report is logged, so a report shows which it was. Changing a shipped task needs a new id: the app copies `tasks/` once and the
    server refuses to redefine a persisted id.
  - *Dashboard Tuning page (new):* simple numbers a player can set, saved in `world/tuning.json` (`WorldTuning`; read again about once a second, a save applies at
    once, a missing/damaged file means the defaults, bad values are refused on save, receipts and backups like the other pages). Settings: woods limit per cell
    (`woods.maxPlaces`, read by the placement service through `--tuning`, drawn places from then on), experience % and ingredients % of a won fight, herb respawn
    minutes, herbs per cell. Not exposed on purpose: task rewards (a shipped task needs a new id), the walking multiplier, nest limits. Monsters per cell was already
    on the World tab. `test_tuning.py` and `test_dashboard_tuning_sets_fight_rewards_and_herbs`.
  - *Map "still fails":* nothing reproduced offline (download/resume/build/placement all run under qemu). One real gap fixed: the tile and placement services read the map
    once when they start, so a map built while the server ran (the server shows "Running without a map: choose a region" until then) stayed unused until the server
    was stopped and started. `MapService` now calls `ServerService.reloadMap` and the server restarts just those two children (`restartMap`), the game server stays up.
    Needs the exact failure text or a "Send a report" zip from a player to go further.
  - Built 2026-10-07 20:08 with all of this: `local/release/Witcher-Monster-Slayer-Revival-0.2.0.apk` (runtime rebuilt, same release key, `apksigner verify` ok and the
    same certificate as the first build). The earlier sideloaded build, which is what the Xiaomi runs, is kept as `...-0.2.0-first-sideload.apk` (same versionCode,
    so `adb install -r` works either way). NOT installed on the phone: the second build waits for the maintainer's go-ahead.
    Server tests on the PC (283, one run of every class's own tests): all pass except 17 that only fail on Windows: `/proc/net/tcp`, file modes, `fcntl`
    (`apply_staged_tasks.py`, `test_trinket_repair`), `.lock` files the server holds open (the profile-label, server-metrics and `test_admin_transport` tests read them),
    Python 3.10's `fromisoformat` on 7-digit fractions, a failed-save case, the aura bootstrap. Run them on Linux (or 3.11+) before a release.
- **To do before release:** rebuild the runtime (`python companion/runtime/build_runtime.py`, it bundles the changed map script and hook), `./gradlew
  assembleRelease`, then the device gates: Monaco/Israel builds, airplane-mode resume, APKMirror file, report zip, and the 0.1.0 -> 0.2.0 "Update the game" gate
  (also with the screen off, notifications denied, and on a Samsung phone). Tests: `python tools/client116/test_assemble.py`,
  `python tools/client116/test_patch_client.py`, map tests with `local/venv` (`test_osm_extract_index`, one old test errors on Windows at temp cleanup).

## 0.2.0, third batch (2026-10-09): PR #3, weather, bags, What's new, place mix
Plan: `C:\Users\iyave\.claude\plans\there-have-been-quite-eager-pebble.md` (Phase 1 done here; Phase 2 = debug tools and the quest audit/runner,
Phase 3 = central-server and later-content research).
- **PR #3 (MasterpiecePL, memory + Android 12+ hook):** merged locally as `6c1d73f` (their squash, author kept, no Claude lines) plus `f8c6546` (ours: tiles
  are clipped in Mercator, the test fakes take `clip`, one in-place game update: the PR's REHOOK and `phone_rehook.py` dropped, its "hook changed"
  check kept as `ClientBuildService.hookChanged`). Pushed to `main` 2026-10-09 (with the 0.2.0 commit `a494f3c` before them). GitHub cannot mark
  the PR merged (different SHA): close it by hand with a link to `6c1d73f`. Everything below is commit `0fbde39` (2026-10-10, not pushed).
- **Weather:** the app and `restart.py` pass `--Weather:Url https://api.open-meteo.com/v1/forecast`. The runtime ships Alpine's `ca-certificates-bundle`
  as `etc/ca-certificates.crt`, and the server gets `SSL_CERT_FILE`. Tuning `weather.real` turns it off. Checked under qemu with the phone build: with only
  the bundled roots Open-Meteo answered (rain); with no roots, Clear. **Superseded in 0.3.0:** on the phone it never worked (no resolv.conf for
  musl); the app now relays the request, see the 0.3.0 section.
- **Alchemy "Add Station":** the client offers brewer ids 2 and 3 (`AlchemyBrewingPanel`: 1 infinite, 2 small, 3 big); ours were 1201-1203. Now 1/2/3;
  saves with 1201-1203 come back as 1-3 (`EnsureBrewers`); the bundles keep ids 2202/2203.
- **Bags:** bundles 95-99, one-time, in Equipment → Items (the client has no bag group). The client texts give the names and sizes (Bag 50, Small pouch 50,
  Medium-sized pouch 100, Spacious pouch 200, Set of saddlebags 400); the wiki gives the prices (500/500/1000/2000/4000). A bag item (type 11) adds its
  amount to the inventory size (`PlayerInventory.TryAddItem`). `Economy.BagSize` = Tuning `inventory.startSize` (200) + bags bought, at most 1000; RPC 5
  sends it. `inventoryIncrement` 50 is the shop's amount label for every bag. Space is counted as the client counts it: all stacks, stations and crafts
  (`SocialPolicy.Occupied`). A full bag refuses shop items (as `CanBuyThisShopItem`) and the pre-fight purchase, cuts fight and nest loot to the free
  space, refuses herbs when nothing fits and gifts that do not fit. Story, task, level-up and crafting rewards are always given. A profile that is
  already over 200 (nothing was limited before) gets no loot until it buys bags or uses items.
- **What's new:** `GatekeeperNewsLoader.Fetch` uses System.Net `WebRequest.CreateHttp(string)` (RVA 0x20A4A28), not UnityWebRequest, on
  `https://gatekeeper.test.dev.spokko.com/news/<lang>`, and the hook refuses port 443. hook.js stage "news requests" rewrites `https://gatekeeper.*/news/`
  to `http://127.0.0.1:18080/news/`. It reaches players with 0.2.0's in-place game update. **Not run on a device yet.**
- **Patch notes in What's new:** `server/WitcherRevival.Server/news/release.json` (the feed format) holds the update's own notes. The app copies it over
  `state/news/release.json` at every start (`restart.py` too). `NewsFeed` puts its items first in every language and features its item unless the
  owner's feed features a newer one. **Each release:** a new id, `group_id`, date and text.
- **Place mix (Tuning → Places, replaces `woods.maxPlaces`):** every candidate has a ground (woods, then water within 60 m, then parks, then urban within
  60 m of a building, then paths). The default draw takes places by smooth weighted round-robin over the shares (paths 40, parks 25, woods 15, water 10,
  urban 40). A ground with no point left at the spacing gives its share to the rest. Also: places per cell (24, 4-48), spacing (50 m, 30-200) and street
  clearance (12 m, 10-30). Below 13 m, places line both sides of streets, 13 m from the middle: residential, living-street and service streets
  everywhere, tertiary and unclassified ones only within 60 m of a building (a country road often has no pavement). A scheduled placement policy keeps
  its own rules (20 m, no street places). `PLACEMENT_VERSION` 5, golden changed on purpose. The Python `Tuning.SETTINGS` and C# `WorldTuning` hold the
  same keys (`test_place_settings_match_the_placement_service`).
- **Why streets:** the maintainer's report (2026-10-09): in towns monsters spawn mainly in parks and must also spawn in plenty on ordinary streets.
  Towns have few path candidates (sidewalks are rarely mapped, and a 20 m clearance removed everything along a street), so before this they ran out
  of everything but parks; the first try (the mix with the 20 m clearance, urban 10) hardly changed them. Measured with `tools/place_mix.py` (Israel
  index, a spot's cell and its 8 neighbours; places per cell and the biggest shares):

  | Spot | Before | Mix only (20 m, urban 10) | Now (12 m, town streets, urban 40) |
  |---|---|---|---|
  | Tel Aviv centre | 6.7: parks 50%, urban 42% | 7.1: parks 52% | 18.6: urban 68%, parks 25% |
  | Jerusalem centre | 9.6: parks 42%, woods 23% | 10.9: parks 35%, woods 30% | 23.3: urban 61%, parks 18% |
  | Kfar Saba (suburb) | 13.7: urban 61%, parks 26% | 13.8: urban 56%, parks 30% | 23.2: urban 69%, parks 19% |
  | Ein Kerem (forest edge) | 17.8: woods 68% | 23.2: woods 74% | 23.6: urban 43%, woods 38% |
  | Haifa (coast) | 18.6: parks 60% | 19.8: parks 53% | 21.7: parks 41%, urban 41% |
- **Monsters per cell 6-36** (was 6-18): `WorldPolicy`, `WorldSpawns`, the World page (input, hint in 10 languages), and the Tuning page, which saves it
  through `/api/world`. A cell needs the places for them (`test_world_density_reaches_its_maximum_where_a_cell_has_the_places`, 48 places).
- **Nest gold** (Tuning `nests.gold`, 50): the nest window and the payment both use it.
- Not on the Tuning page, on purpose: the friend-gift numbers (they only matter between players on one server), and the nest minimum level, the nest
  daily limit and task gold (the client reads these from static data, so a change would need a static-data rebuild).
- Tests (Windows): the full server suite (290) has only the known Windows-only failures; the map tests, `tools/client116` tests and the hook bundle pass.
- Built 2026-10-09 22:54 (with the street places): runtime rebuilt, `local/release/Witcher-Monster-Slayer-Revival-0.2.0.apk` (same release key,
  `apksigner verify` ok), **installed on the Xiaomi 22:55** at the maintainer's request (`adb install -r`, data kept). The previous build is kept as
  `...-0.2.0-second.apk`. Device checks: "Update the game" offered (the hook changed), What's new, Add Station, a bag purchase and the bigger
  inventory, real weather, monsters on town streets. The maintainer confirmed them on 2026-10-10 ("the monster spawning is much better").

## Phase 2 (2026-10-10): debug tools, quest audit and runner
Uncommitted. Plan §5 and §6 (same plan file).
- **Debug tools (Players → a profile → Debug tools):** `Admin:DebugTools`, off by default; the app and `restart.py` turn it on (the phone is the
  player's own server). `POST /api/profiles/{id}/debug {action, ...}` (`Admin/PlayerDebugRoutes.cs`, `Net/PlayerDebug.cs`): `gold`, `level` (1-40:
  experience at the level's threshold, 5 skill points per level up or down, no level-up rewards), `skillPoints`, `allSkills`, `item` {kind, item,
  amount} (stacks, lures, friend packs, summoning scrolls, swords and armours, stations 2/3; the starting sword and armour stay), `invincible` and
  `oneHit` {on}, `questsHere`. Works while the game runs: `LocalProfileStore.DebugUpdate` saves without any task or trinket counting it and marks
  the profile `Debug` (a badge on the Players list); every change has a `profile-debug-*` receipt and backup, so History restores it (offline).
- **Live changes:** the game turns every message into a signal, and the subscribers of GetPlayerInfo 3 (orens, experience), GetInventory 5, GetKnownRecipes
  6, GetEquipment 9, GetSkills 63, GetBrewers 69 and GetPlayerModifiers 91 replace their state, so the server pushes those replies. Pushes queue
  until a session has passed ResolveRewards 119 and go out after its next reply; a boot (115) drops them. **That the client takes them unasked is
  static analysis only:** the device test decides; otherwise the changes show at the next start.
- **Invincibility and one-hit kills:** player modifiers 901 and 902 (the client's unused slugs `modifier_maidens_skin` and `modifier_dead_honey`) with
  effects ImproveHealth 40 and ImproveAttackPower 41 at power 100000 when a fight starts. The client applies player modifiers to world, story and nest
  fights (`PlayerModifiersModule.GetActiveEffects`). They are static-data rows (`player_modifier_to_effect` was empty before); AddPlayerModifier 90
  refuses them, so gameplay never grants them. **Device checks:** they work in a fight, and the effects panel shows them without breaking.
- **Quests next to me:** the places of the active story steps and the givers of the quests on offer move to the playable places nearest the latest GPS
  fix (the map's centre without one), with new place ids; the game shows them after a restart (it keeps the places it has). Refused while no quest has a
  place or no map is loaded.
- **Quest runner (Debug tools → Quests):** every quest in story order (tutorial "Final Exam", "Winged Bandit", "A Joint Venture",
  the 12 of season 1) with its state and next step (`QuestRunner.cs`, `questStep` action). A next step names its trigger
  ("Talk to", "On the map:", "Beside you:", "Journal:", "Wait 12 h") and says "(not shown yet)" when the player cannot see
  it: that is the live trigger check. "Complete" sends the step as the game would (the graph output with its facts, through
  the RPC 57 handler, so rewards, tasks and trophies count it), or moves the story clock on for a wait; the game shows it
  after a restart. Season 1 steps are the story's walk-throughs (now loaded by `StoryEngine.WalkOf`); the earlier quests
  follow their stages with the facts their tests send. With "Bring quests next to me" the maintainer can play every quest in
  order beside the phone. `test_the_quest_runner_plays_every_quest_in_order_from_a_new_profile`: from a new profile, all 15
  quests, every next step shown before it is completed.
- **Quest audit against the client** (`server/story-1.1.116/story_audit.py`, maintainer tool, needs the packs):
  `python season1_graphs.py --assetpacks ~/witcher_1.1.116_packs --output <x>/season1-graphs.json`, then `python story_audit.py
  --graphs <x>/season1-graphs.json --catalog <assets/aa/catalog.json of local/client/witcher116.apk>`. It checks the shipped story
  against the 1.1.116 client's own graphs: every quest offered and finishable and every node able to show by the facts the
  graphs set (each condition atom on its own), every output the client sends known, every walk-through fact set by its graph,
  every fight and scene monster with a row (story, inherited or world), the bestiary credit and gold notices, the queued nodes,
  and journal buttons sent without an instance. `test_story_audit.py` is its self-check.
- **What it found (2026-10-10):** the story was built from the 1.3.102 graphs. The 1.1.116 ones reproduce it exactly except:
  the firefly nest (client announces 50 gold, we paid 100; the walk sent f175 = 100), the mushroom hunt's forktail (the client
  fights a forktail, world row 138; we credited the small draconid and paid none of the announced 50), and two output
  names. Fixed by regenerating from the 1.1.116 graphs: `season1_story.py` now counts world-bestiary monsters, keeps the
  1.3.102 name `mushroom_timer_start` (saved progress uses it; `OutputAliases` answers both) and writes LF; the M01 sheet
  rows it needs are now `m01-season1.csv` (recovered from the story file). Also: s01hq02's two notebook items both end with
  `notebook` and send no instance, so the server dropped the press (the facts still moved the quest on); `Resolve` now
  takes such buttons of one quest as one step, and the season 1 playthrough checks that every walked output is recorded.
  Left as warnings: the blacksmith's graphs queue nodes 383, 467, 469 and 471 (after-quest and "alarmed" scenes) that the
  story does not serve; the quest goes on through Lothar's forge, so nobody is stuck.
- **Tasks:** types 8 (skills), 9 (quests) and 13 (story outputs) now have a test; every kill task's species spawns in the
  world or falls in a story fight, and every story trinket's outputs exist (`test_tasks_every_kill_and_story_target_can_be_met`).
  Five trinkets (20004-20008) are the mushroom contest's placings, which exclude each other.
- **Not done from plan §6:** walk-throughs for the alternative endings (29 pay a reward; trinkets 20004-20010 need them; the
  audit only shows they can be reached), a dashboard audit page (the audit needs the client's packs, so it stays a script),
  and the timed-event tools (a task-clock offset, staging an event); the only event ended on 2026-10-08.
- Tests: `server/tests/test_debug.py` (7), `test_story_audit.py` (3). Full server suite on Windows (300 tests, 2026-10-10): only the
  known Windows-only failures (the 17 above, and `test_trinket_repair`, which cannot import `fcntl`).
- The dashboard's "Proces gry" (shown as "Game process") was the .NET server's own memory, not the game's; it is now "Serwer gry"
  ("Game server") in all 10 languages. For the 5-7 GB report (plan §1b) the next step is a report zip taken right after a
  big-region reload: `events.log` already samples every service's memory every 15 s.
- **Field reports 2026-10-10** (`reports/`, not tracked):
  - *Monaco "map not loading" (report 000434):* the builds worked (Monaco 1 s, Liechtenstein 4 s; Israel 371 s on 10-08). The game
    stood at 43.71 N 7.26 E (Nice, outside the Monaco extract), so there was nothing to draw; the tile service answered every tile
    with 503 ("try again") and logged ~1,100 bare `osm_live_prefetch_failed LookupError` lines, which read like a failed
    conversion. Now an offline tile outside the map is served empty (200) with one `osm_live_outside_map` line
    (`test_offline_tiles_outside_the_map_are_empty_and_said_once`). An in-app "you are outside your map" notice is not built.
  - *Good Money's giver never showed (report 120942):* the server served Margit at every full map load (RPC 40 `givers=1`), but
    the client draws a giver only within 350 m of the player (questOnMapHideDistance), and the server did not know where the
    player was: the hook's GPS collector has never captured a fix on this Xiaomi (Android 11; none in any log, before or after
    PR #3), so givers stood 80-300 m around the centre of the 3×3 loaded cells, up to ~700 m from the player. Fixes: the
    server keeps the position from the game's own weather request (RPC 67: at boot and every few minutes; memory only, never
    logged) and uses it when there is no GPS fix and it lies within 1 km of the loaded area (`PlayerPositionIn`: story places,
    "Bring quests next to me", relocation); a giver of a quest not yet started that is farther than 350 m from that position
    gets a new place at the next full map load; `gps.js` polls LocationManager on every Android version (it was Android 12+
    only) and makes no Java calls while Unity is not ticking (in the background). Tests:
    `test_a_giver_stands_within_sight_of_where_the_game_says_the_player_is`, the weather step of
    `test_quests_come_next_to_the_player`. The hook change reaches the phone through "Update the game".
  - *Memory (7,115 samples, 10-07 to 10-10):* our processes are small. Game server: median 12 MB, p95 78, peak 116; tiles 17/30/50;
    placement 18/24/29; the map builder ~810 MB, peak 901 MB, only while building Israel. In the 7 "low memory" samples ours used
    ~110 MB. The dashboard's 5-7 GB is the whole phone (7.8 GB, 1.2-3.3 GB available): mostly the game (RSS 0.75-1.0 GB, PSS
    up to 1.16 GB) and other apps. Game exits: one SIGSEGV 3 s after a start (00:25, 2 s after the previous game exited,
    2.1 GB free; no backtrace, the crash buffer is read 20 s after start), one kill for background CPU above 2% (01:21, after
    18 min in the background), the rest swipes and cleaners. No memory change needed in our services.
- Builds: 2026-10-10 11:50 (debug tools, quest runner and audit fixes; kept as `...-0.2.0-fourth.apk`) was installed on the
  Xiaomi at 12:04 and produced report 120942. 2026-10-10 12:36 adds the field-report fixes: `local/release/Witcher-Monster-
  Slayer-Revival-0.2.0.apk` (runtime rebuilt, same release key, `apksigner verify` ok; its hook differs, so the app offers
  "Update the game"). **Installed on the Xiaomi 2026-10-10 13:07** at the maintainer's request (`adb install -r`, data kept);
  the maintainer tests the quests. Full server suite (301 on Windows): only the known Windows-only failures; map
  tests pass. Device checks: after "Update the game", `game.log` shows `gps counts captured=` above 0; Good Money's giver
  stands near the player after a restart (or after "Bring quests next to me"); the Debug tools checks above.

## Season 1 rules (2026-10-10, evening): prerequisites, trinkets, broken steps, time for quests
Uncommitted. From the maintainer's quest test on the 13:07 build and their list of how each quest starts and what it awards.
- **What the client does (read-only, 1.1.116):**
  - The quest book lists a quest when its row condition and its root's hold on the **phone's facts**
    (`StoryModule.RefreshQuestGivers` after every story step). Server facts reach the phone only at game start: the fact module
    reads the boot batch once (`Synchronize<GetAllFactsResponse>` is a one-shot read; nothing requests `GetFacts`).
  - Givers come only with the map-cell reply (RPC 40), which the game asks for again and again in a session.
  - Every map node carries a display mode the server picks (`PoiDisplayMode`). We sent Normal for every season 1 node.
    **Collecting (7)** is drawn beside the player after 200 m of walking and hides when used (`CollectingQuestPoi.OnUpdate`).
  - The effects panel hides a modifier's timer only for a negative expiry; at 0 it counted down to 1970.
  - `AstroConditionNode` (full moon, sunrise, sunset, day) reads the phone's own sun and moon, not the server's.
- **Prerequisites** (`season1_quests.py` "criteria"):
  - Evil Never Sleeps and To the Rescue need only "A Joint Venture" (f100≥4).
  - Pride, the Dark Side and What Lurks need Good Money (f1001, f1003).
  - Sins needs Pride's completion fact (f178), Mushrooming needs Sins (f179), Wisp needs What Lurks (f184).
  - Intruder keeps the game's own rule (f31≥5: the five main quests; the maintainer chose it over "after Mushrooming").
  - Monster Slayer opens on a server trigger (f1010). Sword in the Stone keeps f46.
  - Each quest's completion fact (177-188, "done") is also saved by the server when it records the ending, together with
    fact 31 = finished main quests (`StoryEngine.Advance` → `Step.Facts`), so the next game start is right even when the
    ending's step did not carry them.
- **Monster Slayer trigger** (`PlayerService.TrollFight`, server facts 1010/1011, unused by every graph):
  - It applies after Good Money (fact 1000 = 1).
  - A won fight against a Rock Troll (world monster 22, world or summoned) starts the count, and each lost one adds 1.
  - At Tuning "Monster Slayer: troll defeats" (Story group, default 3) the quest is offered and Grub is placed beside the player.
  - The game shows it from its next start.
- **To the Rescue and the mushrooms are Collecting nodes:**
  - Kienan, the giver, is placed as before and sent with display 7.
  - `s01mq05_mushroom` is now one node beside the player, instead of five fixed spots that never disappeared (so only the
    pick-3 event ever came). The events stay queued nodes the game fires at picks 3, 11, 20 and 28.
  - `Node.BesidePlayer` (queued or Collecting) keeps them out of placement, relocation and "Bring quests next to me".
  - A started quest's hidden relocation giver always goes out as Normal, so Kienan's cannot come up again beside the player.
  - **Device check:** a Collecting giver (Kienan) works the same way.
- **Lothar's map:**
  - Six graphs queue the map (node 399), and the game opens a queued node only if it already has it. It never had it: 399 was
    served only at f46=1, which the map's own graph sets. So the map stands invisible beside the player from Good Money until
    Sword in the Stone starts.
  - **Superseded in 0.3.0:** nothing starts `s01hq03_map_payment` ("payment"); the sale ends in the map graph's
    `map_bought`, which now costs the 500 orens (see the 0.3.0 section). The two lines below were wrong.
  - Lothar's `s01hq03_map_payment` sends "payment" (no node): the server takes 500 orens (`PRICES`), and the reply's gold
    (−500) is a change the game adds.
  - The blacksmith graph's direct sale path (dialogue sets f118 = 1, then queue 399) needs no payment step.
- **Intruder's endings:** the ending graph (`s01mq06_vogt_02`) sends one of eight outputs. Five were not marked as endings
  (`reward`, and the `_dhl` twins sent when Dehael was not advised, f13 ≤ 0), so those playthroughs could never finish.
  All eight end the quest now (500 XP).
- **Curse "indefinite":** permanent modifiers (the curse, the debug ones) go out with expiry −1 (`PlayerService.Expiry`).
- **Real timers** (the maintainer's choice): Vesemir wakes after 12 h, the mushroom contest lasts 24 h. AddPlayerModifier keeps
  the graphs' own times (the 24-minute LAB pacing of 30 September is gone). The runner's "Complete" moves the story clock and
  now says "Wait 12 h".
- **Trinkets:** all 25 of the client's are in `tasks/trinkets.json` (12 new, 20014-20025):
  - Good Money, A Joint Venture (kind 9 on quest 146, counted from its "joint_venture" reward key), Pride.
  - Something More (curse lifted), Cursebreaker (amulet thrown far, 1043, and either ending).
  - The Werewolf's Lot spared and killed, the Mushroom Sentinel (the Emlyn event's leshen).
  - Dehael's Pride: the refusal endings; the bloody one is `bad_reward_dhl`.
  - The season journal (all 12 quests), and The Best Vintage (level 1: every player).
  - Saved outputs, finished quests and levels catch up at the next saved action.
  - The app and `restart.py` copy `trinkets.json` over the working one at every start (rows are append-only; staged catalogues
    are applied only by the Linux maintenance script).
- **Time for quests** (Players → Debug tools): as on the phone, full moon night, dusk, dawn, night or day (`sky`, in memory per
  player).
  - The weather reply carries it as code + 16 × (1 + mask), and hook.js's "quest sky" stage strips it and answers
    `AstroConditionNode.HasDesiredValue` (0x17E1FAC; condition at +0x44: full moon 0, sunrise 1, sunset 2, day 3).
  - It applies at the game's next weather request (about 5 minutes) or next start, and needs the new hook ("Update the game").
- **Leshen moss (the hound "did not spawn at all", maintainer, 21:59):**
  - The hound, the Dark Side tracks and the Sins tracks used the only settings the client has for them,
    `s00/prolog/footprint_placeholder` (from the install-time pack in the APK), whose `PrefabPath` is empty, so as Normal nodes
    they drew nothing.
  - They are now **Hunt (4)** nodes: `HuntQuestPoi` has its own default view (the prologue griffin's shrinking search circle)
    and fires the graph when the player reaches it. `Node.BesidePlayer` covers only Collecting, so hunt nodes keep their places.
  - `test_season1_the_leshen_hound_and_the_tracks_are_hunt_circles`.
- **Will o' the Wisp black screen (fixed, confirmed by the maintainer 2026-10-10 ~23:00):** a game bug fixed in 1.2.
  - `adb logcat` (tag Unity) while the stump was tapped: "Load Enviro (LoadEnviroNode) in s01hq04_stump graph doesn't have
    following node connected". The graph walks on through the node's `GetNextOutputPort` ("NextNode"), but the stump and catch
    graphs (the only ones in either story pack) hang their next step on its "ResultNode" port.
  - hook.js "graph wiring": before the game reads a LoadEnviroNode's next port, ResultNode connections move onto NextNode.
- **Wisp treasure chest stuck after opening (fixed, needs the device check):** logcat 23:29:48: "Investigation
  (InvestigationNode) in s01hq04_treasure graph doesn't have following node connected".
  - `TraversableGraph.GoToTheNextNode` gives the next port's nodes to `NodeSwitcher.GetToTheNextNode`, which runs action nodes
    (`IActionNode`) on the spot and steps only to another node. The treasure's investigation leads to `AddExpiringEffect` alone;
    its "Fadeoutblacktransition" runner (QuestEndRequest "treasure", fact 186, fade out) has nothing leading in. In the catch
    graph the investigation leads to both.
  - hook.js "graph wiring" now also connects, before an investigation's next port is read, a "Fadeoutblacktransition" runner
    with nothing leading in. A scan of every behaviour graph in both story packs found this the only flow dead end
    (`dead_ends.py` in the session scratchpad; the blacksmith's orphans are unreachable leftovers).
  - The same graph adds the wisp's timer (effect 8, 900 s in the catch graph) again with **0 s** to end it, and the server
    stored 0 as permanent. Now only a negative time is permanent and 0 ends the effect (`HandleAddPlayerModifier`,
    `test_season1_the_wisps_treasure_ends_its_timer`). The maintainer's stuck run already saved effect 8 as permanent;
    tapping the chest again sends the 0 s, which removes it.
  - Its first-time branch (f226 = 0) sets 226 and leads nowhere. Play never takes it, because the nemeton, stump and catch set
    226 first. The nemeton's quest-runner walk now sends 226 too, so skipping those steps with "Complete" cannot reach it.
- **Mushrooms never appeared (no change; the maintainer used fake GPS):**
  - `PoiModule.SetActiveQuestNodes(newNodes, trackedQuest)` (0x1900C48) activates only the tracked quest's nodes. A quest is
    tracked by its start graph (`SetTrackedQuestNode`; the Mushrooming's is `s01mq05_madman`) or in the quest window, so tracking
    another quest hides the mushrooms (the walkthroughs say the same).
  - `CollectingQuestPoi` shows when its instance's walked distance reaches 200 m. `PlayerController` fires
    `DistanceWalkedSignal` per 100 m that the player's figure moves on the map. The instance (and its distance) is rebuilt
    at every story step reply, so each pick needs another 200 m.
- **Quest rewards = the maintainer's reward list (2026-10-10, late evening).** Season 1 in `season1_quests.py` "end", the
  tutorial and prologue in `Reconstruction.RewardFor`. Changed:
  - Final Exam: nothing (was 1500 XP and 300). Winged Bandit: 250 XP and 45 (was 1000 and 100). A Joint Venture: 275 XP
    (was 60 orens).
  - Good Money: 250 XP and 40 (was 1200 XP). Sword in the Stone: 150 XP and the Dawnbringer (was 500 XP).
  - Will o' the Wisp: 100 orens at the treasure (as well as 250 XP).
  - Monster Slayer: 300 XP; 35 orens on `won`, the stones on `grey_rocks` (the graph gives them as a quest item).
  - Pride: also Necrophage Oil (302) and a Grapeshot (402).
  - Sins: 60 orens on every ending, and 750 XP with Hermit's Armor for the curse (killing the striga stays 500 XP).
  - Intruder: 2000 XP and 100 orens on all eight endings.
  - Unchanged: To the Rescue, Evil Never Sleeps, What Lurks, the Dark Side, the Mushrooming.
  - Coin notices inside quests (fact 175 + `REWARD_GOLD_COINS`: the journal, the nemeton, the figurine, the forktail, the
    mushroom treasure) are paid on top by the outputs that show them. Two notices belong to graphs no node serves
    (`s01mq03_no_striga`, `s01mq06_massacre_02`).
  - An output pays once. Endings already reached keep what they paid.
  - New players now leave the tutorial at level 1 (the exam made them level 2). The tests that used the exam to level up
    now use the griffin, a wraith and the gargoyle king (1100 XP).
  - The maintainer expects to change amounts and items later. Today that means editing those two places and regenerating
    the story; making them editable from the dashboard was offered, not built.
- **Sins not offered:** now on f178, plus the server-saved completion facts; unconfirmed on the device.
- **Not served, as before:** the Intruder's 24-hour timer graph (`s01mq06_timer`, fact 33), the troll attack (474), the
  blacksmith's after-quest scenes (383, 467-471).
- **Builds:** 21:34 (`...-0.2.0-sixth.apk`), 22:07 (`-seventh`), 22:18 (`-eighth`: the Wisp stump wiring, installed and
  confirmed by the maintainer).
  - **2026-10-11 00:02:** `local/release/Witcher-Monster-Slayer-Revival-0.2.0.apk`, with the chest wiring, the 0 s effect and the
    reward list. Runtime rebuilt (its client builder carries the new hook), release key, `apksigner verify` ok. The hook
    differs, so the app offers "Update the game". **Not installed yet:** the phone had left adb.
  - Device check: install, "Update the game", restart the game, tap the treasure again. The chest should fade out and end
    the quest with 250 XP and 100 orens. The wisp's effect should be gone, and logcat (tag Frida) should show
    `graph wiring fixed: Investigation FollowingNode -> Fadeoutblacktransition`.
  - `lintRelease` stops on its only error, `companion/local.properties`' unescaped `G:` (the machine's own file, unchanged since
    10-05), so the APK was built with `assembleRelease` as before.
- **Tests:**
  - `server/tests/test_season1.py` (9): the order of offers, completion facts, the map sale, the mushrooms, the hunt circles,
    the troll trigger, a hidden giver kept Normal, a permanent effect without a timer, the wisp's timer ended by 0 s.
  - The reward list changed the expected amounts in the exam, griffin, Joint Venture and Good Money tests. The shop test now
    sets a 300-oren purse in the profile, and the level-up and skills tests reach level 2 with three prologue rewards.
  - `test_tasks_season1_trinkets_follow_endings_and_catch_up`, `test_time_for_quests_rides_on_the_weather`.
  - The playthrough runs in an order the prerequisites allow and checks facts 177-188 and 31.
  - Full server suite (310 on Windows): only the 18 known Windows-only failures. `story_audit.py`: 0 errors, the same 4 warnings.
    `tools/client116` tests and the hook bundle compile pass.

## 0.2.1 (2026-10-11): Report on GitHub, in-game notes
- **Published:** `0.1.0-alpha` (release) and `0.2.0-alpha` (a **pre-release**: the 00:02 build, without Save Data). The app's update
  check reads `releases/latest`, which skips pre-releases. Remote tags carry no `v`; `Updates.newer` ignores the `-alpha` suffix.
- **Report on GitHub (`DebugInfo.issue`):** signed out, GitHub's sign-in carries the whole link in `return_to`, and with the full
  phone header (~2,000 characters) signing in ended on a 500 at `github.com/session`. The issue now gets a two-line summary
  (~600 characters). The button first makes the same zip as Send a report (after a "this goes public" dialog), and the issue
  names the file to attach. Tested on the Xiaomi: sign-in with 2FA lands on the prefilled issue, and the zip is in Downloads.
- **Version 0.2.1** (z: app only). Against 0.2.0-alpha the runtime differs only in `defaults/news/release.json` (hook bundle and
  Gadget byte-identical), so its players keep their game; 0.1.0 clients (`builtFor` 0.1) are still offered "Update the game".
- **What's new:** `news/release.json` holds the 0.2.1 notes, everything since 0.1.0 (one item, plain ASCII, 4,045 characters:
  without a `{{img=` tag the news window is one TMP text, so no `<`). `test_news` passes. The posting copies (GitHub, Discord
  in six messages under 2,000 characters, Reddit) are in `local/release/notes-0.2.1/`.
- **Build:** runtime rebuilt, `local/release/witcher-monster-slayer-companion-app-0.2.1-arm64-v8a.apk`, installed on the Xiaomi.
- **Server tests on this PC:** `server/.toolchain` is not installed, so `dev.py` refuses to build. The system SDK works
  (`C:\Program Files\dotnet`, 10.0.401): set `dev.DOTNET` to it before importing the tests.
- **Open, Save Data restore** (`MainActivity.onActivityResult`, request 2): it deletes `state/profiles` before reading the zip (a
  wrong or empty file wipes the progress and still says "restored"), the running server keeps the profile in memory and writes
  it back on its next save, and entry paths are not checked (zip slip inside the app's files). The 0.2.1 notes tell players
  to stop the server first.

## 0.3.0 (2026-10-22): the eight field reports, weather and heads
Uncommitted. Plan: `C:\Users\iyave\.claude\plans\here-are-some-issues-encapsulated-dream.md`. Version 0.3.0: hook.js changed (y), so
every installed game is offered "Update the game". Causes were found in the 1.1.116 binary with capstone (`local/il2cpp116/in`,
names from `script.json`); none of these is confirmed on a device yet.
- **Oils and skills gave no bonus:** every effect went out at apply time 1 (OnStart). `Player.Construct` (0x18B7064) applies those
  before the fight has a target or a critical-hit meter (`AdrenalineModule`, added from NotifyTargetSet), so the family oils
  (`TryToImproveAttacksAgainstFamily` 0x1B0487C), the oil skills (`HasUsedProperOil`) and every meter effect returned without a
  change. `Reconstruction.FightStart` gives effects 4, 15, 22, 23, 27, 28, 29-39, 56, 59, 80 apply time 22 (OnTargetSet, applied once per
  fight by `Player.NotifyTargetSet` 0x18BA58C). Blizzard is now effect 4, 25 meter points (59 only keeps a floor). Static data only.
  Guard: `test_target_and_meter_effects_wait_for_the_fight_target`. **Device check:** a ghoul falls faster with Necrophage Oil.
- **Nemeton stuck after completion:** with no bomb equipped EndNestCombat (53) sends BombId −1, `checked((int)ReadUInt())` threw,
  and 53 had no refusal, so the game waited for good. Now `ReadInt()`, and 53 is refused with `[0]` on any fault.
- **Lothar's map was free:** nothing starts `s01hq03_map_payment` ("payment"); the sale ends in the map graph's `map_bought`
  (node 399, output 1118; `map` is the earned hand-over, f116 ≥ 2 or f154 ≥ 2). `PRICES` is per node output
  (`s01hq01_map.map_bought`: 500), taken the first time, only when the player has it (`StoryEngine.PriceOf(node, output)`); the
  no-node price path is gone. Story JSON regenerated from `local/cache/story/` (only the prices changed); `story_audit.py` 0 errors.
- **Nemeta moved every day:** `playable_locations.py` picks a cell's anchor from its raw candidates by a hash of the position
  (`nest-v3`, no epoch), sends it every day as an extra place `lab-<cell>-<epoch>-5999`, and drops the day's places within the
  spacing of it. Kind and monsters still change daily (`WorldNests.ForCell` unchanged): the maintainer's choice. A map rebuild can
  move it (no longer: see "Nemeta keep their spots"). Story nemeta are givers and still follow the player (350 m).
- **Bestiary entries vanished after a restart:** the game lists a monster from the fight's start (`FightNode.EnterNode` adds it
  with 0 kills); the server saved only wins and RPC 7 dropped zeros. A lost or fled world or summoned fight, and the fights a lost
  nemeton run reached (the client sends an empty details array for the rest), now keep `Kills[m] = 0`, and RPC 7 sends zeros.
  `worldEncountered` and `SummonedMonsters` keep the encountered monster itself (a map request during a fight dropped expired
  spawns, so the win was lost). Not covered: a server restart mid-fight, a lost story fight.
- **Head reverted to the first one:** SetCustomizationHead (28) was only echoed and GetPlayerInfo always sent head 1. Now
  `PlayerState.Head` (customization_heads ids 1-3), in RPC 3 and the friends list (`FriendData.HeadId`). The client also ships
  `head_east_1` (male and female) with no row; not added.
- **Weather never worked on the phone:** musl reads `/etc/resolv.conf`, which Android lacks, so the server's lookups went to
  127.0.0.1 and every answer was Clear (all field logs: code 6; the log's `source=` only says a URL is set). The app relays
  Open-Meteo (`ServerService.startWeatherRelay`, loopback 18095, the forecast path only) and the server gets
  `--Weather:Url http://127.0.0.1:18095/v1/forecast`. The CA bundle and `SSL_CERT_FILE` left the runtime. `restart.py` (PC) still
  asks Open-Meteo directly. **Device check:** the dashboard's weather `lastFetchOutcome` is success.
- **No game without internet:** `PreGameConditionsModule.CheckNetworkAvailability` (0x199F464) needs `internetReachability` ≠
  NotReachable, then TCP to `ConnectionTester.KNOWN_HOSTS` (google.com:80, facebook.com:80); `SyncedTime` sets Initialized and
  unblocks input only after a non-zero NTP answer (`HandleTimeSyncRequests` 0x19B0D40). hook.js stage "offline play": reachability
  0 → 2, `ConnectionTest.FromHost` non-loopback → 127.0.0.1:18080, `TimeSyncTask.Run` replaced by the phone's clock (the
  server's too); `offlineHosts` (those and the NTP hosts) resolve to 127.0.0.1. **Device check in airplane mode.**
  - **The first 0.3.0 install (12:23 build) showed no monsters:** `Run` answers NTP milliseconds counted from 1900, and
    `HandleTimeSyncRequests` adds −2208988800000 (`x28`, 0x19B0DD4) before `FromUnixTimeMilliseconds`; the replacement gave
    Unix milliseconds, so the game's clock stood in 1956, before every monster's window. It now answers `Date.now() + 2208988800000`.
- **Device test 2026-10-22 (maintainer):** airplane mode, oils, Resolve, nemeta without a bomb and their fixed spot, the
  bestiary, the head and the sea all work. Two follow-ups:
  - **Hit Reflection ("Retribution") dealt no damage:** the skill (`hit_deflection`, 6) had only the unlock (50, which installs
    the deflect); the reflected share is `SwordModifiers.DeflectModifier` (+0x108, +0x60), which only ImproveDeflect (82) raises
    (`SwordModule.DealDeflectDamage` scales the incoming hit by it). Now (82, 30, OnStart): 30 % from the later wiki table (the
    pre-1.2 one gives no number); the sword module exists at OnStart. Audit of every combat effect's `Apply` (module it reads,
    with the generic `GetModule<T>` resolved through `.rela.dyn` and `ScriptMetadataMethod`): Sword, Health, Signs and Bomb3D
    effects work at OnStart (`Player.Construct` builds those modules first); the meter effects needed OnTargetSet (done); and
    TryDealFireDamage (58) builds `DealFireDamage(100, power)`, which strikes the caster's target, so at OnStart the Melltith
    sword never burned: now OnAttack (2, applied by `SwordModule.DealSwordDamage` on every hit). Every skill description's `#0`
    now has its effect row.
  - **Weather "failed-clear-fallback":** the relay answers through `adb forward` in 0.1-0.16 s with Open-Meteo's JSON; the failure
    was the airplane-mode test's, kept for the whole 15-minute period. A failed look is now retried after a minute
    (`WorldWeather.FailedRetry`), the reason goes to server.log ("Weather fetch failed: ..."), and the GetWeather line shows
    the answer's real `source`/`value` (observed, cached, stale-cache, fallback) instead of only "open-meteo".
- **No Google sign-in in the game (maintainer, 2026-10-22):** hook.js stage "no sign-in window". `LoginWindowAdapter.Show`
  (0x17AE78C) is skipped when `gameStarted` (after a failed silent sign-in, or from the settings); the window before the game is
  unchanged. After `SettingsWindow.UpdateLoginInfo` (0x1819B48, also run by `OnInitialized`) the settings' `_loginParent` (+0xF0)
  and `_signInText` (+0x138) are set inactive. **Device check:** no sign-in pop-up in the game, no sign-in part in the settings.
- **The sea:** the builder keeps `natural=coastline` in a new `coastlines` table + R-tree and the extract's header box in
  `meta["bounds"]` (`covers()` uses it). Maps built earlier have neither and work as before (no schema bump): players rebuild.
  `FeatureIndex._document` adds water areas from `sea_rings`: the coastline cut to the box in Mercator and joined, the box edge
  walked clockwise (the sea is right of a coastline), islands as holes, a box no coast crosses decided by the nearest coastline's
  side (`coast_side`, within 50 km, else land), no sea where a coastline ends inside the box. Monaco: offshore tiles all sea, Port
  Hercule 46 %, the Rock 47 %, 1-4 ms a tile. Placement sees the sea as water: points at the waterline and on piers go (Monaco's
  casino cell 17 → 11 places).
- **Old tiles after a new map:** the game keeps every tile on disk (`cache/Google.Maps/Feature`) and never asks again, so a
  rebuilt or other region (or tiles sent before a map existed) kept the old look. The tile service names its map in `/health`
  (`map`: codec version, source file, timestamp, coastlines); hook.js stage "map tiles" removes the cached tiles when it changes
  (marker `Google.Maps/revival-map`). **Device check:** after a rebuild game.log shows `map tiles: a new map`.
- **Tests (Windows, 2026-10-22):** full server suite 313: 20 fail, every one also failing at HEAD (`2847552`, checked in a scratch
  worktree): the 18 Windows-only ones, and two that still level up and buy with the Final Exam's reward, which became nothing on
  10-10 (`test_reconstructed_skill_purchase_checks_level_points_and_persists`, and `..._world_monsters_spawn_on_safe_places_...`
  after its fight and herb parts): not fixed, they fail on Linux too. Map suite 75 (+ 2 Monaco tests with `local/venv`), `tools/client116`
  tests, `story_audit.py` (0 errors, the same 4 warnings) and the hook bundle pass. New tests: the apply-time guard, nest `bomb=-1`, the
  map sale, the head across a restart, zero-kill bestiary entries (summons, nemeta), nemeton spot across days and tuning, `SeaTests` (6),
  Monaco's sea, the tile service's map name.
- **Build 2026-10-22 12:23:** runtime rebuilt (no CA bundle; checked: sea, nest-v3, map name, both new hook stages, 0.3.0 notes in
  `runtime.zip`), `local/release/witcher-monster-slayer-companion-app-0.3.0-arm64-v8a.apk` (versionCode 300, release key, `apksigner
  verify` ok, the same certificate as 0.2.1). Installed on the Xiaomi 14:18 (`adb install -r`); the maintainer found no monsters
  (the clock, above). Rebuilt 2026-10-22 ~14:50 with the clock fix, the sign-in removal and their notes: the same file name (verified,
  same certificate). `...-0.3.0-clockfix-arm64-v8a.apk` is the clock fix alone, kept as a fallback. After installing: start the
  server once, then "Update the game" (the hook changed again).

## 0.3.0 rebalance (2026-10-22/23): presets, rewards, wiki spawns, XP, scrolls, consumables, trinkets
Uncommitted, beside the field fixes above. Plan: `C:\Users\iyave\.claude\plans\we-are-working-on-breezy-trinket.md`.
Maintainer's rule: **anything not vanilla is tunable**.
- **Presets** (`Net/WorldTuning.cs`, `Admin/TuningRoutes.cs`, the Tuning page's preset bar):
  - Revival (defaults) and Vanilla (each `Setting`'s `VanillaValue`) are built in and read-only; the player's own presets are
    `world/presets/custom[-n].json` `{name, values, rewards}`.
  - `world/tuning.json` is schema 2: the active preset and its resolved values (the placement service reads `places.*` as before).
  - A v1 file becomes the preset "Custom" and stays active, so nobody's settings reset. Editing a built-in one forks a copy.
  - Routes: `PUT /api/tuning`, `POST /api/tuning/presets`, `PUT|DELETE /api/tuning/presets/{id}`, `PUT /api/tuning/active`.
  - New settings: spawns.* (wiki tags, natural off streets, boosts ×3/×6, rain roaming, level gate: all vanilla behaviour per the
    maintainer), xp.baseByRarity, xp.vanillaCurve (Revival 0), nests.expPercent 200, nests.gold 100, tasks.goldPercent 200,
    tasks.exp 200, inventory.startSize 400 / maxSize 2000, bestiary.* (Revival 3/25/100, 2/10/20, 1/2/4; Vanilla pre-1.2
    3/50/150, 2/10/30, 1/2/6), quests.softCap/hardCap 800/1000, trinkets.buffs, shop.scrolls, shop.weatherItems.
- **Rewards page** (`Net/Rewards.cs` `RewardTables`, `/api/rewards`, dashboard "Rewards"):
  - Quest endings: `RewardTables.Groups`, keys `node.output` or `prologue.<key>`. Vanilla = the story file's and `RewardFor`'s
    amounts (the wiki's v1.1). Revival = the plan's table.
  - Daily pool: items per claim and weighted rows. Level-up rewards: levels 2-40 (Vanilla = the wiki's pre-1.2 list).
    **Every level needs an item:** `LevelUpWindow` waits forever without one.
  - Paid in `StoryEndBehaviourGraph` and the prologue branch (`GrantItems`, `WriteGear`). Mid-quest outputs (fights, coin
    notices) keep the story's amounts. Quest bag slots come from reached outputs (`Economy.QuestSlots`).
- **Spawns from the wiki** (`story-1.1.116/wiki_bestiary.py` + `wiki-bestiary.json` snapshot of EN rev 580603 / PL rev 235511):
  - Sentences map to the client's own `MONSTERS/OCCURANCE/*` phrases (EN and PL; a few PL keywords). Per category EN wins,
    then PL, then the client's tags.
  - `world-bestiary.json` keeps `client_tags` and `tags_source`. 21 species changed tags, 8 rarity, 1 skulls.
  - Rules in `WorldSpawns.Fits` and `BoostOf`. NEUTRAL2 never on urban ground (town parks are grassland). Rain lets WATER+RAIN
    roam off water. Boosts multiply: increased ×3, significantly ×6.
  - Level gate: `WorldSpawns.Allowed`, through `ForCell(playerLevel)`. The Aura now uses `DrawBalanced` with the balance rules.
- **The bestiary's text:** `ClientTexts` (`GET /revival/texts`) serves INFO_2 overrides (term references, so translated),
  trinket bonus lines, trinket modifier names and the weather charms' names. hook.js stage **"texts"** hooks
  `I2.Loc.LocalizationManager.GetTranslation` (0x1C933D8) and fetches them at start.
- **XP** (audit: the client adds exactly what the server saves; the field logs fit):
  - `Reconstruction.FightExp`: by rarity 100/250/600; xp.baseByRarity 0 goes by skulls.
  - Nests: vanilla amounts (base by rarity per monster, 250 clearing) × nests.expPercent.
  - First-kill uses `AllKills`.
  - `PlayerState.Fight` persists world, summoned and nest encounters across restarts.
  - In-flight retries wait for the first reply (`ReplayedResponseAsync`, `inflight`).
  - `LevelShown` re-sends a lost LevelUp window after the next boot; level-ups also pay the preset's orens.
  - Push 3 after XP-granting replies (the client's `QuestEndRequestNode` double-apply).
  - `xp.vanillaCurve` with `PlayerState.Curve` conversion at boot (level and progress kept); the curve is fixed per process.
  - Every grant logs its parts.
- **Trinket buffs** (`Net/TrinketBuffs.cs`, all 24 earnable): herbs, XP (+ attack vs family: player modifiers 921-926, effect
  28+family at apply time 22, derived and not removable), ingredients, nest gold, bag slots, a second unlimited station
  (instance 1020024).
- **Summoning scrolls** (`Net/SummonScrolls.cs`, ids 2-17, client slugs and texts):
  - Groups follow the descriptions with FULL_MOON_ONLY, but no level gate (round 2 below); a rarity falls back only when the
    family has none.
  - Rows are now always in static data (Reconstruction, not TaskCatalog).
  - Shop bundles 5000+id under Alchemy → Baits.
- **Consumables** (`Net/Consumables.cs`, type 7):
  - Items: Experience Scroll (modifier 9, +100%, 30 min), Ingredients Scroll (11, +50%), Rain/Fog/Clear charms (12, 22, 17; 1 h; slugs
    `interaction_booster`, `consumable_perfume`, `consumable_ringshaped_cracknel`, names from the hook).
  - RPC 99 replies `[ok][id][expiry]`; RPC 100 drops.
  - Weather: forced per player in RPC 67, and in the spawns for generations starting in the window. Push 91 and 67.
- **Capacity:** `BagSize` = start + bags + quest slots + trinket slots, capped by inventory.maxSize. hook.js native fix **"bag
  limit"** (`CanExpandInventory` 0x1A0E060 `cmp w8,#1000` → `#4095`).
- **Quest distance:** `ChooseStoryPlace` keeps places within the soft cap of the player, then the hard cap, then the nearest within
  it. `TooFar` re-chooses a saved place more than the hard cap from a known position, with a new place id.
- **Tests:**
  - `test_rebalance.py` (10, only its own: `load_tests`), `test_spawn_probe.py` (runs `tests/world_spawn_probe` with the new
    rule checks and re-pinned hashes), presets and Rewards in `test_tuning.py`.
  - Pins updated on purpose: Revival amounts, bag 400 (the boot-batch hashes: verified that only the bag size moved them),
    static rows.
  - Season 1 playthrough and the pre-1.2 bestiary audit run on the Vanilla preset (`PrototypeTests.tuned`). The 88/18/3 test
    runs with the level gate off.
  - Full suite (Windows): 327 tests, only the 20 known failures (16 Windows-only errors, file modes, the failed-save case and the two Final Exam tests; the world-spawn one now gets as far as its Final Exam purchase); `tools/client116` tests and the hook bundle pass.
- **Build 2026-10-23 00:49:** runtime rebuilt (its hook has the texts stage and the bag limit; its notes have the rebalance), then
  `local/release/witcher-monster-slayer-companion-app-0.3.0-arm64-v8a.apk` (`apksigner verify` ok, the same certificate). The
  field-fix build of 10-22 18:54 is kept as `...-0.3.0-fixes-arm64-v8a.apk`. **Installed on the Xiaomi 2026-10-23 00:54** at the
  maintainer's request (`adb install -r`, data kept; versionCode 300). The hook changed, so the app offers "Update the game".
- **Device checks still open:**
  - the texts stage (bestiary line in EN and PL, trinket Bonus lines, charm names);
  - the effects-panel icons (round 2: original ids for consumables, the "effect icons" stage for 901/902/921-926);
  - a 0-kill bestiary tier (equal cumulative values);
  - pushes 3, 5, 67, 69 and 91 taken live;
  - a bag over 1000;
  - the Use button on consumables.

## 0.3.0 field round 2 (2026-10-23): the maintainer's first device test of the rebalance
- **Presets always showed Custom:** the preset `<select>` sits inside `tuning-form`, so choosing one marked the form dirty and
  `presetAction` asked "Drop the unsaved changes?" with `window.confirm`. The phone's `DashboardActivity` WebView had no
  `WebChromeClient`, so confirm() answered false (and prompt() null) without showing anything: the switch was undone, and Copy,
  Rename and saving a built-in preset's copy did nothing. Fixed both (the select is no edit; `webChromeClient = WebChromeClient()`).
- **"Bag capped at 1000":** most likely the migrated Custom preset (startSize 200) + all five bags (800) = 1000, kept by the
  preset bug. Revival gives 400 + 800 = 1200: the >1000 device check is still open.
- **Rewards page on a phone:** items are a wrapping textarea (the daily pool's one item keeps the datalist); at <=650px each row is
  a card with column names (`labelCells`, `#view-rewards` in style.css).
- **Trinkets in the debug tools:** item kind `trinkets` (catalogue table `achievements`) adds or removes
  `Tasks.Achievements[id]`; pushes 24, 91, 69, 5.
- **Legendary scroll gave a drowner at level 2:** the level gate emptied the legendary pool and the fallback went down to common.
  Scrolls no longer use the level gate.
- **White effect icons:** the panel draws a modifier with `PlayerModifiersSettings.ModifierGUIPresets` (sharedassets1 path 3341;
  ids 1-8 the season buffs, 9-12 the boosters `consumable_01-04` = xp/alchemy/gathering/interaction, 15-24 the treats'
  `modifier_*`); any other id gets the default preset, which has no icon. Consumables now use the original ids (9, 11, 12, 22,
  17; live 911-915 modifiers in saves are ignored, they last an hour at most). hook.js stage **"effect icons"** lends presets:
  921-926 → 1 (sword), 901 → 16, 902 → 18 (`PlayerModifiersGUI.UpdatePlayerModifiersGUI` 0x1822CA8 caches the presets,
  `PlayerModifierGUISlot.Initialize` 0x18224B8 swaps the empty default).
- **No oren packs, no "buy orens" offer:** Tuning `shop.orenPacks` (Revival 0, Vanilla 1) filters bundles 77-82 and refuses RPC 76.
  Without packs `GoldOfferWindow` would throw, so hook.js native fixes **"no gold offer: shop/quick buy"** make the not-enough
  branches of `ShopPurchaseWindow.TryPurchase` (0x181A2DC) and `RecommendedPreparationWindow.TryPurchase` (0x1814864) return
  (each method's own epilogue). Short of orens, the purchase button now does nothing.
- **Open packs from the inventory** (Tuning `inventory.openPacks`, Revival 1, Vanilla 0): the inventory slot's management window
  (`ItemManagementWindow`, opened by `AlchemyItemSlot.OnManagementPressed`) drops packs with RPC 109; the server opens them
  instead (`Social:GiftIngredientAmount` Herba each, refused when the bag can't hold them) and pushes 5. `ClientTexts` sends
  `REVIVAL/OPEN_PACK` = "Open" while on; hook.js stage **"open packs"** relabels the window's Remove button
  (`_removeButton` +0xB0, the first TextMeshProUGUI below it via `GameObject.GetComponent(string)`) while it shows a `Pack`, and
  puts the button's own text back for other items.
- **Several map areas at once:** `osm_extract_index.FeatureIndexes` / `open_indexes` (both services take `--index` once per area;
  covers = a 5x5 grid in some extract, documents joined: each extract's areas and sea cut at its own bounds, roads once, area ids
  of later extracts prefixed `n-`; `meta.source_file` names the set, so the tile cache drops on a change). Companion: `Maps.all`
  (oldest first), names and links per file, `add`/`remove`; `ServerService.startMap` passes them all; `RegionActivity` is
  "Map areas" (each area with Update when its link is known, Delete; the list adds one). A map from before is the first area.
- **The settings' account section:** the "no sign-in window" stage hid only `_loginParent` (the sign-in buttons) and
  `_signInText`; the rest of the section stayed (settings_window / Content: the heading "--- ACCOUNT ---", and "Login" with its
  Title, UserIdTile and LogoutButton). It now hides the "Login" block (`_loginParent`'s parent) and the heading
  (`Transform.Find` on Content), in `UpdateLoginInfo`.
- **Device checks:** the effect icons, the Open label and the account section (hooks), the shop when short of orens, two map
  areas.

## 0.3.0 field round 3 (2026-10-23): Open in the pack's own window, the account heading, yourself as a friend, nine languages
- **"Packs only have a Send button":** the pack's info window (`InventoryItemWindow`) has one button, Send (`OpenFriendsPanel`
  0x17D2A0C opens the friends panel); the count window is behind the inventory slot's small management button. hook.js "open
  packs" now also: labels that button with the server's Open text (`_actionButtonText` +0x128 after `LoadData` 0x17D14B8) and
  replaces `OpenFriendsPanel`: for a pack it calls `AlchemyItemSlot.OnManagementPressed` (0x18C9F18) on the slot tapped last
  (`AlchemyItemSlot.OnClick` 0x18C99E0; its item +0x80 must be the window's `Data.Item`, Window<T>.Data +0x78), which opens the
  count window with the right count; anything else goes to the friends panel as before. While the count window shows a pack,
  its question and button terms (`UI/PANELS/ALCHEMY/MANAGEMENT_REMOVE_HEADER`, `MANAGEMENT_REMOVE`: "Do you want to throw away
  this item: #0?", "Throw away") answer the server's `REVIVAL/OPEN_PACK_HEADER` / `REVIVAL/OPEN_PACK` (`packWindow`,
  `PACK_TERMS`).
- **Account heading still showing:** the name lookup is exact ("--- ACCOUNT ---", sibling 9 before Login 10 in settings_window /
  Content), so the stage now also takes Login's preceding sibling and logs `settings: hidden <names>` once: the next report says
  which objects went.
- **Yourself in the friends list** (Tuning `friends.self`, Revival 1, Vanilla 0; `SocialService`): the list starts with your own
  entry (no stored edge); 106/107 accept your own id (a gift to yourself needs only the last one opened, its day is sent as 0 so
  the game's countdown never waits); 103/104/105/108 still refuse it. `ValidGift` allows sender == receiver.
- **Nine languages** (I2Languages order en, pl, de, es, it, fr, ru, pt(-BR), ja):
  - `Net/GameTexts.cs` holds every server text the game shows, worded with the game's own terms (family names, "gold coins",
    "crafting station", the Spanish "santuario", trinket names); `TrinketBuffs.Line` builds the bonus lines from it.
  - `/revival/texts` values are a string (bestiary lines: term references) or `{"en": …, "pl": …}`; hook.js `pick` uses
    `LocalizationManager.get_CurrentLanguageCode` (0x1C8EB68) before any "-", else English.
  - What's new: `news/release.<language>.json` beside the English `release.json` (same id and items;
    `NewsFeed.ReleaseNotesFor`: the player's language, its base, English); the app copies every `release*.json` at start.
    Change all nine together: test_news checks each translation keeps the English file's id, title and number of items.
- **Device checks:** the info window's Open and the count window's texts in a few languages, yourself in the friends list,
  `settings: hidden` in the report, What's new in another language.

## 0.4.0 (2026-10-24): shop prices, chests, packs and what they held
0.3.0 was released by the maintainer on 2026-10-23. Their decisions for 0.4.0: a price for every shop item on the dashboard,
packs "a lot more versatile" with roots the most common drop and monster drops rare, the game's two unused sets added.
- **Prices** (`RewardTables.Prices`, bundle id → orens, on the Rewards page's "Shop prices" section; `catalog.shop` lists the
  bundles with their contents and Vanilla price). Vanilla is each bundle's `GoldPrice` (the community prices); Revival
  (`RewardTables.RevivalPrices`): potions and Falcon two thirds, bombs and bags half, oils, ingredients and stations 0.6, baits
  and gear three quarters, scrolls and charms 0.8, rounded to 5; chests by hand (a quarter below their parts).
  - `Economy.FreezePrices` (called by `StaticDataSnapshot`, which takes `WorldPolicy` so the tuning is loaded first) keeps the
    table and the daily discount the game was given at start: `Price`, `PriceOf`, `UnitPrices`, the `shop_bundles` and
    `shop_lures` rows all read it, so a purchase is charged what the shop shows and a new price waits for the next start.
  - Daily deals: Tuning `shop.dailyDiscount` (Revival 40, Vanilla 25) for every bundle with a nonzero `DailyDiscount`.
- **Chests:** 64 and 65 cost more than their parts before (authored 250/900): Vanilla 160/490, Revival 90/280. New: 66
  "Scrolls and bombs" (Lesser scroll ×2, Grapeshot ×3, Dancing Star ×3; sold only with `shop.scrolls`) and 67 "Set of bait"
  (one of each sold bait); the client has their names, descriptions and `icon_bundle_66/67`.
- **Packs** (`RewardTables.PackDraws` and `PackPool` rows kind/id/weight/min/max, the "Packs" section): Revival 3 draws of Radix
  50, Herba 25, tissue 15 and each family's remains 1 (about 1 pack in 4 holds remains); Vanilla 1 draw of Herba 3-6 or Radix
  2-4 (the pack's own description). `DrawPacks` merges the same item and orders the stacks rarest first. Presets saved before
  get Revival's (`RewardTables.Complete`, used by `Parse`). Pack rows must be inventory kinds (`Economy.TypeOf`).
  - Opening (109, `HandleDropItems`): the draw must fit the bag; the reply adds `[int n][int type][int item][int amount] × n`
    after its usual fields (the game's `DropFriendPackResponse` reader stops after them).
  - Gifts (107, `SocialService.Recover`): one pack drawn with the gift's receipt as the seed (a retry or recovery draws the same);
    the reply names the rarest stack (the game's gift window shows one) and `PlayerService` pushes the inventory for the rest.
    `Gift.Amount` / `Social:GiftIngredientAmount` no longer decide anything.
  - While the pool holds more than herbs and roots, `/revival/texts` appends `GameTexts.RarerFinds` (nine languages) to
    `ITEMS/DESCRIPTIONS/PACKS/PACK_HERBALIST`.
- **hook.js "open packs": what the packs held.** After `DropFriendPackResponse.Factory.Deserialize` (0x247F888) it reads the
  stacks from the message's ByteBuffer (`TypeMessage.Data` +0x10: `_buffer` +0x10, `_readPosition` +0x1C, `_writePosition`
  +0x20, big-endian); after `ItemManagementWindow.OnDropItemsResponse<object>` (0x1876F78) it opens the game's item-claim
  window: `PlayerInventory.GetItem` (0x1A0CC10, on the window's `_playerInventory` +0xD8, adds nothing),
  `ItemClaimWindowData(item, quantity, bigOpenSfx)` (0x18CFDDC) made with `il2cpp_object_new` (0x16D1564), the other stacks as
  `Pair<Item,int>` (first +0x10, second +0x18) added with `List.Add` through `il2cpp_runtime_invoke` (0x16D15C4), then
  `ShowWindow(content, true)` (0x1817864) fired with `SafeFire` (0x198DD1C) on `Window._signalBus` +0x18. It logs
  `open packs: shown N items`. The window steps through the list (`OnButtonClick` compares `_currentItemIndex` +0xC4 with its
  size).
- **Device checks:** prices as on the Rewards page and charged as shown, daily deals 40% off, chests 66/67 with name, icon and
  description, opening one and five packs (the claim window, the reward sound, `open packs: shown` in game.log, the counts), a
  gift to yourself showing the rarest stack, the pack's extra description line.

## 0.4.0 field round (2026-10-24): quests, oils, level-ups, pack windows, fight lag, character
Uncommitted, in 0.4.0 (not released; the hook changed again, so the app offers "Update the game"). Plan:
`C:\Users\iyave\.claude\plans\we-need-to-adrress-wobbly-puffin.md`. Maintainer's choices: oils get a Tuning switch and a Vanilla
description line; the four f33 = 0 Intruder endings are a Tuning setting (Revival on); performance = map requests, hook hot paths,
tiles; **map density stays 18 per cell** (lowering it was offered and declined). None of this is checked on a device yet.
- **Sins candles** (first one never burnt out): the candle graph (`s01mq03_candle`, the only counter of candles: f26 1→2→3→−7,
  f15 = 0, removes effect 4) had no node, and RPC 57/60/77 always sent an empty `ExpiringQuestNodeInstances`
  (`Dictionary<long,int>`, instance → Unix time; `StoryModule.UpdateTTL` 0x19A6814). Now an **Auto (5)** node
  (`AutoQuestPoi.OnUpdate` fires it at that time) with `timer` [effect, seconds] in the overlay (`season1_quests.py node(timer=)`),
  `StoryEngine.Node.Timer`, `BesidePlayer` covers 5, `PlayerService.WriteNodeTimers` (the saved modifier's expiry, else now +
  seconds). Candle shows on f15 = −1 & f147 < 2. Walk-through lights and burns three candles.
- **Thorstein's Conversation button:** the shop graphs (`thorstein_in_shop/s01/.../bg_ts_*`) only queue node 316 (Sins) / 452
  (Intruder); `FireQueuedGraph` 0x17E89D0 finds the map node by id. Node ids now 316/452 (lure 18085, armour 18086, `vogt_end`
  18167 pinned). Sins Thorstein shows on `f26=0` (was `<1`: the candles end at f26 = −7, which brought him back). Intruder Thorstein shows from f70 ≥ 6 too; `vogt_end` also after a first-fight win (f59 = 2).
  `season1_graphs.py` extracts the shop graphs (cache `local/cache/story/season1-graphs.json` regenerated: only 8 new graphs).
- **New outputs are numbered after 1276** (`node(late=True)` in the overlay): candle 1277-1279, Intruder timer 1280-1282. Saved
  progress keeps output ids only (`StoryProgress.Active` is unused), so node ids may change.
- **Intruder endings:** `s01mq06_timer` (effect 6, sets f33 = 2) is an Auto node after the sorcerer's deal (f27 = −4). Tuning
  `quests.intruderAllEndings`: hook.js rewrites `s01mq06_vogt_02`'s two `FactRequirement {33, Equal 0, 0}` to `{33, LowerThan 4,
  2}` on their first `FactRequirementNode.HasDesiredValue` (0x1962D3C; FactRequirement +0x48: Value +0x10, Operator +0x14, FactId
  +0x18; graph name via Node.graph +0x20). Walk ends on `reward`. Logs `intruder: f33 = 0 asked in <graph> (kept)` for others.
- **Mushrooms:** `QuestPoiInstance.ShouldBeInstantiated` (0x1909F58) needs `Activated` (+0x58), set only for the tracked quest.
  Tuning `quests.collectingUntracked` (Revival 1): non-giver display 5/7 nodes show anyway (JS leave handler: few quest POIs).
  Tuning `quests.collectingDistance` (Revival 100, Vanilla 200): patches `cmp w8,#200` at 0x1909214 (`1f210371`). game.log:
  `collecting: a find is on the map`, `collecting: walked N m`, `tracked quest N (by the player|story)`.
- **Oils** (Tuning `combat.oilsMultiply`): `CalculateSwordDamage` 0x1938FA8 returns `Damage` (AdditiveBonus +0x14, Value +0x18);
  the bonus sums hit type + attack + oil (`SwordModifiers` +0x108, `OilModifier` +0x58, value +0x10). On, the hook moves the oil
  onto Value × (1 + oil). Off, `ClientTexts` appends `GameTexts.OilBaseDamage` to `ITEMS/DESCRIPTIONS/OILS/OIL_*`.
- **Hook settings channel:** `/revival/texts` now has `settings` (`WorldTuning.GameSettings`); hook.js `SETTINGS`,
  `whenSettings(apply)` run inside `loadTexts`' `Java.perform` after the texts. game.log `settings: {...}`.
- **Parry XP:** with Hit Reflection every perfect parry is a deflect (`Details[3]`, `Reconstruction.DetailDeflects`). Tuning
  `xp.deflectsAsParries` pays them (`PlayerService.PerfectParries`, world fights and nemeta).
- **Level-up windows:** `BuildGetPlayerInfoPayload(boot: true)` caps the boot's experience below `LevelShown + 1` when the saved
  level is higher; a replayed settled request re-pushes its levels (`announcedLevels`); debug "level" sets `LevelShown`;
  `Rewards.Validate` refuses level rewards the push cannot carry (`PlayerService.LevelUpKinds`). Not done: reconnect without a
  boot (D) and the level-3 in-app clear (F) from the plan.
- **Pack windows:** the hook's `OpenFriendsPanel` replacement now calls the info window's `Close()` (vtable +0x240/+0x248), as
  the game's `OpenFriendsPanel`/`UseSummoningScroll` do, so the last pack returns to the inventory. The claim window not showing
  on 0.4.0 is **not explained** (calls, offsets and classes all check out statically): every step is logged now (`open packs: the
  reply lists …`, `… shown N items`, `claim window: loads N items`). **Next: a report zip after opening packs.**
- **Fight-start lag:** `GameSocketService` answers 40 and 87 beside the in-order queue (`BesideQueue`); `FrameCodec.WriteAsync`
  holds a per-stream lock per frame; `HandleApiAsync`'s after-reply part (`AfterReplyAsync`: level-ups, trophies, pushes) runs one
  reply at a time; the map observation is recorded before the answer. `PlayableLocations`: epoch-0 lookups are shared only within
  one reply (`PlayableLocations.Lookups()`, a thread-static memo around the handler switch: a 2 s cache broke the relocation
  refusal test, which changes the placement answer between requests). `SetArea` (LoadCells 88) still fetches the centres in order:
  doing it in the background made two relocation tests fail once each in full-suite runs (not reproduced alone or under parallel
  load), so it was put back. 60 stays in order (a stale node list after a quest step would undo it on the map).
- **Hot hooks:** `fastHook()` (CModule listener, JS fallback) for `GetTranslation`, `get_internetReachability`, `Locate`;
  game.log `fast hook: <name>` or `fast hook in JS: <name> - <reason>`. The C sources compile with Frida 17.15.3 on the PC
  (scratchpad `cmodule_check.py`), and the texts listener was tested on a stand-in function. gps.js is unchanged (its per-frame
  callback returns at once; its write probes are on the network thread).
- **Tiles:** `FeatureIndex._seaward` keeps the side per 0.05° cell no coastline box reaches (`sea_cells`).
- **Character:** `POST /api/profiles/{id}/character {gender, head}` (`AdminServer.CharacterWrite`, `PlayerService.Character`,
  `DebugUpdate(markDebug: false)`), receipt `profile-character`; `ProfileDetail.character`; dashboard "Character" box
  (`characterPanel` in app.js). Head ids 1-3 only.
- **Save Data restore** (`MainActivity`): refuses while the server runs, unpacks to `state/profiles.restore`, zip-slip check,
  requires `players.json`, swaps via `state/profiles.previous`.
- **Tests:** new in test_season1 (candles, Thorstein), test_rebalance (deflects both presets, retried fight's level-up, boot XP cap,
  texts settings and Vanilla oil lines), test_debug (character route, LevelShown), test_prototype (slow map request), map
  `SeaTests`. Fixed two flaky tests: the date-dependent nemeton test (boss of the first fight's kind) and Good Money's place
  rings (150 m apart, so the second cocoon's 40-150 m band had only its edge, failing 2-4 runs in 10). Full suite (Windows, 337):
  only the known Windows-only failures and the two Final Exam tests. Story regenerated: `story_audit.py` 0 errors, the
  same 4 warnings. `tools/client116` tests pass; the hook bundle compiles (`frida.Compiler` needs **absolute** paths here).
- **Build 2026-10-25 01:53:** runtime rebuilt (checked in `runtime.zip`: the new hook stages, the What's new, the sea cache),
  `local/release/witcher-monster-slayer-companion-app-0.4.0-arm64-v8a.apk` (the same release certificate; the 10-24 14:00 build is
  kept as `...-0.4.0-shop-arm64-v8a.apk`). **Installed on the Xiaomi 2026-10-25 01:54** (`adb install -r`, data kept). The hook
  changed, so the app offers "Update the game".
- **Report 2026-10-25 02:36** (`reports/witcher-revival-report-20261025-023640/`, Xiaomi): every hook stage ok, the three
  CModule fast hooks ran in C (`fast hook: reachability/asset keys/texts`), the settings arrived, `oils: the oil multiplies the
  blow by 1.48`. **Packs could not be opened at all:** "open the count window from the info window" and then nothing (no 109 in
  server.log). Closing the info window *after* firing the count window's ShowWindow (shown with hideCurrentWindow, which waits for
  the current window's hide to end) left the count window waiting for good. Now the info window closes first; asked while a
  window closes, the manager queues the next one and shows it when that one has closed. **Gifts showed one stack:** the 107 reply
  now lists the others after its own fields (`SocialService.Reply`), and hook.js shows them in the claim window queued after the
  game's pack window (`OpenPackResponse.Factory.Deserialize` 0x1E79ED0, `FriendsModule.OnOpenPackResponse` 0x1978EC0;
  FriendsModule `_playerInventory` +0x20, `_signalBus` +0x30). No client code checks a reply for unread bytes (the only
  `ByteBuffer.RemainingToRead` callers are serializers and the frame reader), so the extra fields are safe. Rebuilt and
  **installed on the Xiaomi 2026-10-25 03:01** (same file name, same certificate); the hook changed again.
- **Report 2026-10-25 03:08** (`reports/witcher-revival-report-20261025-030853/`): packs open now (count window, 109 with its
  list); the claim window failed for packs and gifts with `expected an integer`. **Frida 17 refuses JS true/false for a
  NativeFunction `bool` argument** (checked on the PC: 1/0 work, true/false throw; a NativeCallback receives numbers). So
  `showWindow(…, true)` threw after the items were resolved, and `setActive(…, false)` in "no sign-in window" has thrown since
  0.3.0 (the settings' account section was probably never hidden; the open field report about the "--- ACCOUNT ---" heading).
  Both pass 1/0 now. Rebuilt and **installed 2026-10-25 03:11**.
- **Device checks:** candle 1 → 2 after 15 min (night via "Time for quests"); the shop's Conversation in Sins and Intruder; a
  mushroom after 100 m with another quest tracked; the Intruder full ending; an oiled hit vs a Revival/Vanilla switch; parry XP
  with Hit Reflection; a level-up window after killing the app mid-reply; the last pack back to the inventory and the claim-window
  logs; `fast hook:` lines; server.log showing an encounter answered while a 40 is pending; the character at the next start; a
  Save Data restore with the server running (refused) and stopped.

## 0.4.0 additions (2026-10-25): more Tuning, hosted game files, community design
Folded into the unreleased 0.4.0 (the app version stays 0.4.0). Plan: `C:\Users\iyave\.claude\plans\radiant-tumbling-island.md`.
- **Tuning** (`WorldTuning.Settings`, the dashboard draws them; each keeps today's value as Revival):
  - **Nemeta group:** `nests.minLevel` (10, at most 10, so `TaskCatalog`'s nest-task check, made before the snapshot exists,
    never fails) and `nests.perDay` (3). `nests.gold` and `nests.expPercent` moved into this group.
  - **Experience:** `xp.perfectParry`, `xp.perfectAttack`, `xp.firstKill`, `xp.properOil` (15/15/100/50), read live.
  - **Skill points:** `skills.pointsPerLevel` (5), `bestiary.tierSkillPoints` (1).
  - **Skills (11):** the `SkillBalancePolicy` values that were server config (`Reconstruction:*`); the aura is in minutes
    (`skills.auraIntervalMinutes` and `skills.auraLifetimeMinutes`; `Parse` refuses a lifetime longer than the interval).
  - **Alchemy and rewards:** `alchemy.brewTimePercent` (`Economy.RecipeSeconds`: the `crafting_time` rows and the brew timer),
    `rewards.packEveryWins` (was `Social:GiftEveryWins`).
  - **Fixed at server start:** whatever the game reads from static data is read from `WorldTuning.Started` (set in
    `WorldPolicy`'s constructor), so the server and the game agree until the next start: the nemeta values, skill points, the
    skills, brewing time.
  - `PlayerService.InitialSkillPoints` (10) only applies to the old demonstration profile mode (reconstructed profiles start at
    0), so it is not a setting.
  - **Tests:** the three that set `Reconstruction__*` now write tuning.json. `test_aura`'s bad-value startup cases are now
    refusals in `test_tuning`. New tests: `test_tuning.test_the_games_own_numbers_reach_it_at_the_next_start`,
    `test_social_combat_pack_rate_is_a_setting`, and a parry case in `test_rebalance`.
  - **Full suite (Windows, 339):** 20 fail, the known set: 18 Windows-only plus the two Final Exam tests.
    `test_aura_bootstrap_preserves_saved_timestamp_without_summoning` fails at HEAD too (checked with a stash).
  - **Running the server tests on this PC:** a runner sets `dev.DOTNET` to the system SDK; it's in the session scratchpad, so
    recreate it from the "Server tests on this PC" note in the 0.2.1 section if needed.
- **Hosted game files (Internet Archive):**
  - **The item:** `witcher-monster-slayer-1.1.116-android` (archive.org/details/…), uploaded with the maintainer's own
    `ia configure` login. It holds the 23 APKs of `~/witcher_1.1.116_300085` and the 26 packs of `~/witcher_1.1.116_packs`,
    unchanged, 2.09 GB.
  - **How it was made (once):** `companion/.../assets/apks.txt` lists the 23 APKs as `size sha256 name`, like `packs.txt`. The 49
    files went up with the `internetarchive` package in `local/venv` (`ia upload`, each file under its own name); afterwards
    every file's size and MD5 in the item's metadata matched the originals. For another mirror, upload the same files under the
    same names and add its base URL to `PackDownloadService.MIRRORS`.
  - **Checked:** `base.apk` served at the right size through the redirect to `ia*.us.archive.org`; a Range request answers 206;
    the SHA-256 matches; downloads run at 5.6 MB/s on the PC.
- **Companion app:**
  - `PackDownloadService` has a hosted mode (pref `setup/source`, `hosted` by default). It downloads `apks.txt` into
    `files/game/apks` and `packs.txt` into `files/game/packs` from `MIRRORS`, through `downloadChecked` (`Download.kt`):
    resume with Range, a 200 starts the file over, size and SHA-256 checked, each mirror tried twice.
  - `ClientBuildService` builds from `files/game/apks` when it is complete (no installed game needed) and deletes both folders
    afterwards.
  - `SetupActivity`: 5 steps when hosted (phone, download, build, map, play) and 7 for Google Play; "I had the game: use Google
    Play" and "Use the Revival download instead" switch between them. The APKMirror path is gone.
  - The report's Setup line names the source and the mirror.
- **Notes:** What's new (nine languages) gained a Tuning line and a Guided setup line. The 0.4.0 drafts
  (`local/release/notes-0.4.0`: the three .md files and index.html) mention both, and the README setup section is rewritten.
- **Community server:** the design is in `docs/community-server.md`. Phones keep their worlds; a Cloudflare Workers + D1 backend
  handles accounts, cloud save, friends and the community features; results are taken on trust. Nothing built yet.
- **Device checks:**
  - A fresh hosted setup on a second phone, or on the Xiaomi after a Save Data backup: download, build, install.
  - The Google Play switch.
  - The report's Setup line.
  - A nemeta limit and brewing time after a restart.

## 0.4.0, third batch (2026-10-26): reset skills, quest places within a walk, lasting potions and oils, smooth walk
Still unreleased 0.4.0. None of it is checked on a device yet.
- **Quest places within a walk** (Tuning `quests.walkingCap`, Revival 1500 m, Vanilla 0 = straight lines only):
  - `playable_locations.walking_metres` builds a walking graph from `FeatureIndex.roads` (the ways whole, unclipped; motorways
    left out). Ways join where they share a node (the same int32 coordinates). A loose end within 25 m of another path splits
    that path there, which covers the pavements `skip_road` leaves out. The player and the places snap to the nearest segment
    within 150 m, then a cut-off Dijkstra runs.
  - The service answers `POST /walk {from, to[], limit}` with `{"metres": [m|null]}`; the server calls it through
    `PlayableLocations.Walk` (20 s timeout).
  - `ChooseStoryPlace` keeps only walkable places; with no answer, or nothing walkable, it falls back to straight lines.
    server.log: `Story place walking: N of M places within X m`.
  - On the Israel index (central Tel Aviv) the roads query takes 0.01 s warm (4.6 s cold) and the walk 0.29 s (12 MB). The
    walk averaged 1.28× the straight line, up to 1.97×. The saved place re-check (`TooFar`) is still a straight line.
- **Reset skills** (Tuning `skills.reset`, Revival 1, Vanilla 0; in `GameSettings`):
  - Server: request 2002 (`HandleResetSkills`, in `SettledMethods`) gives back every non-starting skill's `Cost`, then pushes 63
    (GetSkills). Reply `[byte ok][int points]`.
  - hook.js "reset skills": a button of its own on the details of every learned skill (`CurrentLevel` from 0; -1 is not
    learned). After `SkillLearnPanel.Refresh(slot, isHighest, cost)` the Learn Button is copied once per panel into the
    Learn Panel (`Object.Instantiate(original, parent)` 0x290F758, named `Revival Reset Skills`, found again by
    `Transform.Find`). The panel is a VerticalLayoutGroup (Header, Effects, Learn Button, Requirement Text; read from
    `gui_assets_all` with UnityPy), so the copy sits last in the column. The prefab saves no click listeners, so the copy
    has none of Learn's. `Button.OnPointerClick` (0x1E15F6C) takes its taps by the GameObject's name: the first asks to be
    sure, the second sends 2002 through `gps.js customRequest`.
  - First version (2026-10-26 field round): it reused the Learn Button of a fully learned skill only (`isHighest` = no
    upgrade left: Refresh hides the button), so the maintainer, with no maxed skill, never saw it.
  - `customRequest`: the 2001 envelope without its write tracking; the reply is taken in the `HandleReceived` replacement.
  - **Unverified on a device:** the copy's place and look in the column.
  - Texts: `REVIVAL/RESET_SKILLS`, `_SURE` and `SKILLS_RESET` (GameTexts, nine languages).
- **Fixed: only the first server push of a session reached the game** (2026-10-26 report `witcher-revival-report-20261026-013952`,
  older than 0.4.0):
  - `ResponsePropagator.SendResponse<T>` (0x187BF5C) skips a message whose id is in its `_responsesHandled` set and adds
    it after handling. Every push went out with id 0, so after a session's first push all the others were dropped:
    level-up windows (31), trophies (25), the purse after a fight (3), the debug tools' pushes, the skill reset's GetSkills
    (63) and 0.4.0's lasting effects (90). In the report: 91, then 90, 90 and 3 all dropped.
  - Pushes now go through `ApiProtocol.BuildPush`, with ids from the clock (`ms << 10`, counted up), so a restarted server
    never repeats one the running game has seen. 2003 is taken by gps.js before the game, so it was never affected.
  - The test client refuses a repeated push id.
  - This likely explains earlier field reports of lost level-up windows.
- **Potions and oils last** (Tuning `combat.lastingMinutes`, Revival 30, Vanilla 0):
  - `LastingEffects`: modifier id 10000 + the item's id. The `player_modifiers` rows are `lasting_<slug>`; the
    `player_modifier_to_effect` rows are the item's own potion or oil effect rows. Names are `NOTIFICATIONS/EFFECT/LASTING_<SLUG>`
    = `**ITEMS/NAMES/POTIONS|OILS/<SLUG>**`; that the game expands the nesting there is **unverified**.
  - 89 and 10 (`TakeLasting`, after the items are spent): as many potions as `PotionCapacity` (the one taken first goes) and
    one oil; the same one again restarts its time.
  - `takenForFight` keeps the new ones out of `WritePlayerModifiers` until 8, 114, 53 or 57 (or `TakenWindowSeconds`, 5
    minutes: a preparation left without fighting). The fight has them from its preparation already. Then `AfterReplyAsync`
    pushes each one as AddPlayerModifier's reply (90), as a quest's effect arrives, so the effects panel lists it.
  - **Field report (2026-10-26):** the saved profile had 10201 and 10301, yet the map's effects panel showed nothing. The
    likely cause, not confirmed: the old 91 push alone did not refresh the panel, or the fight-end push never came. Fixed by
    the 90 pushes above; the device check is below.
  - hook.js "effect icons" borrows preset 16 for potions and 1 for oils.
  - **Unverified:** that `GetActiveEffects` applies every effect type (Swallow's heal over time, the family-damage effects).
    Proper-oil experience and the oil and potion skills (`enhanced_oils` etc.) may not count for modifier-borne items.
- **Monsters drop orens** (Tuning `rewards.fightGold{Common,Rare,Legendary}{Min,Max}` 3–7, 10–15, 20–25 and
  `rewards.fightGoldPerTier` 25 %, the maintainer's ranges; Vanilla 0, on the assumption the original paid none per fight):
  - `Economy.FightGold`: a random amount in the rarity's range (a most below the least pays the least), plus the per-tier
    share for each difficulty step above 1 (the bestiary's 1–3), rounded half to even, so 3 to 38. CombatEndPayload (8, 114)
    adds it with the experience.
  - A nemeton adds its monsters' orens to its bounty, and those count even after the daily bounty limit. The nemeton
    summary's own gold line (`NestWinWindow._goldText`) shows the sum.
  - The fight reply has no gold field, and the regular summary (`RegularWinWindow`) has no gold line. So just before its
    reply to a won 8 or 114 (so the hook has it when the summary opens) the server pushes **2003** `[int orens]`, only to a
    session that has sent 2001 or 2002 (`hookedSessions`: the game itself knows no method 2003). server.log:
    `Fight orens N: pushed to the hook`.
  - gps.js `onServerPush` takes this project's own pushes; the game never sees them.
  - hook.js "fight orens": `BaseWinWindow.BuildExpTable` (0x1AD86B4) writes the orens into the summary data's TimeExp (+0x2C,
    which the server never fills), so the game shows its fight-duration row (`_encounterTime` +0x108). `XPRewardText.UpdateText`
    (0x17CE5F8) then reads `N <sprite name="tmp_coin">` (`InlineIconTags.COIN_ICON_TAG`) instead of `N XP`, and `OnXpRowShow`
    (0x1AD91F8) is offset so the experience total leaves the orens out. The row's label is `UI/PANELS/COMBAT_END/FIGHT_DURATION`,
    "Gold coins" in the server's texts (nine languages) while fights pay orens.
  - **Unverified on a device:** that the label is that term (the prefab's Localize component), the icon, and the row order
    (after the oil row).
- **Smooth walk, hook performance:**
  - Moved to C: `gps.js`'s per-frame `LocationModule.Tick` listener (it moves the player, and waited for the script lock while
    the location poll's Java calls held it, twice a second; now the C hook calls JS only when the 250 ms timer flags work); and
    hook.js's per-frame quest checks: quest sky (shared `sky` int), collecting finds (`ShouldBeInstantiated`) and the Intruder's
    `FactRequirement` (JS only for fact 33 = 0).
  - The effects panel's listener detaches once it has the presets.
  - game.log's minute line: `gps counts … frames=N over50ms=K longest=Lms poll=Pms`.
- **Fixed (0.4.0 only, never released):** the asset-key C hook declared `extern void * string_class`, so it compared each key's
  class with the String class's first field (a CModule symbol is an address) and the reward window fix never applied in C. It
  is `extern char string_class[]` now.
- **Crash on the Xiaomi (2026-10-26 00:26, report `witcher-revival-report-20261026-002957`): stuck at 33%.**
  - **Cause:** UnityMain died with SIGSEGV 6 s after start, at the same address in both runs, inside an anonymous code page.
    The location-tick CModule wrote its own `static long last`, and a CModule's static variables are read-only; the PC gets an
    access violation too.
  - **Fixed:**
    - The state lives in JS memory as externs: `last` (gint64), and reachability's `said`, which would have crashed offline.
    - The tick module's clock uses `gint64`.
    - gps.js's `keep` is now the module-level `kept`: nothing rooted it once the tick left JS, so the GC could have freed the
      HandleReceived replacement, the tick NativeCallback and the CModule.
  - **Checked:** `tools/client116/test_hook_sources.py` refuses `static` in the C modules. Tick, reachability, quest sky and
    collecting finds ran against stand-ins on the PC. (Several Interceptor.attach on NativeCallback stand-ins in one script
    interfere: test one module per script.)
  - Rebuilt and installed 2026-10-26; the hook changed, so "Update the game" again.
- **Checked:** all seven C modules compile with Frida 17.15.3 (built in a throwaway process with stand-in symbols); the hook
  bundles; the map tests (41) and `tools/client116` tests pass.
- **Hosted files (answer to the maintainer):** the Internet Archive item holds everything a phone needs (base + 22 splits +
  26 packs, byte-identical to the PC's clean inputs); the default setup downloads them directly.
- **Device checks:**
  - The walk on the map (game.log `frames`, `over50ms`, `poll`) and the reward window.
  - A reset from a fully learned skill: the log line and the points.
  - A potion and oil, then a second fight: the effects panel's names and icons right after the first fight (and 5 minutes
    after a preparation left without fighting), Swift's vitality, an oil's damage.
  - A won fight: the summary's Gold coins row and the purse (server.log `orens=` and `Fight orens`, game.log
    `fight orens: the summary shows N`); the experience total without the orens.
  - A quest place after a new quest starts (server.log walking line).

## 0.4.0, fourth batch (2026-10-31): field round on the 02:02 build
Evidence: report `witcher-revival-report-20261026-021110`, plus the maintainer's notes. Still unreleased 0.4.0.
- **Effect names read `**ITEMS/NAMES/OILS/…**`:** the effects panel shows a `**term**` reference as it is. `/revival/texts`
  now has `alias` {term: the game's term}. `LastingEffects.Names()` fills it (`NOTIFICATIONS/EFFECT/LASTING_<SLUG>` →
  `ITEMS/NAMES/POTIONS|OILS/<SLUG>`). The hook's texts stage answers an alias with `GetTranslation(alias)`, so the name is
  the game's own, in the player's language.
- **Reset skills "did nothing":** the server did reset (`ResetSkills result=reset points=20`) and pushed 63. But
  `SkillTreePanel` redraws only in Show, OnSkillUnlocked and OnAcquireSkill, never on `PlayerSkillsSynchronizedSignal`.
  - hook.js tracks the open tree (Show/Close) and details (LoadData/CleanUp). After the GetSkills that follows a reset,
    it calls `RefreshDisplayers`, `RefreshSkillSlots` and `SkillDetailsWindow.RefreshVisuals`
    (game.log `reset skills: the skill tree redrawn`).
  - One tap reached `Button.OnPointerClick` twice (confirm and send in one tap), so a second within 500 ms is ignored.
  - The words are now short (`Confirm?`, `Refunded`): the label shrank the long ones.
- **Swordmaster stuck at 8/10:** the task counts CombatDetails Parries (2). Once Hit Reflection is learnt, `GetEndPoints`
  takes the deflect before the parry, so parries stop counting, on the game's side (`CombatActionQuestProgress`
  .OnMapFightFinished) and the server's alike. With Tuning `xp.deflectsAsParries` (now in `GameSettings`), the hook adds
  a parry for each deflect (`SwordStatistics.IncreaseDeflectsCounter` 0x193C37C: +0x14 `_performedParries`). Both sides
  then count it. **Unconfirmed** that the maintainer had Hit Reflection: the logs do not list skills.
- **The blacksmith's buff did nothing:** the story modifiers 1–8 had `player_modifiers` rows but no
  `player_modifier_to_effect` rows. `s01_blacksmith` (1, "Increased damage", added for 3600 s by the sharpening dialogue)
  now carries ImproveAttackPower (41), with Tuning `combat.blacksmithDamage` (10 %; the original amount is unknown).
- **Level-up windows still missing:** no level-up in the reports since the push-id fix. 31 is push-only, and
  `LevelUpEventsManager.OnLevelUp` → `ShowWindowsEvent` (Decide: tracked level < pushed). `LevelUpData` is not showable
  during a fight and not discard-proof, but `WindowsManager.OnEnviroUnloaded` shows the queued windows after the fight.
  game.log now has `level up: the game got level N`; the next report after a level-up says which side loses it.
- **Blacksmith not back after the werewolf fight, no new smith: FIXED in the fifth batch (see there); the findings:**
  - `StoryEngine.Active` serves a node only while its quest is started and not finished. The farewell (464:
    `blacksmith`, `blacksmith_map`) and the new smith (381: `new_blacksmith`) are endpoints, so after them nothing of
    s01hq03 is served.
  - The game's after-quest scenes are not in the story at all: `s01hq03_blacksmith_after` (383, the sharpening dialogue
    with the buff; queued by the main graph when f190 = 8), `_active` (497, which queues 464/467/469/471) and `_alarmed`
    (471), and `s01hq03_new_smith_after` (no node id).
  - The new smith not arriving at all (381 shows on f141 = 2 & f64 < 1) needs the profile's facts (141, 119, 64, 116,
    154, 190) to explain.
  - Atlas: `local/cache/atlas/s01hq03.md` (generated without the localisation by a scratchpad wrapper of `quest_atlas.py`).

## 0.4.0, fifth batch (2026-10-31, afternoon): the maintainer's field notes on the 15:07 build
- **Reset skills gone again:** the maintainer had granted every skill from the debug tools, so every skill was maxed.
  `SkillLearnPanel.Refresh` ends with `gameObject.SetActive(!isHighest)`, which hides the whole Learn Panel and the copy
  inside it. For a maxed skill the hook now shows the panel again with only the copy: the other children it hides are
  remembered by name and shown again in the next Refresh's onEnter, before the game toggles its own.
  `GameObject.get_activeSelf` 0x23FDDD0.
- **Monsters and herbs on quest markers:** quest places come from the epoch-0 layout, and monsters and herbs from the
  day's places, which are only 50 m apart within a cell. `BuildGetLocationsByCellResponse` now leaves out monsters and
  herbs within `QuestClearanceMetres` (30) of a shown quest marker: the givers, plus the saved places of
  `StoryEngine.Active` map nodes (`QuestSpots`, which never chooses a place). They stay in `worldSpawns`/`worldHerbs`, so
  fights and gathering are unchanged. server.log: `cleared for quests=N`. Test: `test_season1`
  `test_monsters_and_herbs_keep_clear_of_quest_markers`, which fails at 0 m.
- **Spawn mix (the maintainer's choices):**
  - Default lottery 90/9/2 (about one rare in ten; 88/18/3 before). The record's defaults changed, so the default
    world reshuffles once. Saved schedules (`spawn-balance.json`, the World page) keep theirs, and rules of 88/18/3 keep
    their identity suffix. The spawn probe's default hash is re-pinned
    (34109e84…; 88/18/3 was dcf93acf…).
  - The level gate is Tuning: `spawns.oneSkullLevel` 5, `spawns.twoSkullsLevel` 10, `spawns.threeSkullsLevel` 15 (3/6/10
    before; the maintainer chose 5 and 10, and 15 for three skulls is my default). `test_world_policy` pins 3/6/10
    through Tuning for its mechanism test.
  - Density: `WorldSpawns.DefaultMonsterSlotsPerCell` 24 (18 before), and `places.perCell` 32 (24 before; C# setting
    and `playable_locations.MAX_PER_CELL`). With 4 herbs and a nemeton, 24 places left only about 19 monsters. A saved
    `world.json` keeps its own monsters per cell.
- **Quen absorbed nothing:** `Player.ShieldModifier` (+0xD0) is created at 0. The Quen end point (`GetEndPoints` b__2
  0x18BB814) lets `1 − ShieldModifier` of a blow through, and only `ImproveQuenAbsorb` (effect 69, Multiplier 2: power /
  100) raises it. No row gave 69, so every Quen hit passed in full. The `quen_sign` skill now carries 69 with Tuning
  `skills.quenAbsorb`: Revival 100 (blocks the blow), Vanilla 70 (the community's remembered value), capped at 100 so a
  blow never heals. Effect row `lab_improve_quen_absorb` added (the client needs every used effect id in `effects`).
  `ImproveQuen` (12) is the discharge damage, `SignsModifiers.QuenDamageModifier`.
- **The blacksmith's forge after his quest:** both after-quest graphs are the sharpening services:
  - `s01hq03_blacksmith_after` (node 383, the game's own id and instance): Lothar spared, dialog `s01hq03_01`
    ("Will you sharpen my sword?", effect 1 for an hour).
  - `s01hq03_new_smith_after` (no node id: authored 17882, instance 5124760000000017882): the new smith, dialog
    `s01hq03_04` ("Blade lost her edge, did she?").
  - The overlay (`season1_quests.py`) has them as `after` nodes at Lothar's place: shown on f141 = 4 & f64 < 1, and on
    f64 >= 1. `StoryEngine.Node.After` makes `Active` serve them only once the quest has finished (all other nodes go with
    their quest).
  - `season1-story.json` was regenerated: the diff is only the two nodes, with no id or output moved. `story_audit`: 0
    errors; 467/469/471 (the alarmed scenes) are still left out.
  - Regenerate with `season1_story.py --graphs local/cache/story/season1-graphs.json --catalog
    local/cache/apkdata/catalog.json` (base.apk `assets/aa/catalog.json`).
  - Test: `test_season1` `test_the_blacksmith_keeps_his_forge_after_his_quest` (both endings, at Lothar's place, none
    while the quest runs).
  - The maintainer's save is at A Joint Venture, so the cause of "no new smith" (381 should show on f141 = 2 & f64 < 1)
    could not be checked against real facts. Most likely he came, his scene ended the quest, and he vanished; now his
    forge stays.
- **Level-ups for higher levels (other players' reports):** level 5 showed for the maintainer. The level reward tables
  are sound (every level has known items). The reports most likely come from builds before the push-id fix, where
  later pushes in a session were dropped.
- **Device checks:**
  - The reset button on a maxed skill.
  - No monster or herb on a quest marker.
  - The new mix at levels 4/5 (no one-skull before 5).
  - Monsters per cell (World page: a saved 18 stays).
  - Quen blocking a blow.

## 0.4.0, sixth batch (2026-10-31, evening): report `witcher-revival-report-20261031-233401`
- **Refund still not shown:** the server refunded and pushed GetSkills (63), but both `PlayerSkills` and `PlayerData`
  register 63 only through `ISynchronizer.Synchronize` (`SynchronizationModule.Synchronize<T>` 0x1879A20: replays the
  boot batch's answer once, no subscription), and nothing listens for a live 63. A first try (forwarding from
  `PlayerData.OnGetSkillsResponse`) never ran: report `20261031-235700` has the refund (18 points) and no hook line.
  Now hook.js keeps the start-up `MethodMessage` and the PlayerSkills module (first `OnGetSkillsResponse` 0x1A14210);
  when `ResponsePropagator.SendResponse<object>` 0x187BF5C carries data of the GetSkillsResponse class, it writes it
  into the message's `Data` (+0x20) and calls `OnGetSkillsResponse` (clear, add each, points from Data +0x10, the synced
  signal). game.log: `reset skills: pushed skills applied, points N tree T details D`. The debug tools' skill grants
  show at once too. Report `20261101-002138`: applied (708 points) but no redraw, because Frida fires no hook for a call
  made from a callback, so the redraw (once on the handler's onLeave) now runs right after the apply.
- **Slot levels after a reset:** report `20261101-150213`: the skills were applied and the tree "redrawn", yet it kept the
  old levels and the game would not learn those skills again (no AcquireSkill sent). `SkillSlot.CheckCurrentLevel`
  0x19EDFD4 only raises `CurrentLevel` (+0x100) to the chain's highest owned skill and never lowers it. hook.js sets it to
  -1 on each call and keeps the slots checked since the tree opened, which the reset's redraw sets to -1 before
  `RefreshSkillSlots`.
- **No reset on starting skills:** a starting skill's first rank is never refunded, so `SkillLearnPanel.Refresh` treats
  `SkillSlot.BaseSkill` (+0x108) with `IsStartingSkill` (+0x80) at level 0 as not learned (no button). Upgrades bought on
  it still offer the reset.
- **Quest places no longer move:** `PlayerService.TooFar` (re-choose a started quest's place beyond 2 km, which a
  server restart with the player elsewhere also triggered) is deleted; `ChooseStoryPlace` lost `fresh`. Givers of
  unstarted quests still follow the player when out of sight (350 m).
- **Places off paths:** Tuning `places.offPath` 12 m (0 = on the path). Path points move off/off×1.5 to the side, open
  ground first, then any safe ground; street-side points at `STREET_SIDE_M + offPath/3`. `PLACEMENT_VERSION` 6.
  Scheduled policies keep the old 6/9 m parks-only rule. Test `test_places_stand_off_the_path`.
- **Reach:** Tuning `map.interactionRange` (Revival 100, Vanilla 67.5, the game's own `GameConfigData` default), sent as
  the `basicInteractionRange` row of `game_configuration`; it applies at the next game start.
- **Quen + perfect parry:** Tuning `combat.quenPerfectParry` (Revival 1, Vanilla 0, in the hook settings). In the perfect
  parry window (`GetEndPoints` b__12 0x18BBE20) hook.js makes the Quen condition (b__0 0x18BB734, `Player` +0xE8) return
  false, so the blow goes to deflect/parry/perfect parry and b__1 (which clears +0xE8) never runs. game.log:
  `quen perfect parry: a perfect parry kept the shield` (once).
- **Device checks:**
  - Reset: the points and the tree change at once.
  - A started quest's place after a server restart.
  - Places beside paths.
  - Tapping from about 100 m.
  - A perfect parry under Quen keeps the shield.

## 0.4.0, seventh batch (2026-11-01): the Discord sweep
`local/discord/read_server.py` (GET only) saved the whole server to `local/discord/scrape/` (`all.txt`, per-channel JSON;
report zips and screenshots under `reports/` and `img/`). Issues found and what was done:
- **Nemeta on quest markers** (xhale 2026-10-31 screenshot, thestanleycast 2026-10-30): `PlayerService.MapClearance`
  leaves a nemeton within 30 m of a shown quest marker off the map; GetMonsterInstances (87) now keeps the same clearance
  (it refreshed monsters onto markers). A 25 m monster-to-nemeton rule was tried and dropped: places are
  `MIN_SPACING_M` = 50 m apart, it only cut monsters in the tests' dense fixtures. Test: `test_season1` clearance test
  covers nests.
- **Cursebreaker missing** (skjoldsvartsso 2026-10-28): trinket 20018 needs two of 1043/1038/1039, and `amulet_fail`
  (1044) also ends the quest. Rows are immutable (`TaskCatalog` refuses redefinitions), so `TaskEngine.SameStep`
  counts 1044 as 1043 (catch-up from saved outputs). Test: `test_tasks` trinket test uses 1044.
- **What Lurks before level 10** (same report): its giver is a nemeton; `StoryGivers` holds quest 159 back below
  `WorldNests.PlayerMinimalLevel`. Test: `test_season1` prerequisites test (level 10 via `season(level10=True)`, and
  not offered below).
- **Swordmaster stuck at 8/10** (hjalmareq, ghostofmogus 2026-10-31): the perfect parry action (b__13 0x18BBEA0)
  bumps only `_performedPerfectParries`; the task counts detail 2 (parries). New Tuning `tasks.perfectParriesAsParries`
  (Revival 1, Vanilla 0): hook.js stage "perfect parries as parries" adds each to +0x14. Parries pay no experience.
- **Doogee V30T install** (jawa115, report 2026-10-14, app 0.2.1, Android 12, background running off): every try ends
  `INSTALL_FAILED_INTERNAL_ERROR: Session relinquished`, then `Session destroyed`, 3-15 s after the confirm. The same
  1.97 GiB client installs on Android 13 and 16 phones. Not reproducible here and Android hides the installer's log;
  the failure text now advises background running Unrestricted, a restart, keeping the app open, or adb.
- **Not fixed, need data:**
  - "Fewer monsters while the game runs, more after a restart" (jacciesz 2026-10-18/19, lord_axel 2026-10-23).
    GetMonsterInstances answers every live monster of the cells, so the server side looks right; needs a long
    session's report noting when the map emptied.
  - Adding a big region (Poland) "loading" for 3 h, the app still listing one region (jacciesz 2026-10-26/28): no report.
  - Stutter in fights (jacciesz, Motorola Edge 50 Neo, 2026-10-23/24): 0.4.0's performance work may cover it.
  - "Add station" popup empty (m4sterpi3ce 2026-10-08, 0.1.0): it lists brewers 2 and 3 (`AlchemyBrewingPanel`
    OnInitialize), which `Economy.Brewers` now has; likely fixed, to check in the game.
  - Weather not matching the real weather (jacciesz 2026-10-26): Open-Meteo's data.

## 0.5.0, first batch (2026-11-04): bug fixes from the 0.4.0 feedback
Full report, bug numbers and the 0.5.0 proposal: `local/release/notes-0.4.0/feedback-and-bugs.md` (git-ignored). Report zips and
screenshots are in `reports/`. The hook changed, so this release needs "Update the game" (0.5.0).
- **B1, monsters stop respawning until a restart:** GetMonsterInstances (87) refused more than 256 places. A refused request gets no
  answer and the game resends it for ever (71 times in one log). Real requests are 290-365 places since `places.perCell` went to 32. The
  cap is now 8192. Test: `test_a_long_session_is_answered_for_more_places_than_a_map_load_holds` (times out on the old cap).
- **B2, a lasting potion or oil taken again counted twice:** `CombatPreparationNode.HandleCombatPreparationCompleted` (0x17E9DFC) reads
  `GetActiveEffects` before the server hears of the preparation, so the server's push came too late. `hook.js` stage "lasting effects"
  removes what is being taken from `PlayerModifiersModule.Modifiers` first (any lasting oil if an oil is taken). **Not run on a device.**
  The modifier list itself cannot stack (`AddNewModifier` removes the same id, method 91 replaces the list), so this explains double, and
  not the "more every time" that was reported: check with batkus. Not covered: a third potion replacing one at capacity (one fight only),
  and a refused preparation leaves the list short until the next method 91.
- **B3, Manticore did nothing for lasting potions:** `Player.PrepareEffects` (0x18B77C8) sets the factor `PotionEffectModifier + 1` on
  `FightEquipment.Potions` only. `LastingEffects` now has improved rows (20000 + the potion's id, doubled power), sent while such armor is
  worn; saved progress keeps the 10000 id. Equipping armor pushes method 91. Swapping armor in the same preparation is one fight late.
  Test: `test_lasting_potions_are_improved_while_manticore_armor_is_worn`. A first drink gets the game's own factor, so it was never broken.
- **B11, dashboard events never reached phones:** the dashboard only staged them, and `apply_staged_tasks.py` is Unix-only and called by
  nothing. `AdminServer.ApplyStagedCatalogue` runs at the server's start, before `TaskCatalog`: the newest staged catalogue is applied, older
  ones are refused (their base files changed), `trinkets.json` stays, and a backup and receipt are written. Test:
  `test_a_staged_catalogue_is_applied_at_the_next_server_start`. The dashboard's help text is changed in all languages.
- **Reports:** login now logs `Story state: facts ... outputs ...`, since the zip has no saved profile. B6 (Lothar/Thorstein) needs it.
- **Looked at, no change:** B8 (orens only after a restart): the reports show method 3 pushed after every fight and `OnPlayerInfoResponse`
  calls `SetGold`, so it needs a re-test on the device. B10 (nemeton gone): `MapClearance` hides it near a quest marker on purpose, and the
  reporter's preferred location is the other candidate. B5 (quest nemeta at 50): stays, explain it in the patch notes.
- **Still open:** B6, B7 and B9 need data from the players.
- **Tests on this PC:** 350 run; the 20 failures are the same as before this batch. Among them `test_reconstructed_world_monsters_spawn...`
  still expects 54 monsters from before 0.4.0's density (57 now), so that test no longer reaches its later checks. Not touched.

## 0.5.0, second batch (2026-11-05): the agreed balance and the nemeta rework
The numbers and why: `local/release/notes-0.4.0/feedback-and-bugs.md`. Everything is Revival's; Vanilla keeps the original.
- **Balance:** `rewards.packEveryWins` 7 and `PackDraws` 2; orens from monsters 1-3 / 5-10 / 15-20; shop shares (potions 0.75, bombs 0.6,
  oils, ingredients and stations 0.7, gear and bait 0.85; bags and scrolls as they were); `shop.dailyDiscount` 30; `map.interactionRange`
  80; `skills.quenAbsorb` 50; `combat.blacksmithDamage` 15. Chests 105 / 330 / 450 / 640: the plan's 100 / 315 / 450 / 625 came out too far
  below a quarter off at the new prices.
- **Late levels:** `Reconstruction.RevivalSteps`: unchanged to level 15, then a share more each level (level 20 at 222,100, level 30 at
  788,700, level 40 at 2,000,100, was 780,000; the maintainer asked for steeper than the plan's 1.2 M). `PlayerState.Curve` 3; a save with no
  curve is on the old table and moves at boot, keeping its level and the progress into it (`ConvertExp` takes table ids). Curve 2 is the 1.2 M
  table of the 21:31 test build, kept only so that save keeps its level. New profiles start on the current table (`StartState`).
- **Family trinkets:** new Tuning `trinkets.familyExp` 15; their attack stays at 20 (`TrinketBuffs.ExpOr`, `GameTexts.FamilyExp` has {2}).
- **Skill reset:** new Tuning `skills.resetCost` 250 (Vanilla has no reset). The button reads "250 orens?", and "Too few orens" when refused
  (`hook.js`, `REVIVAL/RESET_SKILLS_POOR`). Nothing is charged when no skill is learned.
- **Nemeta rework** (Tuning `nests.varied`, Vanilla 0: the four classes as before):
  - `WorldNests.Templates`: pack, hunter, rivals, twin, den. `Lineup` draws from all 139 bestiary species, three monsters, boss last (the
    graph has three fights). The level gate applies; no den before legendaries suit the level. Lines up per cell and epoch as before.
  - **Rewards page, "Nemeton line-ups"** (`RewardTables.Nests`): weight, % of `nests.gold`, % of the clearing experience, remains of the
    boss's family, items. A preset saved before 0.5.0 gets Revival's (`Complete`).
  - **Baits:** the shop sells all ten family baits with `nests.varied` on (`Economy.Offered`; the Set of bait chest keeps its five). Family
    baits draw pack, hunter or twin of their family; the basic bait anything but the den, of another family.
  - **New baits** 512 `lure_rare` (500, twin) and 513 `lure_legendary` (1500, den), once a week each, no level gate. `Bundle.Weekly`:
    to the game one-time rows, listed as bought for the rest of the week (`PlayerState.WeeklyBundles`, `Economy.WeekOf`, Monday UTC). They
    return at the first game start of the next week. Names are the server's texts in nine languages. Icons are borrowed in `hook.js`
    stage "bait icons" (`lure_basic`, `lure_cursed`): the game's address is `"icon_" + item+0x48`, set after `Lure.Init`.
  - `boostedExp` now goes by the monsters fought, not the nest's own boss. `DifficultyOf` falls back to the bestiary.
- **Reports:** `GetLocationsByCell` logs common/rare/legendary counts and the line-ups; `EncounterNest` logs the line-up and monsters.
- **Known, for the maintainer:** average clearing pay rises with the rework (about 1,350 to 1,450 XP a clear against 1,100, since rares and
  legendaries pay more than the old all-common classes), partly against the "levelling too fast" feedback. Lower the % rows if it shows.
- **Patch notes must say:** the quest nemeta (Will O' The Wisp, the mushroom hunt) stay at the original quests' 50 orens and 250 XP, so the
  Tuning page does not apply to them. And that the two weekly baits need a device check: shop row gone after buying, back next week, icons.
- **Tests:** `test_rebalance`: `test_any_monster_can_stand_in_a_nemeton_by_line_up`, `test_baits_bring_line_ups_...`,
  `test_the_vanilla_shop_keeps_its_five_baits`, `test_a_skill_reset_costs_orens`, `test_the_late_levels_cost_more_...`.
  `test_nemeta_fights_bonus_limit_and_baits` runs with `nests.varied` 0, so it still covers the classes.

## 0.5.0: PR #4 (MasterpiecePL), nemeta keep their spots, and the dashboard can place them
`nest-v3` draws a spot from the cell's candidates, so the same map, settings and code give the same spot, but "Distance beside
paths", "Distance from streets", a scheduled placement policy, a map rebuild or new placement rules moved them (0.3.0 to 0.4.0
moved about four in five on a synthetic town). Now:
- **Saved:** `PlayableLocations.nest_place` keeps each cell's first answer in `world/nemeton-spots.json` (`--nemeton-spots`, written
  only by the placement service, atomically), "no nemeton" too. A cell with no map or no candidates stays undecided. The first run
  after an update saves the spots that code draws, so nothing moves on the way in. Only an exclusion area of the active placement
  policy moves a saved spot. Deleting the file draws them all again.
- **Placed by hand:** `world/nemeton-pins.json` (`--nemeton-pins`; `GET`/`PUT /api/nemeton-pins`, checked by the service's
  `/admin/nemeton-pins/validate`, with receipt and backup; dashboard: Map and spawns, "Nemetons on the map"). A pin stands at its
  exact coordinates, also on ground a place could not use and outside the map areas; one pin per cell; it beats the cell's saved
  spot, which comes back when unpinned; a removed cell has none. It applies at once (the game server shares a cell's answer for
  10 s), keeps the day's instance id, so a clear made today still counts. An undecided neighbour within `NEST_SPACING_M` gives way
  while the pin stands; decided ones stay.
- **The blacksmith, and only him:** `PlayerService.BlacksmithDiscovered` marks him (`StoryPlaces["discovered-s01hq03_lothar"]`) when the
  player's known position comes within `GiverHideDistance` (350 m) of his place, and he stays from then on; before that he follows
  the player as any giver does, or he could not be found. His forge, farewell and the new smith stand on his place (`PlaceOf`).
  The same panel moves him (`POST /api/profiles/{id}/blacksmith`, per profile, receipt and restorable backup, a new place id;
  the service's `/admin/point` gives the cell and biomes). The game's own Relocate still works once his quest has started.
- **Not changed:** all other quest places and givers; givers that look like nests (`s01hq02_nemeton`, `s01hq04_nemeton`) still follow the
  player until started; `MapClearance` still hides a nemeton within 30 m of a quest marker, a pinned one too.
- **Device check:** a pin shows in the game, and how soon: `PoiModule.LoadCells` asks only for cache misses, so a running game may
  keep a loaded cell until it restarts.
- `test_placement_policy`'s golden hash has failed since 0.4.0 (the off-path draw changed it, the hash was not updated); this work
  leaves the draw byte-identical (same failing hash `80d97030`).

## 0.5.0, third batch (2026-12-07): the pull requests, and the Discord and form reports
The maintainer was away 11-05 to 12-07. Triage of every report: `local/release/notes-0.5.0/triage.md` (causes, status, the form's
5 new answers, drafted GitHub and Discord replies). Device checklist: `test-checklist.md` beside it.
- **Merged locally** (`--no-ff`, the contributors' commits kept; **not pushed**: pushing `main` marks them merged and closes #5/#6/#9):
  - **#7** (ilkecan): Gadget 17.27.0 (`tools/patch/patch_apk.py`, `tools/requirements.txt`); `frida-java-bridge` pinned to `5c578e7`
    in `tools/client116/package.json` (Android 17 fix, before 7.1.0's object-array crash). After a pull, reinstall
    `tools/client116/node_modules`. The local pip `frida` stays 17.15.3 (C: is full); bundling works with it.
  - **#8** (ilkecan): `NATIVE_FIXES` "fake store" (0x18A5ABC): `TransactionModuleInstaller.BindStore` always binds the game's fake
    store, so no Google account no longer hangs at 79 %. Oren packs are paid only under `shop.orenPacks`.
  - **#10** (ilkecan): stage "frame rate" (`RVA.current_resolution` 0x26d0dd0): the game reads the display's highest refresh rate.
  - **#4** (MasterpiecePL): the section above. Plus one line in `build.gradle.kts`: a release build without
    `local/keys/companion.properties` warns that it is signed with the debug key.
- **D1, level-up shown but not kept** (Discord, 0.4.0): no cause found (not the tables, not stale static data, not a lost sync:
  `PlayerData.OnLevelUp` 0x1A09568 always re-asks GetPlayerInfo). server.log now writes `Api push LevelUp level=… exp=… expLevel=…`
  and `PlayerInfo exp=… level=…` (with the boot cap). A guard capping pushed levels at `LevelForExp(Exp)` was considered and not
  added until a report shows the mismatch.
- **D5, a second, empty Stone Golem in the bestiary's Common tab:** the bestiary lists every monsters row by rarity, including the
  three story-only rows (17 actor, 28 quest golem, 29 hermit: Common shows 67, not 64). `Reconstruction.AllKills` counts row 28's
  kills as row 27's (the world Stone Golem), so the card goes back to Unknown after a game restart.
  `test_quest_golem_kills_count_as_the_stone_golem`.
- **Investigated, no code change** (triage.md has each): inventory waiting (the server answered everything in the zip), Lothar
  gone after sparing (the data serves him; needs a 0.5.0 report), the Pride journal badge (the game's own unread marker, on the
  phone), the mushrooms (that player had the 256-place bug), Cursebreaker (fixed in 0.4.0), legendaries and werewolves (the
  habitat rules as written: options for the maintainer, including the dashboard's existing per-species weights).
- **Not in 0.5.0, though told on Discord:** a single health bar across a nemeton's three fights.
- **Tests (Windows):** full server suite 359: 20 fail, the known set (16 Windows-only errors: `fcntl`, `/proc/net/tcp`, the admin
  transport; file modes; the failed-save case; the two Final Exam tests). PR #4's `test_playable_locations` (32, `local/venv`)
  and `test_placement_admin` pass. `tools/client116`: `test_hook_sources test_patch_client test_assemble` pass; the hook bundles
  with the pinned bridge.
- **Build:** runtime rebuilt (Gadget 17.27.0, the hook with "fake store", "frame rate", "lasting effects" and "bait icons"),
  `local/release/witcher-monster-slayer-companion-app-0.5.0-arm64-v8a.apk` (12-07 17:47, release key, `apksigner verify` ok, the same
  certificate). The 11-05 build is kept as `…-0.5.0-first-arm64-v8a.apk`. **Installed on the Xiaomi 12-07 18:38** (`adb install -r`, data kept).

## 0.5.1 (2026-12-07, evening): the maintainer's 0.5.0 device test, and Geofabrik's http redirect
0.5.0 was committed and pushed (`45bc1a3`). The maintainer asked for **0.5.1** (`appVersion`) for the dashboard changes; see
memory "version numbering" for why a hook change sits in a z bump this once.
- **Map downloads broken for every version (urgent):** Geofabrik's `-latest.osm.pbf` links now answer 307 to an `http://` dated
  file, and Android refuses cleartext ("Cleartext HTTP traffic to download.geofabrik.de not permitted", shown as "Geofabrik did
  not give this region's size"). The same file serves over https with Range. `Geofabrik.kt` asks every address over https
  (`secure`). Built as `local/release/witcher-monster-slayer-companion-app-0.5.1-mapfix-arm64-v8a.apk` (0.5.0's runtime + this fix),
  **installed on the Xiaomi 12-07 22:17**. Players on 0.4.0 need an app update for maps.
- **Timed events:** the composer refused a new event ("overlaps an existing event", the B11 test's running one: the game shows one
  event at a time). The refusal now names the clashing event. `TaskCatalog.EventChange` replaces the "events never change" rule
  at staging, at the start-up apply (`ApplyStagedCatalogue`, which refuses rather than stop the server) and in `PreserveCatalogue`:
  an ended event stays as it was, a running one may only end sooner, one not started may change or go (the game learns of an
  event only while it runs). Dashboard: Edit / Remove (not started), End now (running), staged at once after a confirm.
  `test_an_event_changes_before_it_starts_and_ends_early_once_running`.
- **Skill refund per skill:** hook.js sends the shown skill (`SkillSlot.BaseSkill` +0x108, `Item.Id` +0x20) with ResetSkills
  2002; the server refunds that skill's learned ranks and every learned skill that needs one (rank chain, sign prerequisite), for
  one `skills.resetCost`. An older hook sends nothing: everything, as before. Button: "Refund skill" (9 languages). Test in
  `test_a_skill_reset_costs_orens`.
- **"Moving the nemeton doesn't work":** the map tap only filled coordinates in the editor far below the map, whose Place button
  was off-screen on a phone. Now a **Place on the map** bar above the map: what (nemeton with line-up and family, monster,
  herb, quest marker, blacksmith), tap, **Place here**; the outcome and errors show in the bar. The editor keeps the lists.
  - Nemeton line-ups: a pin may carry `template` and `family` (`placement_policy.nemeton_pins`); the service passes them as the
    cell's `nest_template`/`nest_family`, and `WorldNests.ForCell` uses them (Vanilla classes: the family's class).
  - Monsters and herbs (Admin:DebugTools, they pay like any other): `POST /api/profiles/{id}/place {kind, what, lat, lng}` saves a
    `PlacedThing` in the profile (`Placed`), served on a place of its own in the map reply and GetMonsterInstances, until
    beaten (KilledInstances), picked (GatherHerb removes it) or 30 days.
  - Quest markers: `GET /api/profiles/{id}/quest-places`, `POST …/quest-place {key, lat, lng}` (the questsHere keys; the
    blacksmith's move goes the same way).
  - `test_the_map_places_a_monster_a_herb_a_nemeton_line_up_and_a_quest_marker`; `test_pin_document_rules` covers the line-up.
- **Dashboard logging:** every non-GET dashboard request logs `Dashboard {Method} {Path} -> {Status}: {refusal}` (no bodies), so
  a report shows what the dashboard refused.
- **Tests (Windows):** full suite 361: 20 fail, the known set (16 Windows-only errors, file modes, the failed-save case, the two
  Final Exam tests; the world-spawn one stops at its monster count, 57 != 54, the same on `45bc1a3` in a worktree).
  `test_placement_admin` 7, `test_playable_locations` 32 and `tools/client116` 10 pass.
- **To do:** the rest of the 0.5.1 build (runtime with the new hook and server), the device test rows (checklist section H).

## 0.5.1, second batch (2026-12-07, night): the maintainer's decisions on the form, one health bar, the pre-release
The form review (13 answers) went to the maintainer, who decided: the skill refund stays 250 per skill (a late-game sink); Riposte
stays; and the changes below. Released as a GitHub **pre-release** with a "Please test" list (`local/release/notes-0.5.1/`).
- **Daily tasks** `tasks.goldPercent` Revival 200 → **150**. **Legendary Monster Slayer** (`TrinketBuffs` 20003) +100 → **+50 %**.
- **Werewolves:** new Tuning `spawns.werewolfBoost` (Revival 10, Vanilla 0): above 0 the werewolf (6), lycanthrope (167) and ulfhedinn
  (193) come only at the full moon and ×N then (`WorldSpawns.Werewolves`, `MoonOnly`, `BoostOf`; summoning scrolls use `MoonOnly`).
  The wiki gave 167/193 only a ×3 full-moon boost, so they came at any moon (the form's complaint). The full moon is now
  `spawns.fullMoonDaysBefore` 0.5 to `spawns.fullMoonDaysAfter` 2 days (Vanilla 1.5 / 1.5, the old window). Boost 10 makes about a
  quarter of night commons on natural ground werewolves, half the rares lycanthropes.
- **Legendaries:** `WorldBalance.Rules` default 90/9/2 → **900/90/5** (0.5 %, the probe measures 0.49 % on generated worlds). A schedule
  saved on the World page keeps its weights. `world_spawn_probe` now reads the default's weights and pins the new world hash `2322f900`.
- **One health bar for a nemeton:** Tuning `combat.nestSharedHealth` (Revival 1, Vanilla 0, a game setting), hook.js stage "nemeton
  health". `PrepareFightNode` has `PlayerStartHpInput` and `FightNode` `PlayerHpLeftOutput`, unwired in the nemeton graph. The hook
  keeps the share left at `FightNode.OnEnviroMechanicEnded` (0x17EEA38) of a nest fight (`+0x118` → `IsNestFight +0x79`, `+0x110`
  the player), writes it into the next nest fight's `StartHP` (+0x14) in `Player.PrepareHealth` (0x18B8A74), and again after
  `HealthModule.IncreaseHealth` (0x1B01A0C), which Swift's OnStart ImproveHealth uses as a full heal. A nemeton tap (0x18FA9E4) or a
  non-nest `PrepareFightNode.PrepareMechanic` (0x17F3EA0) resets it. **Built from the dump and disassembly, not run on a device.**
- **Built-in presets were frozen:** choosing Revival/Vanilla wrote that version's resolved values into `world/tuning.json`, and the
  file's values beat the preset's, so 0.5.0's new defaults (and this batch's) never reached such an install. `WorldTuning.Reload`:
  a built-in preset takes this version's values, logs `Tuning: the preset … takes this version's values: …` and rewrites the file
  (the placement service reads it). A file that changes a built-in preset on purpose says `"overrides": true` (the tests' `tuned()`).
  `test_a_built_in_preset_takes_this_versions_values`.
- **News:** `release*.json` (9 languages) now hold 0.5.1 (with 0.5.0's changes), replacing 0.4.0's.
- **Tests:** full server suite (362): only the known 20 (16 Windows-only errors, test_auth_identifiers, the distance failed-save test,
  the two Final Exam tests) after updating three old expectations (daily tasks ×1.5, distance wallet +75, world_policy 900/90/5).
  `world_spawn_probe` PASS (99 checks), hook tests 10 OK, the hook bundles.
- **Build:** runtime (hook with "nemeton health", news 0.5.1) and APK 0.5.1, release key
  (`local/release/witcher-monster-slayer-companion-app-0.5.1-arm64-v8a.apk`). Not installed on the Xiaomi yet. Device tests:
  `local/release/notes-0.5.0/test-checklist.md` H12-H16 and the release's "Please test" list.

## 0.5.2 (2026-12-09): the late game's first step (server and app only)
The maintainer asked for a progression analysis (`local/release/notes-0.6.0/progression-analysis.md`) and decided the late-game
roadmap (memory `twms-0.6.0-direction`; Patreon draft `local/patreon/devlog-0.6.0.md`). 0.5.2 is its server-only part, released
as a GitHub **pre-release** (`local/release/notes-0.5.2/`). No hook change.
- **Levels to 99:** Tuning `xp.maxLevel` (Revival 99, Vanilla 40, 40-99); the client's cap is the `level_ups` row count. Steps past
  40 grow 1 % a level from 157,100 (`Reconstruction.PastForty`): 41 at 2,158,800, 50 at 3,660,200, 99 at 14,673,700. Revival level
  rewards past 40: no orens, a Summoning Scroll every fifth level. `skills.pointsPast40` (Revival 1): points at 45, 50 … 95 only
  (`Reconstruction.SkillPointsAt`/`SkillPointsBetween`). `PlayerState.PointsLevel` = the level whose points were paid;
  `PlayerService.SettleSkillPoints` pays a save's experience earned past the old cap once at boot. Debug Set level, the daily pool's
  `min_level`, the Rewards page level checks and `TaskCatalog` take 1-99. `test_levels_go_to_99_and_experience_saved_past_40_counts_once`.
- **Shop:** `shop.boostScrolls` (Revival 1, Vanilla 0) sells the game's Experience Scroll (+100 % XP) and Ingredients Scroll (+50 %),
  30 min each, at 1,500 / 750 (Revival ×0.8: 1,200 / 600). `Economy.Offered` picks the weather switch or this one per consumable.
  `test_boost_scrolls_have_their_own_shop_switch`.
- **Fight log:** `PlayerService.LogFight` writes `Fight {label} monster= tier= hp= hit= won= duration= strong= fast= finishers=
  parries= perfectParries= deflects= aard= igni= quen= bombs= properOil= effects=[…]` per CombatEnd / CombatEndSummonedMonster and per
  nest fight reached (`Reconstruction.TierOf`, `SkullTier`; `DifficultyTier.Hp`/`Hit`). For 0.6.0's elite and threat tuning.
- **Weekly hunts:** 55 events in `tasks/timed.json` (IDs 270001-270055, tasks 271011-271553), Monday 00:00 to Sunday 23:59:59 UTC from
  2026-12-14 to 2028-01-02: a family hunt (15, 150 orens), a rotating second task (40 parries / 150 strong / 40 herbs / 5 potions /
  8 bombs, 100), 3 rare monsters (`not_that_easy`, 150), 250 orens + a Summoning Scroll (two in the 13 full-moon weeks, which hunt
  the cursed ones). The client's descriptions take the target as #0 (read from the APK's I2 table), so targets show. Generated by a
  one-off script (`WorldSpawns.Sky`'s moon epoch and period); next year's weeks are appended the same way. Event limit 64 → 512.
  The app copies `tasks/` only once, so `ServerService.addEvents` and `tools/restart.py add_events` add each update's events that
  have not ended, have new event and task IDs and a free week; the owner's events win, and it waits while a catalogue is staged.
  test_admin's copy keeps only the LAB event (the weeks would clash with events it composes "now").
  `test_the_supplied_weekly_hunts_run_back_to_back_through_2027`.
- **Herbalist's pack lost** when a nemeton or story kill crossed a multiple of 7: `PlayerState.PackKills` remembers the kills paid
  for (`SocialPolicy.AwardCombatPack`). `test_social_combat_pack_owed_from_a_nemeton_kill_comes_with_the_next_win`.
- **Texts:** the tier-bonus help (difficulty tier, not skulls), LastingEffects (30 min), WorldSpawns weights comment. The unused
  `WorldSpawns.CommonWeight=88…` constants (line 53) are still there.
- **News:** `release*.json` (9 languages): a "New in 0.5.2" section on top of 0.5.0/0.5.1's, `featured` 2026120900.
- **Tests:** full server suite (365): only the known 20 (16 Windows-only errors, test_auth_identifiers, the distance failed-save
  test, and the two tests that rely on the Final Exam paying experience: skill purchase, world monsters). `world_spawn_probe` PASS
  (99 checks, hash `2322f900` unchanged). `tools/restart.py add_events` checked in a scratch run (adds, skips the owner's week, once,
  waits for a staged catalogue).
- **Build:** runtime (56 events, news 0.5.2) and APK 0.5.2 (versionCode 502), release key
  (`local/release/witcher-monster-slayer-companion-app-0.5.2-arm64-v8a.apk`). Not installed on the Xiaomi. Device checks: the
  release's "Please test" list (levels past 40 on the HUD, the two scrolls, the first weekly hunt from 2026-12-14).

## Current State (2026-10-05)
**The client:**
- The phone runs our built client: `local/client/witcher116.apk`, made by `tools/client116/build_client.py` from the clean Play export (`~/witcher_1.1.116_300085`) and the extracted packs (`~/witcher_1.1.116_packs`).
- Gadget runs in script mode. The PC-built client loads `/sdcard/Android/data/com.spokko.witchermonsterslayer/files/hook.js`: `restart.py` pushes it, and pushing a new copy reloads it into the running game. The client the companion app builds carries its hook inside the APK (`libhook.js.so`) instead, so a push does nothing there.
- Hook output goes to logcat under the tag `Frida`, and is copied into `scratch/game.log`.

**On-phone client build (2026-10-06 — compiles, device test pending):**
- Guided-setup step 5 builds the client on the phone instead of on a PC. Flow in `ClientBuildService`:
  assemble the APK from the installed game and the downloaded packs (`phone_build.py`, reusing
  `build_client.assemble()` with `lief` on the phone, the hook inside) → sign with apksig (`ClientSigner`,
  AndroidKeyStore key) → delete the packs → the player confirms removing the Play copy
  (`PackageInstaller.uninstall`) → install via a `PackageInstaller` session, which the player confirms. No adb.
  The reversible work runs first; the removal and install are last. Resumes there if `files/client/signed.apk`
  exists. A copy of the game signed with any key but this app's goes first, whatever it is (the Play copy, or a
  client built elsewhere).
- The runtime ships `lief`, the four builder scripts, Frida Gadget and the compiled hook under
  `runtime.zip` → `client/` (see `build_runtime.py`). Game-derived transforms (manifest, `libmain.so`) are
  computed on the phone from the user's own copy — never shipped — so no game files are distributed.
- **Device test watch-items** (can't be verified off-device):
  - Gadget finding `libhook.js.so` by its relative path (it should, per `gadget.vala`), then the hook running: look for
    the `Frida` lines in logcat.
  - MIUI's own uninstall and install screens; a notification offers each confirmation if Android won't open it.
  - Needs ~6–7 GB free transiently (packs + unsigned APK + signed APK; the packs go once the client is signed).
  - `phone_build` expects exactly the Aurora 300085 split set; a device with extra config splits trips the
    count check (`ponytail:` note in `build_client.assemble`).

**The server:**
- `server/` is the 1.1.116 reconstruction, vendored in from the privately shared repo. That copy stays untouched and git-ignored; never commit or publish it.
- `tools/restart.py` builds `server/WitcherRevival.Server` into `local/build/server116` and keeps data in `local/server116/` (profiles, news, tasks, world, admin key). It starts the map services against `local/maps/israel-features.sqlite`.

**Working on device:**
- boot and login;
- static data;
- the tutorial with combat;
- the map with OSM tiles;
- level-up rewards;
- contracts (after the coin-preview native fix);
- the operator panel at http://127.0.0.1:18090/.

**Known gaps:**
- **News is empty.** The game fetches it over System.Net HTTPS, and the hook refuses port 443. Porting the sharer's async-news fix (`client/news_async/` in the shared repo) would fix it.
- **The sharer's other client fixes are not ported yet:** the request watchdog and network-loss auto-recovery.
- **GPS collector (ported 2026-10-05, device check pending):** `tools/client116/gps.js` sends location fixes as RPC 2001.
  - Android 11 delivers them through Unity's `ReflectionHelper` proxy; Android 12+ uses the fused callback.
  - `restart.py` bundles it with `frida-java-bridge` into `local/client/hook.bundle.js`.
  - The server keeps the newest position for 120 s. Story goals and relocation are placed around it; without a position they fall back to the area estimate.
  - Distance policy stays observation (`shadow`) unless changed in the panel.
  - Look for `gps …` lines in `scratch/game.log` (`capture-ready`, `native-ready`, `shadow-ready`, `counts …`).
- **With `restart.py`, the phone must stay plugged in.** All traffic goes through `adb reverse`, and the server binds only to loopback. The companion app runs everything on the phone instead.

## Device and Tooling Notes
- **Xiaomi phone (2201116SG, Android 11):** `adb install` shows an on-screen "Install via USB" prompt. If nobody taps it within about a minute, the install fails with `INSTALL_FAILED_USER_RESTRICTED`.
- **Git Bash:** prefix `adb push` with `MSYS_NO_PATHCONV=1`. Otherwise `/sdcard/...` is rewritten to a Windows path. Python and PowerShell are not affected.
- **No `adb shell input tap` on this phone.** Taps and runtime-permission grants (for example camera for AR) must be done by hand. Observe the screen with `adb exec-out screencap -p`.
- **Before a live session, check the server is running:** `Get-NetTCPConnection -LocalPort 4253` should show it listening.
- **Reverse engineering 1.1.116:**
  - Il2CppDumper v6.7.46 is in `local/tools/Il2CppDumper/`. A 1.1.116 dump is in `local/il2cpp116/out/` (`dump.cs`, `script.json`; inputs in `local/il2cpp116/in/`: `libil2cpp.so` from the config split and `assets/bin/Data/Managed/Metadata/global-metadata.dat` from `base.apk`; the dumper's final "press any key" throws when stdin is redirected, the output is complete by then). `capstone` (pip) disassembles arm64 on Windows: file offset = RVA for the code, `script.json` `ScriptMethod` names the targets.
  - The `tools/dump/` and Ghidra helpers still describe 1.0.43.
- **Addresses:** IL2CPP export offsets for this library (`libil2cpp.so`, sha256 `c8a5556b…`) are in `hook.js` (`RVA`). Native fixes go in `NATIVE_FIXES` and are applied only over their exact original bytes.
