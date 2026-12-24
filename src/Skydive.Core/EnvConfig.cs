using System.Globalization;

namespace Skydive.Core;

public enum TerraImageDetail
{
    Auto,
    Low,
    High
}

/// <summary>
/// Centralized, testable runtime environment configuration parser aligned with macOS EnvConfig
/// (PR #33 capture width &amp; image detail, PR #39 far-field/active-turn VAD floors, PR #42 pointer marker &amp; overlay capturable).
/// </summary>
public static class SkydiveEnvConfig
{
    public const string CaptureMaxWidthEnvVar = "SKYDIVE_CAPTURE_MAX_WIDTH";
    public const string ImageDetailEnvVar = "SKYDIVE_IMAGE_DETAIL";
    public const string VadMinUtterancePeakRmsEnvVar = "SKYDIVE_VAD_MIN_UTTERANCE_PEAK_RMS";
    public const string VadActiveTurnMinPeakRmsEnvVar = "SKYDIVE_VAD_ACTIVE_TURN_MIN_PEAK_RMS";
    public const string PointerMarkerEnvVar = "SKYDIVE_POINTER_MARKER";
    public const string OverlayCapturableEnvVar = "SKYDIVE_OVERLAY_CAPTURABLE";
    public const string ClickEffectStyleEnvVar = "SKYDIVE_CLICK_EFFECT_STYLE";
    public const string SmartTurnEarlyMinSilenceMsEnvVar = "SKYDIVE_SMART_TURN_EARLY_MIN_SILENCE_MS";
    public const string SmartTurnEarlyThresholdEnvVar = "SKYDIVE_SMART_TURN_EARLY_THRESHOLD";
    public const string KvWarmupEnvVar = "SKYDIVE_KV_WARMUP";

    /// <summary>Phase 0 benchmark sweet spot (`1056px`): cuts uncached vision tokens ~42% while preserving coordinate accuracy (PR #33).</summary>
    public const int DefaultCaptureMaxWidth = 1056;
    public const int MinCaptureMaxWidth = 640;
    public const int MaxCaptureMaxWidth = 1600;

    /// <summary>Near-field utterance peak linear RMS floor required to commit to ASR (PR #39 Issue #18).</summary>
    public const double DefaultVadMinUtterancePeakRms = 0.015;
    /// <summary>Stricter near-field utterance peak linear RMS floor required to barge in on an active turn (PR #39 review).</summary>
    public const double DefaultVadActiveTurnMinPeakRms = 0.024;
    public const double MaxVadPeakRmsThreshold = 0.5;
    /// <summary>Minimum trailing silence (ms) before running a stepped high-confidence early Smart-Turn probe (PR #48).</summary>
    public const int DefaultSmartTurnEarlyMinSilenceMs = 220;
    /// <summary>High-confidence completion probability threshold in [0, 1] required for early stepped Smart-Turn commits (PR #48).</summary>
    public const double DefaultSmartTurnEarlyThreshold = 0.92;

    public static int ResolveCaptureMaxWidth(Func<string, string?>? envReader = null)
    {
        envReader ??= Environment.GetEnvironmentVariable;
        return ParseCaptureMaxWidth(envReader(CaptureMaxWidthEnvVar));
    }

    public static int ParseCaptureMaxWidth(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return Math.Clamp(parsed, MinCaptureMaxWidth, MaxCaptureMaxWidth);
        }
        return DefaultCaptureMaxWidth;
    }

    public static TerraImageDetail ResolveImageDetail(Func<string, string?>? envReader = null)
    {
        envReader ??= Environment.GetEnvironmentVariable;
        return ParseImageDetail(envReader(ImageDetailEnvVar));
    }

    public static TerraImageDetail ParseImageDetail(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return TerraImageDetail.Auto;

        return raw.Trim().ToLowerInvariant() switch
        {
            "low" => TerraImageDetail.Low,
            "high" => TerraImageDetail.High,
            "auto" => TerraImageDetail.Auto,
            _ => TerraImageDetail.Auto
        };
    }

    public static string ToWireValue(this TerraImageDetail detail) => detail switch
    {
        TerraImageDetail.Low => "low",
        TerraImageDetail.High => "high",
        _ => "auto"
    };

    public static double ResolveVadMinUtterancePeakRms(Func<string, string?>? envReader = null)
    {
        envReader ??= Environment.GetEnvironmentVariable;
        return ParseVadPeakRms(envReader(VadMinUtterancePeakRmsEnvVar), DefaultVadMinUtterancePeakRms);
    }

    public static double ResolveVadActiveTurnMinPeakRms(Func<string, string?>? envReader = null)
    {
        envReader ??= Environment.GetEnvironmentVariable;
        return ParseVadPeakRms(envReader(VadActiveTurnMinPeakRmsEnvVar), DefaultVadActiveTurnMinPeakRms);
    }

    public static double ParseVadPeakRms(string? raw, double defaultValue)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            return Math.Clamp(parsed, 0.0, MaxVadPeakRmsThreshold);
        }
        return Math.Clamp(defaultValue, 0.0, MaxVadPeakRmsThreshold);
    }

    public static bool ResolvePointerMarkerEnabled(Func<string, string?>? envReader = null)
    {
        envReader ??= Environment.GetEnvironmentVariable;
        return ParseBoolDefaultTrue(envReader(PointerMarkerEnvVar));
    }

    public static bool ResolveOverlayCapturable(Func<string, string?>? envReader = null)
    {
        envReader ??= Environment.GetEnvironmentVariable;
        return ParseBoolDefaultTrue(envReader(OverlayCapturableEnvVar));
    }

    /// <summary>
    /// Resolves an optional explicit environment override for <see cref="ClickEffectStyle"/>
    /// (<c>SKYDIVE_CLICK_EFFECT_STYLE=aurora|spark|classic|off</c>). Returns <c>null</c> when unset/invalid
    /// so user preferences remain authoritative.
    /// </summary>
    public static ClickEffectStyle? ResolveClickEffectStyle(Func<string, string?>? envReader = null)
    {
        envReader ??= Environment.GetEnvironmentVariable;
        string? raw = envReader(ClickEffectStyleEnvVar);
        return ClickEffectStyleExtensions.TryParse(raw, out var style) ? style : null;
    }

    /// <summary>
    /// Explicit environment override for <c>SKYDIVE_SMART_TURN_EARLY_MIN_SILENCE_MS</c>, or <c>null</c> when unset/invalid.
    /// Accepts <c>"0"</c>, <c>"off"</c>, <c>"false"</c>, <c>"none"</c>, or <c>"disabled"</c> to disable early stepped Smart-Turn probing (PR #48).
    /// </summary>
    public static int? ResolveSmartTurnEarlyMinSilenceMsOverride(Func<string, string?>? envReader = null)
    {
        envReader ??= Environment.GetEnvironmentVariable;
        string? raw = envReader(SmartTurnEarlyMinSilenceMsEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string trimmed = raw.Trim();
        switch (trimmed.ToLowerInvariant())
        {
            case "0":
            case "off":
            case "false":
            case "none":
            case "disabled":
                return 0;
            default:
                if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed >= 0)
                    return parsed;
                return null;
        }
    }

    public static int ResolveSmartTurnEarlyMinSilenceMs(Func<string, string?>? envReader = null) =>
        ResolveSmartTurnEarlyMinSilenceMsOverride(envReader) ?? DefaultSmartTurnEarlyMinSilenceMs;

    /// <summary>
    /// Explicit environment override for <c>SKYDIVE_SMART_TURN_EARLY_THRESHOLD</c>, clamped to <c>[0, 1]</c>,
    /// or <c>null</c> when unset/invalid (PR #48).
    /// </summary>
    public static double? ResolveSmartTurnEarlyThresholdOverride(Func<string, string?>? envReader = null)
    {
        envReader ??= Environment.GetEnvironmentVariable;
        string? raw = envReader(SmartTurnEarlyThresholdEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            return Math.Clamp(parsed, 0.0, 1.0);
        }
        return null;
    }

    public static double ResolveSmartTurnEarlyThreshold(Func<string, string?>? envReader = null) =>
        ResolveSmartTurnEarlyThresholdOverride(envReader) ?? DefaultSmartTurnEarlyThreshold;

    /// <summary>
    /// Enables isolated 1-token Tier-1 KV Prompt Cache warmup on <c>/openai/v1/responses</c>
    /// (<c>SKYDIVE_KV_WARMUP</c>, default <c>true</c>; <c>"0"</c>/<c>"false"</c>/<c>"no"</c>/<c>"off"</c> disables) (PR #49).
    /// </summary>
    public static bool ResolveKvWarmupEnabled(Func<string, string?>? envReader = null)
    {
        envReader ??= Environment.GetEnvironmentVariable;
        return ParseBoolDefaultTrue(envReader(KvWarmupEnvVar));
    }

    private static bool ParseBoolDefaultTrue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        return raw.Trim().ToLowerInvariant() is not ("0" or "false" or "no" or "off");
    }
}
