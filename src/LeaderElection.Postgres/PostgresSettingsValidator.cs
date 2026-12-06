using Microsoft.Extensions.Options;

namespace LeaderElection.Postgres;

/// <summary>
/// Validates <see cref="PostgresSettings"/> instances.
/// </summary>
[OptionsValidator]
public partial class PostgresSettingsValidator : IValidateOptions<PostgresSettings> { }
