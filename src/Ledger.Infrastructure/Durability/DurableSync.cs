using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ledger.Infrastructure.Durability;

/// <summary>
/// Pushes written data all the way to the storage device. On macOS a plain fsync
/// only reaches the drive's own cache, which a power cut can still lose, so macOS
/// uses F_FULLFSYNC instead (falling back to fsync where a file system lacks it).
/// </summary>
internal static class DurableSync
{
    private const int FFullFsync = 51;
    private const int ENotSupMacOS = 45;
    private const int EIntr = 4;
    private const int ReadOnly = 0;

    /// <summary>Makes everything written to <paramref name="stream"/> durable. Throws if the device reports a failure.</summary>
    public static void Flush(FileStream stream)
    {
        stream.Flush(flushToDisk: false);
        if (OperatingSystem.IsWindows())
        {
            stream.Flush(flushToDisk: true);
            return;
        }

        SyncHandle(stream.SafeFileHandle);
    }

    /// <summary>
    /// Makes a newly created or renamed file's entry in <paramref name="directory"/> durable,
    /// so the file itself survives a power cut. Windows keeps directory entries durable itself.
    /// </summary>
    public static void FlushDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var descriptor = Open(directory, ReadOnly);
        if (descriptor < 0)
        {
            throw new IOException($"Could not open '{directory}' to sync it (errno {Marshal.GetLastPInvokeError()}).");
        }

        try
        {
            SyncDescriptor(descriptor);
        }
        finally
        {
            _ = Close(descriptor);
        }
    }

    private static void SyncHandle(SafeFileHandle handle)
    {
        var added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            SyncDescriptor((int)handle.DangerousGetHandle());
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }
    }

    private static void SyncDescriptor(int descriptor)
    {
        if (OperatingSystem.IsMacOS())
        {
            var result = Retry(() => FileControl(descriptor, FFullFsync, 0));
            if (result == 0)
            {
                return;
            }

            var error = Marshal.GetLastPInvokeError();
            if (error != ENotSupMacOS)
            {
                throw new IOException($"F_FULLFSYNC failed (errno {error}).");
            }
        }

        if (Retry(() => FileSync(descriptor)) != 0)
        {
            throw new IOException($"fsync failed (errno {Marshal.GetLastPInvokeError()}).");
        }
    }

    private static int Retry(Func<int> call)
    {
        int result;
        while ((result = call()) != 0 && Marshal.GetLastPInvokeError() == EIntr)
        {
        }

        return result;
    }

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int FileSync(int descriptor);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int FileControl(int descriptor, int command, int argument);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int descriptor);
}
