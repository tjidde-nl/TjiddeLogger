namespace Tjidde.Logging.Options;

/// <summary>
/// Options for writing log entries to files (<see cref="TjiddeLoggerOptions.File"/>, configuration section
/// <c>TjiddeLogger:File</c>). Off by default.
/// </summary>
/// <remarks>
/// Files are named <c>{FileNamePrefix}[-{period}][_{sequence}].log</c>, for example <c>ai-worker-2026-12-03.log</c>
/// and, after the size limit was reached, <c>ai-worker-2026-12-03_001.log</c>. On every write the sink decides which
/// file the entry belongs to, from the entry's timestamp and the current file size; there is no timer, so short-lived
/// processes (cron jobs) roll over correctly and a new run continues in the current file of its period.
/// </remarks>
public sealed class TjiddeFileLoggerOptions
{
    /// <summary>
    /// Whether entries are written to files.
    /// Default: false.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The directory for the log files; created when it does not exist. A relative path is relative to
    /// <see cref="AppContext.BaseDirectory"/> (the application's directory, not the working directory).
    /// Required when <see cref="Enabled"/> is set.
    /// </summary>
    public string? Directory { get; set; }

    /// <summary>
    /// The start of every file name, for example <c>ai-worker</c>. Give every application its own prefix.
    /// Retention only ever deletes files that match this prefix and the naming pattern.
    /// Default: log.
    /// </summary>
    public string FileNamePrefix { get; set; } = "log";

    /// <summary>
    /// Whether entries are also written to the console while the file sink is enabled. Entries go to the console only
    /// when both this and <see cref="TjiddeLoggerOptions.WriteToConsole"/> are set.
    /// Default: true.
    /// </summary>
    public bool WriteToConsole { get; set; } = true;

    /// <summary>
    /// How often a new file is started.
    /// Default: <see cref="Options.RollingInterval.Day"/>.
    /// </summary>
    public RollingInterval RollingInterval { get; set; } = RollingInterval.Day;

    /// <summary>
    /// The maximum size of one file in bytes. When an entry would make the file larger, it goes to a new file with
    /// the next sequence number (<c>_001</c>, <c>_002</c>, ...) within the same period. An entry larger than the limit
    /// is still written, to an empty file. <see langword="null"/> means no limit.
    /// Default: null.
    /// </summary>
    public long? MaxFileSizeBytes { get; set; }

    /// <summary>
    /// Whether the period in the file name is determined in UTC (<see langword="true"/>) or in local time
    /// (<see langword="false"/>). <see langword="null"/> follows <see cref="TjiddeLoggerOptions.UseUtcTimestamp"/>,
    /// so the file name matches the timestamps in the lines.
    /// Default: null.
    /// </summary>
    public bool? UseUtcForFileNames { get; set; }

    /// <summary>
    /// Files that were last written longer ago than this are deleted. <see langword="null"/> means no age limit.
    /// Default: null.
    /// </summary>
    public TimeSpan? RetainedFileMaxAge { get; set; }

    /// <summary>
    /// The maximum number of files kept, the current file included; the oldest are deleted first.
    /// <see langword="null"/> means no limit.
    /// Default: null.
    /// </summary>
    public int? RetainedFileCountLimit { get; set; }

    /// <summary>
    /// The maximum total size in bytes of all files kept, the current file included; the oldest are deleted first.
    /// The current file is never deleted, even when it alone is larger. <see langword="null"/> means no limit.
    /// Default: null.
    /// </summary>
    public long? RetainedTotalSizeBytes { get; set; }
}
