using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Frosty.Ai.Core.Project;
using Frosty.Sdk;
using Frosty.Sdk.Managers;
using FrostyEditor.Models;
using FrostyEditor.Utils;

namespace FrostyEditor.ViewModels;

public sealed record ChangeItem(string Kind, string Name, string Badge)
{
    public string Display => $"[{Badge}] {Kind}: {Name}";
}

public sealed record StringHitItem(string Hash, string Id, string Text)
{
    public string Display => string.IsNullOrEmpty(Id) ? $"{Hash}  {Text}" : $"{Hash} ({Id})  {Text}";
}

public partial class MainViewModel : ViewModelBase
{
    [ObservableProperty] private MenuViewModel m_menu = new();
    [ObservableProperty] private DataExplorerViewModel m_dataExplorer = new();
    [ObservableProperty] private LoggerViewModel m_logger = App.Logger;
    [ObservableProperty] private DocumentModel? m_selectedDocument;
    [ObservableProperty] private string m_statusText = "Initializing...";

    // Changes tab
    public ObservableCollection<ChangeItem> Changes { get; } = new();
    [ObservableProperty] private ChangeItem? m_selectedChange;

    // Strings tab
    public ObservableCollection<string> StringDatabases { get; } = new() { "localization/us_loc" };
    public ObservableCollection<StringHitItem> StringHits { get; } = new();
    [ObservableProperty] private string m_selectedStringDb = "localization/us_loc";
    [ObservableProperty] private string m_stringQuery = string.Empty;
    [ObservableProperty] private string m_editStringId = string.Empty;
    [ObservableProperty] private string m_editStringValue = string.Empty;
    [ObservableProperty] private StringHitItem? m_selectedStringHit;

    public ObservableCollection<DocumentModel> Documents { get; } = new();

    public MainViewModel()
    {
        App.MainViewModel = this;
        Menu.RefreshBridgeHeader();
        ShowTextDocument("start", "Start Page",
            "FrostyEditor (AI-Friendly)\n" +
            "==========================\n\n" +
            "1. Create or open a project via File -> New Project / Open Project.\n" +
            "2. Browse & search EBX, RES, Chunks, and InitFs on the left, or inspect the Changes & Strings tabs.\n" +
            "3. Double-click any asset to edit Properties, JSON, Connections, References/Bundles, Diffs, Textures, or InitFs.\n" +
            "4. Export to .fbmod v6 (Frosty 2.0), .fbmod v5 (Frosty Mod Manager 1.0.6.x), or apply directly to a ModData folder.\n" +
            "5. Start the live loopback AI Bridge via AI -> Start AI Bridge, or copy an MCP client config via AI -> Copy MCP Config JSON.\n\n" +
            "Modding PvZ: GW2? Read Tools -> Open GW2 Modding Rules (docs/GW2_MODDING_RULES.md).\n" +
            "Always reuse existing GW2 images, fonts, widgets, and systems before creating new ones.\n" +
            "Note: Game archives are opened read-only. This tool never modifies base game files or touches EAAntiCheat.",
            canClose: true);

        App.Workspace.WorkspaceChanged += OnWorkspaceChanged;
        if (AssetManager.IsInitialized)
        {
            PopulateStringDatabases();
        }
        RefreshChanges();
        RefreshStatus();
    }

    private void OnWorkspaceChanged(string reason)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (reason == "game_loaded")
            {
                DataExplorer.RebuildFolders();
                PopulateStringDatabases();
            }
            DataExplorer.RefreshAssets();
            RefreshChanges();
            RefreshStatus();

            // Live-reload open clean asset tabs edited externally (e.g., by an AI over the bridge).
            foreach (DocumentModel doc in Documents)
            {
                if (doc.Content is AssetEditorViewModel vm && !vm.HasDirtyProperties &&
                    (reason.Contains(vm.FullName, StringComparison.OrdinalIgnoreCase) || reason is "undo" or "redo" or "project_open" or "project_new"))
                {
                    vm.Reload();
                }
            }
        });
    }

    private void PopulateStringDatabases()
    {
        if (!AssetManager.IsInitialized) return;
        StringDatabases.Clear();
        foreach (var e in AssetManager.EnumerateEbxAssetEntries().Where(x => x.Type == "UITextDatabase").OrderBy(x => x.Name))
        {
            StringDatabases.Add(e.Name);
        }
        if (StringDatabases.Count == 0) StringDatabases.Add("localization/us_loc");
        if (!StringDatabases.Contains(SelectedStringDb)) SelectedStringDb = StringDatabases[0];
    }

    public void RefreshStatus()
    {
        string game = App.Workspace.IsGameLoaded
            ? $"{ProfilesLibrary.DisplayName} ({(App.Workspace.UsesDynamicEbx ? $"Offline EBX v{ProfilesLibrary.EbxVersion}" : "TypeSDK")})"
            : "Loading / No Game";
        string proj = App.Workspace.Project is not null
            ? $"Project: {App.Workspace.Project.Details.Title}"
            : "No Project";
        string bridge = App.AiBridge.IsRunning
            ? $"AI Bridge: 127.0.0.1:{App.AiBridge.Port} (token active)"
            : "AI Bridge: Off";
        StatusText = $"{game}   |   {proj}   |   {bridge}";
        Menu.RefreshBridgeHeader();
    }

    public void RefreshChanges()
    {
        Changes.Clear();
        AiProject? p = App.Workspace.Project;
        if (p is null) return;
        foreach (var e in p.Ebx) Changes.Add(new ChangeItem("ebx", e.Name, e.IsAdded ? "ADD" : "MOD"));
        foreach (var r in p.Res) Changes.Add(new ChangeItem("res", r.Name, r.IsAdded ? "ADD" : "MOD"));
        foreach (var c in p.Chunks) Changes.Add(new ChangeItem("chunk", c.Id, c.IsAdded ? "ADD" : "MOD"));
        foreach (var b in p.Bundles) Changes.Add(new ChangeItem("bundle", b.Name, "ADD"));
        foreach (var f in p.FsFiles) Changes.Add(new ChangeItem("fsfile", f.Name, f.IsAdded ? "ADD" : "MOD"));
        foreach (var kv in p.Strings)
        {
            foreach (var s in kv.Value)
            {
                Changes.Add(new ChangeItem("string", $"{kv.Key}:{s.Id ?? s.HashHex}", s.Removed ? "DEL" : "MOD"));
            }
        }
    }

    public void AddEditor(AssetEditorViewModel inEditor) => OpenEditor(inEditor);

    public void OpenEditor(AssetEditorViewModel editor)
    {
        string key = $"{editor.Kind}:{editor.FullName.ToLowerInvariant()}";
        DocumentModel? existing = Documents.FirstOrDefault(d => d.Key == key);
        if (existing is not null)
        {
            SelectedDocument = existing;
            return;
        }
        DocumentModel doc = new() { Key = key, Header = editor.Header, Content = editor, CanClose = true };
        doc.CloseCommand = new RelayCommand(() => Documents.Remove(doc));
        Documents.Add(doc);
        SelectedDocument = doc;
    }

    public void OpenAsset(string kind, string fullName)
    {
        string k = kind == "fsfile" ? "initfs" : kind.ToLowerInvariant();
        if (k is not ("ebx" or "res" or "chunk" or "initfs")) return;
        string key = $"{k}:{fullName.ToLowerInvariant()}";
        DocumentModel? existing = Documents.FirstOrDefault(d => d.Key == key);
        if (existing is not null)
        {
            SelectedDocument = existing;
            return;
        }
        OpenEditor(new AssetEditorViewModel(k, fullName));
    }

    public void ShowTextDocument(string key, string header, string content, bool canClose = true)
    {
        DocumentModel? existing = Documents.FirstOrDefault(d => d.Key == key);
        TextBox box = new()
        {
            Text = content,
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas,Menlo,monospace"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(6)
        };
        if (existing is not null)
        {
            existing.Content = box;
            SelectedDocument = existing;
            return;
        }
        DocumentModel doc = new() { Key = key, Header = header, Content = box, CanClose = canClose };
        doc.CloseCommand = new RelayCommand(() => Documents.Remove(doc));
        Documents.Add(doc);
        SelectedDocument = doc;
    }

    [RelayCommand]
    public void OpenSelectedChange()
    {
        if (SelectedChange is not null) OpenAsset(SelectedChange.Kind, SelectedChange.Name);
    }

    [RelayCommand]
    private void RevertSelectedChange()
    {
        if (SelectedChange is null || SelectedChange.Kind == "string") return;
        App.Dispatcher.CallTool("project_revert", new JsonObject { ["kind"] = SelectedChange.Kind, ["name"] = SelectedChange.Name });
    }

    [RelayCommand]
    private void SearchStrings()
    {
        if (!AssetManager.IsInitialized || string.IsNullOrWhiteSpace(StringQuery)) return;
        JsonObject res = App.Dispatcher.CallTool("strings_search", new JsonObject
        {
            ["query"] = StringQuery.Trim(),
            ["database"] = SelectedStringDb,
            ["limit"] = 100
        });
        StringHits.Clear();
        if (res["data"]?["hits"] is JsonArray arr)
        {
            foreach (JsonNode? n in arr)
            {
                if (n is JsonObject o)
                {
                    StringHits.Add(new StringHitItem(
                        o["hash"]?.GetValue<string>() ?? string.Empty,
                        o["id"]?.GetValue<string>() ?? string.Empty,
                        o["text"]?.GetValue<string>() ?? string.Empty));
                }
            }
        }
    }

    partial void OnSelectedStringHitChanged(StringHitItem? value)
    {
        if (value is null) return;
        EditStringId = string.IsNullOrEmpty(value.Id) ? value.Hash : value.Id;
        EditStringValue = value.Text;
    }

    [RelayCommand]
    private async System.Threading.Tasks.Task SetString()
    {
        if (App.Workspace.Project is null)
        {
            await FileService.ShowMessageAsync("No Project", "Create or open a project first.");
            return;
        }
        if (string.IsNullOrWhiteSpace(EditStringId)) return;
        JsonObject res = App.Dispatcher.CallTool("strings_set", new JsonObject
        {
            ["database"] = SelectedStringDb,
            ["id"] = EditStringId.Trim(),
            ["value"] = EditStringValue
        });
        if (res["ok"]?.GetValue<bool>() != true)
        {
            await FileService.ShowMessageAsync("Error", res["error"]?.GetValue<string>() ?? "Failed to set string.");
        }
    }
}
