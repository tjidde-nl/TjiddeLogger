using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tjidde.Logging.Extensions;
using Tjidde.Logging.Formatting;
using Tjidde.Logging.Logging;
using Tjidde.Logging.Masking;
using Tjidde.Logging.Options;
using Xunit;

namespace Tjidde.Logging.Tests;

/// <summary>
/// Prefix matching of <see cref="TjiddeLoggerOptions.CategoryMinimumLevels"/> (like <c>Logging:LogLevel</c>: the
/// longest prefix wins, <c>Default</c> is the fallback) and the opt-in <see cref="TjiddeLoggerOptions.ApplyRecommendedFilters"/>.
/// </summary>
#pragma warning disable CS0618 // Obsolete MinimumLevel/CategoryMinimumLevels: verifies the legacy filter still works
[Collection("ConsoleOutput")]
public sealed class CategoryFilterTests
{
    private const string EfCommand = "Microsoft.EntityFrameworkCore.Database.Command";

    private static LogLevel Resolve(TjiddeLoggerOptions options, string category)
    {
        using var configuration = new TjiddeLoggerConfiguration(
            options,
            new SensitiveDataMasker(options.MaskPlaceholder, options.AdditionalSensitiveKeys),
            new ExceptionFormatter());
        return configuration.ResolveMinimumLevel(category);
    }

    private static TjiddeLoggerOptions WithLevels(params (string Key, LogLevel Level)[] levels)
    {
        var options = new TjiddeLoggerOptions();
        foreach (var (key, level) in levels)
            options.CategoryMinimumLevels[key] = level;
        return options;
    }

    [Fact]
    public void Defaults_MinimumLevelIsTrace_AndRecommendedFiltersOff()
    {
        var options = new TjiddeLoggerOptions();

        options.MinimumLevel.Should().Be(LogLevel.Trace);
        options.ApplyRecommendedFilters.Should().BeFalse();
        Resolve(options, EfCommand).Should().Be(LogLevel.Trace, "without the opt-in nothing changes for existing users");
    }

    [Theory]
    [InlineData("My.App.Service.Inner", LogLevel.Error)]   // longest prefix "My.App.Service"
    [InlineData("My.App.Service", LogLevel.Error)]         // exact match
    [InlineData("My.App.Other", LogLevel.Warning)]         // shorter prefix "My.App"
    [InlineData("My.Application", LogLevel.Information)]   // "My.App" is not a namespace prefix of "My.Application"
    [InlineData("Other.Thing", LogLevel.Information)]      // Default
    public void CategoryMinimumLevels_LongestPrefixWins_DefaultIsFallback(string category, LogLevel expected)
    {
        var options = WithLevels(
            ("Default", LogLevel.Information),
            ("My.App", LogLevel.Warning),
            ("My.App.Service", LogLevel.Error));

        Resolve(options, category).Should().Be(expected);
    }

    [Fact]
    public void CategoryMinimumLevels_WithoutDefault_FallsBackToMinimumLevel()
    {
        var options = WithLevels(("My.App", LogLevel.Error));
        options.MinimumLevel = LogLevel.Debug;

        Resolve(options, "Other").Should().Be(LogLevel.Debug);
        Resolve(options, "My.App.X").Should().Be(LogLevel.Error);
    }

    [Theory]
    [InlineData(EfCommand)]
    [InlineData("Microsoft.EntityFrameworkCore")]
    [InlineData("Microsoft.AspNetCore.Hosting.Diagnostics")]
    [InlineData("System.Net.Http.HttpClient.Default.LogicalHandler")]
    public void RecommendedFilters_PutFrameworkCategoriesOnWarning(string category)
    {
        var options = new TjiddeLoggerOptions().UseRecommendedFilters();

        Resolve(options, category).Should().Be(LogLevel.Warning);
    }

    [Theory]
    [InlineData("My.App.Service")]
    [InlineData("Microsoft.Extensions.Hosting.Internal.Host")]
    [InlineData("Microsoft.EntityFrameworkCoreX")]
    public void RecommendedFilters_LeaveOtherCategoriesAlone(string category)
    {
        var options = new TjiddeLoggerOptions().UseRecommendedFilters();

        Resolve(options, category).Should().Be(LogLevel.Trace);
    }

    [Fact]
    public void RecommendedFilters_ExplicitCategoryLevelTakesPrecedence()
    {
        var options = WithLevels(("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Debug), ("Microsoft.AspNetCore", LogLevel.Error));
        options.UseRecommendedFilters();

        Resolve(options, EfCommand).Should().Be(LogLevel.Debug, "the user's level for the category wins");
        Resolve(options, "Microsoft.EntityFrameworkCore.Infrastructure").Should().Be(LogLevel.Warning);
        Resolve(options, "Microsoft.AspNetCore.Routing").Should().Be(LogLevel.Error);
    }

    [Fact]
    public void RecommendedFilters_NeverMoreVerboseThanTheFallback()
    {
        var options = WithLevels(("Default", LogLevel.Error));
        options.UseRecommendedFilters();

        Resolve(options, EfCommand).Should().Be(LogLevel.Error);
    }

    [Fact]
    public void RecommendedFilters_CanBeBoundFromConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TjiddeLogger:ApplyRecommendedFilters"] = "true" })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddTjiddeLogger(configuration));
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<TjiddeLoggerOptions>>().Value.ApplyRecommendedFilters.Should().BeTrue();
    }

    [Theory]
    [InlineData(LogLevel.Debug, new[] { "warning", "error" })]       // framework filter looser: recommended Warning wins
    [InlineData(LogLevel.Error, new[] { "error" })]                  // framework filter stricter: Error wins
    public void RecommendedFilters_WithFrameworkFilter_StricterWins(LogLevel frameworkLevel, string[] expected)
    {
        var original = Console.Out;
        using var writer = new StringWriter();
        Console.SetOut(writer);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging(builder =>
            {
                builder.SetMinimumLevel(LogLevel.Trace);
                builder.AddFilter("Microsoft.EntityFrameworkCore", frameworkLevel);
                builder.AddTjiddeLogger(o => o.UseRecommendedFilters());
            });

            using (var provider = services.BuildServiceProvider())
            {
                var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(EfCommand);
                logger.LogDebug("debug");
                logger.LogInformation("information");
                logger.LogWarning("warning");
                logger.LogError("error");
            }
        }
        finally
        {
            Console.SetOut(original);
        }

        var messages = writer.ToString()
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line[(line.LastIndexOf(": ", StringComparison.Ordinal) + 2)..]);
        messages.Should().Equal(expected);
    }
}
#pragma warning restore CS0618
