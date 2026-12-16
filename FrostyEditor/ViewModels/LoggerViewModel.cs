using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Frosty.Sdk.Interfaces;

namespace FrostyEditor.ViewModels;

public partial class LoggerViewModel : ViewModelBase, ILogger
{
    private const int c_maxChars = 64000;
    private readonly StringBuilder m_buffer = new();
    private readonly object m_lock = new();

    [ObservableProperty]
    private string? m_text = string.Empty;

    public void Log(string level, string message)
    {
        string snapshot;
        lock (m_lock)
        {
            m_buffer.Append('[').Append(level).Append("] ").AppendLine(message);
            if (m_buffer.Length > c_maxChars)
            {
                m_buffer.Remove(0, m_buffer.Length - c_maxChars / 2);
            }
            snapshot = m_buffer.ToString();
        }
        Dispatcher.UIThread.Post(() => Text = snapshot);
    }

    public void LogInfo(string message) => Log("INFO", message);
    public void LogWarning(string message) => Log("WARN", message);
    public void LogError(string message) => Log("ERROR", message);
    public void LogProgress(double progress) { }
}
