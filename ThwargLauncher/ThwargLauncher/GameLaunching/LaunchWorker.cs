using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Threading;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ThwargLauncher
{
    class LaunchWorker
    {
        // Members passed in construtor
        BackgroundWorker _worker;
        private readonly GameSessionMap _gameSessionMap;
        // Rest of members
        private object _launchTimingLock = new object();
        private bool _launchRequested;
        private DateTime _lastLaunchInitiatedUtc = DateTime.MinValue;
        private int _serverIndex;
        private int _serverTotal;

        public delegate void ReportLaunchItemStatusHandler(GameStatusNotice statusNotice, LaunchItem launchItem, int serverIndex, int serverTotal);
        public event ReportLaunchItemStatusHandler ReportLaunchItemStatusEvent;
        private void FireReportLaunchItemStatusEvent(GameStatusNotice statusNotice, LaunchItem launchItem)
        {
            if (ReportLaunchItemStatusEvent == null) { return; }
            ReportLaunchItemStatusEvent(statusNotice, launchItem, _serverIndex, _serverTotal);
        }
        public delegate void ReportAccountStatusHandler(ServerAccountStatusEnum accountStatus, LaunchItem launchItem);
        public event ReportAccountStatusHandler ReportAccountStatusEvent;
        private void FireReportAccountStatusEvent(ServerAccountStatusEnum accountStatus, LaunchItem launchItem) { if (ReportAccountStatusEvent != null) { ReportAccountStatusEvent(accountStatus, launchItem); } }

        public delegate void WorkerCompletedHandler(object sender, RunWorkerCompletedEventArgs e);
        public event WorkerCompletedHandler WorkerCompletedEvent;
        private void FireWorkerCompletedEvent(object sender, RunWorkerCompletedEventArgs e) { if (WorkerCompletedEvent != null) { WorkerCompletedEvent(sender, e); } }

        public LaunchWorker(BackgroundWorker worker, GameSessionMap gameSessionMap)
        {
            _worker = worker;
            _gameSessionMap = gameSessionMap;
            Initialize();
        }

        private class WorkerArgs
        {
            public System.Collections.Concurrent.ConcurrentQueue<LaunchItem> ConcurrentLaunchQueue;
            public string ClientExeLocation;
        }

        private void Initialize()
        {
            WireUpBackgroundWorker();
        }

        private void WireUpBackgroundWorker()
        {
            _worker.WorkerSupportsCancellation = true;
            _worker.DoWork += _worker_DoWork;
            _worker.RunWorkerCompleted += (s, e) => FireWorkerCompletedEvent(s, e);
        }

        public void LaunchQueue(ConcurrentQueue<LaunchItem> launchQueue, string clientExeLocation)
        {
            WorkerArgs args = new WorkerArgs() { ConcurrentLaunchQueue = launchQueue, ClientExeLocation = clientExeLocation };
            _reloading = false;
            _worker.RunWorkerAsync(args);
        }

        private volatile bool _reloading;
        public void CancelForReload()
        {
            _reloading = true;
            _worker.CancelAsync();
        }
        private volatile bool _shuttingDown;
        public void CancelForShutdown()
        {
            _shuttingDown = true;
            _worker.CancelAsync();
        }

        public bool IsLaunchDue()
        {
            lock (_launchTimingLock)
            {
                if (_launchRequested)
                {
                    return true;
                }
                else
                {
                    var elapsed = DateTime.UtcNow - _lastLaunchInitiatedUtc;
                    if (elapsed.TotalSeconds > ConfigSettings.GetConfigInt("RelaunchIntervalSeconds", 60))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public void RequestImmediateLaunch()
        {
            lock (_launchTimingLock)
            {
                _launchRequested = true;
            }
        }

        void _worker_DoWork(object sender, DoWorkEventArgs e)
        {
            WorkerArgs args = (e.Argument as WorkerArgs);
            if (args == null) { return; }
            lock (_launchTimingLock)
            {
                _launchRequested = false;
                _lastLaunchInitiatedUtc = DateTime.UtcNow;
            }
            _serverIndex = 0;
            System.Collections.Concurrent.ConcurrentQueue<LaunchItem> globalQueue = args.ConcurrentLaunchQueue;
            _serverTotal = globalQueue.Count;
            if (_serverTotal == 0) { return; }

            var pending = new List<Task>();
            var pendingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int delay = Math.Max(0, ConfigSettings.GetConfigInt("ThreadGameLaunchDelayMs", 100));
            try
            {
                LaunchItem next;
                while (!_worker.CancellationPending && globalQueue.TryDequeue(out next))
                {
                    for (int remaining = delay; remaining > 0 && !_worker.CancellationPending; remaining -= 100)
                        Thread.Sleep(Math.Min(remaining, 100));
                    if (_worker.CancellationPending) break;

                    var item = next;
                    bool custom = !string.IsNullOrEmpty(item.CustomPreferencePath);
                    // Exact account and server names identify a session. Older
                    // filters share one case-insensitive request/response filename.
                    string path = ThwargFilter.FileLocations.GetCurrentLaunchFilePath(item.ServerName, item.AccountName);
                    bool sharedPath = pendingFiles.Contains(path);
                    if (custom || sharedPath)
                    {
                        if (sharedPath)
                        {
                            string warning = "Waiting for the previous login because these names share a ThwargFilter launch file.";
                            Logger.WriteInfo(warning);
                            FireReportLaunchItemStatusEvent(GameStatusNotice.CreateWaiting(warning), item);
                        }
                        Task.WaitAll(pending.ToArray());
                        pending.Clear();
                        pendingFiles.Clear();
                        if (_worker.CancellationPending) break;
                    }
                    var session = _gameSessionMap.StartLaunchingSession(item.ServerName, item.AccountName);
                    if (session == null) continue;
                    if (custom) LaunchOne(args, item, session);
                    else
                    {
                        pendingFiles.Add(path);
                        pending.Add(Task.Run(() => LaunchOne(args, item, session)));
                    }
                }
            }
            finally
            {
                Task.WaitAll(pending.ToArray());
                e.Cancel = _worker.CancellationPending;
            }
        }

        private void LaunchOne(WorkerArgs args, LaunchItem item, GameSession session)
        {
            try
            {
                if (_worker.CancellationPending) return;
                var manager = new LaunchManager(args.ClientExeLocation, item,
                    client => _gameSessionMap.BindProcess(session, client));
                manager.ReportStatusEvent += FireReportLaunchItemStatusEvent;
                FireReportAccountStatusEvent(ServerAccountStatusEnum.Starting, item);
                var result = manager.LaunchGameHandlingDelaysAndTitles(_worker, () => !_shuttingDown && !_reloading);
                if (result.Success)
                {
                    session.Confirmed = !item.IsSimpleLaunch;
                    session.WindowHwnd = result.Hwnd;
                    FireReportLaunchItemStatusEvent(GameStatusNotice.CreateSuccess("Launched"), item);
                }
            }
            finally
            {
                if (_worker.CancellationPending) session.SuppressRelaunch = true;
                _gameSessionMap.EndLaunchingSession(session);
                Interlocked.Increment(ref _serverIndex);
                FireReportAccountStatusEvent(session.Client == null ? ServerAccountStatusEnum.None : session.Status, item);
            }
        }
    }
}
