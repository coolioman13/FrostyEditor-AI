# AI Agent Instructions — FrostyToolsuite (AI-Friendly)

This repository is an **AI-friendly version of Frosty Editor** built on `FrostyToolsuite/FrostyToolsuite` (.NET 8, GPL-3.0) with lossless offline EBX v2/v4 support (no TypeSDK memory dump required for unstripped games like **Plants vs. Zombies: Garden Warfare 2**), a shared `FrostyAiCore` library (74 tools), `FrostyCli` (MCP stdio server, batch mode, CLI shortcuts), and an upgraded Avalonia `FrostyEditor` GUI with a live loopback HTTP bridge.

## Mandatory Reading Before Modding PvZ: GW2
1. **[docs/GW2_MODDING_RULES.md](docs/GW2_MODDING_RULES.md)** — **Strict rulebook** for GW2 art style, reuse-first, UI/new systems, characters/variants, game modes, localization, and technical safety. (Also available as MCP resource `frosty://rules/gw2`.)
2. **[docs/GW2_ASSET_CATALOG.md](docs/GW2_ASSET_CATALOG.md)** — Verified GW2 superbundles, folders, EBX/RES counts, localization DBs, fonts, and real asset paths. (MCP resource `frosty://catalog/gw2`.)
3. **[docs/AI_TOOLS_REFERENCE.md](docs/AI_TOOLS_REFERENCE.md)** — Full reference for MCP, CLI, batch mode, GUI bridge, `project.json`, `.fbmod` v6/v5, and all 74 tools.

## Non-Negotiable Rules (Summary)
- **Reuse first, duplicate second, invent last.** Before importing *any* image or building *any* UI/system, call `gw2_find_reusable_ui` / `search_ebx` (and `texture_export` to `.png` to inspect candidates). Reuse GW2's existing 28,824 textures, 10,172 UI assets, 1,053 widgets, 9-slice panels, mappings, icons, animations, VFX, SFX, `BuffData`, and `LogicPrefabBlueprint`s.
- **New systems must look 100% like native GW2 UI.** Reuse GW2's 5 fonts (`cafeteria-bold_proper`, `briannetod`, `dwarventodcraft`, `monsterfonts-houseofterror`, `ascender_uni_210`), existing `UIElementFontStyle`/`UIElementFontEffect`, chunky dark outlines, hard drop shadows, playful PopCap/PvZ shapes, and faction palettes (Plant sunny organic greens/yellows/wood; Zombie Z-Tech purple/slime-green/riveted metal; Stickerbook/Gnome motifs). **Never** make flat dark corporate SaaS UI, thin-line wireframe icons, or generic neon cyberpunk.
- **No hardcoded player-facing text.** Use `strings_set` with `ID_M_MOD_<MOD>_<KEY>` keys (case-sensitive hash `0xFFFFFFFF`, `h = h * 33 + c`). `project_build_mod` automatically compiles `UITextDatabase` chunks and updates `BinaryChunkSize`.
- **Prefer duplicating & cloning over creating from scratch.** Use `ebx_duplicate` (fresh GUIDs/ResRids/ChunkIds + pointer rewiring), `ebx_patch` (atomic, round-trip validated; use `dryRun: true` first for risky edits), and `bundle_add_asset_with_deps`.
- **Validate, audit & inspect before shipping.** Always run `project_validate` and `gw2_audit_mod` before `project_build_mod` (`format`: `v6` for Frosty 2.0, `v5` for Frosty Mod Manager 1.0.6.x, or `both`), then run `mod_inspect` and confirm `verification.valid: true` (`badCasBlocks: 0`, `sha1Mismatches: 0`).
- **Critical runtime invariants (see `docs/GW2_MODDING_RULES.md` §9).**
  - *CAS blocks:* Incompressible blocks (`compressedSize >= decompressedSize` or `>= MaxBufferSize`) must fall back to `CompressionType.None` (enforced by `Cas.CompressData` and `ModBuilderService.BuildMod`).
  - *Team slots:* Keep `PVZTeamData.SoldierCustomization` at its vanilla 12-slot length with all `IsSelectable = true` kits **contiguous at `[0..N-1]`** (gaps cause the booth to pick the wrong unselectable kit and trigger `Invalid loadout`).
  - *Playable kits:* Clone instead of editing multi-bundle vanilla boss kits; keep every referenced weapon/visual unlock in `characterssharedbundleasset`; use a unique `AddonVisualTable` per `WeaponVisualPair` and 0-based `GestureSlots`.
  - *`NetworkRegistryAsset`:* Keep `Objects` sorted by `Guid.CompareToBigEndian` on `InstanceGuid` (`ebx_patch` auto-sorts); register added/cross-bundled kits, `PVZCharacterBlueprint`, `PVZCharacterEntityData`, and weapons — **exclude** `SpecialModeComponentData` and `CharacterPhysicsData`.
  - *UI textures & chunks:* Pair every cross-bundled `TextureAsset` EBX with its matching `Texture` RES in `uidefaultstaticbundle`; never add global superbundle-only chunks (`bundles: []`) to sub-bundle `AddedBundles`.
  - *Strings & v5 metadata:* Keep `UITextDatabase` chunks 4-byte aligned and unsigned-hash sorted (handled by `LocalizedStringCodec`), and keep `Details.Title` to `[A-Za-z0-9._-]+`. On private servers (e.g., Cypress), apply the identical `.fbmod` to both server and client.
- **Read-only game folder & zero anti-cheat tampering.** Never modify base game files in the GW2 install folder. Never attach to, dump memory from, disable, or bypass `EAAntiCheat` (EA Javelin) or a protected process. Only write `ModData` to a separate output directory, and design mods for offline/solo/private play.
- **License hygiene.** This repo is GPL-3.0 (from `FrostyToolsuite/FrostyToolsuite`). Do not copy code from `CadeEvs/FrostyToolsuite` (CC BY-NC-ND 4.0).

## Recommended AI Modding Workflow
1. Connect via MCP (`FrostyCli mcp --game "<GW2>"`) or run `FrostyCli --game "<GW2>" batch <script.json>` / connect to `FrostyEditor --ai-bridge`.
2. Read `frosty://rules/gw2` (or `docs/GW2_MODDING_RULES.md`) and call `game_info`.
3. Create or open a git-friendly project: `project_new` / `project_open`.
4. Research real vanilla assets: `gw2_find_reusable_ui`, `gw2_inspect_character`, `gw2_inspect_weapon`, `gw2_inspect_mode`, `search_ebx`, `ebx_read` (`summaryOnly: true` first on large blueprints).
5. Build the mod: `ebx_duplicate` / `ebx_create` / `ebx_patch` / `ebx_connection_add` / `strings_set` / `mesh_variation_add` / `bundle_create` / `bundle_add_asset_with_deps` / `initfs_set` (and `texture_import` *only* if no vanilla texture suffices).
6. Verify: `project_diff` -> `project_validate` -> `gw2_audit_mod` -> `project_build_mod` -> `mod_inspect` (and optionally `mod_apply` to a separate `ModData` folder).

## Repository Build & Conventions (When Editing C# Code)
- Build with `dotnet build FrostyToolsuite.sln --nologo` (works even without `git` on `PATH`) or `.\build.ps1`. If a running MCP server locks `FrostyCli\bin\Debug\net8.0\FrostyCli.exe`, build/run `-c Release` and rebuild `Debug` after restarting the MCP server. Pass `--base-dir` to reuse an existing `Caches\pvz2.cache`.
- Run regression tests with `dotnet test FrostySdkTest\FrostySdkTest.csproj -c Release --nologo`.
- Follow `CodingStandards.cs` (file-scoped namespaces, `m_`/`s_`/`c_` prefixes, Allman braces, nullable enabled).
