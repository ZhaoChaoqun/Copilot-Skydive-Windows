using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;

namespace Skydive.Core.Tests;

internal static class V168EnvConfigIsolationTests
{
    private sealed class CapturingTelemetry : ITelemetrySink
    {
        public ConcurrentQueue<(string Type, IReadOnlyDictionary<string, object?> Fields)> Events { get; } = new();
        public string? TelemetryDirectory => null;
        public string AllocateUtteranceId() => "u001";
        public void RecordEvent(string eventType, int turn = 0, IReadOnlyDictionary<string, object?>? fields = null) =>
            Events.Enqueue((eventType, fields ?? new Dictionary<string, object?>()));
        public string? SaveFrame(int turn, int step, string label, byte[] jpegBytes) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class HeaderCapturingVoiceSocket : IVoiceSocketAdapter
    {
        public Uri? ConnectedUri { get; private set; }
        public IReadOnlyDictionary<string, string>? ConnectedHeaders { get; private set; }
        private readonly Channel<string?> _inbound = Channel.CreateUnbounded<string?>();
        public System.Net.WebSockets.WebSocketState State => System.Net.WebSockets.WebSocketState.Open;

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            ConnectedUri = uri;
            ConnectedHeaders = headers;
            _inbound.Writer.TryWrite("""{"type":"session.created"}""");
            return Task.CompletedTask;
        }

        public Task SendTextAsync(string text, CancellationToken ct)
        {
            if (text.Contains("session.update", StringComparison.Ordinal))
                _inbound.Writer.TryWrite("""{"type":"session.updated"}""");
            else if (text.Contains("input_audio_buffer.commit", StringComparison.Ordinal))
                _inbound.Writer.TryWrite("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"dr1","transcript":"ok","segments":[]}""");
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct) =>
            await _inbound.Reader.WaitToReadAsync(ct).ConfigureAwait(false) && _inbound.Reader.TryRead(out var m) ? m : null;

        public Task CloseAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() { _inbound.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        TestThreeTierPrecedenceAndLegacyCwdExclusion(check);
        TestPairedCredentialAntiSplicingAllThreePairs(check);
        TestEndpointNormalizationAndRedactionSafety(check);
        TestStartupConfigTelemetryAndRedaction(check);
        TestGetValueUnifiedMergerAndDynamicProcessEnv(check);
        await TestAzureConnectionInstanceIsolationAndTargetMatchedAuthAsync(check);
    }

    private static void TestThreeTierPrecedenceAndLegacyCwdExclusion(Action<bool, string> check)
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"skydive-v168-3tier-{Guid.NewGuid():N}");
        string appBase = Path.Combine(tmp, "bundle");
        string localRoot = Path.Combine(tmp, "local");
        string localSkydive = Path.Combine(localRoot, "CopilotSkydive");
        string cwd = Path.Combine(tmp, "repo", "sub");
        string cwdParent = Path.Combine(tmp, "repo");
        string explicitFile = Path.Combine(tmp, "override.env");
        Directory.CreateDirectory(appBase);
        Directory.CreateDirectory(localSkydive);
        Directory.CreateDirectory(cwd);

        try
        {
            File.WriteAllText(Path.Combine(appBase, ".env"),
                "AZURE_OPENAI_ENDPOINT=https://bundle-res.cognitiveservices.azure.com\nSKYDIVE_TERRA_MODEL=bundle-model\nSKYDIVE_TRANSCRIPTION_MODEL=bundle-stt\n");
            File.WriteAllText(Path.Combine(localSkydive, ".env"),
                "AZURE_OPENAI_ENDPOINT=https://user-res.cognitiveservices.azure.com\nSKYDIVE_TERRA_MODEL=user-model\n");
            // Legacy cwd/.env and ../.env MUST be ignored!
            File.WriteAllText(Path.Combine(cwdParent, ".env"),
                "AZURE_OPENAI_ENDPOINT=https://parent-hijack.cognitiveservices.azure.com\nSKYDIVE_TERRA_MODEL=parent-hijack\n");
            File.WriteAllText(Path.Combine(cwd, ".env"),
                "AZURE_OPENAI_ENDPOINT=https://cwd-hijack.cognitiveservices.azure.com\nSKYDIVE_TERRA_MODEL=cwd-hijack\n");
            File.WriteAllText(explicitFile,
                "AZURE_OPENAI_ENDPOINT=https://explicit-res.cognitiveservices.azure.com\nSKYDIVE_TERRA_MODEL=explicit-model\n");

            // 1. Default 3-tier: ProcessEnv > LocalAppData > AppBase (cwd & parent excluded)
            var pathsDefault = SkydiveEnvConfig.DefaultDotEnvSearchPaths(
                localAppDataDir: localRoot,
                baseDirectory: appBase,
                currentDirectory: cwd,
                processEnvReader: _ => null);
            var snapDefault = SkydiveEnvConfig.LoadSnapshot(
                searchPaths: pathsDefault,
                processEnvValues: new Dictionary<string, string> { ["SKYDIVE_TERRA_MODEL"] = "proc-model" },
                localAppDataDir: localRoot,
                baseDirectory: appBase);

            bool defaultOk =
                pathsDefault.Count == 2 &&
                !pathsDefault.Any(p => p.Contains("repo", StringComparison.OrdinalIgnoreCase)) &&
                snapDefault.GetValue("AZURE_OPENAI_ENDPOINT") == "https://user-res.cognitiveservices.azure.com" &&
                snapDefault.GetSource("AZURE_OPENAI_ENDPOINT") == "local_appdata_dotenv" &&
                snapDefault.GetValue("SKYDIVE_TERRA_MODEL") == "proc-model" &&
                snapDefault.GetSource("SKYDIVE_TERRA_MODEL") == "process_env" &&
                snapDefault.GetValue("SKYDIVE_TRANSCRIPTION_MODEL") == "bundle-stt" &&
                snapDefault.GetSource("SKYDIVE_TRANSCRIPTION_MODEL") == "app_base_dotenv" &&
                snapDefault.ResolvedEndpointHost == "user-res.cognitiveservices.azure.com" &&
                snapDefault.ResolvedEndpointSource == "local_appdata_dotenv";

            // 2. SKYDIVE_ENV_FILE replaces LocalAppData while preserving AppBase as lowest fallback
            var procWithExplicit = new Dictionary<string, string> { [SkydiveEnvConfig.EnvFileEnvVar] = explicitFile };
            var snapExplicit = SkydiveEnvConfig.LoadSnapshot(
                processEnvValues: procWithExplicit,
                localAppDataDir: localRoot,
                baseDirectory: appBase);
            bool explicitOk =
                snapExplicit.GetValue("AZURE_OPENAI_ENDPOINT") == "https://explicit-res.cognitiveservices.azure.com" &&
                snapExplicit.GetSource("AZURE_OPENAI_ENDPOINT") == "explicit_env_file" &&
                snapExplicit.GetValue("SKYDIVE_TERRA_MODEL") == "explicit-model" &&
                snapExplicit.GetValue("SKYDIVE_TRANSCRIPTION_MODEL") == "bundle-stt" &&
                snapExplicit.GetSource("SKYDIVE_TRANSCRIPTION_MODEL") == "app_base_dotenv";

            // 3. Portable tester bundle (no LocalAppData .env -> AppBase .env applies cleanly)
            string emptyLocal = Path.Combine(tmp, "empty-local");
            var snapPortable = SkydiveEnvConfig.LoadSnapshot(
                processEnvValues: new Dictionary<string, string>(),
                localAppDataDir: emptyLocal,
                baseDirectory: appBase);
            bool portableOk =
                snapPortable.GetValue("AZURE_OPENAI_ENDPOINT") == "https://bundle-res.cognitiveservices.azure.com" &&
                snapPortable.GetSource("AZURE_OPENAI_ENDPOINT") == "app_base_dotenv" &&
                snapPortable.OverrideConflicts.Count == 0 &&
                snapPortable.ClearedInheritedKeys.Count == 0;

            check(defaultOk && explicitOk && portableOk,
                $"v1.68 #179: 3-tier EnvConfig enforces ProcessEnv > SKYDIVE_ENV_FILE/LocalAppData > AppBase and excludes cwd/.. hijacks (default={defaultOk}, explicit={explicitOk}, portable={portableOk})");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static void TestPairedCredentialAntiSplicingAllThreePairs(Action<bool, string> check)
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"skydive-v168-splice-{Guid.NewGuid():N}");
        string low = Path.Combine(tmp, "low.env");
        string high = Path.Combine(tmp, "high.env");
        Directory.CreateDirectory(tmp);

        try
        {
            // (a) Different resource overrides clear ALL 3 inherited keys (primary, derived Decision, derived Transcription)!
            File.WriteAllText(low,
                "SKYDIVE_RESPONSES_ENDPOINT=https://res-a.openai.azure.com/openai/v1/responses\n" +
                "AZURE_OPENAI_API_KEY=secret-primary-a\n" +
                "SKYDIVE_DECISION_API_KEY=secret-decision-a\n" +
                "SKYDIVE_TRANSCRIPTION_API_KEY=secret-stt-a\n");
            File.WriteAllText(high,
                "AZURE_OPENAI_ENDPOINT=https://res-b.cognitiveservices.azure.com\n");

            var snapSwitchAll = SkydiveEnvConfig.LoadSnapshot(searchPaths: [low, high]);
            bool primaryAliasAndAllCleared =
                SkydiveEnvConfig.ResolveAzureEndpoint(snapSwitchAll.AsReader()) == "https://res-b.cognitiveservices.azure.com" &&
                snapSwitchAll.GetValue("SKYDIVE_RESPONSES_ENDPOINT") is null &&
                snapSwitchAll.GetValue("AZURE_OPENAI_API_KEY") is null &&
                snapSwitchAll.GetValue("SKYDIVE_DECISION_API_KEY") is null &&
                snapSwitchAll.GetValue("SKYDIVE_TRANSCRIPTION_API_KEY") is null &&
                snapSwitchAll.ClearedInheritedKeys.SequenceEqual(["AZURE_OPENAI_API_KEY", "SKYDIVE_DECISION_API_KEY", "SKYDIVE_TRANSCRIPTION_API_KEY"]);

            // (b) Same normalized resource override preserves inherited keys (cognitiveservices <-> openai <-> services.ai <-> wss)!
            File.WriteAllText(high,
                "AZURE_OPENAI_ENDPOINT=https://RES-A.cognitiveservices.azure.com/\n" +
                "SKYDIVE_DECISION_ENDPOINT=https://res-a.services.ai.azure.com\n" +
                "SKYDIVE_TRANSCRIPTION_URL=wss://res-a.cognitiveservices.azure.com:443/voice-live/realtime?api-version=v1\n");
            var snapSameRes = SkydiveEnvConfig.LoadSnapshot(searchPaths: [low, high]);
            bool samePreserved =
                snapSameRes.GetValue("AZURE_OPENAI_API_KEY") == "secret-primary-a" &&
                snapSameRes.GetValue("SKYDIVE_DECISION_API_KEY") == "secret-decision-a" &&
                snapSameRes.GetValue("SKYDIVE_TRANSCRIPTION_API_KEY") == "secret-stt-a" &&
                snapSameRes.ClearedInheritedKeys.Count == 0;

            // (c) Derived -> explicit Decision/Transcription switch to another resource clears ONLY that paired key while preserving primary key!
            File.WriteAllText(high,
                "SKYDIVE_DECISION_ENDPOINT=https://res-dec-b.services.ai.azure.com\n" +
                "SKYDIVE_TRANSCRIPTION_URL=wss://res-stt-c.cognitiveservices.azure.com/voice-live/realtime\n");
            var snapSplitDerived = SkydiveEnvConfig.LoadSnapshot(searchPaths: [low, high]);
            bool splitDerivedOk =
                snapSplitDerived.GetValue("AZURE_OPENAI_API_KEY") == "secret-primary-a" &&
                snapSplitDerived.GetValue("SKYDIVE_DECISION_API_KEY") is null &&
                snapSplitDerived.GetValue("SKYDIVE_TRANSCRIPTION_API_KEY") is null &&
                SkydiveEnvConfig.ResolveTranscriptionApiKey(snapSplitDerived.AsReader()) is null &&
                snapSplitDerived.ClearedInheritedKeys.SequenceEqual(["SKYDIVE_DECISION_API_KEY", "SKYDIVE_TRANSCRIPTION_API_KEY"]);

            // (d) Matching override key in same layer is accepted and NOT cleared; lower-tier key with NO endpoint cleared when higher tier introduces endpoint!
            File.WriteAllText(low, "AZURE_OPENAI_API_KEY=orphan-bundled-key\n");
            File.WriteAllText(high, "AZURE_OPENAI_ENDPOINT=https://res-prod.openai.azure.com\n");
            var snapOrphanCleared = SkydiveEnvConfig.LoadSnapshot(searchPaths: [low, high]);
            bool orphanKeyCleared =
                snapOrphanCleared.GetValue("AZURE_OPENAI_API_KEY") is null &&
                snapOrphanCleared.ClearedInheritedKeys.SequenceEqual(["AZURE_OPENAI_API_KEY"]);

            var snapMatchedNewKey = SkydiveEnvConfig.LoadSnapshot(
                searchPaths: [low, high],
                processEnvValues: new Dictionary<string, string>
                {
                    ["AZURE_OPENAI_ENDPOINT"] = "https://res-ci.openai.azure.com",
                    ["AZURE_OPENAI_API_KEY"] = "ci-matched-key"
                });
            bool matchedNewKeyOk =
                snapMatchedNewKey.GetValue("AZURE_OPENAI_API_KEY") == "ci-matched-key" &&
                !snapMatchedNewKey.ClearedInheritedKeys.Contains("AZURE_OPENAI_API_KEY");

            // (e) Empty process env string masks lower-tier non-empty key/endpoint without falling back!
            File.WriteAllText(low, "AZURE_OPENAI_ENDPOINT=https://res-a.cognitiveservices.azure.com\nAZURE_OPENAI_API_KEY=secret-a\n");
            var readerEmptyMask = SkydiveEnvConfig.CreateReader([low], k => k == "AZURE_OPENAI_ENDPOINT" ? "" : null);
            bool emptyEndpointClearsKey =
                SkydiveEnvConfig.ResolveAzureEndpoint(readerEmptyMask) is null &&
                SkydiveEnvConfig.ResolveAzureApiKey(readerEmptyMask) is null;

            check(primaryAliasAndAllCleared && samePreserved && splitDerivedOk && orphanKeyCleared && matchedNewKeyOk && emptyEndpointClearsKey,
                $"v1.68 #179: Paired-credential anti-splicing covers all 3 pairs, alias precedence, same-resource preservation, orphan keys, and empty masking (all={primaryAliasAndAllCleared}, same={samePreserved}, split={splitDerivedOk}, orphan={orphanKeyCleared}, matched={matchedNewKeyOk}, empty={emptyEndpointClearsKey})");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static void TestEndpointNormalizationAndRedactionSafety(Action<bool, string> check)
    {
        bool sameAzure =
            SkydiveEnvConfig.AreSameNormalizedResource(
                "https://My-Res.cognitiveservices.azure.com/openai/v1/responses",
                "wss://my-res.openai.azure.com:443/voice-live/realtime?api-version=v1") &&
            SkydiveEnvConfig.AreSameNormalizedResource(
                "https://my-res.services.ai.azure.com/models/chat/completions",
                "https://my-res.cognitiveservices.azure.com/");

        bool diffPortAndHost =
            !SkydiveEnvConfig.AreSameNormalizedResource("https://my-res.openai.azure.com:8443", "https://my-res.openai.azure.com") &&
            !SkydiveEnvConfig.AreSameNormalizedResource("https://res-a.openai.azure.com", "https://res-b.openai.azure.com") &&
            !SkydiveEnvConfig.AreSameNormalizedResource("https://proxy.example.com/a", "https://proxy.example.com/b");

        bool rejectUnsafe =
            SkydiveEnvConfig.NormalizeEndpointComparisonKey("https://user:secret@my-res.openai.azure.com") is null &&
            SkydiveEnvConfig.NormalizeEndpointComparisonKey("https://your-resource.cognitiveservices.azure.com") is null &&
            SkydiveEnvConfig.NormalizeEndpointComparisonKey("https://my-res.openai.azure.com\\evil") is null &&
            SkydiveEnvConfig.TryExtractRedactedEndpointHost("https://user:secret@my-res.openai.azure.com/path?api-key=abc") is null &&
            SkydiveEnvConfig.TryExtractRedactedEndpointHost("https://your-resource.openai.azure.com") is null &&
            SkydiveEnvConfig.TryExtractRedactedEndpointHost("https://My-Res.cognitiveservices.azure.com/openai/v1?foo=bar") == "my-res.cognitiveservices.azure.com";

        check(sameAzure && diffPortAndHost && rejectUnsafe,
            $"v1.68 #179: Endpoint normalization & host redaction handle Azure suffixes, ports, userinfo/placeholder rejection cleanly (same={sameAzure}, diff={diffPortAndHost}, unsafe={rejectUnsafe})");
    }

    private static void TestStartupConfigTelemetryAndRedaction(Action<bool, string> check)
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"skydive-v168-telemetry-{Guid.NewGuid():N}");
        string appBase = Path.Combine(tmp, "secret-bundle-dir");
        string localRoot = Path.Combine(tmp, "secret-local-dir");
        string localSkydive = Path.Combine(localRoot, "CopilotSkydive");
        Directory.CreateDirectory(appBase);
        Directory.CreateDirectory(localSkydive);
        try
        {
            const string secretVal = "SUPER_SECRET_KEY_VALUE_12345";
            File.WriteAllText(Path.Combine(appBase, ".env"),
                $"AZURE_OPENAI_ENDPOINT=https://res-a.cognitiveservices.azure.com\nAZURE_OPENAI_API_KEY={secretVal}\nSKYDIVE_TERRA_MODEL=model-a\n");
            File.WriteAllText(Path.Combine(localSkydive, ".env"),
                "AZURE_OPENAI_ENDPOINT=https://res-b.cognitiveservices.azure.com\nSKYDIVE_TERRA_MODEL=model-b\n");

            var snap = SkydiveEnvConfig.LoadSnapshot(
                processEnvValues: new Dictionary<string, string> { ["SKYDIVE_TERRA_MODEL"] = "model-proc" },
                localAppDataDir: localRoot,
                baseDirectory: appBase);

            var telemetry = new CapturingTelemetry();
            SkydiveEnvConfig.RecordStartupConfigTelemetry(telemetry, snap, "model-proc", ReplyActionOrder.ActionBeforeReply);

            var events = telemetry.Events.ToArray();
            var startEvt = events.FirstOrDefault(e => e.Type == "session.start");
            var overrideEvt = events.FirstOrDefault(e => e.Type == "config.override_applied");
            string serialized = JsonSerializer.Serialize(events.Select(static e => new { e.Type, e.Fields }));

            bool startOk =
                startEvt.Fields is not null &&
                startEvt.Fields["endpoint_host"] as string == "res-b.cognitiveservices.azure.com" &&
                startEvt.Fields["endpoint_source"] as string == "local_appdata_dotenv";
            bool overrideOk =
                overrideEvt.Fields is not null &&
                overrideEvt.Fields["conflict_count"] is 2 &&
                overrideEvt.Fields["cleared_inherited_keys"] is IReadOnlyList<string> cleared &&
                cleared.SequenceEqual(["AZURE_OPENAI_API_KEY"]);
            bool redactedOk =
                !serialized.Contains(secretVal, StringComparison.Ordinal) &&
                !serialized.Contains("secret-bundle-dir", StringComparison.OrdinalIgnoreCase) &&
                !serialized.Contains("secret-local-dir", StringComparison.OrdinalIgnoreCase) &&
                serialized.Contains("app_base_dotenv", StringComparison.Ordinal) &&
                serialized.Contains("local_appdata_dotenv", StringComparison.Ordinal) &&
                serialized.Contains("process_env", StringComparison.Ordinal);

            // Clean config with zero conflicts/clears MUST NOT emit config.override_applied!
            var cleanSnap = SkydiveEnvConfig.LoadSnapshot(
                processEnvValues: new Dictionary<string, string>(),
                localAppDataDir: Path.Combine(tmp, "none"),
                baseDirectory: appBase);
            var cleanTel = new CapturingTelemetry();
            SkydiveEnvConfig.RecordStartupConfigTelemetry(cleanTel, cleanSnap, "model-a", ReplyActionOrder.ActionBeforeReply);
            bool cleanNoOverrideEvent = cleanTel.Events.Count == 1 && cleanTel.Events.All(e => e.Type == "session.start");

            check(startOk && overrideOk && redactedOk && cleanNoOverrideEvent,
                $"v1.68 #179: Startup config telemetry logs endpoint_host/source and config.override_applied with zero secret/path leaks (start={startOk}, ov={overrideOk}, red={redactedOk}, clean={cleanNoOverrideEvent})");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static void TestGetValueUnifiedMergerAndDynamicProcessEnv(Action<bool, string> check)
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"skydive-v168-getval-{Guid.NewGuid():N}");
        string file = Path.Combine(tmp, ".env");
        Directory.CreateDirectory(tmp);
        string? priorEp = Environment.GetEnvironmentVariable(SkydiveEnvConfig.AzureEndpointEnvVar);
        string? priorKey = Environment.GetEnvironmentVariable(SkydiveEnvConfig.AzureApiKeyEnvVar);
        string? priorModel = Environment.GetEnvironmentVariable(SkydiveEnvConfig.TerraModelEnvVar);

        try
        {
            File.WriteAllText(file,
                "AZURE_OPENAI_ENDPOINT=https://file-res.cognitiveservices.azure.com\n" +
                "AZURE_OPENAI_API_KEY=file-secret-key\n" +
                "SKYDIVE_TERRA_MODEL=file-model\n");
            SkydiveEnvConfig.SetDotEnvSearchPathsForTesting([file]);
            Environment.SetEnvironmentVariable(SkydiveEnvConfig.AzureEndpointEnvVar, null);
            Environment.SetEnvironmentVariable(SkydiveEnvConfig.AzureApiKeyEnvVar, null);
            Environment.SetEnvironmentVariable(SkydiveEnvConfig.TerraModelEnvVar, null);

            bool fromFile =
                SkydiveEnvConfig.GetValue(SkydiveEnvConfig.AzureApiKeyEnvVar) == "file-secret-key" &&
                SkydiveEnvConfig.GetValue(SkydiveEnvConfig.TerraModelEnvVar) == "file-model";

            // Dynamic process env override of endpoint to DIFFERENT resource MUST clear inherited file API key via GetValue!
            Environment.SetEnvironmentVariable(SkydiveEnvConfig.AzureEndpointEnvVar, "https://proc-res.openai.azure.com");
            Environment.SetEnvironmentVariable(SkydiveEnvConfig.TerraModelEnvVar, "proc-dynamic-model");
            bool dynamicCleared =
                SkydiveEnvConfig.GetValue(SkydiveEnvConfig.AzureEndpointEnvVar) == "https://proc-res.openai.azure.com" &&
                SkydiveEnvConfig.GetValue(SkydiveEnvConfig.AzureApiKeyEnvVar) is null &&
                SkydiveEnvConfig.GetValue(SkydiveEnvConfig.TerraModelEnvVar) == "proc-dynamic-model";

            check(fromFile && dynamicCleared,
                $"v1.68 #179: Static GetValue uses unified anti-splicing merger while honoring dynamic process env mutations (fromFile={fromFile}, dynamicCleared={dynamicCleared})");
        }
        finally
        {
            Environment.SetEnvironmentVariable(SkydiveEnvConfig.AzureEndpointEnvVar, priorEp);
            Environment.SetEnvironmentVariable(SkydiveEnvConfig.AzureApiKeyEnvVar, priorKey);
            Environment.SetEnvironmentVariable(SkydiveEnvConfig.TerraModelEnvVar, priorModel);
            SkydiveEnvConfig.SetDotEnvSearchPathsForTesting(null);
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static async Task TestAzureConnectionInstanceIsolationAndTargetMatchedAuthAsync(Action<bool, string> check)
    {
        // 1. AzureConnection instance URIs & models follow injected envReader (never leaking global defaults)
        Func<string, string?> splitEnv = k => k switch
        {
            SkydiveEnvConfig.AzureEndpointEnvVar => "https://primary-res.cognitiveservices.azure.com",
            SkydiveEnvConfig.AzureApiKeyEnvVar => "primary-key-only",
            SkydiveEnvConfig.TranscriptionUrlEnvVar => "wss://stt-res.cognitiveservices.azure.com/voice-live/realtime?api-version=v1&intent=transcription",
            SkydiveEnvConfig.TerraModelEnvVar => "custom-chat-model",
            SkydiveEnvConfig.TranscriptionModelEnvVar => "custom-stt-model",
            _ => null
        };
        int entraCalls = 0;
        var conn = new AzureConnection(_ =>
        {
            Interlocked.Increment(ref entraCalls);
            return ValueTask.FromResult("entra-bearer-token");
        }, splitEnv);

        bool instanceUrisOk =
            conn.ResponsesUri.AbsoluteUri == "https://primary-res.openai.azure.com/openai/v1/responses" &&
            conn.VoiceLiveUri.AbsoluteUri == "wss://stt-res.cognitiveservices.azure.com/voice-live/realtime?api-version=v1&intent=transcription" &&
            conn.EffectiveChatModel == "custom-chat-model" &&
            conn.EffectiveSpeechModel == "custom-stt-model";

        // 2. Primary HTTP request gets primary API key, whereas cross-resource HTTP request falls back to Entra Bearer!
        using var primaryReq = new HttpRequestMessage(HttpMethod.Post, conn.ResponsesUri);
        await conn.ApplyAuthAsync(primaryReq, CancellationToken.None);
        bool primaryGotKey = primaryReq.Headers.TryGetValues("api-key", out var pkVals) && pkVals.SequenceEqual(["primary-key-only"]);

        using var otherHostReq = new HttpRequestMessage(HttpMethod.Post, new Uri("https://other-res.openai.azure.com/openai/v1/responses"));
        await conn.ApplyAuthAsync(otherHostReq, CancellationToken.None);
        bool otherGotEntra = !otherHostReq.Headers.Contains("api-key") &&
                             otherHostReq.Headers.Authorization?.Scheme == "Bearer" &&
                             otherHostReq.Headers.Authorization?.Parameter == "entra-bearer-token";

        // 3. Separate SKYDIVE_TRANSCRIPTION_URL without SKYDIVE_TRANSCRIPTION_API_KEY MUST NOT splice primary-key-only!
        var sttHeaders = await conn.GetWebSocketAuthHeadersForTargetAsync(conn.VoiceLiveUri, CancellationToken.None, forTranscription: true);
        bool sttNoSplice = !sttHeaders.ContainsKey("api-key") &&
                           sttHeaders.TryGetValue("Authorization", out var sttAuth) &&
                           sttAuth == "Bearer entra-bearer-token";

        // 4. DualRailDiarizationClient targeting separate res-c MUST NOT receive primary or stt-res API key!
        Func<string, string?> dualEnv = k => k switch
        {
            SkydiveEnvConfig.AzureEndpointEnvVar => "https://primary-res.cognitiveservices.azure.com",
            SkydiveEnvConfig.AzureApiKeyEnvVar => "primary-key-only",
            SkydiveEnvConfig.TranscriptionUrlEnvVar => "wss://stt-res.cognitiveservices.azure.com/voice-live/realtime",
            SkydiveEnvConfig.TranscriptionApiKeyEnvVar => "stt-key-only",
            SkydiveEnvConfig.DualRailEndpointEnvVar => "https://dual-rail-c.cognitiveservices.azure.com",
            _ => null
        };
        var dualConn = new AzureConnection(_ => ValueTask.FromResult("entra-dual-token"), dualEnv);
        var capturedSocket = new HeaderCapturingVoiceSocket();
        using var dualClient = new DualRailDiarizationClient(
            new DualRailDiarizationConfiguration(enabled: true),
            connection: dualConn,
            socketFactory: () => capturedSocket,
            envReader: dualEnv);
        _ = await dualClient.DiarizeIfTriggeredAsync(new byte[4800], 24_000, VoiceInteractionMode.MeetingAssist, 2_000, false, false, CancellationToken.None);
        bool dualRailNoSplice =
            capturedSocket.ConnectedUri?.Host == "dual-rail-c.cognitiveservices.azure.com" &&
            capturedSocket.ConnectedHeaders is not null &&
            !capturedSocket.ConnectedHeaders.ContainsKey("api-key") &&
            capturedSocket.ConnectedHeaders.TryGetValue("Authorization", out var dualAuth) &&
            dualAuth == "Bearer entra-dual-token";

        // 5. TerraResponsesClient uses connection.ResponsesUri AND default EffectiveChatModel in wire JSON!
        Uri? capturedTerraUri = null;
        string? capturedTerraBody = null;
        using var terra = new TerraResponsesClient(
            conn,
            streamExecutorOverride: async (req, ct) =>
            {
                capturedTerraUri = req.RequestUri;
                capturedTerraBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : null;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"done\\n\"}\n\n" +
                        "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"r1\",\"status\":\"completed\"}}\n\n",
                        System.Text.Encoding.UTF8,
                        "text/event-stream")
                };
            },
            telemetry: NullTelemetrySink.Instance);
        _ = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "hi", []), _ => { }, CancellationToken.None);
        bool terraUsesInstanceUriAndModel =
            capturedTerraUri == conn.ResponsesUri &&
            capturedTerraBody is not null &&
            capturedTerraBody.Contains("\"model\":\"custom-chat-model\"", StringComparison.Ordinal);

        // 6. R1 P1 #3 + R2 P1/P2:
        //    (a) Separate _prewarmConnection uses its OWN ResponsesUri and auth headers during text KV warmup,
        //        and skips Visual KV warmup when targeting a different resource (never sending formal A's previous_response_id to B)!
        //    (b) Non-Azure custom proxy base URLs (e.g. https://proxy.example.com/team-a) still attach api-key to their
        //        canonical /openai/v1/responses URI while rejecting different paths (/team-b)!
        var prewarmConn = new AzureConnection(
            _ => ValueTask.FromResult("prewarm-entra-token"),
            k => k switch
            {
                SkydiveEnvConfig.AzureEndpointEnvVar => "https://prewarm-res.cognitiveservices.azure.com",
                SkydiveEnvConfig.AzureApiKeyEnvVar => "prewarm-key-only",
                _ => null
            });
        Uri? capturedWarmupUri = null;
        string? capturedWarmupKey = null;
        int warmupPostCount = 0;
        using var terraSplitPrewarm = new TerraResponsesClient(
            conn,
            prewarmConnection: prewarmConn,
            streamExecutorOverride: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"done\\n\"}\n\n" +
                    "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_formal_a\",\"status\":\"completed\"}}\n\n",
                    System.Text.Encoding.UTF8,
                    "text/event-stream")
            }),
            kvWarmupExecutorOverride: (req, _) =>
            {
                Interlocked.Increment(ref warmupPostCount);
                capturedWarmupUri = req.RequestUri;
                capturedWarmupKey = req.Headers.TryGetValues("api-key", out var kv) ? kv.FirstOrDefault() : null;
                return Task.FromResult(("{\"id\":\"w1\",\"usage\":{\"input_tokens\":10,\"output_tokens\":1}}", 200));
            },
            telemetry: NullTelemetrySink.Instance);
        _ = await terraSplitPrewarm.PrewarmKvCacheAsync(ct: CancellationToken.None);
        bool prewarmMatchedOwnConnection =
            capturedWarmupUri?.AbsoluteUri == "https://prewarm-res.openai.azure.com/openai/v1/responses" &&
            capturedWarmupKey == "prewarm-key-only" &&
            warmupPostCount == 1;

        // Establish formal conversation history on primary resource A (sets previous_response_id = resp_formal_a),
        // then start a blocked in-flight text KV warmup and call cross-resource Visual KV warmup concurrently ->
        // Visual KV warmup MUST skip BEFORE detaching/cancelling the in-flight text KV warmup!
        var textKvEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var textKvRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool holdNextWarmup = false;
        using var terraConcurrent = new TerraResponsesClient(
            conn,
            prewarmConnection: prewarmConn,
            streamExecutorOverride: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"done\\n\"}\n\n" +
                    "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_formal_a\",\"status\":\"completed\"}}\n\n",
                    System.Text.Encoding.UTF8,
                    "text/event-stream")
            }),
            kvWarmupExecutorOverride: async (req, ct) =>
            {
                if (holdNextWarmup)
                {
                    holdNextWarmup = false;
                    textKvEntered.TrySetResult();
                    await textKvRelease.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                return ("{\"id\":\"w2\",\"usage\":{\"input_tokens\":10,\"output_tokens\":1}}", 200);
            },
            telemetry: NullTelemetrySink.Instance);
        holdNextWarmup = true;
        Task<TerraKvWarmupOutcome> inFlightTextKv = terraConcurrent.PrewarmKvCacheAsync(ct: CancellationToken.None);
        await textKvEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        TerraKvWarmupOutcome crossResVisualOutcome = await terraConcurrent.PrewarmVisualKvCacheAsync(
            new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 },
            instructions: null,
            ct: CancellationToken.None);
        textKvRelease.TrySetResult();
        TerraKvWarmupOutcome textKvOutcome = await inFlightTextKv.WaitAsync(TimeSpan.FromSeconds(3));
        bool crossResVisualSkipped = crossResVisualOutcome == TerraKvWarmupOutcome.SkippedDisabled &&
                                     textKvOutcome == TerraKvWarmupOutcome.Warmed;

        // R3 P2 #2: Dynamic endpoint switch A -> B after formal turn A invalidates A's PreviousResponseId on BOTH
        // Visual KV warmup (skips without sending A's chain to B!) AND next formal turn on B (no previous_response_id)!
        string activeDynamicEndpoint = "https://dyn-a.cognitiveservices.azure.com";
        var dynConn = new AzureConnection(_ => ValueTask.FromResult("dyn-token"),
            k => k == SkydiveEnvConfig.AzureEndpointEnvVar ? activeDynamicEndpoint : null);
        var dynBodies = new List<string>();
        int dynVisualWarmups = 0;
        using var dynTerra = new TerraResponsesClient(
            dynConn,
            streamExecutorOverride: async (req, ct) =>
            {
                string body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : "";
                dynBodies.Add(body);
                string rid = dynBodies.Count == 1 ? "resp_on_a" : "resp_on_b";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"done\\n\"}\n\n" +
                        $"event: response.completed\ndata: {{\"type\":\"response.completed\",\"response\":{{\"id\":\"{rid}\",\"status\":\"completed\"}}}}\n\n",
                        System.Text.Encoding.UTF8,
                        "text/event-stream")
                };
            },
            kvWarmupExecutorOverride: (_, _) =>
            {
                Interlocked.Increment(ref dynVisualWarmups);
                return Task.FromResult(("{\"id\":\"vw\",\"usage\":{\"input_tokens\":10,\"output_tokens\":1}}", 200));
            },
            telemetry: NullTelemetrySink.Instance);
        _ = await dynTerra.StreamTurnAsync(new ModelTurnRequest("sys", "turn1", []), _ => { }, CancellationToken.None);
        // Switch both _connection and _prewarmConnection dynamically from dyn-a -> dyn-b!
        activeDynamicEndpoint = "https://dyn-b.cognitiveservices.azure.com";
        TerraKvWarmupOutcome switchedVisual = await dynTerra.PrewarmVisualKvCacheAsync(
            new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 },
            instructions: null,
            ct: CancellationToken.None);
        _ = await dynTerra.StreamTurnAsync(new ModelTurnRequest("sys", "turn2", []), _ => { }, CancellationToken.None);
        bool dynamicChainIsolated =
            switchedVisual == TerraKvWarmupOutcome.SkippedDisabled &&
            Volatile.Read(ref dynVisualWarmups) == 0 &&
            dynBodies.Count == 2 &&
            !dynBodies[1].Contains("resp_on_a", StringComparison.Ordinal);

        // R4 P2 #1/#2:
        //  (a) Visual KV warmup dedup/cooldown is scoped by target resource: warming identical frame on A (no prior formal turn)
        //      then switching dynamically to B warms B freshly instead of hitting A's cooldown cache!
        //  (b) Speculative turn freezes TargetUri at serialization time so flipping env A->B mid-flight still posts to A!
        string dyn2Ep = "https://vis-a.cognitiveservices.azure.com";
        var dyn2Conn = new AzureConnection(_ => ValueTask.FromResult("dyn2-token"),
            k => k == SkydiveEnvConfig.AzureEndpointEnvVar ? dyn2Ep : null);
        var dyn2WarmupHosts = new List<string>();
        var specUriObserved = new TaskCompletionSource<Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var dyn2Terra = new TerraResponsesClient(
            dyn2Conn,
            streamExecutorOverride: (req, _) =>
            {
                specUriObserved.TrySetResult(req.RequestUri);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"done\\n\"}\n\n" +
                        "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"spec_a\",\"status\":\"completed\"}}\n\n",
                        System.Text.Encoding.UTF8,
                        "text/event-stream")
                });
            },
            kvWarmupExecutorOverride: (req, _) =>
            {
                dyn2WarmupHosts.Add(req.RequestUri!.Host);
                return Task.FromResult(("{\"id\":\"vw2\",\"usage\":{\"input_tokens\":10,\"output_tokens\":1}}", 200));
            },
            telemetry: NullTelemetrySink.Instance);
        byte[] sameJpeg = [0xFF, 0xD8, 0x01, 0x02, 0xFF, 0xD9];
        TerraKvWarmupOutcome warmA = await dyn2Terra.PrewarmVisualKvCacheAsync(sameJpeg, frameHash: "same-hash", ct: CancellationToken.None);
        dyn2Ep = "https://vis-b.cognitiveservices.azure.com";
        TerraKvWarmupOutcome warmB = await dyn2Terra.PrewarmVisualKvCacheAsync(sameJpeg, frameHash: "same-hash", ct: CancellationToken.None);
        bool visualKeyScopedByResource =
            warmA == TerraKvWarmupOutcome.Warmed &&
            warmB == TerraKvWarmupOutcome.Warmed &&
            dyn2WarmupHosts.SequenceEqual(["vis-a.openai.azure.com", "vis-b.openai.azure.com"]);

        // Start speculative on vis-b, immediately flip dyn2Ep to vis-c -> speculative MUST still hit vis-b!
        Guid? specId = await dyn2Terra.StartSpeculativeResponseAsync(new ModelTurnRequest("sys", "go", []), utteranceId: "u_spec", attempt: null, ct: CancellationToken.None);
        dyn2Ep = "https://vis-c.cognitiveservices.azure.com";
        Uri? actualSpecUri = await specUriObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        bool specFrozenToStartUri = specId.HasValue && actualSpecUri?.Host == "vis-b.openai.azure.com";

        // Non-Azure proxy base URL preserves api-key on canonical /openai/v1/responses while blocking sibling path /team-b!
        var proxyConn = new AzureConnection(
            _ => ValueTask.FromResult("proxy-entra-token"),
            k => k switch
            {
                SkydiveEnvConfig.AzureEndpointEnvVar => "https://proxy.example.com/team-a",
                SkydiveEnvConfig.AzureApiKeyEnvVar => "proxy-team-a-key",
                _ => null
            });
        var proxyValidHeaders = await proxyConn.GetWebSocketAuthHeadersForTargetAsync(proxyConn.ResponsesUri, CancellationToken.None);
        var proxyCrossPathHeaders = await proxyConn.GetWebSocketAuthHeadersForTargetAsync(
            new Uri("https://proxy.example.com/team-b/openai/v1/responses"), CancellationToken.None);
        bool proxyPathGuardOk =
            proxyValidHeaders.TryGetValue("api-key", out var paKey) && paKey == "proxy-team-a-key" &&
            !proxyCrossPathHeaders.ContainsKey("api-key") &&
            proxyCrossPathHeaders.TryGetValue("Authorization", out var pbAuth) && pbAuth == "Bearer proxy-entra-token";

        // 7. R1 P2 #5 & #6: Case-insensitive Windows env var keys + dynamic CreateReader updates for both tracked and model keys!
        string dynTmp = Path.Combine(Path.GetTempPath(), $"skydive-v168-dyn-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dynTmp);
        bool caseInsensitiveAndDynamicOk;
        try
        {
            string dynEnv = Path.Combine(dynTmp, ".env");
            File.WriteAllText(dynEnv,
                "azure_openai_endpoint=https://res-a.cognitiveservices.azure.com\n" +
                "azure_openai_api_key=key-a\n" +
                "skydive_terra_model=file-model\n");

            var ciSnap = SkydiveEnvConfig.LoadSnapshot(
                searchPaths: [dynEnv],
                processEnvValues: new Dictionary<string, string>
                {
                    ["AZURE_OPENAI_ENDPOINT"] = "https://res-b.openai.azure.com"
                });
            bool ciCleared =
                ciSnap.GetValue("AZURE_OPENAI_ENDPOINT") == "https://res-b.openai.azure.com" &&
                ciSnap.GetValue("AZURE_OPENAI_API_KEY") is null &&
                ciSnap.ClearedInheritedKeys.Contains("AZURE_OPENAI_API_KEY", StringComparer.OrdinalIgnoreCase);

            string? dynModel = "model-v1";
            string? dynEndpoint = null;
            var dynReader = SkydiveEnvConfig.CreateReader([dynEnv], k =>
                string.Equals(k, SkydiveEnvConfig.TerraModelEnvVar, StringComparison.OrdinalIgnoreCase) ? dynModel :
                string.Equals(k, SkydiveEnvConfig.AzureEndpointEnvVar, StringComparison.OrdinalIgnoreCase) ? dynEndpoint : null);
            bool beforeMut = SkydiveEnvConfig.ResolveTerraModel(dynReader) == "model-v1" &&
                             SkydiveEnvConfig.ResolveAzureApiKey(dynReader) == "key-a";
            dynModel = "model-v2";
            dynEndpoint = "https://res-c.openai.azure.com";
            bool afterMut = SkydiveEnvConfig.ResolveTerraModel(dynReader) == "model-v2" &&
                            SkydiveEnvConfig.ResolveAzureApiKey(dynReader) is null;
            caseInsensitiveAndDynamicOk = ciCleared && beforeMut && afterMut;
        }
        finally
        {
            try { Directory.Delete(dynTmp, recursive: true); } catch { }
        }

        check(instanceUrisOk && primaryGotKey && otherGotEntra && sttNoSplice && dualRailNoSplice &&
              terraUsesInstanceUriAndModel && prewarmMatchedOwnConnection && crossResVisualSkipped &&
              dynamicChainIsolated && visualKeyScopedByResource && specFrozenToStartUri &&
              proxyPathGuardOk && caseInsensitiveAndDynamicOk,
            $"v1.68 #179: AzureConnection instance URIs/model, prewarm isolation, non-cancelling cross-res visual skip, dynamic chain/key/spec isolation, proxy base URL auth, case-insensitivity, and dynamic CreateReader pass (uris={instanceUrisOk}, priKey={primaryGotKey}, othEntra={otherGotEntra}, stt={sttNoSplice}, dual={dualRailNoSplice}, terra={terraUsesInstanceUriAndModel}, prewarm={prewarmMatchedOwnConnection}, xVis={crossResVisualSkipped}, dynChain={dynamicChainIsolated}, visKey={visualKeyScopedByResource}, specFreeze={specFrozenToStartUri}, proxy={proxyPathGuardOk}, ciDyn={caseInsensitiveAndDynamicOk})");
    }
}
