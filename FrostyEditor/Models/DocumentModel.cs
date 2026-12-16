using System.Windows.Input;

namespace FrostyEditor.Models;

public class DocumentModel
{
    public string? Key { get; set; }
    public string? Header { get; set; }
    public object? Content { get; set; }
    public bool CanClose { get; set; } = true;
    public ICommand? CloseCommand { get; set; }
}
