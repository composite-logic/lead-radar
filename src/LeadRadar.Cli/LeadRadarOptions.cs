using System;
using System.IO;
using LeadRadar.Infrastructure.Playbook;
using Microsoft.Extensions.Options;

namespace LeadRadar.Cli;

/// <summary>
/// Runtime configuration options for the Lead Radar CLI, validated eagerly on startup via <see cref="LeadRadarOptionsValidator"/>.
/// </summary>
public sealed class LeadRadarOptions
{
    /// <summary>Path to the local WAL-mode SQLite database.</summary>
    public string DatabasePath { get; set; } = Path.Combine(".lead-radar", "leads.db");

    /// <summary>Optional path to an external JSON playbook overriding the embedded Composite Logic defaults.</summary>
    public string? PlaybookPath { get; set; }

    /// <summary>Optional GitHub Personal Access Token increasing GitHub REST API search quota.</summary>
    public string? GitHubToken { get; set; }

    /// <summary>Maximum allowed HTTP response body bytes per request (default 1 MB).</summary>
    public int MaxResponseBytes { get; set; } = 1_048_576;

    /// <summary>Per-request HTTP timeout in seconds.</summary>
    public int HttpTimeoutSeconds { get; set; } = 10;
}

/// <summary>
/// Validates <see cref="LeadRadarOptions"/> eagerly during DI startup.
/// </summary>
public sealed class LeadRadarOptionsValidator : IValidateOptions<LeadRadarOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, LeadRadarOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.DatabasePath))
        {
            return ValidateOptionsResult.Fail("DatabasePath must not be empty.");
        }

        if (options.MaxResponseBytes is < 65_536 or > 10_485_760)
        {
            return ValidateOptionsResult.Fail("MaxResponseBytes must be between 65536 (64 KB) and 10485760 (10 MB).");
        }

        if (options.HttpTimeoutSeconds is < 2 or > 60)
        {
            return ValidateOptionsResult.Fail("HttpTimeoutSeconds must be between 2 and 60 seconds.");
        }

        if (!string.IsNullOrWhiteSpace(options.PlaybookPath))
        {
            try
            {
                _ = JsonPlaybookLoader.LoadOrDefault(options.PlaybookPath);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
            {
                return ValidateOptionsResult.Fail($"Playbook validation failed: {ex.Message}");
            }
        }

        return ValidateOptionsResult.Success;
    }
}
