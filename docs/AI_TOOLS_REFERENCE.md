# AI Tools, CLI, MCP & Bridge Reference

This repository exposes **74 unified modding tools** through a single dispatcher (`Frosty.Ai.Core.Rpc.AiToolDispatcher`) shared identically by:

1. **MCP stdio server** (`FrostyCli mcp`) — recommended for persistent, fast AI sessions (Antigravity, Claude Desktop, Claude Code, Cursor, VS Code).
2. **Non-interactive CLI** (`FrostyCli tool`, `FrostyCli batch`, `FrostyCli tools`, and shortcut subcommands).
3. **Headless HTTP bridge** (`FrostyCli bridge`) or **GUI-embedded live bridge** (`FrostyEditor --ai-bridge [port]` or **AI -> Start AI Bridge**).

Every tool call returns JSON:
```json
{ "ok": true, "tool": "game_info", "data": { ... } }
```
or on failure:
```json
{ "ok": false, "tool": "ebx_patch", "error": "...", "errorType": "InvalidOperationException" }
```

All game archives are opened **read-only**. Unstripped EBX v2/v4 games (including **PvZ: Garden Warfare 2**) run in **lossless offline dynamic EBX mode** without needing a TypeSDK DLL or memory dump.

---

## 1. MCP Server Setup (Recommended)

`FrostyCli mcp` speaks MCP JSON-RPC 2.0 over stdin/stdout (supports both newline-delimited JSON and `Content-Length:` LSP framing). All `Console.Out` writes and logger messages are redirected to `stderr` so `stdout` stays pure JSON-RPC.

See [mcp-config.example.json](../mcp-config.example.json). Example snippet (replace paths as needed):

```json
{
  "mcpServers": {
    "frosty-ai-editor": {
      "command": "C:\\path\\to\\FrostyCli.exe",
      "args": [
        "mcp",
        "--game",
        "C:\\Program Files (x86)\\Steam\\steamapps\\common\\PVZGW2\\GW2.Main_Win64_Retail.exe"
      ]
    }
  }
}
```

### Exposed MCP Resources
| URI | MIME | Description |
| --- | --- | --- |
| `frosty://rules/gw2` | `text/markdown` | Mandatory GW2 style, art reuse, UI, character, mode, and safety rules (`docs/GW2_MODDING_RULES.md`). |
| `frosty://catalog/gw2` | `text/markdown` | Verified PvZ: GW2 asset folders, types, fonts, superbundles, and example paths (`docs/GW2_ASSET_CATALOG.md`). |
| `frosty://status` | `application/json` | Live workspace status (`game_info`). |

> **Tip:** Load `--game` once in the MCP `args` (or pass `--project <dir>` as well). The first load generates a cached archive index under `<base-dir>\Caches\pvz2.cache`; subsequent loads complete in ~1–2 seconds.

---

## 2. CLI Usage & Shortcut Commands

### Global Options
| Flag | Description |
| --- | --- |
| `--game <path>` | Game executable or install directory (read-only). |
| `--project <dir>` | AI mod project directory (or `project.json`). |
| `--base-dir <dir>` | Override Frosty base directory (`Profiles/`, `Caches/`, `Sdk/`). |
| `--sdk <path>` | Optional TypeSDK DLL path. |
| `--json` | Machine-readable JSON to `stdout` (logs go to `stderr`). |
| `--compact` | Single-line JSON output. |
| `--verbose` | Emit `INFO` progress logs to `stderr`. |

### Generic Invocation
```powershell
FrostyCli.exe tools --names-only
FrostyCli.exe tools --json
FrostyCli.exe --game "C:\...\PVZGW2" --project ".\MyMod" tool ebx_read --args '{"name":"gameplay/kits/...","summaryOnly":true}'
FrostyCli.exe --game "C:\...\PVZGW2" batch .\build_steps.json
```

`batch` accepts either a JSON array `[{ "tool": "...", "args": { ... } }]` or `{ "calls": [ ... ] }` (pass `-` to read from `stdin`). By default it stops on the first error; pass `--continue-on-error` to keep going.

### Shortcut Subcommands
- `info` — game profile, counts, mode, and project summary.
- `search [query] [--kind ebx|res|chunk|content] [--type T] [--prefix P] [--bundle B] [--subclasses] [--modified] [--regex] [--limit N]`
- `ebx read|patch|create|duplicate|export|import|diff|validate|connections`
- `res export|import`
- `chunk export|import`
- `texture info|export|import`
- `mesh info|export-bbox`
- `sound info`
- `strings dbs|search|get|set|export [--db localization/us_loc]`
- `bundle list|create|modify|add-deps`
- `initfs list|read|set`
- `project new|status|build|validate|diff|revert|undo|redo`
- `mod-inspect <fbmod>` / `mod-unpack <fbmod> <project-dir>` / `mod-apply <mod-data-dir> [--mod ...]`
- `schema build|types|info`
- `gw2 ui|character|weapon|mode|audit`
- `hash <text>` / `guid [--seed S]`
- Upstream commands preserved: `load`, `mod`, `update-mod`, `create-mod [--format v6|v5|both]`.

---

## 3. Live Loopback HTTP Bridge (`FrostyEditor` & `FrostyCli bridge`)

Launch the GUI with the bridge enabled (or toggle it in **AI -> Start AI Bridge**):
```powershell
FrostyEditor.exe --game "C:\...\PVZGW2" --project ".\MyMod" --ai-bridge 17842
```

Or run headless:
```powershell
FrostyCli.exe bridge --game "C:\...\PVZGW2" --port 17842
```

- Binds strictly to `127.0.0.1` (non-loopback callers receive `403`).
- Generates a random 24-byte hex token per session (use **AI -> Copy Bridge URL & Token** in the GUI, or pass `--token`/`--ai-token`).
- Supply `X-Frosty-Token: <token>` (or `Authorization: Bearer <token>`) on every endpoint except `/health`.
- When an AI edits the workspace through the bridge, open `FrostyEditor` panels (Explorer, Changes, and clean open asset tabs) auto-reload live.

| Method & Path | Auth | Body | Description |
| --- | --- | --- | --- |
| `GET /health` | No | — | Returns `{"ok":true,"server":"frosty-ai-bridge"}`. |
| `GET /tools` | Yes | — | Lists all tool definitions and JSON schemas. |
| `POST /call` | Yes | `{"tool":"...","args":{...}}` | Executes one tool. |
| `POST /batch` | Yes | `{"calls":[...],"stopOnError":true}` | Executes multiple tools sequentially. |
| `POST /rpc` | Yes | JSON-RPC 2.0 object | Executes an MCP JSON-RPC 2.0 request. |

---

## 4. Complete Tool Catalog (74 Tools)

### Game, Schema & Reference Index
- `game_info`, `profile_list`, `load_game`, `generate_schema`, `build_reference_index`

### Project Lifecycle & Undo
- `project_new`, `project_open`, `project_save`, `project_status`, `project_set_details`, `project_revert`, `project_undo`, `project_redo`, `project_validate`, `project_diff`

### Discovery, Search & Graph
- `search_ebx`, `search_res`, `search_chunks`, `search_ebx_content`, `list_folders`, `list_superbundles`, `list_bundles`, `get_bundle_contents`, `get_asset_info`, `get_references`, `get_dependents`, `list_types`, `get_type_info`

### EBX Editing & Blueprint Connections
- `ebx_read`, `ebx_patch`, `ebx_create`, `ebx_duplicate`, `ebx_export`, `ebx_import`, `ebx_diff`, `ebx_validate`, `ebx_connections_list`, `ebx_connection_add`, `ebx_connection_remove`

#### `ebx_patch` Operations
| `op` | Key Fields | Purpose |
| --- | --- | --- |
| `set` | `instanceIndex` or `instanceId`, `path`, `value` | Set a scalar, struct, array, or JSON value. |
| `set_cstring` | `instance...`, `path`, `value` | Set a CString property. |
| `set_enum` | `instance...`, `path`, `value` | Set an enum by name or integer value. |
| `set_hash` | `instance...`, `path`, `value` | Hash a readable string (`djb2`) into an int32/uint32 hash field. |
| `set_pointer` | `instance...`, `path`, `target` (`"null"`, internal ID/index, or `externalPath[#instanceGuid]`) | Rewire an internal or external `PointerRef`. |
| `set_resource_ref` | `instance...`, `path`, `rid` | Set a 64-bit `ResourceRef` hex RID. |
| `add_item` | `instance...`, `path`, `value` | Append an item to an array. |
| `insert_item` | `instance...`, `path`, `index`, `value` | Insert an item into an array. |
| `remove_item` | `instance...`, `path`, `index` | Remove an array item by index. |
| `move_item` | `instance...`, `path`, `from`, `to` | Reorder an array item. |
| `clear_array` | `instance...`, `path` | Clear an array. |
| `add_instance` | `type`, `exported` (opt), `id` (opt), `fields` (opt) | Add a new EBX instance (auto-imports type closure from schema catalog). |
| `clone_instance` | `sourceInstanceIndex` or `sourceInstanceId`, `exported` (opt) | Clone an existing instance with a fresh ID. |
| `remove_instance` | `instanceIndex` or `instanceId` | Remove an instance (refuses if still referenced internally unless nullified first). |

Every `ebx_patch` compiles the modified EBX back to binary before writing to disk, so broken edits are rejected atomically. Pass `dryRun: true` to test without saving.

### RES, Chunks, Textures, Meshes, Sound & InitFs
- `res_export`, `res_import`, `chunk_export`, `chunk_import`
- `texture_info`, `texture_export` (`.png` or `.dds`), `texture_import` (`.dds`, `.png`, `.jpg`, `.bmp`, `.tga` -> BCn/RGBA8 with mipmaps)
- `mesh_info`, `mesh_export_bbox_obj`, `mesh_variation_add`
- `atlas_info`, `sound_info`
- `initfs_list`, `initfs_read`, `initfs_set`

### Localized Strings (`UITextDatabase`)
- `strings_list_databases`, `strings_search`, `strings_get`, `strings_set`, `strings_export`

String overrides are stored declaratively in `project.json` under `strings["localization/us_loc"]` (diff-friendly and conflict-free!) and automatically compiled into the binary chunk (with updated `BinaryChunkSize` in the `UITextDatabase` EBX) during `project_build_mod`.

### Bundles & Dependencies
- `bundle_create`, `bundle_modify_asset`, `bundle_add_asset_with_deps`

### Mod Building, Inspection & Application
- `project_build_mod` (`format`: `v6`, `v5`, or `both`)
- `mod_inspect` (reads v4/v5/v6 `.fbmod`)
- `mod_unpack_to_project` (unpacks v4/v5/v6 `.fbmod` into an editable AI project)
- `mod_apply` (applies `.fbmod` v6 files — or the active project — to a `ModData` directory using elevation-free Windows hardlinks/junctions with copy fallback)

### PvZ: GW2 Helpers & Utilities
- `gw2_find_reusable_ui`, `gw2_inspect_character`, `gw2_inspect_weapon`, `gw2_inspect_mode`, `gw2_audit_mod`
- `hash_string`, `guid_new`, `batch`

---

## 5. Git-Friendly Project Layout (`project.json`)

```text
MyMod/
  project.json          # Metadata, mod details, asset/bundle/initfs/string tables
  ebx/.../*.ebx.json    # Lossless EBX v2/v4 JSON (includes embedded $types descriptors)
  res/.../*.res         # Raw uncompressed RES binaries (16-byte ResMeta in project.json)
  chunks/*.chunk        # Raw uncompressed chunk binaries
  initfs/...            # Added/overridden InitFs files (e.g. Scripts/*.lua, *.cfg)
  .build/               # Temporary build outputs (excluded from undo snapshots; gitignoreable)
```

---

## 6. `.fbmod` Format Versions: v6 vs v5

| Format | Target Manager | When to Use |
| --- | --- | --- |
| `v6` (default) | Frosty Toolsuite 2.0 (`FrostyCli mod` / `mod_apply`) | Use for applying directly to `ModData` with this repo. |
| `v5` | Frosty Mod Manager **1.0.6.x** (classic GW2 community launcher) | Use when sharing/loading a mod inside Frosty Mod Manager 1.0.6.x. |
| `both` | Both | Emits `<name>.v6.fbmod` and `<name>.v5.fbmod`. |
