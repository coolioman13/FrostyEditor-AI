using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Frosty.Ai.Core.Codecs;
using Frosty.Ai.Core.Ebx;
using Frosty.Ai.Core.Rpc;
using Frosty.Sdk;
using Frosty.Sdk.IO.LegacyEbx;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Managers.Entries;
using FrostyEditor.Utils;

namespace FrostyEditor.ViewModels;

public partial class PropertyRow : ObservableObject
{
    public int InstanceIndex { get; init; }
    public string InstanceLabel { get; init; } = string.Empty;
    public string FieldPath { get; init; } = string.Empty;
    public string TypeHint { get; init; } = string.Empty;
    public string OriginalValue { get; set; } = string.Empty;
    public bool IsEditable { get; init; } = true;

    [ObservableProperty]
    private string m_value = string.Empty;

    public bool IsDirty => Value != OriginalValue;
}

public partial class AssetEditorViewModel : ViewModelBase
{
    private static readonly JsonSerializerOptions s_pretty = AiToolDispatcher.PrettyJson;

    protected readonly AssetEntry? m_entry;
    private DynamicEbxDocument? m_doc;
    private readonly List<PropertyRow> m_allRows = new();

    public string Kind { get; }
    public string FullName { get; }
    public string Header { get; }
    public string Subtitle => $"{Kind.ToUpperInvariant()}  |  {FullName}";

    public bool IsEbx => Kind == "ebx";
    public bool IsBinaryOrRes => Kind is "res" or "chunk";
    public bool IsInitFs => Kind == "initfs";
    public bool HasDirtyProperties => m_allRows.Any(r => r.IsDirty);

    public ObservableCollection<PropertyRow> VisibleProperties { get; } = new();

    [ObservableProperty] private string m_propertyFilter = string.Empty;
    [ObservableProperty] private string m_propertyNote = string.Empty;
    [ObservableProperty] private string m_jsonText = string.Empty;
    [ObservableProperty] private string m_connectionsText = string.Empty;
    [ObservableProperty] private string m_referencesText = string.Empty;
    [ObservableProperty] private string m_diffText = string.Empty;
    [ObservableProperty] private string m_infoText = string.Empty;
    [ObservableProperty] private string m_initFsText = string.Empty;
    [ObservableProperty] private string m_statusMessage = string.Empty;
    [ObservableProperty] private Bitmap? m_texturePreview;
    [ObservableProperty] private bool m_isTexture;

    public AssetEditorViewModel(AssetEntry inEntry)
        : this(inEntry switch { EbxAssetEntry => "ebx", ResAssetEntry => "res", ChunkAssetEntry => "chunk", _ => "ebx" }, inEntry.Name)
    {
        m_entry = inEntry;
    }

    public AssetEditorViewModel(string inKind, string inFullName)
    {
        Kind = inKind.ToLowerInvariant();
        FullName = inFullName;
        string fn = Path.GetFileName(inFullName);
        Header = string.IsNullOrEmpty(fn) ? inFullName : fn;
        Reload();
    }

    partial void OnPropertyFilterChanged(string value) => ApplyPropertyFilter();

    [RelayCommand]
    public void Reload()
    {
        try
        {
            if (IsEbx)
            {
                LoadEbx();
            }
            else if (Kind == "res")
            {
                LoadRes();
            }
            else if (Kind == "chunk")
            {
                LoadChunk();
            }
            else if (Kind == "initfs")
            {
                LoadInitFs();
            }
            StatusMessage = "Loaded.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Load error: {ex.Message}";
            InfoText = ex.ToString();
            App.Logger.LogError($"Failed to open {Kind} '{FullName}': {ex.Message}");
        }
    }

    private void LoadEbx()
    {
        m_doc = App.Workspace.LoadEbxDocument(FullName);
        JsonText = m_doc.ToJsonString(includeSchema: false, indented: true);

        m_allRows.Clear();
        const int maxRows = 2000;
        bool truncated = false;
        for (int i = 0; i < m_doc.Instances.Count && !truncated; i++)
        {
            DynamicEbxInstance inst = m_doc.Instances[i];
            string label = $"[{i}] {inst.TypeName}";
            FlattenObject(i, label, string.Empty, inst.Fields, 0, maxRows, ref truncated);
        }
        PropertyNote = truncated
            ? $"Showing first {maxRows} flattened fields (filter or use the JSON tab for the full asset). {m_doc.Instances.Count} instances."
            : $"{m_allRows.Count} fields across {m_doc.Instances.Count} instance(s). Partition: {m_doc.PartitionGuid:D}";
        ApplyPropertyFilter();

        // Connections
        JsonObject conn = App.Dispatcher.CallTool("ebx_connections_list", new JsonObject { ["name"] = FullName });
        ConnectionsText = conn.ToJsonString(s_pretty);

        // References & Bundles
        JsonObject info = App.Dispatcher.CallTool("get_asset_info", new JsonObject { ["kind"] = "ebx", ["name"] = FullName });
        JsonObject refs = App.Dispatcher.CallTool("get_references", new JsonObject { ["name"] = FullName });
        ReferencesText = new JsonObject { ["info"] = info["data"]?.DeepClone(), ["references"] = refs["data"]?.DeepClone() }.ToJsonString(s_pretty);

        // Diff
        JsonObject diff = App.Dispatcher.CallTool("ebx_diff", new JsonObject { ["name"] = FullName });
        DiffText = diff.ToJsonString(s_pretty);
    }

    private void FlattenObject(int instIdx, string label, string prefix, JsonObject obj, int depth, int cap, ref bool truncated)
    {
        if (depth > 6) return;
        foreach (KeyValuePair<string, JsonNode?> kv in obj)
        {
            if (m_allRows.Count >= cap) { truncated = true; return; }
            string path = string.IsNullOrEmpty(prefix) ? kv.Key : $"{prefix}.{kv.Key}";
            JsonNode? val = kv.Value;
            if (val is JsonObject child)
            {
                if (child.ContainsKey("$ref"))
                {
                    string s = child.ToJsonString();
                    m_allRows.Add(new PropertyRow { InstanceIndex = instIdx, InstanceLabel = label, FieldPath = path, TypeHint = "PointerRef", Value = s, OriginalValue = s });
                }
                else
                {
                    FlattenObject(instIdx, label, path, child, depth + 1, cap, ref truncated);
                }
            }
            else if (val is JsonArray arr)
            {
                int limit = Math.Min(arr.Count, 64);
                for (int j = 0; j < limit; j++)
                {
                    if (m_allRows.Count >= cap) { truncated = true; return; }
                    string ip = $"{path}[{j}]";
                    JsonNode? item = arr[j];
                    if (item is JsonObject io)
                    {
                        FlattenObject(instIdx, label, ip, io, depth + 1, cap, ref truncated);
                    }
                    else
                    {
                        string s = FormatNode(item);
                        m_allRows.Add(new PropertyRow { InstanceIndex = instIdx, InstanceLabel = label, FieldPath = ip, TypeHint = KindHint(item), Value = s, OriginalValue = s });
                    }
                }
                if (arr.Count > limit)
                {
                    m_allRows.Add(new PropertyRow { InstanceIndex = instIdx, InstanceLabel = label, FieldPath = $"{path}[...]", TypeHint = $"Array[{arr.Count}]", Value = $"({arr.Count - limit} more items; edit in JSON tab)", OriginalValue = $"({arr.Count - limit} more items; edit in JSON tab)", IsEditable = false });
                }
            }
            else
            {
                string s = FormatNode(val);
                m_allRows.Add(new PropertyRow { InstanceIndex = instIdx, InstanceLabel = label, FieldPath = path, TypeHint = KindHint(val), Value = s, OriginalValue = s });
            }
        }
    }

    private static string FormatNode(JsonNode? n) => n is null ? "null"
        : n.GetValueKind() == JsonValueKind.String ? n.GetValue<string>()
        : n.ToJsonString();

    private static string KindHint(JsonNode? n) => n is null ? "null" : n.GetValueKind().ToString();

    private void ApplyPropertyFilter()
    {
        string f = PropertyFilter.Trim();
        VisibleProperties.Clear();
        foreach (PropertyRow row in m_allRows)
        {
            if (!string.IsNullOrEmpty(f) &&
                !row.FieldPath.Contains(f, StringComparison.OrdinalIgnoreCase) &&
                !row.InstanceLabel.Contains(f, StringComparison.OrdinalIgnoreCase) &&
                !row.Value.Contains(f, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            VisibleProperties.Add(row);
        }
    }

    [RelayCommand]
    private async Task SaveProperties()
    {
        if (m_doc is null) return;
        if (App.Workspace.Project is null)
        {
            await FileService.ShowMessageAsync("No Project", "Create or open a project first (File -> New Project).");
            return;
        }
        List<PropertyRow> dirty = m_allRows.Where(r => r.IsEditable && r.IsDirty).ToList();
        if (dirty.Count == 0)
        {
            StatusMessage = "No property changes to save.";
            return;
        }
        try
        {
            JsonArray ops = new();
            foreach (PropertyRow r in dirty)
            {
                DynamicEbxInstance inst = m_doc.Instances[r.InstanceIndex];
                JsonNode? parsed = ParseValue(r.Value, r.TypeHint);
                ops.Add(new JsonObject
                {
                    ["op"] = r.TypeHint == "PointerRef" ? "set" : "set",
                    ["instanceIndex"] = r.InstanceIndex,
                    ["path"] = r.FieldPath,
                    ["value"] = parsed
                });
            }
            JsonObject res = App.Dispatcher.CallTool("ebx_patch", new JsonObject
            {
                ["name"] = FullName,
                ["operations"] = ops
            });
            if (res["ok"]?.GetValue<bool>() != true)
            {
                await FileService.ShowMessageAsync("Save Failed", res["error"]?.GetValue<string>() ?? "Unknown error.");
                return;
            }
            Reload();
            StatusMessage = $"Saved {dirty.Count} property change(s) and verified binary EBX compilation.";
        }
        catch (Exception ex)
        {
            await FileService.ShowMessageAsync("Save Failed", ex.Message);
        }
    }

    private static JsonNode? ParseValue(string text, string hint)
    {
        string t = text.Trim();
        if (t == "null") return null;
        if (hint == "String") return JsonValue.Create(text);
        if (hint is "True" or "False" && bool.TryParse(t, out bool b)) return JsonValue.Create(b);
        if (hint == "Number")
        {
            if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)) return JsonValue.Create(l);
            if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return JsonValue.Create(d);
        }
        if (t.StartsWith('{') || t.StartsWith('['))
        {
            return JsonNode.Parse(t);
        }
        return JsonValue.Create(text);
    }

    [RelayCommand]
    private async Task ApplyJson()
    {
        if (App.Workspace.Project is null)
        {
            await FileService.ShowMessageAsync("No Project", "Create or open a project first (File -> New Project).");
            return;
        }
        try
        {
            DynamicEbxDocument parsed = DynamicEbxDocument.FromJsonString(JsonText, App.Workspace.Schema);
            if (parsed.LocalTypes.Count == 0 && m_doc is not null)
            {
                parsed.LocalTypes = m_doc.LocalTypes;
            }
            _ = parsed.ToBytes(App.Workspace.Schema);
            App.Workspace.WithLock(() => App.Workspace.SaveEbxDocument(FullName, parsed));
            Reload();
            StatusMessage = "Applied JSON and verified binary EBX compilation.";
        }
        catch (Exception ex)
        {
            await FileService.ShowMessageAsync("Apply JSON Failed", ex.Message);
        }
    }

    [RelayCommand]
    private async Task ExportDbx()
    {
        if (m_doc is null) return;
        IStorageFile? file = await FileService.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export DBX",
            SuggestedFileName = Header + ".dbx",
            DefaultExtension = "dbx"
        });
        if (file is null) return;
        await File.WriteAllTextAsync(file.Path.LocalPath, m_doc.ToDbxXml());
        StatusMessage = $"Exported DBX to {file.Path.LocalPath}";
    }

    [RelayCommand]
    private async Task AddWithDepsToBundle()
    {
        string? bundle = await FileService.PromptTextAsync("Add With Dependencies", "Target bundle name:");
        if (string.IsNullOrWhiteSpace(bundle)) return;
        JsonObject res = App.Dispatcher.CallTool("bundle_add_asset_with_deps", new JsonObject
        {
            ["name"] = FullName,
            ["bundle"] = bundle.Trim()
        });
        await FileService.ShowMessageAsync("Add With Dependencies", res.ToJsonString(s_pretty));
        Reload();
    }

    private void LoadRes()
    {
        TexturePreview?.Dispose();
        TexturePreview = null;
        IsTexture = false;

        (byte[] data, uint rt, ulong rid, byte[] meta, _) = App.Workspace.LoadRes(FullName);
        ResourceType resType = (ResourceType)rt;
        StringBuilder sb = new();
        sb.AppendLine($"Name: {FullName}");
        sb.AppendLine($"ResType: {resType} (0x{rt:X8})");
        sb.AppendLine($"ResRid: 0x{rid:X16}");
        sb.AppendLine($"Size: {data.Length:N0} bytes");
        sb.AppendLine($"ResMeta: {Convert.ToHexString(meta)}");

        if (resType == ResourceType.Texture)
        {
            IsTexture = true;
            JsonObject ti = App.Dispatcher.CallTool("texture_info", new JsonObject { ["name"] = FullName });
            sb.AppendLine().AppendLine(ti.ToJsonString(s_pretty));
            try
            {
                FrostbiteTextureHeader h = TextureCodec.ParseHeader(data);
                byte[] chunk = App.Workspace.LoadChunk(h.ChunkId);
                string tmp = Path.Combine(Path.GetTempPath(), $"frosty_prev_{Guid.NewGuid():N}.png");
                TextureCodec.ExportToPng(h, chunk, tmp, 0);
                using (FileStream fs = File.OpenRead(tmp)) TexturePreview = new Bitmap(fs);
                File.Delete(tmp);
            }
            catch (Exception ex)
            {
                sb.AppendLine($"\n(Preview unavailable: {ex.Message})");
            }
        }
        else if (resType == ResourceType.MeshSet)
        {
            sb.AppendLine().AppendLine(App.Dispatcher.CallTool("mesh_info", new JsonObject { ["name"] = FullName }).ToJsonString(s_pretty));
        }
        else if (resType == ResourceType.AtlasTexture)
        {
            sb.AppendLine().AppendLine(App.Dispatcher.CallTool("atlas_info", new JsonObject { ["name"] = FullName }).ToJsonString(s_pretty));
        }
        else
        {
            sb.AppendLine("\nHex preview (first 512 bytes):").AppendLine(HexDump(data, 512));
        }

        InfoText = sb.ToString();
    }

    private void LoadChunk()
    {
        byte[] data = App.Workspace.LoadChunk(Guid.Parse(FullName));
        JsonObject info = App.Dispatcher.CallTool("get_asset_info", new JsonObject { ["kind"] = "chunk", ["name"] = FullName });
        InfoText = info.ToJsonString(s_pretty) + "\n\nHex preview (first 1024 bytes):\n" + HexDump(data, 1024);
    }

    private void LoadInitFs()
    {
        JsonObject res = App.Dispatcher.CallTool("initfs_read", new JsonObject { ["name"] = FullName });
        InitFsText = res["data"]?["content"]?.GetValue<string>() ?? string.Empty;
    }

    [RelayCommand]
    private async Task SaveInitFs()
    {
        if (App.Workspace.Project is null)
        {
            await FileService.ShowMessageAsync("No Project", "Create or open a project first.");
            return;
        }
        JsonObject res = App.Dispatcher.CallTool("initfs_set", new JsonObject { ["name"] = FullName, ["content"] = InitFsText });
        StatusMessage = res["ok"]?.GetValue<bool>() == true ? "Saved InitFs file." : $"Error: {res["error"]}";
    }

    [RelayCommand]
    private async Task ExportTexturePng()
    {
        IStorageFile? file = await FileService.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Texture",
            SuggestedFileName = Header + ".png",
            DefaultExtension = "png",
            FileTypeChoices = new FilePickerFileType[]
            {
                new("PNG Image") { Patterns = new[] { "*.png" } },
                new("DDS Texture") { Patterns = new[] { "*.dds" } }
            }
        });
        if (file is null) return;
        JsonObject res = App.Dispatcher.CallTool("texture_export", new JsonObject { ["name"] = FullName, ["output"] = file.Path.LocalPath });
        StatusMessage = res["ok"]?.GetValue<bool>() == true ? $"Exported to {file.Path.LocalPath}" : $"Error: {res["error"]}";
    }

    [RelayCommand]
    private async Task ImportTextureImage()
    {
        if (App.Workspace.Project is null)
        {
            await FileService.ShowMessageAsync("No Project", "Create or open a project first.");
            return;
        }
        IReadOnlyList<IStorageFile>? files = await FileService.OpenFilesAsync(new FilePickerOpenOptions
        {
            Title = "Import PNG / DDS Texture",
            AllowMultiple = false
        });
        if (files is null || files.Count == 0) return;
        JsonObject res = App.Dispatcher.CallTool("texture_import", new JsonObject { ["name"] = FullName, ["input"] = files[0].Path.LocalPath });
        if (res["ok"]?.GetValue<bool>() == true)
        {
            Reload();
            StatusMessage = "Imported texture successfully.";
        }
        else
        {
            await FileService.ShowMessageAsync("Import Failed", res["error"]?.GetValue<string>() ?? "Unknown error.");
        }
    }

    private static string HexDump(byte[] data, int maxBytes)
    {
        int len = Math.Min(data.Length, maxBytes);
        StringBuilder sb = new();
        for (int i = 0; i < len; i += 16)
        {
            sb.Append($"{i:X4}: ");
            for (int j = 0; j < 16; j++)
            {
                sb.Append(i + j < len ? $"{data[i + j]:X2} " : "   ");
            }
            sb.Append(" ");
            for (int j = 0; j < 16 && i + j < len; j++)
            {
                byte b = data[i + j];
                sb.Append(b >= 32 && b < 127 ? (char)b : '.');
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
