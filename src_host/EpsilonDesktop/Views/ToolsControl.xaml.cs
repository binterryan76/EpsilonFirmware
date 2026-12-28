using System.Windows.Controls;

namespace EpsilonDesktop.Views;

/// <summary>
/// Interaction logic for ToolsControl.xaml: the machine's active tool, a button per tool that changes to it through the
/// tool change script, and a "None" button that puts the tool away. The DataContext is a
/// <see cref="ViewModels.ToolsViewModel"/> supplied by the parent control.
/// </summary>
public partial class ToolsControl : UserControl
{
    /// <summary>
    /// Creates the control.
    /// </summary>
    public ToolsControl()
    {
        InitializeComponent();
    }
}
