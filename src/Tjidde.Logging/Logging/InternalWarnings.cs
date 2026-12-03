namespace Tjidde.Logging.Logging;

/// <summary>
/// Reports problems of the logger itself (a log file that cannot be written, old files that cannot be deleted) on
/// standard error, outside the regular log output. Never throws.
/// </summary>
internal static class InternalWarnings
{
    public static void Write(string message)
    {
        try
        {
            Console.Error.WriteLine($"[Tjidde.Logging] WARNING: {message}");
        }
        catch (Exception)
        {
            // Logging must never crash the application, not even when standard error is closed.
        }
    }
}
