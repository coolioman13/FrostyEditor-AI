# GitHub Copilot Instructions

Read and strictly follow `AGENTS.md` at the repository root.

When editing C# code in this repository:
- Follow `CodingStandards.cs` (file-scoped namespaces, `m_`/`s_`/`c_` field prefixes, Allman braces, nullable enabled).
- Respect GPL-3.0 licensing (do not copy code from `CadeEvs/FrostyToolsuite`, which is CC BY-NC-ND 4.0).
- Build with `dotnet build FrostyToolsuite.sln --nologo` or `.\build.ps1`.

When creating or editing *Plants vs. Zombies: Garden Warfare 2* (GW2) mods:
- Follow `docs/GW2_MODDING_RULES.md` (reuse existing vanilla GW2 images, fonts, widgets, and systems first; make any new UI look strictly native to GW2; no flat dark corporate UI or generic neon; use `UITextDatabase` via `strings_set`; never modify base game files or `EAAntiCheat`).
- Use `docs/GW2_ASSET_CATALOG.md` and `docs/AI_TOOLS_REFERENCE.md`.
- Always run `project_validate` and `gw2_audit_mod` before `project_build_mod`.
