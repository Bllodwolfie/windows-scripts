using System.Windows;
using System.Windows.Controls;

namespace ScriptSuite;

/// <summary>A task hosted in the main window. The shell owns tab lifetime.</summary>
public class WorkspacePage : UserControl
{
    internal event Action? CloseRequested;
    internal virtual bool CanClose => true;
    internal virtual void FlushEdits() { }

    protected void Close()
    {
        if (CanClose) CloseRequested?.Invoke();
    }

    protected void ClosePage_Click(object sender, RoutedEventArgs e) => Close();
}
