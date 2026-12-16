using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Invocation;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Frosty.Ai.Core.Rpc;
using Frosty.Ai.Core.Workspace;
using Frosty.Sdk;

namespace FrostyCli;

internal static partial class Program
{
    private static readonly Option<string?> s_aiGameOption = new("--game", "Path to game executable or install folder (read-only).");
    private static readonly Option<string?> s_aiProjectOption = new("--project", "Path to AI mod project directory (or project.json).");
    private static readonly Option<string?> s_aiBaseDirOption = new("--base-dir", "Override Frosty base directory (Profiles/, Caches/, Sdk/).");
    private static readonly Option<string?> s_aiSdkOption = new("--sdk", "Optional path to a TypeSDK DLL.");
    private static readonly Option<bool> s_aiJsonOption = new("--json", "Emit machine-readable JSON output to stdout (logs go to stderr).");
    private static readonly Option<bool> s_aiVerboseOption = new("--verbose", "Print INFO progress logs to stderr.");
    private static readonly Option<bool> s_aiCompactOption = new("--compact", "Emit compact single-line JSON.");

    private static readonly JsonSerializerOptions s_jsonPretty = AiToolDispatcher.PrettyJson;
    private static readonly JsonSerializerOptions s_jsonCompact = AiToolDispatcher.CompactJson;

    private static void AddAiGlobalOptions(RootCommand root)
    {
        root.AddGlobalOption(s_aiGameOption);
        root.AddGlobalOption(s_aiProjectOption);
        root.AddGlobalOption(s_aiBaseDirOption);
        root.AddGlobalOption(s_aiSdkOption);
        root.AddGlobalOption(s_aiJsonOption);
        root.AddGlobalOption(s_aiVerboseOption);
        root.AddGlobalOption(s_aiCompactOption);
    }

    private static void AddAiCommands(RootCommand root)
    {
        // --- mcp ---
        Command mcpCmd = new("mcp", "Run the Model Context Protocol (MCP) JSON-RPC 2.0 server over stdin/stdout (logs go to stderr).")
        {
            key1Option, key2Option, key3Option
        };
        Option<string?> repoRootOpt = new("--repo-root", "Optional repository root containing docs/GW2_MODDING_RULES.md.");
        mcpCmd.AddOption(repoRootOpt);
        mcpCmd.SetHandler(ctx =>
        {
            // Redirect Console.Out to Console.Error so stray writes can never corrupt JSON-RPC stdout.
            // McpStdioServer writes directly to Console.OpenStandardOutput().
            Console.SetOut(Console.Error);
            try
            {
                AiToolDispatcher disp = CreateAiDispatcher(ctx, autoLoad: true, defaultVerbose: false);
                McpStdioServer server = new(disp, ctx.ParseResult.GetValueForOption(repoRootOpt));
                ctx.ExitCode = server.Run();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ERROR] MCP startup failed: {ex.Message}");
                ctx.ExitCode = 1;
            }
        });
        root.AddCommand(mcpCmd);

        // --- bridge ---
        Command bridgeCmd = new("bridge", "Run a headless loopback-only HTTP JSON-RPC AI bridge server.")
        {
            key1Option, key2Option, key3Option
        };
        Option<int> portOpt = new("--port", () => 17842, "Loopback TCP port (default 17842).");
        Option<string?> tokenOpt = new("--token", "Optional auth token (random per-session token generated if omitted).");
        bridgeCmd.AddOption(portOpt);
        bridgeCmd.AddOption(tokenOpt);
        bridgeCmd.SetHandler(ctx =>
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            try
            {
                AiToolDispatcher disp = CreateAiDispatcher(ctx, autoLoad: true, defaultVerbose: true);
                using LocalAiBridgeServer bridge = new(disp);
                bridge.Start(ctx.ParseResult.GetValueForOption(portOpt), ctx.ParseResult.GetValueForOption(tokenOpt));
                JsonObject info = new()
                {
                    ["ok"] = true,
                    ["url"] = bridge.BaseUrl,
                    ["port"] = bridge.Port,
                    ["token"] = bridge.Token,
                    ["header"] = "X-Frosty-Token"
                };
                Console.WriteLine(info.ToJsonString(s_jsonPretty));
                Console.Out.Flush();
                using ManualResetEventSlim done = new(false);
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
                AppDomain.CurrentDomain.ProcessExit += (_, _) => done.Set();
                done.Wait();
                ctx.ExitCode = 0;
            }
            catch (Exception ex)
            {
                WriteJsonOutput(ctx, new JsonObject { ["ok"] = false, ["error"] = ex.Message });
                ctx.ExitCode = 1;
            }
        });
        root.AddCommand(bridgeCmd);

        // --- tools ---
        Command toolsCmd = new("tools", "List all available AI tools, descriptions, and JSON input schemas.");
        Option<bool> namesOnlyOpt = new("--names-only", "Only output tool names.");
        toolsCmd.AddOption(namesOnlyOpt);
        toolsCmd.SetHandler(ctx =>
        {
            AiToolDispatcher disp = new(new ModWorkspace());
            IReadOnlyList<AiToolDefinition> list = disp.ListTools();
            bool namesOnly = ctx.ParseResult.GetValueForOption(namesOnlyOpt);
            if (!ctx.ParseResult.GetValueForOption(s_aiJsonOption) && namesOnly)
            {
                foreach (AiToolDefinition t in list) Console.WriteLine(t.Name);
                return;
            }
            JsonArray arr = new();
            foreach (AiToolDefinition t in list)
            {
                arr.Add(namesOnly
                    ? (JsonNode?)JsonValue.Create(t.Name)
                    : new JsonObject
                    {
                        ["name"] = t.Name,
                        ["description"] = t.Description,
                        ["inputSchema"] = t.InputSchema.DeepClone()
                    });
            }
            WriteJsonOutput(ctx, new JsonObject { ["ok"] = true, ["count"] = list.Count, ["tools"] = arr });
        });
        root.AddCommand(toolsCmd);

        // --- tool <name> ---
        Argument<string> toolNameArg = new("name", "Tool name (see `tools`).");
        Option<string?> toolArgsOpt = new("--args", "JSON object of tool arguments.");
        Option<string?> toolArgsFileOpt = new("--args-file", "Path to JSON file containing tool arguments.");
        Command toolCmd = new("tool", "Invoke any AI tool directly and print JSON output.")
        {
            toolNameArg, toolArgsOpt, toolArgsFileOpt, key1Option, key2Option, key3Option
        };
        toolCmd.SetHandler(ctx =>
        {
            string name = ctx.ParseResult.GetValueForArgument(toolNameArg);
            string? argsStr = ctx.ParseResult.GetValueForOption(toolArgsOpt);
            string? argsFile = ctx.ParseResult.GetValueForOption(toolArgsFileOpt);
            RunSingleTool(ctx, name, () =>
            {
                if (!string.IsNullOrEmpty(argsFile))
                {
                    return JsonNode.Parse(File.ReadAllText(argsFile).TrimStart('\uFEFF'))?.AsObject() ?? new JsonObject();
                }
                if (!string.IsNullOrEmpty(argsStr))
                {
                    return JsonNode.Parse(argsStr)?.AsObject() ?? new JsonObject();
                }
                return new JsonObject();
            });
        });
        root.AddCommand(toolCmd);

        // --- batch <script.json> ---
        Argument<string> scriptArg = new("script", "Path to JSON file containing [{tool, args}, ...] or {calls: [...]} (use '-' for stdin).");
        Option<bool> continueOpt = new("--continue-on-error", "Continue running remaining calls if one fails.");
        Command batchCmd = new("batch", "Load game/project once and run a JSON batch of AI tool calls.")
        {
            scriptArg, continueOpt, key1Option, key2Option, key3Option
        };
        batchCmd.SetHandler(ctx =>
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            try
            {
                string src = ctx.ParseResult.GetValueForArgument(scriptArg);
                string raw = (src == "-" ? Console.In.ReadToEnd() : File.ReadAllText(src)).TrimStart('\uFEFF');
                JsonNode? parsed = JsonNode.Parse(raw);
                JsonArray calls = parsed as JsonArray
                    ?? parsed?.AsObject()["calls"]?.AsArray()
                    ?? throw new InvalidDataException("Batch JSON must be an array of {tool, args} or an object with a 'calls' array.");
                bool stop = !ctx.ParseResult.GetValueForOption(continueOpt);
                AiToolDispatcher disp = CreateAiDispatcher(ctx, autoLoad: true, defaultVerbose: false);
                JsonObject res = disp.RunBatch(calls, stop);
                WriteJsonOutput(ctx, res);
                ctx.ExitCode = res["ok"]?.GetValue<bool>() == true ? 0 : 1;
            }
            catch (Exception ex)
            {
                WriteJsonOutput(ctx, new JsonObject { ["ok"] = false, ["error"] = ex.Message });
                ctx.ExitCode = 1;
            }
        });
        root.AddCommand(batchCmd);

        // --- Ergonomic shortcuts ---
        Command infoCmd = new("info", "Show loaded game profile, asset counts, and active project status.") { key1Option, key2Option, key3Option };
        infoCmd.SetHandler(ctx => RunSingleTool(ctx, "game_info", () => new JsonObject()));
        root.AddCommand(infoCmd);

        AddSearchShortcut(root);
        AddEbxShortcuts(root);
        AddResChunkShortcuts(root);
        AddTextureMeshSoundShortcuts(root);
        AddStringsShortcuts(root);
        AddBundleShortcuts(root);
        AddInitFsShortcuts(root);
        AddProjectShortcuts(root);
        AddModShortcuts(root);
        AddSchemaShortcuts(root);
        AddGw2Shortcuts(root);
        AddUtilityShortcuts(root);
    }

    private static void AddSearchShortcut(RootCommand root)
    {
        Argument<string?> qArg = new("query", () => null, "Substring or regex query.");
        Option<string> kindOpt = new("--kind", () => "ebx", "Asset kind: ebx, res, chunk, content.");
        Option<string?> typeOpt = new("--type", "EBX root type or RES ResourceType.");
        Option<string?> prefixOpt = new("--prefix", "EBX folder prefix.");
        Option<string?> bundleOpt = new("--bundle", "Bundle name filter.");
        Option<bool> subOpt = new("--subclasses", "Include subclasses (EBX).");
        Option<bool> modOpt = new("--modified", "Modified/added only (EBX).");
        Option<bool> regexOpt = new("--regex", "Treat query as regex.");
        Option<int> limitOpt = new("--limit", () => 50, "Max results.");
        Command cmd = new("search", "Search EBX, RES, Chunks, or EBX string content.")
        {
            qArg, kindOpt, typeOpt, prefixOpt, bundleOpt, subOpt, modOpt, regexOpt, limitOpt, key1Option, key2Option, key3Option
        };
        cmd.SetHandler(ctx =>
        {
            string kind = (ctx.ParseResult.GetValueForOption(kindOpt) ?? "ebx").ToLowerInvariant();
            string tool = kind switch
            {
                "res" => "search_res",
                "chunk" or "chunks" => "search_chunks",
                "content" => "search_ebx_content",
                _ => "search_ebx"
            };
            RunSingleTool(ctx, tool, () =>
            {
                JsonObject a = new() { ["limit"] = ctx.ParseResult.GetValueForOption(limitOpt) };
                PutIf(a, "query", ctx.ParseResult.GetValueForArgument(qArg));
                PutIf(a, kind == "res" ? "resType" : "type", ctx.ParseResult.GetValueForOption(typeOpt));
                PutIf(a, "pathPrefix", ctx.ParseResult.GetValueForOption(prefixOpt));
                PutIf(a, "bundle", ctx.ParseResult.GetValueForOption(bundleOpt));
                if (ctx.ParseResult.GetValueForOption(subOpt)) a["includeSubclasses"] = true;
                if (ctx.ParseResult.GetValueForOption(modOpt)) a["modifiedOnly"] = true;
                if (ctx.ParseResult.GetValueForOption(regexOpt)) a["regex"] = true;
                return a;
            });
        });
        root.AddCommand(cmd);
    }

    private static void AddEbxShortcuts(RootCommand root)
    {
        Command ebx = new("ebx", "Inspect, edit, create, duplicate, export, import, diff, and validate EBX assets.");

        {
            Argument<string> name = new("name", "EBX path or GUID.");
            Option<bool> summary = new("--summary", "Return instance summary only.");
            Option<string?> field = new("--field", "Dot/bracket field path.");
            Option<string?> inst = new("--instance", "Instance ID/GUID.");
            Option<int?> idx = new("--index", "Instance index.");
            Option<bool> vanilla = new("--vanilla", "Read unmodded vanilla asset.");
            Command c = new("read", "Read an EBX asset as JSON.") { name, summary, field, inst, idx, vanilla };
            c.SetHandler(ctx => RunSingleTool(ctx, "ebx_read", () =>
            {
                JsonObject a = new() { ["name"] = ctx.ParseResult.GetValueForArgument(name) };
                if (ctx.ParseResult.GetValueForOption(summary)) a["summaryOnly"] = true;
                if (ctx.ParseResult.GetValueForOption(vanilla)) a["vanilla"] = true;
                PutIf(a, "fieldPath", ctx.ParseResult.GetValueForOption(field));
                PutIf(a, "instanceId", ctx.ParseResult.GetValueForOption(inst));
                if (ctx.ParseResult.GetValueForOption(idx) is int i) a["instanceIndex"] = i;
                return a;
            }));
            ebx.AddCommand(c);
        }
        {
            Argument<string> name = new("name", "EBX path.");
            Option<string?> ops = new("--ops", "JSON array of patch operations.");
            Option<string?> opsFile = new("--ops-file", "Path to JSON file containing patch operations array.");
            Option<bool> dry = new("--dry-run", "Validate without saving.");
            Command c = new("patch", "Apply atomic JSON patch operations to an EBX asset.") { name, ops, opsFile, dry };
            c.SetHandler(ctx => RunSingleTool(ctx, "ebx_patch", () =>
            {
                string raw = ctx.ParseResult.GetValueForOption(opsFile) is string f ? File.ReadAllText(f)
                    : (ctx.ParseResult.GetValueForOption(ops) ?? throw new ArgumentException("Pass --ops or --ops-file."));
                return new JsonObject
                {
                    ["name"] = ctx.ParseResult.GetValueForArgument(name),
                    ["operations"] = JsonNode.Parse(raw)!.AsArray(),
                    ["dryRun"] = ctx.ParseResult.GetValueForOption(dry)
                };
            }));
            ebx.AddCommand(c);
        }
        {
            Argument<string> name = new("name", "New lowercase EBX path.");
            Argument<string> type = new("type", "Root EBX class type.");
            Option<string[]> bundles = new("--bundle", "Target bundle(s).") { AllowMultipleArgumentsPerToken = true };
            Command c = new("create", "Create a new EBX asset from scratch.") { name, type, bundles };
            c.SetHandler(ctx => RunSingleTool(ctx, "ebx_create", () =>
            {
                JsonObject a = new() { ["name"] = ctx.ParseResult.GetValueForArgument(name), ["type"] = ctx.ParseResult.GetValueForArgument(type) };
                string[] bs = ctx.ParseResult.GetValueForOption(bundles) ?? [];
                if (bs.Length > 0) a["bundles"] = ToJsonArr(bs);
                return a;
            }));
            ebx.AddCommand(c);
        }
        {
            Argument<string> src = new("source", "Source EBX path.");
            Argument<string> dst = new("target", "New destination EBX path.");
            Option<bool> noRes = new("--no-linked-res", "Do not duplicate linked RES/chunks.");
            Option<bool> recursive = new("--recursive", "Recursively duplicate dependencies matching --prefix.");
            Option<string?> prefix = new("--prefix", "Path prefix for recursive duplication.");
            Command c = new("duplicate", "Deep-duplicate an EBX asset with fresh GUIDs.") { src, dst, noRes, recursive, prefix };
            c.SetHandler(ctx => RunSingleTool(ctx, "ebx_duplicate", () =>
            {
                JsonObject a = new()
                {
                    ["source"] = ctx.ParseResult.GetValueForArgument(src),
                    ["target"] = ctx.ParseResult.GetValueForArgument(dst),
                    ["duplicateLinkedRes"] = !ctx.ParseResult.GetValueForOption(noRes),
                    ["recursive"] = ctx.ParseResult.GetValueForOption(recursive)
                };
                PutIf(a, "recursivePathPrefix", ctx.ParseResult.GetValueForOption(prefix));
                return a;
            }));
            ebx.AddCommand(c);
        }
        {
            Argument<string> name = new("name", "EBX path.");
            Argument<string> output = new("output", "Output file path.");
            Option<string> fmt = new("--format", () => "json", "json, dbx, or ebx.");
            Command c = new("export", "Export EBX to json, dbx, or ebx.") { name, output, fmt };
            c.SetHandler(ctx => RunSingleTool(ctx, "ebx_export", () => new JsonObject
            {
                ["name"] = ctx.ParseResult.GetValueForArgument(name),
                ["output"] = ctx.ParseResult.GetValueForArgument(output),
                ["format"] = ctx.ParseResult.GetValueForOption(fmt)
            }));
            ebx.AddCommand(c);
        }
        {
            Argument<string> name = new("name", "Target EBX path.");
            Argument<string> input = new("input", "Input .json or .ebx file.");
            Command c = new("import", "Import a .ebx.json or .ebx file into the project.") { name, input };
            c.SetHandler(ctx => RunSingleTool(ctx, "ebx_import", () => new JsonObject
            {
                ["name"] = ctx.ParseResult.GetValueForArgument(name),
                ["input"] = ctx.ParseResult.GetValueForArgument(input)
            }));
            ebx.AddCommand(c);
        }
        {
            Argument<string> name = new("name", "EBX path.");
            Command c = new("diff", "Semantic diff vs vanilla EBX.") { name };
            c.SetHandler(ctx => RunSingleTool(ctx, "ebx_diff", () => new JsonObject { ["name"] = ctx.ParseResult.GetValueForArgument(name) }));
            ebx.AddCommand(c);
        }
        {
            Argument<string> name = new("name", "EBX path.");
            Command c = new("validate", "Validate EBX pointers, GUIDs, bundles, and round-trip.") { name };
            c.SetHandler(ctx => RunSingleTool(ctx, "ebx_validate", () => new JsonObject { ["name"] = ctx.ParseResult.GetValueForArgument(name) }));
            ebx.AddCommand(c);
        }
        {
            Argument<string> name = new("name", "EBX path.");
            Command c = new("connections", "List Property/Event/Link connections.") { name };
            c.SetHandler(ctx => RunSingleTool(ctx, "ebx_connections_list", () => new JsonObject { ["name"] = ctx.ParseResult.GetValueForArgument(name) }));
            ebx.AddCommand(c);
        }

        root.AddCommand(ebx);
    }

    private static void AddResChunkShortcuts(RootCommand root)
    {
        Command res = new("res", "Export or import raw RES resources.");
        {
            Argument<string> n = new("name"); Argument<string> o = new("output");
            Command c = new("export", "Export RES bytes.") { n, o };
            c.SetHandler(ctx => RunSingleTool(ctx, "res_export", () => new JsonObject { ["name"] = ctx.ParseResult.GetValueForArgument(n), ["output"] = ctx.ParseResult.GetValueForArgument(o) }));
            res.AddCommand(c);
        }
        {
            Argument<string> n = new("name"); Argument<string> i = new("input");
            Option<string?> rt = new("--res-type");
            Command c = new("import", "Import RES bytes.") { n, i, rt };
            c.SetHandler(ctx => RunSingleTool(ctx, "res_import", () =>
            {
                JsonObject a = new() { ["name"] = ctx.ParseResult.GetValueForArgument(n), ["input"] = ctx.ParseResult.GetValueForArgument(i) };
                PutIf(a, "resType", ctx.ParseResult.GetValueForOption(rt));
                return a;
            }));
            res.AddCommand(c);
        }
        root.AddCommand(res);

        Command chk = new("chunk", "Export or import raw chunk bytes.");
        {
            Argument<string> id = new("id"); Argument<string> o = new("output");
            Command c = new("export", "Export chunk bytes.") { id, o };
            c.SetHandler(ctx => RunSingleTool(ctx, "chunk_export", () => new JsonObject { ["id"] = ctx.ParseResult.GetValueForArgument(id), ["output"] = ctx.ParseResult.GetValueForArgument(o) }));
            chk.AddCommand(c);
        }
        {
            Argument<string> id = new("id"); Argument<string> i = new("input");
            Command c = new("import", "Import chunk bytes.") { id, i };
            c.SetHandler(ctx => RunSingleTool(ctx, "chunk_import", () => new JsonObject { ["id"] = ctx.ParseResult.GetValueForArgument(id), ["input"] = ctx.ParseResult.GetValueForArgument(i) }));
            chk.AddCommand(c);
        }
        root.AddCommand(chk);
    }

    private static void AddTextureMeshSoundShortcuts(RootCommand root)
    {
        Command tex = new("texture", "Inspect, export (PNG/DDS), and import textures.");
        {
            Argument<string> n = new("name");
            Command c = new("info", "Inspect texture header.") { n };
            c.SetHandler(ctx => RunSingleTool(ctx, "texture_info", () => new JsonObject { ["name"] = ctx.ParseResult.GetValueForArgument(n) }));
            tex.AddCommand(c);
        }
        {
            Argument<string> n = new("name"); Argument<string> o = new("output");
            Command c = new("export", "Export texture to .png or .dds.") { n, o };
            c.SetHandler(ctx => RunSingleTool(ctx, "texture_export", () => new JsonObject { ["name"] = ctx.ParseResult.GetValueForArgument(n), ["output"] = ctx.ParseResult.GetValueForArgument(o) }));
            tex.AddCommand(c);
        }
        {
            Argument<string> n = new("name"); Argument<string> i = new("input");
            Option<string?> tpl = new("--template"); Option<string?> fmt = new("--format");
            Command c = new("import", "Import .png or .dds into a texture.") { n, i, tpl, fmt };
            c.SetHandler(ctx => RunSingleTool(ctx, "texture_import", () =>
            {
                JsonObject a = new() { ["name"] = ctx.ParseResult.GetValueForArgument(n), ["input"] = ctx.ParseResult.GetValueForArgument(i) };
                PutIf(a, "template", ctx.ParseResult.GetValueForOption(tpl));
                PutIf(a, "format", ctx.ParseResult.GetValueForOption(fmt));
                return a;
            }));
            tex.AddCommand(c);
        }
        root.AddCommand(tex);

        Command mesh = new("mesh", "Inspect MeshSet assets.");
        {
            Argument<string> n = new("name");
            Command c = new("info", "Inspect MeshSet header.") { n };
            c.SetHandler(ctx => RunSingleTool(ctx, "mesh_info", () => new JsonObject { ["name"] = ctx.ParseResult.GetValueForArgument(n) }));
            mesh.AddCommand(c);
        }
        {
            Argument<string> n = new("name"); Argument<string> o = new("output");
            Command c = new("export-bbox", "Export MeshSet bounding box as OBJ.") { n, o };
            c.SetHandler(ctx => RunSingleTool(ctx, "mesh_export_bbox_obj", () => new JsonObject { ["name"] = ctx.ParseResult.GetValueForArgument(n), ["output"] = ctx.ParseResult.GetValueForArgument(o) }));
            mesh.AddCommand(c);
        }
        root.AddCommand(mesh);

        Command snd = new("sound", "Inspect SoundWaveAsset EBX and referenced chunks.");
        {
            Argument<string> n = new("name");
            Command c = new("info", "Inspect sound asset chunks.") { n };
            c.SetHandler(ctx => RunSingleTool(ctx, "sound_info", () => new JsonObject { ["name"] = ctx.ParseResult.GetValueForArgument(n) }));
            snd.AddCommand(c);
        }
        root.AddCommand(snd);
    }

    private static void AddStringsShortcuts(RootCommand root)
    {
        Command str = new("strings", "Read, search, edit, and export GW2 localized string databases.");
        Option<string> dbOpt = new("--db", () => "localization/us_loc", "UITextDatabase EBX path.");
        {
            Command c = new("dbs", "List all UITextDatabase assets.");
            c.SetHandler(ctx => RunSingleTool(ctx, "strings_list_databases", () => new JsonObject()));
            str.AddCommand(c);
        }
        {
            Argument<string> q = new("query"); Option<int> lim = new("--limit", () => 50);
            Command c = new("search", "Search localized strings.") { q, dbOpt, lim };
            c.SetHandler(ctx => RunSingleTool(ctx, "strings_search", () => new JsonObject
            {
                ["query"] = ctx.ParseResult.GetValueForArgument(q),
                ["database"] = ctx.ParseResult.GetValueForOption(dbOpt),
                ["limit"] = ctx.ParseResult.GetValueForOption(lim)
            }));
            str.AddCommand(c);
        }
        {
            Argument<string> id = new("id");
            Command c = new("get", "Get localized string by ID_... or hex hash.") { id, dbOpt };
            c.SetHandler(ctx => RunSingleTool(ctx, "strings_get", () => new JsonObject
            {
                ["id"] = ctx.ParseResult.GetValueForArgument(id),
                ["database"] = ctx.ParseResult.GetValueForOption(dbOpt)
            }));
            str.AddCommand(c);
        }
        {
            Argument<string> id = new("id"); Argument<string> val = new("value");
            Command c = new("set", "Set localized string in active project.") { id, val, dbOpt };
            c.SetHandler(ctx => RunSingleTool(ctx, "strings_set", () => new JsonObject
            {
                ["id"] = ctx.ParseResult.GetValueForArgument(id),
                ["value"] = ctx.ParseResult.GetValueForArgument(val),
                ["database"] = ctx.ParseResult.GetValueForOption(dbOpt)
            }));
            str.AddCommand(c);
        }
        {
            Argument<string> o = new("output");
            Command c = new("export", "Export string table to JSON.") { o, dbOpt };
            c.SetHandler(ctx => RunSingleTool(ctx, "strings_export", () => new JsonObject
            {
                ["output"] = ctx.ParseResult.GetValueForArgument(o),
                ["database"] = ctx.ParseResult.GetValueForOption(dbOpt)
            }));
            str.AddCommand(c);
        }
        root.AddCommand(str);
    }

    private static void AddBundleShortcuts(RootCommand root)
    {
        Command bnd = new("bundle", "List, create, and modify bundle memberships.");
        {
            Argument<string?> q = new("query", () => null); Option<int> lim = new("--limit", () => 100);
            Command c = new("list", "List bundles.") { q, lim };
            c.SetHandler(ctx => RunSingleTool(ctx, "list_bundles", () =>
            {
                JsonObject a = new() { ["limit"] = ctx.ParseResult.GetValueForOption(lim) };
                PutIf(a, "query", ctx.ParseResult.GetValueForArgument(q));
                return a;
            }));
            bnd.AddCommand(c);
        }
        {
            Argument<string> n = new("name"); Argument<string> sb = new("superbundle");
            Command c = new("create", "Create a new bundle.") { n, sb };
            c.SetHandler(ctx => RunSingleTool(ctx, "bundle_create", () => new JsonObject
            {
                ["name"] = ctx.ParseResult.GetValueForArgument(n),
                ["superBundle"] = ctx.ParseResult.GetValueForArgument(sb)
            }));
            bnd.AddCommand(c);
        }
        {
            Argument<string> kind = new("kind"); Argument<string> n = new("name");
            Option<string[]> add = new("--add") { AllowMultipleArgumentsPerToken = true };
            Option<string[]> rem = new("--remove") { AllowMultipleArgumentsPerToken = true };
            Command c = new("modify", "Add/remove an asset from bundles.") { kind, n, add, rem };
            c.SetHandler(ctx => RunSingleTool(ctx, "bundle_modify_asset", () => new JsonObject
            {
                ["kind"] = ctx.ParseResult.GetValueForArgument(kind),
                ["name"] = ctx.ParseResult.GetValueForArgument(n),
                ["addBundles"] = ToJsonArr(ctx.ParseResult.GetValueForOption(add) ?? []),
                ["removeBundles"] = ToJsonArr(ctx.ParseResult.GetValueForOption(rem) ?? [])
            }));
            bnd.AddCommand(c);
        }
        {
            Argument<string> n = new("name"); Argument<string> b = new("bundle");
            Option<bool> dry = new("--dry-run");
            Command c = new("add-deps", "Add an EBX and its transitive deps to a bundle.") { n, b, dry };
            c.SetHandler(ctx => RunSingleTool(ctx, "bundle_add_asset_with_deps", () => new JsonObject
            {
                ["name"] = ctx.ParseResult.GetValueForArgument(n),
                ["bundle"] = ctx.ParseResult.GetValueForArgument(b),
                ["dryRun"] = ctx.ParseResult.GetValueForOption(dry)
            }));
            bnd.AddCommand(c);
        }
        root.AddCommand(bnd);
    }

    private static void AddInitFsShortcuts(RootCommand root)
    {
        Command ifs = new("initfs", "List, read, and edit initfs_Win32 files.");
        {
            Argument<string?> q = new("query", () => null);
            Command c = new("list", "List initfs files.") { q };
            c.SetHandler(ctx => RunSingleTool(ctx, "initfs_list", () =>
            {
                JsonObject a = new();
                PutIf(a, "query", ctx.ParseResult.GetValueForArgument(q));
                return a;
            }));
            ifs.AddCommand(c);
        }
        {
            Argument<string> n = new("name");
            Command c = new("read", "Read an initfs file.") { n };
            c.SetHandler(ctx => RunSingleTool(ctx, "initfs_read", () => new JsonObject { ["name"] = ctx.ParseResult.GetValueForArgument(n) }));
            ifs.AddCommand(c);
        }
        {
            Argument<string> n = new("name"); Option<string?> content = new("--content"); Option<string?> file = new("--file");
            Command c = new("set", "Add or override an initfs file.") { n, content, file };
            c.SetHandler(ctx => RunSingleTool(ctx, "initfs_set", () =>
            {
                JsonObject a = new() { ["name"] = ctx.ParseResult.GetValueForArgument(n) };
                PutIf(a, "content", ctx.ParseResult.GetValueForOption(content));
                PutIf(a, "inputFile", ctx.ParseResult.GetValueForOption(file));
                return a;
            }));
            ifs.AddCommand(c);
        }
        root.AddCommand(ifs);
    }

    private static void AddProjectShortcuts(RootCommand root)
    {
        Command proj = new("project", "Create, inspect, validate, diff, revert, undo/redo, and build AI mod projects.");
        {
            Argument<string> dir = new("dir"); Argument<string> title = new("title"); Option<string> author = new("--author", () => "AI Modder");
            Command c = new("new", "Create a new AI mod project.") { dir, title, author };
            c.SetHandler(ctx => RunSingleTool(ctx, "project_new", () => new JsonObject
            {
                ["dir"] = ctx.ParseResult.GetValueForArgument(dir),
                ["title"] = ctx.ParseResult.GetValueForArgument(title),
                ["author"] = ctx.ParseResult.GetValueForOption(author)
            }));
            proj.AddCommand(c);
        }
        {
            Command c = new("status", "Show active project status.");
            c.SetHandler(ctx => RunSingleTool(ctx, "project_status", () => new JsonObject()));
            proj.AddCommand(c);
        }
        {
            Argument<string> output = new("output"); Option<string> fmt = new("--format", () => "v6", "v6, v5, or both.");
            Command c = new("build", "Build project into .fbmod (v6, v5, or both).") { output, fmt };
            c.SetHandler(ctx => RunSingleTool(ctx, "project_build_mod", () => new JsonObject
            {
                ["output"] = ctx.ParseResult.GetValueForArgument(output),
                ["format"] = ctx.ParseResult.GetValueForOption(fmt)
            }));
            proj.AddCommand(c);
        }
        {
            Command c = new("validate", "Validate all modified EBX assets.");
            c.SetHandler(ctx => RunSingleTool(ctx, "project_validate", () => new JsonObject()));
            proj.AddCommand(c);
        }
        {
            Command c = new("diff", "Diff all modified EBX assets vs vanilla.");
            c.SetHandler(ctx => RunSingleTool(ctx, "project_diff", () => new JsonObject()));
            proj.AddCommand(c);
        }
        {
            Argument<string> kind = new("kind"); Argument<string> name = new("name");
            Command c = new("revert", "Revert an asset from the active project.") { kind, name };
            c.SetHandler(ctx => RunSingleTool(ctx, "project_revert", () => new JsonObject
            {
                ["kind"] = ctx.ParseResult.GetValueForArgument(kind),
                ["name"] = ctx.ParseResult.GetValueForArgument(name)
            }));
            proj.AddCommand(c);
        }
        {
            Command c = new("undo", "Undo last project change.");
            c.SetHandler(ctx => RunSingleTool(ctx, "project_undo", () => new JsonObject()));
            proj.AddCommand(c);
        }
        {
            Command c = new("redo", "Redo last undone change.");
            c.SetHandler(ctx => RunSingleTool(ctx, "project_redo", () => new JsonObject()));
            proj.AddCommand(c);
        }
        root.AddCommand(proj);
    }

    private static void AddModShortcuts(RootCommand root)
    {
        {
            Argument<string> path = new("path");
            Command c = new("mod-inspect", "Inspect any .fbmod (v4/v5/v6) file.") { path };
            c.SetHandler(ctx => RunSingleTool(ctx, "mod_inspect", () => new JsonObject { ["path"] = ctx.ParseResult.GetValueForArgument(path) }));
            root.AddCommand(c);
        }
        {
            Argument<string> path = new("path"); Argument<string> dir = new("project-dir");
            Command c = new("mod-unpack", "Unpack a .fbmod (v4/v5/v6) into an editable AI project.") { path, dir };
            c.SetHandler(ctx => RunSingleTool(ctx, "mod_unpack_to_project", () => new JsonObject
            {
                ["path"] = ctx.ParseResult.GetValueForArgument(path),
                ["projectDir"] = ctx.ParseResult.GetValueForArgument(dir)
            }));
            root.AddCommand(c);
        }
        {
            Argument<string> outDir = new("mod-data-dir");
            Option<string[]> mods = new("--mod", "Path(s) to .fbmod v6 files (omit to build & apply active project).") { AllowMultipleArgumentsPerToken = true };
            Command c = new("mod-apply", "Apply .fbmod(s) or active project to a ModData directory.") { outDir, mods };
            c.SetHandler(ctx => RunSingleTool(ctx, "mod_apply", () =>
            {
                JsonObject a = new() { ["modDataDir"] = ctx.ParseResult.GetValueForArgument(outDir) };
                string[] ms = ctx.ParseResult.GetValueForOption(mods) ?? [];
                if (ms.Length > 0) a["mods"] = ToJsonArr(ms);
                return a;
            }));
            root.AddCommand(c);
        }
    }

    private static void AddSchemaShortcuts(RootCommand root)
    {
        Command sch = new("schema", "Build and query the merged EBX type schema catalog.");
        {
            Option<int> max = new("--max-assets", () => 0); Option<bool> force = new("--force");
            Command c = new("build", "Scan EBX headers and build schema catalog cache.") { max, force };
            c.SetHandler(ctx => RunSingleTool(ctx, "generate_schema", () => new JsonObject
            {
                ["maxAssets"] = ctx.ParseResult.GetValueForOption(max),
                ["forceRebuild"] = ctx.ParseResult.GetValueForOption(force)
            }));
            sch.AddCommand(c);
        }
        {
            Argument<string?> q = new("query", () => null); Option<int> lim = new("--limit", () => 100);
            Command c = new("types", "List EBX types.") { q, lim };
            c.SetHandler(ctx => RunSingleTool(ctx, "list_types", () =>
            {
                JsonObject a = new() { ["limit"] = ctx.ParseResult.GetValueForOption(lim) };
                PutIf(a, "query", ctx.ParseResult.GetValueForArgument(q));
                return a;
            }));
            sch.AddCommand(c);
        }
        {
            Argument<string> t = new("type");
            Command c = new("info", "Inspect an EBX type's fields and inheritance.") { t };
            c.SetHandler(ctx => RunSingleTool(ctx, "get_type_info", () => new JsonObject { ["type"] = ctx.ParseResult.GetValueForArgument(t) }));
            sch.AddCommand(c);
        }
        root.AddCommand(sch);
    }

    private static void AddGw2Shortcuts(RootCommand root)
    {
        Command gw2 = new("gw2", "PvZ: GW2-specific discovery, inspection, and rule-audit helpers.");
        {
            Argument<string?> q = new("query", () => null); Option<string> cat = new("--category", () => "all"); Option<int> lim = new("--limit", () => 50);
            Command c = new("ui", "Find reusable GW2 UI textures, icons, widgets, fonts, styles, and mode art.") { q, cat, lim };
            c.SetHandler(ctx => RunSingleTool(ctx, "gw2_find_reusable_ui", () =>
            {
                JsonObject a = new() { ["category"] = ctx.ParseResult.GetValueForOption(cat), ["limit"] = ctx.ParseResult.GetValueForOption(lim) };
                PutIf(a, "query", ctx.ParseResult.GetValueForArgument(q));
                return a;
            }));
            gw2.AddCommand(c);
        }
        {
            Argument<string> q = new("query");
            Command c = new("character", "Inspect a GW2 character kit/blueprint asset graph.") { q };
            c.SetHandler(ctx => RunSingleTool(ctx, "gw2_inspect_character", () => new JsonObject { ["query"] = ctx.ParseResult.GetValueForArgument(q) }));
            gw2.AddCommand(c);
        }
        {
            Argument<string> q = new("query");
            Command c = new("weapon", "Inspect a GW2 weapon unlock/blueprint.") { q };
            c.SetHandler(ctx => RunSingleTool(ctx, "gw2_inspect_weapon", () => new JsonObject { ["query"] = ctx.ParseResult.GetValueForArgument(q) }));
            gw2.AddCommand(c);
        }
        {
            Argument<string> q = new("query");
            Command c = new("mode", "Inspect a GW2 game mode.") { q };
            c.SetHandler(ctx => RunSingleTool(ctx, "gw2_inspect_mode", () => new JsonObject { ["query"] = ctx.ParseResult.GetValueForArgument(q) }));
            gw2.AddCommand(c);
        }
        {
            Command c = new("audit", "Audit active project against GW2 style/reuse and safety rules.");
            c.SetHandler(ctx => RunSingleTool(ctx, "gw2_audit_mod", () => new JsonObject()));
            gw2.AddCommand(c);
        }
        root.AddCommand(gw2);
    }

    private static void AddUtilityShortcuts(RootCommand root)
    {
        {
            Argument<string> text = new("text");
            Command c = new("hash", "Compute Frostbite hashes (djb2, djb2_lower, djb2a, GW2 localized string ID).") { text };
            c.SetHandler(ctx => RunSingleTool(ctx, "hash_string", () => new JsonObject { ["text"] = ctx.ParseResult.GetValueForArgument(text) }));
            root.AddCommand(c);
        }
        {
            Option<string?> seed = new("--seed", "Optional seed for deterministic GUID.");
            Command c = new("guid", "Generate a random or deterministic GUID.") { seed };
            c.SetHandler(ctx => RunSingleTool(ctx, "guid_new", () =>
            {
                JsonObject a = new();
                PutIf(a, "seed", ctx.ParseResult.GetValueForOption(seed));
                return a;
            }));
            root.AddCommand(c);
        }
    }

    private static AiToolDispatcher CreateAiDispatcher(InvocationContext ctx, bool autoLoad, bool defaultVerbose)
    {
        bool verbose = ctx.ParseResult.GetValueForOption(s_aiVerboseOption) || (defaultVerbose && !ctx.ParseResult.GetValueForOption(s_aiJsonOption));
        ModWorkspace ws = new((lvl, msg) =>
        {
            if (verbose || lvl is "WARN" or "ERROR")
            {
                Console.Error.WriteLine($"[{lvl}] {msg}");
            }
        });
        FrostyLogger.Logger = ws.Logger;

        if (autoLoad)
        {
            string? game = ctx.ParseResult.GetValueForOption(s_aiGameOption);
            string? baseDir = ctx.ParseResult.GetValueForOption(s_aiBaseDirOption);
            string? sdk = ctx.ParseResult.GetValueForOption(s_aiSdkOption);
            string? k1 = TryGetKeyPath(ctx, key1Option);
            string? k2 = TryGetKeyPath(ctx, key2Option);
            string? k3 = TryGetKeyPath(ctx, key3Option);
            if (!string.IsNullOrEmpty(game))
            {
                ws.LoadGame(game, baseDir, sdk, k1, k2, k3);
            }

            string? project = ctx.ParseResult.GetValueForOption(s_aiProjectOption);
            if (!string.IsNullOrEmpty(project))
            {
                ws.OpenProject(project);
            }
        }

        return new AiToolDispatcher(ws);
    }

    private static string? TryGetKeyPath(InvocationContext ctx, Option<FileInfo?> opt)
    {
        try { return ctx.ParseResult.GetValueForOption(opt)?.FullName; }
        catch { return null; }
    }

    private static void RunSingleTool(InvocationContext ctx, string toolName, Func<JsonObject> buildArgs)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            AiToolDispatcher disp = CreateAiDispatcher(ctx, autoLoad: true, defaultVerbose: false);
            JsonObject args = buildArgs();
            JsonObject res = disp.CallTool(toolName, args);
            WriteJsonOutput(ctx, res);
            ctx.ExitCode = res["ok"]?.GetValue<bool>() == true ? 0 : 1;
        }
        catch (Exception ex)
        {
            WriteJsonOutput(ctx, new JsonObject { ["ok"] = false, ["tool"] = toolName, ["error"] = ex.Message });
            ctx.ExitCode = 1;
        }
    }

    private static void WriteJsonOutput(InvocationContext ctx, JsonObject obj)
    {
        bool compact = ctx.ParseResult.GetValueForOption(s_aiCompactOption);
        Console.WriteLine(obj.ToJsonString(compact ? s_jsonCompact : s_jsonPretty));
    }

    private static void PutIf(JsonObject obj, string key, string? val)
    {
        if (!string.IsNullOrEmpty(val)) obj[key] = val;
    }

    private static JsonArray ToJsonArr(IEnumerable<string> items) =>
        new(items.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
}
