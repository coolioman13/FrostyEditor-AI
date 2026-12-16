using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Frosty.Ai.Core.Codecs;
using Frosty.Ai.Core.Index;
using Frosty.Ai.Core.Project;
using Frosty.Sdk;
using Frosty.Sdk.Ebx;
using Frosty.Sdk.Interfaces;
using Frosty.Sdk.IO;
using Frosty.Sdk.IO.LegacyEbx;
using Frosty.Sdk.Managers;
using Frosty.Sdk.Managers.Entries;
using Frosty.Sdk.Managers.Infos;
using Frosty.Sdk.Utils;

namespace Frosty.Ai.Core.Workspace;

public sealed class BufferedLogger : ILogger
{
    private readonly Action<string, string>? m_sink;
    private readonly List<string> m_recent = new();
    private readonly object m_lock = new();

    public BufferedLogger(Action<string, string>? inSink = null)
    {
        m_sink = inSink;
    }

    public void LogInfo(string message) => Add("INFO", message);
    public void LogWarning(string message) => Add("WARN", message);
    public void LogError(string message) => Add("ERROR", message);
    public void LogProgress(double progress) { }

    public IReadOnlyList<string> GetRecent(int max = 100)
    {
        lock (m_lock)
        {
            int start = Math.Max(0, m_recent.Count - max);
            return m_recent.Skip(start).ToList();
        }
    }

    private void Add(string level, string message)
    {
        lock (m_lock)
        {
            if (m_recent.Count >= 500) m_recent.RemoveAt(0);
            m_recent.Add($"[{level}] {message}");
        }
        m_sink?.Invoke(level, message);
    }
}

public sealed class ModWorkspace
{
    public bool IsGameLoaded => AssetManager.IsInitialized;
    public bool IsTypeSdkLoaded => TypeLibrary.IsInitialized;
    public bool UsesDynamicEbx => IsGameLoaded && !TypeLibrary.IsInitialized && ProfilesLibrary.EbxVersion < 6 && !ProfilesLibrary.HasStrippedTypeNames;
    public string GameExecutablePath { get; private set; } = string.Empty;
    public string GameDirectory => FileSystemManager.BasePath;
    public string BaseDirectory { get; private set; } = string.Empty;
    public AiProject? Project { get; private set; }
    public EbxSchemaCatalog Schema { get; } = new();
    public bool IsSchemaFullyBuilt { get; private set; }
    public ReferenceIndex References { get; } = new();
    public StringHashResolver Hashes { get; } = new();
    public BufferedLogger Logger { get; }

    private readonly Stack<byte[]> m_undoStack = new();
    private readonly Stack<byte[]> m_redoStack = new();
    private const int c_maxUndo = 30;
    private readonly object m_gate = new();

    public event Action<string>? WorkspaceChanged;

    public ModWorkspace(Action<string, string>? inLogSink = null)
    {
        Logger = new BufferedLogger(inLogSink);
    }

    public T WithLock<T>(Func<T> action)
    {
        lock (m_gate)
        {
            return action();
        }
    }

    public void NotifyChanged(string reason) => WorkspaceChanged?.Invoke(reason);

    public static string FindDefaultBaseDirectory()
    {
        string appBase = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Directory.Exists(Path.Combine(appBase, "Profiles")))
        {
            return appBase;
        }
        string cwd = Directory.GetCurrentDirectory();
        if (Directory.Exists(Path.Combine(cwd, "Profiles")))
        {
            return cwd;
        }
        string cliProfiles = Path.Combine(cwd, "FrostyCli", "Profiles");
        if (Directory.Exists(cliProfiles))
        {
            return Path.Combine(cwd, "FrostyCli");
        }
        return appBase;
    }

    public string SchemaCachePath =>
        Path.Combine(Utils.BaseDirectory, "Caches", $"{ProfilesLibrary.InternalName}.schema.v1.json.gz");

    public string ReferenceCachePath =>
        Path.Combine(Utils.BaseDirectory, "Caches", $"{ProfilesLibrary.InternalName}.refs.v1.bin");

    public void LoadGame(string inGamePath, string? inBaseDir = null, string? inSdkPath = null,
        string? inInitFsKeyPath = null, string? inBundleKeyPath = null, string? inCasKeyPath = null)
    {
        string exePath = inGamePath;
        if (Directory.Exists(inGamePath))
        {
            string? candidate = Directory.EnumerateFiles(inGamePath, "*.exe")
                .FirstOrDefault(f => !Path.GetFileName(f).Contains("AntiCheat", StringComparison.OrdinalIgnoreCase) &&
                                     !Path.GetFileName(f).Contains("Cleanup", StringComparison.OrdinalIgnoreCase) &&
                                     !Path.GetFileName(f).Contains("Touchup", StringComparison.OrdinalIgnoreCase) &&
                                     !Path.GetFileName(f).Contains("Installer", StringComparison.OrdinalIgnoreCase) &&
                                     (Path.GetFileName(f).Contains("Main", StringComparison.OrdinalIgnoreCase) ||
                                      Path.GetFileName(f).Contains("Win64", StringComparison.OrdinalIgnoreCase)));
            candidate ??= Directory.EnumerateFiles(inGamePath, "*.exe").FirstOrDefault();
            if (candidate is null)
            {
                throw new FileNotFoundException($"No game executable found in directory: {inGamePath}");
            }
            exePath = candidate;
        }

        if (!File.Exists(exePath))
        {
            throw new FileNotFoundException($"Game executable does not exist: {exePath}");
        }

        string fullExe = Path.GetFullPath(exePath);
        string gameDir = Path.GetDirectoryName(fullExe)!;
        string profileKey = Path.GetFileNameWithoutExtension(fullExe);

        if (AssetManager.IsInitialized)
        {
            if (string.Equals(GameDirectory, gameDir, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            throw new InvalidOperationException($"A different game is already loaded in this process ({GameDirectory}). Restart the CLI/MCP server to switch games.");
        }

        FrostyLogger.Logger ??= Logger;
        BaseDirectory = string.IsNullOrEmpty(inBaseDir) ? FindDefaultBaseDirectory() : Path.GetFullPath(inBaseDir);
        Utils.BaseDirectory = BaseDirectory;

        // Ensure Profiles directory is visible even when running from a sibling directory.
        string profilesDir = Path.Combine(BaseDirectory, "Profiles");
        if (!Directory.Exists(profilesDir))
        {
            throw new DirectoryNotFoundException($"Profiles directory not found at {profilesDir}.");
        }

        if (!ProfilesLibrary.IsInitialized && !ProfilesLibrary.Initialize(profileKey))
        {
            throw new InvalidOperationException($"No Frosty profile found for '{profileKey}' in {profilesDir}.");
        }

        LoadKeyIfPresent("InitFsKey", inInitFsKeyPath, 0x10, ProfilesLibrary.RequiresInitFsKey);
        LoadKeyIfPresent("BundleEncryptionKey", inBundleKeyPath, 0x10, ProfilesLibrary.RequiresBundleKey);
        LoadKeyIfPresent("CasObfuscationKey", inCasKeyPath, 0x4000, ProfilesLibrary.RequiresCasKey);

        if (!FileSystemManager.IsInitialized && !FileSystemManager.Initialize(gameDir))
        {
            throw new InvalidOperationException($"Failed to initialize FileSystemManager for '{gameDir}'.");
        }

        // Load TypeSDK if available; otherwise allow offline SDK-free mode for unstripped EBX v2/v4 (like PvZ: GW2).
        string targetSdk = string.IsNullOrEmpty(inSdkPath) ? ProfilesLibrary.SdkPath : Path.GetFullPath(inSdkPath);
        if (!string.IsNullOrEmpty(inSdkPath) && File.Exists(inSdkPath) && !File.Exists(ProfilesLibrary.SdkPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ProfilesLibrary.SdkPath)!);
            File.Copy(inSdkPath, ProfilesLibrary.SdkPath, true);
        }

        if (!TypeLibrary.IsInitialized && File.Exists(ProfilesLibrary.SdkPath))
        {
            TypeLibrary.Initialize();
        }
        else if (!TypeLibrary.IsInitialized)
        {
            if (ProfilesLibrary.EbxVersion < 6 && !ProfilesLibrary.HasStrippedTypeNames)
            {
                Logger.LogInfo($"No TypeSDK DLL found at {targetSdk}; running in lossless offline EBX v{ProfilesLibrary.EbxVersion} mode (no memory dump required).");
            }
            else
            {
                throw new FileNotFoundException($"TypeSDK DLL is required for {ProfilesLibrary.DisplayName} (EbxVersion={ProfilesLibrary.EbxVersion}, stripped={ProfilesLibrary.HasStrippedTypeNames}): {targetSdk}");
            }
        }

        if (!ResourceManager.IsInitialized && !ResourceManager.Initialize())
        {
            throw new InvalidOperationException("Failed to initialize ResourceManager.");
        }

        if (!AssetManager.IsInitialized && !AssetManager.Initialize())
        {
            throw new InvalidOperationException("Failed to initialize AssetManager.");
        }

        GameExecutablePath = fullExe;

        // Load cached schema catalog & reference index if present (fast, <100ms).
        EbxSchemaCatalog? cachedSchema = EbxSchemaCatalog.Load(SchemaCachePath);
        if (cachedSchema is not null && cachedSchema.Head == FileSystemManager.Head)
        {
            foreach (KeyValuePair<string, EbxSchemaType> kv in cachedSchema.Types)
            {
                Schema.Types[kv.Key] = kv.Value;
            }
            Schema.ProfileName = cachedSchema.ProfileName;
            Schema.Head = cachedSchema.Head;
            IsSchemaFullyBuilt = true;
            Hashes.RegisterFromSchema(Schema);
            Logger.LogInfo($"Loaded cached EBX schema catalog ({Schema.Count} types).");
        }

        if (References.TryLoad(ReferenceCachePath, FileSystemManager.Head))
        {
            Logger.LogInfo($"Loaded cached reference index ({References.IndexedAssetCount} assets).");
        }

        NotifyChanged("game_loaded");
    }

    private static void LoadKeyIfPresent(string keyName, string? path, int expectedLen, bool required)
    {
        if (KeyManager.HasKey(keyName)) return;
        if (string.IsNullOrEmpty(path))
        {
            if (required) throw new FileNotFoundException($"Missing required {keyName} key file.");
            return;
        }
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length != expectedLen)
        {
            throw new InvalidDataException($"{keyName} must be exactly {expectedLen} bytes (got {bytes.Length}).");
        }
        KeyManager.AddKey(keyName, bytes);
    }

    public int BuildSchemaCatalog(int maxAssets = 0, bool forceRebuild = false)
    {
        RequireGame();
        if (IsSchemaFullyBuilt && !forceRebuild && maxAssets == 0)
        {
            return Schema.Count;
        }
        if (ProfilesLibrary.EbxVersion >= 6 || ProfilesLibrary.HasStrippedTypeNames)
        {
            throw new NotSupportedException("Offline EBX descriptor schema scanning only applies to unstripped EBX v2/v4 games.");
        }

        IEnumerable<EbxAssetEntry> entries = AssetManager.EnumerateEbxAssetEntries();
        if (maxAssets > 0)
        {
            entries = entries.Take(maxAssets);
        }

        int processed = 0;
        foreach (EbxAssetEntry e in entries)
        {
            try
            {
                using Block<byte> blk = AssetManager.GetAsset(e);
                using BlockStream bs = new(blk, true);
                EbxHeader header = EbxHeader.ReadHeader(bs);
                Schema.MergeFromHeader(header);
            }
            catch
            {
                // skip malformed entry
            }
            processed++;
            if (processed % 25000 == 0)
            {
                Logger.LogInfo($"Scanned {processed} EBX headers ({Schema.Count} types)...");
            }
        }

        Schema.ProfileName = ProfilesLibrary.ProfileName;
        Schema.Head = FileSystemManager.Head;
        if (maxAssets == 0)
        {
            Schema.Save(SchemaCachePath);
            IsSchemaFullyBuilt = true;
        }
        Hashes.RegisterFromSchema(Schema);
        Logger.LogInfo($"Schema catalog ready: {Schema.Count} types from {processed} EBX headers.");
        return Schema.Count;
    }

    public void EnsureReferenceIndex(bool forceRebuild = false)
    {
        RequireGame();
        if (forceRebuild)
        {
            References.Build(ReferenceCachePath, FileSystemManager.Head, m => Logger.LogInfo(m));
        }
        else
        {
            References.LoadOrBuild(ReferenceCachePath, FileSystemManager.Head, true, m => Logger.LogInfo(m));
        }
    }

    public void RequireGame()
    {
        if (!IsGameLoaded)
        {
            throw new InvalidOperationException("No game is loaded. Call load_game (or pass --game <path>) first.");
        }
    }

    public AiProject RequireProject()
    {
        if (Project is null)
        {
            throw new InvalidOperationException("No project is open. Call project_new or project_open (or pass --project <dir>) first.");
        }
        return Project;
    }

    public AiProject NewProject(string inDir, string inTitle, string inAuthor = "AI Modder")
    {
        string profile = ProfilesLibrary.IsInitialized ? ProfilesLibrary.ProfileName : "GW2.Main_Win64_Retail";
        uint head = FileSystemManager.IsInitialized ? FileSystemManager.Head : 0;
        Project = AiProject.Create(inDir, inTitle, inAuthor, profile, head);
        m_undoStack.Clear();
        m_redoStack.Clear();
        RegisterProjectStringIds();
        NotifyChanged("project_new");
        return Project;
    }

    public AiProject OpenProject(string inDirOrFile)
    {
        Project = AiProject.Load(inDirOrFile);
        m_undoStack.Clear();
        m_redoStack.Clear();
        RegisterProjectStringIds();
        NotifyChanged("project_open");
        return Project;
    }

    private void RegisterProjectStringIds()
    {
        if (Project is null) return;
        foreach (List<ProjectStringOverride> list in Project.Strings.Values)
        {
            foreach (ProjectStringOverride o in list)
            {
                if (!string.IsNullOrEmpty(o.Id)) Hashes.RegisterLocId(o.Id);
            }
        }
    }

    public void SaveProject()
    {
        AiProject proj = RequireProject();
        if (ProfilesLibrary.IsInitialized)
        {
            proj.Metadata.Profile = ProfilesLibrary.ProfileName;
            proj.Metadata.Head = FileSystemManager.Head;
        }
        proj.Save();
        NotifyChanged("project_saved");
    }

    public void PushUndoCheckpoint()
    {
        if (Project is null || !File.Exists(Project.ManifestPath)) return;
        m_undoStack.Push(CreateProjectSnapshotZip(Project));
        if (m_undoStack.Count > c_maxUndo)
        {
            // Keep most recent c_maxUndo entries.
            byte[][] kept = m_undoStack.Take(c_maxUndo).Reverse().ToArray();
            m_undoStack.Clear();
            foreach (byte[] b in kept) m_undoStack.Push(b);
        }
        m_redoStack.Clear();
    }

    public bool Undo()
    {
        AiProject proj = RequireProject();
        if (m_undoStack.Count == 0) return false;
        m_redoStack.Push(CreateProjectSnapshotZip(proj));
        RestoreProjectSnapshotZip(proj, m_undoStack.Pop());
        Project = AiProject.Load(proj.BasePath);
        NotifyChanged("undo");
        return true;
    }

    public bool Redo()
    {
        AiProject proj = RequireProject();
        if (m_redoStack.Count == 0) return false;
        m_undoStack.Push(CreateProjectSnapshotZip(proj));
        RestoreProjectSnapshotZip(proj, m_redoStack.Pop());
        Project = AiProject.Load(proj.BasePath);
        NotifyChanged("redo");
        return true;
    }

    private static byte[] CreateProjectSnapshotZip(AiProject proj)
    {
        using MemoryStream ms = new();
        using (System.IO.Compression.ZipArchive zip = new(ms, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            foreach (string file in Directory.EnumerateFiles(proj.BasePath, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(proj.BasePath, file);
                if (rel.StartsWith(".git", StringComparison.OrdinalIgnoreCase) || rel.StartsWith(".build", StringComparison.OrdinalIgnoreCase)) continue;
                FileInfo fi = new(file);
                if (fi.Length > 32 * 1024 * 1024) continue; // skip huge binary blobs in undo snapshot
                System.IO.Compression.ZipArchiveEntry entry = zip.CreateEntry(rel.Replace('\\', '/'), System.IO.Compression.CompressionLevel.Fastest);
                using Stream es = entry.Open();
                using FileStream fs = File.OpenRead(file);
                fs.CopyTo(es);
            }
        }
        return ms.ToArray();
    }

    private static void RestoreProjectSnapshotZip(AiProject proj, byte[] zipBytes)
    {
        HashSet<string> inZip = new(StringComparer.OrdinalIgnoreCase);
        using (MemoryStream ms = new(zipBytes, false))
        using (System.IO.Compression.ZipArchive zip = new(ms, System.IO.Compression.ZipArchiveMode.Read))
        {
            foreach (System.IO.Compression.ZipArchiveEntry entry in zip.Entries)
            {
                string dest = Path.GetFullPath(Path.Combine(proj.BasePath, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (!dest.StartsWith(proj.BasePath, StringComparison.OrdinalIgnoreCase)) continue;
                inZip.Add(dest);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                using Stream es = entry.Open();
                using FileStream fs = File.Create(dest);
                es.CopyTo(fs);
            }
        }
        // Remove tracked files that didn't exist in snapshot (except huge skipped files and .git).
        foreach (string file in Directory.EnumerateFiles(proj.BasePath, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(proj.BasePath, file);
            if (rel.StartsWith(".git", StringComparison.OrdinalIgnoreCase) || rel.StartsWith(".build", StringComparison.OrdinalIgnoreCase)) continue;
            if (!inZip.Contains(Path.GetFullPath(file)) && new FileInfo(file).Length <= 32 * 1024 * 1024)
            {
                File.Delete(file);
            }
        }
    }

    public string? ResolveEbxNameByGuid(Guid partitionGuid)
    {
        if (partitionGuid == Guid.Empty) return null;
        if (Project is not null)
        {
            string gs = partitionGuid.ToString("D");
            ProjectEbxEntry? pe = Project.Ebx.FirstOrDefault(e => string.Equals(e.PartitionGuid, gs, StringComparison.OrdinalIgnoreCase));
            if (pe is not null) return pe.Name;
        }
        return AssetManager.IsInitialized ? AssetManager.GetEbxAssetEntry(partitionGuid)?.Name : null;
    }

    public (Guid PartitionGuid, Guid PrimaryInstanceGuid, string Name)? ResolveEbxGuidsByName(string nameOrGuid)
    {
        if (Guid.TryParse(nameOrGuid, out Guid g))
        {
            string? resolved = ResolveEbxNameByGuid(g);
            if (resolved is not null) nameOrGuid = resolved;
        }

        string lower = nameOrGuid.Trim().ToLowerInvariant();
        if (Project is not null)
        {
            ProjectEbxEntry? pe = Project.FindEbx(lower);
            if (pe is not null && pe.IsModified)
            {
                if (Guid.TryParse(pe.PartitionGuid, out Guid pg) && Guid.TryParse(pe.PrimaryInstanceGuid, out Guid pig))
                {
                    return (pg, pig, pe.Name);
                }
                DynamicEbxDocument doc = LoadEbxDocument(lower, fromVanillaOnly: false);
                pe.PartitionGuid = doc.PartitionGuid.ToString("D");
                pe.PrimaryInstanceGuid = doc.PrimaryInstanceGuid.ToString("D");
                return (doc.PartitionGuid, doc.PrimaryInstanceGuid, pe.Name);
            }
        }

        EbxAssetEntry? ve = AssetManager.GetEbxAssetEntry(lower);
        if (ve is null) return null;
        DynamicEbxDocument vdoc = LoadEbxDocument(lower, fromVanillaOnly: true);
        return (vdoc.PartitionGuid, vdoc.PrimaryInstanceGuid, ve.Name);
    }

    public DynamicEbxDocument LoadEbxDocument(string nameOrGuid, bool fromVanillaOnly = false)
    {
        string name = nameOrGuid.Trim().ToLowerInvariant();
        if (Guid.TryParse(name, out Guid g))
        {
            name = ResolveEbxNameByGuid(g) ?? throw new FileNotFoundException($"EBX with partition GUID {g} not found.");
        }

        if (!fromVanillaOnly && Project is not null)
        {
            ProjectEbxEntry? pe = Project.FindEbx(name);
            if (pe is not null && pe.IsModified && !string.IsNullOrEmpty(pe.File))
            {
                string full = Project.GetFullPath(pe.File);
                if (!File.Exists(full))
                {
                    throw new FileNotFoundException($"Project EBX file missing: {full}");
                }
                if (pe.Format.Equals("json", StringComparison.OrdinalIgnoreCase))
                {
                    return DynamicEbxDocument.FromJsonString(File.ReadAllText(full), Schema);
                }
                if (pe.Format.Equals("ebx", StringComparison.OrdinalIgnoreCase))
                {
                    return DynamicEbxDocument.FromBytes(File.ReadAllBytes(full), ResolveEbxNameByGuid);
                }
                if (pe.Format.Equals("dbx", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TypeLibrary.IsInitialized)
                    {
                        throw new InvalidOperationException($"Cannot load DBX '{pe.File}' without a loaded TypeSDK. Use JSON or EBX format.");
                    }
                    using BlockStream bs = BlockStream.FromFile(full, false);
                    EbxPartition part = new DbxReader(bs).ReadAsset();
                    using Block<byte> raw = new(0);
                    using (BlockStream ws = new(raw, true))
                    {
                        BaseEbxWriter.CreateWriter(ws).WritePartition(part);
                    }
                    return DynamicEbxDocument.FromBlock(raw, ResolveEbxNameByGuid);
                }
            }
        }

        RequireGame();
        EbxAssetEntry? entry = AssetManager.GetEbxAssetEntry(name)
            ?? throw new FileNotFoundException($"EBX asset not found: {name}");
        using Block<byte> data = AssetManager.GetAsset(entry);
        return DynamicEbxDocument.FromBlock(data, ResolveEbxNameByGuid);
    }

    public ProjectEbxEntry SaveEbxDocument(string name, DynamicEbxDocument doc, bool isAdded = false, bool checkpoint = true)
    {
        AiProject proj = RequireProject();
        if (checkpoint) PushUndoCheckpoint();

        string lower = name.Trim().ToLowerInvariant();
        ProjectEbxEntry entry = proj.GetOrCreateEbx(lower, isAdded || (IsGameLoaded && AssetManager.GetEbxAssetEntry(lower) is null));
        entry.IsModified = true;
        entry.Format = "json";
        entry.File ??= AiProject.SanitizeAssetRelativePath("ebx", lower, ".ebx.json");
        if (!entry.File.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            entry.File = AiProject.SanitizeAssetRelativePath("ebx", lower, ".ebx.json");
        }
        entry.PartitionGuid = doc.PartitionGuid.ToString("D");
        entry.PrimaryInstanceGuid = doc.PrimaryInstanceGuid.ToString("D");
        entry.Type = doc.Instances.Count > 0 ? doc.Instances[0].TypeName : entry.Type;

        string full = proj.GetFullPath(entry.File);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, doc.ToJsonString(includeSchema: true, indented: true));

        proj.Save();
        NotifyChanged($"ebx_saved:{lower}");
        return entry;
    }

    public (byte[] Data, uint ResType, ulong ResRid, byte[] ResMeta, string Name) LoadRes(string nameOrRidHex, bool fromVanillaOnly = false)
    {
        string q = nameOrRidHex.Trim();
        ulong rid = 0;
        bool isRid = ulong.TryParse(q.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? q[2..] : q, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rid) && q.Length >= 8 && !q.Contains('/');

        if (!fromVanillaOnly && Project is not null)
        {
            ProjectResEntry? pr = isRid ? Project.FindResByRid(rid) : Project.FindRes(q);
            if (pr is not null && pr.IsModified && !string.IsNullOrEmpty(pr.File))
            {
                string full = Project.GetFullPath(pr.File);
                byte[] meta = Convert.FromHexString(pr.ResMetaHex);
                return (File.ReadAllBytes(full), pr.ResType, pr.ResRid, meta.Length == 16 ? meta : new byte[16], pr.Name);
            }
        }

        RequireGame();
        ResAssetEntry? entry = isRid ? AssetManager.GetResAssetEntry(rid) : AssetManager.GetResAssetEntry(q);
        if (entry is null)
        {
            throw new FileNotFoundException($"RES asset not found: {nameOrRidHex}");
        }
        using Block<byte> blk = AssetManager.GetAsset(entry);
        return (blk.ToArray(), (uint)entry.ResType, entry.ResRid, (byte[])entry.ResMeta.Clone(), entry.Name);
    }

    public ProjectResEntry SaveRes(string name, byte[] data, uint resType, ulong resRid, byte[] resMeta, bool isAdded = false, bool checkpoint = true)
    {
        AiProject proj = RequireProject();
        if (checkpoint) PushUndoCheckpoint();

        string lower = name.Trim().ToLowerInvariant();
        ProjectResEntry entry = proj.GetOrCreateRes(lower, isAdded || (IsGameLoaded && AssetManager.GetResAssetEntry(lower) is null));
        entry.IsModified = true;
        entry.ResType = resType;
        entry.ResTypeName = ((ResourceType)resType).ToString();
        entry.ResRid = resRid;
        byte[] meta16 = new byte[16];
        Array.Copy(resMeta, meta16, Math.Min(16, resMeta.Length));
        entry.ResMetaHex = Convert.ToHexString(meta16);
        entry.File ??= AiProject.SanitizeAssetRelativePath("res", lower, $".{entry.ResTypeName}.res");

        string full = proj.GetFullPath(entry.File);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);

        proj.Save();
        NotifyChanged($"res_saved:{lower}");
        return entry;
    }

    public byte[] LoadChunk(Guid id, bool fromVanillaOnly = false)
    {
        if (!fromVanillaOnly && Project is not null)
        {
            ProjectChunkEntry? pc = Project.FindChunk(id);
            if (pc is not null && pc.IsModified && !string.IsNullOrEmpty(pc.File))
            {
                return File.ReadAllBytes(Project.GetFullPath(pc.File));
            }
        }

        RequireGame();
        ChunkAssetEntry? entry = AssetManager.GetChunkAssetEntry(id)
            ?? throw new FileNotFoundException($"Chunk not found: {id}");
        using Block<byte> blk = AssetManager.GetAsset(entry);
        return blk.ToArray();
    }

    public ProjectChunkEntry SaveChunk(Guid id, byte[] data, int h32 = 0, int firstMip = -1,
        uint logicalOffset = 0, uint? logicalSize = null, uint rangeStart = 0, uint rangeEnd = 0,
        bool isAdded = false, bool checkpoint = true)
    {
        AiProject proj = RequireProject();
        if (checkpoint) PushUndoCheckpoint();

        ProjectChunkEntry entry = proj.GetOrCreateChunk(id, isAdded || (IsGameLoaded && AssetManager.GetChunkAssetEntry(id) is null));
        entry.IsModified = true;
        entry.H32 = h32;
        entry.FirstMip = firstMip;
        entry.LogicalOffset = logicalOffset;
        entry.LogicalSize = logicalSize ?? (uint)(data.Length - logicalOffset);
        entry.RangeStart = rangeStart;
        entry.RangeEnd = rangeEnd;
        entry.IsTexture = firstMip != -1 || h32 != 0;
        entry.File ??= $"chunks/{id:D}.chunk";

        string full = proj.GetFullPath(entry.File);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);

        proj.Save();
        NotifyChanged($"chunk_saved:{id:D}");
        return entry;
    }

    public bool ChunkExists(Guid id)
    {
        if (Project?.FindChunk(id) is not null) return true;
        return AssetManager.IsInitialized && AssetManager.GetChunkAssetEntry(id) is not null;
    }

    public BundleInfo? FindBundleByName(string bundleName)
    {
        if (!AssetManager.IsInitialized) return null;
        string lower = bundleName.Trim().ToLowerInvariant();
        return AssetManager.EnumerateBundleInfos()
            .FirstOrDefault(b => b.Name.Equals(lower, StringComparison.OrdinalIgnoreCase) ||
                                 b.Name.Equals(bundleName, StringComparison.OrdinalIgnoreCase));
    }

    public List<int> ResolveBundleIds(IEnumerable<string> bundleNames, IEnumerable<int>? extraIds = null)
    {
        HashSet<int> ids = new();
        if (extraIds is not null) ids.UnionWith(extraIds);

        Dictionary<string, List<int>> byName = new(StringComparer.OrdinalIgnoreCase);
        if (AssetManager.IsInitialized)
        {
            foreach (BundleInfo b in AssetManager.EnumerateBundleInfos())
            {
                if (!byName.TryGetValue(b.Name, out List<int>? list))
                {
                    list = new List<int>();
                    byName[b.Name] = list;
                }
                list.Add(b.Id);
            }
        }
        if (Project is not null)
        {
            foreach (ProjectBundleEntry pb in Project.Bundles)
            {
                int bid = Utils.HashString(pb.Name + pb.SuperBundle, true);
                if (!byName.TryGetValue(pb.Name, out List<int>? list))
                {
                    list = new List<int>();
                    byName[pb.Name] = list;
                }
                if (!list.Contains(bid)) list.Add(bid);
            }
        }

        foreach (string name in bundleNames)
        {
            if (int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawId))
            {
                ids.Add(rawId);
                continue;
            }
            if (name.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(name[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hexId))
            {
                ids.Add(hexId);
                continue;
            }
            if (byName.TryGetValue(name.Trim(), out List<int>? list))
            {
                ids.UnionWith(list);
            }
            else
            {
                throw new InvalidOperationException($"Unknown bundle '{name}'. Use list_bundles or bundle_create first.");
            }
        }

        return ids.ToList();
    }

    public string GetBundleName(int bundleId)
    {
        if (AssetManager.IsInitialized)
        {
            BundleInfo? b = AssetManager.GetBundleInfo(bundleId);
            if (b is not null) return b.Name;
        }
        if (Project is not null)
        {
            foreach (ProjectBundleEntry pb in Project.Bundles)
            {
                if (Utils.HashString(pb.Name + pb.SuperBundle, true) == bundleId) return pb.Name;
            }
        }
        return $"0x{bundleId:X8}";
    }

    public int ResolveSuperBundleId(string nameOrHash)
    {
        if (FileSystemManager.TryGetSuperBundleInstallChunk(nameOrHash.Trim(), out SuperBundleInstallChunk? sbIc))
        {
            return sbIc.Id;
        }
        if (FileSystemManager.IsInitialized)
        {
            foreach (SuperBundleInstallChunk c in FileSystemManager.EnumerateSuperBundleInstallChunks())
            {
                if (c.Name.Equals(nameOrHash.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return c.Id;
                }
            }
        }
        if (int.TryParse(nameOrHash, out int id)) return id;
        throw new InvalidOperationException($"Unknown superbundle '{nameOrHash}'. Use list_superbundles first.");
    }

    public string? FindDefaultChunksSuperBundle()
    {
        if (!FileSystemManager.IsInitialized) return null;
        string[] preferred = { "Win32/commonchunks", "Win32/installedchunks", "Win32/chunks0", "Win32/globals" };
        foreach (string p in preferred)
        {
            if (FileSystemManager.TryGetSuperBundleInstallChunk(p, out SuperBundleInstallChunk? sbIc) &&
                FileSystemManager.TryResolvePath($"{sbIc.Name}.toc", out _))
            {
                return sbIc.Name;
            }
        }
        return FileSystemManager.EnumerateSuperBundleInstallChunks()
            .FirstOrDefault(s => s.Name.Contains("chunk", StringComparison.OrdinalIgnoreCase))?.Name;
    }

    public LocalizedStringTable LoadStringTable(string dbEbxName, out Guid binaryChunkId, bool fromVanillaOnly = false)
    {
        DynamicEbxDocument doc = LoadEbxDocument(dbEbxName, fromVanillaOnly);
        if (doc.Instances.Count == 0 || !doc.Instances[0].Fields.TryGetPropertyValue("BinaryChunk", out var bcNode) || bcNode is null)
        {
            throw new InvalidDataException($"'{dbEbxName}' is not a valid UITextDatabase EBX (missing BinaryChunk).");
        }
        binaryChunkId = Guid.Parse(bcNode.GetValue<string>());
        byte[] raw = LoadChunk(binaryChunkId, fromVanillaOnly: fromVanillaOnly);
        bool preferUtf8 = dbEbxName.Contains("zh", StringComparison.OrdinalIgnoreCase) ||
                          dbEbxName.Contains("pl", StringComparison.OrdinalIgnoreCase);
        LocalizedStringTable table = LocalizedStringCodec.Parse(raw, preferUtf8);

        if (!fromVanillaOnly && Project is not null && Project.Strings.TryGetValue(dbEbxName.ToLowerInvariant(), out List<ProjectStringOverride>? overrides))
        {
            foreach (ProjectStringOverride ov in overrides)
            {
                uint hash = uint.Parse(ov.HashHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (ov.Removed)
                {
                    table.Entries.Remove(hash);
                }
                else
                {
                    table.Entries[hash] = new LocalizedStringEntry
                    {
                        Hash = hash,
                        RawBytes = LocalizedStringCodec.EncodeString(ov.Value, preferUtf8),
                        Text = ov.Value
                    };
                }
            }
        }
        return table;
    }

    public bool RevertAsset(string kind, string nameOrId)
    {
        AiProject proj = RequireProject();
        PushUndoCheckpoint();
        bool removed = false;
        switch (kind.ToLowerInvariant())
        {
            case "ebx":
            {
                ProjectEbxEntry? e = proj.FindEbx(nameOrId);
                if (e is not null)
                {
                    DeleteFileSafe(proj, e.File);
                    proj.Ebx.Remove(e);
                    removed = true;
                }
                break;
            }
            case "res":
            {
                ProjectResEntry? r = proj.FindRes(nameOrId);
                if (r is not null)
                {
                    DeleteFileSafe(proj, r.File);
                    proj.Res.Remove(r);
                    removed = true;
                }
                break;
            }
            case "chunk":
            {
                if (Guid.TryParse(nameOrId, out Guid g))
                {
                    ProjectChunkEntry? c = proj.FindChunk(g);
                    if (c is not null)
                    {
                        DeleteFileSafe(proj, c.File);
                        proj.Chunks.Remove(c);
                        removed = true;
                    }
                }
                break;
            }
            case "fsfile":
            {
                ProjectFsFileEntry? f = proj.FsFiles.FirstOrDefault(x => x.Name.Equals(nameOrId, StringComparison.OrdinalIgnoreCase));
                if (f is not null)
                {
                    DeleteFileSafe(proj, f.File);
                    proj.FsFiles.Remove(f);
                    removed = true;
                }
                break;
            }
            case "bundle":
            {
                ProjectBundleEntry? b = proj.Bundles.FirstOrDefault(x => x.Name.Equals(nameOrId, StringComparison.OrdinalIgnoreCase));
                if (b is not null)
                {
                    proj.Bundles.Remove(b);
                    removed = true;
                }
                break;
            }
        }
        if (removed)
        {
            proj.Save();
            NotifyChanged($"revert:{kind}:{nameOrId}");
        }
        return removed;
    }

    private static void DeleteFileSafe(AiProject proj, string? rel)
    {
        if (string.IsNullOrEmpty(rel)) return;
        string full = proj.GetFullPath(rel);
        if (File.Exists(full)) File.Delete(full);
    }
}
