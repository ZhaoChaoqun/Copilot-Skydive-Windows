using System.Globalization;
using System.Text;

namespace Skydive.Core;

public enum TerraImageDetail
{
    Auto,
    Low,
    High
}

public enum JevMode
{
    Off,
    Shadow,
    Active
}

/// <summary>
/// Controls narration vs. executable desktop action ordering in the system prompt
/// (<c>SKYDIVE_REPLY_ACTION_ORDER</c>, macOS PR #175).
/// </summary>
public enum ReplyActionOrder
{
    /// <summary>Default: emit executable desktop action lines first; optional brief progress narration after.</summary>
    ActionBeforeReply = 0,

    /// <summary>Allow a single brief progress narration line before the first desktop command.</summary>
    ReplyBeforeAction = 1
}

public static class ReplyActionOrderExtensions
{
    public static string ToWireValue(this ReplyActionOrder order) => order switch
    {
        ReplyActionOrder.ReplyBeforeAction => "reply_before_action",
        _ => "action_before_reply"
    };

    public static ReplyActionOrder Parse(string? raw)
    {
        string? normalized = raw?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized))
            return ReplyActionOrder.ActionBeforeReply;

        return normalized switch
        {
            "reply_before_action" or "reply-before-action" or "reply_first" or "reply-first" or "reply"
                => ReplyActionOrder.ReplyBeforeAction,
            "action_before_reply" or "action-before-reply" or "action_first" or "action-first" or "action"
                => ReplyActionOrder.ActionBeforeReply,
            _ => ReplyActionOrder.ActionBeforeReply
        };
    }
}

/// <summary>
/// Centralized, testable runtime environment configuration &amp; <c>.env</c> loader aligned 1:1 with macOS <c>EnvConfig</c>
/// (dotenv parsing &amp; search-path precedence, <c>AZURE_OPENAI_ENDPOINT</c> / <c>AZURE_OPENAI_API_KEY</c>,
/// PR #33 capture width &amp; image detail, PR #39 far-field/active-turn VAD floors, PR #42 pointer marker &amp; overlay capturable,
/// PR #48 stepped Smart-Turn, PR #49 KV warmup, PR #53 speculative Partial ASR).
/// </summary>
public static class SkydiveEnvConfig
{
    public const string EnvFileEnvVar = "SKYDIVE_ENV_FILE";
    public const string ResponsesEndpointEnvVar = "SKYDIVE_RESPONSES_ENDPOINT";
    public const string AzureEndpointEnvVar = "AZURE_OPENAI_ENDPOINT";
    public const string AzureOpenAiBaseUrlEnvVar = "AZURE_OPENAI_BASE_URL";
    public const string AzureApiKeyEnvVar = "AZURE_OPENAI_API_KEY";
    public const string AzureTenantIdEnvVar = "SKYDIVE_AZURE_TENANT_ID";
    public const string DecisionBackendEnvVar = "SKYDIVE_DECISION_BACKEND";
    public const string DecisionLocalUrlEnvVar = "SKYDIVE_DECISION_LOCAL_URL";
    public const string GemmaDecisionThresholdEnvVar = "SKYDIVE_GEMMA_DECISION_THRESHOLD";
    public const string DecisionEndpointEnvVar = "SKYDIVE_DECISION_ENDPOINT";
    public const string DecisionApiKeyEnvVar = "SKYDIVE_DECISION_API_KEY";
    public const string TerraModelEnvVar = "SKYDIVE_TERRA_MODEL";
    public const string TerraMaxOutputTokensEnvVar = "SKYDIVE_TERRA_MAX_OUTPUT_TOKENS";
    public const string ReplyActionOrderEnvVar = "SKYDIVE_REPLY_ACTION_ORDER";
    public const string MaxContinuationTurnsEnvVar = "SKYDIVE_MAX_CONTINUATION_TURNS";
    public const string ContinuationSpeechHoldMsEnvVar = "SKYDIVE_CONTINUATION_SPEECH_HOLD_MS";
    public const string PostEnterSettleMsEnvVar = "SKYDIVE_POST_ENTER_SETTLE_MS";
    public const string TranscriptionModelEnvVar = "SKYDIVE_TRANSCRIPTION_MODEL";
    public const string TranscriptionUrlEnvVar = "SKYDIVE_TRANSCRIPTION_URL";
    public const string TranscriptionApiKeyEnvVar = "SKYDIVE_TRANSCRIPTION_API_KEY";
    public const string CaptureMaxWidthEnvVar = "SKYDIVE_CAPTURE_MAX_WIDTH";
    public const string ImageDetailEnvVar = "SKYDIVE_IMAGE_DETAIL";
    public const string VadMinUtterancePeakRmsEnvVar = "SKYDIVE_VAD_MIN_UTTERANCE_PEAK_RMS";
    public const string VadActiveTurnMinPeakRmsEnvVar = "SKYDIVE_VAD_ACTIVE_TURN_MIN_PEAK_RMS";
    public const string OverlayCapturableEnvVar = "SKYDIVE_OVERLAY_CAPTURABLE";
    public const string VoiceHoldEnabledEnvVar = "SKYDIVE_VOICE_HOLD_ENABLED";
    public const string SkipOnboardingEnvVar = "SKYDIVE_SKIP_ONBOARDING";
    public const string ClickEffectStyleEnvVar = "SKYDIVE_CLICK_EFFECT_STYLE";
    public const string SmartTurnProbeSilenceMsEnvVar = "SKYDIVE_SMART_TURN_PROBE_SILENCE_MS";
    public const string SmartTurnRecheckIntervalMsEnvVar = "SKYDIVE_SMART_TURN_RECHECK_INTERVAL_MS";
    public const string SmartTurnEarlyMinSilenceMsEnvVar = "SKYDIVE_SMART_TURN_EARLY_MIN_SILENCE_MS";
    public const string SmartTurnEarlyThresholdEnvVar = "SKYDIVE_SMART_TURN_EARLY_THRESHOLD";
    public const string SmartTurnTentativeCommitMsEnvVar = "SKYDIVE_SMART_TURN_TENTATIVE_COMMIT_MS";
    public const string SmartTurnShadowProbesEnvVar = "SKYDIVE_SMART_TURN_SHADOW_PROBES";
    public const string AsrFinalTimeoutSecondsEnvVar = "SKYDIVE_ASR_FINAL_TIMEOUT_SECONDS";
    public const string TranscriptionIdleDormancySecondsEnvVar = "SKYDIVE_TRANSCRIPTION_IDLE_DORMANCY_SECONDS";
    public const string KvWarmupEnvVar = "SKYDIVE_KV_WARMUP";
    public const string VisualKvWarmupEnvVar = "SKYDIVE_VISUAL_KV_WARMUP";
    public const string SpeculativePartialAsrEnvVar = "SKYDIVE_SPECULATIVE_PARTIAL_ASR";
    public const string JevModeEnvVar = "SKYDIVE_JEV_MODE";
    public const string VoiceInteractionModeEnvVar = "SKYDIVE_VOICE_INTERACTION_MODE";
    public const string VoiceCuesEnvVar = "SKYDIVE_VOICE_CUES";
    public const string SpeakerEmbeddingEnvVar = "SKYDIVE_SPEAKER_EMBEDDING";
    public const string SpeakerEmbeddingModelsDirEnvVar = "SKYDIVE_SPEAKER_EMBEDDING_MODELS_DIR";
    public const string SpeakerOwnerHighThresholdEnvVar = "SKYDIVE_SPEAKER_OWNER_HIGH_THRESHOLD";
    public const string SpeakerOwnerMediumThresholdEnvVar = "SKYDIVE_SPEAKER_OWNER_MEDIUM_THRESHOLD";
    public const string SpeakerOverlapCosineThresholdEnvVar = "SKYDIVE_SPEAKER_OVERLAP_COSINE_THRESHOLD";
    public const string SpeakerAutoEnrollMinSnrDbEnvVar = "SKYDIVE_SPEAKER_AUTO_ENROLL_MIN_SNR_DB";
    public const string SpeakerAdmissionModeEnvVar = "SKYDIVE_SPEAKER_ADMISSION_MODE";
    public const string DualRailDiarizationEnabledEnvVar = "SKYDIVE_DUAL_RAIL_DIARIZATION_ENABLED";
    public const string DualRailModelEnvVar = "SKYDIVE_DUAL_RAIL_MODEL";
    public const string DualRailEndpointEnvVar = "SKYDIVE_DUAL_RAIL_ENDPOINT";
    public const string DualRailKeywordsEnvVar = "SKYDIVE_DUAL_RAIL_KEYWORDS";

    /// <summary>Default high-confidence Owner cosine similarity threshold (macOS PR #136).</summary>
    public const float DefaultSpeakerOwnerHighThreshold = 0.62f;
    /// <summary>Default medium-confidence Owner cosine similarity threshold (macOS PR #136).</summary>
    public const float DefaultSpeakerOwnerMediumThreshold = 0.48f;
    /// <summary>Hard ceiling for Owner medium threshold so calibrated-bucket consistency stays strictly above it (macOS PR #136).</summary>
    public const float MaxSpeakerOwnerMediumThreshold = 0.95f;
    /// <summary>Default consecutive 1.5s sliding-window cosine threshold below which overlap/mixed speech triggers (macOS PR #136).</summary>
    public const float DefaultSpeakerOverlapCosineThreshold = 0.35f;
    /// <summary>Non-weakening minimum dynamic SNR (dB) required for silent Owner voiceprint auto-enrollment (macOS PR #136).</summary>
    public const double DefaultSpeakerAutoEnrollMinSnrDb = 15.0;
    public const double MaxSpeakerAutoEnrollMinSnrDb = 60.0;

    /// <summary>Default maximum output tokens per Terra response (PR #62 TPM hardening, clamped to 16..16384).</summary>
    public const int DefaultTerraMaxOutputTokens = 1024;
    public const int MinTerraMaxOutputTokens = 16;
    public const int MaxTerraMaxOutputTokens = 16_384;
    /// <summary>Default maximum LLM continuation turns per user request (`SKYDIVE_MAX_CONTINUATION_TURNS`, PR #126; `0` disables cap).</summary>
    public const int DefaultMaxContinuationTurns = 150;
    /// <summary>Default bounded continuation-boundary follow-up speech hold window (`SKYDIVE_CONTINUATION_SPEECH_HOLD_MS`, macOS #170 + #173 net default `2800ms`; `0` disables).</summary>
    public const double DefaultContinuationSpeechHoldMs = 2800.0;
    public const double MaxContinuationSpeechHoldMs = 5000.0;
    /// <summary>Default brief UI settle wait (ms) after a commit key (`press enter`/`return`) before continuation screenshot (`SKYDIVE_POST_ENTER_SETTLE_MS`, macOS #196 default `350ms`; `0` disables).</summary>
    public const double DefaultPostEnterSettleMs = 350.0;
    public const double MaxPostEnterSettleMs = 2000.0;

    /// <summary>Phase 0 benchmark sweet spot (`1056px`): cuts uncached vision tokens ~42% while preserving coordinate accuracy (PR #33).</summary>
    public const int DefaultCaptureMaxWidth = 1056;
    public const int MinCaptureMaxWidth = 640;
    public const int MaxCaptureMaxWidth = 1600;

    /// <summary>Near-field utterance peak linear RMS floor required to commit to ASR (PR #39 Issue #18).</summary>
    public const double DefaultVadMinUtterancePeakRms = 0.015;
    /// <summary>Stricter near-field utterance peak linear RMS floor required to barge in on an active turn (PR #39 review).</summary>
    public const double DefaultVadActiveTurnMinPeakRms = 0.024;
    public const double MaxVadPeakRmsThreshold = 0.5;
    /// <summary>Standard trailing silence duration (ms) before running the Smart-Turn end-of-turn probe (PR #86).</summary>
    public const int DefaultSmartTurnProbeSilenceMs = 480;
    /// <summary>Post-480ms Smart-Turn re-probe interval (ms) while trailing silence continues after an incomplete prediction (PR #113, 2x40ms frames).</summary>
    public const int DefaultSmartTurnRecheckIntervalMs = 80;
    /// <summary>Minimum trailing silence (ms) before running a stepped high-confidence early Smart-Turn probe (PR #48 + PR #86, clears 240-360ms comma pauses).</summary>
    public const int DefaultSmartTurnEarlyMinSilenceMs = 380;
    /// <summary>High-confidence completion probability threshold in [0, 1] required for early stepped Smart-Turn commits (PR #113: calibrated to 0.91).</summary>
    public const double DefaultSmartTurnEarlyThreshold = 0.91;
    /// <summary>Trailing silence (ms) at which a tentative cloud ASR commit starts while keeping the parallel continuation guard active until SmartTurnMaxSilenceMs (PR #125; 0 disables).</summary>
    public const int DefaultSmartTurnTentativeCommitMs = 800;
    /// <summary>Opt-in observation-only passive 240ms/320ms Smart-Turn shadow telemetry probes (PR #113, default false).</summary>
    public const bool DefaultSmartTurnShadowProbesEnabled = false;
    /// <summary>Default per-utterance deadline (seconds) waiting for an ASR completed Final after commit (PR #114).</summary>
    public const double DefaultAsrFinalTimeoutSeconds = 3.0;
    public const double DefaultTranscriptionIdleDormancySeconds = 300.0;
    /// <summary>Consecutive timed-out ASR commits required before triggering bounded WebSocket stall recovery (PR #114).</summary>
    public const int DefaultAsrStallRecoveryTimeoutThreshold = 2;
    /// <summary>Minimum interval (seconds) between bounded ASR stall-recovery reconnect attempts (PR #114).</summary>
    public const double DefaultAsrStallRecoveryCooldownSeconds = 10.0;

    private static readonly string[] PrimaryEndpointKeys =
    [
        ResponsesEndpointEnvVar,
        AzureEndpointEnvVar,
        AzureOpenAiBaseUrlEnvVar
    ];

    private static readonly string[] PairedCredentialTrackedKeys =
    [
        ResponsesEndpointEnvVar,
        AzureEndpointEnvVar,
        AzureOpenAiBaseUrlEnvVar,
        AzureApiKeyEnvVar,
        DecisionEndpointEnvVar,
        DecisionApiKeyEnvVar,
        TranscriptionUrlEnvVar,
        TranscriptionApiKeyEnvVar
    ];

    private sealed record CachedDotEnvLayer(string Label, IReadOnlyDictionary<string, string> Values);

    private static readonly object DotEnvGate = new();
    private static IReadOnlyList<CachedDotEnvLayer>? _cachedDotEnvLayers;
    private static string? _cachedExplicitEnvFileRaw;
    private static bool _cachedUsedOverridePaths;
    private static IReadOnlyList<string>? _dotEnvSearchPathsOverride;

    /// <summary>
    /// Returns the deterministic 3-tier <c>.env</c> search paths in low-to-high precedence order (macOS PR #179):
    /// 1. Optional bundled defaults: <c>AppContext.BaseDirectory\.env</c> (and <c>Environment.ProcessPath</c> dir when distinct)
    /// 2. User runtime <c>.env</c>: <c>SKYDIVE_ENV_FILE</c> (when non-empty in process env), otherwise
    ///    <c>%LocalAppData%\CopilotSkydive\.env</c>
    /// Legacy <c>cwd\.env</c> and <c>..\.env</c> auto-loading are intentionally removed so running from a repo or
    /// arbitrary working directory never silently hijacks endpoints or credentials.
    /// Process environment variables (<see cref="Environment.GetEnvironmentVariable(string)"/>) always form Tier 3 (highest).
    /// </summary>
    public static IReadOnlyList<string> DefaultDotEnvSearchPaths(
        string? localAppDataDir = null,
        string? baseDirectory = null,
        string? currentDirectory = null,
        string? explicitEnvFile = null,
        Func<string, string?>? processEnvReader = null)
    {
        _ = currentDirectory; // Legacy cwd/.env & ../.env auto-loading retired (macOS PR #179).
        var paths = new List<string>(3);

        // Tier 1 (lowest fallback): bundled defaults next to the app binary.
        string baseDir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
            AddUniquePath(paths, Path.Combine(baseDir, ".env"));

        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            string? processDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrWhiteSpace(processDir))
                AddUniquePath(paths, Path.Combine(processDir, ".env"));
        }

        // Tier 2 (user runtime override): SKYDIVE_ENV_FILE when non-empty in process env, else %LocalAppData%\CopilotSkydive\.env.
        string? resolvedExplicit = ResolveExplicitEnvFilePath(explicitEnvFile, processEnvReader);
        if (!string.IsNullOrWhiteSpace(resolvedExplicit))
        {
            AddUniquePath(paths, resolvedExplicit);
        }
        else
        {
            string localAppData = string.IsNullOrWhiteSpace(localAppDataDir)
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : localAppDataDir;
            if (!string.IsNullOrWhiteSpace(localAppData))
                AddUniquePath(paths, Path.Combine(localAppData, "CopilotSkydive", ".env"));
        }

        return paths;
    }

    private static string? ResolveExplicitEnvFilePath(string? explicitEnvFile, Func<string, string?>? processEnvReader)
    {
        string? raw = !string.IsNullOrWhiteSpace(explicitEnvFile)
            ? explicitEnvFile
            : (processEnvReader is not null ? processEnvReader(EnvFileEnvVar) : Environment.GetEnvironmentVariable(EnvFileEnvVar));
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
                trimmed = Path.Combine(home, trimmed[2..]);
        }
        else if (trimmed == "~")
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
                trimmed = home;
        }
        return Environment.ExpandEnvironmentVariables(trimmed);
    }

    private static string? TryNormalizeFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try { return Path.GetFullPath(path); }
        catch { return null; }
    }

    private static void AddUniquePath(List<string> list, string candidate)
    {
        string? full = TryNormalizeFullPath(candidate);
        if (full is null)
            return;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (string.Equals(list[i], full, StringComparison.OrdinalIgnoreCase))
                list.RemoveAt(i);
        }
        list.Add(full);
    }

    private static List<(string Path, string Label)> LabelSearchPaths(
        IEnumerable<string> paths,
        string? localAppDataDir = null,
        string? baseDirectory = null,
        string? explicitEnvFile = null,
        Func<string, string?>? processEnvReader = null)
    {
        string? explicitNorm = TryNormalizeFullPath(ResolveExplicitEnvFilePath(explicitEnvFile, processEnvReader));
        string localRoot = string.IsNullOrWhiteSpace(localAppDataDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataDir;
        string? localNorm = string.IsNullOrWhiteSpace(localRoot)
            ? null
            : TryNormalizeFullPath(Path.Combine(localRoot, "CopilotSkydive", ".env"));
        string baseRoot = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        string? baseNorm = string.IsNullOrWhiteSpace(baseRoot) ? null : TryNormalizeFullPath(Path.Combine(baseRoot, ".env"));
        string? procNorm = string.IsNullOrWhiteSpace(baseDirectory) &&
                           Path.GetDirectoryName(Environment.ProcessPath) is { Length: > 0 } pDir
            ? TryNormalizeFullPath(Path.Combine(pDir, ".env"))
            : null;

        var dedup = new List<string>();
        foreach (string p in paths)
        {
            if (!string.IsNullOrWhiteSpace(p))
                AddUniquePath(dedup, p);
        }

        var result = new List<(string Path, string Label)>(dedup.Count);
        int customIndex = 0;
        foreach (string full in dedup)
        {
            string label;
            if (explicitNorm is not null && string.Equals(full, explicitNorm, StringComparison.OrdinalIgnoreCase))
                label = "explicit_env_file";
            else if (localNorm is not null && string.Equals(full, localNorm, StringComparison.OrdinalIgnoreCase))
                label = "local_appdata_dotenv";
            else if ((baseNorm is not null && string.Equals(full, baseNorm, StringComparison.OrdinalIgnoreCase)) ||
                     (procNorm is not null && string.Equals(full, procNorm, StringComparison.OrdinalIgnoreCase)))
                label = "app_base_dotenv";
            else
                label = $"custom_dotenv_{customIndex++}";
            result.Add((full, label));
        }
        return result;
    }

    /// <summary>
    /// Canonical resource identity key for paired-credential anti-splicing (macOS PR #179):
    /// normalizes <c>wss</c>/<c>https</c> -> <c>https</c>, <c>ws</c>/<c>http</c> -> <c>http</c>, host casing,
    /// default ports, and Azure AI/OpenAI suffixes (<c>.cognitiveservices.azure.com</c>, <c>.services.ai.azure.com</c>,
    /// <c>.openai.azure.com</c>) onto a single resource host while preserving non-default ports, rejecting userinfo,
    /// control characters, backslashes, and placeholder <c>your-resource</c> hosts.
    /// Returns <see langword="null"/> when empty or untrusted/malformed.
    /// </summary>
    public static string? NormalizeEndpointComparisonKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string trimmed = raw.Trim();
        if (trimmed.Contains('\\') || trimmed.Any(char.IsControl))
            return null;

        string withScheme = trimmed.Contains("://", StringComparison.Ordinal) ? trimmed : "https://" + trimmed;
        if (!Uri.TryCreate(withScheme, UriKind.Absolute, out Uri? uri) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            uri.UserInfo.Length > 0)
        {
            return null;
        }

        string rawScheme = uri.Scheme.ToLowerInvariant();
        string scheme = rawScheme switch
        {
            "https" or "wss" => "https",
            "http" or "ws" => "http",
            _ => rawScheme
        };

        string host = uri.IdnHost.ToLowerInvariant();
        bool isAzureResourceHost = false;
        string normalizedHost = host;
        ReadOnlySpan<string> azureSuffixes =
        [
            ".cognitiveservices.azure.com",
            ".services.ai.azure.com",
            ".openai.azure.com"
        ];
        foreach (string suffix in azureSuffixes)
        {
            if (host.EndsWith(suffix, StringComparison.Ordinal))
            {
                string prefix = host[..^suffix.Length];
                if (prefix.Length == 0 || prefix.Contains('.') ||
                    string.Equals(prefix, AzureConnection.DefaultResource, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
                normalizedHost = prefix + ".openai.azure.com";
                isAzureResourceHost = true;
                break;
            }
        }

        bool isDefaultPort = (scheme == "https" && (uri.Port == 443 || uri.Port <= 0)) ||
                             (scheme == "http" && (uri.Port == 80 || uri.Port <= 0));
        string portPart = isDefaultPort ? string.Empty : $":{uri.Port}";

        if (isAzureResourceHost)
            return $"{scheme}://{normalizedHost}{portPart}";

        string path = uri.AbsolutePath ?? string.Empty;
        while (path.Length > 1 && path.EndsWith('/'))
            path = path[..^1];
        if (path == "/")
            path = string.Empty;
        return $"{scheme}://{normalizedHost}{portPart}{path.ToLowerInvariant()}";
    }

    /// <summary>
    /// Returns <see langword="true"/> only when both endpoints normalize to the exact same non-null resource identity.
    /// </summary>
    public static bool AreSameNormalizedResource(string? leftEndpoint, string? rightEndpoint)
    {
        string? leftKey = NormalizeEndpointComparisonKey(leftEndpoint);
        string? rightKey = NormalizeEndpointComparisonKey(rightEndpoint);
        return leftKey is not null && rightKey is not null &&
               string.Equals(leftKey, rightKey, StringComparison.Ordinal);
    }

    /// <summary>
    /// Extracts a redacted lowercase host-only display label from an endpoint string (stripping scheme, path, query,
    /// and rejecting userinfo / malformed / placeholder <c>your-resource</c> values).
    /// </summary>
    public static string? TryExtractRedactedEndpointHost(string? raw)
    {
        if (NormalizeEndpointComparisonKey(raw) is null || string.IsNullOrWhiteSpace(raw))
            return null;
        string trimmed = raw.Trim();
        string withScheme = trimmed.Contains("://", StringComparison.Ordinal) ? trimmed : "https://" + trimmed;
        if (!Uri.TryCreate(withScheme, UriKind.Absolute, out Uri? uri) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            uri.UserInfo.Length > 0)
        {
            return null;
        }
        return uri.IdnHost.ToLowerInvariant();
    }

    /// <summary>
    /// Parses a standard <c>.env</c> file following macOS <c>EnvConfig.parseDotEnv</c> rules:
    /// skips blank and <c>#</c> comment lines, strips optional leading <c>export </c>, preserves internal <c>#</c>
    /// and escapes in quoted values, and strips whitespace-preceded inline <c>#</c> comments in unquoted values
    /// while preserving hex colors (<c>COLOR=#00ff00</c>) and URL fragments.
    /// </summary>
    public static Dictionary<string, string> ParseDotEnv(string? content)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(content))
            return result;

        // Strip leading UTF-8 BOM(s) so the first key never becomes "\uFEFFKEY".
        content = content.TrimStart('\uFEFF');

        using var reader = new StringReader(content);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            string cleanLine = line.StartsWith("export ", StringComparison.Ordinal)
                ? line[7..]
                : line;
            int eq = cleanLine.IndexOf('=');
            if (eq <= 0)
                continue;

            string key = cleanLine[..eq].Trim();
            if (key.Length == 0)
                continue;

            string rawVal = cleanLine[(eq + 1)..];
            result[key] = ParseDotEnvValue(rawVal);
        }

        return result;
    }

    internal static string ParseDotEnvValue(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length == 0)
            return string.Empty;

        char first = trimmed[0];
        if (first is '"' or '\'')
        {
            char quote = first;
            var sb = new StringBuilder(trimmed.Length);
            bool closed = false;
            for (int i = 1; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                if (quote == '"' && ch == '\\' && i + 1 < trimmed.Length)
                {
                    char esc = trimmed[++i];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case 'n': sb.Append('\n'); break;
                        case 't': sb.Append('\t'); break;
                        case 'r': sb.Append('\r'); break;
                        default:
                            sb.Append('\\');
                            sb.Append(esc);
                            break;
                    }
                    continue;
                }
                if (ch == quote)
                {
                    closed = true;
                    break;
                }
                sb.Append(ch);
            }
            return closed ? sb.ToString() : trimmed;
        }

        if (trimmed == "#" || trimmed.StartsWith("# ", StringComparison.Ordinal) || trimmed.StartsWith("#\t", StringComparison.Ordinal))
            return string.Empty;

        bool prevWasWhitespace = false;
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (ch == '#' && prevWasWhitespace)
                return raw[..i].Trim();
            prevWasWhitespace = ch is ' ' or '\t';
        }
        return trimmed;
    }

    /// <summary>
    /// Non-secret record of a `.env` key shadowed by a higher-priority `.env` layer or `process_env` (macOS PR #179).
    /// Contains ONLY key names and redacted source labels — never secret values or filesystem paths.
    /// </summary>
    public sealed record EnvConfigOverrideConflict(
        string Key,
        string WinningSource,
        IReadOnlyList<string> OverriddenSources);

    /// <summary>
    /// Immutable runtime configuration snapshot built by the unified 3-tier merger (macOS PR #179):
    /// carries effective values, redacted per-key provenance labels, override conflicts, cleared inherited
    /// API key names (paired-credential anti-splicing), and redacted startup endpoint diagnostics.
    /// </summary>
    public sealed class EnvConfigSnapshot
    {
        private readonly Func<string, string?>? _untrackedProcessEnvFallback;
        private readonly HashSet<string> _explicitlyMaskedOrClearedKeys;

        internal EnvConfigSnapshot(
            IReadOnlyDictionary<string, string> values,
            IReadOnlyDictionary<string, string> sources,
            IReadOnlyList<EnvConfigOverrideConflict> overrideConflicts,
            IReadOnlyList<string> clearedInheritedKeys,
            string? resolvedEndpointHost,
            string? resolvedEndpointSource,
            HashSet<string>? explicitlyMaskedOrClearedKeys = null,
            Func<string, string?>? untrackedProcessEnvFallback = null)
        {
            Values = values;
            Sources = sources;
            OverrideConflicts = overrideConflicts;
            ClearedInheritedKeys = clearedInheritedKeys;
            ResolvedEndpointHost = resolvedEndpointHost;
            ResolvedEndpointSource = resolvedEndpointSource;
            _explicitlyMaskedOrClearedKeys = explicitlyMaskedOrClearedKeys ?? new HashSet<string>(StringComparer.Ordinal);
            _untrackedProcessEnvFallback = untrackedProcessEnvFallback;
        }

        public IReadOnlyDictionary<string, string> Values { get; }
        public IReadOnlyDictionary<string, string> Sources { get; }
        public IReadOnlyList<EnvConfigOverrideConflict> OverrideConflicts { get; }
        public IReadOnlyList<string> ClearedInheritedKeys { get; }
        public string? ResolvedEndpointHost { get; }
        public string? ResolvedEndpointSource { get; }

        public string? GetValue(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return null;
            if (Values.TryGetValue(key, out string? val) && !string.IsNullOrEmpty(val))
                return val;
            if (_explicitlyMaskedOrClearedKeys.Contains(key))
                return null;
            if (_untrackedProcessEnvFallback is not null)
            {
                string? fallback = _untrackedProcessEnvFallback(key);
                if (!string.IsNullOrEmpty(fallback))
                    return fallback;
            }
            return null;
        }

        public string? GetSource(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return null;
            if (Sources.TryGetValue(key, out string? label) && Values.ContainsKey(key))
                return label;
            if (!_explicitlyMaskedOrClearedKeys.Contains(key) &&
                _untrackedProcessEnvFallback is not null &&
                !string.IsNullOrEmpty(_untrackedProcessEnvFallback(key)))
                return "process_env";
            return null;
        }

        public Func<string, string?> AsReader() => GetValue;
    }

    private static string? FirstNonEmptyIn(IReadOnlyDictionary<string, string> map, ReadOnlySpan<string> keys, out string? winningKey)
    {
        foreach (string key in keys)
        {
            if (map.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val))
            {
                winningKey = key;
                return val.Trim();
            }
        }
        winningKey = null;
        return null;
    }

    private static string? EffectivePrimaryEndpointRaw(IReadOnlyDictionary<string, string> map, out string? winningKey) =>
        FirstNonEmptyIn(map, PrimaryEndpointKeys, out winningKey);

    private static string? EffectiveDecisionEndpointRaw(IReadOnlyDictionary<string, string> map)
    {
        if (map.TryGetValue(DecisionEndpointEnvVar, out string? explicitDecision) && !string.IsNullOrWhiteSpace(explicitDecision))
            return explicitDecision.Trim();
        return EffectivePrimaryEndpointRaw(map, out _);
    }

    private static string? EffectiveTranscriptionEndpointRaw(IReadOnlyDictionary<string, string> map)
    {
        if (map.TryGetValue(TranscriptionUrlEnvVar, out string? explicitStt) && !string.IsNullOrWhiteSpace(explicitStt))
            return explicitStt.Trim();
        return EffectivePrimaryEndpointRaw(map, out _);
    }

    private static bool LayerSetsNonEmptyPrimaryEndpoint(IReadOnlyDictionary<string, string> layer)
    {
        foreach (string key in PrimaryEndpointKeys)
        {
            if (layer.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val))
                return true;
        }
        return false;
    }

        private static Dictionary<string, string> ToCaseInsensitiveLayer(IReadOnlyDictionary<string, string> input)
        {
            var dict = new Dictionary<string, string>(input.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in input)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                    dict[kv.Key] = kv.Value;
            }
            return dict;
        }

        private static EnvConfigSnapshot MergeLayers(
        IReadOnlyList<CachedDotEnvLayer> dotEnvLayers,
        IReadOnlyDictionary<string, string>? processEnvValues,
        Func<string, string?>? untrackedProcessEnvFallback = null)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var keySources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dotEnvDefiningSources = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var clearedKeySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var maskedOrClearedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ClearInheritedApiKeyIfNeeded(string apiKeyName, IReadOnlyDictionary<string, string> layerValues, string label)
        {
            bool layerProvidesNonEmptyKey = layerValues.TryGetValue(apiKeyName, out string? lv) && !string.IsNullOrWhiteSpace(lv);
            if (!layerProvidesNonEmptyKey &&
                merged.TryGetValue(apiKeyName, out string? existingKey) &&
                !string.IsNullOrWhiteSpace(existingKey) &&
                (!keySources.TryGetValue(apiKeyName, out string? existingSrc) || !string.Equals(existingSrc, label, StringComparison.Ordinal)))
            {
                merged.Remove(apiKeyName);
                keySources.Remove(apiKeyName);
                clearedKeySet.Add(apiKeyName);
                maskedOrClearedKeys.Add(apiKeyName);
            }
        }

        void ApplyLayer(IReadOnlyDictionary<string, string> rawLayerValues, string label, bool isDotEnv)
        {
            if (rawLayerValues.Count == 0)
                return;

            var layerValues = ToCaseInsensitiveLayer(rawLayerValues);
            if (layerValues.Count == 0)
                return;

            string? primaryBefore = NormalizeEndpointComparisonKey(EffectivePrimaryEndpointRaw(merged, out _));
            string? decisionBefore = NormalizeEndpointComparisonKey(EffectiveDecisionEndpointRaw(merged));
            string? transcriptionBefore = NormalizeEndpointComparisonKey(EffectiveTranscriptionEndpointRaw(merged));

            bool setsPrimaryAlias = LayerSetsNonEmptyPrimaryEndpoint(layerValues);
            var preview = new Dictionary<string, string>(merged, StringComparer.OrdinalIgnoreCase);
            if (setsPrimaryAlias)
            {
                foreach (string alias in PrimaryEndpointKeys)
                {
                    if (!layerValues.ContainsKey(alias) &&
                        keySources.TryGetValue(alias, out string? aliasSrc) &&
                        !string.Equals(aliasSrc, label, StringComparison.Ordinal))
                    {
                        preview.Remove(alias);
                    }
                }
            }
            foreach (var kv in layerValues)
            {
                if (string.IsNullOrWhiteSpace(kv.Value))
                    preview.Remove(kv.Key);
                else
                    preview[kv.Key] = kv.Value;
            }

            string? primaryAfter = NormalizeEndpointComparisonKey(EffectivePrimaryEndpointRaw(preview, out _));
            string? decisionAfter = NormalizeEndpointComparisonKey(EffectiveDecisionEndpointRaw(preview));
            string? transcriptionAfter = NormalizeEndpointComparisonKey(EffectiveTranscriptionEndpointRaw(preview));

            if (!string.Equals(primaryBefore, primaryAfter, StringComparison.Ordinal))
                ClearInheritedApiKeyIfNeeded(AzureApiKeyEnvVar, layerValues, label);
            if (!string.Equals(decisionBefore, decisionAfter, StringComparison.Ordinal))
                ClearInheritedApiKeyIfNeeded(DecisionApiKeyEnvVar, layerValues, label);
            if (!string.Equals(transcriptionBefore, transcriptionAfter, StringComparison.Ordinal))
                ClearInheritedApiKeyIfNeeded(TranscriptionApiKeyEnvVar, layerValues, label);

            if (setsPrimaryAlias)
            {
                foreach (string alias in PrimaryEndpointKeys)
                {
                    if (!layerValues.ContainsKey(alias) &&
                        keySources.TryGetValue(alias, out string? aliasSrc) &&
                        !string.Equals(aliasSrc, label, StringComparison.Ordinal))
                    {
                        merged.Remove(alias);
                        keySources.Remove(alias);
                        maskedOrClearedKeys.Add(alias);
                    }
                }
            }

            foreach (var kv in layerValues)
            {
                if (string.IsNullOrWhiteSpace(kv.Value))
                {
                    merged.Remove(kv.Key);
                    keySources.Remove(kv.Key);
                    maskedOrClearedKeys.Add(kv.Key);
                }
                else
                {
                    merged[kv.Key] = kv.Value;
                    keySources[kv.Key] = label;
                    clearedKeySet.Remove(kv.Key);
                    maskedOrClearedKeys.Remove(kv.Key);
                    if (isDotEnv)
                    {
                        if (!dotEnvDefiningSources.TryGetValue(kv.Key, out var list))
                            dotEnvDefiningSources[kv.Key] = list = [];
                        list.Add(label);
                    }
                }
            }
        }

        foreach (var layer in dotEnvLayers)
            ApplyLayer(layer.Values, layer.Label, isDotEnv: true);

        if (processEnvValues is not null && processEnvValues.Count > 0)
            ApplyLayer(processEnvValues, "process_env", isDotEnv: false);

        var conflicts = new List<EnvConfigOverrideConflict>();
        foreach (var (key, dotEnvSourcesAsc) in dotEnvDefiningSources)
        {
            if (!keySources.TryGetValue(key, out string? winner))
                continue;
            List<string>? overridden = null;
            if (string.Equals(winner, "process_env", StringComparison.Ordinal))
            {
                overridden = new List<string>(dotEnvSourcesAsc.Count);
                for (int i = dotEnvSourcesAsc.Count - 1; i >= 0; i--)
                    overridden.Add(dotEnvSourcesAsc[i]);
            }
            else if (dotEnvSourcesAsc.Count > 1)
            {
                overridden = new List<string>(dotEnvSourcesAsc.Count - 1);
                for (int i = dotEnvSourcesAsc.Count - 2; i >= 0; i--)
                    overridden.Add(dotEnvSourcesAsc[i]);
            }

            if (overridden is { Count: > 0 })
                conflicts.Add(new EnvConfigOverrideConflict(key, winner, overridden));
        }
        conflicts.Sort(static (a, b) => string.Compare(a.Key, b.Key, StringComparison.Ordinal));

        var clearedSorted = clearedKeySet.OrderBy(static k => k, StringComparer.Ordinal).ToArray();
        string? primaryRaw = EffectivePrimaryEndpointRaw(merged, out string? winningPrimaryKey);
        string? endpointHost = TryExtractRedactedEndpointHost(primaryRaw);
        string? endpointSource = endpointHost is not null && winningPrimaryKey is not null &&
                                 keySources.TryGetValue(winningPrimaryKey, out string? epSrc)
            ? epSrc
            : null;

        return new EnvConfigSnapshot(
            merged,
            keySources,
            conflicts,
            clearedSorted,
            endpointHost,
            endpointSource,
            maskedOrClearedKeys,
            untrackedProcessEnvFallback);
    }

    private static List<CachedDotEnvLayer> ReadDotEnvLayers(
        IEnumerable<string> paths,
        string? localAppDataDir = null,
        string? baseDirectory = null,
        string? explicitEnvFile = null,
        Func<string, string?>? processEnvReader = null)
    {
        var labeled = LabelSearchPaths(paths, localAppDataDir, baseDirectory, explicitEnvFile, processEnvReader);
        var layers = new List<CachedDotEnvLayer>(labeled.Count);
        foreach (var (path, label) in labeled)
        {
            try
            {
                if (!File.Exists(path))
                    continue;
                string content = File.ReadAllText(path, Encoding.UTF8);
                var parsed = ParseDotEnv(content);
                if (parsed.Count > 0)
                    layers.Add(new CachedDotEnvLayer(label, parsed));
            }
            catch
            {
                // Ignore unreadable .env files safely.
            }
        }
        return layers;
    }

    /// <summary>
    /// Loads and merges <c>.env</c> files from <paramref name="searchPaths"/> in low-to-high precedence order
    /// using the unified 3-tier anti-splicing merger (later files override earlier files; unreadable/missing skipped).
    /// </summary>
    public static Dictionary<string, string> LoadDotEnvValues(IEnumerable<string>? searchPaths = null)
    {
        var snapshot = LoadSnapshot(searchPaths: searchPaths, processEnvValues: null);
        return new Dictionary<string, string>(snapshot.Values, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Loads an immutable 3-tier <see cref="EnvConfigSnapshot"/> with paired-credential anti-splicing,
    /// non-secret key provenance, override conflicts, and redacted endpoint diagnostics (macOS PR #179).
    /// </summary>
    public static EnvConfigSnapshot LoadSnapshot(
        IEnumerable<string>? searchPaths = null,
        IReadOnlyDictionary<string, string>? processEnvValues = null,
        string? localAppDataDir = null,
        string? baseDirectory = null,
        string? explicitEnvFile = null)
    {
        Dictionary<string, string>? ciProcessEnv = processEnvValues is not null ? ToCaseInsensitiveLayer(processEnvValues) : null;
        Func<string, string?>? envLookup = ciProcessEnv is not null
            ? k => ciProcessEnv.TryGetValue(k, out string? v) ? v : null
            : null;
        IEnumerable<string> resolvedPaths = searchPaths ??
            DefaultDotEnvSearchPaths(
                localAppDataDir: localAppDataDir,
                baseDirectory: baseDirectory,
                explicitEnvFile: explicitEnvFile,
                processEnvReader: envLookup);
        var dotEnvLayers = ReadDotEnvLayers(resolvedPaths, localAppDataDir, baseDirectory, explicitEnvFile, envLookup);
        return MergeLayers(dotEnvLayers, ciProcessEnv);
    }

    /// <summary>
    /// Creates a deterministic environment reader that layers <paramref name="searchPaths"/> (low-to-high)
    /// beneath <paramref name="processEnvReader"/> (highest precedence) via the unified anti-splicing merger.
    /// Dynamically evaluates <paramref name="processEnvReader"/> on every lookup for all keys (both tracked
    /// endpoint/credential pairs and ordinary configuration keys).
    /// </summary>
    public static Func<string, string?> CreateReader(
        IEnumerable<string> searchPaths,
        Func<string, string?>? processEnvReader = null)
    {
        var dotEnvLayers = ReadDotEnvLayers(searchPaths, processEnvReader: processEnvReader);
        var dotEnvOnly = MergeLayers(dotEnvLayers, null);
        if (processEnvReader is null)
            return dotEnvOnly.AsReader();

        return key =>
        {
            if (string.IsNullOrWhiteSpace(key))
                return null;

            foreach (string tracked in PairedCredentialTrackedKeys)
            {
                if (string.Equals(key, tracked, StringComparison.OrdinalIgnoreCase))
                {
                    var procTracked = new Dictionary<string, string>(PairedCredentialTrackedKeys.Length, StringComparer.OrdinalIgnoreCase);
                    foreach (string tk in PairedCredentialTrackedKeys)
                    {
                        string? pv = processEnvReader(tk);
                        if (pv is not null)
                            procTracked[tk] = pv;
                    }
                    return MergeLayers(dotEnvLayers, procTracked).GetValue(key);
                }
            }

            string? directProc = processEnvReader(key);
            if (directProc is not null)
                return string.IsNullOrWhiteSpace(directProc) ? null : directProc;

            return dotEnvOnly.GetValue(key);
        };
    }

    internal static void SetDotEnvSearchPathsForTesting(IReadOnlyList<string>? paths)
    {
        lock (DotEnvGate)
        {
            _dotEnvSearchPathsOverride = paths;
            _cachedDotEnvLayers = null;
            _cachedExplicitEnvFileRaw = null;
            _cachedUsedOverridePaths = false;
        }
    }

    internal static void ReloadDotEnvCache()
    {
        lock (DotEnvGate)
        {
            _cachedDotEnvLayers = null;
            _cachedExplicitEnvFileRaw = null;
            _cachedUsedOverridePaths = false;
        }
    }

    private static IReadOnlyList<CachedDotEnvLayer> GetCachedDotEnvLayers()
    {
        string? liveExplicitEnvFile = Environment.GetEnvironmentVariable(EnvFileEnvVar);
        lock (DotEnvGate)
        {
            bool hasOverride = _dotEnvSearchPathsOverride is not null;
            if (_cachedDotEnvLayers is not null &&
                _cachedUsedOverridePaths == hasOverride &&
                (hasOverride || string.Equals(_cachedExplicitEnvFileRaw, liveExplicitEnvFile, StringComparison.Ordinal)))
            {
                return _cachedDotEnvLayers;
            }

            if (hasOverride)
            {
                _cachedDotEnvLayers = ReadDotEnvLayers(_dotEnvSearchPathsOverride!);
                _cachedExplicitEnvFileRaw = null;
                _cachedUsedOverridePaths = true;
            }
            else if (TelemetryLogger.IsRunningUnderTestHarness)
            {
                _cachedDotEnvLayers = Array.Empty<CachedDotEnvLayer>();
                _cachedExplicitEnvFileRaw = liveExplicitEnvFile;
                _cachedUsedOverridePaths = false;
            }
            else
            {
                _cachedDotEnvLayers = ReadDotEnvLayers(DefaultDotEnvSearchPaths());
                _cachedExplicitEnvFileRaw = liveExplicitEnvFile;
                _cachedUsedOverridePaths = false;
            }
            return _cachedDotEnvLayers;
        }
    }

    /// <summary>
    /// Builds a live 3-tier <see cref="EnvConfigSnapshot"/> layering cached <c>.env</c> tiers beneath the current
    /// process environment (honoring dynamic <c>Environment.SetEnvironmentVariable</c> updates and test harness isolation).
    /// </summary>
    public static EnvConfigSnapshot LoadCurrentSnapshot()
    {
        var dotEnvLayers = GetCachedDotEnvLayers();
        var procValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && !string.IsNullOrWhiteSpace(key) && entry.Value is string val)
                procValues[key] = val;
        }
        return MergeLayers(dotEnvLayers, procValues);
    }

    /// <summary>
    /// Unified runtime lookup checking process environment variables FIRST (Tier 3),
    /// then lazily cached <c>.env</c> tiers from <see cref="DefaultDotEnvSearchPaths"/> via the unified
    /// paired-credential anti-splicing merger. Under test harnesses, ambient host <c>.env</c> files are skipped
    /// unless an explicit override was installed via <see cref="SetDotEnvSearchPathsForTesting"/>.
    /// </summary>
    public static string? GetValue(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        var dotEnvLayers = GetCachedDotEnvLayers();
        // Fast path when no .env layers exist (e.g., unit tests without SetDotEnvSearchPathsForTesting):
        if (dotEnvLayers.Count == 0)
        {
            string? procVal = Environment.GetEnvironmentVariable(key);
            return string.IsNullOrWhiteSpace(procVal) ? null : procVal;
        }

        // For endpoint/credential keys, run the exact paired-credential merger so anti-splicing & alias
        // precedence stay 100% consistent across GetValue, CreateReader, and LoadCurrentSnapshot.
        foreach (string tracked in PairedCredentialTrackedKeys)
        {
            if (string.Equals(key, tracked, StringComparison.OrdinalIgnoreCase))
            {
                var procTracked = new Dictionary<string, string>(PairedCredentialTrackedKeys.Length, StringComparer.OrdinalIgnoreCase);
                foreach (string tk in PairedCredentialTrackedKeys)
                {
                    string? pv = Environment.GetEnvironmentVariable(tk);
                    if (pv is not null)
                        procTracked[tk] = pv;
                }
                return MergeLayers(dotEnvLayers, procTracked).GetValue(key);
            }
        }

        string? directProc = Environment.GetEnvironmentVariable(key);
        if (directProc is not null)
            return string.IsNullOrWhiteSpace(directProc) ? null : directProc;

        for (int i = dotEnvLayers.Count - 1; i >= 0; i--)
        {
            if (dotEnvLayers[i].Values.TryGetValue(key, out string? fileVal))
                return string.IsNullOrWhiteSpace(fileVal) ? null : fileVal;
        }
        return null;
    }

    /// <summary>
    /// Emits redacted startup endpoint diagnostics on <c>session.start</c> and records <c>config.override_applied</c>
    /// whenever higher-priority tiers shadowed `.env` keys or cleared inherited API keys (macOS PR #179).
    /// Emits ONLY redacted hostnames, fixed provenance labels, key names, and counts — never secret values or paths.
    /// </summary>
    public static void RecordStartupConfigTelemetry(
        ITelemetrySink telemetry,
        EnvConfigSnapshot snapshot,
        string model,
        ReplyActionOrder replyActionOrder)
    {
        ArgumentNullException.ThrowIfNull(telemetry);
        ArgumentNullException.ThrowIfNull(snapshot);

        var sessionStart = new Dictionary<string, object?>
        {
            ["backend"] = "terra_responses",
            ["model"] = model,
            ["reply_action_order"] = replyActionOrder.ToWireValue()
        };
        if (!string.IsNullOrWhiteSpace(snapshot.ResolvedEndpointHost))
            sessionStart["endpoint_host"] = snapshot.ResolvedEndpointHost;
        if (!string.IsNullOrWhiteSpace(snapshot.ResolvedEndpointSource))
            sessionStart["endpoint_source"] = snapshot.ResolvedEndpointSource;
        telemetry.RecordEvent("session.start", 0, sessionStart);

        if (snapshot.OverrideConflicts.Count == 0 && snapshot.ClearedInheritedKeys.Count == 0)
            return;

        var conflictPayload = new List<Dictionary<string, object?>>(snapshot.OverrideConflicts.Count);
        foreach (var conflict in snapshot.OverrideConflicts)
        {
            conflictPayload.Add(new Dictionary<string, object?>
            {
                ["key"] = conflict.Key,
                ["winning_source"] = conflict.WinningSource,
                ["overridden_sources"] = conflict.OverriddenSources
            });
        }
        var overrideFields = new Dictionary<string, object?>
        {
            ["conflict_count"] = snapshot.OverrideConflicts.Count,
            ["conflicts"] = conflictPayload
        };
        if (snapshot.ClearedInheritedKeys.Count > 0)
            overrideFields["cleared_inherited_keys"] = snapshot.ClearedInheritedKeys;
        telemetry.RecordEvent("config.override_applied", 0, overrideFields);
    }

    public static string? ResolveAzureEndpoint(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        foreach (string key in PrimaryEndpointKeys)
        {
            string? raw = envReader(key);
            if (!string.IsNullOrWhiteSpace(raw))
                return raw.Trim();
        }
        return null;
    }

    public static string? ResolveAzureApiKey(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(AzureApiKeyEnvVar);
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    public static string? ResolveAzureTenantId(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(AzureTenantIdEnvVar);
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    public static string ResolveTerraModel(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(TerraModelEnvVar);
        return string.IsNullOrWhiteSpace(raw) ? AzureConnection.DefaultChatModel : raw.Trim();
    }

    public static int ResolveTerraMaxOutputTokens(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        return ParseTerraMaxOutputTokens(envReader(TerraMaxOutputTokensEnvVar));
    }

    /// <summary>
    /// Resolves maximum LLM continuation turns per user request (<c>SKYDIVE_MAX_CONTINUATION_TURNS</c>, default <c>150</c>;
    /// <c>0</c> disables the turn cap, negative/invalid falls back to <c>150</c>, aligned 1:1 with macOS PR #126).
    /// </summary>
    public static int ResolveMaxContinuationTurns(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        return ParseMaxContinuationTurns(envReader(MaxContinuationTurnsEnvVar));
    }

    public static int ParseMaxContinuationTurns(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
            parsed >= 0)
        {
            return parsed;
        }
        return DefaultMaxContinuationTurns;
    }

    /// <summary>
    /// Resolves bounded continuation-boundary follow-up speech hold duration (<c>SKYDIVE_CONTINUATION_SPEECH_HOLD_MS</c>,
    /// default <c>2800</c> ms per macOS #170 + #173; clamped to <c>[0, 5000]</c>, <c>0</c> disables).
    /// </summary>
    public static double ResolveContinuationSpeechHoldMs(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        return ParseContinuationSpeechHoldMs(envReader(ContinuationSpeechHoldMsEnvVar));
    }

    public static double ParseContinuationSpeechHoldMs(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            return Math.Clamp(parsed, 0.0, MaxContinuationSpeechHoldMs);
        }
        return DefaultContinuationSpeechHoldMs;
    }

    /// <summary>
    /// Resolves brief UI settle wait (ms) after a commit key (`press enter` / `press return` / `ctrl+enter`)
    /// before capturing the continuation screenshot (`SKYDIVE_POST_ENTER_SETTLE_MS`, default `350`, `0` disables,
    /// clamped to `[0, 2000]`; aligned 1:1 with macOS PR #196).
    /// </summary>
    public static double ResolvePostEnterSettleMs(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        return ParsePostEnterSettleMs(envReader(PostEnterSettleMsEnvVar));
    }

    public static double ParsePostEnterSettleMs(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed) &&
            parsed >= 0.0)
        {
            return Math.Min(MaxPostEnterSettleMs, parsed);
        }
        return DefaultPostEnterSettleMs;
    }

    public static int ParseTerraMaxOutputTokens(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
            parsed > 0)
        {
            return Math.Clamp(parsed, MinTerraMaxOutputTokens, MaxTerraMaxOutputTokens);
        }
        return DefaultTerraMaxOutputTokens;
    }

    public static string ResolveTranscriptionModel(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(TranscriptionModelEnvVar);
        return string.IsNullOrWhiteSpace(raw) ? AzureConnection.DefaultSpeechModel : raw.Trim();
    }

    public static string? ResolveTranscriptionUrl(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(TranscriptionUrlEnvVar);
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    /// <summary>
    /// Resolves an optional dedicated ASR API key (<c>SKYDIVE_TRANSCRIPTION_API_KEY</c>),
    /// falling back to <see cref="ResolveAzureApiKey"/> ONLY when <c>SKYDIVE_TRANSCRIPTION_URL</c> is unset
    /// or targets the exact same normalized Azure resource as the primary endpoint (macOS PR #179 anti-splicing).
    /// </summary>
    public static string? ResolveTranscriptionApiKey(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? dedicated = envReader(TranscriptionApiKeyEnvVar);
        if (!string.IsNullOrWhiteSpace(dedicated))
            return dedicated.Trim();

        string? explicitSttUrl = ResolveTranscriptionUrl(envReader);
        if (!string.IsNullOrWhiteSpace(explicitSttUrl) &&
            !AreSameNormalizedResource(explicitSttUrl, ResolveAzureEndpoint(envReader)))
        {
            return null;
        }
        return ResolveAzureApiKey(envReader);
    }

    public static int ResolveCaptureMaxWidth(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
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
        envReader ??= GetValue;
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
        envReader ??= GetValue;
        return ParseVadPeakRms(envReader(VadMinUtterancePeakRmsEnvVar), DefaultVadMinUtterancePeakRms);
    }

    public static double ResolveVadActiveTurnMinPeakRms(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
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

    public static bool ResolveOverlayCapturable(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        return ParseBoolDefaultTrue(envReader(OverlayCapturableEnvVar));
    }

    /// <summary>
    /// Resolves an optional explicit environment override for <see cref="ClickEffectStyle"/>
    /// (<c>SKYDIVE_CLICK_EFFECT_STYLE=aurora|spark|classic|off</c>). Returns <c>null</c> when unset/invalid
    /// so user preferences remain authoritative.
    /// </summary>
    public static ClickEffectStyle? ResolveClickEffectStyle(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(ClickEffectStyleEnvVar);
        return ClickEffectStyleExtensions.TryParse(raw, out var style) ? style : null;
    }

    /// <summary>
    /// Explicit environment override for <c>SKYDIVE_SMART_TURN_PROBE_SILENCE_MS</c>, or <c>null</c> when unset/invalid (PR #86).
    /// </summary>
    public static int? ResolveSmartTurnProbeSilenceMsOverride(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(SmartTurnProbeSilenceMsEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed >= 0)
            return parsed;
        return null;
    }

    public static int ResolveSmartTurnProbeSilenceMs(Func<string, string?>? envReader = null) =>
        ResolveSmartTurnProbeSilenceMsOverride(envReader) ?? DefaultSmartTurnProbeSilenceMs;

    /// <summary>
    /// Explicit environment override for <c>SKYDIVE_SMART_TURN_RECHECK_INTERVAL_MS</c> (&gt;= 1 ms), or <c>null</c> when unset/invalid (PR #113).
    /// </summary>
    public static int? ResolveSmartTurnRecheckIntervalMsOverride(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(SmartTurnRecheckIntervalMsEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed >= 1)
            return parsed;
        return null;
    }

    public static int ResolveSmartTurnRecheckIntervalMs(Func<string, string?>? envReader = null) =>
        ResolveSmartTurnRecheckIntervalMsOverride(envReader) ?? DefaultSmartTurnRecheckIntervalMs;

    /// <summary>
    /// Explicit environment override for <c>SKYDIVE_SMART_TURN_EARLY_MIN_SILENCE_MS</c>, or <c>null</c> when unset/invalid.
    /// Accepts <c>"0"</c>, <c>"off"</c>, <c>"false"</c>, <c>"none"</c>, or <c>"disabled"</c> to disable early stepped Smart-Turn probing (PR #48).
    /// </summary>
    public static int? ResolveSmartTurnEarlyMinSilenceMsOverride(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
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
    /// Explicit environment override for <c>SKYDIVE_SMART_TURN_TENTATIVE_COMMIT_MS</c>, or <c>null</c> when unset/invalid.
    /// Accepts <c>"0"</c>, <c>"off"</c>, <c>"false"</c>, <c>"none"</c>, or <c>"disabled"</c> to disable tentative ASR commits cleanly (PR #125).
    /// </summary>
    public static int? ResolveSmartTurnTentativeCommitMsOverride(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(SmartTurnTentativeCommitMsEnvVar);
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

    public static int ResolveSmartTurnTentativeCommitMs(Func<string, string?>? envReader = null) =>
        ResolveSmartTurnTentativeCommitMsOverride(envReader) ?? DefaultSmartTurnTentativeCommitMs;

    /// <summary>
    /// Explicit environment override for <c>SKYDIVE_SMART_TURN_EARLY_THRESHOLD</c>, clamped to <c>[0, 1]</c>,
    /// or <c>null</c> when unset/invalid (PR #48).
    /// </summary>
    public static double? ResolveSmartTurnEarlyThresholdOverride(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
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
    /// Explicit environment override for opt-in passive <c>240ms</c>/<c>320ms</c> Smart-Turn shadow probes
    /// (<c>SKYDIVE_SMART_TURN_SHADOW_PROBES</c>), or <c>null</c> when unset/invalid (PR #113).
    /// </summary>
    public static bool? ResolveSmartTurnShadowProbesEnabledOverride(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(SmartTurnShadowProbesEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "0" or "false" or "off" or "no" or "disabled" => false,
            "1" or "true" or "yes" or "on" or "enabled" => true,
            _ => null
        };
    }

    public static bool ResolveSmartTurnShadowProbesEnabled(Func<string, string?>? envReader = null) =>
        ResolveSmartTurnShadowProbesEnabledOverride(envReader) ?? DefaultSmartTurnShadowProbesEnabled;

    /// <summary>
    /// Explicit environment override for <c>SKYDIVE_ASR_FINAL_TIMEOUT_SECONDS</c> (<c>&lt;= 0</c> returns <c>0.0</c> to disable),
    /// or <c>null</c> when unset/invalid (PR #114).
    /// </summary>
    public static double? ResolveAsrFinalTimeoutSecondsOverride(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(AsrFinalTimeoutSecondsEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            return parsed > 0.0 ? parsed : 0.0;
        }
        return null;
    }

    public static double ResolveAsrFinalTimeoutSeconds(Func<string, string?>? envReader = null) =>
        ResolveAsrFinalTimeoutSecondsOverride(envReader) ?? DefaultAsrFinalTimeoutSeconds;

    /// <summary>
    /// Explicit environment override for <c>SKYDIVE_TRANSCRIPTION_IDLE_DORMANCY_SECONDS</c> (<c>&lt;= 0</c> returns
    /// <c>0.0</c> to disable auto-dormancy), or <c>null</c> when unset/invalid/non-finite (macOS PR #188).
    /// </summary>
    public static double? ResolveTranscriptionIdleDormancySecondsOverride(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(TranscriptionIdleDormancySecondsEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            if (parsed <= 0.0)
                return 0.0;
            // Clamp to Task.Delay(TimeSpan) representable range (~24.85 days) to prevent overflow.
            return Math.Min(parsed, 2_147_483.0);
        }
        return null;
    }

    public static double ResolveTranscriptionIdleDormancySeconds(Func<string, string?>? envReader = null) =>
        ResolveTranscriptionIdleDormancySecondsOverride(envReader) ?? DefaultTranscriptionIdleDormancySeconds;

    public static TimeSpan ResolveTranscriptionIdleDormancyTimeout(Func<string, string?>? envReader = null)
    {
        double seconds = ResolveTranscriptionIdleDormancySeconds(envReader);
        return seconds <= 0.0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// Enables isolated 1-token Tier-1 KV Prompt Cache warmup on <c>/openai/v1/responses</c>
    /// (<c>SKYDIVE_KV_WARMUP</c>, default <c>true</c>; <c>"0"</c>/<c>"false"</c>/<c>"no"</c>/<c>"off"</c> disables) (PR #49).
    /// </summary>
    public static bool ResolveKvWarmupEnabled(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        return ParseBoolDefaultTrue(envReader(KvWarmupEnvVar));
    }

    /// <summary>
    /// Enables speech-start (<c>voice.speech_started</c>) static-desktop visual KV Prompt Cache warmup
    /// (<c>SKYDIVE_VISUAL_KV_WARMUP</c>, default <c>true</c>; <c>"0"</c>/<c>"false"</c>/<c>"off"</c>/<c>"no"</c>/<c>"disabled"</c> disables) (macOS PR #168).
    /// </summary>
    public static bool ResolveVisualKvWarmupEnabled(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        return ParseVisualKvWarmupEnabled(envReader(VisualKvWarmupEnvVar));
    }

    public static bool ParseVisualKvWarmupEnabled(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        return raw.Trim().ToLowerInvariant() switch
        {
            "0" or "false" or "off" or "no" or "disabled" => false,
            "1" or "true" or "yes" or "on" or "enabled" => true,
            _ => true
        };
    }

    /// <summary>
    /// Enables isolated Partial ASR speculative inference with a Final verification gate
    /// (<c>SKYDIVE_SPECULATIVE_PARTIAL_ASR</c>, default <c>true</c>; <c>"0"</c>/<c>"false"</c>/<c>"off"</c>/<c>"no"</c>/<c>"disabled"</c> disables) (PR #53).
    /// </summary>
    public static bool ResolveSpeculativePartialAsrEnabled(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(SpeculativePartialAsrEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        return raw.Trim().ToLowerInvariant() is not ("0" or "false" or "off" or "no" or "disabled");
    }

    public static JevMode ResolveJevMode(Func<string, string?>? envReader = null) =>
        (envReader ?? GetValue)(JevModeEnvVar)?.Trim().ToLowerInvariant() switch
        {
            "off" or "0" or "false" or "no" or "disabled" or "none" => JevMode.Off,
            "shadow" or "observe" or "dryrun" or "dry_run" => JevMode.Shadow,
            _ => JevMode.Active
        };

    public static VoiceInteractionMode ResolveVoiceInteractionMode(Func<string, string?>? envReader = null) =>
        VoiceInteractionModeExtensions.Parse((envReader ?? GetValue)(VoiceInteractionModeEnvVar));

    public static bool ResolvePushToTalkEnabled(Func<string, string?>? envReader = null) =>
        ResolveVoiceInteractionMode(envReader) == VoiceInteractionMode.PushToTalk;

    /// <summary>
    /// Controls narration vs. executable action ordering in the system prompt
    /// (<c>SKYDIVE_REPLY_ACTION_ORDER</c>: <c>action_before_reply</c> default | <c>reply_before_action</c>) (macOS PR #175).
    /// </summary>
    public static ReplyActionOrder ResolveReplyActionOrder(Func<string, string?>? envReader = null) =>
        ReplyActionOrderExtensions.Parse((envReader ?? GetValue)(ReplyActionOrderEnvVar));

    /// <summary>
    /// Opt-in client-side VAD commit barrier (<c>SKYDIVE_VOICE_HOLD_ENABLED</c>, default <c>false</c>) (macOS PR #150 / #146).
    /// Disabled by default to match Original ChatGPT Skydive and avoid freezing mid-speech execution on background audio;
    /// partial Fast Brake, Confirm/Review Gate, Physical Input Yield, SteeringInbox, #170 continuation speech coalescing,
    /// and Double-Escape remain unconditionally active.
    /// </summary>
    public static bool ResolveVoiceHoldEnabled(Func<string, string?>? envReader = null) =>
        ParseBoolDefaultFalse((envReader ?? GetValue)(VoiceHoldEnabledEnvVar));

    /// <summary>
    /// Opt-in bypass for the first-launch Windows permissions onboarding guide
    /// (<c>SKYDIVE_SKIP_ONBOARDING</c>, default <c>false</c>; always bypassed in QA and test harnesses).
    /// </summary>
    public static bool ResolveSkipOnboarding(Func<string, string?>? envReader = null) =>
        ParseBoolDefaultFalse((envReader ?? GetValue)(SkipOnboardingEnvVar));

    /// <summary>
    /// Runtime mode for speaker verification &amp; addressee admission
    /// (<c>SKYDIVE_SPEAKER_ADMISSION_MODE</c>: <c>shadow</c> | <c>active</c> | <c>off</c>, default <c>shadow</c>) (macOS PR #139).
    /// </summary>
    public static SpeakerAdmissionRuntimeMode ResolveSpeakerAdmissionMode(Func<string, string?>? envReader = null) =>
        SpeakerAdmissionRuntimeModeExtensions.Parse((envReader ?? GetValue)(SpeakerAdmissionModeEnvVar));

    /// <summary>
    /// Opt-in selective Dual-Rail cloud diarization (<c>SKYDIVE_DUAL_RAIL_DIARIZATION_ENABLED</c>, default <c>false</c>) (macOS PR #139).
    /// </summary>
    public static bool ResolveDualRailDiarizationEnabled(Func<string, string?>? envReader = null) =>
        ParseBoolDefaultFalse((envReader ?? GetValue)(DualRailDiarizationEnabledEnvVar));

    /// <summary>
    /// Standalone Voice Live diarization model selector (<c>SKYDIVE_DUAL_RAIL_MODEL</c>, default <c>mai-transcribe-2</c>) (macOS PR #139).
    /// </summary>
    public static string ResolveDualRailModel(Func<string, string?>? envReader = null)
    {
        string? raw = (envReader ?? GetValue)(DualRailModelEnvVar)?.Trim();
        return string.IsNullOrEmpty(raw) ? DualRailDiarizationConfiguration.DefaultModel : raw;
    }

    /// <summary>
    /// Optional regional endpoint override for Dual-Rail cloud diarization (<c>SKYDIVE_DUAL_RAIL_ENDPOINT</c>),
    /// falling back to <c>AZURE_OPENAI_ENDPOINT</c> when unset (macOS PR #139).
    /// </summary>
    public static string? ResolveDualRailEndpoint(Func<string, string?>? envReader = null)
    {
        string? raw = (envReader ?? GetValue)(DualRailEndpointEnvVar)?.Trim();
        return string.IsNullOrEmpty(raw) ? null : raw;
    }

    /// <summary>
    /// Optional comma-, semicolon-, or newline-delimited biasing keywords for Dual-Rail diarization
    /// (<c>SKYDIVE_DUAL_RAIL_KEYWORDS</c>) (macOS PR #139).
    /// </summary>
    public static IReadOnlyList<string> ResolveDualRailKeywords(Func<string, string?>? envReader = null)
    {
        string? raw = (envReader ?? GetValue)(DualRailKeywordsEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return [];
        return raw.Split([',', '\n', '\r', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Select(static s => s.Trim())
            .Where(static s => s.Length > 0)
            .ToArray();
    }

    /// <summary>
    /// Explicit environment override for <c>SKYDIVE_VOICE_CUES</c>, or <c>null</c> when unset/invalid (PR #57).
    /// </summary>
    public static bool? ResolveVoiceCueSoundsEnabledOverride(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(VoiceCuesEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "0" or "false" or "off" or "no" or "disabled" => false,
            "1" or "true" or "yes" or "on" or "enabled" => true,
            _ => null
        };
    }

    public static bool ResolveVoiceCueSoundsEnabled(Func<string, string?>? envReader = null) =>
        ResolveVoiceCueSoundsEnabledOverride(envReader) ?? true;

    /// <summary>
    /// Enables on-device speaker embedding engine (<c>SKYDIVE_SPEAKER_EMBEDDING</c>, default <c>true</c>;
    /// degrades gracefully with <c>IsAvailable == false</c> when no backend/model files are present) (macOS PR #136).
    /// </summary>
    public static bool ResolveSpeakerEmbeddingEnabled(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        return ParseSpeakerEmbeddingEnabled(envReader(SpeakerEmbeddingEnvVar));
    }

    public static bool ParseSpeakerEmbeddingEnabled(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        return raw.Trim().ToLowerInvariant() switch
        {
            "0" or "false" or "off" or "no" or "disabled" => false,
            "1" or "true" or "yes" or "on" or "enabled" => true,
            _ => true
        };
    }

    /// <summary>
    /// Optional explicit directory containing local speaker embedding model assets
    /// (<c>SKYDIVE_SPEAKER_EMBEDDING_MODELS_DIR</c>) (macOS PR #136).
    /// </summary>
    public static string? ResolveSpeakerEmbeddingModelsDir(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(SpeakerEmbeddingModelsDirEnvVar)?.Trim();
        return string.IsNullOrEmpty(raw) ? null : raw;
    }

    /// <summary>
    /// High-confidence Owner cosine similarity threshold (<c>SKYDIVE_SPEAKER_OWNER_HIGH_THRESHOLD</c>,
    /// default <c>0.62</c>, clamped to <c>[0.0, 1.0]</c>) (macOS PR #136).
    /// </summary>
    public static float ResolveSpeakerOwnerHighThreshold(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        return ParseSpeakerOwnerHighThreshold(envReader(SpeakerOwnerHighThresholdEnvVar));
    }

    public static float ParseSpeakerOwnerHighThreshold(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) &&
            float.IsFinite(parsed))
        {
            return Math.Clamp(parsed, 0.0f, 1.0f);
        }
        return DefaultSpeakerOwnerHighThreshold;
    }

    /// <summary>
    /// Medium-confidence Owner cosine similarity threshold (<c>SKYDIVE_SPEAKER_OWNER_MEDIUM_THRESHOLD</c>,
    /// default <c>0.48</c>, clamped to <c>[0.0, min(high, 0.95)]</c>) (macOS PR #136).
    /// </summary>
    public static float ResolveSpeakerOwnerMediumThreshold(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        float high = ResolveSpeakerOwnerHighThreshold(envReader);
        return ParseSpeakerOwnerMediumThreshold(envReader(SpeakerOwnerMediumThresholdEnvVar), high);
    }

    public static float ParseSpeakerOwnerMediumThreshold(string? raw, float ownerHighThreshold)
    {
        float safeHigh = float.IsFinite(ownerHighThreshold)
            ? Math.Clamp(ownerHighThreshold, 0.0f, 1.0f)
            : DefaultSpeakerOwnerHighThreshold;
        float ceiling = MathF.Min(safeHigh, MaxSpeakerOwnerMediumThreshold);
        if (!string.IsNullOrWhiteSpace(raw) &&
            float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) &&
            float.IsFinite(parsed))
        {
            return Math.Clamp(parsed, 0.0f, ceiling);
        }
        return MathF.Min(ceiling, DefaultSpeakerOwnerMediumThreshold);
    }

    /// <summary>
    /// Consecutive 1.5 s sliding-window cosine threshold below which an utterance is flagged as
    /// mixed/overlapping speech (<c>SKYDIVE_SPEAKER_OVERLAP_COSINE_THRESHOLD</c>, default <c>0.35</c>) (macOS PR #136).
    /// </summary>
    public static float ResolveSpeakerOverlapCosineThreshold(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        return ParseSpeakerOverlapCosineThreshold(envReader(SpeakerOverlapCosineThresholdEnvVar));
    }

    public static float ParseSpeakerOverlapCosineThreshold(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) &&
            float.IsFinite(parsed))
        {
            return Math.Clamp(parsed, -1.0f, 1.0f);
        }
        return DefaultSpeakerOverlapCosineThreshold;
    }

    /// <summary>
    /// Minimum dynamic SNR (dB) required for silent Owner voiceprint auto-enrollment
    /// (<c>SKYDIVE_SPEAKER_AUTO_ENROLL_MIN_SNR_DB</c>, default <c>15.0</c>).
    /// Overrides can only tighten (raise) the <c>15.0 dB</c> hard safety floor, never weaken it (macOS PR #136).
    /// </summary>
    public static double ResolveSpeakerAutoEnrollMinSnrDb(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        return ParseSpeakerAutoEnrollMinSnrDb(envReader(SpeakerAutoEnrollMinSnrDbEnvVar));
    }

    public static double ParseSpeakerAutoEnrollMinSnrDb(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            return Math.Clamp(parsed, DefaultSpeakerAutoEnrollMinSnrDb, MaxSpeakerAutoEnrollMinSnrDb);
        }
        return DefaultSpeakerAutoEnrollMinSnrDb;
    }

    private static bool ParseBoolDefaultTrue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        return raw.Trim().ToLowerInvariant() is not ("0" or "false" or "no" or "off");
    }

    private static bool ParseBoolDefaultFalse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        return raw.Trim().ToLowerInvariant() is ("1" or "true" or "yes" or "on" or "enabled");
    }
}
