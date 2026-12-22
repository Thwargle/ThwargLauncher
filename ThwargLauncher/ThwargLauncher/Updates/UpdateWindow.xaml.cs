using System;
using System.IO;
using System.Threading;
using System.Windows;

namespace ThwargLauncher
{
    public partial class UpdateWindow : Window
    {
        private static UpdateWindow _current;
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private UpdateRelease _release;
        private bool _closed;
        private bool _finishing;
        private static string LastCheck => Path.Combine(ThwargFilter.FileLocations.AppFolder, "LastUpdateCheck.txt");

        private UpdateWindow()
        {
            InitializeComponent();
            Details.Text = "Installed version " + ThwargRelease.Version;
            Closing += (s, e) => { if (_finishing) e.Cancel = true; };
            Closed += (s, e) =>
            {
                _closed = true;
                _current = null;
                _cancel.Cancel();
            };
        }

        internal static async void Check(bool manual)
        {
            if (_current != null)
            {
                if (manual) _current.Reveal();
                return;
            }
            UpdateWindow window = null;
            try
            {
                if (!manual && File.Exists(LastCheck))
                {
                    var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(LastCheck);
                    if (age >= TimeSpan.Zero && age < TimeSpan.FromDays(2)) return;
                }
                using (var publisher = UpdateService.Publisher())
                {
                    if (publisher == null)
                    {
                        if (manual) MessageBox.Show("This development build has no update signing key.", "ThwargLauncher");
                        return;
                    }
                    _current = window = new UpdateWindow();
                    if (manual) window.Reveal();
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(window._cancel.Token))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(20));
                        window._release = await UpdateService.CheckAsync(publisher, timeout.Token);
                    }
                    if (window._closed) return;
                    try { File.WriteAllText(LastCheck, ThwargRelease.Version); }
                    catch (Exception ex) { Logger.WriteError("Could not record update check: " + ex.Message); }

                    window.Progress.Visibility = Visibility.Collapsed;
                    if (window._release == null)
                    {
                        if (!window.IsVisible) { window.Close(); return; }
                        window.Heading.Text = "You’re up to date";
                        window.Cancel.Content = "Close";
                        return;
                    }
                    window.Heading.Text = "ThwargLauncher " + window._release.Version + " is available";
                    window.Details.Text = window._release.Notes;
                    window.Status.Text = "Close your game clients first. The launcher will save your settings and close before setup starts.";
                    window.Install.Visibility = Visibility.Visible;
                    window.Cancel.Content = "Later";
                    window.Reveal();
                }
            }
            catch (Exception ex)
            {
                if (window != null && window._closed) return;
                Logger.WriteError("Update check failed: " + ex.Message);
                if (window != null && window.IsVisible)
                {
                    window.Heading.Text = "Couldn’t check for updates";
                    window.Status.Text = "Try again later. " + ex.Message;
                    window.Cancel.Content = "Close";
                    window.Progress.Visibility = Visibility.Collapsed;
                }
                else window?.Close();
            }
        }

        private void Reveal()
        {
            if (!IsVisible) Show();
            Activate();
        }

        private void Dismiss(object sender, RoutedEventArgs args) { Close(); }

        private async void Download(object sender, RoutedEventArgs args)
        {
            string path = null;
            bool handedOff = false;
            try
            {
                if (!AppCoordinator.ReadyForUpdate())
                {
                    Status.Text = "Finish editing and close all game clients before installing.";
                    return;
                }
                Install.IsEnabled = false;
                Cancel.Content = "Cancel";
                Progress.IsIndeterminate = false;
                Progress.Visibility = Visibility.Visible;
                Status.Text = "Downloading and verifying the installer…";
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token))
                {
                    timeout.CancelAfter(TimeSpan.FromMinutes(5));
                    path = await UpdateService.DownloadAsync(_release, new Progress<int>(p => Progress.Value = p), timeout.Token);
                }
                if (_closed) return;
                if (!AppCoordinator.ReadyForUpdate())
                {
                    Status.Text = "A game or editor opened. Close it before retrying.";
                    return;
                }

                _finishing = true;
                Cancel.IsEnabled = false;
                Status.Text = "Saving settings and closing the launcher…";
                await UpdateService.InstallAsync(path, _release, AppCoordinator.CloseForUpdate);
                handedOff = true;
            }
            catch (Exception ex)
            {
                if (!_closed) Status.Text = "Update cancelled. " + ex.Message;
            }
            finally
            {
                _finishing = false;
                if (handedOff) Close();
                else
                {
                    if (path != null) UpdateService.DiscardDownload(path);
                    Install.IsEnabled = true;
                    Cancel.IsEnabled = true;
                    Cancel.Content = "Later";
                    Progress.Visibility = Visibility.Collapsed;
                }
            }
        }
    }
}
