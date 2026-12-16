using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Frosty.Ai.Core.Codecs;
using Frosty.Ai.Core.Ebx;
using Frosty.Ai.Core.Gw2;
using Frosty.Ai.Core.Mod;
using Frosty.Ai.Core.Project;
using Frosty.Ai.Core.Workspace;
using Frosty.Sdk;
using Frosty.Sdk.IO.LegacyEbx;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Managers.Entries;
using Frosty.Sdk.Managers.Infos;
using Frosty.Sdk.Utils;

namespace Frosty.Ai.Core.Rpc;

public sealed record AiToolDefinition(string Name, string Description, JsonObject InputSchema, Func<JsonObject, JsonNode?> Handler);

/// <summary>
/// Unified registry of all AI-friendly Frosty Editor operations.
/// Shared identically by FrostyCli, the MCP stdio server, batch script execution, and the GUI live AI bridge.
/// </summary>
public sealed class AiToolDispatcher
{
    public static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private static JsonNode? ToNode(object? value) =>
        value is null ? null : JsonNode.Parse(JsonSerializer.Serialize(value, CompactJson));

    public ModWorkspace Workspace { get; }
    public EbxEditorService Ebx { get; }
    public ModBuilderService Mod { get; }
    public Gw2AssistantService Gw2 { get; }

    private readonly Dictionary<string, AiToolDefinition> m_tools = new(StringComparer.OrdinalIgnoreCase);

    public AiToolDispatcher(ModWorkspace inWorkspace)
    {
        Workspace = inWorkspace;
        Ebx = new EbxEditorService(inWorkspace);
        Mod = new ModBuilderService(inWorkspace);
        Gw2 = new Gw2AssistantService(inWorkspace, Ebx);
        RegisterAll();
    }

    public IReadOnlyList<AiToolDefinition> ListTools() => m_tools.Values.OrderBy(t => t.Name).ToList();

    public JsonObject CallTool(string name, JsonObject? args = null)
    {
        args ??= new JsonObject();
        if (!m_tools.TryGetValue(name.Trim(), out AiToolDefinition? def))
        {
            return new JsonObject { ["ok"] = false, ["error"] = $"Unknown tool '{name}'." };
        }
        try
        {
            JsonNode? result = Workspace.WithLock(() => def.Handler(args));
            return new JsonObject { ["ok"] = true, ["tool"] = def.Name, ["data"] = result };
        }
        catch (Exception ex)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["tool"] = def.Name,
                ["error"] = ex.Message,
                ["errorType"] = ex.GetType().Name
            };
        }
    }

    public JsonObject RunBatch(JsonArray calls, bool stopOnError = true)
    {
        JsonArray results = new();
        bool allOk = true;
        for (int i = 0; i < calls.Count; i++)
        {
            JsonObject call = calls[i]?.AsObject() ?? new JsonObject();
            string tool = call["tool"]?.GetValue<string>() ?? string.Empty;
            JsonObject args = call["args"]?.AsObject() ?? new JsonObject();
            JsonObject res = CallTool(tool, args);
            res["step"] = i;
            results.Add(res);
            if (res["ok"]?.GetValue<bool>() != true)
            {
                allOk = false;
                if (stopOnError) break;
            }
        }
        return new JsonObject { ["ok"] = allOk, ["count"] = results.Count, ["results"] = results };
    }

    private void Reg(string name, string desc, object schemaProps, string[]? required, Func<JsonObject, JsonNode?> handler)
    {
        JsonObject schema = new()
        {
            ["type"] = "object",
            ["properties"] = ToNode(schemaProps) ?? new JsonObject()
        };
        if (required is { Length: > 0 })
        {
            schema["required"] = new JsonArray(required.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray());
        }
        m_tools[name] = new AiToolDefinition(name, desc, schema, handler);
    }

    private static string ReqStr(JsonObject a, string k) =>
        a[k]?.GetValue<string>() ?? throw new ArgumentException($"Missing required argument '{k}'.");
    private static string? OptStr(JsonObject a, string k, string? def = null) =>
        a[k] is JsonNode n ? n.GetValue<string>() : def;
    private static int OptInt(JsonObject a, string k, int def = 0) =>
        a[k] is JsonNode n ? int.Parse(n.ToJsonString(), CultureInfo.InvariantCulture) : def;
    private static bool OptBool(JsonObject a, string k, bool def = false) =>
        a[k] is JsonNode n ? n.GetValueKind() switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => bool.Parse(n.GetValue<string>()) } : def;
    private static List<string>? OptStrList(JsonObject a, string k) =>
        a[k] is JsonArray arr ? arr.Where(x => x is not null).Select(x => x!.GetValue<string>()).ToList() : null;

    private static object Str(string d) => new { type = "string", description = d };
    private static object Int(string d) => new { type = "integer", description = d };
    private static object Bool(string d) => new { type = "boolean", description = d };
    private static object StrArr(string d) => new { type = "array", items = new { type = "string" }, description = d };
    private static object Any(string d) => new { description = d };

    private void RegisterAll()
    {
        // --- Game & Workspace ---
        Reg("game_info", "Return current loaded game profile, asset counts, SDK/offline mode, and active project summary.", new { }, null, _ => GetStatusJson());

        Reg("profile_list", "List available Frosty game profile JSON files.", new
        {
            baseDir = Str("Optional base directory containing Profiles/.")
        }, null, a =>
        {
            string dir = Path.Combine(OptStr(a, "baseDir") ?? ModWorkspace.FindDefaultBaseDirectory(), "Profiles");
            JsonArray arr = new();
            if (Directory.Exists(dir))
            {
                foreach (string f in Directory.EnumerateFiles(dir, "*.json").OrderBy(x => x))
                {
                    try
                    {
                        JsonObject? jo = JsonNode.Parse(File.ReadAllText(f))?.AsObject();
                        arr.Add(new JsonObject
                        {
                            ["file"] = Path.GetFileName(f),
                            ["name"] = jo?["Name"]?.DeepClone(),
                            ["displayName"] = jo?["DisplayName"]?.DeepClone(),
                            ["internalName"] = jo?["InternalName"]?.DeepClone(),
                            ["frostbiteVersion"] = jo?["FrostbiteVersion"]?.DeepClone(),
                            ["ebxVersion"] = jo?["EbxVersion"]?.DeepClone()
                        });
                    }
                    catch { }
                }
            }
            return new JsonObject { ["profilesDir"] = dir, ["profiles"] = arr };
        });

        Reg("load_game", "Load a Frostbite game directory or executable (read-only). Uses lossless offline EBX v2/v4 mode when no TypeSDK DLL is present (no memory dump required).", new
        {
            gamePath = Str("Path to game folder or executable (e.g. GW2.Main_Win64_Retail.exe)."),
            baseDir = Str("Optional base directory for Profiles/, Caches/, Sdk/."),
            sdkPath = Str("Optional path to a TypeSDK DLL."),
            initFsKey = Str("Optional 16-byte initfs key file path."),
            bundleKey = Str("Optional 16-byte bundle key file path."),
            casKey = Str("Optional 16384-byte cas key file path.")
        }, new[] { "gamePath" }, a =>
        {
            Workspace.LoadGame(ReqStr(a, "gamePath"), OptStr(a, "baseDir"), OptStr(a, "sdkPath"),
                OptStr(a, "initFsKey"), OptStr(a, "bundleKey"), OptStr(a, "casKey"));
            return GetStatusJson();
        });

        Reg("generate_schema", "Scan unstripped EBX v2/v4 headers on disk to build and cache the full merged type/field/enum schema catalog (enables creating any type from scratch without a TypeSDK DLL).", new
        {
            maxAssets = Int("Optional limit on assets to scan (0 = scan all and persist cache)."),
            forceRebuild = Bool("Force rebuild even if cache exists.")
        }, null, a =>
        {
            int count = Workspace.BuildSchemaCatalog(OptInt(a, "maxAssets", 0), OptBool(a, "forceRebuild", false));
            return new JsonObject { ["typeCount"] = count, ["cachePath"] = Workspace.SchemaCachePath, ["fullyBuilt"] = Workspace.IsSchemaFullyBuilt };
        });

        Reg("build_reference_index", "Build and cache forward/reverse EBX dependency index for instant get_dependents queries.", new
        {
            forceRebuild = Bool("Force rebuild even if cache exists.")
        }, null, a =>
        {
            Workspace.EnsureReferenceIndex(OptBool(a, "forceRebuild", false));
            return new JsonObject { ["indexedAssets"] = Workspace.References.IndexedAssetCount, ["cachePath"] = Workspace.ReferenceCachePath };
        });

        // --- Project ---
        Reg("project_new", "Create and open a new git-friendly Frosty AI mod project directory.", new
        {
            dir = Str("Directory path for the new project."),
            title = Str("Mod display title."),
            author = Str("Author name.")
        }, new[] { "dir", "title" }, a =>
        {
            AiProject p = Workspace.NewProject(ReqStr(a, "dir"), ReqStr(a, "title"), OptStr(a, "author") ?? "AI Modder");
            return new JsonObject { ["dir"] = p.BasePath, ["manifest"] = p.ManifestPath, ["title"] = p.Details.Title };
        });

        Reg("project_open", "Open an existing Frosty AI project directory (or project.json).", new
        {
            dir = Str("Project directory or project.json path.")
        }, new[] { "dir" }, a =>
        {
            AiProject p = Workspace.OpenProject(ReqStr(a, "dir"));
            return ProjectSummaryJson(p);
        });

        Reg("project_save", "Save the currently open project manifest.", new { }, null, _ =>
        {
            Workspace.SaveProject();
            return new JsonObject { ["saved"] = true, ["manifest"] = Workspace.Project?.ManifestPath };
        });

        Reg("project_status", "Show details and modified/added asset lists of the active project.", new { }, null, _ =>
            ProjectSummaryJson(Workspace.RequireProject()));

        Reg("project_set_details", "Update mod metadata (title, author, category, version, description, modPageLink, icon, screenshots).", new
        {
            title = Str("Title."),
            author = Str("Author."),
            category = Str("Category."),
            version = Str("Version string."),
            description = Str("Description."),
            modPageLink = Str("URL."),
            icon = Str("Relative path to icon image inside project."),
            notes = Str("Developer/AI notes stored in metadata.")
        }, null, a =>
        {
            AiProject p = Workspace.RequireProject();
            Workspace.PushUndoCheckpoint();
            if (OptStr(a, "title") is string t) p.Details.Title = t;
            if (OptStr(a, "author") is string au) p.Details.Author = au;
            if (OptStr(a, "category") is string c) p.Details.Category = c;
            if (OptStr(a, "version") is string v) p.Details.Version = v;
            if (OptStr(a, "description") is string d) p.Details.Description = d;
            if (OptStr(a, "modPageLink") is string l) p.Details.ModPageLink = l;
            if (OptStr(a, "icon") is string ic) p.Icon = ic;
            if (OptStr(a, "notes") is string nt) p.Metadata.Notes = nt;
            p.Save();
            Workspace.NotifyChanged("project_details");
            return ProjectSummaryJson(p);
        });

        Reg("project_revert", "Revert/remove an EBX, RES, Chunk, FsFile, or Bundle entry from the active project.", new
        {
            kind = Str("One of: ebx, res, chunk, fsfile, bundle."),
            name = Str("Asset path, chunk GUID, or bundle name.")
        }, new[] { "kind", "name" }, a =>
            new JsonObject { ["reverted"] = Workspace.RevertAsset(ReqStr(a, "kind"), ReqStr(a, "name")) });

        Reg("project_undo", "Undo the last project modification checkpoint.", new { }, null, _ =>
            new JsonObject { ["undone"] = Workspace.Undo() });

        Reg("project_redo", "Redo the previously undone project modification.", new { }, null, _ =>
            new JsonObject { ["redone"] = Workspace.Redo() });

        Reg("project_validate", "Validate all modified/added EBX assets (pointers, GUID collisions, bundle assignment, binary round-trip).", new
        {
            checkRoundTrip = Bool("Re-serialize and re-parse each modified EBX (default true).")
        }, null, a =>
        {
            AiProject p = Workspace.RequireProject();
            bool rt = OptBool(a, "checkRoundTrip", true);
            JsonArray results = new();
            bool valid = true;
            foreach (ProjectEbxEntry e in p.Ebx)
            {
                if (!e.IsModified) continue;
                JsonObject r = Ebx.Validate(e.Name, rt);
                if (r["valid"]?.GetValue<bool>() != true) valid = false;
                results.Add(r);
            }
            return new JsonObject { ["valid"] = valid, ["checked"] = results.Count, ["results"] = results };
        });

        Reg("project_diff", "Return semantic diffs for all modified EBX assets in the active project.", new { }, null, _ =>
        {
            AiProject p = Workspace.RequireProject();
            JsonArray diffs = new();
            foreach (ProjectEbxEntry e in p.Ebx) diffs.Add(Ebx.Diff(e.Name));
            return new JsonObject { ["count"] = diffs.Count, ["diffs"] = diffs };
        });

        // --- Discovery & Search ---
        Reg("search_ebx", "Search EBX assets by name substring/regex, type, inheritance baseType, folder prefix, bundle, or modified/added status.", new
        {
            query = Str("Substring or regex matching asset path."),
            type = Str("Exact EBX root type name (or subclass if includeSubclasses=true)."),
            includeSubclasses = Bool("Include subclasses of 'type' (requires schema catalog)."),
            pathPrefix = Str("Path prefix filter (e.g. gameplay/kits/)."),
            bundle = Str("Bundle name filter."),
            modifiedOnly = Bool("Only return modified/added project assets."),
            addedOnly = Bool("Only return newly added project assets."),
            regex = Bool("Interpret query as regex."),
            limit = Int("Max results (default 50)."),
            offset = Int("Pagination offset (default 0).")
        }, null, a => SearchEbx(a));

        Reg("search_res", "Search RES resources by name, ResourceType, RID, or bundle.", new
        {
            query = Str("Substring matching resource name."),
            resType = Str("ResourceType name (e.g. Texture, MeshSet, AtlasTexture, SwfMovie, UITtfFontFile)."),
            rid = Str("Hex ResourceRid filter."),
            bundle = Str("Bundle name filter."),
            limit = Int("Max results (default 50)."),
            offset = Int("Pagination offset.")
        }, null, a => SearchRes(a));

        Reg("search_chunks", "Search chunks by GUID prefix, size range, bundle, or superbundle.", new
        {
            query = Str("GUID substring."),
            bundle = Str("Bundle name filter."),
            superBundle = Str("SuperBundle name filter."),
            minSize = Int("Minimum uncompressed bytes."),
            maxSize = Int("Maximum uncompressed bytes."),
            limit = Int("Max results (default 50).")
        }, null, a => SearchChunks(a));

        Reg("search_ebx_content", "Scan EBX string tables or raw bytes for a text/regex/GUID across a filtered slice of EBX assets.", new
        {
            query = Str("Text, regex, or GUID to find."),
            pathPrefix = Str("Optional folder prefix to narrow scan."),
            type = Str("Optional EBX root type filter."),
            regex = Bool("Treat query as regex."),
            limit = Int("Max hits (default 40)."),
            maxScan = Int("Max EBX assets to scan (default 5000, 0 = unlimited).")
        }, new[] { "query" }, a =>
            Gw2.SearchEbxContent(ReqStr(a, "query"), OptStr(a, "pathPrefix"), OptStr(a, "type"),
                OptBool(a, "regex", false), OptInt(a, "limit", 40), OptInt(a, "maxScan", 5000)));

        Reg("list_folders", "List immediate child folders and asset counts under an EBX folder path.", new
        {
            prefix = Str("Folder prefix (empty for root)."),
            limit = Int("Max folders (default 100).")
        }, null, a => ListFolders(OptStr(a, "prefix") ?? string.Empty, OptInt(a, "limit", 100)));

        Reg("list_superbundles", "List all SuperBundles in the loaded game.", new
        {
            query = Str("Optional substring filter.")
        }, null, a =>
        {
            Workspace.RequireGame();
            string q = OptStr(a, "query") ?? string.Empty;
            JsonArray arr = new();
            foreach (SuperBundleInstallChunk sb in FileSystemManager.EnumerateSuperBundleInstallChunks()
                .Where(s => string.IsNullOrEmpty(q) || s.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => s.Name))
            {
                arr.Add(new JsonObject
                {
                    ["name"] = sb.Name,
                    ["id"] = sb.Id,
                    ["bundleCount"] = sb.BundleMapping.Count
                });
            }
            return new JsonObject { ["count"] = arr.Count, ["superBundles"] = arr };
        });

        Reg("list_bundles", "Search and list bundles in the loaded game and active project.", new
        {
            query = Str("Optional substring filter."),
            superBundle = Str("Optional SuperBundle filter."),
            limit = Int("Max results (default 100).")
        }, null, a =>
        {
            Workspace.RequireGame();
            string q = OptStr(a, "query") ?? string.Empty;
            string sb = OptStr(a, "superBundle") ?? string.Empty;
            int limit = OptInt(a, "limit", 100);
            JsonArray arr = new();
            foreach (BundleInfo b in AssetManager.EnumerateBundleInfos()
                .Where(x => (string.IsNullOrEmpty(q) || x.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) &&
                            (string.IsNullOrEmpty(sb) || x.Parent.Name.Equals(sb, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(x => x.Name).Take(limit))
            {
                arr.Add(new JsonObject { ["name"] = b.Name, ["id"] = b.Id, ["superBundle"] = b.Parent.Name });
            }
            if (Workspace.Project is not null)
            {
                foreach (ProjectBundleEntry pb in Workspace.Project.Bundles
                    .Where(x => string.IsNullOrEmpty(q) || x.Name.Contains(q, StringComparison.OrdinalIgnoreCase)))
                {
                    arr.Add(new JsonObject { ["name"] = pb.Name, ["superBundle"] = pb.SuperBundle, ["isAdded"] = true });
                }
            }
            return new JsonObject { ["count"] = arr.Count, ["bundles"] = arr };
        });

        Reg("get_bundle_contents", "List EBX, RES, and Chunk assets belonging to a specific bundle.", new
        {
            bundle = Str("Bundle name."),
            limit = Int("Max entries per asset category (default 200).")
        }, new[] { "bundle" }, a =>
        {
            Workspace.RequireGame();
            int bid = Workspace.ResolveBundleIds(new[] { ReqStr(a, "bundle") }).First();
            int lim = OptInt(a, "limit", 200);
            JsonArray ebx = new(AssetManager.EnumerateEbxAssetEntries().Where(e => e.Bundles.Contains(bid)).Take(lim)
                .Select(e => (JsonNode?)new JsonObject { ["name"] = e.Name, ["type"] = e.Type }).ToArray());
            JsonArray res = new(AssetManager.EnumerateResAssetEntries().Where(r => r.Bundles.Contains(bid)).Take(lim)
                .Select(r => (JsonNode?)new JsonObject { ["name"] = r.Name, ["resType"] = r.ResType.ToString() }).ToArray());
            JsonArray chk = new(AssetManager.EnumerateChunkAssetEntries().Where(c => c.Bundles.Contains(bid)).Take(lim)
                .Select(c => (JsonNode?)c.Id.ToString("D")).ToArray());
            return new JsonObject { ["bundle"] = ReqStr(a, "bundle"), ["bundleId"] = bid, ["ebx"] = ebx, ["res"] = res, ["chunks"] = chk };
        });

        Reg("get_asset_info", "Get full metadata, bundles, dependencies, and project status for an EBX, RES, or Chunk.", new
        {
            kind = Str("ebx, res, or chunk (default ebx)."),
            name = Str("Asset path, RES RID hex, or chunk GUID.")
        }, new[] { "name" }, a => GetAssetInfo(OptStr(a, "kind") ?? "ebx", ReqStr(a, "name")));

        Reg("get_references", "List all forward EBX dependencies of an EBX asset.", new
        {
            name = Str("EBX path or GUID.")
        }, new[] { "name" }, a =>
        {
            DynamicEbxDocument doc = Workspace.LoadEbxDocument(ReqStr(a, "name"));
            JsonArray arr = new();
            foreach (Guid g in doc.GetExternalDependencies())
            {
                string? n = Workspace.ResolveEbxNameByGuid(g);
                EbxAssetEntry? ve = n is not null && AssetManager.IsInitialized ? AssetManager.GetEbxAssetEntry(n) : null;
                arr.Add(new JsonObject { ["guid"] = g.ToString("D"), ["name"] = n, ["type"] = ve?.Type });
            }
            return new JsonObject { ["name"] = ReqStr(a, "name").ToLowerInvariant(), ["count"] = arr.Count, ["references"] = arr };
        });

        Reg("get_dependents", "List all EBX assets that reference the given EBX asset (auto-builds cached reference index if needed).", new
        {
            name = Str("EBX path or GUID."),
            limit = Int("Max results (default 100).")
        }, new[] { "name" }, a =>
        {
            Workspace.RequireGame();
            (Guid pg, _, string resolved) = Workspace.ResolveEbxGuidsByName(ReqStr(a, "name"))
                ?? throw new FileNotFoundException($"EBX not found: {ReqStr(a, "name")}");
            Workspace.EnsureReferenceIndex(false);
            int lim = OptInt(a, "limit", 100);
            IReadOnlyList<Guid> rev = Workspace.References.GetVanillaDependents(pg);
            JsonArray arr = new();
            foreach (Guid g in rev.Take(lim))
            {
                EbxAssetEntry? ve = AssetManager.GetEbxAssetEntry(g);
                arr.Add(new JsonObject { ["guid"] = g.ToString("D"), ["name"] = ve?.Name, ["type"] = ve?.Type });
            }
            return new JsonObject { ["name"] = resolved, ["totalCount"] = rev.Count, ["dependents"] = arr };
        });

        Reg("list_types", "Search Frostbite EBX types in the schema catalog (or live EBX root types if schema not yet built).", new
        {
            query = Str("Substring filter."),
            baseType = Str("Only types deriving from baseType."),
            kind = Str("Optional filter: Class, Struct, Enum."),
            limit = Int("Max results (default 100).")
        }, null, a => ListTypes(a));

        Reg("get_type_info", "Inspect fields, inheritance chain, derived types, sizes, or enum values of a Frostbite EBX type.", new
        {
            type = Str("Type name."),
            sampleFrom = Str("Optional EBX path to pull the type schema from if the full catalog hasn't been built yet.")
        }, new[] { "type" }, a => GetTypeInfo(ReqStr(a, "type"), OptStr(a, "sampleFrom")));

        // --- EBX Editing ---
        Reg("ebx_read", "Read an EBX asset as structured JSON (supports summaryOnly, instanceId/Index/Type, fieldPath, maxDepth, arrayLimit/Offset).", new
        {
            name = Str("EBX path or GUID."),
            instanceId = Str("Optional instance GUID/ID."),
            instanceIndex = Int("Optional 0-based instance index."),
            instanceType = Str("Optional instance type substring filter."),
            fieldPath = Str("Optional dot/bracket field path (when 1 instance selected)."),
            summaryOnly = Bool("Return only instance list without full fields (ideal for huge blueprints)."),
            maxDepth = Int("Max nesting depth (default 16)."),
            arrayLimit = Int("Max items per array (default 200, 0 = all)."),
            arrayOffset = Int("Start offset for arrays (default 0)."),
            vanilla = Bool("Read original unmodded vanilla asset instead of project overlay.")
        }, new[] { "name" }, a => Ebx.Read(ReqStr(a, "name"), OptStr(a, "instanceId"),
            a.ContainsKey("instanceIndex") ? OptInt(a, "instanceIndex") : null,
            OptStr(a, "instanceType"), OptStr(a, "fieldPath"), OptBool(a, "summaryOnly", false),
            OptInt(a, "maxDepth", 16), OptInt(a, "arrayLimit", 200), OptInt(a, "arrayOffset", 0), true, OptBool(a, "vanilla", false)));

        Reg("ebx_patch", "Apply atomic edits to an EBX asset. Ops: set, set_cstring, set_enum, set_hash, set_pointer, set_resource_ref, add_item, insert_item, remove_item, move_item, clear_array, add_instance, clone_instance, remove_instance. Validates binary compilation before saving.", new
        {
            name = Str("EBX path."),
            operations = new { type = "array", description = "Array of operation objects with 'op' and op-specific fields." },
            dryRun = Bool("Validate and compile without saving to project.")
        }, new[] { "name", "operations" }, a => Ebx.Patch(ReqStr(a, "name"), a["operations"]!.AsArray(), OptBool(a, "dryRun", false)));

        Reg("ebx_create", "Create a brand-new EBX asset of any schema type from scratch with deterministic GUIDs.", new
        {
            name = Str("New lowercase EBX path."),
            type = Str("Root EBX class type name."),
            bundles = StrArr("Bundle names to add the new EBX to."),
            fields = Any("Optional JSON object of initial root instance fields.")
        }, new[] { "name", "type" }, a => Ebx.Create(ReqStr(a, "name"), ReqStr(a, "type"), OptStrList(a, "bundles"), null, null, a["fields"] as JsonObject));

        Reg("ebx_duplicate", "Deep-duplicate an EBX asset (and optionally linked RES/Chunks and a recursive subtree) with fresh GUIDs/ResRids/ChunkIds/H32s and automatic pointer rewiring.", new
        {
            source = Str("Source EBX path."),
            target = Str("New destination EBX path."),
            duplicateLinkedRes = Bool("Duplicate linked RES (Texture/MeshSet/AtlasTexture) and its chunks (default true)."),
            copyBundles = Bool("Copy source EBX's bundle memberships (default true)."),
            bundles = StrArr("Explicit destination bundle names (overrides copyBundles)."),
            recursive = Bool("Recursively duplicate dependencies matching recursivePathPrefix."),
            recursivePathPrefix = Str("Path prefix restricting which dependencies are cloned in recursive mode."),
            maxRecursiveAssets = Int("Safety cap on recursive duplicates (default 25).")
        }, new[] { "source", "target" }, a => Ebx.Duplicate(ReqStr(a, "source"), ReqStr(a, "target"),
            OptBool(a, "duplicateLinkedRes", true), OptBool(a, "copyBundles", true), OptStrList(a, "bundles"),
            OptBool(a, "recursive", false), OptStr(a, "recursivePathPrefix"), OptInt(a, "maxRecursiveAssets", 25)));

        Reg("ebx_export", "Export an EBX asset to a file as json, dbx, or raw ebx binary.", new
        {
            name = Str("EBX path."),
            output = Str("Destination file path."),
            format = Str("json (default), dbx, or ebx."),
            vanilla = Bool("Export vanilla version instead of project overlay.")
        }, new[] { "name", "output" }, a =>
        {
            string name = ReqStr(a, "name");
            string outPath = Path.GetFullPath(ReqStr(a, "output"));
            string fmt = (OptStr(a, "format") ?? "json").ToLowerInvariant();
            bool vanilla = OptBool(a, "vanilla", false);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            DynamicEbxDocument doc = Workspace.LoadEbxDocument(name, vanilla);
            if (fmt == "json") File.WriteAllText(outPath, doc.ToJsonString(true, true));
            else if (fmt == "dbx") File.WriteAllText(outPath, doc.ToDbxXml());
            else if (fmt == "ebx") File.WriteAllBytes(outPath, doc.ToBytes(Workspace.Schema));
            else throw new ArgumentException($"Unsupported export format '{fmt}'.");
            return new JsonObject { ["output"] = outPath, ["format"] = fmt, ["bytes"] = new FileInfo(outPath).Length };
        });

        Reg("ebx_import", "Import a .ebx.json or raw .ebx file into the active project as modified/added.", new
        {
            name = Str("Target EBX path."),
            input = Str("Source .json or .ebx file path.")
        }, new[] { "name", "input" }, a =>
        {
            string input = Path.GetFullPath(ReqStr(a, "input"));
            DynamicEbxDocument doc = input.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? DynamicEbxDocument.FromJsonString(File.ReadAllText(input), Workspace.Schema)
                : DynamicEbxDocument.FromBytes(File.ReadAllBytes(input), Workspace.ResolveEbxNameByGuid);
            _ = doc.ToBytes(Workspace.Schema);
            ProjectEbxEntry pe = Workspace.SaveEbxDocument(ReqStr(a, "name"), doc);
            return new JsonObject { ["name"] = pe.Name, ["isAdded"] = pe.IsAdded, ["file"] = pe.File };
        });

        Reg("ebx_diff", "Compute semantic field-level diff between vanilla EBX and modified project EBX.", new
        {
            name = Str("EBX path.")
        }, new[] { "name" }, a => Ebx.Diff(ReqStr(a, "name")));

        Reg("ebx_validate", "Validate an EBX asset's pointers, GUID uniqueness, bundle membership, and binary round-trip.", new
        {
            name = Str("EBX path."),
            checkRoundTrip = Bool("Default true.")
        }, new[] { "name" }, a => Ebx.Validate(ReqStr(a, "name"), OptBool(a, "checkRoundTrip", true)));

        Reg("ebx_connections_list", "List PropertyConnections, EventConnections, and LinkConnections on a Blueprint/DataBusData with resolved names.", new
        {
            name = Str("EBX path."),
            instanceId = Str("Optional bus instance ID (defaults to first instance with connections).")
        }, new[] { "name" }, a => Ebx.ListConnections(ReqStr(a, "name"), OptStr(a, "instanceId")));

        Reg("ebx_connection_add", "Add a PropertyConnection, EventConnection, or LinkConnection (automatically hashes readable names like 'In', 'Out', 'OnEnter').", new
        {
            name = Str("EBX path."),
            kind = Str("property, event, or link."),
            sourceInstanceId = Str("Source instance ID."),
            targetInstanceId = Str("Target instance ID."),
            sourceField = Str("Source field/event name or 0x hex hash."),
            targetField = Str("Target field/event name or 0x hex hash."),
            busInstanceId = Str("Optional bus instance ID."),
            flags = Int("PropertyConnection flags (default 1)."),
            targetType = Str("EventConnectionTargetType enum (default EventConnectionTargetType_ClientAndServer).")
        }, new[] { "name", "kind", "sourceInstanceId", "targetInstanceId", "sourceField", "targetField" }, a =>
            Ebx.AddConnection(ReqStr(a, "name"), ReqStr(a, "kind"), ReqStr(a, "sourceInstanceId"),
                ReqStr(a, "targetInstanceId"), ReqStr(a, "sourceField"), ReqStr(a, "targetField"),
                OptStr(a, "busInstanceId"), (uint)OptInt(a, "flags", 0),
                OptStr(a, "targetType") ?? "EventConnectionTargetType_ClientAndServer"));

        Reg("ebx_connection_remove", "Remove a Property/Event/Link connection by index.", new
        {
            name = Str("EBX path."),
            kind = Str("property, event, or link."),
            index = Int("0-based index in the connection array."),
            busInstanceId = Str("Optional bus instance ID.")
        }, new[] { "name", "kind", "index" }, a =>
            Ebx.RemoveConnection(ReqStr(a, "name"), ReqStr(a, "kind"), OptInt(a, "index"), OptStr(a, "busInstanceId")));

        // --- RES & Chunks ---
        Reg("res_export", "Export raw uncompressed RES bytes (and optional 16-byte ResMeta hex).", new
        {
            name = Str("RES path or hex RID."),
            output = Str("Destination file path."),
            prependMeta = Bool("Prepend the 16-byte ResMeta before the payload (default false)."),
            vanilla = Bool("Export vanilla version.")
        }, new[] { "name", "output" }, a =>
        {
            (byte[] data, uint rt, ulong rid, byte[] meta, string resolved) = Workspace.LoadRes(ReqStr(a, "name"), OptBool(a, "vanilla", false));
            string outPath = Path.GetFullPath(ReqStr(a, "output"));
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            using (FileStream fs = File.Create(outPath))
            {
                if (OptBool(a, "prependMeta", false)) fs.Write(meta);
                fs.Write(data);
            }
            return new JsonObject { ["name"] = resolved, ["output"] = outPath, ["bytes"] = data.Length, ["resType"] = ((ResourceType)rt).ToString(), ["resRid"] = rid.ToString("X16"), ["resMetaHex"] = Convert.ToHexString(meta) };
        });

        Reg("res_import", "Import raw uncompressed RES bytes into the active project (replacing existing or adding new).", new
        {
            name = Str("RES path."),
            input = Str("Source file path."),
            resType = Str("Optional ResourceType name (required when adding new)."),
            resRid = Str("Optional hex ResourceRid (auto-generated when adding new)."),
            resMetaHex = Str("Optional 32-char hex ResMeta (preserved from existing if omitted)."),
            bundles = StrArr("Optional bundles to add this RES to.")
        }, new[] { "name", "input" }, a =>
        {
            string name = ReqStr(a, "name").ToLowerInvariant();
            byte[] data = File.ReadAllBytes(Path.GetFullPath(ReqStr(a, "input")));
            ResAssetEntry? existing = AssetManager.IsInitialized ? AssetManager.GetResAssetEntry(name) : null;
            uint rt = existing is not null ? (uint)existing.ResType : (uint)Enum.Parse<ResourceType>(ReqStr(a, "resType"), true);
            ulong rid = existing is not null ? existing.ResRid : (OptStr(a, "resRid") is string rs ? ulong.Parse(rs.Replace("0x", ""), NumberStyles.HexNumber) : Utils.GenerateResourceId());
            byte[] meta = OptStr(a, "resMetaHex") is string mh ? Convert.FromHexString(mh) : (existing?.ResMeta ?? new byte[16]);
            ProjectResEntry pe = Workspace.SaveRes(name, data, rt, rid, meta, existing is null);
            if (OptStrList(a, "bundles") is List<string> bl)
            {
                foreach (string b in bl) if (!pe.AddedBundles.Contains(b, StringComparer.OrdinalIgnoreCase)) pe.AddedBundles.Add(b);
                Workspace.SaveProject();
            }
            return new JsonObject { ["name"] = pe.Name, ["bytes"] = data.Length, ["resRid"] = rid.ToString("X16"), ["isAdded"] = pe.IsAdded };
        });

        Reg("chunk_export", "Export raw uncompressed chunk bytes to a file.", new
        {
            id = Str("Chunk GUID."),
            output = Str("Destination file path."),
            vanilla = Bool("Export vanilla version.")
        }, new[] { "id", "output" }, a =>
        {
            Guid id = Guid.Parse(ReqStr(a, "id"));
            byte[] data = Workspace.LoadChunk(id, OptBool(a, "vanilla", false));
            string outPath = Path.GetFullPath(ReqStr(a, "output"));
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllBytes(outPath, data);
            return new JsonObject { ["id"] = id.ToString("D"), ["output"] = outPath, ["bytes"] = data.Length };
        });

        Reg("chunk_import", "Import raw uncompressed chunk bytes into the active project (replacing existing or adding new).", new
        {
            id = Str("Chunk GUID (omit or pass 'new' to generate a new GUID)."),
            input = Str("Source file path."),
            h32 = Int("Optional h32 hash."),
            firstMip = Int("Optional firstMip (-1 for non-texture chunks)."),
            bundles = StrArr("Optional bundles to add the chunk to."),
            superBundles = StrArr("Optional superbundles to add the chunk to (e.g. Win32/commonchunks).")
        }, new[] { "input" }, a =>
        {
            string? idStr = OptStr(a, "id");
            Guid id = (string.IsNullOrEmpty(idStr) || idStr.Equals("new", StringComparison.OrdinalIgnoreCase)) ? Guid.NewGuid() : Guid.Parse(idStr);
            byte[] data = File.ReadAllBytes(Path.GetFullPath(ReqStr(a, "input")));
            ChunkAssetEntry? existing = AssetManager.IsInitialized ? AssetManager.GetChunkAssetEntry(id) : null;
            ProjectChunkEntry pc = Workspace.SaveChunk(id, data, OptInt(a, "h32", 0), OptInt(a, "firstMip", -1), 0, (uint)data.Length, 0, 0, existing is null);
            if (OptStrList(a, "bundles") is List<string> bl)
                foreach (string b in bl) if (!pc.AddedBundles.Contains(b, StringComparer.OrdinalIgnoreCase)) pc.AddedBundles.Add(b);
            if (OptStrList(a, "superBundles") is List<string> sbl)
                foreach (string s in sbl) if (!pc.AddedSuperBundles.Contains(s, StringComparer.OrdinalIgnoreCase)) pc.AddedSuperBundles.Add(s);
            Workspace.SaveProject();
            return new JsonObject { ["id"] = id.ToString("D"), ["bytes"] = data.Length, ["isAdded"] = pc.IsAdded };
        });

        // --- Textures, Meshes, Atlas, Sound, InitFs ---
        Reg("texture_info", "Inspect Frostbite 2014 Texture RES header (dimensions, format, mips, firstMip, chunkId, textureGroup).", new
        {
            name = Str("Texture asset path (same as TextureAsset EBX or Texture RES).")
        }, new[] { "name" }, a =>
        {
            (byte[] data, _, ulong rid, byte[] meta, string resolved) = Workspace.LoadRes(ReqStr(a, "name"));
            FrostbiteTextureHeader h = TextureCodec.ParseHeader(data);
            return new JsonObject
            {
                ["name"] = resolved,
                ["resRid"] = rid.ToString("X16"),
                ["resMetaHex"] = Convert.ToHexString(meta),
                ["textureType"] = h.TextureTypeName,
                ["pixelFormat"] = h.PixelFormatName,
                ["pixelFormatCode"] = h.PixelFormat,
                ["width"] = h.Width,
                ["height"] = h.Height,
                ["depth"] = h.Depth,
                ["sliceCount"] = h.SliceCount,
                ["mipCount"] = h.MipCount,
                ["firstMip"] = h.FirstMip,
                ["flags"] = $"0x{h.Flags:X4}",
                ["chunkId"] = h.ChunkId.ToString("D"),
                ["chunkSize"] = h.ChunkSize,
                ["assetNameHash"] = $"0x{h.AssetNameHash:X8}",
                ["textureGroup"] = h.TextureGroup,
                ["mipSizes"] = new JsonArray(h.MipSizes.Take(h.MipCount).Select(m => (JsonNode?)JsonValue.Create(m)).ToArray())
            };
        });

        Reg("texture_export", "Export a GW2 Texture to .png (for visual inspection!) or .dds (raw GPU mip chain).", new
        {
            name = Str("Texture asset path."),
            output = Str("Output .png or .dds file path."),
            mipLevel = Int("Mip level for PNG export (default 0)."),
            vanilla = Bool("Export vanilla texture.")
        }, new[] { "name", "output" }, a =>
        {
            bool vanilla = OptBool(a, "vanilla", false);
            (byte[] resData, _, _, _, string resolved) = Workspace.LoadRes(ReqStr(a, "name"), vanilla);
            FrostbiteTextureHeader h = TextureCodec.ParseHeader(resData);
            byte[] chunkData = Workspace.LoadChunk(h.ChunkId, vanilla);
            string outPath = Path.GetFullPath(ReqStr(a, "output"));
            if (outPath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
            {
                TextureCodec.ExportToDds(h, chunkData, outPath);
            }
            else
            {
                TextureCodec.ExportToPng(h, chunkData, outPath, OptInt(a, "mipLevel", 0));
            }
            return new JsonObject { ["name"] = resolved, ["output"] = outPath, ["width"] = h.Width, ["height"] = h.Height, ["format"] = h.PixelFormatName };
        });

        Reg("texture_import", "Import a .dds or .png image into an existing texture (or a duplicated texture). Remember GW2 Reuse Rule: prefer reusing existing vanilla textures/icons first!", new
        {
            name = Str("Target Texture asset path (must already exist in game or project, or pass template)."),
            input = Str("Input .dds, .png, .jpg, .bmp, or .tga path."),
            template = Str("Optional template texture path if creating a brand-new texture."),
            format = Str("Optional pixel format override (e.g. BC1, BC3, BC5, BC7, RGBA8)."),
            generateMipmaps = Bool("Optional flag to force mipmap generation."),
            newChunk = Bool("Allocate a fresh chunk GUID instead of overwriting existing chunk.")
        }, new[] { "name", "input" }, a =>
        {
            Workspace.RequireProject();
            string name = ReqStr(a, "name").ToLowerInvariant();
            string tplName = OptStr(a, "template") ?? name;
            (byte[] tplRes, uint rt, ulong rid, byte[] meta, _) = Workspace.LoadRes(tplName);
            FrostbiteTextureHeader tpl = TextureCodec.ParseHeader(tplRes);
            uint? fmtCode = OptStr(a, "format") is string fs ? TextureCodec.FindFormatCode(fs) : null;
            bool? genMips = a.ContainsKey("generateMipmaps") ? OptBool(a, "generateMipmaps") : null;
            bool isNewTex = !tplName.Equals(name, StringComparison.OrdinalIgnoreCase);
            Guid? newCid = (isNewTex || OptBool(a, "newChunk", false)) ? Guid.NewGuid() : null;

            TextureCodec.EncodedTextureResult enc = TextureCodec.ImportImage(Path.GetFullPath(ReqStr(a, "input")), name, tpl, fmtCode, genMips, newCid);
            Workspace.PushUndoCheckpoint();
            ulong targetRid = isNewTex ? Utils.GenerateResourceId() : rid;
            ProjectResEntry pre = Workspace.SaveRes(name, enc.ResBytes, rt, targetRid, meta, isNewTex, checkpoint: false);
            ProjectChunkEntry pce = Workspace.SaveChunk(enc.Header.ChunkId, enc.ChunkBytes, enc.H32, enc.Header.FirstMip,
                enc.LogicalOffset, enc.LogicalSize, enc.RangeStart, enc.RangeEnd, newCid.HasValue, checkpoint: false);
            if (isNewTex && AssetManager.IsInitialized && AssetManager.GetResAssetEntry(tplName) is ResAssetEntry tre)
            {
                foreach (int bid in tre.Bundles)
                {
                    string bn = Workspace.GetBundleName(bid);
                    if (!pre.AddedBundles.Contains(bn)) pre.AddedBundles.Add(bn);
                    if (!pce.AddedBundles.Contains(bn)) pce.AddedBundles.Add(bn);
                }
            }
            Workspace.SaveProject();
            return new JsonObject
            {
                ["name"] = name,
                ["width"] = enc.Header.Width,
                ["height"] = enc.Header.Height,
                ["format"] = enc.Header.PixelFormatName,
                ["mips"] = enc.Header.MipCount,
                ["firstMip"] = enc.Header.FirstMip,
                ["chunkId"] = enc.Header.ChunkId.ToString("D"),
                ["chunkBytes"] = enc.ChunkBytes.Length
            };
        });

        Reg("mesh_info", "Inspect a MeshSet RES (bounding box, LODs, sections, material names, chunk IDs).", new
        {
            name = Str("MeshSet RES path or hex RID.")
        }, new[] { "name" }, a =>
        {
            (byte[] data, _, ulong rid, byte[] meta, string resolved) = Workspace.LoadRes(ReqStr(a, "name"));
            MeshSetSummary summary = MeshSetCodec.Parse(data);
            List<Guid> chunks = MeshSetCodec.FindReferencedChunkIds(data, Workspace.ChunkExists);
            JsonObject jo = ToNode(summary)!.AsObject();
            jo["name"] = resolved;
            jo["resRid"] = rid.ToString("X16");
            jo["resMetaHex"] = Convert.ToHexString(meta);
            jo["verifiedChunkIds"] = new JsonArray(chunks.Select(g => (JsonNode?)JsonValue.Create(g.ToString("D"))).ToArray());
            return jo;
        });

        Reg("mesh_export_bbox_obj", "Export a MeshSet's bounding box as an OBJ file for quick scale/dimension checks.", new
        {
            name = Str("MeshSet RES path."),
            output = Str("Output .obj path.")
        }, new[] { "name", "output" }, a =>
        {
            (byte[] data, _, _, _, _) = Workspace.LoadRes(ReqStr(a, "name"));
            string obj = MeshSetCodec.ExportBoundingBoxObj(MeshSetCodec.Parse(data));
            string outPath = Path.GetFullPath(ReqStr(a, "output"));
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllText(outPath, obj);
            return new JsonObject { ["output"] = outPath };
        });

        Reg("mesh_variation_add", "Append an entry to a MeshVariationDatabase EBX referencing a mesh and VariationAssetNameHash.", new
        {
            database = Str("MeshVariationDatabase EBX path."),
            mesh = Str("Mesh EBX path."),
            variationAssetNameHash = Int("Variation hash (use 0 for default, or unsigned hash of ObjectVariation).")
        }, new[] { "database", "mesh" }, a =>
            Gw2.AddMeshVariationEntry(ReqStr(a, "database"), ReqStr(a, "mesh"),
                unchecked((uint)OptInt(a, "variationAssetNameHash", 0))));

        Reg("atlas_info", "Inspect a 32-byte AtlasTexture RES header.", new
        {
            name = Str("AtlasTexture RES path.")
        }, new[] { "name" }, a =>
        {
            (byte[] data, _, ulong rid, byte[] meta, string resolved) = Workspace.LoadRes(ReqStr(a, "name"));
            AtlasTextureHeader h = AtlasTextureCodec.Parse(data, meta);
            JsonObject jo = ToNode(h)!.AsObject();
            jo["name"] = resolved;
            jo["resRid"] = rid.ToString("X16");
            return jo;
        });

        Reg("sound_info", "Inspect a SoundWaveAsset/NewWaveAsset EBX and its referenced audio chunks (GUIDs, sizes, bundles, superbundles).", new
        {
            name = Str("Sound EBX path or GUID.")
        }, new[] { "name" }, a =>
        {
            string name = ReqStr(a, "name");
            DynamicEbxDocument doc = Workspace.LoadEbxDocument(name);
            DynamicEbxInstance? primary = doc.Instances.FirstOrDefault();
            JsonArray chunks = new();
            if (primary is not null && primary.Fields["Chunks"] is JsonArray arr)
            {
                foreach (JsonNode? item in arr)
                {
                    if (item is not JsonObject co) continue;
                    string? cidStr = co["ChunkId"]?.GetValue<string>();
                    if (!Guid.TryParse(cidStr, out Guid cid)) continue;
                    ChunkAssetEntry? ce = AssetManager.IsInitialized ? AssetManager.GetChunkAssetEntry(cid) : null;
                    chunks.Add(new JsonObject
                    {
                        ["chunkId"] = cid.ToString("D"),
                        ["chunkSize"] = co["ChunkSize"]?.DeepClone(),
                        ["exists"] = Workspace.ChunkExists(cid),
                        ["originalSize"] = ce?.OriginalSize ?? 0,
                        ["logicalSize"] = ce?.LogicalSize ?? 0,
                        ["bundles"] = new JsonArray((ce?.Bundles ?? Enumerable.Empty<int>()).Select(b => (JsonNode?)JsonValue.Create(Workspace.GetBundleName(b))).ToArray()),
                        ["superBundles"] = new JsonArray((ce?.SuperBundleInstallChunks ?? Enumerable.Empty<int>())
                            .Select(s => (JsonNode?)JsonValue.Create(FileSystemManager.TryGetSuperBundleInstallChunk(s, out var si) ? si.Name : s.ToString())).ToArray())
                    });
                }
            }
            return new JsonObject
            {
                ["name"] = name.ToLowerInvariant(),
                ["type"] = primary?.TypeName,
                ["partitionGuid"] = doc.PartitionGuid.ToString("D"),
                ["chunkCount"] = chunks.Count,
                ["chunks"] = chunks
            };
        });

        Reg("initfs_list", "List all files inside initfs_Win32 (e.g. Scripts/*.lua, *.cfg, database.dbmanifest).", new
        {
            query = Str("Optional substring filter.")
        }, null, a =>
        {
            Workspace.RequireGame();
            string q = OptStr(a, "query") ?? string.Empty;
            JsonArray arr = new();
            foreach (string name in FileSystemManager.EnumerateMemoryFsNames()
                .Where(n => string.IsNullOrEmpty(q) || n.Contains(q, StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n))
            {
                arr.Add(new JsonObject { ["name"] = name, ["size"] = FileSystemManager.GetFileFromMemoryFs(name).Size });
            }
            return new JsonObject { ["initFsName"] = FileSystemManager.InitFsName, ["count"] = arr.Count, ["files"] = arr };
        });

        Reg("initfs_read", "Read a file from initfs_Win32 (or active project override) as UTF-8 text or base64.", new
        {
            name = Str("InitFs relative file name."),
            asBase64 = Bool("Return base64 instead of UTF-8 text.")
        }, new[] { "name" }, a =>
        {
            Workspace.RequireGame();
            string name = ReqStr(a, "name");
            byte[] bytes;
            ProjectFsFileEntry? ov = Workspace.Project?.FsFiles.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (ov is not null) bytes = File.ReadAllBytes(Workspace.Project!.GetFullPath(ov.File));
            else if (FileSystemManager.HasFileInMemoryFs(name)) bytes = FileSystemManager.GetFileFromMemoryFs(name).ToArray();
            else throw new FileNotFoundException($"InitFs file not found: {name}");
            return new JsonObject
            {
                ["name"] = name,
                ["size"] = bytes.Length,
                ["content"] = OptBool(a, "asBase64", false) ? Convert.ToBase64String(bytes) : Encoding.UTF8.GetString(bytes)
            };
        });

        Reg("initfs_set", "Add or override a file in initfs_Win32 inside the active project.", new
        {
            name = Str("InitFs relative file name."),
            content = Str("UTF-8 text content (or omit and pass inputFile)."),
            inputFile = Str("Optional local file path whose bytes to copy.")
        }, new[] { "name" }, a =>
        {
            AiProject proj = Workspace.RequireProject();
            Workspace.PushUndoCheckpoint();
            string name = ReqStr(a, "name");
            byte[] bytes = OptStr(a, "inputFile") is string inf
                ? File.ReadAllBytes(Path.GetFullPath(inf))
                : Encoding.UTF8.GetBytes(ReqStr(a, "content"));
            string rel = AiProject.SanitizeAssetRelativePath("initfs", name, string.Empty);
            string full = proj.GetFullPath(rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
            ProjectFsFileEntry? existing = proj.FsFiles.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                proj.FsFiles.Add(new ProjectFsFileEntry
                {
                    Name = name,
                    File = rel,
                    IsAdded = !Workspace.IsGameLoaded || !FileSystemManager.HasFileInMemoryFs(name)
                });
            }
            else existing.File = rel;
            proj.Save();
            Workspace.NotifyChanged($"initfs_set:{name}");
            return new JsonObject { ["name"] = name, ["bytes"] = bytes.Length, ["file"] = rel };
        });

        // --- Localized Strings ---
        Reg("strings_list_databases", "List all UITextDatabase EBX assets (e.g. localization/us_loc).", new { }, null, _ =>
        {
            Workspace.RequireGame();
            JsonArray arr = new();
            foreach (EbxAssetEntry e in AssetManager.EnumerateEbxAssetEntries().Where(x => x.Type == "UITextDatabase").OrderBy(x => x.Name))
            {
                arr.Add(new JsonObject { ["name"] = e.Name, ["guid"] = e.Guid.ToString("D") });
            }
            return new JsonObject { ["databases"] = arr };
        });

        Reg("strings_search", "Search localized strings inside a UITextDatabase (default localization/us_loc) by text, ID_, or hex hash.", new
        {
            query = Str("Substring, regex, ID_..., or 8-char hex hash."),
            database = Str("UITextDatabase EBX path (default localization/us_loc)."),
            regex = Bool("Treat query as regex."),
            limit = Int("Max hits (default 50).")
        }, new[] { "query" }, a =>
        {
            string db = OptStr(a, "database") ?? "localization/us_loc";
            string q = ReqStr(a, "query");
            int limit = OptInt(a, "limit", 50);
            bool useRegex = OptBool(a, "regex", false);
            LocalizedStringTable table = Workspace.LoadStringTable(db, out _);

            JsonArray hits = new();
            uint directHash = LocalizedStringCodec.ParseHashOrId(q, out string? sid);
            if (table.Entries.TryGetValue(directHash, out LocalizedStringEntry? exact))
            {
                hits.Add(new JsonObject { ["hash"] = exact.HashHex, ["id"] = sid ?? Workspace.Hashes.ResolveLocHash(exact.Hash), ["text"] = exact.Text });
            }
            Regex? rx = useRegex ? new Regex(q, RegexOptions.IgnoreCase) : null;
            foreach (LocalizedStringEntry entry in table.Entries.Values)
            {
                if (hits.Count >= limit) break;
                if (entry.Hash == directHash && exact is not null) continue;
                bool match = rx is not null ? rx.IsMatch(entry.Text) : entry.Text.Contains(q, StringComparison.OrdinalIgnoreCase);
                if (match)
                {
                    hits.Add(new JsonObject { ["hash"] = entry.HashHex, ["id"] = Workspace.Hashes.ResolveLocHash(entry.Hash), ["text"] = entry.Text });
                }
            }
            return new JsonObject { ["database"] = db, ["totalEntries"] = table.Entries.Count, ["count"] = hits.Count, ["hits"] = hits };
        });

        Reg("strings_get", "Fetch a single localized string by ID_... key or 0x/8-hex hash.", new
        {
            id = Str("String ID (e.g. ID_M_SPAWN_PEA_TITL) or hex hash (e.g. 0E1CC6D1)."),
            database = Str("Default localization/us_loc.")
        }, new[] { "id" }, a =>
        {
            string db = OptStr(a, "database") ?? "localization/us_loc";
            uint hash = LocalizedStringCodec.ParseHashOrId(ReqStr(a, "id"), out string? sid);
            LocalizedStringTable table = Workspace.LoadStringTable(db, out _);
            bool found = table.Entries.TryGetValue(hash, out LocalizedStringEntry? entry);
            return new JsonObject { ["database"] = db, ["id"] = sid, ["hash"] = hash.ToString("X8"), ["found"] = found, ["text"] = entry?.Text };
        });

        Reg("strings_set", "Add or override one or more localized strings in the active project (compiled into the UITextDatabase chunk + BinaryChunkSize automatically on project_build_mod).", new
        {
            database = Str("UITextDatabase EBX path (default localization/us_loc)."),
            id = Str("Single string ID (e.g. ID_M_MOD_FROST_PEA) or hex hash."),
            value = Str("Single string text value."),
            entries = Any("Optional array of { id, value } objects for batch setting.")
        }, null, a =>
        {
            AiProject proj = Workspace.RequireProject();
            Workspace.PushUndoCheckpoint();
            string db = (OptStr(a, "database") ?? "localization/us_loc").ToLowerInvariant();
            if (!proj.Strings.TryGetValue(db, out List<ProjectStringOverride>? list))
            {
                list = new List<ProjectStringOverride>();
                proj.Strings[db] = list;
            }
            List<(string IdOrHex, string Val)> toSet = new();
            if (OptStr(a, "id") is string singleId) toSet.Add((singleId, ReqStr(a, "value")));
            if (a["entries"] is JsonArray arr)
            {
                foreach (JsonNode? n in arr)
                {
                    JsonObject o = n!.AsObject();
                    toSet.Add((ReqStr(o, "id"), ReqStr(o, "value")));
                }
            }
            JsonArray saved = new();
            foreach ((string idOrHex, string val) in toSet)
            {
                uint hash = LocalizedStringCodec.ParseHashOrId(idOrHex, out string? sid);
                string hex = hash.ToString("X8");
                if (sid is not null) Workspace.Hashes.RegisterLocId(sid);
                list.RemoveAll(x => x.HashHex.Equals(hex, StringComparison.OrdinalIgnoreCase));
                list.Add(new ProjectStringOverride { Id = sid, HashHex = hex, Value = val });
                saved.Add(new JsonObject { ["id"] = sid, ["hash"] = hex, ["value"] = val });
            }
            proj.Save();
            Workspace.NotifyChanged($"strings_set:{db}");
            return new JsonObject { ["database"] = db, ["setCount"] = saved.Count, ["entries"] = saved };
        });

        Reg("strings_export", "Export all strings from a UITextDatabase to a JSON file.", new
        {
            database = Str("Default localization/us_loc."),
            output = Str("Destination .json file path.")
        }, new[] { "output" }, a =>
        {
            string db = OptStr(a, "database") ?? "localization/us_loc";
            LocalizedStringTable table = Workspace.LoadStringTable(db, out _);
            JsonObject map = new();
            foreach (LocalizedStringEntry e in table.Entries.Values.OrderBy(x => x.Hash))
            {
                map[e.HashHex] = e.Text;
            }
            string outPath = Path.GetFullPath(ReqStr(a, "output"));
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllText(outPath, map.ToJsonString(PrettyJson));
            return new JsonObject { ["database"] = db, ["output"] = outPath, ["count"] = table.Entries.Count };
        });

        // --- Bundles ---
        Reg("bundle_create", "Create a new bundle inside a SuperBundle in the active project.", new
        {
            name = Str("New bundle name (e.g. win32/mods/my_custom_bpb)."),
            superBundle = Str("Parent SuperBundle name (e.g. Win32/characters or Win32/ui).")
        }, new[] { "name", "superBundle" }, a =>
        {
            AiProject proj = Workspace.RequireProject();
            Workspace.PushUndoCheckpoint();
            string name = ReqStr(a, "name").Trim().ToLowerInvariant();
            string sb = ReqStr(a, "superBundle").Trim();
            _ = Workspace.ResolveSuperBundleId(sb);
            if (!proj.Bundles.Any(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                proj.Bundles.Add(new ProjectBundleEntry { Name = name, SuperBundle = sb });
            }
            proj.Save();
            Workspace.NotifyChanged($"bundle_create:{name}");
            return new JsonObject { ["name"] = name, ["superBundle"] = sb };
        });

        Reg("bundle_modify_asset", "Add or remove an EBX, RES, or Chunk from a bundle (or SuperBundle for chunks). Works for unmodified vanilla assets too!", new
        {
            kind = Str("ebx, res, or chunk."),
            name = Str("Asset path or chunk GUID."),
            addBundles = StrArr("Bundles to add asset to."),
            removeBundles = StrArr("Bundles to remove asset from."),
            addSuperBundles = StrArr("SuperBundles to add chunk to (chunks only)."),
            removeSuperBundles = StrArr("SuperBundles to remove chunk from (chunks only).")
        }, new[] { "kind", "name" }, a => BundleModifyAsset(a));

        Reg("bundle_add_asset_with_deps", "Walk transitive EBX + linked RES + Chunk dependencies of an asset and add any missing ones to a target bundle (prevents missing-asset crashes).", new
        {
            name = Str("Root EBX path."),
            bundle = Str("Target bundle name."),
            maxAssets = Int("Safety cap on added EBX count (default 100)."),
            dryRun = Bool("Preview additions without modifying the project.")
        }, new[] { "name", "bundle" }, a =>
            Gw2.BundleAddWithDeps(ReqStr(a, "name"), ReqStr(a, "bundle"), OptInt(a, "maxAssets", 100), OptBool(a, "dryRun", false)));

        // --- Build, Inspect, Unpack, Apply Mods ---
        Reg("project_build_mod", "Compile the active project into a .fbmod file (v6 for Frosty 2.0, v5 for Frosty Mod Manager 1.0.6.x, or both). Automatically compiles localized string overrides.", new
        {
            output = Str("Output .fbmod file path."),
            format = Str("v6 (default), v5 (FMM 1.0.6.x), or both.")
        }, new[] { "output" }, a => Mod.BuildMod(ReqStr(a, "output"), OptStr(a, "format") ?? "v6"));

        Reg("mod_inspect", "Inspect any .fbmod (v4/v5/v6) file without modifying it.", new
        {
            path = Str("Path to .fbmod file.")
        }, new[] { "path" }, a => Mod.InspectMod(ReqStr(a, "path")));

        Reg("mod_unpack_to_project", "Unpack an existing .fbmod (v4/v5/v6) into an editable AI project directory (converting EBX v2 to editable JSON).", new
        {
            path = Str("Path to .fbmod file."),
            projectDir = Str("Destination project directory."),
            open = Bool("Open the unpacked project after extraction (default true).")
        }, new[] { "path", "projectDir" }, a => Mod.UnpackModToProject(ReqStr(a, "path"), ReqStr(a, "projectDir"), OptBool(a, "open", true)));

        Reg("mod_apply", "Apply one or more .fbmod (v6) files to a ModData directory using FrostyModExecutor (uses elevation-free Windows hardlinks/junctions). Does not modify the base game folder.", new
        {
            mods = StrArr("List of .fbmod file paths (or omit to build & apply the currently open project)."),
            modDataDir = Str("Output ModData directory (e.g. C:\\ModData\\MyMod).")
        }, new[] { "modDataDir" }, a =>
        {
            List<string>? mods = OptStrList(a, "mods");
            if (mods is null || mods.Count == 0)
            {
                AiProject proj = Workspace.RequireProject();
                string tmpMod = Path.Combine(proj.BasePath, ".build", "temp_apply.fbmod");
                Mod.BuildMod(tmpMod, "v6");
                mods = new List<string> { tmpMod };
            }
            return Mod.ApplyMods(mods, ReqStr(a, "modDataDir"));
        });

        // --- GW2 Helpers & Utilities ---
        Reg("gw2_find_reusable_ui", "Search existing PvZ: GW2 UI textures, icons, mappings, widgets, screens, fonts, styles, and mode art so you reuse vanilla assets instead of inventing new ones.", new
        {
            query = Str("Space-separated keywords."),
            category = Str("all, textures, icons, mappings, widgets, screens, fonts, styles, character_icons, mode_art."),
            limit = Int("Max results (default 50).")
        }, null, a => Gw2.FindReusableUi(OptStr(a, "query"), OptStr(a, "category"), OptInt(a, "limit", 50)));

        Reg("gw2_inspect_character", "Inspect a GW2 character kit/blueprint's real asset graph (weapons, abilities, customization tables, icons, dependencies).", new
        {
            query = Str("Character/kit path or substring (e.g. plant_peashooter, zombie_imp).")
        }, new[] { "query" }, a => Gw2.InspectCharacter(ReqStr(a, "query")));

        Reg("gw2_inspect_weapon", "Inspect a GW2 weapon unlock/blueprint's primary fields, bundle reference, and dependencies.", new
        {
            query = Str("Weapon path or substring.")
        }, new[] { "query" }, a => Gw2.InspectWeapon(ReqStr(a, "query")));

        Reg("gw2_inspect_mode", "Find GW2 game mode prefabs, playlists, levels, and UI assets matching a keyword.", new
        {
            query = Str("Mode keyword (e.g. gnomebomb, rush, herb, coop, suburbination, teamvanquish, bosshunt).")
        }, new[] { "query" }, a => Gw2.InspectMode(ReqStr(a, "query")));

        Reg("gw2_audit_mod", "Audit the active project against GW2 Style & Reuse Rules and Frostbite technical safety rules (pointers, GUID collisions, bundles, new textures, localization, MeshVariationDatabase).", new { }, null, _ => Gw2.AuditMod());

        Reg("hash_string", "Compute Frostbite hashes (djb2 for EBX connections/fields, djb2_lower for asset/bundle names, loc for GW2 ID_... localized strings, djb2a).", new
        {
            text = Str("Input string.")
        }, new[] { "text" }, a =>
        {
            string t = ReqStr(a, "text");
            int djb2 = Utils.HashString(t, false);
            int djb2L = Utils.HashString(t, true);
            int djb2A = Utils.HashStringA(t, false);
            uint loc = LocalizedStringCodec.HashStringId(t);
            return new JsonObject
            {
                ["text"] = t,
                ["djb2"] = djb2,
                ["djb2Hex"] = $"0x{unchecked((uint)djb2):X8}",
                ["djb2Lower"] = djb2L,
                ["djb2LowerHex"] = $"0x{unchecked((uint)djb2L):X8}",
                ["djb2A"] = djb2A,
                ["djb2AHex"] = $"0x{unchecked((uint)djb2A):X8}",
                ["locStringId"] = loc,
                ["locStringIdHex"] = loc.ToString("X8")
            };
        });

        Reg("guid_new", "Generate a random or deterministic GUID.", new
        {
            seed = Str("Optional seed string for deterministic GUID.")
        }, null, a =>
        {
            string? seed = OptStr(a, "seed");
            Guid g = string.IsNullOrEmpty(seed) ? Guid.NewGuid() : EbxEditorService.DeterministicGuid(seed);
            return new JsonObject { ["guid"] = g.ToString("D"), ["seed"] = seed };
        });

        Reg("batch", "Execute a sequence of tool calls in one request.", new
        {
            calls = new { type = "array", description = "Array of { tool, args } objects." },
            stopOnError = Bool("Default true.")
        }, new[] { "calls" }, a => RunBatch(a["calls"]!.AsArray(), OptBool(a, "stopOnError", true)));
    }

    private JsonObject GetStatusJson()
    {
        JsonObject jo = new()
        {
            ["gameLoaded"] = Workspace.IsGameLoaded,
            ["typeSdkLoaded"] = Workspace.IsTypeSdkLoaded,
            ["offlineDynamicEbxMode"] = Workspace.UsesDynamicEbx,
            ["schemaTypeCount"] = Workspace.Schema.Count,
            ["schemaFullyBuilt"] = Workspace.IsSchemaFullyBuilt,
            ["referenceIndexLoaded"] = Workspace.References.IsLoaded
        };
        if (Workspace.IsGameLoaded)
        {
            jo["profile"] = ProfilesLibrary.ProfileName;
            jo["displayName"] = ProfilesLibrary.DisplayName;
            jo["frostbiteVersion"] = ProfilesLibrary.FrostbiteVersion.ToString();
            jo["ebxVersion"] = ProfilesLibrary.EbxVersion;
            jo["head"] = FileSystemManager.Head;
            jo["gameDirectory"] = Workspace.GameDirectory;
            jo["counts"] = new JsonObject
            {
                ["superBundles"] = FileSystemManager.EnumerateSuperBundleInstallChunks().Count(),
                ["bundles"] = AssetManager.EnumerateBundleInfos().Count(),
                ["ebx"] = AssetManager.EnumerateEbxAssetEntries().Count(),
                ["res"] = AssetManager.EnumerateResAssetEntries().Count(),
                ["chunks"] = AssetManager.EnumerateChunkAssetEntries().Count(),
                ["initFs"] = FileSystemManager.EnumerateMemoryFsNames().Count()
            };
        }
        if (Workspace.Project is not null)
        {
            jo["project"] = ProjectSummaryJson(Workspace.Project);
        }
        return jo;
    }

    private static JsonObject ProjectSummaryJson(AiProject p) => new()
    {
        ["dir"] = p.BasePath,
        ["profile"] = p.Metadata.Profile,
        ["head"] = p.Metadata.Head,
        ["details"] = ToNode(p.Details),
        ["counts"] = new JsonObject
        {
            ["bundles"] = p.Bundles.Count,
            ["ebx"] = p.Ebx.Count,
            ["res"] = p.Res.Count,
            ["chunks"] = p.Chunks.Count,
            ["fsFiles"] = p.FsFiles.Count,
            ["stringOverrides"] = p.Strings.Values.Sum(v => v.Count)
        },
        ["ebx"] = new JsonArray(p.Ebx.Select(e => (JsonNode?)new JsonObject
        {
            ["name"] = e.Name, ["type"] = e.Type, ["isAdded"] = e.IsAdded, ["isModified"] = e.IsModified,
            ["addedBundles"] = e.AddedBundles.Count, ["removedBundles"] = e.RemovedBundles.Count
        }).ToArray()),
        ["res"] = new JsonArray(p.Res.Select(r => (JsonNode?)new JsonObject
        {
            ["name"] = r.Name, ["resType"] = r.ResTypeName, ["isAdded"] = r.IsAdded, ["isModified"] = r.IsModified
        }).ToArray()),
        ["chunks"] = new JsonArray(p.Chunks.Select(c => (JsonNode?)new JsonObject
        {
            ["id"] = c.Id, ["isAdded"] = c.IsAdded, ["isModified"] = c.IsModified
        }).ToArray()),
        ["bundles"] = new JsonArray(p.Bundles.Select(b => (JsonNode?)new JsonObject
        {
            ["name"] = b.Name, ["superBundle"] = b.SuperBundle
        }).ToArray()),
        ["fsFiles"] = new JsonArray(p.FsFiles.Select(f => (JsonNode?)f.Name).ToArray())
    };

    private JsonObject SearchEbx(JsonObject a)
    {
        Workspace.RequireGame();
        string q = OptStr(a, "query") ?? string.Empty;
        string? type = OptStr(a, "type");
        bool sub = OptBool(a, "includeSubclasses", false);
        string? prefix = OptStr(a, "pathPrefix");
        string? bundle = OptStr(a, "bundle");
        bool modOnly = OptBool(a, "modifiedOnly", false);
        bool addOnly = OptBool(a, "addedOnly", false);
        bool useRegex = OptBool(a, "regex", false);
        int limit = OptInt(a, "limit", 50);
        int offset = OptInt(a, "offset", 0);

        HashSet<int>? bundleIds = !string.IsNullOrEmpty(bundle) ? Workspace.ResolveBundleIds(new[] { bundle }).ToHashSet() : null;
        Regex? rx = useRegex && !string.IsNullOrEmpty(q) ? new Regex(q, RegexOptions.IgnoreCase) : null;

        List<JsonObject> all = new();
        HashSet<string> addedNames = new(StringComparer.OrdinalIgnoreCase);

        if (Workspace.Project is not null)
        {
            foreach (ProjectEbxEntry pe in Workspace.Project.Ebx.Where(e => e.IsAdded))
            {
                if (!string.IsNullOrEmpty(prefix) && !pe.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(type) && !MatchesType(pe.Type ?? string.Empty, type, sub)) continue;
                if (!MatchesQuery(pe.Name, q, rx)) continue;
                addedNames.Add(pe.Name);
                all.Add(new JsonObject { ["name"] = pe.Name, ["type"] = pe.Type, ["guid"] = pe.PartitionGuid, ["status"] = "added" });
            }
        }

        if (!addOnly)
        {
            foreach (EbxAssetEntry e in AssetManager.EnumerateEbxAssetEntries())
            {
                ProjectEbxEntry? pe = Workspace.Project?.FindEbx(e.Name);
                bool isMod = pe is not null;
                if (modOnly && !isMod) continue;
                if (!string.IsNullOrEmpty(prefix) && !e.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(type) && !MatchesType(e.Type, type, sub)) continue;
                if (bundleIds is not null && !e.Bundles.Any(bundleIds.Contains)) continue;
                if (!MatchesQuery(e.Name, q, rx)) continue;
                all.Add(new JsonObject
                {
                    ["name"] = e.Name,
                    ["type"] = e.Type,
                    ["guid"] = e.Guid.ToString("D"),
                    ["size"] = e.OriginalSize,
                    ["status"] = isMod ? "modified" : "vanilla"
                });
            }
        }

        all.Sort((x, y) => string.Compare(x["name"]!.GetValue<string>(), y["name"]!.GetValue<string>(), StringComparison.Ordinal));
        JsonArray page = new(all.Skip(offset).Take(limit).Select(x => (JsonNode?)x).ToArray());
        return new JsonObject { ["total"] = all.Count, ["offset"] = offset, ["count"] = page.Count, ["items"] = page };
    }

    private bool MatchesType(string actual, string target, bool includeSub) =>
        actual.Equals(target, StringComparison.OrdinalIgnoreCase) || (includeSub && Workspace.Schema.IsSubClassOf(actual, target));

    private static bool MatchesQuery(string text, string q, Regex? rx) =>
        string.IsNullOrEmpty(q) || (rx is not null ? rx.IsMatch(text) : text.Contains(q, StringComparison.OrdinalIgnoreCase));

    private JsonObject SearchRes(JsonObject a)
    {
        Workspace.RequireGame();
        string q = OptStr(a, "query") ?? string.Empty;
        string? rt = OptStr(a, "resType");
        string? ridHex = OptStr(a, "rid");
        string? bundle = OptStr(a, "bundle");
        int limit = OptInt(a, "limit", 50);
        int offset = OptInt(a, "offset", 0);
        HashSet<int>? bundleIds = !string.IsNullOrEmpty(bundle) ? Workspace.ResolveBundleIds(new[] { bundle }).ToHashSet() : null;
        ulong? rid = !string.IsNullOrEmpty(ridHex) ? ulong.Parse(ridHex.Replace("0x", ""), NumberStyles.HexNumber) : null;

        IEnumerable<ResAssetEntry> pool = AssetManager.EnumerateResAssetEntries();
        if (!string.IsNullOrEmpty(q)) pool = pool.Where(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(rt)) pool = pool.Where(r => r.ResType.ToString().Equals(rt, StringComparison.OrdinalIgnoreCase));
        if (rid.HasValue) pool = pool.Where(r => r.ResRid == rid.Value);
        if (bundleIds is not null) pool = pool.Where(r => r.Bundles.Any(bundleIds.Contains));

        List<ResAssetEntry> list = pool.OrderBy(r => r.Name).ToList();
        JsonArray page = new(list.Skip(offset).Take(limit).Select(r => (JsonNode?)new JsonObject
        {
            ["name"] = r.Name, ["resType"] = r.ResType.ToString(), ["resRid"] = r.ResRid.ToString("X16"),
            ["size"] = r.OriginalSize, ["resMetaHex"] = Convert.ToHexString(r.ResMeta)
        }).ToArray());
        return new JsonObject { ["total"] = list.Count, ["offset"] = offset, ["count"] = page.Count, ["items"] = page };
    }

    private JsonObject SearchChunks(JsonObject a)
    {
        Workspace.RequireGame();
        string q = OptStr(a, "query") ?? string.Empty;
        string? bundle = OptStr(a, "bundle");
        string? sb = OptStr(a, "superBundle");
        int minSize = OptInt(a, "minSize", 0);
        int maxSize = OptInt(a, "maxSize", 0);
        int limit = OptInt(a, "limit", 50);
        HashSet<int>? bundleIds = !string.IsNullOrEmpty(bundle) ? Workspace.ResolveBundleIds(new[] { bundle }).ToHashSet() : null;
        int? sbId = !string.IsNullOrEmpty(sb) ? Workspace.ResolveSuperBundleId(sb) : null;

        IEnumerable<ChunkAssetEntry> pool = AssetManager.EnumerateChunkAssetEntries();
        if (!string.IsNullOrEmpty(q)) pool = pool.Where(c => c.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        if (minSize > 0) pool = pool.Where(c => c.OriginalSize >= minSize);
        if (maxSize > 0) pool = pool.Where(c => c.OriginalSize <= maxSize);
        if (bundleIds is not null) pool = pool.Where(c => c.Bundles.Any(bundleIds.Contains));
        if (sbId.HasValue) pool = pool.Where(c => c.SuperBundleInstallChunks.Contains(sbId.Value));

        List<ChunkAssetEntry> list = pool.Take(limit).ToList();
        return new JsonObject
        {
            ["count"] = list.Count,
            ["items"] = new JsonArray(list.Select(c => (JsonNode?)new JsonObject
            {
                ["id"] = c.Id.ToString("D"), ["size"] = c.OriginalSize,
                ["logicalOffset"] = c.LogicalOffset, ["logicalSize"] = c.LogicalSize
            }).ToArray())
        };
    }

    private JsonObject ListFolders(string prefix, int limit)
    {
        Workspace.RequireGame();
        string p = prefix.Trim().Trim('/').ToLowerInvariant();
        string pSlash = string.IsNullOrEmpty(p) ? string.Empty : p + "/";
        Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
        int directAssets = 0;

        foreach (EbxAssetEntry e in AssetManager.EnumerateEbxAssetEntries())
        {
            if (!string.IsNullOrEmpty(pSlash) && !e.Name.StartsWith(pSlash, StringComparison.OrdinalIgnoreCase)) continue;
            string rest = e.Name[pSlash.Length..];
            int slash = rest.IndexOf('/');
            if (slash < 0) directAssets++;
            else
            {
                string child = rest[..slash];
                counts[child] = counts.GetValueOrDefault(child) + 1;
            }
        }
        return new JsonObject
        {
            ["prefix"] = p,
            ["directAssetCount"] = directAssets,
            ["folders"] = new JsonArray(counts.OrderBy(kv => kv.Key).Take(limit)
                .Select(kv => (JsonNode?)new JsonObject { ["name"] = kv.Key, ["path"] = pSlash + kv.Key, ["assetCount"] = kv.Value }).ToArray())
        };
    }

    private JsonObject GetAssetInfo(string kind, string name)
    {
        Workspace.RequireGame();
        switch (kind.ToLowerInvariant())
        {
            case "ebx":
            {
                EbxAssetEntry? ve = Guid.TryParse(name, out Guid g) ? AssetManager.GetEbxAssetEntry(g) : AssetManager.GetEbxAssetEntry(name);
                ProjectEbxEntry? pe = Workspace.Project?.FindEbx(ve?.Name ?? name);
                if (ve is null && pe is null) throw new FileNotFoundException($"EBX not found: {name}");
                return new JsonObject
                {
                    ["kind"] = "ebx",
                    ["name"] = ve?.Name ?? pe!.Name,
                    ["type"] = pe?.Type ?? ve?.Type,
                    ["guid"] = pe?.PartitionGuid ?? ve?.Guid.ToString("D"),
                    ["originalSize"] = ve?.OriginalSize ?? 0,
                    ["sha1"] = ve?.Sha1.ToString(),
                    ["isDelta"] = ve?.IsDelta ?? false,
                    ["bundles"] = new JsonArray((ve?.Bundles ?? Enumerable.Empty<int>()).Select(b => (JsonNode?)JsonValue.Create(Workspace.GetBundleName(b))).ToArray()),
                    ["projectEntry"] = ToNode(pe)
                };
            }
            case "res":
            {
                ResAssetEntry? vr = AssetManager.GetResAssetEntry(name);
                ProjectResEntry? pr = Workspace.Project?.FindRes(name);
                if (vr is null && pr is null) throw new FileNotFoundException($"RES not found: {name}");
                return new JsonObject
                {
                    ["kind"] = "res",
                    ["name"] = vr?.Name ?? pr!.Name,
                    ["resType"] = vr?.ResType.ToString() ?? pr?.ResTypeName,
                    ["resRid"] = (vr?.ResRid ?? pr?.ResRid ?? 0).ToString("X16"),
                    ["resMetaHex"] = vr is not null ? Convert.ToHexString(vr.ResMeta) : pr?.ResMetaHex,
                    ["originalSize"] = vr?.OriginalSize ?? 0,
                    ["bundles"] = new JsonArray((vr?.Bundles ?? Enumerable.Empty<int>()).Select(b => (JsonNode?)JsonValue.Create(Workspace.GetBundleName(b))).ToArray()),
                    ["projectEntry"] = ToNode(pr)
                };
            }
            case "chunk":
            {
                Guid id = Guid.Parse(name);
                ChunkAssetEntry? vc = AssetManager.GetChunkAssetEntry(id);
                ProjectChunkEntry? pc = Workspace.Project?.FindChunk(id);
                if (vc is null && pc is null) throw new FileNotFoundException($"Chunk not found: {id}");
                return new JsonObject
                {
                    ["kind"] = "chunk",
                    ["id"] = id.ToString("D"),
                    ["originalSize"] = vc?.OriginalSize ?? 0,
                    ["logicalOffset"] = vc?.LogicalOffset ?? pc?.LogicalOffset ?? 0,
                    ["logicalSize"] = vc?.LogicalSize ?? pc?.LogicalSize ?? 0,
                    ["bundles"] = new JsonArray((vc?.Bundles ?? Enumerable.Empty<int>()).Select(b => (JsonNode?)JsonValue.Create(Workspace.GetBundleName(b))).ToArray()),
                    ["superBundles"] = new JsonArray((vc?.SuperBundleInstallChunks ?? Enumerable.Empty<int>())
                        .Select(s => (JsonNode?)JsonValue.Create(FileSystemManager.TryGetSuperBundleInstallChunk(s, out var si) ? si.Name : s.ToString())).ToArray()),
                    ["projectEntry"] = ToNode(pc)
                };
            }
            default: throw new ArgumentException($"Unknown asset kind '{kind}'.");
        }
    }

    private JsonObject ListTypes(JsonObject a)
    {
        string q = OptStr(a, "query") ?? string.Empty;
        string? baseType = OptStr(a, "baseType");
        string? kind = OptStr(a, "kind");
        int limit = OptInt(a, "limit", 100);

        if (Workspace.Schema.Count > 0)
        {
            IEnumerable<EbxSchemaType> pool = Workspace.Schema.Types.Values.Where(t => t.TypeEnum != Frosty.Sdk.Sdk.TypeFlags.TypeEnum.Array);
            if (!string.IsNullOrEmpty(q)) pool = pool.Where(t => t.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(baseType)) pool = pool.Where(t => Workspace.Schema.IsSubClassOf(t.Name, baseType));
            if (!string.IsNullOrEmpty(kind)) pool = pool.Where(t => t.TypeEnum.ToString().Equals(kind, StringComparison.OrdinalIgnoreCase));
            List<EbxSchemaType> hits = pool.OrderBy(t => t.Name).ToList();
            return new JsonObject
            {
                ["source"] = "schema_catalog",
                ["total"] = hits.Count,
                ["types"] = new JsonArray(hits.Take(limit).Select(t => (JsonNode?)new JsonObject
                {
                    ["name"] = t.Name, ["kind"] = t.TypeEnum.ToString(), ["base"] = t.BaseTypeName, ["fieldCount"] = t.Fields.Count
                }).ToArray())
            };
        }

        Workspace.RequireGame();
        var rootTypes = AssetManager.EnumerateEbxAssetEntries().GroupBy(e => e.Type)
            .Where(g => string.IsNullOrEmpty(q) || g.Key.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(g => g.Count()).ToList();
        return new JsonObject
        {
            ["source"] = "root_types_only (run generate_schema for all structs/enums/classes)",
            ["total"] = rootTypes.Count,
            ["types"] = new JsonArray(rootTypes.Take(limit).Select(g => (JsonNode?)new JsonObject { ["name"] = g.Key, ["assetCount"] = g.Count() }).ToArray())
        };
    }

    private JsonObject GetTypeInfo(string typeName, string? sampleFrom)
    {
        if (!string.IsNullOrEmpty(sampleFrom))
        {
            DynamicEbxDocument doc = Workspace.LoadEbxDocument(sampleFrom);
            foreach (EbxSchemaType st in doc.LocalTypes) Workspace.Schema.MergeType(st);
        }
        EbxSchemaType? t = Workspace.Schema.GetType(typeName);
        if (t is null && Workspace.IsGameLoaded)
        {
            EbxAssetEntry? sample = AssetManager.EnumerateEbxAssetEntries().FirstOrDefault(e => e.Type.Equals(typeName, StringComparison.OrdinalIgnoreCase));
            if (sample is not null)
            {
                DynamicEbxDocument doc = Workspace.LoadEbxDocument(sample.Name, true);
                foreach (EbxSchemaType st in doc.LocalTypes) Workspace.Schema.MergeType(st);
                t = Workspace.Schema.GetType(typeName);
            }
        }
        if (t is null) throw new KeyNotFoundException($"Type '{typeName}' not found. Run generate_schema first.");

        JsonObject jo = new()
        {
            ["name"] = t.Name,
            ["kind"] = t.TypeEnum.ToString(),
            ["size"] = t.Size,
            ["alignment"] = t.Alignment,
            ["baseType"] = t.BaseTypeName,
            ["inheritance"] = new JsonArray(Workspace.Schema.GetInheritanceChain(t.Name).Select(x => (JsonNode?)JsonValue.Create(x.Name)).ToArray()),
            ["derivedTypes"] = new JsonArray(Workspace.Schema.GetDerivedTypes(t.Name).Take(100).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
            ["fields"] = new JsonArray(t.Fields.Where(f => f.Name != "$").Select(f => (JsonNode?)new JsonObject
            {
                ["name"] = f.Name, ["kind"] = f.TypeEnum.ToString(), ["typeName"] = f.TypeName, ["offset"] = f.DataOffset
            }).ToArray()),
            ["enumValues"] = new JsonArray(t.EnumValues.Select(e => (JsonNode?)new JsonObject
            {
                ["name"] = e.Name, ["value"] = e.Value
            }).ToArray())
        };
        return jo;
    }

    private JsonObject BundleModifyAsset(JsonObject a)
    {
        AiProject proj = Workspace.RequireProject();
        Workspace.PushUndoCheckpoint();
        string kind = ReqStr(a, "kind").ToLowerInvariant();
        string name = ReqStr(a, "name").Trim();
        List<string> addB = OptStrList(a, "addBundles") ?? new();
        List<string> remB = OptStrList(a, "removeBundles") ?? new();
        List<string> addSb = OptStrList(a, "addSuperBundles") ?? new();
        List<string> remSb = OptStrList(a, "removeSuperBundles") ?? new();

        switch (kind)
        {
            case "ebx":
            {
                EbxAssetEntry? ve = AssetManager.IsInitialized ? AssetManager.GetEbxAssetEntry(name) : null;
                ProjectEbxEntry e = proj.GetOrCreateEbx(name, ve is null);
                MergeList(e.AddedBundles, addB);
                MergeList(e.RemovedBundles, remB);
                break;
            }
            case "res":
            {
                ResAssetEntry? vr = AssetManager.IsInitialized ? AssetManager.GetResAssetEntry(name) : null;
                ProjectResEntry r = proj.GetOrCreateRes(name, vr is null);
                if (vr is not null && r.ResType == 0)
                {
                    r.ResType = (uint)vr.ResType;
                    r.ResTypeName = vr.ResType.ToString();
                    r.ResRid = vr.ResRid;
                    r.ResMetaHex = Convert.ToHexString(vr.ResMeta);
                }
                MergeList(r.AddedBundles, addB);
                MergeList(r.RemovedBundles, remB);
                break;
            }
            case "chunk":
            {
                Guid id = Guid.Parse(name);
                ChunkAssetEntry? vc = AssetManager.IsInitialized ? AssetManager.GetChunkAssetEntry(id) : null;
                ProjectChunkEntry c = proj.GetOrCreateChunk(id, vc is null);
                MergeList(c.AddedBundles, addB);
                MergeList(c.RemovedBundles, remB);
                MergeList(c.AddedSuperBundles, addSb);
                MergeList(c.RemovedSuperBundles, remSb);
                break;
            }
            default: throw new ArgumentException($"Unknown kind '{kind}'.");
        }
        proj.Save();
        Workspace.NotifyChanged($"bundle_mod:{kind}:{name}");
        return new JsonObject { ["updated"] = true, ["kind"] = kind, ["name"] = name };
    }

    private static void MergeList(List<string> target, List<string> items)
    {
        foreach (string item in items)
        {
            if (!target.Contains(item, StringComparer.OrdinalIgnoreCase)) target.Add(item);
        }
    }
}
