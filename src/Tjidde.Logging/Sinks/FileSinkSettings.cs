using Microsoft.Extensions.Options;
using Tjidde.Logging.Options;

namespace Tjidde.Logging.Sinks;

/// <summary>
/// The validated, immutable file settings derived from <see cref="TjiddeFileLoggerOptions"/>. Compared by value, so
/// an options reload that leaves the file settings unchanged keeps the current file open.
/// </summary>
internal sealed record FileSinkSettings(
    string Directory,
    string FileNamePrefix,
    RollingInterval RollingInterval,
    long? MaxFileSizeBytes,
    bool UseUtc,
    bool WriteToConsole,
    TimeSpan? RetainedFileMaxAge,
    int? RetainedFileCountLimit,
    long? RetainedTotalSizeBytes)
{
    public const string FileExtension = ".log";

    public bool HasRetention => RetainedFileMaxAge is not null || RetainedFileCountLimit is not null || RetainedTotalSizeBytes is not null;

    /// <summary>
    /// The settings for <paramref name="options"/>, or <see langword="null"/> when the file sink is disabled.
    /// </summary>
    /// <exception cref="OptionsValidationException">The options are invalid; the message lists every problem.</exception>
    public static FileSinkSettings? Create(TjiddeLoggerOptions options)
    {
        var file = options.File;
        if (file is null)
            return null;

        var failures = Validate(file);
        if (failures.Count > 0)
            throw new OptionsValidationException(Microsoft.Extensions.Options.Options.DefaultName, typeof(TjiddeLoggerOptions), failures);

        if (!file.Enabled)
            return null;

        return new FileSinkSettings(
            Path.GetFullPath(file.Directory!, AppContext.BaseDirectory),
            file.FileNamePrefix,
            file.RollingInterval,
            file.MaxFileSizeBytes,
            file.UseUtcForFileNames ?? options.UseUtcTimestamp,
            file.WriteToConsole,
            file.RetainedFileMaxAge,
            file.RetainedFileCountLimit,
            file.RetainedTotalSizeBytes);
    }

    /// <summary>
    /// Every problem with <paramref name="file"/>. Limits are checked always; directory and prefix only when the
    /// sink is enabled.
    /// </summary>
    internal static List<string> Validate(TjiddeFileLoggerOptions file)
    {
        var failures = new List<string>();
        const string section = "TjiddeLogger:File";

        if (!Enum.IsDefined(file.RollingInterval))
            failures.Add($"{section}:RollingInterval '{file.RollingInterval}' is not valid. Use None, Hour, Day, Week or Month.");
        if (file.MaxFileSizeBytes is <= 0)
            failures.Add($"{section}:MaxFileSizeBytes must be greater than 0 (or empty for no limit), but is {file.MaxFileSizeBytes}.");
        if (file.RetainedFileMaxAge is { } maxAge && maxAge <= TimeSpan.Zero)
            failures.Add($"{section}:RetainedFileMaxAge must be greater than 0 (or empty for no limit), but is {maxAge}.");
        if (file.RetainedFileCountLimit is < 1)
            failures.Add($"{section}:RetainedFileCountLimit must be at least 1 (or empty for no limit), but is {file.RetainedFileCountLimit}.");
        if (file.RetainedTotalSizeBytes is <= 0)
            failures.Add($"{section}:RetainedTotalSizeBytes must be greater than 0 (or empty for no limit), but is {file.RetainedTotalSizeBytes}.");

        if (!file.Enabled)
            return failures;

        if (string.IsNullOrWhiteSpace(file.Directory))
        {
            failures.Add($"{section}:Directory is required when {section}:Enabled is true.");
        }
        else
        {
            try
            {
                Path.GetFullPath(file.Directory, AppContext.BaseDirectory);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                failures.Add($"{section}:Directory '{file.Directory}' is not a valid path: {exception.Message}");
            }
        }

        if (string.IsNullOrWhiteSpace(file.FileNamePrefix))
            failures.Add($"{section}:FileNamePrefix is required when {section}:Enabled is true.");
        else if (file.FileNamePrefix.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                 || file.FileNamePrefix.IndexOfAny(['/', '\\', ':', '*', '?']) >= 0)
            failures.Add($"{section}:FileNamePrefix '{file.FileNamePrefix}' contains characters that are not allowed in a file name.");

        return failures;
    }
}
