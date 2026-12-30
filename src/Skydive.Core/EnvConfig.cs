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
    public const string AzureEndpointEnvVar = "AZURE_OPENAI_ENDPOINT";
    public const string AzureApiKeyEnvVar = "AZURE_OPENAI_API_KEY";
    public const string AzureTenantIdEnvVar = "SKYDIVE_AZURE_TENANT_ID";
    public const string TerraModelEnvVar = "SKYDIVE_TERRA_MODEL";
    public const string TerraMaxOutputTokensEnvVar = "SKYDIVE_TERRA_MAX_OUTPUT_TOKENS";
    public const string ReplyActionOrderEnvVar = "SKYDIVE_REPLY_ACTION_ORDER";
    public const string MaxContinuationTurnsEnvVar = "SKYDIVE_MAX_CONTINUATION_TURNS";
    public const string ContinuationSpeechHoldMsEnvVar = "SKYDIVE_CONTINUATION_SPEECH_HOLD_MS";
    public const string TranscriptionModelEnvVar = "SKYDIVE_TRANSCRIPTION_MODEL";
    public const string TranscriptionUrlEnvVar = "SKYDIVE_TRANSCRIPTION_URL";
    public const string TranscriptionApiKeyEnvVar = "SKYDIVE_TRANSCRIPTION_API_KEY";
    public const string CaptureMaxWidthEnvVar = "SKYDIVE_CAPTURE_MAX_WIDTH";
    public const string ImageDetailEnvVar = "SKYDIVE_IMAGE_DETAIL";
    public const string VadMinUtterancePeakRmsEnvVar = "SKYDIVE_VAD_MIN_UTTERANCE_PEAK_RMS";
    public const string VadActiveTurnMinPeakRmsEnvVar = "SKYDIVE_VAD_ACTIVE_TURN_MIN_PEAK_RMS";
    public const string EnterpriseGuardrailEnvVar = "SKYDIVE_ENTERPRISE_GUARDRAIL";
    public const string OverlayCapturableEnvVar = "SKYDIVE_OVERLAY_CAPTURABLE";
    public const string VoiceHoldEnabledEnvVar = "SKYDIVE_VOICE_HOLD_ENABLED";
    public const string ClickEffectStyleEnvVar = "SKYDIVE_CLICK_EFFECT_STYLE";
    public const string SmartTurnProbeSilenceMsEnvVar = "SKYDIVE_SMART_TURN_PROBE_SILENCE_MS";
    public const string SmartTurnRecheckIntervalMsEnvVar = "SKYDIVE_SMART_TURN_RECHECK_INTERVAL_MS";
    public const string SmartTurnEarlyMinSilenceMsEnvVar = "SKYDIVE_SMART_TURN_EARLY_MIN_SILENCE_MS";
    public const string SmartTurnEarlyThresholdEnvVar = "SKYDIVE_SMART_TURN_EARLY_THRESHOLD";
    public const string SmartTurnTentativeCommitMsEnvVar = "SKYDIVE_SMART_TURN_TENTATIVE_COMMIT_MS";
    public const string SmartTurnShadowProbesEnvVar = "SKYDIVE_SMART_TURN_SHADOW_PROBES";
    public const string AsrFinalTimeoutSecondsEnvVar = "SKYDIVE_ASR_FINAL_TIMEOUT_SECONDS";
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
    /// <summary>Consecutive timed-out ASR commits required before triggering bounded WebSocket stall recovery (PR #114).</summary>
    public const int DefaultAsrStallRecoveryTimeoutThreshold = 2;
    /// <summary>Minimum interval (seconds) between bounded ASR stall-recovery reconnect attempts (PR #114).</summary>
    public const double DefaultAsrStallRecoveryCooldownSeconds = 10.0;

    private static readonly object DotEnvGate = new();
    private static IReadOnlyDictionary<string, string>? _cachedDotEnv;
    private static IReadOnlyList<string>? _dotEnvSearchPathsOverride;

    /// <summary>
    /// Returns the default <c>.env</c> search paths in low-to-high precedence order:
    /// 1. <c>%LocalAppData%\CopilotSkydive\.env</c>
    /// 2. <c>AppContext.BaseDirectory\.env</c>
    /// 3. Parent of current working directory <c>.env</c>
    /// 4. Current working directory <c>.env</c>
    /// Process environment variables (<see cref="Environment.GetEnvironmentVariable(string)"/>) always take highest precedence.
    /// </summary>
    public static IReadOnlyList<string> DefaultDotEnvSearchPaths(
        string? localAppDataDir = null,
        string? baseDirectory = null,
        string? currentDirectory = null)
    {
        var paths = new List<string>(4);
        string localAppData = string.IsNullOrWhiteSpace(localAppDataDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataDir;
        if (!string.IsNullOrWhiteSpace(localAppData))
            AddUniquePath(paths, Path.Combine(localAppData, "CopilotSkydive", ".env"));

        string baseDir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
            AddUniquePath(paths, Path.Combine(baseDir, ".env"));

        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            string? processDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrWhiteSpace(processDir))
                AddUniquePath(paths, Path.Combine(processDir, ".env"));
        }

        string cwd = string.IsNullOrWhiteSpace(currentDirectory) ? Environment.CurrentDirectory : currentDirectory;
        if (!string.IsNullOrWhiteSpace(cwd))
        {
            string? parent = Directory.GetParent(cwd)?.FullName;
            if (!string.IsNullOrWhiteSpace(parent))
                AddUniquePath(paths, Path.Combine(parent, ".env"));
            AddUniquePath(paths, Path.Combine(cwd, ".env"));
        }

        return paths;
    }

    private static void AddUniquePath(List<string> list, string candidate)
    {
        try
        {
            string full = Path.GetFullPath(candidate);
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (string.Equals(list[i], full, StringComparison.OrdinalIgnoreCase))
                    list.RemoveAt(i);
            }
            list.Add(full);
        }
        catch
        {
            // Ignore malformed path segments.
        }
    }

    /// <summary>
    /// Parses a standard <c>.env</c> file following macOS <c>EnvConfig.parseDotEnv</c> rules:
    /// skips blank and <c>#</c> comment lines, strips optional leading <c>export </c>, preserves internal <c>#</c>
    /// and escapes in quoted values, and strips whitespace-preceded inline <c>#</c> comments in unquoted values
    /// while preserving hex colors (<c>COLOR=#00ff00</c>) and URL fragments.
    /// </summary>
    public static Dictionary<string, string> ParseDotEnv(string? content)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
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
    /// Loads and merges <c>.env</c> files from <paramref name="searchPaths"/> in low-to-high precedence order
    /// (later files override earlier files; unreadable or missing files are skipped cleanly).
    /// </summary>
    public static Dictionary<string, string> LoadDotEnvValues(IEnumerable<string>? searchPaths = null)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        IEnumerable<string> paths = searchPaths ?? DefaultDotEnvSearchPaths();
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            try
            {
                if (!File.Exists(path))
                    continue;
                string content = File.ReadAllText(path, Encoding.UTF8);
                foreach (var kv in ParseDotEnv(content))
                    merged[kv.Key] = kv.Value;
            }
            catch
            {
                // Ignore unreadable .env files safely.
            }
        }
        return merged;
    }

    /// <summary>
    /// Creates a deterministic environment reader that layers <paramref name="searchPaths"/> (low-to-high)
    /// beneath <paramref name="processEnvReader"/> (highest precedence).
    /// </summary>
    public static Func<string, string?> CreateReader(
        IEnumerable<string> searchPaths,
        Func<string, string?>? processEnvReader = null)
    {
        var dotEnv = LoadDotEnvValues(searchPaths);
        return key =>
        {
            if (processEnvReader is not null)
            {
                string? procVal = processEnvReader(key);
                if (procVal is not null)
                    return procVal.Length == 0 ? null : procVal;
            }
            return dotEnv.TryGetValue(key, out string? fileVal) && !string.IsNullOrEmpty(fileVal)
                ? fileVal
                : null;
        };
    }

    internal static void SetDotEnvSearchPathsForTesting(IReadOnlyList<string>? paths)
    {
        lock (DotEnvGate)
        {
            _dotEnvSearchPathsOverride = paths;
            _cachedDotEnv = null;
        }
    }

    internal static void ReloadDotEnvCache()
    {
        lock (DotEnvGate)
            _cachedDotEnv = null;
    }

    /// <summary>
    /// Unified runtime lookup checking process environment variables FIRST (highest precedence),
    /// then lazily cached <c>.env</c> files from <see cref="DefaultDotEnvSearchPaths"/>.
    /// Under test harnesses, ambient host <c>.env</c> files are skipped unless an explicit override was installed via
    /// <see cref="SetDotEnvSearchPathsForTesting"/> so developer-local <c>.env</c> files never pollute offline tests.
    /// </summary>
    public static string? GetValue(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        string? procVal = Environment.GetEnvironmentVariable(key);
        if (procVal is not null)
            return procVal.Length == 0 ? null : procVal;

        IReadOnlyDictionary<string, string> dotEnv;
        lock (DotEnvGate)
        {
            if (_cachedDotEnv is null)
            {
                if (_dotEnvSearchPathsOverride is not null)
                    _cachedDotEnv = LoadDotEnvValues(_dotEnvSearchPathsOverride);
                else if (TelemetryLogger.IsRunningUnderTestHarness)
                    _cachedDotEnv = new Dictionary<string, string>(StringComparer.Ordinal);
                else
                    _cachedDotEnv = LoadDotEnvValues(DefaultDotEnvSearchPaths());
            }
            dotEnv = _cachedDotEnv;
        }

        return dotEnv.TryGetValue(key, out string? fileVal) && !string.IsNullOrEmpty(fileVal)
            ? fileVal
            : null;
    }

    public static string? ResolveAzureEndpoint(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? raw = envReader(AzureEndpointEnvVar);
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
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
    /// falling back to <see cref="ResolveAzureApiKey"/> when unset so single-resource and split-resource
    /// tester bundles both authenticate without Azure CLI.
    /// </summary>
    public static string? ResolveTranscriptionApiKey(Func<string, string?>? envReader = null)
    {
        envReader ??= GetValue;
        string? dedicated = envReader(TranscriptionApiKeyEnvVar);
        if (!string.IsNullOrWhiteSpace(dedicated))
            return dedicated.Trim();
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

    public static bool ResolveEnterpriseGuardrail(Func<string, string?>? envReader = null) =>
        ParseBoolDefaultFalse((envReader ?? GetValue)(EnterpriseGuardrailEnvVar));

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
