using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace LeaderElection.BlobStorage;

/// <summary>
/// Validates <see cref="BlobStorageSettings"/> instances.
/// </summary>
[OptionsValidator]
public partial class BlobStorageSettingsValidator : IValidateOptions<BlobStorageSettings>
{
    /// <summary>
    /// Validates that <see cref="BlobStorageSettings.LeaseDuration"/> is between 15 and 60 seconds, or -1 for infinite.
    /// </summary>
    /// <param name="leaseDuration">The lease duration to validate.</param>
    /// <returns><see cref="ValidationResult.Success"/> if valid; otherwise, a <see cref="ValidationResult"/> describing the error.</returns>
    public static ValidationResult? IsValidLeaseDuration(TimeSpan leaseDuration) =>
        leaseDuration.TotalSeconds is -1 or >= 15 and <= 60
            ? ValidationResult.Success
            : new ValidationResult(
                $"{nameof(BlobStorageSettings.LeaseDuration)} must be between 15 and 60 seconds, or -1 for infinite."
            );
}
