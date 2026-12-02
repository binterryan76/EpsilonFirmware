using System.Windows;

namespace EpsilonDesktop;

internal static class Helpers
{
    public static void DisplayErrorMessage(string message, string title)
    {
        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    /// <summary>
    /// Runs an action on the UI thread: directly if already on it, otherwise queued with <c>BeginInvoke</c>.
    /// Used by trigger effects, which run on the engine's trigger thread. <c>BeginInvoke</c> (not <c>Invoke</c>) so the
    /// trigger thread never waits on the UI thread, which may itself be waiting on the engine (for example a startup
    /// script calling <see cref="EpsilonCore.Engine.EpsilonEngine.CompleteAllCommands"/>).
    /// </summary>
    /// <param name="action">The action to run.</param>
    public static void RunOnUiThread(Action action)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(action);
        else
            action();
    }
}
