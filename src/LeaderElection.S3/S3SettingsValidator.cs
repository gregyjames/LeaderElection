using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace LeaderElection.S3;

/// <summary>
/// Validates <see cref="S3Settings"/> instances.
/// </summary>
[OptionsValidator]
public partial class S3SettingsValidator : IValidateOptions<S3Settings>
{
    /// <summary>
    /// Validates that <see cref="S3Settings.LeaseDuration"/> is positive.
    /// </summary>
    /// <param name="leaseDuration">The lease duration to validate.</param>
    /// <returns><see cref="ValidationResult.Success"/> if valid; otherwise, a <see cref="ValidationResult"/> describing the error.</returns>
    public static ValidationResult? ValidateLeaseDuration(TimeSpan leaseDuration) =>
        leaseDuration > TimeSpan.Zero
            ? ValidationResult.Success
            : new ValidationResult($"{nameof(S3Settings.LeaseDuration)} must be positive.");
}
