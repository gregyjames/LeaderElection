namespace LeaderElection;

/// <summary>
/// Provides data for the <see cref="ILeaderElection.ErrorOccurred"/> event.
/// </summary>
/// <param name="ex">The exception that occurred during leader election.</param>
public sealed class LeadershipExceptionEventArgs(Exception ex) : EventArgs
{
    /// <summary>
    /// Gets the exception that occurred during leader election.
    /// </summary>
    public Exception LeadershipException { get; } = ex;
}
