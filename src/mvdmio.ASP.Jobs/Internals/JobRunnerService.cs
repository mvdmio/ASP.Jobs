using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using mvdmio.ASP.Jobs.Internals.Storage.Data;
using mvdmio.ASP.Jobs.Internals.Storage.Interfaces;
using mvdmio.ASP.Jobs.Utils;

namespace mvdmio.ASP.Jobs.Internals;

/// <summary>
///    Background service that continuously processes scheduled jobs.
///    Uses a producer-consumer pattern with channels for efficient async job execution.
/// </summary>
internal sealed class JobRunnerService : BackgroundService
{
   /// <summary>The name of the activity source that job spans start on.</summary>
   internal const string ActivitySourceName = "mvdmio.ASP.Jobs";

   // OpenTelemetry tracing setup
   private static readonly ActivitySource _openTelemetry = new(ActivitySourceName);

   private static readonly TimeSpan _maxStorageErrorBackoff = TimeSpan.FromSeconds(30);

   private readonly IOptions<JobRunnerOptions> _options;
   private readonly ILogger<JobRunnerService> _logger;
   private readonly IServiceProvider _services;
   private readonly IClock _clock;

   private IJobStorage _jobStorage = null!;

   private JobRunnerOptions Configuration => _options.Value;

   /// <summary>
   ///    Initializes a new instance of the <see cref="JobRunnerService"/> class.
   /// </summary>
   /// <param name="services">The service provider for resolving job instances.</param>
   /// <param name="options">The job runner configuration options.</param>
   /// <param name="logger">The logger for job runner operations.</param>
   /// <param name="clock">The clock used to compute retry attempt times.</param>
   public JobRunnerService(IServiceProvider services, IOptions<JobRunnerOptions> options, ILogger<JobRunnerService> logger, IClock clock)
   {
      _services = services;
      _options = options;
      _logger = logger;
      _clock = clock;
   }

   /// <inheritdoc />
   protected override async Task ExecuteAsync(CancellationToken stoppingToken)
   {
      try
      {
         _logger.LogInformation(
            "Starting job runner service with max {MaxConcurrent} concurrent jobs and channel capacity {ChannelCapacity}", 
            Configuration.MaxConcurrentJobs,
            Configuration.JobChannelCapacity);
         
         // Retrieve scoped services
         await using var scope = _services.CreateAsyncScope();
         _jobStorage = scope.ServiceProvider.GetRequiredService<IJobStorage>();
         
         // Create bounded channel for job items
         var channel = Channel.CreateBounded<JobStoreItem>(
            new BoundedChannelOptions(Configuration.JobChannelCapacity)
            {
               FullMode = BoundedChannelFullMode.Wait,
               SingleReader = false,
               SingleWriter = true
            });
         
         // Create semaphore to limit concurrent job execution
         var concurrencySemaphore = new SemaphoreSlim(Configuration.MaxConcurrentJobs);
         
         // Start producer and consumer tasks
         var producerTask = ProduceJobsAsync(channel.Writer, stoppingToken);
         var consumerTask = ConsumeJobsAsync(channel.Reader, concurrencySemaphore, stoppingToken);
         
         await Task.WhenAll(producerTask, consumerTask);
         
         _logger.LogInformation("Shutting down job runner service");
      }
      catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException)
      {
         // Ignore cancellation exceptions; they are expected when the service is stopped.
      }
      catch (Exception ex)
      {
         _logger.LogError(ex, "Error while executing job runner service");
      }
   }

   /// <summary>
   ///    Producer: Continuously fetches jobs from storage and writes them to the channel.
   /// </summary>
   private async Task ProduceJobsAsync(ChannelWriter<JobStoreItem> writer, CancellationToken ct)
   {
      var consecutiveStorageErrors = 0;

      try
      {
         while (!ct.IsCancellationRequested)
         {
            try
            {
               var job = await _jobStorage.WaitForNextJobAsync(ct);
               consecutiveStorageErrors = 0;
               
               if (job is null)
                  continue;
               
               await writer.WriteAsync(job, ct);
            }
            catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException)
            {
               // Expected during shutdown
               break;
            }
            catch (Exception ex)
            {
               _logger.LogError(ex, "Error while fetching next job from storage");

               // Pause before the next attempt so a storage outage does not become a tight loop of connection attempts.
               // The delay observes the stopping token, so shutdown ends the pause at once.
               var backoff = GetStorageErrorBackoff(consecutiveStorageErrors + 1);

               // Stop counting once the wait reaches its cap: every later wait is the cap as well.
               if (backoff < _maxStorageErrorBackoff)
                  consecutiveStorageErrors++;

               try
               {
                  await Task.Delay(backoff, ct);
               }
               catch (Exception delayEx) when (delayEx is TaskCanceledException or OperationCanceledException)
               {
                  // Expected during shutdown
                  break;
               }
            }
         }
      }
      finally
      {
         writer.Complete();
      }
   }

   /// <summary>
   ///    Computes how long the producer waits after a storage error: 1 second, doubling on each further consecutive
   ///    error, capped at 30 seconds.
   /// </summary>
   /// <param name="consecutiveErrors">The number of consecutive storage errors, the current one included. At least 1.</param>
   /// <returns>The wait before the next fetch attempt.</returns>
   internal static TimeSpan GetStorageErrorBackoff(int consecutiveErrors)
   {
      ArgumentOutOfRangeException.ThrowIfLessThan(consecutiveErrors, 1);

      var seconds = Math.Min(Math.Pow(2, consecutiveErrors - 1), _maxStorageErrorBackoff.TotalSeconds);

      return TimeSpan.FromSeconds(seconds);
   }

   /// <summary>
   ///    Consumer: Reads jobs from the channel and executes them concurrently,
   ///    limited by the semaphore.
   /// </summary>
   private async Task ConsumeJobsAsync(
      ChannelReader<JobStoreItem> reader, 
      SemaphoreSlim semaphore, 
      CancellationToken ct)
   {
      // Track all running job tasks for graceful shutdown
      var runningJobs = new List<Task>();
      
      try
      {
         await foreach (var job in reader.ReadAllAsync(ct))
         {
            // Wait for a slot to become available
            await semaphore.WaitAsync(ct);
            
            // Fire off the job execution (don't await - let it run concurrently)
            var jobTask = ExecuteJobWithSemaphoreAsync(job, semaphore, ct);
            runningJobs.Add(jobTask);
            
            // Periodically clean up completed tasks to avoid memory growth
            runningJobs.RemoveAll(t => t.IsCompleted);
         }
      }
      catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException)
      {
         // Expected during shutdown
      }
      finally
      {
         // Wait for all running jobs to complete on shutdown
         if (runningJobs.Count > 0)
         {
            _logger.LogInformation("Waiting for {Count} running jobs to complete before shutdown", runningJobs.Count);
            await Task.WhenAll(runningJobs);
         }
      }
   }

   /// <summary>
   ///    Executes a job and ensures the semaphore is released when done.
   /// </summary>
   private async Task ExecuteJobWithSemaphoreAsync(
      JobStoreItem job, 
      SemaphoreSlim semaphore, 
      CancellationToken ct)
   {
      try
      {
         await PerformJob(job, ct);
      }
      catch (Exception ex) when (IsShutdownCancellation(ex, ct))
      {
         // Expected during shutdown
      }
      catch (Exception ex)
      {
         // Nothing awaits this task, so without this catch the exception would go unobserved and unlogged.
         _logger.LogError(ex, "Unhandled exception while running job {JobType}", job.JobType.Name);
      }
      finally
      {
         semaphore.Release();
      }
   }

   private async Task PerformJob(JobStoreItem jobBusItem, CancellationToken cancellationToken)
   {
      var startTime = Stopwatch.GetTimestamp();

      await using var scope = _services.CreateAsyncScope();
      var job = (IJob)scope.ServiceProvider.GetRequiredService(jobBusItem.JobType);

      // Only the Logged Parameters reach the log lines and the span tags; the Job Parameters themselves never do. They
      // are built at the first place that needs them and reused after that, so a run that needs none does no reflection.
      Dictionary<string, object?>? loggedParameters = null;
      Dictionary<string, object?> GetLoggedParameters() => loggedParameters ??= LoggedParameters.ToDictionary(jobBusItem.Parameters, _logger);

      // OpenTelemetry tracing. The name and tags go in at start, so a sampler can decide by job type. Without a
      // listener there is no span, so the name and tags are not built either.
      using var activity = _openTelemetry.HasListeners()
         ? _openTelemetry.StartActivity($"Job: {jobBusItem.JobType.Name}", ActivityKind.Internal, parentContext: default, tags: GetJobSpanTags(jobBusItem, GetLoggedParameters()))
         : null;

      Exception? executionException = null;
      var wasCanceled = false;
      var shouldFinalizeChain = false;

      // Save the thread's culture so we can restore it after the execution-time lifecycle; jobs run on shared
      // thread-pool threads, so without a restore one job's Captured Culture would leak into the next job.
      var originalCulture = CultureInfo.CurrentCulture;
      var originalUICulture = CultureInfo.CurrentUICulture;

      try
      {
         try
         {
            // Resolving/applying the Captured Culture happens inside the try on purpose: an unresolvable culture
            // then rides the normal job-failure path (logged + OnJobFailedAsync) instead of being lost on this
            // fire-and-forget task.
            ApplyCapturedCulture(jobBusItem);

            if (_logger.IsEnabled(LogLevel.Debug))
               _logger.LogDebug("Running job: {JobType} with parameters: {@Parameters}", jobBusItem.JobType.Name, GetLoggedParameters());

            activity?.AddEvent(new ActivityEvent("Job Started"));

            await job.ExecuteAsync(jobBusItem.Parameters, cancellationToken);

            activity?.AddEvent(new ActivityEvent("Job Completed"));
            activity?.SetStatus(ActivityStatusCode.Ok, "Job completed successfully");

            if (_logger.IsEnabled(LogLevel.Debug))
            {
               var endTime = Stopwatch.GetTimestamp();
               var duration = new TimeSpan(endTime - startTime);
               _logger.LogDebug("Finished job {JobType} with parameters {@Parameters} in {Duration}", jobBusItem.JobType.Name, GetLoggedParameters(), duration);
            }
         }
         catch (Exception ex) when (IsShutdownCancellation(ex, cancellationToken))
         {
            // Ignore cancellation exceptions; they are expected when the service is stopped.
            wasCanceled = true;
            activity?.AddEvent(new ActivityEvent("Job Canceled"));
         }
         catch (Exception e)
         {
            executionException = e;

            _logger.LogError(e, "Error while running job {JobType} with parameters: {@Parameters}", jobBusItem.JobType.Name, GetLoggedParameters());

            activity?.AddException(e);
            activity?.SetStatus(ActivityStatusCode.Error, "Job failed with exception");
         }

         // Hooks stay under the Captured Culture; storage finalization runs after restore below.
         if (wasCanceled)
         {
            // Cancellation during shutdown is not a failure and is not retried; the chain simply ends here.
            shouldFinalizeChain = true;
         }
         else if (executionException is null)
         {
            // Runner-side hooks are fire-safe observers: a throw is logged but never changes the chain outcome.
            await InvokeHookSafelyAsync(() => job.OnJobExecutedAsync(jobBusItem.Parameters, cancellationToken), nameof(IJob.OnJobExecutedAsync), jobBusItem.JobType, cancellationToken);
            shouldFinalizeChain = true;
         }
         else
         {
            var matchedBehavior = job.RetryPolicy.FindMatchingBehavior(executionException);

            if (matchedBehavior is not null && jobBusItem.Attempt < matchedBehavior.MaxRetriesValue)
            {
               // Delay-failure's OnJobFailedAsync stays under Captured Culture; finalization runs after restore.
               shouldFinalizeChain = await RetryJobAsync(jobBusItem, job, executionException, matchedBehavior, activity, cancellationToken);
            }
            else
            {
               // No matching behavior, or the retry budget is depleted: the chain ends in failure.
               await InvokeHookSafelyAsync(() => job.OnJobFailedAsync(jobBusItem.Parameters, executionException, cancellationToken), nameof(IJob.OnJobFailedAsync), jobBusItem.JobType, cancellationToken);
               shouldFinalizeChain = true;
            }
         }
      }
      finally
      {
         CultureInfo.CurrentCulture = originalCulture;
         CultureInfo.CurrentUICulture = originalUICulture;
      }

      // Storage finalization / next-occurrence scheduling runs after restore — outside Culture Reapplication.
      if (shouldFinalizeChain)
         await FinalizeChainAsync(jobBusItem, cancellationToken);
   }

   /// <summary>
   ///    Builds the job span's start tags. The collection's indexer leaves out a tag whose value is null, as
   ///    <see cref="Activity.SetTag"/> does. The Job Parameters add one <c>job.parameters.&lt;property path&gt;</c> tag
   ///    per Logged Parameter, and no other tag.
   /// </summary>
   private static ActivityTagsCollection GetJobSpanTags(JobStoreItem jobBusItem, Dictionary<string, object?> loggedParameters)
   {
      var tags = new ActivityTagsCollection {
         ["job.type"] = jobBusItem.JobType.AssemblyQualifiedName,
         ["job.name"] = jobBusItem.Options.JobName,
         ["job.group"] = jobBusItem.Options.Group,
         ["job.cron"] = jobBusItem.CronExpression?.ToString(),
         ["job.attempt"] = jobBusItem.Attempt
      };

      foreach (var (path, value) in LoggedParameters.ToFlatDictionary(loggedParameters))
         tags[$"job.parameters.{path}"] = value;

      return tags;
   }

   private async Task<bool> RetryJobAsync(JobStoreItem jobBusItem, IJob job, Exception exception, RetryBehavior matchedBehavior, Activity? activity, CancellationToken cancellationToken)
   {
      var nextAttempt = jobBusItem.Attempt + 1;
      TimeSpan delay;

      try
      {
         // A user-supplied RetryBehavior<TException>.RetryAfter runs here. Computing the delay is deliberately
         // wrapped so a throw (or an invalid negative result) routes through the normal job-failure path - logged,
         // OnJobFailedAsync invoked with the original execution exception, chain finalized - instead of escaping as
         // an unhandled exception on this runner's fire-and-forget background task.
         delay = matchedBehavior.ComputeDelay(exception, nextAttempt);
      }
      catch (Exception ex) when (IsShutdownCancellation(ex, cancellationToken))
      {
         // Ignore cancellation exceptions; they are expected when the service is stopped.
         return false;
      }
      catch (Exception ex)
      {
         _logger.LogError(ex, "Error while computing the retry delay for job {JobType}; failing the chain instead", jobBusItem.JobType.Name);

         activity?.AddException(ex);
         activity?.SetStatus(ActivityStatusCode.Error, "Retry delay computation failed");

         await InvokeHookSafelyAsync(() => job.OnJobFailedAsync(jobBusItem.Parameters, exception, cancellationToken), nameof(IJob.OnJobFailedAsync), jobBusItem.JobType, cancellationToken);
         return true;
      }

      var nextAttemptAtUtc = _clock.UtcNow + delay;

      try
      {
         var scheduled = await RetryStorageWriteAsync(() => _jobStorage.TryScheduleRetryAsync(jobBusItem, nextAttemptAtUtc, cancellationToken), jobBusItem, cancellationToken);

         if (scheduled)
         {
            // Supersession is silent (no hooks fire) per ADR 0003, so OnJobRetryAsync only fires once the retry
            // is confirmed written - a superseded chain never had a "retried attempt" in the first place.
            var retryContext = new RetryContext {
               Attempt = nextAttempt,
               MaxRetries = matchedBehavior.MaxRetriesValue,
               NextAttemptAtUtc = nextAttemptAtUtc
            };

            await InvokeHookSafelyAsync(() => job.OnJobRetryAsync(jobBusItem.Parameters, exception, retryContext, cancellationToken), nameof(IJob.OnJobRetryAsync), jobBusItem.JobType, cancellationToken);

            _logger.LogInformation(
               "Retrying job {JobType} (attempt {Attempt}/{MaxRetries}) at {NextAttemptAtUtc} after: {ExceptionMessage}",
               jobBusItem.JobType.Name,
               nextAttempt,
               matchedBehavior.MaxRetriesValue,
               nextAttemptAtUtc,
               exception.Message
            );

            activity?.AddEvent(
               new ActivityEvent(
                  "Job Retry Scheduled",
                  tags: new ActivityTagsCollection {
                     { "retry.attempt", nextAttempt },
                     { "retry.max_retries", matchedBehavior.MaxRetriesValue },
                     { "retry.next_attempt_at_utc", nextAttemptAtUtc.ToString("O") }
                  }
               )
            );
         }
         else
         {
            _logger.LogInformation(
               "Job chain for {JobType} ('{JobName}') was superseded by a newer scheduled job; abandoning the retry.",
               jobBusItem.JobType.Name,
               jobBusItem.Options.JobName
            );

            activity?.AddEvent(new ActivityEvent("Job Chain Superseded"));
         }
      }
      catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException)
      {
         // Ignore cancellation exceptions; they are expected when the service is stopped.
      }

      return false;
   }

   /// <summary>
   ///    Ends an Execution Chain: removes the job from storage and, for CRON jobs, schedules the next occurrence.
   ///    Only called when the chain actually ends (success, non-retryable/depleted failure, or cancellation) - never
   ///    for a retry, since the chain continues under the same identity.
   ///    The step is retried until it succeeds or the application stops, so a storage outage does not leave the job Claimed.
   /// </summary>
   private async Task FinalizeChainAsync(JobStoreItem jobBusItem, CancellationToken cancellationToken)
   {
      try
      {
         await RetryStorageWriteAsync(
            async () => {
               await _jobStorage.FinalizeJobAsync(jobBusItem, cancellationToken);

               if (jobBusItem.CronExpression is not null)
                  await ScheduleNextOccurrence(jobBusItem, cancellationToken);

               return true;
            },
            jobBusItem,
            cancellationToken
         );
      }
      catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException)
      {
         // Ignore cancellation exceptions; they are expected when the service is stopped.
      }
   }

   /// <summary>
   ///    Runs a storage write that follows a job's body again and again until it succeeds. Waits 1 second after the first
   ///    failure, doubling up to 30 seconds (<see cref="GetStorageErrorBackoff"/>). Every exception except cancellation is
   ///    retried; the wait observes <paramref name="ct"/>, so shutdown ends the loop with an <see cref="OperationCanceledException"/>.
   /// </summary>
   /// <returns>The result of the attempt that succeeded.</returns>
   private async Task<T> RetryStorageWriteAsync<T>(Func<Task<T>> write, JobStoreItem job, CancellationToken ct)
   {
      for (var attempt = 1;; attempt++)
      {
         try
         {
            var result = await write();

            if (attempt > 1)
               _logger.LogInformation("Stored the outcome of job {JobType} after {Attempts} attempts", job.JobType.Name, attempt);

            return result;
         }
         catch (Exception ex) when (ex is not (TaskCanceledException or OperationCanceledException))
         {
            var wait = GetStorageErrorBackoff(attempt);

            _logger.LogError(
               ex,
               "Error while storing the outcome of job {JobType} with parameters: {@Parameters} (attempt {Attempt}); trying again in {Wait}",
               job.JobType.Name,
               LoggedParameters.ToDictionary(job.Parameters, _logger),
               attempt,
               wait
            );

            await Task.Delay(wait, ct);
         }
      }
   }

   /// <summary>
   ///    Invokes a runner-side lifecycle hook (<see cref="IJob.OnJobExecutedAsync"/>, <see cref="IJob.OnJobFailedAsync"/>,
   ///    <see cref="IJob.OnJobRetryAsync"/>) as a fire-safe observer: a throw is logged and never alters the chain outcome.
   /// </summary>
   private async Task InvokeHookSafelyAsync(Func<Task> hook, string hookName, Type jobType, CancellationToken cancellationToken)
   {
      try
      {
         await hook();
      }
      catch (Exception ex) when (IsShutdownCancellation(ex, cancellationToken))
      {
         // Expected during shutdown.
      }
      catch (Exception ex)
      {
         _logger.LogError(ex, "Error while executing {HookName} for job {JobType}", hookName, jobType.Name);
      }
   }

   // Asked wherever the job's own code throws: a cancellation exception while the runner keeps running, such as an HTTP
   // timeout, is a failure like any other. The stopping token decides, not the exception.
   private static bool IsShutdownCancellation(Exception exception, CancellationToken stoppingToken)
   {
      return exception is OperationCanceledException && stoppingToken.IsCancellationRequested;
   }

   /// <summary>
   ///    Applies the job's Captured Culture to the current thread. Does nothing when no culture was captured
   ///    (e.g. a job persisted before culture capture existed), leaving the thread's ambient culture untouched.
   ///    Both cultures are resolved before either is assigned, so an unresolvable name never leaves a half-applied culture.
   /// </summary>
   private static void ApplyCapturedCulture(JobStoreItem jobBusItem)
   {
      if (jobBusItem.CultureName is null || jobBusItem.UICultureName is null)
         return;

      var culture = CultureInfo.GetCultureInfo(jobBusItem.CultureName);
      var uiCulture = CultureInfo.GetCultureInfo(jobBusItem.UICultureName);

      CultureInfo.CurrentCulture = culture;
      CultureInfo.CurrentUICulture = uiCulture;
   }

   private async Task ScheduleNextOccurrence(JobStoreItem jobItem, CancellationToken ct = default)
   {
      ArgumentNullException.ThrowIfNull(jobItem.CronExpression, nameof(jobItem.CronExpression));
      
      var nextOccurrence = jobItem.CronExpression.GetNextOccurrence(DateTime.UtcNow);
      if (nextOccurrence is null)
         throw new InvalidOperationException("CRON expression does not have a next occurrence.");

      var newJobItem = new JobStoreItem {
         JobType = jobItem.JobType,
         PerformAt = nextOccurrence.Value,
         Parameters = jobItem.Parameters,
         Options = jobItem.Options,
         CronExpression = jobItem.CronExpression,
         CultureName = jobItem.CultureName,
         UICultureName = jobItem.UICultureName
      };

      await _jobStorage.ScheduleJobAsync(newJobItem, ct);
   }
}
