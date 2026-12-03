using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Tjidde.Logging.Sinks;

/// <summary>
/// Serializes writes to the log files of one directory and prefix across threads and processes on the same machine
/// (a cron run that overlaps the next one), with a system-wide named <see cref="Mutex"/>. Under the lock a writer
/// reads the current file length and writes at that offset, so lines of two processes never overwrite or split each
/// other. Falls back to an in-process lock when the platform does not support named mutexes.
/// </summary>
internal sealed class FileLock : IDisposable
{
    // Never wait forever on another process: after this a write goes ahead without the lock rather than be lost.
    private static readonly TimeSpan AcquireTimeout = TimeSpan.FromSeconds(5);
    private static readonly ConcurrentDictionary<string, object> InProcessLocks = new(StringComparer.Ordinal);

    private readonly Mutex? _mutex;
    private readonly object? _monitor;

    private FileLock(Mutex? mutex, object? monitor)
    {
        _mutex = mutex;
        _monitor = monitor;
    }

    /// <summary>The lock for the files with <paramref name="fileNamePrefix"/> in <paramref name="directory"/>.</summary>
    public static FileLock Create(string directory, string fileNamePrefix)
    {
        var key = Path.Combine(directory, fileNamePrefix);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            key = key.ToUpperInvariant();

        // A hash keeps the name short and free of path separators, which mutex names do not allow.
        var name = "Global\\Tjidde.Logging.File." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
        try
        {
            return new FileLock(new Mutex(initiallyOwned: false, name), monitor: null);
        }
        catch (Exception)
        {
            // Named mutexes are not available (for example in some sandboxes): still serialize within the process.
            return new FileLock(mutex: null, InProcessLocks.GetOrAdd(name, _ => new object()));
        }
    }

    /// <summary>
    /// Takes the lock. Returns whether it was taken; pass the result to <see cref="Exit"/> on the same thread.
    /// </summary>
    public bool Enter()
    {
        if (_mutex is null)
        {
            Monitor.Enter(_monitor!);
            return true;
        }

        try
        {
            return _mutex.WaitOne(AcquireTimeout);
        }
        catch (AbandonedMutexException)
        {
            // A process died while holding the lock; the lock is ours now and the file is intact up to its length.
            return true;
        }
    }

    public void Exit(bool taken)
    {
        if (!taken)
            return;

        if (_mutex is null)
            Monitor.Exit(_monitor!);
        else
            _mutex.ReleaseMutex();
    }

    public void Dispose() => _mutex?.Dispose();
}
