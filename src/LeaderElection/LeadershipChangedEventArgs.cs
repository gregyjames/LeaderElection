namespace LeaderElection;

/// <summary>
/// Provides data for the <see cref="ILeaderElection.LeadershipChanged"/> event.
/// </summary>
/// <param name="isLeader">Indicates whether this instance is now the leader.</param>
public sealed class LeadershipChangedEventArgs(bool isLeader) : EventArgs
{
    /// <summary>
    /// Gets a value indicating whether this instance is currently the leader.
    /// </summary>
    public bool IsLeader { get; } = isLeader;
}
