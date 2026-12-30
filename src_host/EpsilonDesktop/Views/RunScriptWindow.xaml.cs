using EpsilonDesktop.ViewModels;
using System.Windows;

namespace EpsilonDesktop.Views;

/// <summary>
/// Interaction logic for RunScriptWindow.xaml: a dialog that asks for a value for each of a script's parameters
/// before it is called. Run closes it with <see cref="Window.DialogResult"/> true once the values are valid (the
/// arguments are then in <see cref="RunScriptViewModel.ReadArguments"/>), and otherwise shows why; Cancel or Escape
/// closes it with false.
/// </summary>
public partial class RunScriptWindow : Window
{
    /// <summary>
    /// Creates the dialog.
    /// </summary>
    /// <param name="viewModel">The script and its parameters.</param>
    public RunScriptWindow(RunScriptViewModel viewModel)
    {
        InitializeComponent();
        Helpers.SetButtonMinHeight(this);
        DataContext = viewModel;
    }

    /// <summary>
    /// Closes the dialog if the values entered are valid, and otherwise leaves it open showing why.
    /// </summary>
    /// <param name="sender">The Run button.</param>
    /// <param name="e">The event's data.</param>
    private void ButtonRun_Click(object sender, RoutedEventArgs e)
    {
        if (((RunScriptViewModel)DataContext).TryReadArguments())
            DialogResult = true;
    }
}
