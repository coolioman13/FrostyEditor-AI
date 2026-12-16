using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Frosty.Ai.Core.Rpc;
using Frosty.Ai.Core.Workspace;
using Frosty.Sdk;
using FrostyEditor.Utils;
using FrostyEditor.ViewModels;
using FrostyEditor.Windows;

namespace FrostyEditor;

public partial class App : Application
{
    public static string ConfigPath = Path.Combine(AppContext.BaseDirectory, "editor_config.json");

    public static LoggerViewModel Logger { get; } = new();
    public static ModWorkspace Workspace { get; private set; } = null!;
    public static AiToolDispatcher Dispatcher { get; private set; } = null!;
    public static LocalAiBridgeServer AiBridge { get; private set; } = null!;
    public static MainViewModel? MainViewModel { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Config.Load(ConfigPath);

        FrostyLogger.Logger = Logger;
        Workspace = new ModWorkspace((lvl, msg) => Logger.Log(lvl, msg));
        Dispatcher = new AiToolDispatcher(Workspace);
        AiBridge = new LocalAiBridgeServer(Dispatcher);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownRequested += (_, _) => AiBridge.Stop();

            string? gameArg = null;
            string? projectArg = null;
            string? baseDirArg = null;
            int? bridgePort = null;
            string? bridgeToken = null;

            string[] args = desktop.Args ?? Array.Empty<string>();
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--game" when i + 1 < args.Length:
                        gameArg = args[++i];
                        break;
                    case "--project" when i + 1 < args.Length:
                        projectArg = args[++i];
                        break;
                    case "--base-dir" when i + 1 < args.Length:
                        baseDirArg = args[++i];
                        break;
                    case "--ai-bridge":
                        if (i + 1 < args.Length && int.TryParse(args[i + 1], out int p))
                        {
                            bridgePort = p;
                            i++;
                        }
                        else
                        {
                            bridgePort = 17842;
                        }
                        break;
                    case "--ai-token" when i + 1 < args.Length:
                        bridgeToken = args[++i];
                        break;
                }
            }

            if (bridgePort.HasValue)
            {
                try
                {
                    AiBridge.Start(bridgePort.Value, bridgeToken);
                    Logger.LogInfo($"AI Bridge listening on {AiBridge.BaseUrl} (header X-Frosty-Token).");
                }
                catch (Exception ex)
                {
                    Logger.LogError($"Failed to start AI Bridge: {ex.Message}");
                }
            }

            if (!string.IsNullOrEmpty(gameArg))
            {
                MainWindow mainWindow = new();
                desktop.MainWindow = mainWindow;
                _ = Task.Run(() =>
                {
                    try
                    {
                        Workspace.WithLock(() =>
                        {
                            Workspace.LoadGame(gameArg, baseDirArg);
                            if (!string.IsNullOrEmpty(projectArg))
                            {
                                Workspace.OpenProject(projectArg);
                            }
                            return true;
                        });
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError($"Failed to load game '{gameArg}': {ex.Message}");
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            MainViewModel?.RefreshStatus());
                    }
                });
            }
            else
            {
                desktop.MainWindow = ViewWindow.Create<ProfileSelectViewModel>();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
