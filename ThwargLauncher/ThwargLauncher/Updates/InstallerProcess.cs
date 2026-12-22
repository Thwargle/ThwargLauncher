using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ThwargLauncher
{
    // The launcher has to exit before setup can replace it. Transfer the read lock
    // in CreateProcess itself, so it covers even the interval before msiexec opens
    // its command-line path. Never fall back to starting an unlocked installer.
    internal static class InstallerProcess
    {
        private const uint CreateNoWindow = 0x08000000;
        private const uint ExtendedStartupInfoPresent = 0x00080000;
        private static readonly IntPtr HandleList = new IntPtr(0x00020002);

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfoEx
        {
            public int Size;
            public IntPtr Reserved, Desktop, Title;
            public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            public short ShowWindow, ReservedSize;
            public IntPtr ReservedData, StdInput, StdOutput, StdError, Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInfo
        {
            public IntPtr Process, Thread;
            public int ProcessId, ThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, IntPtr attribute,
            IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool CreateProcessW(string application, StringBuilder command,
            IntPtr processSecurity, IntPtr threadSecurity, bool inherit, uint flags,
            IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInfo process);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        internal static int Start(string application, string arguments, FileStream package)
        {
            // Restrict inheritance to this file. Other launcher handles stay private.
            var startup = new StartupInfoEx { Size = Marshal.SizeOf(typeof(StartupInfoEx)) };
            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            if (size == IntPtr.Zero) throw new Win32Exception();
            startup.Attributes = Marshal.AllocHGlobal(size);
            IntPtr value = IntPtr.Zero;
            bool initialized = false;
            try
            {
                initialized = InitializeProcThreadAttributeList(startup.Attributes, 1, 0, ref size);
                if (!initialized) throw new Win32Exception();
                value = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(value, package.SafeFileHandle.DangerousGetHandle());
                if (!UpdateProcThreadAttribute(startup.Attributes, 0, HandleList, value, new IntPtr(IntPtr.Size),
                    IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();

                var command = new StringBuilder("\"" + application + "\" " + arguments);
                ProcessInfo process;
                if (!CreateProcessW(application, command, IntPtr.Zero, IntPtr.Zero, true,
                    ExtendedStartupInfoPresent | CreateNoWindow, IntPtr.Zero, Path.GetDirectoryName(application), ref startup, out process))
                    throw new Win32Exception();
                CloseHandle(process.Thread);
                CloseHandle(process.Process);
                return process.ProcessId;
            }
            finally
            {
                if (initialized) DeleteProcThreadAttributeList(startup.Attributes);
                Marshal.FreeHGlobal(value);
                Marshal.FreeHGlobal(startup.Attributes);
                GC.KeepAlive(package);
            }
        }
    }
}
