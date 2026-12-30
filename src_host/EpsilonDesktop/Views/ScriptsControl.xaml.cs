using System.Windows.Controls;

namespace EpsilonDesktop.Views;

/// <summary>
/// Interaction logic for ScriptsControl.xaml: the machine's registered scripts and G-code macros, each with its kind
/// and a "Run" button (which asks for the script's parameters in a <see cref="RunScriptWindow"/> if it has any), and a
/// button below that registers another from a file. The DataContext is a <see cref="ViewModels.ScriptsViewModel"/> supplied by the parent control.
/// </summary>
public partial class ScriptsControl : UserControl
{
    /// <summary>
    /// Creates the control.
    /// </summary>
    public ScriptsControl()
    {
        InitializeComponent();
    }
}
