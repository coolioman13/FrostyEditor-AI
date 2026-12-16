using System;
using System.Collections.Generic;
using System.IO;
using Frosty.Sdk.Managers.Entries;

namespace FrostyEditor.Models;

public class AssetModel
{
    public string Kind { get; }
    public string FullName { get; }
    public string Name { get; }
    public string Type { get; }
    public string Status { get; set; }
    public AssetEntry? Entry { get; }

    public AssetModel(AssetEntry inEntry, string inStatus = "")
    {
        Entry = inEntry;
        Kind = inEntry switch
        {
            EbxAssetEntry => "ebx",
            ResAssetEntry => "res",
            ChunkAssetEntry => "chunk",
            _ => "asset"
        };
        FullName = inEntry.Name;
        Name = string.IsNullOrEmpty(inEntry.Filename) ? inEntry.Name : inEntry.Filename;
        Type = inEntry switch
        {
            ResAssetEntry r => r.ResType.ToString(),
            ChunkAssetEntry => "Chunk",
            _ => inEntry.Type ?? string.Empty
        };
        Status = inStatus;
    }

    public AssetModel(string inKind, string inFullName, string inType, string inStatus = "")
    {
        Kind = inKind;
        FullName = inFullName;
        Name = Path.GetFileName(inFullName);
        if (string.IsNullOrEmpty(Name)) Name = inFullName;
        Type = inType;
        Status = inStatus;
    }

    public static Comparison<AssetModel?> SortAscending<T>(Func<AssetModel, T> selector) => (x, y) =>
    {
        if (x is null && y is null) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        return Comparer<T>.Default.Compare(selector(x), selector(y));
    };

    public static Comparison<AssetModel?> SortDescending<T>(Func<AssetModel, T> selector) => (x, y) =>
    {
        if (x is null && y is null) return 0;
        if (x is null) return 1;
        if (y is null) return -1;
        return Comparer<T>.Default.Compare(selector(y), selector(x));
    };
}
