using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace LeaderElection.FusionCache;

/// <summary>
/// Validates <see cref="FusionCacheSettings"/> instances.
/// </summary>
[OptionsValidator]
public partial class FusionCacheSettingsValidator : IValidateOptions<FusionCacheSettings>
{
    /// <summary>
    /// Validates that <see cref="FusionCacheSettings.LockExpiry"/> is positive.
    /// </summary>
    /// <param name="lockExpiry">The lock expiry to validate.</param>
    /// <returns><see cref="ValidationResult.Success"/> if valid; otherwise, a <see cref="ValidationResult"/> describing the error.</returns>
    public static ValidationResult? ValidateLockExpiry(TimeSpan lockExpiry) =>
        lockExpiry > TimeSpan.Zero
            ? ValidationResult.Success
            : new ValidationResult($"{nameof(FusionCacheSettings.LockExpiry)} must be positive.");
}
