using System.Windows.Controls;

namespace EpsilonDesktop.Views;

/// <summary>
/// Interaction logic for OutputPinsControl.xaml: a scrollable list of the machine's live adjustable output devices, each
/// with its name, the value it was last set to, "Off" and "On" buttons, and a box and "Set Value" button to set it to a
/// percentage.
/// The DataContext is a <see cref="ViewModels.OutputPinsViewModel"/> supplied by the parent control.
/// </summary>
public partial class OutputPinsControl : UserControl
{
    /// <summary>
    /// Creates the control.
    /// </summary>
    public OutputPinsControl()
    {
        InitializeComponent();
    }
}
