using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Frosty.Ai.Core.Rpc;

/// <summary>
/// Model Context Protocol (MCP) JSON-RPC 2.0 server over stdin/stdout (newline-delimited JSON).
/// Allows any MCP-capable AI client (Antigravity, Claude Desktop, Claude Code, Cursor, VS Code, etc.)
/// to inspect and edit Frostbite/GW2 mods inside a persistent, fast session.
/// </summary>
public sealed class McpStdioServer
{
    private readonly AiToolDispatcher m_dispatcher;
    private readonly string m_repoRoot;
    private static readonly JsonSerializerOptions s_compact = AiToolDispatcher.CompactJson;

    public McpStdioServer(AiToolDispatcher inDispatcher, string? inRepoRoot = null)
    {
        m_dispatcher = inDispatcher;
        m_repoRoot = inRepoRoot ?? FindRepoRoot();
    }

    public int Run()
    {
        using StreamReader reader = new(Console.OpenStandardInput(), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        using StreamWriter writer = new(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            // Support Content-Length framing if a client sends LSP-style headers.
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                int len = int.Parse(line["Content-Length:".Length..].Trim());
                while (!string.IsNullOrEmpty(reader.ReadLine())) { }
                char[] buf = new char[len];
                int read = 0;
                while (read < len)
                {
                    int r = reader.Read(buf, read, len - read);
                    if (r <= 0) break;
                    read += r;
                }
                line = new string(buf, 0, read);
                JsonObject? respLsp = HandleMessage(line);
                if (respLsp is not null)
                {
                    byte[] payload = Encoding.UTF8.GetBytes(respLsp.ToJsonString(s_compact));
                    writer.Write($"Content-Length: {payload.Length}\r\n\r\n");
                    writer.Write(Encoding.UTF8.GetString(payload));
                    writer.Flush();
                }
                continue;
            }

            JsonObject? resp = HandleMessage(line);
            if (resp is not null)
            {
                writer.WriteLine(resp.ToJsonString(s_compact));
            }
        }
        return 0;
    }

    public JsonObject? HandleMessage(string rawJson)
    {
        JsonNode? id = null;
        try
        {
            JsonObject req = JsonNode.Parse(rawJson)?.AsObject()
                ?? throw new InvalidDataException("Request must be a JSON object.");
            id = req["id"]?.DeepClone();
            string method = req["method"]?.GetValue<string>() ?? string.Empty;
            JsonObject prms = req["params"]?.AsObject() ?? new JsonObject();

            if (method == "notifications/initialized" || method == "notifications/cancelled")
            {
                return null;
            }

            JsonObject result = method switch
            {
                "initialize" => new JsonObject
                {
                    ["protocolVersion"] = "2024-11-05",
                    ["serverInfo"] = new JsonObject { ["name"] = "frosty-ai-editor", ["version"] = "2.0.0-ai" },
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false },
                        ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false }
                    },
                    ["instructions"] = "Read frosty://rules/gw2 before creating new PvZ: GW2 characters, modes, or UI systems. Always call gw2_find_reusable_ui before importing textures, and call gw2_audit_mod before project_build_mod."
                },
                "ping" => new JsonObject(),
                "tools/list" => BuildToolsList(),
                "tools/call" => BuildToolCall(prms),
                "resources/list" => BuildResourcesList(),
                "resources/read" => BuildResourceRead(prms),
                _ => throw new NotSupportedException($"Method not found: {method}")
            };

            if (id is null) return null;
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }
        catch (NotSupportedException ex)
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = ex.Message }
            };
        }
        catch (Exception ex)
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["error"] = new JsonObject { ["code"] = -32603, ["message"] = ex.Message }
            };
        }
    }

    private JsonObject BuildToolsList()
    {
        JsonArray arr = new();
        foreach (AiToolDefinition t in m_dispatcher.ListTools())
        {
            arr.Add(new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["inputSchema"] = t.InputSchema.DeepClone()
            });
        }
        return new JsonObject { ["tools"] = arr };
    }

    private JsonObject BuildToolCall(JsonObject prms)
    {
        string name = prms["name"]?.GetValue<string>() ?? string.Empty;
        JsonObject args = prms["arguments"]?.AsObject() ?? new JsonObject();
        JsonObject res = m_dispatcher.CallTool(name, args);
        bool isErr = res["ok"]?.GetValue<bool>() != true;
        return new JsonObject
        {
            ["isError"] = isErr,
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = res.ToJsonString(AiToolDispatcher.PrettyJson)
                }
            }
        };
    }

    private JsonObject BuildResourcesList() => new()
    {
        ["resources"] = new JsonArray
        {
            new JsonObject { ["uri"] = "frosty://rules/gw2", ["name"] = "GW2 Modding Rules", ["mimeType"] = "text/markdown", ["description"] = "Mandatory GW2 style, art reuse, UI, character, mode, and safety rules." },
            new JsonObject { ["uri"] = "frosty://catalog/gw2", ["name"] = "GW2 Asset Catalog", ["mimeType"] = "text/markdown", ["description"] = "Verified PvZ: GW2 asset folders, types, fonts, superbundles, and example paths." },
            new JsonObject { ["uri"] = "frosty://status", ["name"] = "Workspace Status", ["mimeType"] = "application/json", ["description"] = "Current loaded game and project status." }
        }
    };

    private JsonObject BuildResourceRead(JsonObject prms)
    {
        string uri = prms["uri"]?.GetValue<string>() ?? string.Empty;
        (string Mime, string Text) = uri switch
        {
            "frosty://rules/gw2" => ("text/markdown", ReadDocOrFallback("docs/GW2_MODDING_RULES.md", "docs/GW2_MODDING_RULES.md not found in workspace.")),
            "frosty://catalog/gw2" => ("text/markdown", ReadDocOrFallback("docs/GW2_ASSET_CATALOG.md", "docs/GW2_ASSET_CATALOG.md not found in workspace.")),
            "frosty://status" => ("application/json", m_dispatcher.CallTool("game_info").ToJsonString(AiToolDispatcher.PrettyJson)),
            _ => throw new FileNotFoundException($"Unknown resource URI: {uri}")
        };
        return new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject { ["uri"] = uri, ["mimeType"] = Mime, ["text"] = Text }
            }
        };
    }

    private string ReadDocOrFallback(string rel, string fallback)
    {
        string p = Path.Combine(m_repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(p) ? File.ReadAllText(p) : fallback;
    }

    private static string FindRepoRoot()
    {
        string? cur = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && cur is not null; i++)
        {
            if (File.Exists(Path.Combine(cur, "docs", "GW2_MODDING_RULES.md"))) return cur;
            cur = Directory.GetParent(cur)?.FullName;
        }
        return Directory.GetCurrentDirectory();
    }
}

/// <summary>
/// Loopback-only HTTP JSON-RPC bridge embedded in FrostyEditor GUI so external AI agents can inspect
/// and edit the live open workspace (protected by a per-session random X-Frosty-Token header).
/// </summary>
public sealed class LocalAiBridgeServer : IDisposable
{
    private readonly AiToolDispatcher m_dispatcher;
    private readonly McpStdioServer m_mcp;
    private HttpListener? m_listener;
    private CancellationTokenSource? m_cts;

    public bool IsRunning => m_listener?.IsListening == true;
    public int Port { get; private set; }
    public string Token { get; private set; } = string.Empty;
    public string BaseUrl => $"http://127.0.0.1:{Port}/";

    public LocalAiBridgeServer(AiToolDispatcher inDispatcher)
    {
        m_dispatcher = inDispatcher;
        m_mcp = new McpStdioServer(inDispatcher);
    }

    public void Start(int port = 17842, string? token = null)
    {
        if (IsRunning) return;
        Port = port;
        Token = string.IsNullOrEmpty(token) ? Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) : token;
        m_listener = new HttpListener();
        m_listener.Prefixes.Add(BaseUrl);
        m_listener.Start();
        m_cts = new CancellationTokenSource();
        _ = Task.Run(() => LoopAsync(m_cts.Token));
    }

    public void Stop()
    {
        try { m_cts?.Cancel(); } catch { }
        try { m_listener?.Stop(); m_listener?.Close(); } catch { }
        m_listener = null;
        m_cts?.Dispose();
        m_cts = null;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && m_listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try { ctx = await m_listener.GetContextAsync().ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleContextAsync(ctx), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        try
        {
            if (ctx.Request.RemoteEndPoint?.Address is not null && !IPAddress.IsLoopback(ctx.Request.RemoteEndPoint.Address))
            {
                await WriteJsonAsync(ctx.Response, 403, new JsonObject { ["ok"] = false, ["error"] = "Loopback only." });
                return;
            }

            string path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path == "/health" && ctx.Request.HttpMethod == "GET")
            {
                await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["ok"] = true, ["server"] = "frosty-ai-bridge" });
                return;
            }

            string? provided = ctx.Request.Headers["X-Frosty-Token"];
            if (string.IsNullOrEmpty(provided))
            {
                string? auth = ctx.Request.Headers["Authorization"];
                if (auth is not null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    provided = auth["Bearer ".Length..].Trim();
                }
            }
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(provided ?? string.Empty), Encoding.UTF8.GetBytes(Token)))
            {
                await WriteJsonAsync(ctx.Response, 401, new JsonObject { ["ok"] = false, ["error"] = "Missing or invalid X-Frosty-Token." });
                return;
            }

            if (path == "/tools" && ctx.Request.HttpMethod == "GET")
            {
                JsonArray arr = new(m_dispatcher.ListTools().Select(t => (JsonNode?)new JsonObject
                {
                    ["name"] = t.Name, ["description"] = t.Description, ["inputSchema"] = t.InputSchema.DeepClone()
                }).ToArray());
                await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["ok"] = true, ["tools"] = arr });
                return;
            }

            using StreamReader sr = new(ctx.Request.InputStream, Encoding.UTF8);
            string body = await sr.ReadToEndAsync().ConfigureAwait(false);

            if (path == "/call" && ctx.Request.HttpMethod == "POST")
            {
                JsonObject req = JsonNode.Parse(body)?.AsObject() ?? new JsonObject();
                string tool = req["tool"]?.GetValue<string>() ?? string.Empty;
                JsonObject args = req["args"]?.AsObject() ?? new JsonObject();
                JsonObject res = m_dispatcher.CallTool(tool, args);
                await WriteJsonAsync(ctx.Response, 200, res);
                return;
            }

            if (path == "/batch" && ctx.Request.HttpMethod == "POST")
            {
                JsonObject req = JsonNode.Parse(body)?.AsObject() ?? new JsonObject();
                JsonArray calls = req["calls"]?.AsArray() ?? new JsonArray();
                bool stop = req["stopOnError"]?.GetValue<bool>() ?? true;
                await WriteJsonAsync(ctx.Response, 200, m_dispatcher.RunBatch(calls, stop));
                return;
            }

            if (path == "/rpc" && ctx.Request.HttpMethod == "POST")
            {
                JsonObject? resp = m_mcp.HandleMessage(body);
                await WriteJsonAsync(ctx.Response, 200, resp ?? new JsonObject { ["ok"] = true });
                return;
            }

            await WriteJsonAsync(ctx.Response, 404, new JsonObject { ["ok"] = false, ["error"] = $"Unknown endpoint {path}" });
        }
        catch (Exception ex)
        {
            try { await WriteJsonAsync(ctx.Response, 500, new JsonObject { ["ok"] = false, ["error"] = ex.Message }); } catch { }
        }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int status, JsonObject body)
    {
        resp.StatusCode = status;
        resp.ContentType = "application/json; charset=utf-8";
        byte[] bytes = Encoding.UTF8.GetBytes(body.ToJsonString(AiToolDispatcher.CompactJson));
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        resp.OutputStream.Close();
    }

    public void Dispose() => Stop();
}
