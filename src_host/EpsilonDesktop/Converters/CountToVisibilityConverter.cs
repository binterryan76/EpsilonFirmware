using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace EpsilonDesktop.Converters;

/// <summary>
/// Converts a count, such as a collection's <c>Count</c>, to <see cref="Visibility.Visible"/> when it is above zero
/// and <see cref="Visibility.Collapsed"/> otherwise, so a section with nothing to show is hidden completely.
/// </summary>
public class CountToVisibilityConverter : IValueConverter
{
    /// <summary>
    /// Converts a count to a visibility.
    /// </summary>
    /// <param name="value">The count, an <see cref="int"/>.</param>
    /// <param name="targetType">The type of the binding target (<see cref="Visibility"/>).</param>
    /// <param name="parameter">Not used.</param>
    /// <param name="culture">Not used.</param>
    /// <returns><see cref="Visibility.Visible"/> if the count is above zero, otherwise
    /// <see cref="Visibility.Collapsed"/> (also for a value that isn't an <see cref="int"/>).</returns>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int count && count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Not supported: a visibility can't be turned back into a count.
    /// </summary>
    /// <param name="value">Not used.</param>
    /// <param name="targetType">Not used.</param>
    /// <param name="parameter">Not used.</param>
    /// <param name="culture">Not used.</param>
    /// <returns>Never returns.</returns>
    /// <exception cref="NotSupportedException">Always.</exception>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
