using System.Windows;
using System.Windows.Controls;

namespace EpsilonDesktop;

internal static class Helpers
{
    /// <summary>
    /// The theme's resource for the least height of a text box, a single line one's height.
    /// </summary>
    private const string TEXT_BOX_MIN_HEIGHT_KEY = "TextControlThemeMinHeight";
    /// <summary>
    /// The least height of a text box if the theme doesn't say, in device-independent pixels (the Fluent theme's).
    /// </summary>
    private const double DEFAULT_TEXT_BOX_MIN_HEIGHT = 32;

    public static void DisplayErrorMessage(string message, string title)
    {
        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    /// <summary>
    /// Runs an action on the UI thread: directly if already on it, otherwise queued with <c>BeginInvoke</c>.
    /// Used by trigger effects, which run on the engine's trigger thread. <c>BeginInvoke</c> (not <c>Invoke</c>) so the
    /// trigger thread never waits on the UI thread, which may itself be waiting on the engine (for example a script
    /// blocking in <see cref="EpsilonCore.Engine.EpsilonEngine.SendImmediate"/>).
    /// </summary>
    /// <param name="action">The action to run.</param>
    public static void RunOnUiThread(Action action)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(action);
        else
            action();
    }

    /// <summary>
    /// Makes every button in a window at least as tall as a single line text box, by adding an implicit button style
    /// to its resources that is based on the theme's. Call after <c>InitializeComponent</c>: the theme
    /// (<see cref="Window.ThemeMode"/>) is applied to the window's resources there, so its button style can only be
    /// found from then on, which a <c>StaticResource</c> in App.xaml can't do.
    /// </summary>
    /// <param name="window">The window.</param>
    public static void SetButtonMinHeight(Window window)
    {
        double minHeight = window.TryFindResource(TEXT_BOX_MIN_HEIGHT_KEY) is double height ? height : DEFAULT_TEXT_BOX_MIN_HEIGHT;
        Style style = new(typeof(Button), window.TryFindResource(typeof(Button)) as Style);
        style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, minHeight));
        window.Resources[typeof(Button)] = style;
    }
}
