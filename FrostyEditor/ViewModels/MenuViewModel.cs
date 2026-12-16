using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Frosty.Ai.Core.Rpc;
using FrostyEditor.Utils;

namespace FrostyEditor.ViewModels;

public partial class MenuViewModel : ViewModelBase
{
    [ObservableProperty]
    private string m_bridgeMenuHeader = "Start AI Bridge (localhost:17842)";

    public void RefreshBridgeHeader()
    {
        BridgeMenuHeader = App.AiBridge.IsRunning
            ? $"Stop AI Bridge (:{App.AiBridge.Port})"
            : "Start AI Bridge (localhost:17842)";
    }

    [RelayCommand]
    private async Task NewProject()
    {
        IStorageFolder? folder = await FileService.OpenFolderAsync("Choose New Project Folder");
        if (folder is null) return;
        string? title = await FileService.PromptTextAsync("New Mod Project", "Mod title:", "My GW2 Mod");
        if (string.IsNullOrWhiteSpace(title)) return;
        string? author = await FileService.PromptTextAsync("New Mod Project", "Author:", "Modder") ?? "Modder";
        var res = App.Dispatcher.CallTool("project_new", new JsonObject
        {
            ["dir"] = folder.Path.LocalPath,
            ["title"] = title.Trim(),
            ["author"] = author.Trim()
        });
        if (res["ok"]?.GetValue<bool>() != true)
        {
            await FileService.ShowMessageAsync("Error", res["error"]?.GetValue<string>() ?? "Failed to create project.");
        }
    }

    [RelayCommand]
    private async Task OpenProject()
    {
        IStorageFolder? folder = await FileService.OpenFolderAsync("Open Project Folder (containing project.json)");
        if (folder is null) return;
        var res = App.Dispatcher.CallTool("project_open", new JsonObject { ["dir"] = folder.Path.LocalPath });
        if (res["ok"]?.GetValue<bool>() != true)
        {
            await FileService.ShowMessageAsync("Error", res["error"]?.GetValue<string>() ?? "Failed to open project.");
        }
    }

    [RelayCommand]
    private void SaveProject() => App.Dispatcher.CallTool("project_save");

    [RelayCommand]
    private void Undo() => App.Dispatcher.CallTool("project_undo");

    [RelayCommand]
    private void Redo() => App.Dispatcher.CallTool("project_redo");

    [RelayCommand]
    private async Task ExportModV6() => await ExportMod("v6");

    [RelayCommand]
    private async Task ExportModV5() => await ExportMod("v5");

    [RelayCommand]
    private async Task ExportModBoth() => await ExportMod("both");

    private async Task ExportMod(string format)
    {
        if (App.Workspace.Project is null)
        {
            await FileService.ShowMessageAsync("No Project", "Create or open a project first.");
            return;
        }
        IStorageFile? file = await FileService.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = $"Export Mod ({format})",
            SuggestedFileName = $"{App.Workspace.Project.Details.Title}.fbmod",
            DefaultExtension = "fbmod",
            FileTypeChoices = new FilePickerFileType[] { new("Frosty Mod (*.fbmod)") { Patterns = new[] { "*.fbmod" } } }
        });
        if (file is null) return;
        string outPath = file.Path.LocalPath;
        JsonObject res = await Task.Run(() => App.Dispatcher.CallTool("project_build_mod", new JsonObject
        {
            ["output"] = outPath,
            ["format"] = format
        }));
        await FileService.ShowMessageAsync(
            res["ok"]?.GetValue<bool>() == true ? "Mod Exported" : "Export Failed",
            res.ToJsonString(AiToolDispatcher.PrettyJson));
    }

    [RelayCommand]
    private async Task ApplyToModData()
    {
        IStorageFolder? folder = await FileService.OpenFolderAsync("Select Output ModData Directory");
        if (folder is null) return;
        string outDir = folder.Path.LocalPath;
        JsonObject res = await Task.Run(() => App.Dispatcher.CallTool("mod_apply", new JsonObject { ["modDataDir"] = outDir }));
        await FileService.ShowMessageAsync(
            res["ok"]?.GetValue<bool>() == true ? "ModData Generated" : "Apply Failed",
            res.ToJsonString(AiToolDispatcher.PrettyJson));
    }

    [RelayCommand]
    private void Exit()
    {
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    [RelayCommand]
    private async Task GenerateSchema()
    {
        JsonObject res = await Task.Run(() => App.Dispatcher.CallTool("generate_schema"));
        await FileService.ShowMessageAsync("Type Schema", res.ToJsonString(AiToolDispatcher.PrettyJson));
    }

    [RelayCommand]
    private async Task BuildReferenceIndex()
    {
        JsonObject res = await Task.Run(() => App.Dispatcher.CallTool("build_reference_index"));
        await FileService.ShowMessageAsync("Reference Index", res.ToJsonString(AiToolDispatcher.PrettyJson));
    }

    [RelayCommand]
    private async Task ValidateProject()
    {
        JsonObject res = await Task.Run(() => App.Dispatcher.CallTool("project_validate"));
        App.MainViewModel?.ShowTextDocument("Validation", "Validation", res.ToJsonString(AiToolDispatcher.PrettyJson));
    }

    [RelayCommand]
    private async Task AuditGw2()
    {
        JsonObject res = await Task.Run(() => App.Dispatcher.CallTool("gw2_audit_mod"));
        App.MainViewModel?.ShowTextDocument("GW2 Audit", "GW2 Audit", res.ToJsonString(AiToolDispatcher.PrettyJson));
    }

    [RelayCommand]
    private async Task CreateEbxAsset()
    {
        string? name = await FileService.PromptTextAsync("Create EBX", "New lowercase EBX path (e.g. mods/my_asset):", "mods/new_asset");
        if (string.IsNullOrWhiteSpace(name)) return;
        string? type = await FileService.PromptTextAsync("Create EBX", "Root EBX class type (e.g. BuffData, UnlockAsset):", "UnlockAsset");
        if (string.IsNullOrWhiteSpace(type)) return;
        JsonObject res = App.Dispatcher.CallTool("ebx_create", new JsonObject { ["name"] = name.Trim(), ["type"] = type.Trim() });
        if (res["ok"]?.GetValue<bool>() == true)
        {
            App.MainViewModel?.OpenAsset("ebx", name.Trim().ToLowerInvariant());
        }
        else
        {
            await FileService.ShowMessageAsync("Create Failed", res["error"]?.GetValue<string>() ?? "Unknown error.");
        }
    }

    [RelayCommand]
    private async Task CreateBundle()
    {
        string? name = await FileService.PromptTextAsync("Create Bundle", "New bundle name:", "win32/mods/custom_bundle");
        if (string.IsNullOrWhiteSpace(name)) return;
        string? sb = await FileService.PromptTextAsync("Create Bundle", "Parent SuperBundle:", "Win32/characters");
        if (string.IsNullOrWhiteSpace(sb)) return;
        JsonObject res = App.Dispatcher.CallTool("bundle_create", new JsonObject { ["name"] = name.Trim(), ["superBundle"] = sb.Trim() });
        if (res["ok"]?.GetValue<bool>() != true)
        {
            await FileService.ShowMessageAsync("Create Bundle Failed", res["error"]?.GetValue<string>() ?? "Unknown error.");
        }
    }

    [RelayCommand]
    private void OpenGw2Rules()
    {
        string? cur = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && cur is not null; i++)
        {
            string p = Path.Combine(cur, "docs", "GW2_MODDING_RULES.md");
            if (File.Exists(p))
            {
                App.MainViewModel?.ShowTextDocument("gw2-rules", "GW2 Modding Rules", File.ReadAllText(p));
                return;
            }
            cur = Directory.GetParent(cur)?.FullName;
        }
        App.MainViewModel?.ShowTextDocument("gw2-rules", "GW2 Modding Rules", "docs/GW2_MODDING_RULES.md not found near application directory.");
    }

    [RelayCommand]
    private async Task ToggleAiBridge()
    {
        if (App.AiBridge.IsRunning)
        {
            App.AiBridge.Stop();
            App.Logger.LogInfo("AI Bridge stopped.");
        }
        else
        {
            string? portStr = await FileService.PromptTextAsync("Start AI Bridge", "Loopback port (127.0.0.1 only):", "17842");
            if (!int.TryParse(portStr, out int port)) return;
            try
            {
                App.AiBridge.Start(port);
                App.Logger.LogInfo($"AI Bridge started at {App.AiBridge.BaseUrl} (X-Frosty-Token generated; use AI -> Copy Bridge URL & Token).");
            }
            catch (Exception ex)
            {
                await FileService.ShowMessageAsync("AI Bridge Error", ex.Message);
            }
        }
        RefreshBridgeHeader();
        App.MainViewModel?.RefreshStatus();
    }

    [RelayCommand]
    private async Task CopyBridgeInfo()
    {
        if (!App.AiBridge.IsRunning)
        {
            await FileService.ShowMessageAsync("AI Bridge", "AI Bridge is not running. Start it from AI -> Start AI Bridge.");
            return;
        }
        string txt = $"URL: {App.AiBridge.BaseUrl}\nHeader: X-Frosty-Token: {App.AiBridge.Token}\nEndpoints: GET /health, GET /tools, POST /call, POST /batch, POST /rpc";
        await FileService.CopyToClipboardAsync(txt);
        App.Logger.LogInfo("Copied AI Bridge URL & token to clipboard.");
    }

    [RelayCommand]
    private async Task CopyMcpConfig()
    {
        string cli = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "FrostyCli", "bin", "Debug", "net8.0", "FrostyCli.exe");
        string resolvedCli = File.Exists(cli) ? Path.GetFullPath(cli) : "FrostyCli.exe";
        string game = string.IsNullOrEmpty(App.Workspace.GameExecutablePath)
            ? @"C:\Program Files (x86)\Steam\steamapps\common\PVZGW2\GW2.Main_Win64_Retail.exe"
            : App.Workspace.GameExecutablePath;
        JsonObject cfg = new()
        {
            ["mcpServers"] = new JsonObject
            {
                ["frosty-ai-editor"] = new JsonObject
                {
                    ["command"] = resolvedCli,
                    ["args"] = new JsonArray("mcp", "--game", game)
                }
            }
        };
        await FileService.CopyToClipboardAsync(cfg.ToJsonString(AiToolDispatcher.PrettyJson));
        App.Logger.LogInfo("Copied MCP client configuration JSON to clipboard.");
    }
}
