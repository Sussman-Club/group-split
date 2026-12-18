namespace GroupSplit.Jobs;

/// <summary>
/// A job that can wait. The in-process receiver hands out every job dispatched without
/// <see cref="Deferred"/> first, so a batch of these, such as the nightly bank sweep, never
/// holds up something a person is waiting on.
/// </summary>
public interface IDeferrableJob : IJob
{
    /// <summary>Whether this dispatch can wait behind the rest.</summary>
    bool Deferred { get; }
}
