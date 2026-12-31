using System;
using System.IO;
using System.Text.Json;
using LeadRadar.Core.Playbook;
using LeadRadar.Infrastructure.Serialization;

namespace LeadRadar.Infrastructure.Playbook;

/// <summary>
/// Loads and validates optional externalized JSON playbooks using AOT-safe source-generated deserialization.
/// </summary>
public static class JsonPlaybookLoader
{
    /// <summary>
    /// Loads a <see cref="RadarPlaybook"/> from disk when <paramref name="playbookPath"/> is specified; otherwise returns <see cref="DefaultPlaybook.Create"/>.
    /// </summary>
    public static RadarPlaybook LoadOrDefault(string? playbookPath)
    {
        if (string.IsNullOrWhiteSpace(playbookPath))
        {
            return DefaultPlaybook.Create();
        }

        if (!File.Exists(playbookPath))
        {
            throw new FileNotFoundException($"Playbook file not found: '{playbookPath}'.", playbookPath);
        }

        var json = File.ReadAllText(playbookPath);
        var playbook = JsonSerializer.Deserialize(json, LeadRadarJsonContext.Default.RadarPlaybook)
            ?? throw new InvalidOperationException($"Failed to parse playbook JSON from '{playbookPath}'.");

        var errors = playbook.Validate();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"Invalid playbook '{playbookPath}': {string.Join("; ", errors)}");
        }

        return playbook;
    }
}
