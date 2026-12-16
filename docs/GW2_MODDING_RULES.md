# Plants vs. Zombies: Garden Warfare 2 — AI Modding Rules & Style Guide

> **Mandatory for every AI agent building GW2 mods in this repository.**
> Every asset path, font, UI system, and technical detail below is verified against the real PC install of *Plants vs. Zombies: Garden Warfare 2* (`GW2.Main_Win64_Retail`). See [GW2_ASSET_CATALOG.md](GW2_ASSET_CATALOG.md) for the full generated inventory and [AI_TOOLS_REFERENCE.md](AI_TOOLS_REFERENCE.md) for tool documentation.

---

## 1. The Golden Rule: Reuse First, Duplicate Second, Invent Last

1. **Always search vanilla assets first.** GW2 already ships **28,824 textures**, **10,172 UI assets** (`ui/assets/`), **1,053 `UIWidgetBlueprint`s**, **59 Scaleform `SwfMovie`s**, **12,385 `PVZVisualUnlockAsset`s**, **11,449 `ObjectVariation`s**, **11,301 `ScalableEmitterDocument` VFX**, **5,547 `SoundWaveAsset`s**, **1,089 `LogicPrefabBlueprint`s**, and **808 `BuffData`s**.
2. **Never import a brand-new image without checking vanilla equivalents first:**
   - Call `gw2_find_reusable_ui` (and `search_ebx` / `search_res`) across `textures`, `icons`, `mappings`, `widgets`, `screens`, `character_icons`, and `mode_art`.
   - Call `texture_export` to `.png` and **visually inspect** candidate vanilla textures when choosing panels, icons, cards, or frames.
3. **Follow the strict hierarchy:**
   - **Tier 1 (Best):** Reference the existing vanilla asset directly (textures, `UITextureMappingAsset`, `UIElementFillData`, `UIElementFontStyle`, `UIElementFontEffect`, `UIWidgetBlueprint`, `SoundWaveAsset`, `ScalableEmitterDocument`, `BuffData`, `LogicPrefabBlueprint`).
   - **Tier 2 (Preferred for variations):** Duplicate an existing vanilla asset via `ebx_duplicate` and tweak **tint colors, scale, transform/rotation, material parameters (`ObjectVariation`), `UITextureMappingAsset` UV slices, stats, or layered vanilla sub-widgets** — reusing the underlying vanilla texture/mesh/chunk without importing new images.
   - **Tier 3 (Composite):** Combine multiple existing vanilla GW2 textures/icons (e.g., a vanilla character icon + vanilla elemental badge/sticker frame) before drawing anything from scratch.
   - **Tier 4 (Last Resort):** Only if a completely distinct visual cannot be expressed by Tiers 1–3, create a new texture that strictly obeys Section 2 below, **match the exact template dimensions/BCn pixel format/mipmap settings**, and document *why* no vanilla asset fit in `project_set_details` (`notes`).
4. **Never leave unused/orphan imports.** Every added texture, RES, or chunk must actually be referenced by your mod's EBX assets.

---

## 2. Authentic GW2 Visual & Art Direction

When styling **anything** (UI, HUD elements, character variants, cards, icons, decals, VFX tints, or lighting), it must look indistinguishable from content shipped by PopCap Vancouver in GW2:

### 2.1 Color Palettes
- **Plants (Organic, Sun-Drenched, Vibrant):**
  - Hero leaf greens, fresh lime highlights, warm sunflower yellows, rich terracotta/pottery oranges, sky/cerulean blues, berry/rose magentas, earthy wooden browns.
  - Warm cream/parchment highlights (`basicpaleyellow`, `basicbrightyellow`, `basicwhitelighthardshadowplants`).
- **Zombies (Z-Tech, Industrial Comic, Spooky-Playful):**
  - Iconic **Z-Tech royal purple** & deep plum (`genericfillsolidpurple`, `basicdrkpurple_whitestroke_noshadow`, `basicwhite_purplestroke_noshadow`), radioactive/toxic slime lime-green, caution-stripe amber/yellow, brushed slate steel/gunmetal, hazard orange, comic cyan glow (`basicwhitelighthardshadowzombies`).
- **Gnomes / Infinity Time (Mystical-Retro Arcade):**
  - Golden coin yellow, deep navy, bright magenta, cyan, crisp white (`ui/style/hud/gnomeos*` fills and `ui/style/hud/gnomefillbacker`).
- **Neutral / Stickerbook / UI Chrome:**
  - Warm off-whites, sky blues (`hilightskybluefill`, `hilightseabluefill`, `bentoblue`), chunky dark outlines (`#1A1026`–`#241B2F`), hard comic drop shadows (`basicwhitedarkhardshadow`, `brightyellow_darkstroke_hardshadow_effect1`), gold accents for coins/stars/legendaries (`coinmessagetexteffect`).

### 2.2 Shapes, Framing & Motifs
- **Chunky, tactile, playful silhouette:** Thick dark outlines, bold bevels, rounded/trapezoidal comic panels, slight jaunty tilts/skew (`1°–4°`), layered stickers, pinned notes, postal stamps (`ui/assets/hub/questboardstamps`), halftone/sunburst rays, taped paper, scalloped or notched wooden/metal borders.
- **Faction-matched framing:**
  - Plant UI feels handcrafted: Crazy Dave's garden wood, leaf sprigs, cardboard, tape, stitched badges, sunny stickers.
  - Zombie UI feels like Dr. Zomboss's goofy mad-science: riveted Z-Tech purple plates, chunky bolts, hazard chevrons, chunky glowing bulbs/tubes, crooked CRT screens.
  - Shared/Backyard UI uses the **Stickerbook / trading-card / Backyard bulletin board** motif (`ui/assets/stickerbook/`, `ui/assets/cards/`, `ui/assets/packs/`, `ui/assets/hub/`).
- **Hard comic readability:** Big bold text with thick dark strokes and hard offset drop shadows so HUD elements stay readable against bright lawn explosions and dark Zomburbia streets alike.

### 2.3 Typography (Use ONLY Existing GW2 Fonts)
GW2 includes **5 TTF fonts** (`UITtfFontFile` RES). **Never** introduce generic modern fonts (Inter, Roboto, Arial, Segoe UI, Helvetica, Montserrat, etc.). Reuse existing `UIElementFontStyle` (`ui/font/styles/`) and `UIElementFontEffect` (`ui/font/effect/`) assets referencing:
1. `ui/font/charset/cafeteria-bold_proper` — **Primary workhorse** (condensed playful comic display & HUD labels, timers, menus, `cafeteria20pt`–`cafeteria150pt`, `ammocount68pt`).
2. `ui/font/charset/briannetod` — **Iconic PvZ classic playful script/title font** (big titles, Plant-flavored headers, whimsical stamps, `briannetod28pt`, `briannetod34pt`).
3. `ui/font/charset/dwarventodcraft` — **Chunky whimsical decorative PvZ display font** (titles, badges, banners, mode/card headings).
4. `ui/font/charset/monsterfonts-houseofterror` — **Spooky-comic Zombie/Z-Tech accent font** (Zombie headers, Boss Hunt, dramatic callouts, Halloween/spooky themes).
5. `ui/font/ascender_uni_210` — **Unicode/fallback & dense body text** when glyph coverage is required (e.g., CJK/extended locales).

### 2.4 Explicit Visual Anti-Patterns (FORBIDDEN)
- **NO** flat dark-mode corporate/SaaS UI (no `#0f172a` Tailwind cards, no 1px hairline gray borders, no frosted glassmorphism blur).
- **NO** generic "AI neon cyberpunk" (no pitch-black backgrounds with glowing thin cyan/magenta grids — unless specifically mimicking GW2's bright chunky `gnomeos*` arcade palette).
- **NO** minimalist wireframe/Material/Lucide-style thin-stroke icons — GW2 icons are thick, painterly/cel-shaded, colorful, and slightly cartoon-chunky.
- **NO** tiny unstroked low-contrast body text floating directly over 3D gameplay.
- **NO** harsh photorealistic stock photos or grimdark military/gritty realism (even Foot Soldier's tactical gear is chunky, colorful, and goofy).
- **NO** unstyled debug boxes (avoid shipping raw `placeholderwidgetbackerfillstyle` or `ui/screens/debug/*` skins without re-skinning with real GW2 9-slice/texture mappings).

---

## 3. UI & New Systems Rules

Whenever you must build a **new gameplay system or new UI** (a custom tracker, shop screen, quest popup, meter, modifier selector, minigame HUD, etc.):

1. **Reuse existing UI prefabs & screens first.** Start by calling `gw2_find_reusable_ui` and inspecting/duplicating the closest vanilla `UIWidgetBlueprint` (e.g., `ui/assets/screens/questpopup/questpopuppanel`, `ui/screens/chestreward/chestrewardscreen`, `ui/screens/cardshop/cardshopvariant`, `ui/screens/coop/cooplobbyoptions`, `ui/screens/bosshunt/bosshuntlobby`, `ui/widget/*`).
2. **Compose exclusively from vanilla 9-slice panels, buttons, lists, bars, and icon sheets:**
   - Tabbed panels & global chrome: `ui/assets/globalui/panels/globaluitabbedpaneltextures`, `ui/assets/buttons/buttonstexturemapping`, `ui/assets/list/listtexturemapping`, `ui/assets/backers/eor/eortexturemappings`.
   - 9-slice fills & styles: `ui/style/customization/weaponupgradeinfoslice9fill`, `ui/style/hud/consumablespawn/consumablespawnbacker9slicefillstyle`, `ui/style/hud/minigame/lighthouse9slicefillstyle`, `ui/style/hud/gnomefillbacker`, `ui/style/hud/gnomeos*`.
   - Cards, stickers & packs: `ui/assets/cards/cardstexturemapping` (573 assets in `ui/assets/cards/`), `ui/assets/stickerbook/` (727 assets), `ui/assets/packs/` (265 assets).
   - HUD & ability meters/icons: `ui/assets/hud/hudtexturemapping`, `ui/assets/hud/abilities/abilitiestexturemapping`, `ui/assets/hud/xp_meter/xpmetertextures`, `ui/assets/hud/rewards/rewardicons`, `ui/assets/hud/objectivemsg/speechbubbletexturemapping`, `ui/assets/hud/worldicons/objecttagtexturemapping`, `ui/assets/hud/minigames/hudminigametextures`.
   - Popups & stamps: `ui/assets/hub/questboardstamps`, `ui/assets/hub/questcomplete/questcompletetextures`, `ui/assets/hub/progressionpopuptextures`.
   - Boss/mode icons: `ui/assets/bossheads/` (26 assets), `ui/assets/modesplaylists/` (18 banners, `800×452`), `ui/assets/playlistselection/playliststexturemapping`, `ui/assets/charactericons/` (121 icons).
3. **Inspect how vanilla handles similar meters/mechanics:**
   - Legendary/rage meter, XP bar, overheat bar, capture ring, boss health bar, gnome/taco counter, slot-machine (`slotsdebugscreen` / Ops), quest tracker, timer (`communityportal_clock`, `hub_timetrialflasher`), wheel/dial (`gnomecypherwheelcontrol`), speech bubbles (`speechbubbletexturemapping`). Reuse those exact widget structures and `SwfMovie` assets where applicable!
4. **Reuse vanilla UI audio:** Every button hover, click, confirm, cancel, popup open, unlock stamp, coin chime, and warning must trigger existing GW2 `SoundWaveAsset`/`SoundPatchAsset` cues (search `sound` + `ui`).
5. **Wire logic with existing Frostbite schematic systems:**
   - Build new logic inside `LogicPrefabBlueprint` / `SpatialPrefabBlueprint` / `UIWidgetBlueprint` using standard Frostbite entity data (`PropertyConnection`, `EventConnection`, `LinkConnection` via `ebx_connection_add`), `SchematicChannelAsset` (267 vanilla channels in `gameplay/channel/`, `gameplay/gamemodes/gamemodechannels/`, `ui/channel/`), `BuffData`, `UnlockAsset`, and `PVZSaveUIntAsset` (for persistent counters where appropriate).
   - Do **not** invent custom engine-level C++ types — the game executable can only instantiate types that already exist in GW2 (verify every type with `get_type_info`).
6. **All player-facing text MUST go through `UITextDatabase`:**
   - Use `strings_set` (default `localization/us_loc`) with clearly namespaced uppercase IDs: `ID_M_MOD_<MODNAME>_<KEY>` (e.g., `ID_M_MOD_FROSTPEA_TITLE`, `ID_M_MOD_FROSTPEA_DESC`).
   - GW2 hashes localized IDs with **case-sensitive** `h = 0xFFFFFFFF; h = h * 33 + (byte)c` (verify with `hash_string`; `ID_M_SPAWN_PEA_TITL` -> `0E1CC6D1` = `"Peashooter"`).
   - **Never** hardcode raw English sentences into `Sid` fields or edit the binary chunk without letting `project_build_mod` update `BinaryChunkSize`.
   - Write in **GW2's playful, punny, upbeat voice** (think Crazy Dave's wacky garden enthusiasm, Dr. Zomboss's pompous mustache-twirling villainy, and goofy plant/zombie wordplay — concise, punchy, family-friendly).

---

## 4. Making New Characters & Variants

### 4.1 Real Verified GW2 Character Asset Chain
Use `gw2_inspect_character` before touching any character. For example, **Peashooter** (`gameplay/kits/plant_peashooter`, `PVZCharacterCustomizationAsset`, `labelSid: ID_M_SPAWN_PEA_TITL`, `uiKitIconName: UI/Assets/CharacterIcons/Class_Plants_Peashooter`):
- **Kit (`PVZCharacterCustomizationAsset`, 24 total):**
  - Core Plants: `gameplay/kits/plant_peashooter`, `plant_sunflower`, `plant_chomper`, `plant_cactus`, `plant_citron`, `plant_rose`, `plant_assaultcorn`, `plant_torchwood` (plus special: `plant_chomperdelivery`, `plant_junkasaurus`, `plant_junkasaurus_cvd`, `plant_lasergoat_green`).
  - Core Zombies: `gameplay/kits/zombie_swat` (Foot Soldier), `zombie_engineer`, `zombie_scientist`, `zombie_allstar`, `zombie_imp`, `zombie_superhero` (Super Brainz), `zombie_pirate` (Captain Deadbeard), `zombie_hovergoat` (plus special: `zombie_gigagargantuar`, `zombie_zombosscat`, `zombie_zombosscat_cvd`, `zombie_lasergoat_purple`).
- **Character Blueprint (`PVZCharacterBlueprint`):** e.g., `gameplay/soldiers/human/mpplant_peashooter` (123 total, including AI/turrets under `gameplay/soldiers/ai/`).
- **Character Customization Data (`CustomizePVZCharacterData`, 549 total):** defines unlocked variants, weapon slots, and customization slots (e.g., `gameplay/kits/plant_cactus_customization`).
- **Weapon Unlock -> Bundle -> Blueprint -> Projectile:**
  - `PVZCharacterWeaponUnlockAsset` (e.g., `gameplay/weapons/peashooter/primary/rockpea/u_rockpea`, `u_toxicpea`, `u_silencerpea`)
  - `PVZCharacterWeaponBlueprintBundle` & `PVZCharacterWeaponBlueprint` (668 each)
  - `ProjectileBlueprint` (430 total)
- **Visuals & Materials:**
  - `PVZVisualUnlockAsset` (e.g., `characters/plants/playable/peashooter/body/peashooter_body_defaultpea_unlockasset`, `head/peashooter_head_commandopea_unlockasset`, `headprop/peashooter_headprop_icepea_unlockasset`)
  - `PVZAttachmentUnlockAsset` & `OverrideVisualUnlockAsset` (tattoos, reactive accessories)
  - `ObjectVariation` (11,449 total) — **strongly prefer cloning an `ObjectVariation` and tuning shader/color/tint parameters or mixing existing meshes/accessories** rather than importing new textures or meshes!
  - `MeshVariationDatabase` — register any new mesh + `VariationAssetNameHash` pair via `mesh_variation_add` so materials don't render invisible/untextured.
- **Customization Categories:** `ID_M_CUST_CATEGORY_DEFAULT`, `ID_M_CUST_CATEGORY_HEADPROPS`, `ID_M_CUST_CATEGORY_FACEPROPS`, `ID_M_CUST_CATEGORY_ARMS`, `ID_M_CUST_CATEGORY_TATTOOS`.

### 4.2 Design & Style Rules for Characters/Variants
1. **Prefer variants/subclasses over broken scratch rigs.** Clone an existing playable class (or an existing special/AI/boss `PVZCharacterBlueprint` like `aiplant_squash` or `zombie_gigagargantuar`) so animations, hitboxes, physics (`CharacterPhysicsData`), movement (`PVZMoverTune`), and camera work reliably.
2. **Preserve silhouette & class readability.** A player must recognize the base class and faction (Plant vs. Zombie) from across the map — keep the core posture, hitbox scale, and faction color cues intact.
3. **Kit-bash with vanilla pieces.** GW2 already has **12,385** `PVZVisualUnlockAsset` parts, hats, glasses, beards, weapons, and tattoos! Build new character identities by combining existing head/body/arm/prop assets + distinct `ObjectVariation` tints + elemental VFX/particles (fire, ice, toxic, electric, armored/jade, shadow, party/legendary).
4. **Follow GW2 variant gimmick conventions:**
   - Every great GW2 variant has **one clear twist + one clear trade-off** (e.g., Fire = DoT, slightly lower direct impact; Ice = chill/freeze; Toxic = aura + poison; Electric = chain arc; Armored = +25–50 HP, slower move speed; Charge = tap vs. hold tiers; Burst = 3-round volley; Legendary = streak meter granting temporary speed/damage boost + music/VFX).
   - Never make a variant a strict "+500% damage, 9999 HP" joke unless the user explicitly asked for an OP/cheat mod.
5. **Reuse animations, SFX, VFX & icons:** Match the variant's element/theme with existing `ScalableEmitterDocument`, `BuffData`, `SoundWaveAsset`, and a reused/composited `ui/assets/charactericons/` or `ui/assets/stickerbook/` portrait.
6. **Bundle properly:** New variant weapon blueprints usually live in their own `PVZCharacterWeaponBlueprintBundle` or shared bundle — run `bundle_add_asset_with_deps` and check `NetworkRegistryAsset` if adding networked entities.

---

## 5. Making New Game Modes

### 5.1 Real Verified GW2 Mode Architecture
Inspect existing modes with `gw2_inspect_mode` and browse:
- `gameplay/gamemodes/gamemodeconfig`
- `gameplay/gamemodes/gamemodeprefabs/` (core reusable mode prefabs, e.g. `bosshunt/`, `coop/`, `gnomebomb/`, `rush/`, `herb/`, etc.)
- `gameplay/gamemodes/gamemodelogic/`, `gamemodesetups/`, `gamemodechannels/`
- `gameplay/gamemodes/audiosetups/`, `camerasetups/`, `capturepointsetups/`, `customizationsetups/`, `playersetups/`, `settingssetups/`, `spawnersetups/`, `teamsetups/`, `uisetups/`, `helper_prefabs/`
- `LevelDescriptionAsset` (e.g., `levels/level_fe_hub/.../description`, `levels/level_coop_egypt/.../description`, `levels/level_rush_themepark/.../description`, `levels/level_herb_zomburbia/.../description`, `levels/level_hub_tacobandits/.../description`, `levels/level_endless_timevoid/.../description`)
- `WaveSpawnType` (578 assets under `gameplay/ai/coop/wavespawntypes/`) and `AISpawnData` (798 assets)
- Existing `800×452` playlist banners (`ui/assets/modesplaylists/`): `modeplaylist_teamvanquish`, `modeplaylist_gardensandgraveyards`, `modeplaylist_herbalassault`, `modeplaylist_gng_herb_mix`, `modeplaylist_vanquishconfirmed`, `modeplaylist_suburbination`, `modeplaylist_gnomebomb`, `modeplaylist_gardenops`, `modeplaylist_graveyardops`, `modeplaylist_endlessopsplant`, `modeplaylist_endlessopszombie`, `modeplaylist_fourbosshunt`, `modeplaylist_capturethetaco`, `modeplaylist_soilsurvivors`, `modeplaylist_mixedmode`, `modeplaylist_supermixmode`, `modeplaylist_welcomemat`, `modeplaylist_zombieteam`.

### 5.2 Design & Style Rules for Game Modes
1. **Start from the closest vanilla mode prefab & `LevelDescriptionAsset`.** Clone/remix `Team Vanquish`, `Vanquish Confirmed`, `Suburbination`, `Gnome Bomb`, `Gardens & Graveyards` (`rush`), `Herbal Assault` (`herb`), `Garden/Graveyard Ops` (`coop`), `Boss Hunt`, `Capture the Taco`, `Soil Survivors`, or `Backyard Battleground` (`level_fe_hub`) — do not wire win/loss/spawn/camera/scoreboard from zero.
2. **Reuse existing `uisetups/`, HUD widgets, and announcer audio.** Hook your objective progress into existing capture bars, objective waypoints (`PVZAnimatedWaypointData`, `objecttagtexturemapping`), speech-bubble banners (`speechbubbletexturemapping`), and Crazy Dave / Dr. Zomboss / announcer `SoundWaveAsset` cues (`audiosetups/`).
3. **Reuse existing playlist & selection UI art.** Pick the closest `ui/assets/modesplaylists/modeplaylist_*` banner (or composite/tint it) and `ui/assets/playlistselection/playliststexturemapping` frame so the Mystery Portal / Multiplayer Portal / Solo Play menu stays 100% cohesive.
4. **Ensure Solo / Offline Play compatibility.** Make sure the mode can be launched and completed in **Solo Play / Private Play / Backyard Battleground** (`uicoopsoloplayscreen`, `uibosshuntsoloplayscreen`, AI `PVZCharacterSpawnTemplateData`, `teamsetups/`) without requiring live matchmaking servers or 24 human players.
5. **Respect bundle & streaming budgets.** When loading a mode on a map (e.g., putting Boss Hunt gnomes or Taco Bandits props on a `level_coop_*` map), use `bundle_add_asset_with_deps` (with `--dry-run` first!) and avoid blindly stuffing hundreds of megabytes of unrelated character bundles into one `SubWorldData`.

---

## 6. Making Anything Else New

- **Weapons & Abilities:** Clone an existing `PVZCharacterWeaponUnlockAsset` + `PVZCharacterWeaponBlueprint` + `ProjectileBlueprint` (and `PVZShieldUnlockAsset` / `PVZBonusHealthAttachmentUnlockAsset` / `PVZCharacterRollingData` where relevant). Reuse `ui/assets/hud/abilities/abilitiestexturemapping` icons and `abilitiescustomizationui` descriptions.
- **Upgrades:** Clone existing upgrade assets (e.g., `DamageWeaponUpgradeUnlockAsset`, speed/reload/ammo/health upgrades) and keep `customizationweaponupgrades` UI icons reused.
- **Potted Plants, Spawnable Bots, Weeds & Browncoats:** Clone `PVZCharacterSpawnTemplateData`, `gameplay/soldiers/ai/aiplant_turret_*`, and `AICharacterSetUnlockAsset`. Reuse `aispawnmenutextures` and `aispawnthumbnailtextures`.
- **AI, Bosses & Waves:** Reuse `BehaviorTreeData` (347), `AISpawnData` (798), `WaveSpawnType` (578), and `BuffData` (808) for scaling, speed, shields, aggro, and enrage phases.
- **Customizations / Cosmetics:** Clone `PVZVisualUnlockAsset`, `PVZAttachmentUnlockAsset`, or `OverrideVisualUnlockAsset`, pair with an `ObjectVariation`, and reuse `ui/assets/customize/` (7,544 icons!) and `customizationtexturemapping`.
- **Maps, Level Layers & Backyard Events:** Add or edit `SubWorldData` / `WorldPartData` / `SpatialPrefabBlueprint` / `VisualEnvironmentBlueprint` layers inside an existing level (e.g., `level_fe_hub`) using existing `RigidMeshAsset` / `ObjectBlueprint` props and `EffectBlueprint` VFX — never copy huge terrain or Enlighten databases unnecessarily.
- **Quests & Challenges:** Reuse `ui/assets/screens/questpopup/*`, `questboardstamps`, `questcompletetextures`, and `LogicPrefabBlueprint` counters.
- **Audio:** Reuse/remix existing `SoundWaveAsset` (5,547) and `SoundPatchConfigurationAsset` (4,405) (pitch, gain, filter, randomization, looping). Inspect audio chunks with `sound_info`.
- **InitFs Configs & Lua:** Use `initfs_list` / `initfs_read` / `initfs_set` for minimal, targeted edits to `initfs_Win32` scripts/configs.

---

## 7. Technical Safety & Anti-Cheat Rules

1. **Always use lowercase, namespaced paths for new EBX/RES assets** (e.g., `mods/<mod_id>/weapons/u_frost_pea`), matching Frostbite's lowercase path conventions.
2. **Never reuse a vanilla GUID, `ResRid`, or `ChunkId` on a newly added asset.** Always use `ebx_duplicate` or `ebx_create` (which generate fresh deterministic/random GUIDs and rewire internal/external pointers automatically).
3. **Keep linked references in sync:**
   - `TextureAsset` EBX `Resource` <-> `Texture` RES `ResRid` <-> 132-byte header `ChunkId`, `ChunkSize`, `MipSizes`, `AssetNameHash` (`Utils.HashString(lowerName, true)`).
   - `UITextDatabase` EBX `BinaryChunk` <-> `BinaryChunkSize` (auto-updated by `project_build_mod` when using `strings_set`).
   - `ObjectVariation` <-> `MeshVariationDatabase` (use `mesh_variation_add`).
4. **Never leave newly added EBX/RES/Chunks unassigned to bundles.** Every added asset must belong to at least one bundle that the game actually loads when it is needed (use `bundle_add_asset_with_deps`).
5. **Respect Undo & Validation:** Use `ebx_patch` (which validates binary round-trip before saving; use `dryRun: true` for risky edits), `project_validate`, `project_diff`, and `project_undo` if a step goes wrong.
6. **Always run `gw2_audit_mod` before `project_build_mod`.** Fix all `error` findings and review/justify every `warning` (especially any newly imported texture or missing `MeshVariationDatabase` reference).
7. **Export the right `.fbmod` format:**
   - `v6` for Frosty Toolsuite 2.0 (`FrostyCli mod` / `mod_apply`).
   - `v5` for **Frosty Mod Manager 1.0.6.x**.
   - `both` when distributing to cover both.
8. **NEVER modify the base game folder or touch `EAAntiCheat` (EA Javelin):**
   - Treat `C:\Program Files (x86)\Steam\steamapps\common\PVZGW2` strictly as **read-only**.
   - Never inject into, dump memory from, patch, disable, rename, or bypass `EAAntiCheat` or a protected game process. GW2's EBX v2 headers are unstripped, so this toolset works completely offline from disk archives.
   - Only emit `ModData` into a separate output directory (`mod_apply --mod-data-dir ...`), and make mods intended strictly for **offline / solo / private play** — never build multiplayer cheats or unfair online-play exploits.

---

## 8. Mandatory Pre-Build Checklist for AIs

Before calling `project_build_mod` or declaring a mod finished, confirm every box:

- [ ] Searched vanilla assets (`gw2_find_reusable_ui`, `search_ebx`) and reused existing images/widgets/fonts/systems everywhere possible.
- [ ] Visually inspected (or verified via `texture_info` + `texture_export` PNG) any reused or imported UI image.
- [ ] Every newly imported texture (if any) is strictly necessary, matches GW2's chunky comic PopCap art style (no dark corporate SaaS / thin wireframe / generic neon), matches BCn format & dimensions, and is justified in `project.json` `metadata.notes`.
- [ ] All UI text uses GW2's existing fonts (`cafeteria-bold_proper`, `briannetod`, `dwarventodcraft`, `monsterfonts-houseofterror`, `ascender_uni_210`) via existing `UIElementFontStyle`/`UIElementFontEffect`.
- [ ] All player-facing strings are added via `strings_set` with `ID_M_MOD_...` keys in playful GW2 tone (no hardcoded text in `Sid` fields).
- [ ] All new EBX/RES/Chunks have unique lowercase paths, unique GUIDs/ResRids/ChunkIds, and valid bundle memberships (`bundle_add_asset_with_deps`, without adding global superbundle-only chunks to sub-bundles).
- [ ] Every cross-bundled `TextureAsset` EBX has its matching `Texture` RES in the same bundle (e.g., `win32/_pvz/ui/flow/bundle/uidefaultstaticbundle` for booth/class icons), and `WeaponSlot_0` `UIWeaponDescription` entries have non-empty `TexturePath`.
- [ ] For new playable characters/classes: cloned into `mods/<mod>/kits/...` (not mutating a multi-bundle vanilla boss kit), all `SoldierCustomization` `IsSelectable = true` kits are contiguous starting at index `0` (`[0..N-1]`) without changing the vanilla 12-slot length, all weapon/visual unlocks live in `characterssharedbundleasset`, each `WeaponVisualPair` has its own `AddonVisualTable`, `GestureSlots` are 0-based contiguous, and added kits/soldiers/`PVZCharacterEntityData`/weapons are registered in big-endian-sorted `characterssharedbundleasset_networkregistry_win32` (excluding `SpecialModeComponentData` and `CharacterPhysicsData`).
- [ ] Any new mesh/variation pair is registered in the relevant `MeshVariationDatabase`.
- [ ] `Details.Title` uses only safe alphanumeric/underscore/hyphen characters (no spaces or `+`).
- [ ] `project_validate` passes with `valid: true`.
- [ ] `gw2_audit_mod` passes with zero unresolved errors and all warnings addressed.
- [ ] Built `.fbmod` and verified `mod_inspect` reports `verification.valid: true` (`badCasBlocks: 0`, `sha1Mismatches: 0`). For private servers (e.g., Cypress), apply the identical `.fbmod` build to both server and client.

---

## 9. Verified Frostbite / GW2 Engine Invariants & Post-Mortem Lessons

Every invariant below was discovered and verified directly against real GW2 binaries, archives, Frosty Mod Manager 1.0.6.x `ModData`, and live Cypress dedicated server + client testing (and is now enforced in code where noted).

### 9.1 CAS Block Compression (`FrostySdk/IO/Cas.cs`)
- GW2 uses a fixed CAS block scratch buffer (`ProfilesLibrary.MaxBufferSize = 0x10000` / 64 KB).
- Any block that does **not** shrink under compression (`compressedSize <= 0`, `compressedSize >= decompressedSize`, or `compressedSize >= MaxBufferSize`) **must** be emitted uncompressed with `CompressionType.None` (`0x00`), magic nibble `7`, and `rawBufferSize == decompressedSize` (e.g., `00 01 00 00 00 71 00 00` for a 64 KB block, matching vanilla `loc/en.sb`).
- High-entropy payloads routinely expand under LZ4: random-looking GUID tables (`NetworkRegistryAsset`) and `(hash, offset)` tables (`UITextDatabase` `us_loc`). Shipping even a single oversized LZ4 block causes **server `0xC0000005` crashes** (e.g., `NetworkRegistry` `blk[9]` `32045 >= 31920`) or a **solid black screen at client startup** (e.g., `us_loc` `blk[0]` `65556 >= 65536`, `blk[1]` `65643 >= 65536`).
- **Automated guard:** `Cas.CompressData` falls back to `CompressionType.None`, `ModBuilderService.BuildMod` runs `Cas.ValidateCompressedBlocks` on every compressed EBX/RES/Chunk (aborting on failure), and `mod_inspect` returns `verification.badCasBlocks` and `verification.sha1Mismatches`.

### 9.2 `.fbmod` v5 Format (`FrostyMod.SaveV5`) & Mod Metadata
- **Profile name encoding:** Frosty Mod Manager 1.0.6.x reads `ProfileName` as a 7-bit length-prefixed UTF-8 string **without** a trailing NUL (`21` bytes for `GW2.Main_Win64_Retail`).
- **Data header stride:** `.fbmod` v5 uses 16-byte `(int64 offset, int64 size)` entries at `dataOffset`; `.fbmod` v6 uses 12-byte `(int64 offset, int32 size)` entries.
- **Mod title:** Keep `Details.Title` to `[A-Za-z0-9._-]+` (avoid spaces and `+`) for safest FMM 1.0.6.x handling. (`gw2_audit_mod` warns otherwise.)

### 9.3 EBX v2 Serialization & Pointers
- `DynamicEbxDocument.ToBytes` must zero-pad every serialized instance up to `TypeDescriptor.Size` and write a trailing `0` byte before `Pad(16)` after `dataBlock`.
- `EbxEditorService.BuildPointerFromArgs` throws when a target cannot be resolved (never silently writes `null`). `project_validate` rejects `Guid.Empty` in external pointers.
- **Offline header layout (EBX v2):** `importCount` is a `uint32` at `0x0C`, `PartitionGuid` is 16 bytes at `0x28`, and external `(PartitionGuid, InstanceGuid)` import pairs begin at `0x40` (32 bytes each, after the `0x38` boxed-values fields).

### 9.4 Localized Strings (`UITextDatabase`)
- Binary chunk format: magic `0x00039000`, `dataSize = totalSize - 8`, `dataOffset = 28`, 16-byte tag `"Global\0..."`, `(uint32 hash, uint32 relOffset)` pairs sorted strictly ascending by **unsigned** `uint32` hash, and null-terminated string pool.
- Total chunk length **must be 4-byte aligned** (enforced by `LocalizedStringCodec.Serialize` and checked in `ModBuilderService.BuildMod`), and the `UITextDatabase` EBX's `BinaryChunkSize` must match the compiled chunk size exactly (auto-updated by `project_build_mod` when using `strings_set`).

### 9.5 `PVZTeamData.SoldierCustomization` (Playable Class Slots)
- **Keep the vanilla 12-slot length** on `gameplay/teams/plants` and `gameplay/teams/zombies` (expanding `12 -> 13` breaks GW2's team table).
- **Keep all `IsSelectable = true` kits contiguous starting at index `0` (`[0..N-1]`).** Vanilla places the 8 playable classes at `[0..7]` and 4 `IsSelectable = false` kits at `[8..11]`. GW2's character select booth indexes `SoldierCustomization` contiguously from `0` for selectable classes — placing a new kit after an unselectable kit (e.g., at `[10]` with `gameplay/kits/zombie_zombosscat` still at `[8]`) causes the 9th class to open `zombie_zombosscat` (4 blank black variant squares from empty `TexturePath`, `ID_M_CHAR_NAME_ZOMBOSSCAT`, and `Disconnect: Invalid loadout (KickedOut)` when selected).
- On Zombies, vanilla stores a duplicate `gameplay/kits/zombie_zombosscat_cvd` at both `[9]` and `[10]`. Put a 9th playable Zombie kit at `[8]` and move `zombie_zombosscat` to `[10]`, leaving `[9]` (`zombie_zombosscat_cvd`) and `[11]` (`zombie_lasergoat_purple`) untouched.
- **Expanded rosters (`> 8` selectable classes):** `customizationsetup_plantscamerasetup` and `customizationsetup_zombiescamerasetup` call `ReleaseControl` on all 16 booth cameras before invoking `gameplay/gamemodes/customizationsetups/customizationcharacterswitch`, whose `SelectEventEntityData.Events` only defines indices `0..7`. Append events for every added `ClassIndex >= 8` (routing each to an existing `InterfaceDescriptorData` output event such as `Torchwood`/`Peashooter` or `SuperHero`/`Soldier`/`AllStar`/`Imp`/`Goat`) so the booth camera never stays released when re-entering on a custom class. Also set `NumItemsToDisplay` (e.g., `9`) on `ui/widget/list/spawn/spawnclasslist` — vanilla leaves it at `0`, which disables viewport scrolling (`spawnclassrow` already uses `PositionIndex * 85`).
- **Automated guard:** `gw2_audit_mod` errors on non-contiguous `IsSelectable = true` entries and warns if `SoldierCustomization.Count` differs from vanilla.

### 9.6 Playable Kits (`PVZCharacterCustomizationAsset`) & Soldiers (`PVZCharacterBlueprint`)
- **Clone, don't edit multi-bundle vanilla boss kits:** For example, `gameplay/kits/zombie_gigagargantuar` lives in 21 bundles. Duplicate with `ebx_duplicate` into `mods/<mod>/kits/...` and assign to `win32/gameplay/kits/bundling/characterssharedbundleasset`.
- **Same-bundle unlocks:** Every vanilla playable kit in `characterssharedbundleasset` has **zero** external weapon/visual unlock imports outside `characterssharedbundleasset`. Add any missing `PVZCharacterWeaponUnlockAsset` (e.g., `u_gigapowerpole`, `u_gigagargantuarchargeslam`) or `PVZVisualUnlockAsset` to `characterssharedbundleasset`.
- **Unique `AddonVisualTable` (`WeaponVisualTable = null` when empty, `VisualTable` NEVER `null`):** Never share the same internal `CustomizationTable` instance across two `WeaponVisualPair` entries in `WeaponVisualTable`; clone one per pair. When a kit has no `WeaponVisualPair`s, set `WeaponVisualTable` to `null` (matching vanilla `plant_torchwood` and `zombie_hovergoat`). By contrast, **0/24** vanilla `PVZCharacterCustomizationAsset` kits have `VisualTable = null` — kits without shared visual parts (`plant_junkasaurus`, `zombie_zombosscat`, `plant_lasergoat_green`, `zombie_lasergoat_purple`) use a **non-null empty `CustomizationTable` (`UnlockParts = []`)**. Setting `VisualTable = null` causes a GW2 client `0xC0000005` null-pointer dereference while loading kits (even while the server stays alive).
- **Auto-pairing variant models/costumes with `WeaponSlot_0`:** Across all vanilla GW2 kits, `WeaponVisualTable` `AddonVisualTable` uses `ID_M_CUST_CATEGORY_DEFAULT` (`Selectable = false`, `UILockLayer = CL_Undefined`, `DefaultSelectionIndex = 0`) `150` times and `ID_M_CUST_CATEGORY_COSTUME` `0` times (e.g., `zombie_swat`, `plant_peashooter`, `plant_junkasaurus`, `zombie_zombosscat`). For multi-variant classes whose primary weapon selects the character model, put `[variantBody, ...variantProps]` in one `ID_M_CUST_CATEGORY_DEFAULT` (`Selectable = false`) `CustomizationUnlockParts` inside each `WeaponSlot_0` weapon's `WeaponVisualPair.AddonVisualTable` (ensuring every `WeaponSlot_0` weapon has a pair and all `PVZVisualUnlockAsset`s live in `characterssharedbundleasset`), and **omit** `ID_M_CUST_CATEGORY_COSTUME` from `VisualTable` (keeping `VisualTable` as a non-null empty `CustomizationTable` with `UnlockParts = []` if no shared fixed parts remain) so variants never spawn overlapping double meshes. Do not place `PVZShieldUnlockAsset` inside kit visual tables (0 vanilla kits do).
- **0-based contiguous `GestureSlots`:** Keep `GestureTable.GestureSlots` `slotIndex` values `0, 1, ...` (not `1, 2, 3`), and keep `DefaultSelectionIndex` within `SelectableUnlocks` bounds.
- **Non-primary exported sub-instances (`DataContainerAsset` trap):** Always verify the exported target instance type, not just the primary instance. In particular, `gameplay/weapons/common/aim_default_nozoom`'s primary instance (`67114f71-834e-4034-9930-b8dae0c5bd4c`) is a `DataContainerAsset`; `PVZCharacterWeaponsComponentData.DefaultAimingController` must reference its exported `SoldierAimingSimulationData` instance (`e454e96d-9c99-416d-b49d-0289fbde758a`). Likewise, `gameplay/input2/venicesoldierinputmapping`'s primary instance (`d0b09f69-a01b-414b-805d-ca3e3932e39c`) is a `DataContainerAsset`; `PlayerEntryComponentData.InputMapping` must reference its exported `InputActionMappingsData` instance (`115d78b4-d4ce-46e5-84dc-73f5c092b882`).
- **User-rebindable input mappings on cloned AI:** Many legacy AI soldiers reference obsolete `gameplay/input2/peashooterinputconcepts` / `gameplay/input2/peashooterinputmapping` on `PlayerEntryComponentData`. Because only `gameplay/input2/venicesoldierinputconcepts` is registered in `InputConfigurationAsset.UserConfigurableActionMaps` (`infantry`), those AI soldiers ignore custom keybinds (keeping Interact hardcoded to `E`), leave Ability 2/3 keyboard concepts unbound, and omit `ConceptMenu`/`ConceptScoreboard` mappings. Point `PlayerEntryComponentData.InputConceptDefinition` to `gameplay/input2/venicesoldierinputconcepts` (`41eba837-6162-48ee-8469-a78669f5db3b#d2b06e08-13a0-4e3b-bee5-c674f06f9d44`, `EntryInputActionMapsData`) and `InputMapping` to `gameplay/input2/venicesoldierinputmapping` (`18a9880d-ffb4-456a-80b2-56b4edbe02e0#115d78b4-d4ce-46e5-84dc-73f5c092b882`, `InputActionMappingsData`), and ensure `ForbiddenForHuman = false`. Both assets already live in global startup bundles (`win32/default_settings_win32`, `win32/gameplay/gameconfigurations/pvz_game`) — do **not** add them to `characterssharedbundleasset`.
- **Health & camera parity on cloned AI:** Sync `PVZCharacterHealthComponentData.MaxHealth` alongside `PVZCharacterEntityData.MaxHealth`. Ensure `PVZCharacterCameraComponentData.Cameras` has at least 3 `PVZTargetCameraData` entries before `PVZManDownCameraData`/`PVZSpectateCameraData` (e.g., Baron von Bats and Exploding Imp only ship with 1) and verify `Cameras[0].TargetRotationOffset == 180` with `KeepTargetPitch == true` (Baron von Bats and Zen Sensei default to `0` / `false`).
- **Physics sync, `PVZCharacterCustomPhysicsMotionComponentData`, and jump/buff abilities:**
  - Whenever assigning a cloned `CharacterPhysicsData` to `PVZCharacterEntityData.CharacterPhysics`, **also** update `CharacterPhysicsBodyData.CharacterPhysics` to the same asset — otherwise Havok keeps using the vanilla boss physics (e.g., `Mass = 2000–5000`). Keep playable boss `Mass <= 180` (e.g., `150`, matching playable Torchwood/Shrimp Mech's `180`) and `OnGroundStateData.AllowedDistanceFromGround <= 0.5`.
  - All `19/19` vanilla human soldiers include `PVZCharacterCustomPhysicsMotionComponentData` (`QueryRadius = 0.3`) under `PVZCharacterBodyComponentData.Components`, whereas many AI soldiers omit it. Clone it from `gameplay/soldiers/human/mpzombie_swat` when missing and increment `ClientRuntimeComponentCount += 1`, `ServerRuntimeComponentCount += 1` (leaving `ClientRuntimeTransformationCount` / `ServerRuntimeTransformationCount` unchanged, verified against `aizombie_browncoat_base` vs `aizombie_disco`).
  - Across all `90/90` vanilla `ApplyOnWeaponFire = true` (`BuffApplicatorComponentData`) weapons, `WeaponStates[0].SkipDeployAnimation` and `SkipFireAnimation` are both `false`. Never set either to `true` on buff-triggered jump/polymorph abilities; keep `PVZWeaponFiringData.ReactivateCooldownTime = 0`, `DeployTime` at `0` or `0.1`, and `ApplyOnCollision = ApplyOnShockwave = true` for launch jumps (matching `rpz`, `deliverychomperjump`, `racegoatjump`, `karatehighjump_weapon`). Place custom launch `BuffData`s in `win32/gameplay/weapons/bundling/weaponssharedbundleasset` only (plus `weaponssharedbundleasset_networkregistry_win32`) with `Blending = (0, 1, 0.25)`, and strip Foot Soldier RPZ `SpecialModeWeaponComponentData` / `SpecialModeBuffEffectData` from AI jump weapons used on non-RPZ rigs.
  - **Making AI abilities work for human players:**
    - *Hollow AI-script dummy weapons:* Some Ops/Boss Hunt weapons (e.g., `sunflowerqueen_gathersunweapon`, `u_hypnosunflowerqueen_supergoatify`, `singularityteleport_weapon`, `gigatorchwoodtrampleweapon`) fire invisible `TimeToLive = 0, StartDamage = 0` dummy bullets or no projectile at all and rely on level scripts. Repoint the unlock's `WeaponBlueprintBundleReference` to a working vanilla `_bpb` (e.g., `weapons/goatpsychedelic_weapon_bpb` without mutating vanilla Rose's weapon) or inject a real `ApplyOnWeaponFire` `BuffApplicatorComponentData` + `BuffData`.
    - *Player-synced warps:* AI teleports (`superbeanteleportmode`, `batwarpmode`, `beanwarpdodge`, `batwarpdodge`) use `WarpBuffEffectData.SyncWarp = false` (and often `PermanentBuffStateControllerData`), which fails on human players. Human warps (`warpmode`, `rainbowwarpmode`, `twilightwarpmode`) require `TimedBuffStateControllerData` + `WarpBuffEffectData.SyncWarp = true` and `ApplyOnWeaponFire = true`.
    - *Self-canceling `ApplyOnWeaponActive` buffs:* AI spinning/aura weapons (`aidiscowhirlwind`, `hurricanekick`) using `ApplyOnWeaponActive = true` + `PermanentBuffStateControllerData (IntroTime = 1.5)` + `MagazineCapacity = 1` + `SwitchToPrimaryWhenOutOfAmmo = true` switch back and cancel the buff before it ever reaches `MinPowerThreshold = 1`. Rebuild them like vanilla `u_whirlwind` (`ApplyOnWeaponFire = true`, `TimedBuffStateControllerData`, `MinPowerThreshold = 0`, `ReactivateCooldownTime = 0`).
    - *Boss & Imitater minion summons outside Ops:* `PVZCharacterProjectileEntityData` summon projectiles (`sunfloweraid`, `hypnoshroomaid`, `ai_disco_backupdancers`, `gravemancersummon`, `summonpirates`, `decoycopy`, `imitatorspawnweapon_*_projectile`) already carry valid `Soldier` and `Template` references and automatically inherit the shooter's team, but fail in Backyard/private play while `ManagedByWaveSpawner = true` (or `TimeToLive = 0` / blocking `SpecialModeWeaponComponentData`). Set `ManagedByWaveSpawner = false`, `TimeToLive = 45–60`, `FollowShooter = false`, `DetonateOnTimeout = false`, a bounded `MaxCount` (`2–3`), and verify `OverrideMaxHealth` on the summon's `PVZCharacterCustomizationAsset` (vanilla `zombie_aigravediggerimitator` and `zombie_aizensenseiimitator` default to `-1` -> `50` HP).
    - *Empty marker buffs, unlimited magazines, and team-locked primaries:* Verify `BuffData.BuffEffects` isn't empty (e.g., `shieldmodesuperbean` only triggers a shield on `aiplant_superbean`); cap `MagazineCapacity = -1` abilities so they return to primary and cool down (leaving `BuffWeaponData` tethers like `hypnoleech` / `hypnotether` with `ForceQuickSwitch = true`, `SwitchToPrimaryWhenOutOfAmmo = false`, and `ForceReloadActionOnFireTrigger = false`); clamp sluggish AI `Shot.SpawnDelay` (`> 0.25s`) and `ReactivateCooldownTime`; clear `RootedWeapon` (and `GroundWeapon`) on standalone AI `LaserPVZCharacterWeaponData` primaries; and never place opposite-team vanilla class primaries (`WeaponSlot_0`) in a kit, as the server treats the player as an opposite-team class and boots them back to the booth.
    - *`WeaponData.Components` ordering & zero-projectile `SpawnDelay`:* Across `90/90` vanilla `ApplyOnWeaponFire` weapons, `BuffApplicatorComponentData` appears **before** any non-`ComponentData` `EntityData`/`ObjectData` in `WeaponData.Components`. Always insert added `BuffApplicatorComponentData` instances at index `0` (never append after `SoundEntityData`, `PlayVFXEntityData`, or `PVZWeaponBoneTransformEntityData`), and clear stale `ApplyOnWeaponFireAutomatic` / `ApplyOnWeaponFireOnlyWhileBuffActive` / `RefreshOnWeaponActive` / `KillOnOutOfAmmo` / `KillOnMelee*` flags when reusing an existing component. All working vanilla `Projectiles = []` `ApplyOnWeaponFire` weapons also use `Shot.SpawnDelay = 0`.
    - *`Level_FE_Hub` bundle mount order, `PolymorphBuffEffectData`, and team checks:* `Level_FE_Hub/Description` mounts `worldssharedbundleasset` -> `weaponssharedbundleasset` (WSB) -> `characterssharedbundleasset` (CSB) in that order. Do **not** cross-bundle AI soldiers, their transitive EBX/RES/chunk closure, or modified `MeshVariationDatabase` entries into `weaponssharedbundleasset` — live Cypress bisect testing proved that crashes the dedicated server (`0xC0000005`) on startup even with zero added chunks. Putting a custom polymorph `BuffData` in WSB while its target soldier only lives in CSB resolves `PolymorphBuffEffectData.Character` to `null` at WSB mount time (Frostbite does not reload an already-loaded partition when CSB mounts second). Instead, place custom polymorph `BuffData`, `PVZCharacterSpawnTemplateData`, and `CustomizePVZCharacterData` in **`characterssharedbundleasset` only** and register them in **`characterssharedbundleasset_networkregistry_win32`** (`63` vanilla `BuffData` already live in CSB NR), keep `PermanentBuffStateControllerData.CancelInput = null` (`8/8` vanilla polymorphs), retain `DispellBuffRestrictorData`, and keep a single null projectile slot (`[{"ProjectileData":null,"Projectile":null}]`) on `ApplyOnWeaponFire` polymorph weapons. Finally, GW2/Cypress enforces team matching on player-controlled soldiers: self-polymorphing a Plant-team player (`Team2`) into a Zombie-team (`Team1`) soldier succeeds visually and immediately kicks the player back to the customization booth. Restrict self-polymorphs to same-team soldiers, or use `PVZCharacterProjectileEntityData` summons (whose spawned AI automatically fight on the shooter's team).
- **Runtime component/transform counts:** When adding components to a cloned `PVZCharacterEntityData` or `PVZCharacterBodyComponentData`, increment `ClientRuntimeComponentCount`, `ServerRuntimeComponentCount`, `ClientRuntimeTransformationCount`, and `ServerRuntimeTransformationCount` accordingly and compare every newly added `TypeDescriptor` against a vanilla playable soldier (`mpzombie_hovergoat` / `mpplant_torchwoodplayable`).
- **Temporary Unlock All:** Setting `UnlockInfos` to `[]` in `online/commerce/packs/packconfiguration_all` unlocks pack-gated items temporarily **only while the mod is enabled** (for solo/private servers only). Setting `AutoAvailable = true` and `AvailableForPlayer = UnlockAvailability_All` on boss weapons ensures they are always usable.
- **Automated guard:** `gw2_audit_mod` checks multi-bundle kit edits, CSB bundle membership for kits/soldiers/unlocks, `DefaultSelectionIndex` bounds, shared `AddonVisualTable` instances, and `GestureSlots` contiguity.

### 9.7 `NetworkRegistryAsset` Rules
- **Sort by big-endian `InstanceGuid`:** All inspected vanilla `NetworkRegistryAsset`s (`characterssharedbundleasset`, `weaponssharedbundleasset`, `level_fe_hub/gamelogic_shared`, `coopsharedbundleasset`) have `Objects` 100% sorted by `Guid.CompareToBigEndian` on `InstanceGuid` with no duplicates.
- **What to register** when adding or cross-bundling into `characterssharedbundleasset`:
  - `PVZCharacterCustomizationAsset` (primary instance)
  - `PVZCharacterBlueprint` (primary instance) **and** every other exported instance on the soldier except `SpecialModeComponentData` — including `PVZCharacterEntityData`, `SyncedBoolEntityData`, `LogicPrefabReferenceObjectData` (e.g., audio/mech-timer prefabs), and `LogicReferenceObjectData` (100% consistent across vanilla human and AI soldiers in `characterssharedbundleasset_networkregistry_win32`)
  - Added or newly cross-bundled `PVZCharacterWeaponUnlockAsset` (primary instance)
- **What NOT to register:** Exclude `SpecialModeComponentData` and `CharacterPhysicsData` (both are omitted in vanilla `characterssharedbundleasset_networkregistry_win32`).
- **Automated guard:** `ebx_patch` automatically keeps `NetworkRegistryAsset.Objects` sorted, `project_validate` rejects unsorted/duplicate entries, and `gw2_audit_mod` checks coverage and warns on `SpecialModeComponentData`.

### 9.8 UI Textures & Superbundle Chunks
- **Booth/class icon bundle:** Class icons (`UIKitIconName`) and costume icons load from `win32/_pvz/ui/flow/bundle/uidefaultstaticbundle`. Always add **both** the `TextureAsset` EBX **and** its matching `Texture` RES to that bundle.
- **Superbundle-only chunks:** Vanilla streaming chunks with `bundles: []` (e.g., in `Win32/installedchunks`, used by `ui/assets/bossheads/*`) are already globally addressable — do **not** add them to sub-bundle `AddedBundles`. (`bundle_add_asset_with_deps` skips them automatically; `gw2_audit_mod` warns.)
- **Metadata & icons:** Ensure the class's `UIWeaponDescription` list is wired under `_pvz/ui/weapons/uiweaponsmetadata_zombies` (or `_plants`) and costumes under `_pvz/ui/customization/uicust_zombies` (or `_plants`), and never leave `TexturePath` empty on a `WeaponSlot_0` primary weapon or it will render as a solid black square.
- **Anchored UI layout & `UIListWidgetData`:** `UILayoutMode_AnchorOffset` resolves to `topLeft = parentSize * Anchor + Offset - elementSize * Anchor` (so keep `Size` unchanged on anchored widget references like `spawnclasslist`'s `256×256` unless adjusting `Offset` to match). Visual UI elements belong in `UIElementLayerEntityData.Elements` (not `PVZUIWidgetEntityData.Components`), while logic entities (e.g., `ConditionalFloatEntityData`) belong in `Components`.

### 9.9 Cypress / Private Server & Tooling Notes
- **Identical mod on server and client:** When running a private server (e.g., Cypress), apply the exact same `.fbmod` version to both server and client so team slot indices, kits, and `NetworkRegistry` stay in sync.
- **Running MCP server locks `Debug`:** If the `frosty-ai-editor` MCP server is executing `FrostyCli\bin\Debug\net8.0\FrostyCli.exe`, build and invoke CLI commands from **Release** (`dotnet build -c Release`) while editing C# code, then rebuild `Debug` after restarting the MCP server. Avoid mixing edits through a stale MCP process's in-memory project state.
- **Fast archive loading:** Reuse an existing `Caches\pvz2.cache` directory via `--base-dir` (~2s load vs ~50s cold cache build).
- **Debugging crashes/hangs:** First check `mod_inspect`'s `verification` block. If valid, isolate via minimal bisect `.fbmod` slices (unlock-all, localization, UI/textures, weapons, kit+team, `NetworkRegistry`, cloned kit pointing at vanilla soldier).
