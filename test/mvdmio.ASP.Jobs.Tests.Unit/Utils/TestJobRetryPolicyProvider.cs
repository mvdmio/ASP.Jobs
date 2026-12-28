namespace mvdmio.ASP.Jobs.Tests.Unit.Utils;

/// <summary>
/// Mutable holder for the <see cref="RetryPolicy"/> that <see cref="TestJob"/> instances expose. Registered as a
/// singleton per DI container (one per <see cref="JobRunnerHarness"/>/test) so tests can configure retry behavior
/// without needing a dedicated Job subclass per scenario.
/// </summary>
public class TestJobRetryPolicyProvider
{
   private RetryPolicy _policy = new();

   // When set, reading Policy throws this, as a RetryPolicy getter of a job can.
   public Exception? ThrowOnRead { get; set; }

   public RetryPolicy Policy
   {
      get => ThrowOnRead is null ? _policy : throw ThrowOnRead;
      set => _policy = value;
   }
}
