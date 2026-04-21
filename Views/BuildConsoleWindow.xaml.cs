using System.Collections.ObjectModel;
using System.Text;
using System.Windows;

namespace PathwayDevTool.Views
{
    public partial class BuildConsoleWindow : Window
    {
        private readonly StringBuilder _outputBuffer = new();
        private readonly System.Windows.Threading.DispatcherTimer _updateTimer;
        private readonly object _lockObject = new();
        private bool _hasNewOutput = false;
        private const int MaxLines = 500; // Reduced for better performance

        public ObservableCollection<string> LogLines { get; } = new();

        public BuildConsoleWindow(string projectName, string initialOutput)
        {
            InitializeComponent();
            Title = $"Build Console - {projectName}";
            
            // Set DataContext for binding
            DataContext = this;
            
            // Add initial output
            if (!string.IsNullOrEmpty(initialOutput))
            {
                AddInitialOutput(initialOutput);
            }

            // Update UI every 500ms for optimal performance
            _updateTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _updateTimer.Tick += UpdateUI;
            _updateTimer.Start();
        }

        private void AddInitialOutput(string output)
        {
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines.Take(MaxLines))
            {
                LogLines.Add(line);
            }
        }

        private void UpdateUI(object? sender, EventArgs e)
        {
            if (!_hasNewOutput) return;

            lock (_lockObject)
            {
                if (_outputBuffer.Length > 0)
                {
                    var newText = _outputBuffer.ToString();
                    _outputBuffer.Clear();
                    
                    // Process new lines
                    var lines = newText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    foreach (var line in lines)
                    {
                        LogLines.Add(line);
                        
                        // Keep only last MaxLines for performance
                        if (LogLines.Count > MaxLines)
                        {
                            LogLines.RemoveAt(0);
                        }
                    }
                    
                    // Auto scroll to bottom
                    ScrollToEnd();
                }
                _hasNewOutput = false;
            }
        }

        protected override void OnContentRendered(EventArgs e)
        {
            base.OnContentRendered(e);
            ScrollToEnd();
        }

        protected override void OnClosed(EventArgs e)
        {
            _updateTimer?.Stop();
            base.OnClosed(e);
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            LogLines.Clear();
            lock (_lockObject)
            {
                _outputBuffer.Clear();
                _hasNewOutput = false;
            }
        }

        public void SetOutput(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            lock (_lockObject)
            {
                _outputBuffer.Clear();
                _outputBuffer.Append(text);
                _hasNewOutput = true;
            }
        }

        public void AppendOutput(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            lock (_lockObject)
            {
                _outputBuffer.Append(text);
                _hasNewOutput = true;
            }
        }

        private void ScrollToEnd()
        {
            try
            {
                if (LogListBox.Items.Count > 0)
                {
                    LogListBox.ScrollIntoView(LogListBox.Items[LogListBox.Items.Count - 1]);
                }
            }
            catch
            {
                // Ignore scroll errors
            }
        }
    }
}
