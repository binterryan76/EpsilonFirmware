using System.Windows.Controls;

namespace EpsilonDesktop.Views;

/// <summary>
/// Interaction logic for TriggersControl.xaml: the machine's triggers, each with its name and what fires it (an event or
/// a timer, with its mode). The DataContext is a <see cref="ViewModels.TriggersViewModel"/> supplied by the parent
/// control.
/// </summary>
public partial class TriggersControl : UserControl
{
    /// <summary>
    /// Creates the control.
    /// </summary>
    public TriggersControl()
    {
        InitializeComponent();
    }
}
