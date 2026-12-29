
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace InsightaAI.Agent.Cli.Services.Inbox;

internal sealed class InboxFileLock : IInboxSessionLock
{
    private const uint FailImmediately = 1;
    private const uint Exclusive = 2;
    private const int LockViolation = 33;
    private readonly FileStream _stream;

    private InboxFileLock(FileStream stream) => _stream = stream;

    public static InboxFileLock? TryAcquire(string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Inbox requires Windows in this release.");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        try
        {
            var overlapped = default(Overlapped);
            if (LockFileEx(stream.SafeFileHandle, FailImmediately | Exclusive, 0,
                    uint.MaxValue, uint.MaxValue, ref overlapped))
                return new InboxFileLock(stream);

            var error = Marshal.GetLastWin32Error();
            if (error == LockViolation)
            {
                stream.Dispose();
                return null;
            }

            throw new IOException("Could not acquire the Inbox lock.", new Win32Exception(error));
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_stream.SafeFileHandle.IsClosed)
            return;

        try
        {
            var overlapped = default(Overlapped);
            var unlocked = UnlockFileEx(_stream.SafeFileHandle, 0, uint.MaxValue, uint.MaxValue, ref overlapped);
            Debug.Assert(unlocked, "UnlockFileEx failed. Closing the handle releases the lock.");
        }
        finally
        {
            _stream.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Overlapped
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr Event;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockFileEx(SafeFileHandle file, uint flags, uint reserved,
        uint low, uint high, ref Overlapped overlapped);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnlockFileEx(SafeFileHandle file, uint reserved,
        uint low, uint high, ref Overlapped overlapped);
}
