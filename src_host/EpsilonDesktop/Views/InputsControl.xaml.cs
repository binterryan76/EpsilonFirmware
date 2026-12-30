using System.Windows.Controls;

namespace EpsilonDesktop.Views;

/// <summary>
/// Interaction logic for InputsControl.xaml: a scrollable list of input devices, each with its key, name, current
/// state and, for a digital input the board doesn't watch yet, a "Watch" button. The machine tab shows its endstops
/// and Z probes in one and its other inputs in another. The DataContext is a <see cref="ViewModels.InputsViewModel"/>
/// supplied by the parent control.
/// </summary>
public partial class InputsControl : UserControl
{
    /// <summary>
    /// Creates the control.
    /// </summary>
    public InputsControl()
    {
        InitializeComponent();
    }
}
