using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;

namespace EpsilonDesktop.Behaviors;

/// <summary>
/// An attached property that keeps a <see cref="ListView"/>'s <see cref="GridView"/> columns wide enough for their
/// contents. A column without a width sizes itself to its header and cells only when it is first shown, so a value
/// that grows later (a temperature reading arriving, "Not watched" becoming "Triggered") would be cut off. With
/// <c>behaviors:AutoSizeColumns.IsEnabled="True"</c>, every cell's content gets a gap of <see cref="CELL_GAP"/> on each
/// side, cells and headers are centered horizontally, and every column that had no width is sized to its contents, gaps included, again whenever rows are added or
/// removed or a row's property changes, at most once per dispatcher pass.
/// </summary>
public static class AutoSizeColumns
{
    /// <summary>
    /// The gap left around each cell's content, on every side, in device-independent pixels: the spacing between
    /// related controls, so neighbouring cells' contents are 10 apart.
    /// </summary>
    private const double CELL_GAP = 5;

    /// <summary>
    /// Keeps the list's columns sized to their contents while true.
    /// </summary>
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(AutoSizeColumns), new PropertyMetadata(false, OnIsEnabledChanged));

    /// <summary>
    /// The <see cref="ColumnSizer"/> watching a list, while <see cref="IsEnabledProperty"/> is true.
    /// </summary>
    private static readonly DependencyProperty SizerProperty = DependencyProperty.RegisterAttached(
        "Sizer", typeof(ColumnSizer), typeof(AutoSizeColumns), new PropertyMetadata(null));

    /// <summary>
    /// Gets whether a list keeps its columns sized to their contents.
    /// </summary>
    /// <param name="listView">The list.</param>
    /// <returns>True if it does.</returns>
    public static bool GetIsEnabled(ListView listView) => (bool)listView.GetValue(IsEnabledProperty);

    /// <summary>
    /// Sets whether a list keeps its columns sized to their contents.
    /// </summary>
    /// <param name="listView">The list.</param>
    /// <param name="value">True to keep them sized.</param>
    public static void SetIsEnabled(ListView listView, bool value) => listView.SetValue(IsEnabledProperty, value);

    /// <summary>
    /// Starts or stops watching a list when <see cref="IsEnabledProperty"/> changes.
    /// </summary>
    /// <param name="element">The list; anything else is ignored.</param>
    /// <param name="e">The change.</param>
    private static void OnIsEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not ListView listView)
            return;

        (listView.GetValue(SizerProperty) as ColumnSizer)?.Detach();
        listView.SetValue(SizerProperty, (bool)e.NewValue ? new ColumnSizer(listView) : null);
    }

    /// <summary>
    /// Watches one list's rows and sizes its columns again when they change.
    /// </summary>
    private sealed class ColumnSizer
    {
        /// <summary>
        /// The list.
        /// </summary>
        private readonly ListView listView;
        /// <summary>
        /// The rows whose <see cref="INotifyPropertyChanged.PropertyChanged"/> is watched.
        /// </summary>
        private readonly List<INotifyPropertyChanged> watchedRows = [];
        /// <summary>
        /// The columns that had no width of their own when first sized, so they size to their contents.
        /// </summary>
        private readonly HashSet<GridViewColumn> autoColumns = [];
        /// <summary>
        /// Columns already checked for a width of their own.
        /// </summary>
        private readonly HashSet<GridViewColumn> seenColumns = [];
        /// <summary>
        /// True while a resize is queued on the dispatcher.
        /// </summary>
        private bool resizeQueued;

        /// <summary>
        /// Starts watching a list: its rows being added or removed, and each row's properties.
        /// </summary>
        /// <param name="listView">The list.</param>
        public ColumnSizer(ListView listView)
        {
            this.listView = listView;
            listView.Loaded += OnLoaded;
            ((INotifyCollectionChanged)listView.Items).CollectionChanged += OnRowsChanged;
            WatchRows();
            QueueResize();
        }

        /// <summary>
        /// Stops watching the list.
        /// </summary>
        public void Detach()
        {
            listView.Loaded -= OnLoaded;
            ((INotifyCollectionChanged)listView.Items).CollectionChanged -= OnRowsChanged;
            UnwatchRows();
        }

        /// <summary>
        /// Puts the gap around the cells before the list is first drawn. Its view is only set once the list's XAML has
        /// been read, after this sizer is made.
        /// </summary>
        /// <param name="sender">The list.</param>
        /// <param name="e">The event's data.</param>
        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            AddGaps();
            // The headers are made when the list is first laid out, after this.
            QueueResize();
        }

        /// <summary>
        /// Puts a gap of <see cref="CELL_GAP"/> around the content of each column's cells the first time the column is
        /// seen, by showing its cells through a template with that margin: a column bound with
        /// <see cref="GridViewColumn.DisplayMemberBinding"/> gets a text block bound the same way, and one with a
        /// <see cref="GridViewColumn.CellTemplate"/> shows that template inside the margin. Also notes which columns
        /// had no width of their own, so they are sized to their contents. The cells' contents are centered
        /// horizontally.
        /// </summary>
        private void AddGaps()
        {
            if (listView.View is not GridView gridView)
                return;

            foreach (GridViewColumn column in gridView.Columns)
            {
                if (!seenColumns.Add(column))
                    continue;
                if (double.IsNaN(column.Width))
                    autoColumns.Add(column);

                FrameworkElementFactory cell;
                if (column.DisplayMemberBinding is BindingBase binding)
                {
                    cell = new FrameworkElementFactory(typeof(TextBlock));
                    cell.SetBinding(TextBlock.TextProperty, binding);
                    cell.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Center);
                    // A column's DisplayMemberBinding wins over its CellTemplate, so it must go.
                    column.DisplayMemberBinding = null;
                }
                else
                {
                    cell = new FrameworkElementFactory(typeof(ContentPresenter));
                    cell.SetBinding(ContentPresenter.ContentProperty, new Binding());
                    cell.SetValue(ContentPresenter.ContentTemplateProperty, column.CellTemplate);
                    cell.SetValue(ContentPresenter.ContentTemplateSelectorProperty, column.CellTemplateSelector);
                    column.CellTemplateSelector = null;
                }
                cell.SetValue(FrameworkElement.MarginProperty, new Thickness(CELL_GAP));
                cell.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
                cell.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                column.CellTemplate = new DataTemplate { VisualTree = cell };
            }
        }

        /// <summary>
        /// Watches the rows again and queues a resize when rows are added, removed or replaced.
        /// </summary>
        /// <param name="sender">The list's items.</param>
        /// <param name="e">The change.</param>
        private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            WatchRows();
            QueueResize();
        }

        /// <summary>
        /// Watches every current row's properties (the lists are short, so all are watched again on each change).
        /// </summary>
        private void WatchRows()
        {
            UnwatchRows();
            foreach (object item in listView.Items)
                if (item is INotifyPropertyChanged row)
                {
                    row.PropertyChanged += OnRowPropertyChanged;
                    watchedRows.Add(row);
                }
        }

        /// <summary>
        /// Stops watching every row.
        /// </summary>
        private void UnwatchRows()
        {
            foreach (INotifyPropertyChanged row in watchedRows)
                row.PropertyChanged -= OnRowPropertyChanged;
            watchedRows.Clear();
        }

        /// <summary>
        /// Queues a resize when a row's property changes.
        /// </summary>
        /// <param name="sender">The row.</param>
        /// <param name="e">The change.</param>
        private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e) => QueueResize();

        /// <summary>
        /// Queues one resize after the bindings have updated, unless one is queued already.
        /// </summary>
        private void QueueResize()
        {
            if (resizeQueued)
                return;
            resizeQueued = true;
            listView.Dispatcher.BeginInvoke(DispatcherPriority.Background, Resize);
        }

        /// <summary>
        /// Sizes every column that had no width of its own to its header and cells, gaps included: setting a width and
        /// then none again makes the column measure its contents afresh.
        /// </summary>
        private void Resize()
        {
            resizeQueued = false;
            AddGaps();
            CenterHeaders(listView);
            if (listView.View is not GridView gridView)
                return;

            foreach (GridViewColumn column in gridView.Columns)
            {
                if (!autoColumns.Contains(column))
                    continue;

                column.Width = column.ActualWidth;
                column.Width = double.NaN;
            }
        }

        /// <summary>
        /// Centers the text of every column header in the list. Only each header's own
        /// <see cref="Control.HorizontalContentAlignment"/> is set, so the theme's header style (which a replacement
        /// style can't be based on, since the theme doesn't expose it by type) still applies. The headers only exist
        /// once the list is laid out, so this runs with each resize.
        /// </summary>
        /// <param name="element">The list, or an element inside it.</param>
        private static void CenterHeaders(DependencyObject element)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(element, i);
                if (child is GridViewColumnHeader { Column: not null } header)
                    header.HorizontalContentAlignment = HorizontalAlignment.Center;
                else
                    CenterHeaders(child);
            }
        }
    }
}
