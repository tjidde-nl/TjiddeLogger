using System.Collections.Concurrent;
using Tjidde.Logging.Sinks;

namespace Tjidde.Logging.Logging;

/// <summary>
/// Writes rendered log lines to the console and, when the file sink is enabled, to the log file, on a dedicated
/// background thread, so logging calls never block on console or file I/O. Lines are written in the order they were
/// logged and never interleave. Pending lines are flushed (and the file closed) when the processor is disposed or the
/// process exits, so the last line of a short-lived process is never lost.
/// </summary>
internal sealed class ConsoleLogProcessor : IDisposable
{
    private const int MaxQueueLength = 2500;
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromMilliseconds(1500);

    // Shared by all processors so multiple providers never interleave lines or colors.
    private static readonly object ConsoleLock = new();

    private readonly BlockingCollection<LogLine> _queue = new(MaxQueueLength);
    private readonly RollingFileWriter? _fileWriter;
    private readonly Thread _thread;
    private readonly object _progressLock = new();
    private long _enqueued;
    private long _processed;

    public ConsoleLogProcessor()
        : this(fileWriter: null)
    {
    }

    /// <summary>
    /// Creates a processor that also writes to <paramref name="fileWriter"/>; it is disposed with the processor,
    /// after the pending lines were written.
    /// </summary>
    public ConsoleLogProcessor(RollingFileWriter? fileWriter)
    {
        _fileWriter = fileWriter;
        _thread = new Thread(ProcessQueue)
        {
            IsBackground = true,
            Name = "Tjidde.Logging console writer"
        };
        _thread.Start();
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    /// <summary>
    /// Queues a line for writing. Blocks only when the queue is full (back-pressure instead of dropping logs).
    /// After disposal, lines are written synchronously so nothing is lost.
    /// </summary>
    public void Enqueue(string text, ConsoleColor? color)
        => Enqueue(new LogLine(Console.Out, text, color, ToConsole: true, File: null, default));

    /// <summary>
    /// Queues a line for the console (when <paramref name="toConsole"/> is set) and the file (when
    /// <paramref name="file"/> is set). <paramref name="timestamp"/> decides which file the line goes to.
    /// When the file cannot be written, the line goes to the console instead.
    /// </summary>
    public void Enqueue(string text, ConsoleColor? color, bool toConsole, FileSinkSettings? file, DateTimeOffset timestamp)
    {
        if (!toConsole && (file is null || _fileWriter is null))
            return;

        // Capture the target now, so output goes where Console.Out pointed when the entry was logged.
        Enqueue(new LogLine(Console.Out, text, color, toConsole, _fileWriter is null ? null : file, timestamp));
    }

    /// <summary>
    /// Applies new file settings on the writer thread: creates the directory and removes old files according to
    /// the retention settings. Called when the provider starts and when the file options change.
    /// </summary>
    public void PrepareFile(FileSinkSettings file)
    {
        if (_fileWriter is not null)
            Enqueue(new LogLine(Console.Out, Text: null, Color: null, ToConsole: false, file, default));
    }

    private void Enqueue(LogLine line)
    {
        Interlocked.Increment(ref _enqueued);

        if (!_queue.IsAddingCompleted)
        {
            try
            {
                _queue.Add(line);
                return;
            }
            catch (InvalidOperationException)
            {
                // Adding was completed concurrently by Dispose; fall back to a synchronous write.
            }
        }

        Write(line);
        MarkProcessed();
    }

    /// <summary>
    /// Blocks until every line queued before this call has been written, or the timeout elapses.
    /// </summary>
    /// <returns><c>true</c> if all lines were written within the timeout.</returns>
    public bool Flush(TimeSpan timeout)
    {
        var target = Interlocked.Read(ref _enqueued);
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;

        lock (_progressLock)
        {
            while (Interlocked.Read(ref _processed) < target)
            {
                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                    return false;

                Monitor.Wait(_progressLock, TimeSpan.FromMilliseconds(remaining));
            }
        }

        return true;
    }

    public void Dispose()
    {
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        _queue.CompleteAdding();
        _thread.Join(ShutdownTimeout);

        // Closes the file; a line logged after this still reaches it (the writer reopens and closes the file).
        _fileWriter?.Dispose();
    }

    private void OnProcessExit(object? sender, EventArgs e) => Dispose();

    private void ProcessQueue()
    {
        foreach (var line in _queue.GetConsumingEnumerable())
        {
            Write(line);
            MarkProcessed();
        }
    }

    private void MarkProcessed()
    {
        Interlocked.Increment(ref _processed);
        lock (_progressLock)
            Monitor.PulseAll(_progressLock);
    }

    private void Write(LogLine line)
    {
        if (line.File is { } file && _fileWriter is not null)
        {
            if (line.Text is null)
            {
                _fileWriter.Prepare(file);
                return;
            }

            // A line that cannot go to the file goes to the console instead, so it is never lost.
            if (!_fileWriter.Write(file, line.Timestamp, line.Text) && !line.ToConsole)
                WriteToConsole(line);
        }

        if (line.ToConsole)
            WriteToConsole(line);
    }

    private static void WriteToConsole(LogLine line)
    {
        try
        {
            lock (ConsoleLock)
            {
                // Skip colors when output is redirected (files, pipes, containers).
                if (line.Color is not { } color || Console.IsOutputRedirected)
                {
                    line.Target.WriteLine(line.Text);
                    return;
                }

                var originalColor = Console.ForegroundColor;
                try
                {
                    Console.ForegroundColor = color;
                    line.Target.WriteLine(line.Text);
                }
                finally
                {
                    Console.ForegroundColor = originalColor;
                }
            }
        }
        catch (Exception)
        {
            // Logging must never crash the application, e.g. when the output writer was closed.
        }
    }

    /// <summary>A line to write; <see cref="Text"/> is <see langword="null"/> for a file preparation request.</summary>
    private readonly record struct LogLine(
        TextWriter Target,
        string? Text,
        ConsoleColor? Color,
        bool ToConsole,
        FileSinkSettings? File,
        DateTimeOffset Timestamp);
}
