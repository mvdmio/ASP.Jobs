# mvdmio.ASP.Jobs

A library for scheduling jobs in ASP.NET Core applications.

## Usage

1. Add the NuGet package to your project:

```bash
dotnet add package mvdmio.ASP.Jobs
```

Supported frameworks: `net10.0` and `net11.0`. Building from source needs the .NET 11 SDK. Use 5.2.0 for .NET 8 or 9.

2. Register the job scheduler and job runner in your `Startup.cs`:

```csharp
public void ConfigureServices(IServiceCollection services)
{
   services.AddJobs();
   -- OR --
   services.AddJobScheduler();
   services.AddJobRunner();
}
```

3. Create a job by implementing the `Job` abstract class:

```csharp
public class MyJobParameters
{
   public string Parameter { get; set; }
}

public class MyJob : Job<MyJobParameters>
{
    public async Task ExecuteAsync(MyJobParameters parameters, CancellationToken cancellationToken)
    {
        // Your job logic here
    }
}
```

The library logs and traces no Job Parameters by default: its log lines and the job's trace contain none of your Job Parameters unless you mark them. To see which record a job worked on, mark a property as a Logged Parameter, typically an id. For example, `MyJobParameters` could instead look like this:

```csharp
public class MyJobParameters
{
   [LoggedParameter]
   public int RecordId { get; set; }

   public string Secret { get; set; } = string.Empty; // Not marked: never appears in a log line or on the trace.
}
```

Only marked properties appear in the log lines and as `job.parameters.<property path>` tags on the job's trace. A marked property that holds an object or struct, or a collection or dictionary of them, shows only the marked properties of those objects and structs; collections of plain values such as numbers and strings show as they are. The Job Parameters are still stored with the job and handed to it in full when it runs.

4. Register the job in your DI container:

```csharp
public void ConfigureServices(IServiceCollection services)
{
   services.RegisterJob<MyJob>();
}
```

5. Schedule the job in your application:

```csharp
public void MyController : Controller
{
   private readonly IJobScheduler _jobScheduler;

   public MyController(IJobScheduler jobScheduler)
   {
      _jobScheduler = jobScheduler;
   }

   public async Task<IActionResult> ScheduleJob()
   {
      await _jobScheduler.PerformNowAsync<MyJob, MyJobParameters>(new MyJobParameters());  // Runs the job immediately and waits for completion.
      await _jobScheduler.PerformAsapAsync<MyJob, MyJobParameters>(new MyJobParameters()); // Runs the job on a separate thread as soon as a slot becomes available.
      await _jobScheduler.PerformAtAsync<MyJob, MyJobParameters>(DateTime.Now, new MyJobParameters());  // Runs the job on a separate thread at the given time.

      return Ok();
   }
}
```

## Logging

Every line the library writes goes through your host's `ILogger`, under a category, so your `Logging` configuration applies to it. The lines that every run or schedule writes are at Debug, so they stay out of your logs at the default level:

| Line | Level | Category |
|------|-------|----------|
| `Running job` | Debug | `mvdmio.ASP.Jobs.Internals.JobRunnerService` |
| `Finished job` | Debug | `mvdmio.ASP.Jobs.Internals.JobRunnerService` |
| `Scheduled job` (`PerformAsapAsync` and `PerformAtAsync`) | Debug | `mvdmio.ASP.Jobs.Internals.JobScheduler` |
| `Scheduled job: … to run on schedule …` (`PerformCronAsync`) | Information | `mvdmio.ASP.Jobs.Internals.JobScheduler` |

To get the Debug lines back, set one of the categories to Debug:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "mvdmio.ASP.Jobs.Internals.JobRunnerService": "Debug",
      "mvdmio.ASP.Jobs.Internals.JobScheduler": "Debug"
    }
  }
}
```

The lines that signal something unusual stay at Information: `Retrying job`, a superseded Execution Chain, `Stored the outcome … after N attempts`, and the start and shutdown of the runner. Warning and Error lines keep their level.

If you log with Serilog, use its `Microsoft.Extensions.Logging` provider (`UseSerilog()` on the host) and every line reaches your sinks. The package does not reference Serilog itself.

## Initialization

The library prepares its storage (for PostgreSQL, by running database migrations) through a single **Initialization**
step. In ASP.NET hosts this runs automatically at host start, before any job is scheduled or any worker registers, so
**you normally do not need to do anything**.

If you use the library outside an ASP.NET host (console app, worker, tests), or you schedule jobs *before* the host has
started, call `InitializeJobsAsync()` on your `IServiceProvider` first:

```csharp
await serviceProvider.InitializeJobsAsync();
```

Scheduling a job before Initialization has completed throws `JobStorageNotInitializedException` with an actionable
message — storage is never migrated lazily as a side effect of scheduling.

## PostgreSQL storage

Store jobs in PostgreSQL with `UsePostgresStorage(applicationName, connectionString)`.

The job storage uses its own connection pool, named after the program's entry assembly plus `.Jobs`, for example
`MyCompany.Web.Jobs`. When there is no entry assembly, or it has no name, the name is `applicationName` plus `.Jobs`.
The name shows in `pg_stat_activity.application_name` and in database traces, so you can tell the job runner's
connections from the app's own. The pool is capped by the connection string's `Maximum Pool Size`, or else by the Database.PgSQL default of 10.

After a storage error, for example while PostgreSQL restarts or refuses new connections, the job runner waits 1 second
before it tries again. Each further consecutive error doubles the wait, up to 30 seconds. A successful fetch resets the
wait, and shutting the app down cuts it short. A job's end and its retry are retried with the same wait when the database
refuses the write.

## Scheduled jobs (CRON)

You can schedule any job to run repeatedly using CRON expressions.

This library uses the [Cronos](https://github.com/HangfireIO/Cronos) nuget package to parse CRON expressions.

To schedule a job to run repeatedly, use the `PerformCronAsync` method on the `IJobScheduler` interface. Usually this is
done during application startup.

```csharp
var jobScheduler = application.Services.GetRequiredService<IJobScheduler>();
jobScheduler.PerformCronAsync<MyJob, MyJobParameters>("*/5 * * * *", new MyJobParameters()); // Run every 5 minutes
```

A job class has one CRON schedule per application. Scheduling a class again replaces its existing CRON schedule, also
when the new CRON expression differs from the old one. To change when a job runs, edit the expression and restart the
application: the old schedule is gone once the application has scheduled the job again at startup. One-off jobs of the
same class, a run that is in progress, and the CRON schedules of other applications that share the database are left
alone.

A job that must run at several times writes them as one CRON expression:

```csharp
jobScheduler.PerformCronAsync<MyJob, MyJobParameters>("0 9,17 * * *", new MyJobParameters()); // Run at 09:00 and 17:00
```

## Culture

Scheduled jobs run later on background threads whose culture is arbitrary. To keep locale-sensitive work (date/number
formatting, translated resources) correct, every scheduled job captures a culture when it is scheduled and runs under
that culture — both `CurrentCulture` and `CurrentUICulture` — when it executes.

By default:

- `PerformAsapAsync` and `PerformAtAsync` capture the **scheduling thread's** culture (e.g. the user's culture on an
  ASP.NET request thread). `CurrentCulture` and `CurrentUICulture` are captured independently.
- `PerformCronAsync` defaults to the **invariant** culture, since CRON jobs are usually registered at application
  startup where the thread culture is not meaningful.
- `PerformNowAsync` runs inline on the calling thread, so it already uses your current culture — nothing is captured.

To pin a job to a specific culture, pass a `CultureInfo` (applied to both the formatting and UI culture):

```csharp
var culture = new CultureInfo("nl-NL");

await _jobScheduler.PerformAsapAsync<MyJob, MyJobParameters>(new MyJobParameters(), culture);
await _jobScheduler.PerformAtAsync<MyJob, MyJobParameters>(DateTime.UtcNow.AddHours(1), new MyJobParameters(), culture);
_jobScheduler.PerformCronAsync<MyJob, MyJobParameters>("0 0 * * *", new MyJobParameters(), culture);
```

A job that schedules further jobs propagates its culture automatically — while the job runs, its culture is the ambient
culture, so any job it schedules (without an explicit culture) captures it. CRON occurrences keep running in the culture
the CRON was registered with.

> Notes:
> - Only the culture **name** is stored, so a customized `CultureInfo` (hand-tweaked `NumberFormat`/`DateTimeFormat`)
>   falls back to its base culture.
> - If a captured culture cannot be resolved when the job executes (e.g. the app runs with `InvariantGlobalization`
>   enabled, or the host is missing that culture), the job fails through the normal failure path (`OnJobFailedAsync`).

## Retry Policy

A Job can declare a **Retry Policy**: an ordered list of exception-typed behaviors that tells the library which
failures are worth retrying, how many times, and with what delay. A retry is a reschedule of the same job through
storage - not an in-process loop - so retries survive an application restart, respect `MaxConcurrentJobs`, and work
across multiple Worker Instances.

```csharp
public class MyJob : Job<MyJobParameters>
{
    public override RetryPolicy RetryPolicy => [
        new RetryBehavior<HttpRequestException> {
            MaxRetries = 5,
            InitialDelay = TimeSpan.FromSeconds(1),
            BackoffFactor = 2.0,             // optional, defaults to 1.0 (a fixed delay)
            MaxDelay = TimeSpan.FromMinutes(1) // optional cap
        },
        new RetryBehavior<TimeoutException> {
            MaxRetries = 3,
            InitialDelay = TimeSpan.FromSeconds(30) // fixed 30s delay between attempts
        },
        new RetryBehavior<RateLimitException> {
            MaxRetries = 5,
            InitialDelay = TimeSpan.FromSeconds(1),
            BackoffFactor = 2.0,
            MaxDelay = TimeSpan.FromMinutes(1),
            RetryAfter = (ex, attempt) => ex.RetryAfterHeader // TimeSpan? - null falls back to the backoff above
        }
    ];

    public override async Task ExecuteAsync(MyJobParameters parameters, CancellationToken cancellationToken)
    {
        // Your job logic here
    }

    public override Task OnJobRetryAsync(MyJobParameters parameters, Exception exception, RetryContext retryContext, CancellationToken cancellationToken)
    {
        // Called before each retry is written to storage. Use it for logging or metrics.
        return Task.CompletedTask;
    }
}
```

A job without a `RetryPolicy` override behaves exactly as it always has: a single failed attempt calls
`OnJobFailedAsync` and the job is done.

**Matching** follows catch-clause semantics: the first declared `RetryBehavior` whose exception type matches the
thrown exception (via inheritance, e.g. a behavior declared for `IOException` also matches `FileNotFoundException`)
wins. An exception that matches no declared behavior is not retried - `OnJobFailedAsync` fires immediately, same as
without a policy. `MaxRetries` excludes the first attempt: a value of `5` allows up to 5 retries after the initial
failure. The delay before retry *n* is `InitialDelay * BackoffFactor^(n-1)`, capped at `MaxDelay` when set.

**Timeouts are failures.** A `TaskCanceledException` or `OperationCanceledException` thrown while the application keeps
running, for example by an HTTP request that timed out, is a failure like any other: declare a
`RetryBehavior<TaskCanceledException>` to retry an HTTP timeout, which `RetryBehavior<TimeoutException>` does not match.
Stopping the application ends a running job quietly, with no error, no retry and no hook.

**`OnJobFailedAsync` only fires once the Execution Chain definitively fails** - the retry budget is depleted, or the
exception doesn't match any declared behavior. It never fires for an attempt that is going to be retried.

**`RetryAfter`** lets a behavior read the delay directly out of the matched exception instead of always computing it
from `InitialDelay`/`BackoffFactor` - useful when the failure itself is authoritative about timing (e.g. a
rate-limited API's `Retry-After` header). It receives the exception (strongly typed) and the upcoming attempt number,
and returns `TimeSpan?`: a non-null result is used verbatim as the delay - **bypassing `MaxDelay` entirely** - and
`null` falls back to the normal backoff computation above. A `RetryAfter` that throws, or returns a negative
`TimeSpan`, fails the Execution Chain through the normal failure path (`OnJobFailedAsync`, with the original execution
exception) rather than being silently treated as "no override".

**Idempotency obligation:** because a retry re-executes the same job with the same parameters, `ExecuteAsync` must be
safe to run more than once for the same logical unit of work. There is no jitter in v1, so jobs that fail
simultaneously (e.g. a shared dependency going down) will retry simultaneously too.

**`PerformNowAsync` ignores the Retry Policy.** Running a job "now" is a direct, synchronous invocation in the
caller's context, not a scheduled Execution Chain - an exception propagates straight to the caller, exactly as it
does today.

## .NET Framework

It is possible to use this library in .NET Framework applications. However, since those applications don't generally use
Dependency Injection you can use the static `Jobs` class for registering jobs, scheduling jobs, and starting the job
runner process.

```csharp
// In your application startup code
Jobs.Register<MyJob>(); // All jobs must be registered before starting the job runner
Jobs.Start();
    
// In you application shutdown code
Jobs.Stop();

// In your application code
Jobs.Scheduler.PerformNow<MyJob, MyJobParameters>(new MyJobParameters());
Jobs.Scheduler.PerformAsap<MyJob, MyJobParameters>(new MyJobParameters());
Jobs.Scheduler.PerformAt<MyJob, MyJobParameters>(DateTime.Now, new MyJobParameters());
```