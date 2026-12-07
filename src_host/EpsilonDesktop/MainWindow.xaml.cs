using EpsilonDesktop.ViewModels;
using System.ComponentModel;
using System.Windows;

namespace EpsilonDesktop;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainViewModel();
    }

    private MainViewModel GetViewModel()
    {
        return (MainViewModel)DataContext;
    }

    private async void MainWindow_Load(object sender, EventArgs e)
    {
        await GetViewModel().OnLoad();
    }

    /// <summary>
    /// Asks for confirmation if a machine is running commands or heating, then shuts every machine down safely.
    /// </summary>
    /// <param name="sender">The window.</param>
    /// <param name="e">Set <see cref="CancelEventArgs.Cancel"/> to keep the window open.</param>
    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        MainViewModel viewModel = GetViewModel();
        string? warning = viewModel.GetShutdownWarning();
        if (warning is not null)
        {
            MessageBoxResult answer = MessageBox.Show(
                $"{warning}.{Environment.NewLine}{Environment.NewLine}Closing will stop every machine (emergency stop) and disconnect the boards. Close anyway?",
                "Machines are busy",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        viewModel.Shutdown();
    }
}