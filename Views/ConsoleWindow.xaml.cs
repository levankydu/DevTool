using PathwayDevTool.Models;
using System.Windows;

namespace PathwayDevTool.Views
{
    public partial class ConsoleWindow : Window
    {
        public bool IsClosed { get; private set; }

        public ConsoleWindow(Microservice service)
        {
            InitializeComponent();
            DataContext = service;
            Closed += (s, e) => IsClosed = true;
        }

        // Called after content is rendered — scroll to end so latest log is visible
        protected override void OnContentRendered(EventArgs e)
        {
            base.OnContentRendered(e);
            ScrollToEnd();
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is Microservice svc)
                svc.ConsoleOutput = "";
        }

        public void ScrollToEnd()
        {
            LogTextBox.ScrollToEnd();
        }
    }
}
