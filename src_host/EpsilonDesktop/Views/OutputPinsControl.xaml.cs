using System.Windows.Controls;

namespace EpsilonDesktop.Views;

/// <summary>
/// Interaction logic for OutputPinsControl.xaml: a scrollable list of the machine's live adjustable output pins, each
/// with its name, "Low" and "High" buttons, and a box and "Set Value" button to set it to a percentage.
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
