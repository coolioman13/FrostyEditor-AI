using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Frosty.Sdk;
using Frosty.Sdk.Managers;
using FrostyEditor.Utils;
using FrostyEditor.Windows;

namespace FrostyEditor.ViewModels;

public partial class ProfileSelectViewModel : WindowViewModel
{
    public class ProfileConfig
    {
        public string Name { get; set; }
        public string Key { get; set; }
        public string Path { get; set; }

        public ProfileConfig(string inKey)
        {
            Key = inKey;
            Path = Config.Get("GamePath", string.Empty, ConfigScope.Game, Key);
            Name = ProfilesLibrary.GetDisplayName(Key) ?? Key;
        }
    }

    [ObservableProperty]
    private ProfileConfig? m_selectedProfile;

    [ObservableProperty]
    private string m_statusText = "Select a game profile or click Add.";

    [ObservableProperty]
    private bool m_isBusy;

    public ObservableCollection<ProfileConfig> Profiles { get; set; } = new();

    public ProfileSelectViewModel()
    {
        Title = "FrostyEditor (AI-Friendly)";
        Width = Height = 520;

        Frosty.Sdk.Utils.Utils.BaseDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        ProfilesLibrary.Initialize();

        foreach (string profile in Config.GameProfiles)
        {
            ProfileConfig config = new(profile);
            if (File.Exists(config.Path))
            {
                Profiles.Add(config);
            }
            else
            {
                Config.RemoveGame(profile);
            }
        }

        // Auto-detect local PvZ: GW2 install when no profiles are configured yet (read-only).
        if (Profiles.Count == 0)
        {
            string[] candidates =
            {
                @"C:\Program Files (x86)\Steam\steamapps\common\PVZGW2\GW2.Main_Win64_Retail.exe",
                @"C:\Program Files\EA Games\PVZ Garden Warfare 2\GW2.Main_Win64_Retail.exe",
                @"C:\Program Files (x86)\Origin Games\PVZ Garden Warfare 2\GW2.Main_Win64_Retail.exe"
            };
            foreach (string exe in candidates)
            {
                if (File.Exists(exe))
                {
                    string key = Path.GetFileNameWithoutExtension(exe);
                    Config.AddGame(key, exe);
                    ProfileConfig cfg = new(key);
                    Profiles.Add(cfg);
                    SelectedProfile = cfg;
                    break;
                }
            }
        }
        else
        {
            SelectedProfile = Profiles.FirstOrDefault();
        }

        Config.Save(App.ConfigPath);
    }

    public static async Task<bool> SetupFrostySdk()
    {
        return await Task.Run(() =>
        {
            if (File.Exists(ProfilesLibrary.SdkPath) && !TypeLibrary.IsInitialized && !TypeLibrary.Initialize())
            {
                return false;
            }
            if (!ResourceManager.IsInitialized && !ResourceManager.Initialize())
            {
                return false;
            }
            if (!AssetManager.IsInitialized && !AssetManager.Initialize())
            {
                return false;
            }
            return true;
        });
    }

    [RelayCommand]
    private async Task AddProfile()
    {
        IReadOnlyList<IStorageFile>? files = await FileService.OpenFilesAsync(new FilePickerOpenOptions
        {
            Title = "Select Game Executable",
            AllowMultiple = false
        });

        if (files is null || files.Count == 0) return;

        foreach (IStorageFile file in files)
        {
            string key = Path.GetFileNameWithoutExtension(file.Name);
            Config.AddGame(key, file.Path.LocalPath);
            ProfileConfig cfg = new(key);
            Profiles.Add(cfg);
            SelectedProfile = cfg;
        }
        Config.Save(App.ConfigPath);
    }

    [RelayCommand]
    private async Task SelectProfile()
    {
        if (IsBusy || SelectedProfile is null || Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktopLifetime)
        {
            return;
        }

        IsBusy = true;
        StatusText = $"Loading {SelectedProfile.Name}...";
        try
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Frosty.Sdk.Utils.Utils.BaseDirectory = baseDir;
            FrostyLogger.Logger = App.Logger;

            if (!ProfilesLibrary.Initialize(SelectedProfile.Key))
            {
                throw new InvalidOperationException($"Failed to load profile '{SelectedProfile.Key}'.");
            }

            string? initFsKey = null;
            if (ProfilesLibrary.RequiresInitFsKey)
            {
                string keyPath = Path.Combine(baseDir, "Keys", "initFs.key");
                if (!File.Exists(keyPath))
                {
                    throw new FileNotFoundException($"Missing 16-byte initFs key file at {keyPath}.");
                }
                initFsKey = keyPath;
            }

            // Only prompt for a TypeSDK dump on games that actually require one (EBX v6+ or stripped names).
            bool needsSdk = (ProfilesLibrary.EbxVersion >= 6 || ProfilesLibrary.HasStrippedTypeNames) &&
                            !File.Exists(ProfilesLibrary.SdkPath);
            if (needsSdk)
            {
                if (!FileSystemManager.IsInitialized && !FileSystemManager.Initialize(Path.GetDirectoryName(SelectedProfile.Path) ?? string.Empty))
                {
                    throw new InvalidOperationException("Failed to initialize FileSystemManager.");
                }
                ViewWindow sdkUpdateWindow = ViewWindow.Create(out SdkUpdateViewModel vm);
                await sdkUpdateWindow.ShowDialog(desktopLifetime.MainWindow!);
                if (!vm.GeneratedSdk)
                {
                    IsBusy = false;
                    StatusText = "SDK generation canceled.";
                    return;
                }
            }

            string gameExe = SelectedProfile.Path;
            await Task.Run(() => App.Workspace.WithLock(() =>
            {
                App.Workspace.LoadGame(gameExe, baseDir, inInitFsKeyPath: initFsKey);
                return true;
            }));

            desktopLifetime.MainWindow = new MainWindow();
            desktopLifetime.MainWindow.Show();
            CloseWindow?.Invoke();
        }
        catch (Exception ex)
        {
            App.Logger.LogError(ex.Message);
            StatusText = $"Error: {ex.Message}";
            await FileService.ShowMessageAsync("FrostyEditor", $"Failed to load game:\n{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        CloseWindow?.Invoke();
    }
}
