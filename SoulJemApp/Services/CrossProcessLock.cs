using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace SoulJemApp.Services;

/// <summary>
/// Lock condiviso/esclusivo cross-processo OS-level (Sigillo CONC-01).
/// Linux/macOS: flock(2) su file descriptor indipendenti.
/// Windows: FileStream FileShare.Read (shared) / FileShare.None (exclusive).
/// Non cancella né ricrea mai i file lock durante l'uso.
/// </summary>
public sealed class CrossProcessLock : IDisposable
{
    private const int LOCK_SH = 1;
    private const int LOCK_EX = 2;
    private const int LOCK_NB = 4;
    private const int LOCK_UN = 8;

    private const int EINTR = 4;
    private const int EAGAIN_LINUX = 11;
    private const int EWOULDBLOCK_MAC = 35;
    private const int ENOLCK_LINUX = 37;
    private const int EOPNOTSUPP_LINUX = 95;

    private FileStream? _stream;
    private bool _unixLocked;
    private int _disposed;

    private CrossProcessLock(FileStream stream, bool unixLocked)
    {
        _stream = stream;
        _unixLocked = unixLocked;
    }

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int UnixFlock(SafeFileHandle fd, int operation);

    public static void EnsureLockFileExists(string lockFilePath)
    {
        string? dir = Path.GetDirectoryName(lockFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (File.Exists(lockFilePath))
            return;

        try
        {
            using var fs = new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
        }
        catch (IOException) when (File.Exists(lockFilePath))
        {
            // Già creato in concorrenza da un altro processo
        }
    }

    public static Task<CrossProcessLock> AcquireSharedAsync(
        string lockFilePath,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
        => AcquireCoreAsync(lockFilePath, exclusive: false, timeout, cancellationToken);

    public static Task<CrossProcessLock> AcquireExclusiveAsync(
        string lockFilePath,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
        => AcquireCoreAsync(lockFilePath, exclusive: true, timeout, cancellationToken);

    private static async Task<CrossProcessLock> AcquireCoreAsync(
        string lockFilePath,
        bool exclusive,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Il timeout del lock deve essere positivo.");

        EnsureLockFileExists(lockFilePath);

        var sw = Stopwatch.StartNew();
        int delayMs = 10;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var acquired = TryAcquireWindows(lockFilePath, exclusive);
                if (acquired is not null)
                    return acquired;
            }
            else
            {
                var acquired = TryAcquireUnix(lockFilePath, exclusive);
                if (acquired is not null)
                    return acquired;
            }

            if (sw.Elapsed >= timeout)
            {
                throw new TimeoutException(
                    $"Timeout acquisizione lock {(exclusive ? "esclusivo" : "condiviso")} su '{lockFilePath}' dopo {timeout.TotalSeconds:F1}s.");
            }

            int remainingMs = (int)Math.Max(1, (timeout - sw.Elapsed).TotalMilliseconds);
            await Task.Delay(Math.Min(delayMs, remainingMs), cancellationToken).ConfigureAwait(false);
            if (delayMs < 50)
                delayMs = Math.Min(50, delayMs + 5);
        }
    }

    private static CrossProcessLock? TryAcquireWindows(string lockFilePath, bool exclusive)
    {
        try
        {
            var access = exclusive ? FileAccess.ReadWrite : FileAccess.Read;
            var share = exclusive ? FileShare.None : FileShare.Read;
            var fs = new FileStream(lockFilePath, FileMode.Open, access, share, bufferSize: 1, FileOptions.None);
            return new CrossProcessLock(fs, unixLocked: false);
        }
        catch (IOException ex) when (IsWindowsSharingViolation(ex))
        {
            return null;
        }
    }

    private static CrossProcessLock? TryAcquireUnix(string lockFilePath, bool exclusive)
    {
        FileStream? fs = null;
        try
        {
            // Ogni chiamata apre una nuova open-file-description per semantica flock corretta intra- ed inter-processo
            fs = new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 1, FileOptions.None);
            int op = (exclusive ? LOCK_EX : LOCK_SH) | LOCK_NB;

            while (true)
            {
                int rc = UnixFlock(fs.SafeFileHandle, op);
                if (rc == 0)
                {
                    var result = new CrossProcessLock(fs, unixLocked: true);
                    fs = null;
                    return result;
                }

                int err = Marshal.GetLastPInvokeError();
                if (err == EINTR)
                    continue;

                if (err == EAGAIN_LINUX || err == EWOULDBLOCK_MAC)
                    return null;

                if (err == EOPNOTSUPP_LINUX || err == ENOLCK_LINUX)
                {
                    throw new NotSupportedException(
                        $"Il filesystem di '{lockFilePath}' non supporta i lock OS flock (errno={err}).");
                }

                throw new IOException($"Errore flock su '{lockFilePath}' (errno={err}).");
            }
        }
        finally
        {
            fs?.Dispose();
        }
    }

    private static bool IsWindowsSharingViolation(IOException ex)
    {
        const int ERROR_SHARING_VIOLATION = unchecked((int)0x80070020);
        const int ERROR_LOCK_VIOLATION = unchecked((int)0x80070021);
        return ex.HResult == ERROR_SHARING_VIOLATION || ex.HResult == ERROR_LOCK_VIOLATION;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var stream = _stream;
        _stream = null;
        if (stream is null)
            return;

        try
        {
            if (_unixLocked && !stream.SafeFileHandle.IsInvalid && !stream.SafeFileHandle.IsClosed)
            {
                _ = UnixFlock(stream.SafeFileHandle, LOCK_UN);
            }
        }
        catch
        {
            // Best-effort unlock prima della chiusura del file descriptor
        }
        finally
        {
            stream.Dispose();
        }
    }
}
