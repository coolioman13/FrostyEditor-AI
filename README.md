<img align="center" src="Resources/FrostyBannerChucky296.svg">

# FrostyToolsuite — AI-Friendly Edition

An AI-friendly version of **Frosty Editor** built on top of the official .NET 8 [FrostyToolsuite/FrostyToolsuite](https://github.com/FrostyToolsuite/FrostyToolsuite) rewrite (**GPL-3.0**).

> [!NOTE]
> Upstream `FrostyToolsuite/FrostyToolsuite` is the .NET 8 v2 rewrite whose `FrostyEditor` GUI is still a stub and which writes `.fbmod` v6. This edition keeps the GPL-3.0 codebase clean (no code copied from the CC BY-NC-ND `CadeEvs/FrostyToolsuite` repo), fills in a working Avalonia GUI, adds **lossless offline EBX v2/v4 editing**, exposes **74 unified AI tools** (CLI, batch, MCP stdio, and a live GUI bridge), exports **both `.fbmod` v6 and v5 (Frosty Mod Manager 1.0.6.x)**, fixes non-CAS/delta bundle & InitFs patching, and includes strict **PvZ: Garden Warfare 2 (GW2)** AI modding rules.

---

## Key Features

- **Lossless Offline EBX v2/v4 Engine (`FrostySdk`):** Read, edit, create, duplicate, export (`.ebx.json` / `.dbx` / `.ebx`), and re-serialize unstripped EBX v2/v4 assets (including **PvZ: GW2**) without needing a TypeSDK DLL or dumping memory from a running game. Includes a merged `EbxSchemaCatalog`.
- **Shared AI Core (`FrostyAiCore`):**
  - Git-friendly mod projects (`project.json` + `.ebx.json` + raw `.res`/`.chunk`/`initfs` + declarative localized string overrides + undo/redo snapshots).
  - Asset codecs: Frostbite 2014 132-byte `Texture` (PNG/DDS export & BCn/RGBA8 import with mipmaps), `UITextDatabase` localized string tables (exact GW2 hash `0xFFFFFFFF`, `* 33 + c`), `MeshSet` summary & bounding-box OBJ export, `AtlasTexture`, and `SoundWaveAsset` inspection.
  - Cached forward/reverse EBX `ReferenceIndex` and `StringHashResolver`.
  - `EbxEditorService` (atomic `ebx_patch` with 14 ops and binary round-trip validation, `ebx_duplicate` with GUID/ResRid/ChunkId rewiring, `ebx_create`, semantic `ebx_diff`, `ebx_validate`, `PropertyConnection`/`EventConnection`/`LinkConnection` helpers).
  - `Gw2AssistantService` (`gw2_find_reusable_ui`, `gw2_inspect_character`, `gw2_inspect_weapon`, `gw2_inspect_mode`, `bundle_add_asset_with_deps`, `mesh_variation_add`, and automated `gw2_audit_mod`).
  - `ModBuilderService` (`.fbmod` **v6**, **v5** for Frosty Mod Manager 1.0.6.x, or **both**; `mod_inspect`, `mod_unpack_to_project`, `mod_apply`).
  - **74 unified tools** exposed via `AiToolDispatcher`, `McpStdioServer`, and loopback-only `LocalAiBridgeServer` (per-session random `X-Frosty-Token`).
- **Upgraded `FrostyCli`:** Non-interactive `mcp`, `bridge`, `tools`, `tool`, `batch`, and shortcut subcommands (`info`, `search`, `ebx`, `res`, `chunk`, `texture`, `mesh`, `sound`, `strings`, `bundle`, `initfs`, `project`, `mod-inspect`, `mod-unpack`, `mod-apply`, `schema`, `gw2`, `hash`, `guid`), plus existing `load`, `mod`, `update-mod`, and `create-mod --format v6|v5|both`. Builds cleanly even without `git` on `PATH`.
- **Upgraded `FrostyEditor` (Avalonia GUI):** Fixed layout overlap, offline EBX v2 loading (auto-detects local GW2 if no profile is saved), searchable/filterable Explorer (EBX/RES/Chunks/InitFs + Modified/Added), Changes tab, Strings search/edit tab, interactive Asset Editor (Properties, JSON, Connections, References & Bundles, Diff, Texture PNG preview + export/import, InitFs text editor), File/Tools/AI menus, CLI startup flags (`--game`, `--project`, `--ai-bridge`), and live auto-reload when an AI edits the workspace over the bridge.
- **ModSupport Fixes (`FrostyModSupport`):** Non-CAS delta bundle modification, CAS & non-CAS bundle creation/removal, `initfs_*` (`FsFileModResource`) patching, legacy patch `layout.toc` updates, skipping empty `cas.cat` on non-CAS games, `.fbmod` v5 + v6 writing, and elevation-free Windows hardlink/junction/copy linking.
- **GW2 AI Modding Rules & Verified Catalog:**
  - [AGENTS.md](AGENTS.md) (plus [CLAUDE.md](CLAUDE.md) and [.github/copilot-instructions.md](.github/copilot-instructions.md))
  - [docs/GW2_MODDING_RULES.md](docs/GW2_MODDING_RULES.md)
  - [docs/GW2_ASSET_CATALOG.md](docs/GW2_ASSET_CATALOG.md)
  - [docs/AI_TOOLS_REFERENCE.md](docs/AI_TOOLS_REFERENCE.md)

---

## Building from Source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) (or newer, e.g. .NET 9 SDK with .NET 8 targeting). `git` is optional.

```powershell
# Quick build (works without git on PATH)
dotnet build FrostyToolsuite.sln --nologo

# Or use the helper script (build + unit tests)
.\build.ps1
```

Outputs:
- CLI / MCP server: `FrostyCli\bin\Debug\net8.0\FrostyCli.exe`
- GUI Editor: `FrostyEditor\bin\Debug\net8.0\FrostyEditor.exe`

---

## Quick Start

### 1. Connect an AI via MCP (Recommended)
Copy [mcp-config.example.json](mcp-config.example.json) into your MCP client (Antigravity, Claude Desktop, Claude Code, Cursor, VS Code) and point it at your built `FrostyCli.exe` and game executable (or install folder).

```powershell
# Or test CLI tools directly
.\FrostyCli\bin\Debug\net8.0\FrostyCli.exe tools --names-only
.\FrostyCli\bin\Debug\net8.0\FrostyCli.exe --game "C:\Program Files (x86)\Steam\steamapps\common\PVZGW2" info
```

### 2. Launch the GUI (with Optional Live AI Bridge)
```powershell
.\FrostyEditor\bin\Debug\net8.0\FrostyEditor.exe --game "C:\Program Files (x86)\Steam\steamapps\common\PVZGW2" --ai-bridge 17842
```
Or open `FrostyEditor.exe` directly and toggle **AI -> Start AI Bridge** (copy the URL and per-session token from **AI -> Copy Bridge URL & Token**).

### 3. Build & Apply a Mod
```powershell
# Export both .fbmod v6 (Frosty 2.0) and .fbmod v5 (Frosty Mod Manager 1.0.6.x)
FrostyCli.exe --game "C:\...\PVZGW2" --project ".\MyMod" project build ".\out\MyMod.fbmod" --format both

# Apply to a separate ModData directory (never modifies base game files)
FrostyCli.exe --game "C:\...\PVZGW2" --project ".\MyMod" mod-apply "C:\ModData\MyMod"
```

---

## Example Mod: PlayableAI

See [examples/PlayableAI/](examples/PlayableAI/README.md) for a complete, reproducible programmatic GW2 mod (`v1.0.6`) built with `FrostyAiCore` — adding **32 playable non-turret AI/boss/Gnome/special classes**, fixed jump physics and rebuilt AI abilities/warps/summons, auto-paired variant models/costumes, a reworked Plants-only Imitater with fixed zombie-boss self-polymorph transformations, buffed weak horde AI, a scrollable character-select list, native rebindable keybinds, and temporary Unlock All (for solo play and private servers such as Cypress). It includes the C# generator (`BuildPlayableAi`), automated verifier/exporter (`VerifyPlayableAi`), and a full chronological write-up of the bugs encountered and fixed (no copyrighted game binaries included).

---

## Read-Only & Anti-Cheat Note

- Base game archives are always opened **read-only**; `ModData` is emitted to a separate output directory.
- This repository does **not** bypass, disable, patch, inject into, or dump memory from `EAAntiCheat` (EA Javelin) or any protected game process.
- Use mods strictly for offline, solo, or private play.

---

## License

Licensed under **GPL-3.0** — see [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md). Based on [FrostyToolsuite/FrostyToolsuite](https://github.com/FrostyToolsuite/FrostyToolsuite).
