using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace LeaderElection.DistributedCache;

/// <summary>
/// Validates <see cref="DistributedCacheSettings"/> instances.
/// </summary>
[OptionsValidator]
public partial class DistributedCacheSettingsValidator : IValidateOptions<DistributedCacheSettings>
{
    /// <summary>
    /// Validates that <see cref="DistributedCacheSettings.LockExpiry"/> is positive.
    /// </summary>
    /// <param name="lockExpiry">The lock expiry to validate.</param>
    /// <returns><see cref="ValidationResult.Success"/> if valid; otherwise, a <see cref="ValidationResult"/> describing the error.</returns>
    public static ValidationResult? ValidateLockExpiry(TimeSpan lockExpiry) =>
        lockExpiry > TimeSpan.Zero
            ? ValidationResult.Success
            : new ValidationResult(
                $"{nameof(DistributedCacheSettings.LockExpiry)} must be positive."
            );
}
