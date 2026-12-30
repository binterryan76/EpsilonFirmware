using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;

namespace EpsilonDesktop.Views
{
    /// <summary>
    /// Interaction logic for MachineControl.xaml
    /// </summary>
    public partial class MachineControl : UserControl
    {
        public MachineControl()
        {
            InitializeComponent();
        }

        /// <summary>
        /// Scrolls the sections with the mouse wheel wherever the pointer is. The tables inside are as tall as their
        /// rows, so they never scroll up and down, but their own scroll viewers would still take the wheel and stop it
        /// reaching this one.
        /// </summary>
        /// <param name="sender">The sections' scroll viewer.</param>
        /// <param name="e">The wheel turn; marked handled.</param>
        private void SectionsScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            ScrollViewer scrollViewer = (ScrollViewer)sender;
            scrollViewer.ScrollToVerticalOffset(scrollViewer.VerticalOffset - e.Delta);
            e.Handled = true;
        }
    }
}
