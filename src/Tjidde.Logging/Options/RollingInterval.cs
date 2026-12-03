namespace Tjidde.Logging.Options;

/// <summary>
/// How often the file sink starts a new log file. The period is part of the file name.
/// </summary>
public enum RollingInterval
{
    /// <summary>One file without a period in its name, for example <c>ai-worker.log</c>.</summary>
    None = 0,

    /// <summary>A new file every hour, for example <c>ai-worker-2026-12-03-14.log</c>.</summary>
    Hour = 1,

    /// <summary>A new file every day, for example <c>ai-worker-2026-12-03.log</c>.</summary>
    Day = 2,

    /// <summary>A new file every ISO-8601 week (starting on Monday), for example <c>ai-worker-2026-W49.log</c>.</summary>
    Week = 3,

    /// <summary>A new file every month, for example <c>ai-worker-2026-12.log</c>.</summary>
    Month = 4
}
