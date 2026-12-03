using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tjidde.Logging.Context;
using Tjidde.Logging.Extensions;
using Tjidde.Logging.Logging;
using Tjidde.Logging.Masking;
using Tjidde.Logging.Options;
using Xunit;

namespace Tjidde.Logging.Tests;

/// <summary>
/// The file sink: same lines and masking as the console, rotation by time and size without a timer, retention,
/// flushing on dispose, concurrent writers and failures that never reach the application.
/// </summary>
[Collection("ConsoleOutput")]
public sealed class FileSinkTests : IDisposable
{
    private const string Prefix = "ai-worker";
    private const string Category = "My.App.Worker";

    // 23:59:30 on 3 December 2026; the fake clock's local time zone is UTC unless a test sets another.
    private static readonly DateTimeOffset BeforeMidnight = new(2026, 12, 3, 23, 59, 30, TimeSpan.Zero);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "tjidde-file-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private TjiddeLoggerOptions FileOptions(Action<TjiddeFileLoggerOptions>? configure = null)
    {
        var options = new TjiddeLoggerOptions();
        options.File.Enabled = true;
        options.File.Directory = _directory;
        options.File.FileNamePrefix = Prefix;
        options.File.WriteToConsole = false;
        configure?.Invoke(options.File);
        return options;
    }

    private static TjiddeLoggerProvider CreateProvider(TjiddeLoggerOptions options, TimeProvider clock)
        => new(new TestOptionsMonitor(options), new AsyncLocalCustomerContextAccessor(), new MaskedKeysStore(), clock);

    /// <summary>Logs with a provider that is disposed afterwards, as at the end of a short run.</summary>
    private static void Run(TjiddeLoggerOptions options, TimeProvider clock, Action<ILogger> log)
    {
        using var provider = CreateProvider(options, clock);
        log(provider.CreateLogger(Category));
    }

    private string FilePath(string name) => Path.Combine(_directory, name);

    private string[] FileNames()
        => Directory.Exists(_directory)
            ? Directory.GetFiles(_directory).Select(path => Path.GetFileName(path)).OrderBy(name => name, StringComparer.Ordinal).ToArray()
            : [];

    private string[] ReadLines(string name) => File.ReadAllLines(FilePath(name));

    private static string MessageOf(string line) => line[(line.LastIndexOf(": ", StringComparison.Ordinal) + 2)..];

    private string CreateOldFile(string name, DateTimeOffset lastWrite, int size = 10)
    {
        Directory.CreateDirectory(_directory);
        var path = FilePath(name);
        File.WriteAllText(path, new string('x', size));
        File.SetLastWriteTimeUtc(path, lastWrite.UtcDateTime);
        return path;
    }

    private static (string Out, string Error) CaptureConsole(Action action)
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            action();
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }

        return (output.ToString(), error.ToString());
    }

    [Fact]
    public void Defaults_FileSinkIsOff()
    {
        var file = new TjiddeLoggerOptions().File;

        file.Enabled.Should().BeFalse();
        file.WriteToConsole.Should().BeTrue();
        file.MaxFileSizeBytes.Should().BeNull();
        file.RetainedFileMaxAge.Should().BeNull();
        file.RetainedFileCountLimit.Should().BeNull();
        file.RetainedTotalSizeBytes.Should().BeNull();
    }

    [Fact]
    public void File_GetsTheSameLinesAsTheConsole()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);
        var options = FileOptions(file => file.WriteToConsole = true);

        var (console, _) = CaptureConsole(() => Run(options, clock, logger =>
        {
            logger.LogInformation("Processed {Count} items", 3);
            logger.LogWarning("Slow run");
        }));

        var consoleLines = console.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        ReadLines("ai-worker-2026-12-03.log").Should().Equal(consoleLines);
        consoleLines.Should().HaveCount(2);
    }

    [Fact]
    public void File_WriteToConsoleFalse_WritesOnlyToTheFile()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);

        var (console, _) = CaptureConsole(() => Run(FileOptions(), clock, logger => logger.LogInformation("only in the file")));

        console.Should().BeEmpty();
        ReadLines("ai-worker-2026-12-03.log").Should().ContainSingle().Which.Should().EndWith("only in the file");
    }

    [Fact]
    public void File_IsMaskedLikeTheConsole()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);

        Run(FileOptions(), clock, logger =>
        {
            logger.LogInformation("Login with {Password}", "hunter2-secret");
            logger.LogInformation("Connection string password=hunter2-secret;");
        });

        var content = File.ReadAllText(FilePath("ai-worker-2026-12-03.log"));
        content.Should().NotContain("hunter2-secret");
        content.Should().Contain("[REDACTED]");
    }

    [Fact]
    public void File_RespectsTheFilters()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);
        var options = FileOptions().UseRecommendedFilters();

        using (var provider = CreateProvider(options, clock))
        {
            provider.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command").LogInformation("SELECT 1");
            provider.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command").LogWarning("slow query");
            provider.CreateLogger(Category).LogInformation("app line");
        }

        ReadLines("ai-worker-2026-12-03.log").Select(MessageOf).Should().Equal("slow query", "app line");
    }

    [Fact]
    public void Dispose_FlushesTheLastLine()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);

        Run(FileOptions(), clock, logger =>
        {
            for (var i = 0; i < 2000; i++)
                logger.LogInformation("line {Index}", i);
            logger.LogInformation("last line");
        });

        var lines = ReadLines("ai-worker-2026-12-03.log");
        lines.Should().HaveCount(2001);
        lines[^1].Should().EndWith("last line");
    }

    [Fact]
    public void NewRun_ContinuesInTheFileOfTheCurrentPeriod()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);

        Run(FileOptions(), clock, logger => logger.LogInformation("first run"));
        Run(FileOptions(), clock, logger => logger.LogInformation("second run"));

        FileNames().Should().Equal("ai-worker-2026-12-03.log");
        ReadLines("ai-worker-2026-12-03.log").Select(MessageOf).Should().Equal("first run", "second run");
    }

    [Fact]
    public void RollingDay_StartsANewFileAfterMidnight_WithoutATimer()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);

        Run(FileOptions(), clock, logger =>
        {
            logger.LogInformation("before midnight");
            clock.Advance(TimeSpan.FromMinutes(1));
            logger.LogInformation("after midnight");
        });

        FileNames().Should().Equal("ai-worker-2026-12-03.log", "ai-worker-2026-12-04.log");
        ReadLines("ai-worker-2026-12-03.log").Select(MessageOf).Should().Equal("before midnight");
        ReadLines("ai-worker-2026-12-04.log").Select(MessageOf).Should().Equal("after midnight");
    }

    [Theory]
    [InlineData(RollingInterval.None, "ai-worker.log")]
    [InlineData(RollingInterval.Hour, "ai-worker-2026-12-03-23.log")]
    [InlineData(RollingInterval.Day, "ai-worker-2026-12-03.log")]
    [InlineData(RollingInterval.Week, "ai-worker-2026-W49.log")]
    [InlineData(RollingInterval.Month, "ai-worker-2026-12.log")]
    public void RollingInterval_DeterminesTheFileName(RollingInterval interval, string expected)
    {
        var clock = new FakeTimeProvider(BeforeMidnight);

        Run(FileOptions(file => file.RollingInterval = interval), clock, logger => logger.LogInformation("entry"));

        FileNames().Should().Equal(expected);
    }

    [Theory]
    [InlineData(false, null, "ai-worker-2026-12-04.log")]   // local time (+02:00), like the timestamps
    [InlineData(true, null, "ai-worker-2026-12-03.log")]    // UseUtcTimestamp: UTC, like the timestamps
    [InlineData(false, true, "ai-worker-2026-12-03.log")]   // explicitly UTC
    [InlineData(true, false, "ai-worker-2026-12-04.log")]   // explicitly local
    public void FileNamePeriod_FollowsTheTimestampTimeZone_UnlessSet(bool useUtcTimestamp, bool? useUtcForFileNames, string expected)
    {
        // 23:30 UTC is 01:30 the next day at +02:00
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 3, 23, 30, 0, TimeSpan.Zero));
        clock.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("Tjidde.Test+02", TimeSpan.FromHours(2), "Test +02:00", "Test +02:00"));
        var options = FileOptions(file => file.UseUtcForFileNames = useUtcForFileNames);
        options.UseUtcTimestamp = useUtcTimestamp;

        Run(options, clock, logger => logger.LogInformation("entry"));

        FileNames().Should().Equal(expected);
    }

    [Fact]
    public void MaxFileSize_StartsNumberedFiles_AndKeepsEveryLine()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);
        const long maxSize = 200;

        Run(FileOptions(file => file.MaxFileSizeBytes = maxSize), clock, logger =>
        {
            for (var i = 0; i < 12; i++)
                logger.LogInformation("size entry {Index:00}", i);
        });

        var names = FileNames();
        names.Should().HaveCountGreaterThan(2);
        names[0].Should().Be("ai-worker-2026-12-03.log");
        names[1].Should().Be("ai-worker-2026-12-03_001.log");
        names[2].Should().Be("ai-worker-2026-12-03_002.log");
        names.Should().OnlyContain(name => new FileInfo(FilePath(name)).Length <= maxSize);

        var all = names.SelectMany(ReadLines).Select(MessageOf);
        all.Should().Equal(Enumerable.Range(0, 12).Select(i => $"size entry {i:00}"));
    }

    [Fact]
    public void MaxFileSize_NewRunContinuesInTheNewestNumberedFile()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);
        var options = FileOptions(file => file.MaxFileSizeBytes = 200);

        Run(options, clock, logger =>
        {
            for (var i = 0; i < 5; i++)
                logger.LogInformation("first run {Index}", i);
        });
        var before = FileNames();

        Run(options, clock, logger => logger.LogInformation("second run"));

        var after = FileNames();
        var newest = after[after.Length - 1];
        after.Length.Should().BeInRange(before.Length, before.Length + 1, "the run continues in the newest file, or starts the next when it is full");
        ReadLines(newest).Select(MessageOf).Last().Should().Be("second run");
        after.SelectMany(ReadLines).Count(line => line.EndsWith("second run", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public void DayAndSize_Combined_NumbersPerDay()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);

        Run(FileOptions(file => file.MaxFileSizeBytes = 150), clock, logger =>
        {
            for (var i = 0; i < 4; i++)
                logger.LogInformation("day one {Index}", i);
            clock.Advance(TimeSpan.FromMinutes(1));
            for (var i = 0; i < 4; i++)
                logger.LogInformation("day two {Index}", i);
        });

        var names = FileNames();
        names.Should().Contain("ai-worker-2026-12-03.log").And.Contain("ai-worker-2026-12-03_001.log");
        names.Should().Contain("ai-worker-2026-12-04.log").And.Contain("ai-worker-2026-12-04_001.log");
        names.Where(n => n.Contains("2026-12-03", StringComparison.Ordinal)).SelectMany(ReadLines).Select(MessageOf)
            .Should().Equal(Enumerable.Range(0, 4).Select(i => $"day one {i}"));
        names.Where(n => n.Contains("2026-12-04", StringComparison.Ordinal)).SelectMany(ReadLines).Select(MessageOf)
            .Should().Equal(Enumerable.Range(0, 4).Select(i => $"day two {i}"));
    }

    [Fact]
    public void Retention_ByAge_DeletesOldFilesAtStartup()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);
        var old = CreateOldFile("ai-worker-2026-10-01.log", BeforeMidnight.AddDays(-40));
        var recent = CreateOldFile("ai-worker-2026-11-30.log", BeforeMidnight.AddDays(-3));

        // Startup alone, without logging, applies retention.
        using (CreateProvider(FileOptions(file => file.RetainedFileMaxAge = TimeSpan.FromDays(30)), clock))
        {
        }

        File.Exists(old).Should().BeFalse();
        File.Exists(recent).Should().BeTrue();
    }

    [Fact]
    public void Retention_ByAge_RunsAgainAfterRotation()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);
        var old = CreateOldFile("ai-worker-2026-11-04.log", BeforeMidnight.AddDays(-29));
        var options = FileOptions(file => file.RetainedFileMaxAge = TimeSpan.FromDays(30));

        Run(options, clock, logger =>
        {
            logger.LogInformation("day one");
            File.Exists(old).Should().BeTrue("the file is not older than 30 days yet");

            clock.Advance(TimeSpan.FromDays(2));
            logger.LogInformation("two days later");
        });

        File.Exists(old).Should().BeFalse("the rotation to the new day applied retention again");
        FileNames().Should().Contain("ai-worker-2026-12-05.log");
    }

    [Fact]
    public void Retention_ByCount_KeepsTheNewestFiles_IncludingTheActiveOne()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);
        for (var day = 1; day <= 5; day++)
            CreateOldFile($"ai-worker-2026-11-0{day}.log", BeforeMidnight.AddDays(-30 + day));

        Run(FileOptions(file => file.RetainedFileCountLimit = 3), clock, logger => logger.LogInformation("today"));

        FileNames().Should().Equal("ai-worker-2026-11-04.log", "ai-worker-2026-11-05.log", "ai-worker-2026-12-03.log");
    }

    [Fact]
    public void Retention_ByTotalSize_DeletesTheOldestFirst()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);
        CreateOldFile("ai-worker-2026-11-01.log", BeforeMidnight.AddDays(-3), size: 100);
        CreateOldFile("ai-worker-2026-11-02.log", BeforeMidnight.AddDays(-2), size: 100);
        CreateOldFile("ai-worker-2026-11-03.log", BeforeMidnight.AddDays(-1), size: 100);

        // Startup: no active file yet, 300 bytes, limit 250: the oldest goes.
        using (CreateProvider(FileOptions(file => file.RetainedTotalSizeBytes = 250), clock))
        {
        }

        FileNames().Should().Equal("ai-worker-2026-11-02.log", "ai-worker-2026-11-03.log");
    }

    [Fact]
    public void Retention_NeverTouchesOtherFiles()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);
        var longAgo = BeforeMidnight.AddYears(-1);
        string[] foreign =
        [
            "other-app-2026-01-01.log",
            "ai-worker-notes.log",
            "ai-worker-2026-01-01.log.gz",
            "ai-worker-2026-01-01.txt",
            "ai-workers-2026-01-01.log",
            "ai-worker-2026-01-01_backup.log",
            "AI-WORKER-2026-01-01.LOG.bak"
        ];
        foreach (var name in foreign)
            CreateOldFile(name, longAgo);
        var own = CreateOldFile("ai-worker-2026-01-01_003.log", longAgo);

        Run(FileOptions(file =>
        {
            file.RetainedFileMaxAge = TimeSpan.FromDays(1);
            file.RetainedFileCountLimit = 1;
        }), clock, logger => logger.LogInformation("today"));

        File.Exists(own).Should().BeFalse();
        foreach (var name in foreign)
            File.Exists(FilePath(name)).Should().BeTrue($"{name} does not belong to this prefix");
        File.Exists(FilePath("ai-worker-2026-12-03.log")).Should().BeTrue("the active file is never deleted");
    }

    [Fact]
    public async Task TwoProviders_OnTheSameFile_NeverBreakLines()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);
        const int perWriter = 1500;
        var linePattern = new Regex(@"^\d{4}-\d{2}-\d{2}: \d{2}:\d{2}:\d{2}: \[INFORMATION\] Class=>Worker: writer (A|B) line \d+ x+$");
        var padding = new string('x', 200);

        using (var first = CreateProvider(FileOptions(), clock))
        using (var second = CreateProvider(FileOptions(), clock))
        {
            var a = Task.Run(() =>
            {
                var logger = first.CreateLogger(Category);
                for (var i = 0; i < perWriter; i++)
                    logger.LogInformation("writer A line {Index} {Padding}", i, padding);
            });
            var b = Task.Run(() =>
            {
                var logger = second.CreateLogger(Category);
                for (var i = 0; i < perWriter; i++)
                    logger.LogInformation("writer B line {Index} {Padding}", i, padding);
            });
            await Task.WhenAll(a, b);
        }

        var lines = ReadLines("ai-worker-2026-12-03.log");
        lines.Should().HaveCount(2 * perWriter);
        lines.Should().OnlyContain(line => linePattern.IsMatch(line));
        lines.Count(line => line.Contains("writer A", StringComparison.Ordinal)).Should().Be(perWriter);
        lines.Count(line => line.Contains("writer B", StringComparison.Ordinal)).Should().Be(perWriter);
    }

    [Fact]
    public void UnwritableDirectory_DoesNotThrow_FallsBackToTheConsole_WithOneWarning()
    {
        var clock = new FakeTimeProvider(BeforeMidnight);

        // A file where the directory should be: the directory can never be created.
        Directory.CreateDirectory(_directory);
        var blocked = FilePath("not-a-directory");
        File.WriteAllText(blocked, "x");
        var options = FileOptions(file => file.Directory = Path.Combine(blocked, "logs"));

        var (console, error) = CaptureConsole(() =>
        {
            var act = () => Run(options, clock, logger =>
            {
                logger.LogInformation("first entry");
                logger.LogInformation("second entry");
            });
            act.Should().NotThrow();
        });

        console.Should().Contain("first entry").And.Contain("second entry");
        Regex.Matches(error, @"\[Tjidde\.Logging\] WARNING").Should().HaveCount(1);
        error.Should().Contain("cannot write log files");
    }

    [Theory]
    [InlineData(null, "Directory is required")]
    [InlineData("   ", "Directory is required")]
    public void Validation_EnabledWithoutDirectory_FailsAtStartup(string? directory, string expected)
    {
        var options = FileOptions(file => file.Directory = directory);

        var act = () => CreateProvider(options, TimeProvider.System);

        act.Should().Throw<OptionsValidationException>().WithMessage($"*TjiddeLogger:File:{expected}*");
    }

    [Fact]
    public void Validation_ReportsEveryInvalidValue()
    {
        var options = FileOptions(file =>
        {
            file.MaxFileSizeBytes = -1;
            file.RetainedFileCountLimit = 0;
            file.RetainedFileMaxAge = TimeSpan.FromDays(-1);
            file.RetainedTotalSizeBytes = 0;
            file.FileNamePrefix = "bad/prefix";
        });

        var act = () => CreateProvider(options, TimeProvider.System);

        var exception = act.Should().Throw<OptionsValidationException>().Which;
        exception.Failures.Should().HaveCount(5);
        exception.Message.Should().Contain("MaxFileSizeBytes must be greater than 0");
    }

    [Fact]
    public void Validation_ThroughDependencyInjection_FailsWhenTheLoggerFactoryIsResolved()
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddTjiddeLogger(o => o.File.Enabled = true));
        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<ILoggerFactory>().CreateLogger("x");

        act.Should().Throw<OptionsValidationException>().WithMessage("*TjiddeLogger:File:Directory is required*");
    }

    [Fact]
    public void Configuration_BindsTheFileSection()
    {
        // The same keys as the environment variables TjiddeLogger__File__Enabled etc.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TjiddeLogger:File:Enabled"] = "true",
                ["TjiddeLogger:File:Directory"] = _directory,
                ["TjiddeLogger:File:FileNamePrefix"] = "scheduler",
                ["TjiddeLogger:File:WriteToConsole"] = "false",
                ["TjiddeLogger:File:RollingInterval"] = "Hour",
                ["TjiddeLogger:File:MaxFileSizeBytes"] = "20971520",
                ["TjiddeLogger:File:UseUtcForFileNames"] = "true",
                ["TjiddeLogger:File:RetainedFileMaxAge"] = "30.00:00:00",
                ["TjiddeLogger:File:RetainedFileCountLimit"] = "31",
                ["TjiddeLogger:File:RetainedTotalSizeBytes"] = "104857600"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(BeforeMidnight));
        services.AddLogging(builder => builder.AddTjiddeLogger(configuration));

        using (var provider = services.BuildServiceProvider())
        {
            var file = provider.GetRequiredService<IOptions<TjiddeLoggerOptions>>().Value.File;
            file.Enabled.Should().BeTrue();
            file.Directory.Should().Be(_directory);
            file.FileNamePrefix.Should().Be("scheduler");
            file.WriteToConsole.Should().BeFalse();
            file.RollingInterval.Should().Be(RollingInterval.Hour);
            file.MaxFileSizeBytes.Should().Be(20 * 1024 * 1024);
            file.UseUtcForFileNames.Should().BeTrue();
            file.RetainedFileMaxAge.Should().Be(TimeSpan.FromDays(30));
            file.RetainedFileCountLimit.Should().Be(31);
            file.RetainedTotalSizeBytes.Should().Be(100 * 1024 * 1024);

            provider.GetRequiredService<ILoggerFactory>().CreateLogger(Category).LogInformation("bound");
        }

        FileNames().Should().Equal("scheduler-2026-12-03-23.log");
    }
}
