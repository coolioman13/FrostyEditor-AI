# Example Mod: PlayableAI (`v1.0.6`)

**PlayableAI** is a full, programmatic **Plants vs. Zombies: Garden Warfare 2 (GW2)** mod built entirely with `FrostyAiCore` and `FrostySdk`'s lossless offline EBX v2 engine — no TypeSDK memory dump, no GUI clicking, and **100% reused vanilla GW2 textures, UI assets, VFX, SFX, and animations**.

It started as a single playable Gargantuar prototype (`PlayableGargantuar v1.0.0–v1.0.8`) and grew into a 32-character expansion designed for **solo play, Backyard Battleground, and private dedicated servers (such as Cypress 2.0.0)**.

> [!IMPORTANT]
> **Copyright, License & Safety**
> - This directory contains **only** the C# generator, verifier, and documentation (licensed under **GPL-3.0**, no code copied from `CadeEvs/FrostyToolsuite`). **No** copyrighted EA/PopCap `.fbmod`, `.ebx`, `.ebx.json`, `.res`, or `.chunk` files are included here.
> - Base GW2 archives are opened **read-only**. This example never modifies the install folder and never touches `EAAntiCheat` (EA Javelin) or any running game process.
> - Apply the **exact same** `.v5.fbmod` build to **both** the Cypress server and client. Do not use gameplay mods in official multiplayer lobbies.

---

## Contents

| Path | Purpose |
| --- | --- |
| [BuildPlayableAi/Program.cs](BuildPlayableAi/Program.cs) | Deterministic generator that reads a local baseline project + read-only GW2 archives and emits the complete `PlayableAI v1.0.6` git-friendly mod project (`project.json`, `.ebx.json`, cross-bundled `RES`, bundled CSB `Chunks`, and `localization/us_loc` overrides). |
| [BuildPlayableAi/BuildPlayableAi.csproj](BuildPlayableAi/BuildPlayableAi.csproj) | .NET 8 console project referencing `FrostyAiCore`, `FrostyModSupport`, and `FrostySdk`. |
| [VerifyPlayableAi/Program.cs](VerifyPlayableAi/Program.cs) | Automated offline verifier + `.fbmod` exporter (`v5`, `v6`, or `both`) + `mod_inspect` CAS/SHA-1 checker + optional temporary `ModData` apply check. |
| [VerifyPlayableAi/VerifyPlayableAi.csproj](VerifyPlayableAi/VerifyPlayableAi.csproj) | .NET 8 console project for the verifier. |
| [README.md](README.md) | This guide, architecture overview, and the full chronological debugging post-mortem. |

---

## What the Mod Adds

- **32 playable non-turret AI, bosses, Gnomes, and special characters** (all vanilla 16 playable classes remain intact at slots `[0..7]`; Renegade Imp and Renegade Mech are omitted because their base game assets are incomplete/broken):
  - **Plants & Gnomes (15 added -> 23 selectable / 27 total):** Imitater, Hypno-Shroom, Weed, Dandelion, Marigold, Big Squash, Sunflower Queen, Super Bean, Giga-Torchwood, Junkasaurus, Pizza Chomper, Green Laser Goat, Gnome, Giga Gnome, Gnome King.
  - **Zombies (17 added -> 25 selectable / 28 total):** Gargantuar (expanded from baseline), Browncoat, Exploding Imp, Future Imp, Berserker, Robo-Zombie, Disco Zombie, Baron von Bats, Yeti, Spooky Sasquatch, Mini Sasquatch, Zen Sensei, Mech Gargantuar, Goat, Gargoatuar, Zomboss Cat-Mech, Purple Laser Goat.
- **Imitater rework (Plants-only primaries & fixed boss self-polymorphs, `v1.0.5–v1.0.6`):** Can equip all **61** vanilla playable **Plant** primary weapons (plus Spud Slam = 62 — Zombie class/variant primaries are excluded because equipping a Zombie weapon on a Plant-team player kicks you back to the booth), swaps in compatible Plant & boss abilities (excluding class-rig-locked abilities such as `u_impkata`, `u_cornleap`, barrels, `u_whirlwind`, jackhammers, Imp Z-Mech deploys, Citron ball forms, Citron Energy Shields, and Chomper Burrows), and gains 4 **self-polymorph** abilities (**35s**, `CancelInput = null` matching vanilla, localized names, full Slot 3 summon abilities) into **Imitater Gargantuar**, **Imitater Disco Zombie**, **Imitater Baron von Bats**, and **Imitater Zen Sensei**.
- **Fixed broken / do-nothing AI abilities (`v1.0.5–v1.0.6`):** Rebuilt **Super Goatify** (Royal Hypno-Flower), **Gather Sun** (Sunflower Queen), all **5 AI teleports/warps** (Gnome Time Warp, Super Bean Teleport/Warp Dodge, Baron von Bats Bat Warp/Hit Warp Dodge), **Giga-Torchwood Trample**, **Spooky Squash Fire Breath** (real trapezoid fire cone replacing self-applied hostile burn), **Gnome Shield** & **Future/Chili Shield**, all **3 spinning whirlwinds** (Disco Whirlwind, Inferno Whirlwind, Karate Hurricane Kick), **Super Chili Bean Cape Twirl** (plus Plant `Team2` fix), all **6 boss summons** (Sunflower Aid, Hypno-Shroom Aid, Backup Dancers, Summon Vampires, Summon Pirates, Zen Decoy), **Laser Goat Heal Belch** & **Impulse Grenade** (+25 blast damage), **5 unrooted AI laser weapons**, **Hypno Leech / Hypno Tether** (26m range, occlusion-tolerant, vanilla `ForceReloadActionOnFireTrigger = false`), **Zen Sensei Energy Ball** (`StopWhenFiredTime = 0`), short-reach AI sphere melee (`flagmunch`, `coffinheadbutt`, `gravediggermunch`), `fltSingleFire` single-shot abilities (`yetiiceblast`, `dashpunch`), unlimited-mag / overcharge abilities, artillery strikes, hold-to-throw AI grenades, and multi-second AI `SpawnDelay` / `ReactivateCooldownTime` locks across **135** AI weapon blueprints.
- **Buffed Hypno-Shroom & weak horde AI:** Tuned HP, reload times, fire rates, projectile/trapezoid damage, and zero `OnSpawnSelfDamage` on explosive abilities (`Dandelion Boom`, Imp grenades, `Future Nova`, etc.) so weak horde classes feel fun to play.
- **Auto-paired variant models/costumes (`v1.0.3`):** Switching `WeaponSlot_0` primary weapons in the booth automatically equips the matching character body and prop via `WeaponVisualTable` (without manual costume swaps or overlapping meshes) across **10 multi-variant kits**:
  - `zombie_gargantuar` (Giga-Gargantuar + pole, Classic Gargantuar + pole, Captain Smasher + pirate cannon, Shield Gargantuar + pole)
  - `plant_junkasaurus` (4 color mech bodies matched to the 4 Horn Lasers)
  - `zombie_zombosscat` (4 color mech bodies matched to the 4 Tail Lasers)
  - `plant_squash` (Spooky Squash / Big Squash)
  - `plant_sunflowerqueen` (Sunflower Queen / Royal Hypno-Flower)
  - `plant_superbean` (Super Bean / Super Chili Bean)
  - `plant_gigatorchwood` (Giga-Torchwood / Boss Torchwood)
  - `gnome_base` (Shooter Gnome + gun / Mallet Gnome + mallet)
  - `zombie_browncoat` (Classic Browncoat / Coffin pistol hands / Karate Zombie + headband)
  - `zombie_goat` (Classic / Psychedelic / Zomburger Delivery Goat)
  - *(Single-body classes with bonus/recolor skins — Giga Gnome, Gnome King, Exploding Imp, Disco Zombie, Baron von Bats, Zen Sensei, Weed, and Yeti's Treasure Yeti skin alongside its auto-equipped Yeti King crown — retain their selectable `ID_M_CUST_CATEGORY_COSTUME` list.)*
- **Fixed jump abilities (`v1.0.3`):** All 9 AI/special jump abilities (`gargantuarjump`, `ai_allstarjump`, `discojump`, `futureimphighjump_weapon`, `roboassaultjetpackjump_weapon`, `karatehighjump_weapon`, `zensenseihighjump_weapon`, `deliverychomperjump`, `racegoatjump`) use clean launch physics (`LaunchBuffEffectData`), synced `CharacterPhysicsBodyData`, `PVZCharacterCustomPhysicsMotionComponentData`, and vanilla-matching fire/deploy flags.
- **Scrollable character-select list & fixed booth cameras (`v1.0.1`):** `spawnclasslist` enables viewport scrolling (`NumItemsToDisplay = 9`), `spawnscreen` gets bouncing `Class Arrow Up/Down` indicators + clickable hitboxes reusing vanilla arrow widgets and bounce transforms, and `customizationcharacterswitch` routes all `ClassIndex >= 8` entries to existing booth cameras.
- **Native custom & ability keybinds (`v1.0.2`):** All 32 playable AI soldiers use GW2's user-rebindable `venicesoldierinputconcepts` / `venicesoldierinputmapping` assets so custom binds (e.g., Interact) and Ability slots 1–3 behave identically to vanilla classes.
- **Temporary Unlock All (no MP lock):** Clears `online/commerce/packs/packconfiguration_all` `UnlockInfos = []` only while the mod is active (and sets `AutoAvailable = true`, `AvailableForPlayer = UnlockAvailability_All` on AI weapon unlocks).

---

## Architecture: How It Uses `FrostyAiCore`

Rather than hand-editing hundreds of JSON files in a GUI, `BuildPlayableAi` treats the entire mod as reproducible code built on top of four `FrostyAiCore` services:

1. **`ModWorkspace`:** Loads GW2 archives read-only (reusing `Caches\pvz2.cache` via `--base-dir` for ~2s startup instead of ~50s cold cache generation), opens the project directory, resolves bundle IDs, reads/writes `DynamicEbxDocument`s, and persists `project.json` + `.ebx.json` + declarative `localization/us_loc` overrides.
2. **`DynamicEbxDocument` & `EbxEditorService`:**
   - Generates **deterministic GUIDs** (`EbxEditorService.DeterministicGuid("PlayableAI.v1:" + seed)`) so rebuilds stay diff-friendly and reproducible.
   - Clones vanilla soldiers, physics, buffs, and spawn templates (`CloneVanillaDoc`), rewiring all internal GUID references.
   - Injects missing Frostbite components (such as `BeamAnchorComponentData`, `PVZEntityInteractionComponentData`, `PVZCharacterCustomPhysicsMotionComponentData`, `BuffApplicatorComponentData`, and extra `PVZTargetCameraData` slots) by cloning real vanilla donor instances and copying their full schema dependency closure (`CopyTypeClosure` into `doc.LocalTypes`).
   - Sorts `NetworkRegistryAsset.Objects` strictly ascending by big-endian `InstanceGuid` (`EbxEditorService.EnsureNetworkRegistrySorted`).
   - Round-trip validates every added and modified EBX binary (`EbxEditorService.Validate(name, checkRoundTrip: true)`).
3. **`LocalizedStringCodec` & `UIItemDescriptionAsset` reuse:**
   - Keeps every player-facing string out of EBX via `ID_M_MOD_PAI_*` keys hashed with GW2's case-sensitive DJB-like hash (`0xFFFFFFFF`, `h = h * 33 + c`).
   - Cross-bundles only verified vanilla textures (`ui/assets/bossheads/*`, card images, ability icons) into `win32/_pvz/ui/flow/bundle/uidefaultstaticbundle` — always pairing both the `TextureAsset` EBX and its matching `Texture` RES, while leaving global superbundle-only streaming chunks (`bundles: []`) alone.
4. **`Gw2AssistantService` & `ModBuilderService`:**
   - Runs `AuditMod()` to catch rule/invariant regressions before packaging.
   - Exports both `.fbmod` **v6** (Frosty 2.0) and **v5** (Frosty Mod Manager 1.0.6.x) via `BuildMod(outPath, "both")`, verifies every compressed/uncompressed CAS block and SHA-1 via `InspectMod()`, and optionally exercises `ApplyMods()` against a disposable `ModData` folder.

---

## Prerequisites & How to Run

### Prerequisites
- [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) (or newer targeting `net8.0`; `git` is optional).
- A legal local install of **PvZ: Garden Warfare 2** (opened read-only).
- A warmed `FrostyCli` build directory (e.g., `FrostyCli\bin\Release\net8.0`) containing `Caches\pvz2.cache` (created automatically the first time `FrostyCli` loads the game; if a running MCP server locks `Debug`, build `Release`).
- The local **`PlayableGargantuar` baseline project** (`Mods\PlayableGargantuar`, passed via `--baseline`). It is intentionally **not** committed into `examples/PlayableAI/` because its 22 `.ebx.json` files are exported edits of vanilla GW2 assets; it provides:
  - `online/commerce/packs/packconfiguration_all` (`UnlockInfos = []`)
  - 3 added assets in `characterssharedbundleasset`: `mods/playable_gargantuar/soldiers/mpzombie_gargantuar`, `mods/playable_gargantuar/physics/mpzombie_gargantuar_physics`, and `mods/playable_gargantuar/kits/zombie_gargantuar`
  - 8 baseline Gargantuar weapons/unlocks + 4 cross-bundled bosshead textures (EBX + RES) in `uidefaultstaticbundle` + 24 baseline `us_loc` strings + `icon.png`.
  - `BuildPlayableAi` copies `--baseline` into `--out` (skipping `out/` and `*.fbmod`) so the baseline backup stays untouched.

### 1. Build Both Example Tools (from repo root)

```powershell
dotnet build examples\PlayableAI\BuildPlayableAi\BuildPlayableAi.csproj -c Release --nologo
dotnet build examples\PlayableAI\VerifyPlayableAi\VerifyPlayableAi.csproj -c Release --nologo
```

### 2. Generate the `PlayableAI` Project

```powershell
dotnet run --project examples\PlayableAI\BuildPlayableAi\BuildPlayableAi.csproj -c Release --no-build -- `
  --game "C:\Program Files (x86)\Steam\steamapps\common\PVZGW2" `
  --base-dir ".\FrostyCli\bin\Release\net8.0" `
  --baseline ".\Mods\PlayableGargantuar" `
  --out ".\Mods\PlayableAI" `
  --report ".\Mods\PlayableAI\build_report.txt"
```

### 3. Verify, Build `.fbmod` (`v5` + `v6`), Inspect, and Optionally Test-Apply

```powershell
dotnet run --project examples\PlayableAI\VerifyPlayableAi\VerifyPlayableAi.csproj -c Release --no-build -- `
  --game "C:\Program Files (x86)\Steam\steamapps\common\PVZGW2" `
  --base-dir ".\FrostyCli\bin\Release\net8.0" `
  --project ".\Mods\PlayableAI" `
  --out ".\Mods\PlayableAI\out\PlayableAI.fbmod" `
  --format both `
  --audit-json ".\Mods\PlayableAI\out\audit.json"
```

To also verify `ModData` generation into a temporary folder, add `--apply-to ".\ModData\PlayableAI_Test"`. Because `ApplyMods` creates a Windows directory junction pointing into the read-only game folder's `Data`, **always** remove temporary `ModData` folders with `cmd /c "rmdir /s /q ..."` (never `Remove-Item -Recurse` or `Directory.Delete(..., true)`):

```powershell
cmd /c "rmdir /s /q `"$PWD\ModData\PlayableAI_Test`""
```

> [!NOTE]
> `gw2_audit_mod` reports **0 errors**, **0 style notes**, and **2 expected warnings** noting that `gameplay/teams/plants` (`12 -> 27`) and `gameplay/teams/zombies` (`12 -> 28`) exceed the vanilla 12-slot `SoldierCustomization` length. That conservative warning stays enabled for general single-character mods; for `PlayableAI`, expanding both arrays with contiguous `IsSelectable = true` kits at `[0..N-1]` plus updated `customizationcharacterswitch` entries works on Cypress when the identical `.v5.fbmod` is applied to server and client.

---

## The Journey: Every Bug We Hit & Fixed

Every major rule now documented in [docs/GW2_MODDING_RULES.md](../../docs/GW2_MODDING_RULES.md) §9 came straight out of building this mod and debugging real crashes on **Frosty Mod Manager 1.0.6.x** and **Cypress 2.0.0** using **binary-search bisect builds** (tiny single-feature `.fbmod` slices like `onlyunlockall`, `onlyuiandbossheads`, `onlylocalazation`, `onlyweapons`, `onlyaddedebxin`, `onlyteamszombies`, `onlynetworkregistry`, `roundtripvanillahovergoat`, `teamsandcloneonly`, `nrandcloneonly`, and `kitwithcsbweapons_vanillasoldier`).

### Phase 1 — `PlayableGargantuar v1.0.0 -> v1.0.8` (Getting One Boss to Boot & Spawn)

1. **Server crash `0xC0000005` & client startup black screen (CAS block expansion):**
   - *Symptom:* Cypress dedicated server exited with `0xC0000005` a few seconds after `Initialized Dedicated Server` when `NetworkRegistryAsset` was included (`nrandcloneonly` failed while `teamsandcloneonly` worked); later, `onlylocalazation` produced a solid black screen on client startup.
   - *Root cause:* High-entropy tables — random-looking GUID lists (`NetworkRegistryAsset`, e.g., `blk[9]` `32045 >= 31920`) and `(hash, offset)` tables (`us_loc`, e.g., `blk[0]` `65556 >= 65536`) — can **expand** under LZ4 past either `decompressedSize` or GW2's fixed `0x10000` (64 KB) scratch buffer.
   - *Fix:* Updated `Cas.CompressData` to fall back to uncompressed `CompressionType.None` (`0x00`, magic nibble `7`, `rawBufferSize == decompressedSize`) whenever a block does not shrink or hits `MaxBufferSize`, and added `Cas.ValidateCompressedBlocks` in `ModBuilderService.BuildMod` + `verification.badCasBlocks` in `mod_inspect`.
2. **`.fbmod` v5 header & metadata compatibility (FMM 1.0.6.x):**
   - *Root cause:* FMM 1.0.6.x reads `ProfileName` as a 7-bit length-prefixed UTF-8 string **without** a trailing NUL (`21` bytes for `GW2.Main_Win64_Retail`) and uses 16-byte `(int64 offset, int64 size)` data-header entries (vs 12-byte `(int64, int32)` in v6). `Details.Title` should also stay within `[A-Za-z0-9._-]+`.
   - *Fix:* Fixed `FrostyMod.SaveV5` and enforced safe `Details.Title` checks in `gw2_audit_mod`.
3. **EBX v2 serialization & `UITextDatabase` alignment:**
   - *Root cause:* Serialized EBX v2 instances needed zero-padding to `TypeDescriptor.Size` plus a trailing `0` byte before `Pad(16)` after `dataBlock`. `UITextDatabase` chunks required 4-byte total alignment, strictly ascending unsigned `uint32` hash sorting, and matching `BinaryChunkSize`.
   - *Fix:* Fixed `DynamicEbxDocument.ToBytes` and `LocalizedStringCodec.Serialize`, with automated round-trip and build-time checks.
4. **Kit bundling, `NetworkRegistryAsset`, and `AddonVisualTable` invariants:**
   - *Root cause:* Editing the vanilla `gameplay/kits/zombie_gigagargantuar` mutated a 21-bundle asset; cross-bundle weapon/visual unlocks caused missing references; sharing an internal `AddonVisualTable` across two `WeaponVisualPair`s or using 1-based `GestureSlots` broke kits; and `NetworkRegistryAsset.Objects` must be strictly sorted by `Guid.CompareToBigEndian` on `InstanceGuid` while **excluding** `SpecialModeComponentData` and `CharacterPhysicsData`.
   - *Fix:* Cloned the kit into `mods/playable_gargantuar/kits/zombie_gargantuar` in `characterssharedbundleasset`, ensured every referenced unlock lives in `characterssharedbundleasset`, gave every `WeaponVisualPair` its own `AddonVisualTable`, kept `GestureSlots` 0-based, and paired every cross-bundled bosshead `TextureAsset` EBX with its matching `Texture` RES in `uidefaultstaticbundle` (leaving global superbundle-only chunks with `bundles: []` untouched).
5. **Zomboss Cat appearing instead of Gargantuar + `Disconnect: Invalid loadout (KickedOut)`:**
   - *Symptom:* Opening the 9th Zombie slot in the customization booth showed a giant pink Zomboss Cat-Mech (`ID_M_CHAR_NAME_ZOMBOSSCAT`) with 4 solid black variant squares, and selecting it kicked the player with `Invalid loadout`.
   - *Root cause:* GW2 indexes `PVZTeamData.SoldierCustomization` contiguously from `0` for `IsSelectable = true` kits. Placing Gargantuar after an `IsSelectable = false` kit (`zombie_zombosscat` at `[8]`) caused the booth to pick the unselectable cat instead.
   - *Fix:* Kept **all** `IsSelectable = true` kits contiguous at `[0..N-1]`, pushing unselectable kits to the tail (and verified in `gw2_audit_mod`). That got Gargantuar cleanly spawning, fighting, reviving, and interacting in `v1.0.8`!

### Phase 2 — `PlayableAI v1.0.0 -> v1.0.1` (Scaling to 34 Classes, Booth Black Screen & Scrolling)

6. **Second booth visit / character-switch black screen:**
   - *Root causes:*
     - `gameplay/gamemodes/customizationsetups/customizationcharacterswitch` only defined `SelectEventEntityData` entries for `ClassIndex 0..7`. Because both team camera setups call `ReleaseControl` on all 16 booth cameras on every switch, re-entering the booth as a custom class (`>= 8`) left zero cameras active.
     - `aim_default_nozoom`'s primary instance is a `DataContainerAsset` wrapper; 24 cloned soldiers needed `PVZCharacterWeaponsComponentData.DefaultAimingController` pointed at its exported `SoldierAimingSimulationData` sub-instance (`e454e96d-...`) instead.
     - 27 exported `SyncedBoolEntityData` / `LogicPrefabReferenceObjectData` instances on cloned soldiers were missing from `characterssharedbundleasset_networkregistry_win32`.
     - Baron von Bats and Exploding Imp had only 1 `PVZTargetCameraData` slot instead of 3, and Baron von Bats / Zen Sensei had backwards `Cameras[0]` (`TargetRotationOffset = 0`, `KeepTargetPitch = false`).
     - `PVZCharacterHealthComponentData.MaxHealth` had to match `PVZCharacterEntityData.MaxHealth`, and empty `WeaponVisualTable`s had to be `null`.
   - *Fix:* Extended `customizationcharacterswitch` with events for all added plant/zombie indices, resolved the exported `SoldierAimingSimulationData` GUID, registered all non-`SpecialModeComponentData` exported soldier instances in CSB NR, padded cameras to 3 + ManDown/Spectate and flipped backwards `Cameras[0]`, synced health, and emitted `null` for empty `WeaponVisualTable`s.
7. **Unscrollable 23- / 27-class character-select list:**
   - *Root cause:* Vanilla `ui/widget/list/spawn/spawnclasslist` leaves `NumItemsToDisplay = 0`, disabling viewport scrolling (even though `spawnclassrow` already lays out rows at `PositionIndex * 85`).
   - *Fix:* Set `NumItemsToDisplay = 9` (keeping `Size = 256×256` intact because `UILayoutMode_AnchorOffset` computes `topLeft = parentSize * Anchor + Offset - elementSize * Anchor`), and added bouncing `Class Arrow Up/Down` visuals + clickable hitboxes to `ui/screens/spawn/spawnscreen` (visuals in `UIElementLayerEntityData.Elements`, logic entities in `Components`), wired to `CanScrollUp` / `CanScrollDown` / `NavigateUp` / `NavigateDown` while reusing the variant list's existing arrow assets and bounce transforms.

### Phase 3 — `PlayableAI v1.0.2` (Custom & Ability Keybinds)

8. **Interact stuck on `E` and broken ability binds on 17/34 AI soldiers:**
   - *Root cause:* 17 legacy AI soldiers referenced obsolete `gameplay/input2/peashooterinputconcepts` and `peashooterinputmapping` on `PlayerEntryComponentData`. Only `venicesoldierinputconcepts` is registered in `InputConfigurationAsset.UserConfigurableActionMaps`, so those soldiers ignored user-rebound keys (locking Interact to `E`), left Ability 2/3 keyboard concepts unbound, and omitted `ConceptMenu`/`ConceptScoreboard`. Furthermore, `venicesoldierinputmapping`'s primary instance is another `DataContainerAsset` wrapper.
   - *Fix:* Repointed `InputConceptDefinition` to `venicesoldierinputconcepts` (`EntryInputActionMapsData`) and `InputMapping` to `venicesoldierinputmapping`'s exported `InputActionMappingsData` sub-instance (`115d78b4-...`), enforced `ForbiddenForHuman = false`, and kept both global startup assets out of `characterssharedbundleasset`.

### Phase 4 — `PlayableAI v1.0.3` (Jump Abilities & Auto-Paired Variant Models)

9. **Gargantuar Super Jump and AI jump abilities not launching:**
   - *Root causes found by inspecting all 9 jump weapons, all 19 vanilla human soldiers, all 34 mod soldiers, and all 90 vanilla `ApplyOnWeaponFire` weapons:*
     - `InjectJumpOrPolyBuff` (`gargantuarjump`, `ai_allstarjump`, `discojump`, and Imitater's 4 polymorphs) had set `SkipDeployAnimation = true`, `SkipFireAnimation = true`, `ApplyOnCollision/ApplyOnShockwave = false`, and `ReactivateCooldownTime = 0.2`. Across the entire vanilla game, **0 out of 90** `ApplyOnWeaponFire` weapons set `SkipDeployAnimation` or `SkipFireAnimation` to `true`, and all vanilla launch-jump weapons use `ApplyOnCollision = ApplyOnShockwave = true` and `ReactivateCooldownTime = 0`.
     - **18/34** mod soldiers (including baseline `mpzombie_gargantuar`, Mech Gargantuar, Big Squash, Disco Zombie, Zen Sensei, Future Imp, Exploding Imp, Robo-Zombie, Mini Sasquatch, Marigold, and Imitater) lacked `PVZCharacterCustomPhysicsMotionComponentData`, which is present on **19/19** vanilla human soldiers.
     - **18/34** mod soldiers with cloned `CharacterPhysicsData` had `PVZCharacterEntityData.CharacterPhysics` updated **without** updating `CharacterPhysicsBodyData.CharacterPhysics`, leaving Havok simulating vanilla `Mass = 2000–5000` physics bodies.
     - Boss physics still had `Mass = 250` (vs `180` on playable Torchwood/Shrimp Mech/Goat) and `OnGroundStateData.AllowedDistanceFromGround = 1.0` (vs `0.5` on every vanilla human jumper).
     - `futureimphighjump_weapon` and `roboassaultjetpackjump_weapon` still carried Foot Soldier RPZ `SpecialModeWeaponComponentData` (`ID = "RPZ"`) and `SpecialModeBuffEffectData` (`Value = 6`), even when equipped by rigs lacking `SpecialModeComponentData` (like Exploding Imp).
   - *Fix:* Flipped `SkipDeployAnimation = false`, `SkipFireAnimation = false`, `ApplyOnCollision = ApplyOnShockwave = true` (for jumps), `DeployTime = 0.1`, and `ReactivateCooldownTime = 0`; cloned `PVZCharacterCustomPhysicsMotionComponentData` from `mpzombie_swat` (`+1` client/server component count, `+0` transform count, verified by diffing `aizombie_browncoat_base` vs `aizombie_disco`) onto all missing soldiers including baseline `mpzombie_gargantuar`; synced `CharacterPhysicsBodyData.CharacterPhysics` on all 18 mismatched soldiers; capped cloned boss physics at `Mass = 150` and `AllowedDistanceFromGround = 0.5`; moved `superjump_gargantuar` / `superjump_boss` to `weaponssharedbundleasset` only with vanilla `Blending = (0, 1, 0.25)`; and stripped RPZ special-mode components/effects from `futureimphighjump` and `roboassaultjetpackjump` (normalizing cooldowns to `3.5–4.0s`).
10. **Variant costumes not matching `WeaponSlot_0` by default (plus overlapping Junkasaurus / Cat-Mech bodies):**
    - *Root cause:* Multi-variant kits listed all bodies in a selectable `VisualTable` `ID_M_CUST_CATEGORY_COSTUME` slot while `WeaponVisualTable` only attached props (or was `null`). Vanilla kits (`zombie_swat`, `plant_peashooter`, `plant_junkasaurus`, `zombie_zombosscat`) never put `ID_M_CUST_CATEGORY_COSTUME` inside `AddonVisualTable` (`0` across the whole game) — instead they put `[body, ...props]` inside a single `ID_M_CUST_CATEGORY_DEFAULT` (`Selectable = false`) `CustomizationUnlockParts` (`150` across the game) per `WeaponVisualPair` and omit the body from `VisualTable`. In addition, our earlier `ExtractKitDefaultVisuals` helper had inadvertently grabbed all 4 color bodies of `plant_junkasaurus` and `zombie_zombosscat` at once as stacked `DEFAULT` entries.
    - *Fix:* Added `BodyOwnedByWeaponPairs` to `BuildKit`, updated `ExpandGargantuarBaselineKit`, and extracted `plant_junkasaurus` / `zombie_zombosscat`'s exact vanilla `WeaponVisualTable` pairs — giving all 10 multi-variant kits automatic default body + prop swapping per `WeaponSlot_0` primary with zero double-mesh overlap.

### Phase 5 — `PlayableAI v1.0.4` (Client `0xC0000005` Crash on `VisualTable = null`)

11. **Client `0xC0000005` crash ~16s after `SideChannel: Authenticated` (server unaffected):**
    - *Root cause:* In `v1.0.3`, 9 of the 10 auto-paired kits (all except `zombie_browncoat`, which kept a shared default head) had no remaining `VisualTable` parts and emitted `VisualTable = null`. Unlike `WeaponVisualTable` (which is `null` on `plant_torchwood` and `zombie_hovergoat`), **0 out of 24** vanilla `PVZCharacterCustomizationAsset` kits have `VisualTable = null` — the 6 kits with no shared visual parts (`plant_junkasaurus`, `zombie_zombosscat`, `plant_lasergoat_green`, `zombie_lasergoat_purple`, and their `_cvd` variants) all use a **non-null empty `CustomizationTable` (`UnlockParts = []`)**. The GW2 client dereferenced `VisualTable` without a null check while loading kits.
    - *Fix:* Always emit a non-null `CustomizationTable` (`UnlockParts = []` when empty) in `BuildKit` and keep the existing `VisualTable` instance cleared to `UnlockParts = []` in `ExpandGargantuarBaselineKit`. Added an automated `VisualTable == null` error check to both `VerifyPlayableAi` and `gw2_audit_mod`.

### Phase 6 — `PlayableAI v1.0.5` (Fixing Do-Nothing AI Abilities, Removing Renegade Imp/Mech, & Plants-Only Imitater)

12. **Super Goatify, Gnome Time Warp, and two dozen other AI abilities doing nothing when triggered by a human player:**
    - *Root causes found by programmatically scanning all 164 non-vanilla AI weapon blueprints:*
      - **Hollow AI-script dummy weapons:** `u_hypnosunflowerqueen_supergoatify` and `u_sunflowerqueen_gathersunweapon` both pointed at `sunflowerqueen_gathersunweapon_bpb` (a dummy `BulletEntityData` with `TimeToLive = 0` and `0` damage), `u_gigatorchwood_trample` had zero projectiles/buffs/trapezoids, and `u_singularityteleport` had zero `BuffApplicatorComponentData`.
      - **Client-desynced / permanent AI warps:** All 4 remaining AI warps (`u_superbean_teleport`, `u_superbean_warpdodge`, `u_ai_batwarp`, `u_ai_hitwarpdodge`) used `WarpBuffEffectData.SyncWarp = false` (and `PermanentBuffStateControllerData` on 3 of them) instead of Scientist/Chomper's `TimedBuffStateControllerData` + `SyncWarp = true`.
      - **Empty marker shield buffs:** `shieldmodesuperbean` (used by `u_singularityshield`, `u_futureshield`, `u_futureshieldchili`) has `BuffEffects = []` and only drives a behavior-tree shield component on `aiplant_superbean`, doing nothing on `gnome_giga`, `gnome_king`, or `plant_imitator`.
      - **Self-canceling whirlwinds & self-targeted AoE:** `u_aidiscowhirlwind`, `u_aidiscowhirlwindinferno`, and `u_hurricanekick` used `ApplyOnWeaponActive + Permanent(IntroTime = 1.5s) + mag = 1 + SwitchToPrimaryWhenOutOfAmmo = true` (plus `ReactivateCooldownTime = 45s` on Disco), canceling before reaching `MinPowerThreshold = 1`. `u_superchilibean_capetwirl` had no projectile and applied hostile-only `superbeancapetwirl` directly to self.
      - **Wave-spawner-gated boss summons:** All 6 boss summons (`sunfloweraid`, `hypnoshroomaid`, `ai_disco_backupdancers`, `gravemancersummon`, `summonpirates`, `decoycopy`) already contain real `PVZCharacterProjectileEntityData` with valid `Soldier`, `Template`, and `SoldierCount = 3`, but set `ManagedByWaveSpawner = true` and `TimeToLive = 0`, preventing spawns outside Ops waves.
      - **Unlimited-mag locks, RPZ SpecialMode, and AI windups:** `u_lasergoat_healbelch` was skipped by `PatchAiWeapon` (`mag = -1`, `RCD = 25`, `SM("RPZ")`); `u_gigatorchwood_firestormstrike*` carried `SM("Special_Mode_02")`; `u_hypnoleech` / `u_hypnosunflowerqueen_hypnotether` had `SwitchToPrimaryWhenOutOfAmmo` flipped away from vanilla `BuffWeaponData`'s `false`; dozens of abilities left `MagazineCapacity = -1` (never auto-switching back or entering cooldown); and several AI weapons kept `2.0–2.8s` `Shot.SpawnDelay` or `6–45s` `ReactivateCooldownTime`.
    - *Fix:* Repointed `u_hypnosunflowerqueen_supergoatify` to vanilla `weapons/goatpsychedelic_weapon_bpb` (leaving vanilla Rose untouched); rebuilt Gather Sun (`gathersun_heal`), all 5 warps (`ai_warp_long` / `ai_warp_dodge` with `SyncWarp = true`), Giga-Torchwood Trample (`gigatorchwood_trample`), Gnome Shield (`gnome_singularity_armor`) + Future/Chili Shield secondary armor (`ai_shield_armor`), all 3 whirlwinds (`disco_whirlwind_timed`, `disco_whirlwind_inferno_timed`, `karate_hurricanekick_timed`), and Super Chili Bean Cape Twirl (`chilibean_capetwirl_aoe`) using cloned vanilla `weaponssharedbundleasset` buffs; set `ManagedByWaveSpawner = false`, `TimeToLive = 45s`, `MaxCount = 3`, `MaxCountCoolDownTime = 20s` on all 6 boss summons; un-skipped and stripped `SpecialMode` from Laser Goat Heal Belch and Firestorm Strike; preserved `SwitchToPrimaryWhenOutOfAmmo = false` on `BuffWeaponData` tethers; converted `gnomebomblet` / `impulsegrenade` to `fltSingleFire`; set `IgnoreDeployCheck = true` on `ai_healzombie_weapon`; capped all remaining `mag = -1` abilities; cleared `ReactivateCooldownTime` and `SkipDeployAnimation/SkipFireAnimation`; and clamped `Shot.SpawnDelay` (`<= 0.2s` primaries, `<= 0.25s` abilities).
13. **Broken base-game Renegade Imp / Renegade Mech & Imitater Zombie primaries kicking back to the booth:**
    - *Root cause:* Renegade Imp and Renegade Mech are incomplete/broken in GW2's base assets, and equipping any Zombie class/variant `WeaponSlot_0` primary on Imitater causes GW2 to treat the Plant-team player as a Zombie and auto-return them to the customization booth.
    - *Fix:* Removed `zombie_renegadeimp` and `zombie_renegademech` (updating `customizationcharacterswitch` targets and team totals to `32` added classes: `23` selectable Plants / `25` selectable Zombies), and restricted Imitater's `WeaponSlot_0` pool strictly to vanilla Plant primaries (`61` + Spud Slam = `62`, `0` Zombie classes/variants) while excluding Imp Z-Mech deploys and Citron ball forms from Imitater's swappable abilities.

### Phase 7 — `PlayableAI v1.0.6` (Imitater Self-Polymorphs & Remaining Broken Abilities)

14. **Imitater's 4 zombie-boss self-polymorph abilities (`u_imitatorspawnweapon_*`) doing nothing:**
    - *Five compounding root causes found by auditing all 8 vanilla `PolymorphBuffEffectData` buffs, all 90 vanilla `ApplyOnWeaponFire` weapons, and `weaponssharedbundleasset` (WSB):*
      - **Missing from `weaponssharedbundleasset`:** `0/808` vanilla `BuffData` live in `characterssharedbundleasset` (CSB) alone (`409` WSB-only, `399` both), and the **only 5** `PVZCharacterBlueprint`s in vanilla WSB are literally the 5 polymorph targets (`mpplant_cactus`, `mpplant_chomperdelivery`, `mpzombie_goat`, `mpzombie_goatdelivery`, `mpzombie_pirate`), along with 100% of their non-global EBX/RES/bundled-CSB-chunk closure and `inWsbNr = []`. Imitater's 4 target soldiers and `*_imitator_unlockasset` visuals lived only in CSB.
      - **Component ordering (`BuffApplicatorComponentData` after `EntityData`):** `0/90` vanilla `ApplyOnWeaponFire` weapons place `BuffApplicatorComponentData` after a non-`ComponentData` `EntityData`. Appending it placed it after `PVZWeaponBoneTransformEntityData` / `SoundEntityData` / `PlayVFXEntityData` on all 4 `imitatorspawnweapon_*_weapon` blueprints (plus `discojump` and `singularityteleport_weapon`).
      - **`SpawnDelay = 0.15` with `Projectiles = []`:** All working vanilla zero-projectile `ApplyOnWeaponFire` weapons use `Shot.SpawnDelay = 0`.
      - **`CancelInput != null` & missing restrictor:** `0/8` vanilla polymorph buffs set `PermanentBuffStateControllerData.CancelInput` (setting `buffdefaultcancelinput` diverged from every vanilla polymorph), and stripping `DispellBuffRestrictorData` broke buff cleanup.
      - **`ApplyOnCollision = false, ApplyOnShockwave = false`:** Working vanilla `ApplyOnWeaponFire` weapons (`rpz`, `warp`, `gargantuarjump`, `goat_bullet`, `karatehighjump`, `racegoatjump`) leave both `true`.
      - *Secondary defects:* `cust_imitator_disco/baron/zensensei` had primary weapons in `WeaponSlot_3` instead of real abilities, `tpl_imitator_*` kept `DisplayName = "ID_M_GOAT"`, and `u_gigapowerpole` / `u_gigagargantuarchargeslam` were missing from CSB NR.
    - *Fix:* Added `CrossBundlePolymorphClosureToWsb` to cross-bundle the 4 polymorph soldiers, cloned physics, 7 visual unlocks, and their full non-global transitive CSB -> WSB closure (`+562` EBX, `+30` RES, `+216` bundled CSB chunks, `+8` WSB `MeshVariationDatabase` entries; skipping global startup bundles and zero-bundle chunks, keeping soldiers out of WSB NR). Inserted `BuffApplicatorComponentData` at index `0` in both `InjectJumpOrPolyBuff` and `ConfigureFireBuffWeapon`; set `SpawnDelay = 0`, `ApplyOnCollision = ApplyOnShockwave = true`, `GroundWeapon = RootedWeapon = false`, `StopWhenFiredTime = 0`, `MagCount = -1`, `CancelInput = null`, `TimeAsPolymorph = 35s`, `KillOnPolymorphEnded = true`; preserved `DispellBuffRestrictorData`; localized `tpl_imitator_*` `DisplayName`s (`ID_M_MOD_PAI_POLY_*`); added all 16 loadout weapons to CSB, WSB, and CSB NR; and swapped Slot 3 on Disco/Baron/Zen Sensei to `u_ai_disco_backupdancers`, `u_gravemancersummon`, and `u_decoycopy`.
15. **Remaining broken or crippled abilities across the 310 unique kit/Imitater unlocks:**
    - *Root causes:* `discojump` and `singularityteleport_weapon` had `BuffApplicatorComponentData` after `EntityData`; `aidiscowhirlwind*`, `hurricanekick_weapon`, and `capetwirlchili_weapon` retained stale `KillOnMeleeRecoveryFinished` / `KillOnMeleeDefended` flags when reusing their `BuffApplicatorComponentData`; `capetwirlchili_weapon` still had `TeamComponentData.TeamId = "Team1"` (Zombie) because `PatchBrokenAiAbilities` ran before `PatchAiWeapon`; `u_pumpkinsquash_firebreath` applied hostile-only `firebreathpumpkinsquash` directly to the caster instead of a trapezoid cone; 5 AI `LaserPVZCharacterWeaponData` weapons (`gnomekinginfinitybeam`, `gnomemushroombeam`, `solarcannon`, `hypnosolarcannon`, `overchargedbeamweapon`) had `RootedWeapon = true`; `u_hypnoleech` / `u_hypnosunflowerqueen_hypnotether` had `ForceReloadActionOnFireTrigger = true` and short tether break distances (`12m` / `20m`, `AllowOccluded = false`); `coffinheadbutt`, `flagmunch`, and `gravediggermunch` used `Shot.InitialSpeed.z = 1` with `ttl = 0.1` (`0.1m` reach); `u_energyball` had `StopWhenFiredTime = 1`; `u_ai_yetiiceblast` and `u_ai_dashpunch` used `fltAutomaticFire` with `mag = 1`; `volcanobreath`, `torchwood_inhale`, `ai_disco_backupdancers`, `gravemancersummon`, and several AI weapons retained empty or blocking `SpecialModeWeaponComponentData`; `impulsegrenade_weapon` dealt `0` blast damage; and Citron's `u_energyshield*` / Chomper's `u_*burrow` depend on home-soldier components absent on `mpplant_imitator`.
    - *Fix:* Inserted `BuffApplicatorComponentData` at index `0` and cleared stale `ApplyOn*`/`Refresh*`/`KillOn*` flags in `ConfigureFireBuffWeapon`; set `capetwirlchili_weapon` `TeamId = "Team2"`; cloned `volcanobreathtrapezoid` (`MinPowerThreshold = 0`) into `mods/playable_ai/buffs/pumpkinsquash_firebreath_trapezoid` (damage `12`, length `10`, spreading `firebreathpumpkinsquash` at length `12`) and stripped `Special_Mode_01` from `pumpkinsquash_firebreath`; cleared `RootedWeapon` and `GroundWeapon` on AI lasers; set `ForceReloadActionOnFireTrigger = false` on `hypnoleech` / `hypnotether` and raised `hypnoleechspread` / `hypnoteatherspread` break distance to `26m` (`AllowOccluded = true`) with longer duration & higher DoT; raised `coffinheadbutt` / `flagmunch` / `gravediggermunch` `Shot.InitialSpeed.z` to `25` (`InitialPosition.y = 0.5`) and buffed weak sphere melee damage; cleared `StopWhenFiredTime = 0`; switched `yetiiceblast` / `dashpunch` to `fltSingleFire`; stripped blocking/empty-ID `SpecialModeWeaponComponentData`; added `BlastDamage = 25` to `impulsegrenade_weapon`; and excluded `u_energyshield`, `u_energyshieldmood`, `u_basicburrow`, and `u_sprintburrow` from Imitater's swappable pools.

---

## Verification Snapshot (`v1.0.6`, Offline)

The included `VerifyPlayableAi` tool verifies the built `v1.0.6` project offline:
- **EBX round-trip validation:** `460/460` passed (`0` failures; `1,046` project EBX, `61` RES, `216` bundled CSB chunks, `469` `us_loc` strings).
- **GW2 audit:** `passed = true`, `0` errors, `0` style notes, `2` expected team-length warnings (`plants 12 -> 27`, `zombies 12 -> 28`).
- **References, Chunks & NetworkRegistry:** `0` bad `DataContainerAsset` refs, `0` missing external refs, `0` dangling internal refs, `0` `Guid.Empty` refs, `0` legacy `peashooterinput` refs, `0` global startup `venicesoldierinput*` assets in project, `0` global zero-bundle chunks added to sub-bundles (`216` total); `CSB NR` (`17,382`) & `WSB NR` (`2,566`) strictly big-endian sorted with `0` duplicates.
- **Soldiers (32):** `0` aiming, health, NR, camera, input, `ForbiddenForHuman`, `CharacterPhysicsBodyData` mismatch, missing `PVZCharacterCustomPhysicsMotionComponentData`, or mass/ground-distance failures.
- **Kits (32) & Imitater:** `0` null `VisualTable`, `0` empty `WeaponVisualTable`, `0` shared `AddonVisualTable`, `0` body/costume overlaps, `0` missing `Slot0` variant pairs, `0` unlocks outside `characterssharedbundleasset`; Imitater verified at `62` Plant primaries (`0` Zombie primaries) and `0` forbidden abilities (including `u_energyshield*` and `u_*burrow`).
- **Jumps (9), Polymorphs (4), & Fixed Abilities (51 checked):** All pass (`0` failures), including `BuffApplicatorComponentData` ordering before `EntityData`, `SpawnDelay = 0`, `ApplyOnCollision = ApplyOnShockwave = true`, `CancelInput = null`, `DispellBuffRestrictorData`, localized `tpl_imitator_*` names, all 16 polymorph loadout weapons in CSB/WSB/CSB NR/WSB NR, target soldiers + cloned physics in WSB, all `8` copied WSB `MeshVariationDatabase` entries, `SyncWarp = true` + `TimedBuffStateControllerData` on all 5 warps, Super Goatify pointing at `weapons/goatpsychedelic_weapon_bpb`, all 6 boss summons with `ManagedByWaveSpawner = false` + `TimeToLive = 45`, `capetwirlchili_weapon` `Team2`, `pumpkinsquash_firebreath_trapezoid`, unrooted AI lasers, `hypnoleech` / `hypnotether` flags & `26m` range, sphere melee reach, `fltSingleFire` on `dashpunch_weapon`, `StopWhenFiredTime = 0` on `energyball_weapon`, and cleared stale `KillOnMelee*` flags.
- **Packaging & apply:** `both` export (`1,330` resources, `463` data blocks, `0` warnings); `PlayableAI.v5.fbmod` (`5,742,533` bytes) and `PlayableAI.v6.fbmod` (`5,748,624` bytes) both pass `mod_inspect` (`valid = true`, `507` CAS blocks, `1` uncompressed fallback, `0` bad CAS blocks, `0` SHA-1 mismatches); `ApplyMods` succeeds on `.v5.fbmod` into a disposable `ModData` directory.

*(Note: `v1.0.6`'s fixes are verified offline and should be verified live in-game on Cypress after applying the identical `PlayableAI.v5.fbmod` to both server and client.)*

---

## Further Reading

- [docs/GW2_MODDING_RULES.md](../../docs/GW2_MODDING_RULES.md) — Complete rulebook & §9 Frostbite/GW2 engine invariants.
- [docs/GW2_ASSET_CATALOG.md](../../docs/GW2_ASSET_CATALOG.md) — Verified GW2 superbundles, folders, fonts, and real asset paths.
- [docs/AI_TOOLS_REFERENCE.md](../../docs/AI_TOOLS_REFERENCE.md) — Reference for all 74 MCP/CLI/batch/bridge tools.
- [AGENTS.md](../../AGENTS.md) — Agent workflow and repository conventions.
