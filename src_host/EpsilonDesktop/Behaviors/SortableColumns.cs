using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace EpsilonDesktop.Behaviors;

/// <summary>
/// Attached properties that sort a <see cref="ListView"/>'s rows when one of its <see cref="GridView"/> column headers
/// is clicked. Give each column that can sort its rows <c>behaviors:SortableColumns.SortBy="PropertyName"</c> (the row
/// property it sorts by) and the list <c>behaviors:SortableColumns.IsEnabled="True"</c>. Clicking a header sorts by its
/// column ascending, again descending, and a third time back to the rows' own order; the sorted column's header shows
/// <see cref="Constants.SORT_ASCENDING"/> or <see cref="Constants.SORT_DESCENDING"/> after its text. The sort is on the
/// list's view (<see cref="ItemsControl.Items"/>), so it holds while the view model replaces its rows and the view
/// model knows nothing of it. Headers must be strings.
/// </summary>
public static class SortableColumns
{
    /// <summary>
    /// Sorts the list's rows when a column header with a <see cref="SortByProperty"/> is clicked, while true.
    /// </summary>
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(SortableColumns), new PropertyMetadata(false, OnIsEnabledChanged));

    /// <summary>
    /// The name of the row property a column sorts by, or null if clicking its header does nothing.
    /// </summary>
    public static readonly DependencyProperty SortByProperty = DependencyProperty.RegisterAttached(
        "SortBy", typeof(string), typeof(SortableColumns), new PropertyMetadata(null));

    /// <summary>
    /// A column's header text without a sort arrow, recorded the first time an arrow is added to it.
    /// </summary>
    private static readonly DependencyProperty PlainHeaderProperty = DependencyProperty.RegisterAttached(
        "PlainHeader", typeof(string), typeof(SortableColumns), new PropertyMetadata(null));

    /// <summary>
    /// Gets whether a list sorts its rows when a column header is clicked.
    /// </summary>
    /// <param name="listView">The list.</param>
    /// <returns>True if it does.</returns>
    public static bool GetIsEnabled(ListView listView) => (bool)listView.GetValue(IsEnabledProperty);

    /// <summary>
    /// Sets whether a list sorts its rows when a column header is clicked.
    /// </summary>
    /// <param name="listView">The list.</param>
    /// <param name="value">True to sort them.</param>
    public static void SetIsEnabled(ListView listView, bool value) => listView.SetValue(IsEnabledProperty, value);

    /// <summary>
    /// Gets the name of the row property a column sorts by.
    /// </summary>
    /// <param name="column">The column.</param>
    /// <returns>The property's name, or null if the column doesn't sort.</returns>
    public static string? GetSortBy(GridViewColumn column) => (string?)column.GetValue(SortByProperty);

    /// <summary>
    /// Sets the name of the row property a column sorts by.
    /// </summary>
    /// <param name="column">The column.</param>
    /// <param name="value">The property's name, or null if the column doesn't sort.</param>
    public static void SetSortBy(GridViewColumn column, string? value) => column.SetValue(SortByProperty, value);

    /// <summary>
    /// Starts or stops handling header clicks when <see cref="IsEnabledProperty"/> changes.
    /// </summary>
    /// <param name="element">The list; anything else is ignored.</param>
    /// <param name="e">The change.</param>
    private static void OnIsEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not ListView listView)
            return;

        // A header is a button, and its click bubbles up to the list.
        if ((bool)e.NewValue)
            listView.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnHeaderClicked));
        else
            listView.RemoveHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnHeaderClicked));
    }

    /// <summary>
    /// Sorts by the clicked header's column: ascending if it wasn't the sorted column, then descending, then unsorted.
    /// </summary>
    /// <param name="sender">The list.</param>
    /// <param name="e">The click; ignored unless it came from a header of a column with a <see cref="SortByProperty"/>.</param>
    private static void OnHeaderClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not ListView { View: GridView gridView } listView ||
            e.OriginalSource is not GridViewColumnHeader { Column: { } column } ||
            GetSortBy(column) is not { } property)
            return;

        SortDescriptionCollection sorts = listView.Items.SortDescriptions;
        ListSortDirection? direction = sorts.Count == 1 && sorts[0].PropertyName == property
            ? sorts[0].Direction == ListSortDirection.Ascending ? ListSortDirection.Descending : null
            : ListSortDirection.Ascending;

        sorts.Clear();
        if (direction is { } newDirection)
            sorts.Add(new SortDescription(property, newDirection));

        foreach (GridViewColumn each in gridView.Columns)
            ShowArrow(each, each == column ? direction : null);
    }

    /// <summary>
    /// Shows a sort arrow after a column's header text, or removes it, then sizes the column again to fit its header.
    /// </summary>
    /// <param name="column">The column; one whose header isn't a string is left alone.</param>
    /// <param name="direction">The direction its rows are sorted in, or null if they aren't sorted by it.</param>
    private static void ShowArrow(GridViewColumn column, ListSortDirection? direction)
    {
        if (column.GetValue(PlainHeaderProperty) is not string plain)
        {
            if (column.Header is not string header)
                return;

            plain = header;
            column.SetValue(PlainHeaderProperty, plain);
        }

        column.Header = direction switch
        {
            ListSortDirection.Ascending => $"{plain} {Constants.SORT_ASCENDING}",
            ListSortDirection.Descending => $"{plain} {Constants.SORT_DESCENDING}",
            _ => plain,
        };

        // A column without a width sizes itself only when first shown; setting its width then clearing it measures it
        // again, so the header's arrow fits.
        if (double.IsNaN(column.Width))
        {
            column.Width = column.ActualWidth;
            column.Width = double.NaN;
        }
    }
}
