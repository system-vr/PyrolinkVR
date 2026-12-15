using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public sealed class DriverSessionLockTests
{
    private const int O_RDWR = 2;
    private const int LOCK_EX = 2;
    private const int LOCK_NB = 4;
    private const int LOCK_UN = 8;
    private const int LinuxEAgain = 11; // EWOULDBLOCK == EAGAIN on Linux (x86_64 & arm64)

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int PosixOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int PosixClose(int fd);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int PosixFlock(int fd, int operation);

    [Fact]
    public void Acquire_And_Dispose_Toggles_Kernel_Lock()
    {
        if (OperatingSystem.IsWindows())
        {
            using (var sessionLock = DriverSessionLock.Acquire())
            {
                using var opened = EventWaitHandle.OpenExisting(DriverSessionLock.WindowsEventName);
                Assert.True(opened.WaitOne(0), "DriverSessionLock event should be signaled while held.");
            }

            // Once disposed, the named event should either no longer exist or be unsignaled.
            try
            {
                using var openedAfter = EventWaitHandle.OpenExisting(DriverSessionLock.WindowsEventName);
                Assert.False(openedAfter.WaitOne(0), "DriverSessionLock event should not be signaled after Dispose.");
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // Expected: kernel destroyed the named event when the last handle closed.
            }
        }
        else
        {
            var lockPath = DriverSessionLock.GetLinuxLockPath();

            using (var sessionLock = DriverSessionLock.Acquire())
            {
                Assert.True(File.Exists(lockPath), "Linux driver session lock file should exist while held.");

                // Use raw POSIX open() rather than FileStream: on Unix, .NET's FileStream
                // implicitly calls flock(LOCK_SH | LOCK_NB) even for FileShare.ReadWrite,
                // which throws IOException against our exclusive lock.
                int fd = PosixOpen(lockPath, O_RDWR);
                Assert.True(fd >= 0, $"open({lockPath}) failed with errno {Marshal.GetLastPInvokeError()}");
                try
                {
                    int res = PosixFlock(fd, LOCK_EX | LOCK_NB);
                    int err = Marshal.GetLastPInvokeError();
                    Assert.Equal(-1, res);
                    if (OperatingSystem.IsLinux())
                        Assert.Equal(LinuxEAgain, err);
                }
                finally
                {
                    _ = PosixClose(fd);
                }
            }

            // After Dispose(), acquiring a non-blocking exclusive flock must succeed.
            int fdAfter = PosixOpen(lockPath, O_RDWR);
            Assert.True(fdAfter >= 0, $"open({lockPath}) after Dispose failed with errno {Marshal.GetLastPInvokeError()}");
            try
            {
                int res = PosixFlock(fdAfter, LOCK_EX | LOCK_NB);
                Assert.Equal(0, res);
                _ = PosixFlock(fdAfter, LOCK_UN);
            }
            finally
            {
                _ = PosixClose(fdAfter);
            }
        }
    }
}
