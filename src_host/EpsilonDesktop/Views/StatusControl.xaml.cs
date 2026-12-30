using System.Windows.Controls;

namespace EpsilonDesktop.Views;

/// <summary>
/// Interaction logic for StatusControl.xaml: the machine's status and remaining run time, Pause and Resume buttons,
/// the current speed factor with a box and button to set it, and the extrusion factor (a disabled placeholder until the
/// core has one). The DataContext is a <see cref="ViewModels.StatusViewModel"/> supplied by the parent control.
/// </summary>
public partial class StatusControl : UserControl
{
    /// <summary>
    /// Creates the control.
    /// </summary>
    public StatusControl()
    {
        InitializeComponent();
    }
}
