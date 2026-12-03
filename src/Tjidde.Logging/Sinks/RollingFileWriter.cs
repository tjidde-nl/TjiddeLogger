using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using Tjidde.Logging.Logging;
using Tjidde.Logging.Options;

namespace Tjidde.Logging.Sinks;

/// <summary>
/// Appends rendered log lines to rolling files. On every write it decides which file the line belongs to, from the
/// line's timestamp (the period) and the current file length (the size limit); there is no timer, so short-lived
/// processes roll over correctly and a new run continues in the current file of its period.
/// Retention runs when the settings are first applied and after every rotation, never in a loop of its own.
/// Thread-safe; never throws. Every line is written with a single write call at the end of the file, under a
/// <see cref="FileLock"/>, so lines of concurrent writers (threads or processes) never interleave.
/// </summary>
internal sealed class RollingFileWriter : IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly byte[] NewLine = Utf8.GetBytes(Environment.NewLine);

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // Any period stamp this writer can produce: yyyy-MM, yyyy-MM-dd, yyyy-MM-dd-HH or yyyy-Www.
    private const string PeriodPattern = @"\d{4}-(?:W\d{2}|\d{2}(?:-\d{2}(?:-\d{2})?)?)";

    private readonly TimeProvider _timeProvider;
    private readonly object _sync = new();

    private FileSinkSettings? _settings;
    private Regex? _ownFilePattern;
    private FileLock? _fileLock;
    private SafeFileHandle? _handle;
    private string? _path;
    private string? _periodKey;
    private int _sequence;
    private bool _cleanupPending;
    private bool _failed;
    private long _retryAt;
    private bool _warnedWriteFailure;
    private bool _disposed;

    public RollingFileWriter(TimeProvider timeProvider) => _timeProvider = timeProvider;

    /// <summary>The file the last line was written to, if a file is open.</summary>
    internal string? CurrentPath
    {
        get
        {
            lock (_sync)
                return _path;
        }
    }

    /// <summary>
    /// Applies <paramref name="settings"/> (when the provider starts or the file options change): creates the
    /// directory and removes old files according to the retention settings.
    /// </summary>
    public void Prepare(FileSinkSettings settings)
    {
        lock (_sync)
        {
            Apply(settings);
            try
            {
                System.IO.Directory.CreateDirectory(settings.Directory);
            }
            catch (Exception exception)
            {
                MarkFailed(settings, exception);
                return;
            }

            var active = _path;
            if (active is null)
            {
                var key = GetPeriodKey(settings, _timeProvider.GetUtcNow());
                active = GetPath(settings, key, FindHighestSequence(settings, key));
            }

            _cleanupPending = false;
            Cleanup(settings, active);
        }
    }

    /// <summary>
    /// Appends <paramref name="text"/> and a line break to the file for <paramref name="timestamp"/>.
    /// </summary>
    /// <returns><see langword="false"/> when the line could not be written; a warning was written to standard error.</returns>
    public bool Write(FileSinkSettings settings, DateTimeOffset timestamp, string text)
    {
        lock (_sync)
        {
            Apply(settings);
            if (_failed && Environment.TickCount64 < _retryAt)
                return false;

            var rotated = false;
            try
            {
                // One buffer, one write call: the whole line lands in the file at once.
                var bytes = new byte[Utf8.GetByteCount(text) + NewLine.Length];
                var count = Utf8.GetBytes(text, 0, text.Length, bytes, 0);
                NewLine.CopyTo(bytes, count);

                var key = GetPeriodKey(settings, timestamp);
                var fileLock = _fileLock!;
                var taken = fileLock.Enter();
                try
                {
                    if (_handle is null || !string.Equals(key, _periodKey, StringComparison.Ordinal))
                    {
                        // A new period, or the first line: continue in the newest file of the period.
                        rotated = _handle is not null;
                        Open(settings, key, FindHighestSequence(settings, key));
                    }

                    var length = RandomAccess.GetLength(_handle!);
                    while (settings.MaxFileSizeBytes is { } max && length > 0 && length + bytes.Length > max)
                    {
                        // Another process may already have started a newer file; otherwise start the next one.
                        var highest = FindHighestSequence(settings, key);
                        Open(settings, key, highest > _sequence ? highest : _sequence + 1);
                        length = RandomAccess.GetLength(_handle!);
                        rotated = true;
                    }

                    RandomAccess.Write(_handle!, bytes, length);
                }
                finally
                {
                    fileLock.Exit(taken);
                }

                _failed = false;
            }
            catch (Exception exception)
            {
                CloseFile();
                MarkFailed(settings, exception);
                return false;
            }

            if (rotated || _cleanupPending)
            {
                _cleanupPending = false;
                Cleanup(settings, _path);
            }

            // After disposal (a line logged during shutdown) no handle stays open.
            if (_disposed)
                CloseFile();

            return true;
        }
    }

    /// <summary>
    /// Closes the file. A line written afterwards still reaches the file: it is opened and closed again for that line.
    /// </summary>
    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            CloseFile();
            _fileLock?.Dispose();
            _fileLock = null;
            _settings = null;
        }
    }

    private void Apply(FileSinkSettings settings)
    {
        if (settings.Equals(_settings) && _fileLock is not null)
            return;

        CloseFile();
        _fileLock?.Dispose();
        _settings = settings;
        _fileLock = FileLock.Create(settings.Directory, settings.FileNamePrefix);
        _ownFilePattern = new Regex(
            "^" + Regex.Escape(settings.FileNamePrefix) + "(?:-" + PeriodPattern + @")?(?:_\d{3,9})?" + Regex.Escape(FileSinkSettings.FileExtension) + "$",
            RegexOptions.CultureInvariant | (PathComparison == StringComparison.OrdinalIgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None));
        _cleanupPending = true;
        _failed = false;
        _warnedWriteFailure = false;
    }

    private void Open(FileSinkSettings settings, string periodKey, int sequence)
    {
        CloseFile();
        System.IO.Directory.CreateDirectory(settings.Directory);
        var path = GetPath(settings, periodKey, sequence);

        // Shared with other writers (another process with the same prefix) and with retention in other processes.
        _handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _path = path;
        _periodKey = periodKey;
        _sequence = sequence;
    }

    private void CloseFile()
    {
        try
        {
            _handle?.Dispose();
        }
        catch (Exception)
        {
            // Nothing to recover; the next write opens the file again.
        }

        _handle = null;
        _path = null;
        _periodKey = null;
    }

    private void MarkFailed(FileSinkSettings settings, Exception exception)
    {
        _failed = true;
        _retryAt = Environment.TickCount64 + (long)RetryDelay.TotalMilliseconds;
        if (_warnedWriteFailure)
            return;

        _warnedWriteFailure = true;
        InternalWarnings.Write(
            $"cannot write log files to '{settings.Directory}' ({exception.GetType().Name}: {exception.Message}). " +
            $"Log entries go to the console only; writing to the file is retried every {RetryDelay.TotalSeconds:0} seconds.");
    }

    /// <summary>The period part of the file name for <paramref name="timestamp"/>; empty without a rolling interval.</summary>
    private string GetPeriodKey(FileSinkSettings settings, DateTimeOffset timestamp)
    {
        if (settings.RollingInterval == RollingInterval.None)
            return string.Empty;

        DateTime time;
        if (settings.UseUtc)
        {
            time = timestamp.UtcDateTime;
        }
        else
        {
            try
            {
                time = TimeZoneInfo.ConvertTime(timestamp, _timeProvider.LocalTimeZone).DateTime;
            }
            catch (Exception)
            {
                time = timestamp.LocalDateTime;
            }
        }

        return settings.RollingInterval switch
        {
            RollingInterval.Hour => time.ToString("yyyy-MM-dd-HH", CultureInfo.InvariantCulture),
            RollingInterval.Week => string.Create(CultureInfo.InvariantCulture, $"{ISOWeek.GetYear(time):0000}-W{ISOWeek.GetWeekOfYear(time):00}"),
            RollingInterval.Month => time.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            _ => time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };
    }

    private static string GetBaseName(FileSinkSettings settings, string periodKey)
        => periodKey.Length == 0 ? settings.FileNamePrefix : settings.FileNamePrefix + "-" + periodKey;

    private static string GetPath(FileSinkSettings settings, string periodKey, int sequence)
    {
        var baseName = GetBaseName(settings, periodKey);
        var fileName = sequence == 0
            ? baseName + FileSinkSettings.FileExtension
            : string.Create(CultureInfo.InvariantCulture, $"{baseName}_{sequence:000}{FileSinkSettings.FileExtension}");
        return Path.Combine(settings.Directory, fileName);
    }

    /// <summary>The highest sequence number of the existing files of a period; 0 when there are none.</summary>
    private static int FindHighestSequence(FileSinkSettings settings, string periodKey)
    {
        if (!System.IO.Directory.Exists(settings.Directory))
            return 0;

        var baseName = GetBaseName(settings, periodKey);
        var highest = 0;
        foreach (var path in System.IO.Directory.EnumerateFiles(settings.Directory, baseName + "*" + FileSinkSettings.FileExtension))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.Length <= baseName.Length + 1
                || !name.StartsWith(baseName, PathComparison)
                || name[baseName.Length] != '_')
            {
                continue;
            }

            if (int.TryParse(name.AsSpan(baseName.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)
                && sequence > highest)
            {
                highest = sequence;
            }
        }

        return highest;
    }

    /// <summary>
    /// Deletes this prefix's old files according to the retention settings, newest kept first. Never deletes
    /// <paramref name="activePath"/> or files that do not match the prefix and naming pattern. Failures are reported
    /// once per run on standard error and never affect logging.
    /// </summary>
    private void Cleanup(FileSinkSettings settings, string? activePath)
    {
        if (!settings.HasRetention)
            return;

        List<FileInfo> files;
        try
        {
            var directory = new DirectoryInfo(settings.Directory);
            if (!directory.Exists)
                return;

            files = directory
                .EnumerateFiles(settings.FileNamePrefix + "*" + FileSinkSettings.FileExtension)
                .Where(file => _ownFilePattern!.IsMatch(file.Name))
                .ToList();
        }
        catch (Exception exception)
        {
            InternalWarnings.Write($"cannot list old log files in '{settings.Directory}' ({exception.GetType().Name}: {exception.Message}).");
            return;
        }

        bool IsActive(FileInfo file) => activePath is not null && string.Equals(file.FullName, activePath, PathComparison);

        // The active file first (it always counts towards the limits), then newest to oldest.
        var ordered = files
            .OrderByDescending(IsActive)
            .ThenByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.Ordinal)
            .ToList();

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // At startup the file for the current period may not exist yet; it still takes a place in the count limit.
        var kept = activePath is not null && !ordered.Exists(IsActive) ? 1 : 0;
        long totalSize = 0;
        var sizeLimitReached = false;
        var failures = 0;
        Exception? firstFailure = null;

        foreach (var file in ordered)
        {
            long length;
            DateTime lastWrite;
            try
            {
                length = file.Length;
                lastWrite = file.LastWriteTimeUtc;
            }
            catch (Exception)
            {
                // Deleted in the meantime (for example by another process).
                continue;
            }

            var delete = false;
            if (!IsActive(file))
            {
                if (settings.RetainedFileMaxAge is { } maxAge && now - lastWrite > maxAge)
                    delete = true;
                else if (settings.RetainedFileCountLimit is { } countLimit && kept >= countLimit)
                    delete = true;
                else if (settings.RetainedTotalSizeBytes is { } sizeLimit && (sizeLimitReached || totalSize + length > sizeLimit))
                    delete = sizeLimitReached = true;
            }

            if (!delete)
            {
                kept++;
                totalSize += length;
                continue;
            }

            try
            {
                file.Delete();
            }
            catch (Exception exception)
            {
                failures++;
                firstFailure ??= exception;
            }
        }

        if (firstFailure is not null)
        {
            InternalWarnings.Write(
                $"could not delete {failures} old log file(s) in '{settings.Directory}' ({firstFailure.GetType().Name}: {firstFailure.Message}). " +
                "Retried at the next rotation.");
        }
    }
}
