namespace LeadRadar.Core.Domain;

/// <summary>
/// Composite Logic commercial offer track matched to a qualified prospect's observed pain.
/// </summary>
public enum OfferTrack
{
    /// <summary>Fixed-scope $2,500 AI Margin &amp; AWS Cost Diagnostic.</summary>
    AiMarginDiagnostic = 0,

    /// <summary>Fixed-scope $15,000 Production AI Unlock &amp; Resilience Sprint.</summary>
    ProductionAiUnlockSprint = 1,

    /// <summary>MeterHold deterministic AI spend-cap &amp; runaway-loop shadow pilot.</summary>
    MeterHoldShadowPilot = 2
}

/// <summary>
/// Display labels and slugs for <see cref="OfferTrack"/> values.
/// </summary>
public static class OfferTrackMetadata
{
    /// <summary>Returns the display label for an offer track.</summary>
    public static string GetDisplayName(OfferTrack track) => track switch
    {
        OfferTrack.AiMarginDiagnostic => "$2,500 AI Margin Diagnostic",
        OfferTrack.ProductionAiUnlockSprint => "$15,000 Production AI Unlock Sprint",
        OfferTrack.MeterHoldShadowPilot => "MeterHold Shadow Pilot",
        _ => track.ToString()
    };

    /// <summary>Returns the CLI slug for an offer track.</summary>
    public static string GetSlug(OfferTrack track) => track switch
    {
        OfferTrack.AiMarginDiagnostic => "diagnostic",
        OfferTrack.ProductionAiUnlockSprint => "sprint",
        OfferTrack.MeterHoldShadowPilot => "meterhold",
        _ => "diagnostic"
    };

    /// <summary>Parses a CLI offer slug or enum name into an <see cref="OfferTrack"/>.</summary>
    public static bool TryParse(string? raw, out OfferTrack track)
    {
        track = OfferTrack.AiMarginDiagnostic;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "diagnostic":
            case "aimargindiagnostic":
                track = OfferTrack.AiMarginDiagnostic;
                return true;
            case "sprint":
            case "productionaiunlocksprint":
                track = OfferTrack.ProductionAiUnlockSprint;
                return true;
            case "meterhold":
            case "meterholdshadowpilot":
                track = OfferTrack.MeterHoldShadowPilot;
                return true;
            default:
                return false;
        }
    }
}
