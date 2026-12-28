using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using mvdmio.ASP.Jobs.Internals;
using mvdmio.ASP.Jobs.Tests.Unit.Utils;
using Xunit;

namespace mvdmio.ASP.Jobs.Tests.Unit;

// Tests that a cancellation exception from a job's own code counts as cancellation only while the runner is stopping.
// While it keeps running, such an exception, like an HTTP timeout, is a failure. Asserts the hooks that fired and the
// Error lines that were logged, over the JobRunnerHarness (InMemory storage) seam.
public sealed class JobRunnerCancellationTests
{
   private readonly RecordingLogger<JobRunnerService> _logger = new();
   private readonly JobRunnerHarness _harness;
   private readonly CancellationTokenSource _cts;

   private CancellationToken CancellationToken => _cts.Token;

   public JobRunnerCancellationTests()
   {
      _harness = new JobRunnerHarness(runnerLogger: _logger);
      _cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
      _cts.CancelAfter(TimeSpan.FromSeconds(10));
   }

   [Fact]
   public async Task Timeout_WhileRunnerKeepsRunning_IsLoggedAndFailsTheJob()
   {
      // Arrange
      var timeout = new TaskCanceledException("The request timed out.");
      var parameters = new TestJob.Parameters { ThrowOnExecute = timeout };

      await _harness.Scheduler.PerformAsapAsync<TestJob, TestJob.Parameters>(parameters, CancellationToken);

      // Act
      await _harness.RunAndDrainAsync(CancellationToken);

      // Assert
      parameters.HookCallOrder.Should().Equal("OnJobFailedAsync");
      parameters.FailedWithException.Should().BeSameAs(timeout);

      var error = ErrorLines().Should().ContainSingle().Subject;
      error.Message.Should().StartWith("Error while running job TestJob with parameters:");
      error.Exception.Should().BeSameAs(timeout);
   }

   [Fact]
   public async Task Timeout_IsRetried_AlsoWhenTheRetryHookTimesOut()
   {
      // Arrange
      _harness.RetryPolicyProvider.Policy = new RetryPolicy {
         new RetryBehavior<TaskCanceledException> { MaxRetries = 1, InitialDelay = TimeSpan.Zero }
      };

      var hookTimeout = new TaskCanceledException("The hook's request timed out.");
      var parameters = new TestJob.Parameters {
         FailuresBeforeSuccess = 1,
         RetryableException = new TaskCanceledException("The request timed out."),
         ThrowInOnJobRetryAsync = hookTimeout
      };

      await _harness.Scheduler.PerformAsapAsync<TestJob, TestJob.Parameters>(parameters, CancellationToken);

      // Act
      await _harness.RunAndDrainAsync(CancellationToken);

      // Assert
      parameters.HookCallOrder.Should().Equal("OnJobRetryAsync", "OnJobExecutedAsync");
      parameters.ExecutionCount.Should().Be(2);
      ErrorLines().Should().ContainSingle(x => x.Message == "Error while executing OnJobRetryAsync for job TestJob")
         .Which.Exception.Should().BeSameAs(hookTimeout);
   }

   [Fact]
   public async Task TimeoutInRetryDelayComputation_IsLoggedAndFailsTheChain()
   {
      // Arrange
      var delayTimeout = new TaskCanceledException("The delay lookup timed out.");

      _harness.RetryPolicyProvider.Policy = new RetryPolicy {
         new RetryBehavior<InvalidOperationException> {
            MaxRetries = 3,
            InitialDelay = TimeSpan.Zero,
            RetryAfter = (_, _) => throw delayTimeout
         }
      };

      var executionException = new InvalidOperationException("transient");
      var parameters = new TestJob.Parameters { ThrowOnExecute = executionException };

      await _harness.Scheduler.PerformAsapAsync<TestJob, TestJob.Parameters>(parameters, CancellationToken);

      // Act
      await _harness.RunAndDrainAsync(CancellationToken);

      // Assert
      parameters.HookCallOrder.Should().Equal("OnJobFailedAsync");
      parameters.FailedWithException.Should().BeSameAs(executionException);
      ErrorLines().Should().ContainSingle(x => x.Message == "Error while computing the retry delay for job TestJob; failing the chain instead")
         .Which.Exception.Should().BeSameAs(delayTimeout);
   }

   [Fact]
   public async Task TimeoutInRetryPolicy_WhileRunnerKeepsRunning_IsLogged()
   {
      // Arrange
      var policyTimeout = new TaskCanceledException("The policy lookup timed out.");
      _harness.RetryPolicyProvider.ThrowOnRead = policyTimeout;

      var parameters = new TestJob.Parameters { ThrowOnExecute = new InvalidOperationException("transient") };

      await _harness.Scheduler.PerformAsapAsync<TestJob, TestJob.Parameters>(parameters, CancellationToken);

      // Act - the job is never finalized, so there is no drain to wait for.
      await _harness.Runner.StartAsync(CancellationToken);
      await JobRunnerHarness.WaitUntilAsync(() => ErrorLines().Any(x => ReferenceEquals(x.Exception, policyTimeout)), CancellationToken);
      await _harness.Runner.StopAsync(CancellationToken);

      // Assert
      ErrorLines().Should().ContainSingle(x => x.Message == "Unhandled exception while running job TestJob")
         .Which.Exception.Should().BeSameAs(policyTimeout);
   }

   [Fact]
   public async Task StoppingTheRunner_DuringAJob_IsQuiet()
   {
      // Arrange - a policy that would retry the cancellation, had it counted as a failure.
      _harness.RetryPolicyProvider.Policy = new RetryPolicy {
         new RetryBehavior<TaskCanceledException> { MaxRetries = 1, InitialDelay = TimeSpan.Zero }
      };

      var parameters = new TestJob.Parameters { Delay = Timeout.InfiniteTimeSpan };

      await _harness.Scheduler.PerformAsapAsync<TestJob, TestJob.Parameters>(parameters, CancellationToken);

      await _harness.Runner.StartAsync(CancellationToken);
      await JobRunnerHarness.WaitUntilAsync(() => parameters.Execute is not null, CancellationToken); // the job body has started

      // Act
      await _harness.Runner.StopAsync(CancellationToken);

      // Assert
      ErrorLines().Should().BeEmpty();
      parameters.HookCallOrder.Should().BeEmpty();
   }

   private IEnumerable<RecordedLogEntry> ErrorLines()
   {
      return _logger.Entries.Where(x => x.Level >= LogLevel.Error);
   }
}
