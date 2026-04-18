using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Data;
using PathwayDevTool.Models;
using PathwayDevTool.ViewModels;

namespace PathwayDevTool.Views
{
    /// <summary>
    /// Interaction logic for MainView.xaml
    /// </summary>
    public partial class MainView : System.Windows.Controls.UserControl
    {
        public MainView()
        {
            InitializeComponent();
        }
        private void RunningServices_Filter(object sender, FilterEventArgs e)
        {
            if (e.Item is Microservice svc)
            {
                e.Accepted = svc.IsRunning;
            }
        }

        private void StoppedServices_Filter(object sender, FilterEventArgs e)
        {
            if (e.Item is Microservice svc)
            {
                e.Accepted = !svc.IsRunning;
            }
        }

        private void DataGrid_Sorting(object sender, DataGridSortingEventArgs e)
        {
            e.Handled = true;
            var dataGrid = sender as DataGrid;
            var viewModel = DataContext as MainViewModel;
            if (dataGrid == null || viewModel == null) return;

            if (e.Column.Header?.ToString() == "Service")
            {
                var direction = e.Column.SortDirection == ListSortDirection.Ascending
                    ? ListSortDirection.Descending
                    : ListSortDirection.Ascending;

                e.Column.SortDirection = direction;

                if (ReferenceEquals(dataGrid.ItemsSource, viewModel.StoppedServicesView))
                {
                    viewModel.SortStoppedServices(direction);
                }
                else
                {
                    viewModel.SortRunningServices(direction);
                }
            }
        }
    }
}
