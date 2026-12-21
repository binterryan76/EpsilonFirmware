using System.Windows.Controls;

namespace EpsilonDesktop.Views;

/// <summary>
/// Interaction logic for HeatersControl.xaml: a scrollable list of the machine's heaters, each with its temperature
/// and target ("216 -> 213" or "102 -> OFF"), set point and power, a box to set a new target and a button to turn it off.
/// The DataContext is a <see cref="ViewModels.HeatersViewModel"/> supplied by the parent control.
/// </summary>
public partial class HeatersControl : UserControl
{
    /// <summary>
    /// Creates the control.
    /// </summary>
    public HeatersControl()
    {
        InitializeComponent();
    }
}
