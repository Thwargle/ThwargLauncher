using System;
using System.Threading.Tasks;
using System.Windows;
using ThwargLauncher.Properties;

namespace ThwargLauncher
{
    public partial class LogCleanupWindow : Window
    {
        private static bool _busy;

        internal LogCleanupWindow(LogCleanup batch, bool manual)
        {
            InitializeComponent();
            Heading.Text = batch.Count == 1 ? "Delete 1 old log file?" :
                string.Format("Delete {0:N0} old log files?", batch.Count);
            LauncherCount.Text = LogCleanup.Files(batch.LauncherCount);
            LauncherSize.Text = LogCleanup.Size(batch.LauncherBytes);
            FilterCount.Text = LogCleanup.Files(batch.Count - batch.LauncherCount);
            FilterSize.Text = LogCleanup.Size(batch.TotalBytes - batch.LauncherBytes);
            TotalSize.Text = LogCleanup.Size(batch.TotalBytes);
            if (manual) DoNotAsk.Visibility = Visibility.Collapsed;
        }

        private void Confirm(object sender, RoutedEventArgs args) { DialogResult = true; }

        internal static void SetReminder(Window owner, bool enabled)
        {
            var settings = Settings.Default;
            bool previous = settings.PromptToPurgeLogs;
            if (previous == enabled) return;
            settings.PromptToPurgeLogs = enabled;
            try { settings.Save(); }
            catch (Exception ex)
            {
                settings.PromptToPurgeLogs = previous;
                MessageBox.Show(owner, "Could not save the log reminder setting.\n" + ex.Message,
                    "ThwargLauncher", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // Both entry points run on the dispatcher. Only the file work runs off it.
        internal static async Task<string> OfferAsync(Window owner, bool manual)
        {
            if (_busy) return "Log cleanup is already in progress.";
            _busy = true;
            try
            {
                if (!manual && !Settings.Default.PromptToPurgeLogs) return null;
                var batch = await Task.Run(() => LogCleanup.Scan(DateTime.UtcNow));
                if (!owner.IsVisible || !owner.IsEnabled || (!manual && !Settings.Default.PromptToPurgeLogs)) return null;
                if (batch.Count == 0) return "No inactive logs older than 2 days were found.";

                var dialog = new LogCleanupWindow(batch, manual) { Owner = owner };
                bool confirmed = dialog.ShowDialog() == true;
                if (!manual && dialog.DoNotAsk.IsChecked == true) SetReminder(owner, false);
                if (!confirmed) return "No logs were deleted.";

                long bytes = 0;
                int removed = await Task.Run(() => batch.DeleteConfirmed(out bytes));
                string result = string.Format("Deleted {0} ({1}).", LogCleanup.Files(removed), LogCleanup.Size(bytes));
                if (removed < batch.Count)
                {
                    result += " Skipped " + LogCleanup.Files(batch.Count - removed) + " due to changes or access issues.";
                    if (!manual && owner.IsVisible) MessageBox.Show(owner, result, "Log cleanup");
                }
                Logger.WriteInfo("Log cleanup completed. " + result);
                return result;
            }
            catch (Exception ex)
            {
                string error = "Could not complete log cleanup. " + ex.Message;
                Logger.WriteError(error);
                return error;
            }
            finally { _busy = false; }
        }
    }
}
