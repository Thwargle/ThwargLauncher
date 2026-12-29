using System;
using System.Collections.Generic;
using System.Text;
using System.Runtime.InteropServices;
using Failure = ThwargLauncher.ClientRecovery.Failure;

namespace ThwargUtils
{
    class WindowFinder
    {
        #region API calls
        protected delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        protected static extern int GetWindowText(IntPtr hWnd, StringBuilder strText, int maxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        protected static extern int GetWindowTextLength(IntPtr hWnd);
        [DllImport("user32.dll")]
        protected static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);
        [DllImport("user32.dll")]
        protected static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern bool SetWindowText(IntPtr hwnd, String lpString);
        [DllImport("user32.dll", EntryPoint = "SetWindowPos")]
        public static extern IntPtr SetWindowPos(IntPtr hWnd, int hWndInsertAfter, int x, int y, int cx, int cy, int wFlags);
        const short SWP_NOMOVE = 0X2;
        const short SWP_NOSIZE = 1;
        const short SWP_NOZORDER = 0X4;
        const int SWP_SHOWWINDOW = 0x0040;
        [DllImport("user32.dll", SetLastError = true)]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int count);
        [DllImport("user32.dll")]
        private static extern bool IsHungAppWindow(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr param);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, UIntPtr count,
            [Out] StringBuilder text, uint flags, uint milliseconds, out UIntPtr result);

        #endregion API calls

        #region Members
        private Dictionary<IntPtr, int> _windowMap = null;
        #endregion Members

        public WindowFinder()
        {
            RecordExistingWindows();
        }
        #region Methods
        public void RecordExistingWindows()
        {
            _windowMap = new Dictionary<IntPtr, int>();
            //EnumWindows(new EnumWindowsProc(RecordWindows), this);
            EnumWindows((hWnd, lParam) =>
                {
                    _windowMap[hWnd] = 1;
                    return true;
                }, IntPtr.Zero);

        }
        public static string GetWindowTextString(IntPtr hWnd)
        {
            int size = GetWindowTextLength(hWnd);
            if (size <= 0) { return null; }
            StringBuilder sb = new StringBuilder(size + 1);
            GetWindowText(hWnd, sb, size + 1);
            return sb.ToString();
        }
        public IntPtr FindWindowByCaptionAndProcessId(System.Text.RegularExpressions.Regex regex, bool newWindow, int processId)
        {
            IntPtr foundWnd = IntPtr.Zero;
            EnumWindows((hWnd, lParam) =>
                {
                    if (!IsWindowVisible(hWnd)) { return true; }
                    if (newWindow)
                    {
                        if (_windowMap.ContainsKey(hWnd)) { return true; }
                    }
                    string caption = GetWindowTextString(hWnd);
                    if (caption == null) { return true; }
                    if (regex != null)
                    {
                        if (!regex.IsMatch(caption)) { return true; }
                    }
                    if (processId != 0 && GetWindowProcessId(hWnd) != processId) { return true; }
                    // To check if main window, should check if window owner is itself
                    foundWnd = hWnd;
                    return false;
                }, IntPtr.Zero);
            return foundWnd;
        }
        public void SetWindowTitle(IntPtr hwnd, string title)
        {
            SetWindowText(hwnd, title);
        }
        public void SetWindowPosition(IntPtr hwnd, int x, int y, int cx, int cy)
        {
            int flags = SWP_NOZORDER | SWP_NOSIZE | SWP_SHOWWINDOW;
            SetWindowPos(hwnd, 0, x, y, cx, cy, flags);
        }
        private static int GetWindowProcessId(IntPtr hwnd)
        {
            uint processId = 0;
            uint threadId = GetWindowThreadProcessId(hwnd, out processId);
            return (int)processId;
        }

        private static string ClassName(IntPtr hwnd)
        {
            var name = new StringBuilder(64);
            return GetClassName(hwnd, name, name.Capacity) > 0 ? name.ToString() : null;
        }

        internal static Failure CheckClientWindows(int processId)
        {
            // The error box may be unowned, or one of several stacked dialogs.
            // Never infer failure from a title, a cached HWND or another client's UI.
            bool timeout = false, hung = false, otherDialog = false;
            bool complete = EnumWindows((hwnd, unused) =>
            {
                if (GetWindowProcessId(hwnd) != processId || !IsWindowVisible(hwnd)) return true;
                switch (ClassName(hwnd))
                {
                    case "#32770":
                        if (GetWindowTextString(hwnd) == "Game Error" && HasTimeoutMessage(hwnd, processId))
                        {
                            timeout = true;
                            return false;
                        }
                        otherDialog = true;
                        break;
                    case "Turbine Device Class":
                        if (IsWindowEnabled(hwnd) && IsHungAppWindow(hwnd)) hung = true;
                        break;
                }
                return true;
            }, IntPtr.Zero);
            if (timeout) return Failure.ConnectionTimeout;
            return complete && hung && !otherDialog ? Failure.HungWindow : Failure.None;
        }

        private static bool HasTimeoutMessage(IntPtr dialog, int processId)
        {
            bool found = false;
            EnumChildWindows(dialog, (child, unused) =>
            {
                if (GetWindowProcessId(child) != processId || !IsWindowVisible(child) ||
                    ClassName(child) != "Static") return true;

                // GetWindowText cannot read controls in a different process.
                // Bound the wait so a hung dialog cannot stall the monitor.
                const uint WM_GETTEXT = 0x000D, SMTO_ABORTIFHUNG = 2, SMTO_ERRORONEXIT = 0x20;
                var text = new StringBuilder(1024);
                UIntPtr copied;
                if (SendMessageTimeout(child, WM_GETTEXT, (UIntPtr)text.Capacity, text,
                    SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT, 100, out copied) == IntPtr.Zero) return true;
                string message = text.ToString();
                found = message.StartsWith("Failed to establish connection to the server:", StringComparison.OrdinalIgnoreCase)
                    && (message.IndexOf("Client timed out the connection", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        message.EndsWith("(23000010:07CF6BF2)", StringComparison.OrdinalIgnoreCase));
                return !found;
            }, IntPtr.Zero);
            return found;
        }
        #endregion Methods
    }
}
