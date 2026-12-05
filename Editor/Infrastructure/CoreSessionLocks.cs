using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Parley.Core;

namespace DTech.Parley.Editor
{
    internal sealed class CoreSessionLocks : ISessionFileLocks
    {
        private const int WindowsSharingViolation = unchecked((int)0x80070020);
        private const int ReadWrite = 2;
        private const int MacCloseOnExec = 0x1000000;
        private const int LinuxCloseOnExec = 0x80000;
        private const int ExclusiveNonblocking = 2 | 4;
        private const int EntryMissing = 2;

        public IDisposable TryAcquire(string path)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try
                {
                    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException error) when (error.HResult == WindowsSharingViolation)
                {
                    return null;
                }
            }

            bool mac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
            int flags = ReadWrite | (mac ? MacCloseOnExec : LinuxCloseOnExec);
            int descriptor = Open(path, flags);
            if (descriptor < 0 && Marshal.GetLastWin32Error() == EntryMissing)
            {
                try
                {
                    using FileStream file = new (path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
                }
                catch (IOException) when (File.Exists(path))
                {
                }

                descriptor = Open(path, flags);
            }

            if (descriptor < 0)
            {
                throw new IOException("Could not open the session lock.", new Win32Exception(Marshal.GetLastWin32Error()));
            }

            UnixFileLock handle = new (descriptor);
            if (Flock(descriptor, ExclusiveNonblocking) == 0)
            {
                return handle;
            }

            int errorCode = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (errorCode == (mac ? 35 : 11))
            {
                return null;
            }

            throw new IOException("Could not acquire the session lock.", new Win32Exception(errorCode));
        }

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static extern int Flock(int descriptor, int operation);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        private static extern int CloseDescriptor(int descriptor);

        private sealed class UnixFileLock : SafeHandleMinusOneIsInvalid
        {
            internal UnixFileLock(int descriptor) : base(true) => SetHandle(new IntPtr(descriptor));

            protected override bool ReleaseHandle() => CloseDescriptor(handle.ToInt32()) == 0;
        }
    }
}
