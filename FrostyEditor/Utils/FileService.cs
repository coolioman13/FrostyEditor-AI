using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using MsBox.Avalonia;
using MsBox.Avalonia.Enums;

namespace FrostyEditor.Utils;

public static class FileService
{
    public static Window? MainWindow =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    public static async Task<IReadOnlyList<IStorageFile>?> OpenFilesAsync(FilePickerOpenOptions inOptions)
    {
        Window? topLevel = MainWindow;
        if (topLevel is null) return null;
        return await topLevel.StorageProvider.OpenFilePickerAsync(inOptions);
    }

    public static async Task<IStorageFolder?> OpenFolderAsync(string title)
    {
        Window? topLevel = MainWindow;
        if (topLevel is null) return null;
        IReadOnlyList<IStorageFolder> folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });
        return folders.FirstOrDefault();
    }

    public static async Task<IStorageFile?> SaveFilePickerAsync(FilePickerSaveOptions inOptions)
    {
        Window? topLevel = MainWindow;
        if (topLevel is null) return null;
        return await topLevel.StorageProvider.SaveFilePickerAsync(inOptions);
    }

    public static async Task CopyToClipboardAsync(string text)
    {
        Window? topLevel = MainWindow;
        if (topLevel?.Clipboard is not null)
        {
            await topLevel.Clipboard.SetTextAsync(text);
        }
    }

    public static async Task ShowMessageAsync(string title, string message)
    {
        Window? owner = MainWindow;
        var box = MessageBoxManager.GetMessageBoxStandard(title, message, ButtonEnum.Ok);
        if (owner is not null)
        {
            await box.ShowWindowDialogAsync(owner);
        }
        else
        {
            await box.ShowAsync();
        }
    }

    public static async Task<string?> PromptTextAsync(string title, string label, string initialValue = "")
    {
        Window? owner = MainWindow;
        if (owner is null) return null;

        string? result = null;
        TextBox input = new() { Text = initialValue, MinWidth = 380 };
        Button okBtn = new() { Content = "OK", IsDefault = true, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        Button cancelBtn = new() { Content = "Cancel", IsCancel = true, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };

        Window dlg = new()
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = label },
                    input,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelBtn, okBtn }
                    }
                }
            }
        };

        okBtn.Click += (_, _) => { result = input.Text ?? string.Empty; dlg.Close(); };
        cancelBtn.Click += (_, _) => { result = null; dlg.Close(); };
        await dlg.ShowDialog(owner);
        return result;
    }
}
