using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using EpsilonDesktop.ViewModels;

namespace EpsilonDesktop.Views;

/// <summary>
/// Interaction logic for CurrentPositionControl.xaml.
/// The DataContext is a <see cref="ViewModels.CurrentPositionViewModel"/> supplied by the parent control.
/// </summary>
public partial class CurrentPositionControl : UserControl
{
    /// <summary>
    /// Creates the control.
    /// </summary>
    public CurrentPositionControl()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Gives the position list an item container style that greys out an inactive axis's row. It is based on the
    /// theme's <see cref="ListViewItem"/> style, looked up now that the list is in the window (a StaticResource in
    /// the XAML can't find the window's theme resources while the control loads), so the rows keep the theme's look.
    /// </summary>
    /// <param name="sender">The position list.</param>
    /// <param name="e">The event's arguments.</param>
    private void OnPositionListLoaded(object sender, RoutedEventArgs e)
    {
        if (PositionList.ItemContainerStyle != null)
            return;

        Style style = new(typeof(ListViewItem), PositionList.TryFindResource(typeof(ListViewItem)) as Style);
        DataTrigger inactive = new()
        {
            Binding = new Binding(nameof(CurrentPositionViewModel.AxisPositionData.IsActive)),
            Value = false,
        };
        inactive.Setters.Add(new Setter(OpacityProperty, 0.5));
        style.Triggers.Add(inactive);
        PositionList.ItemContainerStyle = style;
    }
}
