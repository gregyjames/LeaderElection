using System.ComponentModel.DataAnnotations;

namespace LeaderElection;

/// <summary>
/// Provides validation methods for <see cref="LeaderElectionSettingsBase"/> properties.
/// </summary>
public static class BaseSettingsValidator
{
    /// <summary>
    /// Validates that <see cref="LeaderElectionSettingsBase.RenewInterval"/> is positive.
    /// </summary>
    /// <param name="renewInterval">The renewal interval to validate.</param>
    /// <returns><see cref="ValidationResult.Success"/> if valid; otherwise, a <see cref="ValidationResult"/> describing the error.</returns>
    public static ValidationResult? ValidateRenewInterval(TimeSpan renewInterval) =>
        renewInterval > TimeSpan.Zero
            ? ValidationResult.Success
            : new ValidationResult(
                $"{nameof(LeaderElectionSettingsBase.RenewInterval)} must be positive."
            );

    /// <summary>
    /// Validates that <see cref="LeaderElectionSettingsBase.RetryInterval"/> is positive.
    /// </summary>
    /// <param name="retryInterval">The retry interval to validate.</param>
    /// <returns><see cref="ValidationResult.Success"/> if valid; otherwise, a <see cref="ValidationResult"/> describing the error.</returns>
    public static ValidationResult? ValidateRetryInterval(TimeSpan retryInterval) =>
        retryInterval > TimeSpan.Zero
            ? ValidationResult.Success
            : new ValidationResult(
                $"{nameof(LeaderElectionSettingsBase.RetryInterval)} must be positive."
            );

    /// <summary>
    /// Validates that <see cref="LeaderElectionSettingsBase.MaxRetryInterval"/> is greater than or equal to <see cref="LeaderElectionSettingsBase.RetryInterval"/>.
    /// </summary>
    /// <param name="maxRetryInterval">The maximum retry interval to validate.</param>
    /// <param name="context">The validation context containing the settings instance.</param>
    /// <returns><see cref="ValidationResult.Success"/> if valid; otherwise, a <see cref="ValidationResult"/> describing the error.</returns>
    public static ValidationResult? ValidateMaxRetryInterval(
        TimeSpan maxRetryInterval,
        ValidationContext context
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        var settings = (LeaderElectionSettingsBase)context.ObjectInstance;
        return maxRetryInterval >= settings.RetryInterval
            ? ValidationResult.Success
            : new ValidationResult(
                $"{nameof(LeaderElectionSettingsBase.MaxRetryInterval)} must be greater than or equal to {nameof(LeaderElectionSettingsBase.RetryInterval)}."
            );
    }
}
