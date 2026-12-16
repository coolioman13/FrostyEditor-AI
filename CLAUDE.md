# Claude Instructions

Read and strictly follow **[AGENTS.md](AGENTS.md)** first.

When creating or modifying any *Plants vs. Zombies: Garden Warfare 2* (GW2) mod:
- Read **[docs/GW2_MODDING_RULES.md](docs/GW2_MODDING_RULES.md)** (or MCP resource `frosty://rules/gw2`) before making edits.
- Check **[docs/GW2_ASSET_CATALOG.md](docs/GW2_ASSET_CATALOG.md)** (or `frosty://catalog/gw2`) for verified vanilla GW2 paths, fonts, and UI assets.
- Use the 74 unified modding tools documented in **[docs/AI_TOOLS_REFERENCE.md](docs/AI_TOOLS_REFERENCE.md)** via MCP (`FrostyCli mcp`), `FrostyCli batch`/`tool`, or the `FrostyEditor` loopback bridge.
- Always reuse existing GW2 images, fonts, widgets, and systems everywhere possible, ensure any new UI looks 100% native to GW2, never touch base game files or `EAAntiCheat`, and run `project_validate` + `gw2_audit_mod` before `project_build_mod`.
