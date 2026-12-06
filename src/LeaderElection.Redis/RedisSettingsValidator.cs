using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace LeaderElection.Redis;

/// <summary>
/// Validates <see cref="RedisSettings"/> instances.
/// </summary>
[OptionsValidator]
public partial class RedisSettingsValidator : IValidateOptions<RedisSettings>
{
    /// <summary>
    /// Validates that <see cref="RedisSettings.LockExpiry"/> is positive.
    /// </summary>
    /// <param name="lockExpiry">The lock expiry to validate.</param>
    /// <returns><see cref="ValidationResult.Success"/> if valid; otherwise, a <see cref="ValidationResult"/> describing the error.</returns>
    public static ValidationResult? ValidateLockExpiry(TimeSpan lockExpiry) =>
        lockExpiry > TimeSpan.Zero
            ? ValidationResult.Success
            : new ValidationResult($"{nameof(RedisSettings.LockExpiry)} must be positive.");
}
