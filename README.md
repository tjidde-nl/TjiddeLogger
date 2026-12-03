# Tjidde.Logging

[![NuGet](https://img.shields.io/nuget/v/Tjidde.Logging.svg)](https://www.nuget.org/packages/Tjidde.Logging)
[![CI](https://github.com/tjidde-nl/TjiddeLogger/actions/workflows/ci.yml/badge.svg)](https://github.com/tjidde-nl/TjiddeLogger/actions/workflows/ci.yml)

A reusable NuGet package for standardized, structured logging in .NET applications.  
Integrates naturally with the Microsoft.Extensions.Logging pipeline.

> **Using an AI coding assistant?** Point it to [AI-INTEGRATION.md](https://github.com/tjidde-nl/TjiddeLogger/blob/main/docs/AI-INTEGRATION.md). The same guide ships inside the NuGet package, at `~/.nuget/packages/tjidde.logging/<version>/AI-INTEGRATION.md` (on Windows: `%UserProfile%\.nuget\packages\tjidde.logging\<version>\AI-INTEGRATION.md`).

---

## Purpose

Tjidde.Logging provides a consistent logging experience across .NET applications — web APIs, workers, background services, and more. It standardizes log output format, enriches entries with customer/tenant context, masks sensitive data, and formats exceptions in a clear and readable way.

---

## Supported .NET Versions

| Version  | Supported |
|----------|-----------|
| .NET 8   | ✅        |
| .NET 9   | ✅        |
| .NET 10  | ✅        |

> Multi-targeting (net8.0;net9.0;net10.0) is configured in the package project and intended for CI builds where all SDKs are available.

---

## Installation

```bash
dotnet add package Tjidde.Logging
```

Or via PackageReference:

```xml
<PackageReference Include="Tjidde.Logging" Version="*" />
```

---

## Usage

### Basic registration

```csharp
services.AddLogging(builder => builder.AddTjiddeLogger());
```

### With options

```csharp
services.AddLogging(builder => builder.AddTjiddeLogger(options =>
{
    options.IncludeScopes = true;
    options.IncludeStackTrace = true;
    options.IncludeInnerExceptions = true;
    options.EnableSensitiveDataMasking = true;
    options.MaskPlaceholder = "[REDACTED]";
    options.AdditionalSensitiveKeys = ["internalToken", "tenantSecret"];
}));
```

### Log levels

Filter log levels with the standard `Logging` section of `appsettings.json`. `Logging:Tjidde:LogLevel` applies to Tjidde.Logging only (the provider alias is `Tjidde`); `Logging:LogLevel` applies to every provider:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning"
    },
    "Tjidde": {
      "LogLevel": {
        "Default": "Information",
        "MyCompany.MyApp.Services.OrderService": "Debug",
        "MyCompany.MyApp.Polling": "Warning"
      }
    }
  }
}
```

In code, `builder.AddFilter<TjiddeLoggerProvider>("MyCompany.MyApp", LogLevel.Debug)` does the same.

`TjiddeLoggerOptions.MinimumLevel` and `CategoryMinimumLevels` (`TjiddeLogger:MinimumLevel`, `TjiddeLogger:CategoryMinimumLevels`) are obsolete and will be removed in a future major version. They still work: the `Logging` filter runs first, then Tjidde's own filter, so an entry must pass both and the stricter level wins. Move these values to `Logging:Tjidde:LogLevel`.

**Defaults:** without any filter Tjidde.Logging writes everything from `Trace` up (`MinimumLevel` is `Trace`), as in every earlier version. In practice `Logging:LogLevel:Default` (usually `Information` in `appsettings.json`) decides what reaches the logger.

#### Recommended framework filters

Entity Framework Core logs every SQL query at `Information`, and ASP.NET Core and `HttpClient` log a few lines per request. `UseRecommendedFilters()` (or `"TjiddeLogger": { "ApplyRecommendedFilters": true }`) puts these categories on `Warning`:

| Category (and everything below it) | Level |
|---|---|
| `Microsoft.EntityFrameworkCore` | `Warning` |
| `Microsoft.AspNetCore` | `Warning` |
| `System.Net.Http` | `Warning` |

```csharp
builder.Logging.AddTjiddeLogger(o => o.UseRecommendedFilters());
```

- It is opt-in; without it nothing changes.
- Categories match by namespace prefix, like `Logging:LogLevel`: the longest prefix wins and `Default` is the fallback (`My.App` matches `My.App.Service`, not `My.Application`).
- A level you set for the category yourself in `CategoryMinimumLevels` always takes precedence, and a recommended level never makes a category more verbose than your `Default`/`MinimumLevel`.
- Like every Tjidde filter it runs after the `Logging` filters (`Logging:LogLevel`, `AddFilter`): an entry must pass both, so the stricter one wins. `Logging:LogLevel:Microsoft.EntityFrameworkCore = Debug` therefore does not bring the SQL back while the recommended filters are on; turn them off for that.
- The filters apply to the console, the log file and the sinks alike.

### Accessors and DI (recommended)

The logger reads the customer context and the runtime masked keys through two DI abstractions: `ICustomerContextAccessor` and `IMaskedKeysAccessor`. For testable code, use these instead of the static classes:

- **Customer context**: register your own `ICustomerContextAccessor` (for example one that reads the HTTP context, see below). In tests, register a fake that returns a fixed value.
- **Masked keys**: call `UseIsolatedMaskedKeys()` and inject `MaskedKeysStore`. Each host (and each test's `ServiceProvider`) gets its own keys; changes apply immediately to that host's existing loggers.

```csharp
services.AddLogging(builder => builder.AddTjiddeLogger().UseIsolatedMaskedKeys());

public sealed class VaultService(MaskedKeysStore maskedKeys)
{
    public void OnSecretLoaded(string secret) => maskedKeys.Add(secret);
}
```

The static `CustomerContext` and `MaskedKeysContext` remain the defaults and are the convenience variant: no DI needed, but `MaskedKeysContext` is shared by every host and test in the process.

### Setting customer context

Use `CustomerContext.Set(...)` at the start of a request, job, or operation. It flows through the async call chain automatically. This works with the default `AsyncLocalCustomerContextAccessor`.

```csharp
// In middleware, a job handler, or service entry point:
CustomerContext.Set("AcmeCorp");

// Later in any service in the same async flow:
_logger.LogInformation("Order placed successfully.");
// Output: 2024-03-17: 14:22:01: [INFORMATION] Class=>OrderService: Client=>AcmeCorp: Order placed successfully.

// Clear when done (optional — AsyncLocal is scoped to the flow):
CustomerContext.Clear();
```

### Custom customer context accessor

For HTTP-based apps you may want to derive the customer from the HTTP context. Implement `ICustomerContextAccessor` and register it before calling `AddTjiddeLogger`:

```csharp
public class HttpCustomerContextAccessor : ICustomerContextAccessor
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public HttpCustomerContextAccessor(IHttpContextAccessor httpContextAccessor)
        => _httpContextAccessor = httpContextAccessor;

    public string? GetCustomerContext()
        => _httpContextAccessor.HttpContext?.User?.FindFirst("tenant")?.Value;
}

// Registration (must be before AddTjiddeLogger):
services.AddSingleton<ICustomerContextAccessor, HttpCustomerContextAccessor>();
services.AddLogging(builder => builder.AddTjiddeLogger());
```

### Logging a normal message

```csharp
public class OrderService
{
    private readonly ILogger<OrderService> _logger;

    public OrderService(ILogger<OrderService> logger) => _logger = logger;

    public void PlaceOrder(int orderId)
    {
        _logger.LogInformation("Placing order {OrderId}", orderId);
    }
}
```

Output:
```
2024-03-17: 14:22:01: [INFORMATION] Class=>OrderService: Client=>AcmeCorp: Placing order 42
```

### Logging an exception

```csharp
try
{
    // ...
}
catch (Exception ex)
{
    _logger.LogError(ex, "Failed to process order {OrderId}", orderId);
}
```

Output:
```
2024-03-17: 14:22:01: [ERROR] Class=>OrderService: Client=>AcmeCorp: Failed to process order 42 | Exception: [System.InvalidOperationException: Payment gateway timeout | StackTrace: at OrderService.ProcessPayment() in OrderService.cs:line 42] -> [System.TimeoutException: The operation timed out]
```

---

## Sinks: writing to more than the console

The console is the default destination; for log files there is a built-in file sink (see [Writing to files](#writing-to-files)). Extra destinations implement `ILogSink` (namespace `Tjidde.Logging.Sinks`) and receive every entry as an immutable `TjiddeLogEntry`: `Timestamp`, `Level`, `EventId`, `Category`, `ClassName`, `MethodName`, `Customer`, `Message`, `FormattedException`, `RenderedLine` (text or JSON, as on the console), `OutputFormat` and `IsMetrics`. All text in the entry is masked; it never contains unmasked values.

```csharp
builder.Logging
    .AddTjiddeLogger()
    .AddTjiddeInMemorySink(capacity: 500)   // built-in: inject InMemoryLogSink to read the entries
    .AddTjiddeSink<MyFileSink>();           // your own sink, created by the container

// or register directly:
builder.Services.AddSingleton<ILogSink, MyFileSink>();
```

```csharp
public sealed class MyFileSink : ILogSink
{
    public void Write(TjiddeLogEntry entry) { /* fast, thread-safe */ }
}
```

- Sinks are called **synchronously** on the logging thread, in registration order. Keep `Write` fast and thread-safe; queue slow I/O yourself.
- An exception in a sink is ignored: logging never throws, and the console and the other sinks still get the entry. An entry logged from inside a sink is not sent to the sinks again.
- A sink must not take `ILogger<T>` in its constructor (circular dependency).
- `InMemoryLogSink` keeps the newest `Capacity` entries (default 1000), with `GetSnapshot()`, `Count`, `Clear()` and the events `EntryAdded` and `Cleared`. Useful for UIs and tests.
- Set `WriteToConsole = false` (or `"TjiddeLogger": { "WriteToConsole": false }`) to write only to the sinks, for example in a desktop or terminal UI. It applies immediately when the options reload.

---

## Writing to files

Tjidde.Logging can also write its lines to rolling log files: the same lines as the console (text or JSON, without colors), masked in the same way before they are written, so nothing unmasked ever reaches the disk. It is off by default.

Example for a short-lived console CLI started by cron:

```csharp
services.AddLogging(l => l.AddTjiddeLogger(o =>
{
    o.UseRecommendedFilters();
    o.File.Enabled = true;
    o.File.Directory = "/var/log/runningcoach";
    o.File.FileNamePrefix = "ai-worker";
    o.File.RollingInterval = RollingInterval.Day;
    o.File.MaxFileSizeBytes = 20 * 1024 * 1024;
    o.File.RetainedFileMaxAge = TimeSpan.FromDays(30);
}));

// ... do the work ...

// Dispose the ServiceProvider at the end of the run: it writes the pending lines and closes the file.
```

This writes `/var/log/runningcoach/ai-worker-2026-12-03.log`, then `ai-worker-2026-12-03_001.log` when that file reaches 20 MB, then `ai-worker-2026-12-04.log` after midnight, and deletes files of this prefix that were last written more than 30 days ago. The console output stays as it is (`o.File.WriteToConsole = false` turns it off), so there is no need to redirect stdout with `>>` any more.

The same from configuration (environment variables work too: `TjiddeLogger__File__Directory=/var/log/runningcoach`, handy in Docker):

```json
{
  "TjiddeLogger": {
    "ApplyRecommendedFilters": true,
    "File": {
      "Enabled": true,
      "Directory": "/var/log/runningcoach",
      "FileNamePrefix": "api",
      "RollingInterval": "Day",
      "MaxFileSizeBytes": 20971520,
      "RetainedFileMaxAge": "30.00:00:00"
    }
  }
}
```

```csharp
builder.Logging.AddTjiddeLogger(builder.Configuration);   // binds the "TjiddeLogger" section
```

How it works:

- **Rotation without a timer.** On every write the sink decides which file the line belongs to, from the line's timestamp (`RollingInterval`: `None`, `Hour`, `Day`, `Week`, `Month`) and the current file size (`MaxFileSizeBytes`). Short processes therefore roll over correctly, and a new run continues in the current file of its period (in the newest numbered file, as long as it is not full). The period is in local time unless `UseUtcTimestamp` is set (the same as the timestamps in the lines); `File.UseUtcForFileNames` overrides that.
- **File names:** `{prefix}.log` (`None`), `{prefix}-2026-12-03-14.log` (`Hour`), `{prefix}-2026-12-03.log` (`Day`), `{prefix}-2026-W49.log` (`Week`, ISO-8601), `{prefix}-2026-12.log` (`Month`); after the size limit `_001`, `_002`, ... A single line larger than the limit is still written, to a file of its own.
- **Retention** (`RetainedFileMaxAge`, `RetainedFileCountLimit`, `RetainedTotalSizeBytes`) runs when the logger starts and after every rotation, never in a background loop. It only deletes files that match the prefix and the naming pattern above, never other files in the directory, and never the current file. When a file cannot be deleted (in use, no permission), one warning goes to standard error and logging continues.
- **Same queue as the console.** Lines are written on the logger's background thread; disposing the `ServiceProvider` (or process exit) writes the pending lines and closes the file, so the last line of a short run is not lost.
- **Failures never reach the application.** The directory is created when it does not exist. When the file cannot be written (no permission, disk full), the entry goes to the console instead and one warning goes to standard error; writing to the file is retried every 30 seconds.
- **Validation at startup.** Invalid file options (for example `Enabled` without `Directory`, or a negative size) throw an `OptionsValidationException` that lists every problem as soon as the logger is created. An invalid configuration reload is ignored with a warning on standard error; logging continues with the previous options.

### Several processes, one directory

Two processes may write to the same file at the same time, for example a cron run that is still busy when the next one starts. Files are opened with `FileShare.ReadWrite | FileShare.Delete`, and every line (an exception with its stack trace included) is appended with a single write while holding a system-wide named mutex for the directory and prefix, so lines never interleave or overwrite each other.

Limitations:

- The mutex works between processes **on the same machine** (on Linux: in the same container or with a shared `/tmp`). Processes in different containers that share a volume, or on different machines with a network share, can each decide to start a new file at nearly the same moment, so a file can end up slightly over `MaxFileSizeBytes`, and lines may interleave on file systems without atomic appends.
- **Tip:** give every application its own `FileNamePrefix` (`api`, `ai-worker`, `scheduler`). Then the processes do not share files at all, and retention of one application never touches the files of another.

---

## Output Format

```
YYYY-MM-DD: HH:mm:ss: [LEVEL] Class=>ClassName Method=>MethodName: Client=>Customer: Message
```

- `LEVEL` is one of: `TRACE`, `DEBUG`, `INFORMATION`, `WARNING`, `ERROR`, `CRITICAL`, `METRICS`
- `METRICS` is shown for entries written with `_logger.LogMetrics(...)`. They are logged at `LogLevel.Information` with event `Metrics` (id 10000), so other providers such as `AddConsole()` see a normal information entry. For real application metrics, use `System.Diagnostics.Metrics`.
- `Method=>` is included when set via `using (_logger.BeginMethodScope())` (or a scope with key `MethodName`)
- `Client=>` is omitted when no customer context is active
- The timestamp is local time by default; set `UseUtcTimestamp = true` for UTC. JSON output writes `@timestamp` as ISO-8601 with the offset (for example `2026-10-02T10:15:00.0000000+00:00`)
- The clock is the `TimeProvider` registered in DI (for example a `FakeTimeProvider` in tests), or `TimeProvider.System` when none is registered

---

## Options Reference

| Option | Type | Default | Description |
|--------|------|---------|-------------|
| `WriteToConsole` | `bool` | `true` | Write entries to the console; `false` writes only to the registered sinks |
| `IncludeScopes` | `bool` | `true` | Include scope information in output |
| `UseUtcTimestamp` | `bool` | `false` | Write timestamps in UTC instead of local time |
| `ResolveMethodNameFromStackTrace` | `bool` | `false` | Fall back to the stack trace for the method name when no `MethodName` scope is active (slow) |
| `IncludeStackTrace` | `bool` | `true` | Include stack trace in exception output |
| `IncludeInnerExceptions` | `bool` | `true` | Include inner exception chain |
| `EnableSensitiveDataMasking` | `bool` | `true` | Apply sensitive data masking |
| `MaskPlaceholder` | `string` | `[REDACTED]` | Replacement text for masked values |
| `AdditionalSensitiveKeys` | `IList<string>` | `[]` | Extra keys to treat as sensitive |
| `MinimumLevel` *(obsolete)* | `LogLevel` | `Trace` | Use `Logging:Tjidde:LogLevel` instead; will be removed in a future major version |
| `CategoryMinimumLevels` *(obsolete)* | `IDictionary<string, LogLevel>` | `{}` | Use `Logging:Tjidde:LogLevel` instead; will be removed in a future major version |
| `ApplyRecommendedFilters` | `bool` | `false` | Put `Microsoft.EntityFrameworkCore`, `Microsoft.AspNetCore` and `System.Net.Http` on `Warning`; also `UseRecommendedFilters()` |
| `File` | `TjiddeFileLoggerOptions` | disabled | Rolling log files, see below and [Writing to files](#writing-to-files) |

`File` (`TjiddeLogger:File`):

| Option | Type | Default | Description |
|--------|------|---------|-------------|
| `Enabled` | `bool` | `false` | Write entries to files |
| `Directory` | `string?` | — | Directory for the files (required when enabled; created if missing; relative to the application directory) |
| `FileNamePrefix` | `string` | `log` | Start of every file name, for example `ai-worker` |
| `WriteToConsole` | `bool` | `true` | Also write to the console while the file sink is on (together with the top-level `WriteToConsole`) |
| `RollingInterval` | `RollingInterval` | `Day` | `None`, `Hour`, `Day`, `Week` or `Month` |
| `MaxFileSizeBytes` | `long?` | `null` (no limit) | Start a numbered file (`_001`) when a file would grow beyond this size |
| `UseUtcForFileNames` | `bool?` | `null` | Period in UTC or local time; `null` follows `UseUtcTimestamp` |
| `RetainedFileMaxAge` | `TimeSpan?` | `null` | Delete files last written longer ago than this |
| `RetainedFileCountLimit` | `int?` | `null` | Keep at most this many files (current file included) |
| `RetainedTotalSizeBytes` | `long?` | `null` | Keep at most this many bytes in total (current file included) |

---

## Sensitive Data Masking

The following field names and message patterns are masked by default:

`password`, `wachtwoord`, `token`, `access_token`, `refresh_token`, `secret`,
`client_secret`, `api_key`, `x-api-key`, `authorization`, `bearer`, `cookie`, `set-cookie`

Masking is applied to:
- Plain log message strings (pattern: `key=value`, `key: value`)
- Structured log property names
- Dictionary/state collections passed to the logger

### Runtime keys

Values that are only known at runtime (a token from a vault, a customer code) can be added while the app runs. They are masked as literal values anywhere in the output and as key names, and apply immediately to existing loggers.

- Recommended: `UseIsolatedMaskedKeys()` and inject `MaskedKeysStore` (`Add`, `Remove`, `Clear`, `GetKeys`). The keys belong to that host only.
- Convenience: the static `MaskedKeysContext.Add(...)` / `Remove(...)` / `Clear()`, used by default. These keys are process-wide.
- Custom: register your own `IMaskedKeysAccessor`. Keep `GetKeys()` cheap and thread-safe; returning an immutable snapshot is fastest.

### Security notes

> **Important:** Sensitive data masking significantly reduces the risk of leaking secrets in logs, but it is **not foolproof**. It cannot detect:
> - Secrets embedded in arbitrary string concatenations
> - Secrets in custom object `.ToString()` output
> - Obfuscated or encoded values
> - New field names not in the known list
>
> Always review log output when integrating new data sources. Do not rely solely on this package as a security boundary.

---

## Future Extensibility

The following capabilities are **intentionally not implemented** in v1.0 but the package is designed to support them:

- **Method argument logging** — The `ICustomerContextAccessor` and scope design allow future decorator/interceptor-based enrichment. Attribute-based exclusion (`[SensitiveArgument]`) can be layered on top.
- **Additional structured outputs** — JSON is built in; OTLP/log-record output can be added as an alternative formatter or sink.
- **Automatic argument logging** — Explicitly deferred due to privacy, security, and performance risks. When added, it will require opt-in per method or argument.

---

## Architecture

```
Tjidde.Logging/
├── Context/
│   ├── ICustomerContextAccessor.cs       # Abstraction for customer context
│   ├── AsyncLocalCustomerContextAccessor.cs  # Default AsyncLocal implementation
│   └── CustomerContext.cs                # Static AsyncLocal store
├── Extensions/
│   └── TjiddeLoggingBuilderExtensions.cs  # AddTjiddeLogger() extension methods
├── Formatting/
│   ├── IExceptionFormatter.cs            # Exception formatting contract
│   └── ExceptionFormatter.cs            # Structured exception output
├── Logging/
│   ├── ConsoleLogProcessor.cs          # Background console writer (default sink)
│   ├── TjiddeLogger.cs                 # ILogger implementation
│   └── TjiddeLoggerProvider.cs         # ILoggerProvider implementation
├── Sinks/
│   ├── ILogSink.cs                       # Extra destinations for entries
│   ├── TjiddeLogEntry.cs                 # Immutable, masked entry passed to sinks
│   └── InMemoryLogSink.cs                # Built-in bounded in-memory sink
├── Masking/
│   ├── IMaskedKeysAccessor.cs            # Runtime keys abstraction (+ GlobalMaskedKeysAccessor)
│   ├── MaskedKeysStore.cs                # Per-host runtime keys (UseIsolatedMaskedKeys)
│   ├── MaskedKeysContext.cs              # Static, process-wide runtime keys
│   ├── ISensitiveDataMasker.cs           # Masking contract
│   └── SensitiveDataMasker.cs           # Default masking implementation
└── Options/
    └── TjiddeLoggerOptions.cs          # Configuration options
```

---

## License

Licensed under the [Apache License 2.0](LICENSE). Copyright © 2026 Tjidde Nieuwenhuizen.

If you redistribute this package or a modified version of it, keep the [NOTICE](NOTICE) file, as the license requires.
