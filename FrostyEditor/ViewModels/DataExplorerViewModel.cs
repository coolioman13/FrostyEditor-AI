using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Models.TreeDataGrid;
using Avalonia.Controls.Selection;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Frosty.Ai.Core.Codecs;
using Frosty.Ai.Core.Project;
using Frosty.Sdk;
using Frosty.Sdk.Ebx;
using Frosty.Sdk.IO;
using Frosty.Sdk.IO.LegacyEbx;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Managers.Entries;
using Frosty.Sdk.Utils;
using FrostyEditor.Managers;
using FrostyEditor.Models;
using FrostyEditor.Utils;

namespace FrostyEditor.ViewModels;

public partial class DataExplorerViewModel : ViewModelBase
{
    public static IMultiValueConverter FolderIconConverter
    {
        get
        {
            if (s_folderIconConverter is null)
            {
                using Stream folderCollapsedStream = AssetLoader.Open(new Uri("avares://FrostyEditor/Assets/FolderCollapsed.png"));
                using Stream folderExpandStream = AssetLoader.Open(new Uri("avares://FrostyEditor/Assets/FolderExpanded.png"));
                s_folderIconConverter = new FolderIconConvert(new Bitmap(folderExpandStream), new Bitmap(folderCollapsedStream));
            }
            return s_folderIconConverter;
        }
    }

    private static FolderIconConvert? s_folderIconConverter;
    private FolderTreeNodeModel? m_selectedFolder;

    public string[] AssetKinds { get; } = { "EBX", "RES", "Chunks", "InitFs" };

    public HierarchicalTreeDataGridSource<FolderTreeNodeModel> FolderSource { get; }
    public FlatTreeDataGridSource<AssetModel> AssetsSource { get; }
    public MenuFlyout ContextMenu { get; }

    [ObservableProperty]
    private string m_searchText = string.Empty;

    [ObservableProperty]
    private string m_selectedKind = "EBX";

    [ObservableProperty]
    private bool m_modifiedOnly;

    [ObservableProperty]
    private bool m_addedOnly;

    [ObservableProperty]
    private string m_resultCountText = "Waiting for game...";

    public bool ShowFolderTree => SelectedKind == "EBX" && string.IsNullOrWhiteSpace(SearchText) && !ModifiedOnly && !AddedOnly;

    public DataExplorerViewModel()
    {
        FolderSource = new HierarchicalTreeDataGridSource<FolderTreeNodeModel>(new FolderTreeNodeModel("Loading..."))
        {
            Columns =
            {
                new HierarchicalExpanderColumn<FolderTreeNodeModel>(
                    new TemplateColumn<FolderTreeNodeModel>(
                        "Folders",
                        "FolderNameCell",
                        null,
                        new GridLength(1, GridUnitType.Star),
                        options: new()
                        {
                            CanUserResizeColumn = false,
                            CanUserSortColumn = false,
                            CompareAscending = FolderTreeNodeModel.SortAscending(x => x.Name),
                            CompareDescending = FolderTreeNodeModel.SortDescending(x => x.Name)
                        }),
                    x => x.Children,
                    x => x.HasChildren,
                    x => x.IsExpanded),
            }
        };
        FolderSource.RowSelection!.SelectionChanged += OnFolderSelectionChanged;

        AssetsSource = new FlatTreeDataGridSource<AssetModel>(Array.Empty<AssetModel>())
        {
            Columns =
            {
                new TextColumn<AssetModel, string>("Name", x => x.Name, new GridLength(2, GridUnitType.Star),
                    new() { CompareAscending = AssetModel.SortAscending(x => x.Name), CompareDescending = AssetModel.SortDescending(x => x.Name) }),
                new TextColumn<AssetModel, string>("Type", x => x.Type, new GridLength(1.2, GridUnitType.Star),
                    new() { CompareAscending = AssetModel.SortAscending(x => x.Type), CompareDescending = AssetModel.SortDescending(x => x.Type) }),
                new TextColumn<AssetModel, string>("State", x => x.Status, new GridLength(70, GridUnitType.Pixel))
            }
        };

        ContextMenu = new MenuFlyout
        {
            Items =
            {
                new MenuItem { Header = "Open", Command = OpenAssetCommand },
                new MenuItem { Header = "Duplicate...", Command = DuplicateAssetCommand },
                new MenuItem { Header = "Revert", Command = RevertAssetCommand },
                new Separator(),
                new MenuItem { Header = "Copy Path / ID", Command = CopyPathCommand },
                new MenuItem { Header = "Copy GUID / RID", Command = CopyGuidCommand },
                new Separator(),
                new MenuItem { Header = "Export JSON...", Command = ExportJsonCommand },
                new MenuItem { Header = "Export DBX...", Command = ExportDbxCommand },
                new MenuItem { Header = "Export Raw (EBX/RES/Chunk)...", Command = ExportRawCommand },
                new MenuItem { Header = "Export Texture (PNG/DDS)...", Command = ExportTextureCommand }
            }
        };

        if (AssetManager.IsInitialized)
        {
            RebuildFolders();
            RefreshAssets();
        }
    }

    partial void OnSearchTextChanged(string value) { OnPropertyChanged(nameof(ShowFolderTree)); RefreshAssets(); }
    partial void OnSelectedKindChanged(string value) { OnPropertyChanged(nameof(ShowFolderTree)); RefreshAssets(); }
    partial void OnModifiedOnlyChanged(bool value) { OnPropertyChanged(nameof(ShowFolderTree)); RefreshAssets(); }
    partial void OnAddedOnlyChanged(bool value) { OnPropertyChanged(nameof(ShowFolderTree)); RefreshAssets(); }

    public void RebuildFolders()
    {
        if (!AssetManager.IsInitialized) return;
        FolderTreeNodeModel root = FolderTreeNodeModel.Create();
        FolderSource.Items = new[] { root };
        FolderSource.Sort(FolderTreeNodeModel.SortAscending(x => x.Name));
        m_selectedFolder = root;
    }

    public void RefreshAssets()
    {
        if (!AssetManager.IsInitialized)
        {
            AssetsSource.Items = Array.Empty<AssetModel>();
            ResultCountText = "Waiting for game...";
            return;
        }

        string q = SearchText.Trim();
        AiProject? proj = App.Workspace.Project;
        List<AssetModel> list = new();
        const int cap = 1000;
        int total = 0;

        switch (SelectedKind)
        {
            case "EBX":
                if (ShowFolderTree && m_selectedFolder is not null)
                {
                    foreach (AssetModel a in m_selectedFolder.Assets)
                    {
                        ProjectEbxEntry? pe = proj?.FindEbx(a.FullName);
                        a.Status = pe is null ? string.Empty : (pe.IsAdded ? "Added" : "Mod");
                        list.Add(a);
                    }
                    total = list.Count;
                }
                else
                {
                    if (proj is not null)
                    {
                        foreach (ProjectEbxEntry pe in proj.Ebx.Where(e => e.IsAdded))
                        {
                            if (!Matches(pe.Name, pe.Type, q)) continue;
                            total++;
                            if (list.Count < cap) list.Add(new AssetModel("ebx", pe.Name, pe.Type ?? "EBX", "Added"));
                        }
                    }
                    if (!AddedOnly)
                    {
                        foreach (EbxAssetEntry e in AssetManager.EnumerateEbxAssetEntries())
                        {
                            ProjectEbxEntry? pe = proj?.FindEbx(e.Name);
                            bool isMod = pe is not null;
                            if (ModifiedOnly && !isMod) continue;
                            if (!Matches(e.Name, e.Type, q)) continue;
                            total++;
                            if (list.Count < cap) list.Add(new AssetModel(e, isMod ? "Mod" : string.Empty));
                        }
                    }
                }
                break;

            case "RES":
                if (proj is not null)
                {
                    foreach (ProjectResEntry pr in proj.Res.Where(r => r.IsAdded))
                    {
                        if (!Matches(pr.Name, pr.ResTypeName, q)) continue;
                        total++;
                        if (list.Count < cap) list.Add(new AssetModel("res", pr.Name, pr.ResTypeName ?? "RES", "Added"));
                    }
                }
                if (!AddedOnly)
                {
                    foreach (ResAssetEntry r in AssetManager.EnumerateResAssetEntries())
                    {
                        ProjectResEntry? pr = proj?.FindRes(r.Name);
                        bool isMod = pr is not null;
                        if (ModifiedOnly && !isMod) continue;
                        if (!Matches(r.Name, r.ResType.ToString(), q)) continue;
                        total++;
                        if (list.Count < cap) list.Add(new AssetModel(r, isMod ? "Mod" : string.Empty));
                    }
                }
                break;

            case "Chunks":
                if (proj is not null)
                {
                    foreach (ProjectChunkEntry pc in proj.Chunks.Where(c => c.IsAdded))
                    {
                        if (!string.IsNullOrEmpty(q) && !pc.Id.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                        total++;
                        if (list.Count < cap) list.Add(new AssetModel("chunk", pc.Id, "Chunk", "Added"));
                    }
                }
                if (!AddedOnly)
                {
                    foreach (ChunkAssetEntry c in AssetManager.EnumerateChunkAssetEntries())
                    {
                        ProjectChunkEntry? pc = proj?.FindChunk(c.Id);
                        bool isMod = pc is not null;
                        if (ModifiedOnly && !isMod) continue;
                        if (!string.IsNullOrEmpty(q) && !c.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                        total++;
                        if (list.Count < cap) list.Add(new AssetModel(c, isMod ? "Mod" : string.Empty));
                    }
                }
                break;

            case "InitFs":
                foreach (string name in FileSystemManager.EnumerateMemoryFsNames().OrderBy(n => n))
                {
                    ProjectFsFileEntry? pf = proj?.FsFiles.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    bool isMod = pf is not null;
                    if (AddedOnly) continue;
                    if (ModifiedOnly && !isMod) continue;
                    if (!string.IsNullOrEmpty(q) && !name.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                    total++;
                    if (list.Count < cap) list.Add(new AssetModel("initfs", name, "InitFs", isMod ? "Mod" : string.Empty));
                }
                if (proj is not null)
                {
                    foreach (ProjectFsFileEntry pf in proj.FsFiles.Where(f => f.IsAdded))
                    {
                        if (!string.IsNullOrEmpty(q) && !pf.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                        total++;
                        if (list.Count < cap) list.Add(new AssetModel("initfs", pf.Name, "InitFs", "Added"));
                    }
                }
                break;
        }

        AssetsSource.Items = list;
        ResultCountText = total > cap ? $"Showing {cap} of {total:N0} {SelectedKind} (narrow filter)" : $"{total:N0} {SelectedKind}";
    }

    private static bool Matches(string name, string? type, string q)
    {
        if (string.IsNullOrEmpty(q)) return true;
        foreach (string tok in q.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            bool hit = name.Contains(tok, StringComparison.OrdinalIgnoreCase) ||
                       (type is not null && type.Contains(tok, StringComparison.OrdinalIgnoreCase));
            if (!hit) return false;
        }
        return true;
    }

    private AssetModel? GetSelectedAsset() =>
        (AssetsSource.Selection as TreeDataGridRowSelectionModel<AssetModel>)?.SelectedItem;

    [RelayCommand]
    public void OpenAsset()
    {
        AssetModel? sel = GetSelectedAsset();
        if (sel is null) return;
        if (sel.Entry is EbxAssetEntry ebx)
        {
            App.MainViewModel?.OpenEditor(PluginManager.GetEbxAssetEditor(ebx));
        }
        else
        {
            App.MainViewModel?.OpenAsset(sel.Kind, sel.FullName);
        }
    }

    [RelayCommand]
    private async Task DuplicateAsset()
    {
        AssetModel? sel = GetSelectedAsset();
        if (sel is null || sel.Kind != "ebx") return;
        if (App.Workspace.Project is null)
        {
            await FileService.ShowMessageAsync("No Project", "Create or open a project first (File -> New Project).");
            return;
        }
        string? target = await FileService.PromptTextAsync("Duplicate EBX", "New lowercase EBX path:", sel.FullName + "_copy");
        if (string.IsNullOrWhiteSpace(target)) return;
        var res = App.Dispatcher.CallTool("ebx_duplicate", new System.Text.Json.Nodes.JsonObject
        {
            ["source"] = sel.FullName,
            ["target"] = target.Trim()
        });
        if (res["ok"]?.GetValue<bool>() != true)
        {
            await FileService.ShowMessageAsync("Duplicate Failed", res["error"]?.GetValue<string>() ?? "Unknown error.");
        }
    }

    [RelayCommand]
    private void RevertAsset()
    {
        AssetModel? sel = GetSelectedAsset();
        if (sel is null || App.Workspace.Project is null) return;
        string kind = sel.Kind == "initfs" ? "fsfile" : sel.Kind;
        App.Dispatcher.CallTool("project_revert", new System.Text.Json.Nodes.JsonObject { ["kind"] = kind, ["name"] = sel.FullName });
    }

    [RelayCommand]
    private async Task CopyPath()
    {
        if (GetSelectedAsset() is AssetModel sel) await FileService.CopyToClipboardAsync(sel.FullName);
    }

    [RelayCommand]
    private async Task CopyGuid()
    {
        AssetModel? sel = GetSelectedAsset();
        if (sel is null) return;
        string val = sel.Entry switch
        {
            EbxAssetEntry e => e.Guid.ToString("D"),
            ResAssetEntry r => r.ResRid.ToString("X16"),
            ChunkAssetEntry c => c.Id.ToString("D"),
            _ => sel.FullName
        };
        await FileService.CopyToClipboardAsync(val);
    }

    [RelayCommand]
    private async Task ExportJson() => await ExportEbxFormat("json");

    [RelayCommand]
    private async Task ExportDbx() => await ExportEbxFormat("dbx");

    private async Task ExportEbxFormat(string fmt)
    {
        AssetModel? sel = GetSelectedAsset();
        if (sel is null || sel.Kind != "ebx") return;
        IStorageFile? file = await FileService.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = $"Export EBX as {fmt.ToUpperInvariant()}",
            SuggestedFileName = $"{sel.Name}.{fmt}",
            DefaultExtension = fmt
        });
        if (file is null) return;
        DynamicEbxDocument doc = App.Workspace.LoadEbxDocument(sel.FullName);
        await File.WriteAllTextAsync(file.Path.LocalPath, fmt == "dbx" ? doc.ToDbxXml() : doc.ToJsonString(true, true));
        App.Logger.LogInfo($"Exported {sel.FullName} -> {file.Path.LocalPath}");
    }

    [RelayCommand]
    private async Task ExportRaw()
    {
        AssetModel? sel = GetSelectedAsset();
        if (sel is null) return;
        IStorageFile? file = await FileService.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Raw Asset",
            SuggestedFileName = sel.Name + "." + sel.Kind
        });
        if (file is null) return;
        byte[] bytes = sel.Kind switch
        {
            "ebx" => App.Workspace.LoadEbxDocument(sel.FullName).ToBytes(App.Workspace.Schema),
            "res" => App.Workspace.LoadRes(sel.FullName).Data,
            "chunk" => App.Workspace.LoadChunk(Guid.Parse(sel.FullName)),
            "initfs" => FileSystemManager.GetFileFromMemoryFs(sel.FullName).ToArray(),
            _ => Array.Empty<byte>()
        };
        await File.WriteAllBytesAsync(file.Path.LocalPath, bytes);
        App.Logger.LogInfo($"Exported raw {sel.FullName} ({bytes.Length:N0} bytes) -> {file.Path.LocalPath}");
    }

    [RelayCommand]
    private async Task ExportTexture()
    {
        AssetModel? sel = GetSelectedAsset();
        if (sel is null) return;
        IStorageFile? file = await FileService.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Texture",
            SuggestedFileName = sel.Name + ".png",
            DefaultExtension = "png",
            FileTypeChoices = new FilePickerFileType[]
            {
                new("PNG Image (*.png)") { Patterns = new[] { "*.png" } },
                new("DDS Texture (*.dds)") { Patterns = new[] { "*.dds" } }
            }
        });
        if (file is null) return;
        var res = App.Dispatcher.CallTool("texture_export", new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = sel.FullName,
            ["output"] = file.Path.LocalPath
        });
        if (res["ok"]?.GetValue<bool>() != true)
        {
            await FileService.ShowMessageAsync("Export Failed", res["error"]?.GetValue<string>() ?? "Not a texture asset.");
        }
    }

    private void OnFolderSelectionChanged(object? sender, TreeSelectionModelSelectionChangedEventArgs<FolderTreeNodeModel> e)
    {
        if (e.SelectedItems.Count == 0 || e.SelectedItems[0] is null) return;
        m_selectedFolder = e.SelectedItems[0];
        RefreshAssets();
    }

    private sealed class FolderIconConvert : IMultiValueConverter
    {
        private readonly Bitmap m_folderExpanded;
        private readonly Bitmap m_folderCollapsed;
        public FolderIconConvert(Bitmap folderExpanded, Bitmap folderCollapsed)
        {
            m_folderExpanded = folderExpanded;
            m_folderCollapsed = folderCollapsed;
        }
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
            values.Count == 1 && values[0] is bool isExpanded ? (isExpanded ? m_folderExpanded : m_folderCollapsed) : null;
    }
}
