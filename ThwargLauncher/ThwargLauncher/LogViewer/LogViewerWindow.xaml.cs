using System.Windows;

namespace ThwargLauncher
{
    public partial class LogViewerWindow : Window
    {
        internal LogViewerWindow(LogViewerViewModel viewModel)
        {
            InitializeComponent();
            AppSettings.WpfWindowPlacementSetting.Persist(this);
            PromptAtStartup.DataContext = Properties.Settings.Default;
            DataContext = viewModel.LogEntries;
        }

        private void ChangeReminder(object sender, RoutedEventArgs args)
        {
            LogCleanupWindow.SetReminder(this, PromptAtStartup.IsChecked == true);
        }

        private async void PurgeLogs(object sender, RoutedEventArgs args)
        {
            PurgeLogsButton.IsEnabled = false;
            CleanupStatus.Text = "Checking for old logs…";
            CleanupStatus.Visibility = Visibility.Visible;
            try { CleanupStatus.Text = await LogCleanupWindow.OfferAsync(this, manual: true); }
            finally { PurgeLogsButton.IsEnabled = true; }
        }
    }
}
