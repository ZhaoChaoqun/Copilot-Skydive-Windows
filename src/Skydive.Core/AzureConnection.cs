using System.Net.Http.Headers;
using System.Text;

namespace Skydive.Core;

public sealed class AzureConnection(
    Func<CancellationToken, ValueTask<string>> acquireToken,
    Func<string, string?>? envReader = null,
    Action<string>? onAuthRejected = null)
{
    public const string DefaultResource = "your-resource";
    public const string DefaultChatModel = "gpt-4.1";
    public const string DefaultSpeechModel = "azure-streaming-asr";

    private const string ResponsesPathSuffix = "/openai/v1/responses";
    private const string OpenAiV1Suffix = "/openai/v1";
    private const string VoiceLiveRealtimePath = "/voice-live/realtime";

    public static string Resource => ResolveResource();
    public static string ChatModel => SkydiveEnvConfig.ResolveTerraModel();
    public static string SpeechModel => SkydiveEnvConfig.ResolveTranscriptionModel();
    public static Uri Responses => ResolveResponsesUri();
    public static Uri VoiceLive => ResolveVoiceLiveUri();

    /// <summary>Instance-bound primary Responses API URI resolved from this connection's <c>envReader</c>.</summary>
    internal Uri ResponsesUri => ResolveResponsesUri(envReader);
    /// <summary>Instance-bound Voice Live WebSocket URI resolved from this connection's <c>envReader</c>.</summary>
    internal Uri VoiceLiveUri => ResolveVoiceLiveUri(envReader);
    /// <summary>Instance-bound chat model resolved from this connection's <c>envReader</c>.</summary>
    internal string EffectiveChatModel => SkydiveEnvConfig.ResolveTerraModel(envReader);
    /// <summary>Instance-bound speech transcription model resolved from this connection's <c>envReader</c>.</summary>
    internal string EffectiveSpeechModel => SkydiveEnvConfig.ResolveTranscriptionModel(envReader);

    internal const string AccessDenied = "当前微软账号无法访问此 Azure AI 服务。请用有资源权限的工作账号重新登录，或联系管理员授予 Cognitive Services OpenAI User 与 Cognitive Services User 权限。";

    /// <summary>
    /// Extracts the Bearer token from an outgoing HTTP request (returns <see langword="null"/> for API-key auth).
    /// </summary>
    internal static string? TryExtractBearerToken(HttpRequestMessage? request) =>
        request?.Headers.Authorization is { Scheme: var scheme, Parameter: { Length: > 0 } token } &&
        string.Equals(scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            ? token
            : null;

    /// <summary>
    /// Extracts the Bearer token from WebSocket/HTTP auth headers (returns <see langword="null"/> for API-key auth).
    /// </summary>
    internal static string? TryExtractBearerToken(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null || !headers.TryGetValue("Authorization", out string? raw) || string.IsNullOrWhiteSpace(raw))
            return null;
        return AuthenticationHeaderValue.TryParse(raw, out var parsed) &&
               string.Equals(parsed.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrEmpty(parsed.Parameter)
            ? parsed.Parameter
            : null;
    }

    /// <summary>
    /// Invalidates the exact rejected Entra ID Bearer token after an upstream HTTP 401/403 so subsequent requests
    /// acquire a genuinely fresh token (picking up newly granted RBAC roles without restarting the app).
    /// No-ops when <paramref name="rejectedBearerToken"/> is null/empty (e.g. API-key auth).
    /// </summary>
    internal void NotifyAuthRejected(string? rejectedBearerToken)
    {
        if (!string.IsNullOrEmpty(rejectedBearerToken))
            onAuthRejected?.Invoke(rejectedBearerToken);
    }

    /// <summary>
    /// Extracts the Azure resource host prefix from <c>AZURE_OPENAI_ENDPOINT</c>
    /// (e.g. <c>https://my-skydive-resource.cognitiveservices.azure.com</c> -&gt; <c>my-skydive-resource</c>),
    /// falling back to <see cref="DefaultResource"/> when unset or invalid.
    /// </summary>
    public static string ResolveResource(Func<string, string?>? reader = null)
    {
        string? raw = SkydiveEnvConfig.ResolveAzureEndpoint(reader);
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultResource;

        string candidate = raw.Contains("://", StringComparison.Ordinal) ? raw : "https://" + raw;
        if (Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            string host = uri.Host.Trim();
            int dot = host.IndexOf('.');
            string prefix = dot > 0 ? host[..dot] : host;
            if (!string.IsNullOrWhiteSpace(prefix))
                return prefix;
        }

        return DefaultResource;
    }

    /// <summary>
    /// Resolves the Azure OpenAI Responses API URI from <c>AZURE_OPENAI_ENDPOINT</c>
    /// (normalizing <c>.cognitiveservices.azure.com</c> -&gt; <c>.openai.azure.com</c> and appending
    /// <c>/openai/v1/responses</c> without double-appending), falling back to <see cref="DefaultResource"/>.
    /// </summary>
    public static Uri ResolveResponsesUri(Func<string, string?>? reader = null)
    {
        string? raw = SkydiveEnvConfig.ResolveAzureEndpoint(reader);
        if (string.IsNullOrWhiteSpace(raw))
            return new Uri($"https://{DefaultResource}.openai.azure.com{ResponsesPathSuffix}");

        return NormalizeResponsesEndpoint(raw);
    }

    public static Uri NormalizeResponsesEndpoint(string rawEndpoint)
    {
        if (string.IsNullOrWhiteSpace(rawEndpoint))
            return new Uri($"https://{DefaultResource}.openai.azure.com{ResponsesPathSuffix}");

        string trimmed = rawEndpoint.Trim();
        string withScheme = trimmed.Contains("://", StringComparison.Ordinal) ? trimmed : "https://" + trimmed;
        if (!Uri.TryCreate(withScheme, UriKind.Absolute, out Uri? parsed) || string.IsNullOrWhiteSpace(parsed.Host))
            return new Uri($"https://{DefaultResource}.openai.azure.com{ResponsesPathSuffix}");

        var builder = new UriBuilder(parsed);
        if (string.IsNullOrWhiteSpace(builder.Scheme))
            builder.Scheme = "https";

        const string cogSuffix = ".cognitiveservices.azure.com";
        if (builder.Host.EndsWith(cogSuffix, StringComparison.OrdinalIgnoreCase))
        {
            string prefix = builder.Host[..^cogSuffix.Length];
            builder.Host = prefix + ".openai.azure.com";
        }

        // Preserve default HTTPS port omission so AbsoluteUri stays canonical without `:443`.
        if ((string.Equals(builder.Scheme, "https", StringComparison.OrdinalIgnoreCase) && builder.Port == 443) ||
            (string.Equals(builder.Scheme, "http", StringComparison.OrdinalIgnoreCase) && builder.Port == 80))
        {
            builder.Port = -1;
        }

        string path = builder.Path ?? string.Empty;
        while (path.Length > 1 && path.EndsWith('/'))
            path = path[..^1];

        string lowerPath = path.ToLowerInvariant();
        if (path.Length == 0 || path == "/")
            builder.Path = ResponsesPathSuffix;
        else if (lowerPath.EndsWith(ResponsesPathSuffix, StringComparison.Ordinal) ||
                 lowerPath.EndsWith("/responses", StringComparison.Ordinal))
            builder.Path = path;
        else if (lowerPath.EndsWith(OpenAiV1Suffix, StringComparison.Ordinal))
            builder.Path = path + "/responses";
        else
            builder.Path = path + ResponsesPathSuffix;

        return builder.Uri;
    }

    /// <summary>
    /// Resolves the Azure Voice Live WebSocket URI from <c>SKYDIVE_TRANSCRIPTION_URL</c> or
    /// <c>AZURE_OPENAI_ENDPOINT</c> (normalizing <c>https://</c> -&gt; <c>wss://</c>,
    /// <c>.openai.azure.com</c> / <c>.services.ai.azure.com</c> -&gt; <c>.cognitiveservices.azure.com</c>,
    /// and path <c>/voice-live/realtime?api-version=v1&amp;intent=transcription</c>),
    /// falling back to <see cref="DefaultResource"/>.
    /// </summary>
    public static Uri ResolveVoiceLiveUri(Func<string, string?>? reader = null)
    {
        string? customUrl = SkydiveEnvConfig.ResolveTranscriptionUrl(reader);
        if (!string.IsNullOrWhiteSpace(customUrl))
            return NormalizeVoiceLiveEndpoint(customUrl, preserveCustomPath: true);

        string? rawEndpoint = SkydiveEnvConfig.ResolveAzureEndpoint(reader);
        if (!string.IsNullOrWhiteSpace(rawEndpoint))
            return NormalizeVoiceLiveEndpoint(rawEndpoint, preserveCustomPath: false);

        return new Uri($"wss://{DefaultResource}.cognitiveservices.azure.com{VoiceLiveRealtimePath}?api-version=v1&intent=transcription");
    }

    public static Uri NormalizeVoiceLiveEndpoint(string rawEndpoint, bool preserveCustomPath = false)
    {
        if (string.IsNullOrWhiteSpace(rawEndpoint))
            return new Uri($"wss://{DefaultResource}.cognitiveservices.azure.com{VoiceLiveRealtimePath}?api-version=v1&intent=transcription");

        string trimmed = rawEndpoint.Trim();
        string withScheme = trimmed.Contains("://", StringComparison.Ordinal) ? trimmed : "wss://" + trimmed;
        if (!Uri.TryCreate(withScheme, UriKind.Absolute, out Uri? parsed) || string.IsNullOrWhiteSpace(parsed.Host))
            return new Uri($"wss://{DefaultResource}.cognitiveservices.azure.com{VoiceLiveRealtimePath}?api-version=v1&intent=transcription");

        var builder = new UriBuilder(parsed);
        if (string.Equals(builder.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            builder.Scheme = "wss";
        else if (string.Equals(builder.Scheme, "http", StringComparison.OrdinalIgnoreCase))
            builder.Scheme = "ws";
        else if (!string.Equals(builder.Scheme, "wss", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(builder.Scheme, "ws", StringComparison.OrdinalIgnoreCase))
            builder.Scheme = "wss";

        const string openAiSuffix = ".openai.azure.com";
        const string aiServicesSuffix = ".services.ai.azure.com";
        if (builder.Host.EndsWith(openAiSuffix, StringComparison.OrdinalIgnoreCase))
            builder.Host = builder.Host[..^openAiSuffix.Length] + ".cognitiveservices.azure.com";
        else if (builder.Host.EndsWith(aiServicesSuffix, StringComparison.OrdinalIgnoreCase))
            builder.Host = builder.Host[..^aiServicesSuffix.Length] + ".cognitiveservices.azure.com";

        if ((string.Equals(builder.Scheme, "wss", StringComparison.OrdinalIgnoreCase) && builder.Port == 443) ||
            (string.Equals(builder.Scheme, "ws", StringComparison.OrdinalIgnoreCase) && builder.Port == 80))
        {
            builder.Port = -1;
        }

        string path = builder.Path ?? string.Empty;
        while (path.Length > 1 && path.EndsWith('/'))
            path = path[..^1];
        if (!preserveCustomPath || path.Length == 0 || path == "/")
            builder.Path = VoiceLiveRealtimePath;
        else
            builder.Path = path;

        // Ensure api-version=v1 & intent=transcription while stripping any model= query param
        // (model belongs exclusively in session.update). When deriving from AZURE_OPENAI_ENDPOINT
        // (preserveCustomPath == false), discard Responses-specific query params (e.g. api-version=2025-...)
        // so Voice Live always receives canonical api-version=v1&intent=transcription.
        var queryPairs = new List<(string Key, string Value)>();
        bool hasApiVersion = false;
        bool hasIntent = false;
        string existingQuery = preserveCustomPath ? (builder.Query ?? string.Empty).TrimStart('?') : string.Empty;
        if (existingQuery.Length > 0)
        {
            foreach (string part in existingQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                string k = eq >= 0 ? part[..eq] : part;
                string v = eq >= 0 ? part[(eq + 1)..] : string.Empty;
                if (k.Equals("model", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (k.Equals("api-version", StringComparison.OrdinalIgnoreCase))
                    hasApiVersion = true;
                else if (k.Equals("intent", StringComparison.OrdinalIgnoreCase))
                    hasIntent = true;
                queryPairs.Add((k, v));
            }
        }
        if (!hasApiVersion)
            queryPairs.Insert(0, ("api-version", "v1"));
        if (!hasIntent)
            queryPairs.Add(("intent", "transcription"));

        var qb = new StringBuilder();
        for (int i = 0; i < queryPairs.Count; i++)
        {
            if (i > 0) qb.Append('&');
            qb.Append(queryPairs[i].Key);
            if (!string.IsNullOrEmpty(queryPairs[i].Value))
                qb.Append('=').Append(queryPairs[i].Value);
        }
        builder.Query = qb.ToString();

        return builder.Uri;
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    private static bool MatchesConfiguredEndpoint(Uri? targetUri, string? configuredEndpointRaw, Uri resolvedCanonicalUri)
    {
        if (targetUri is null)
            return true;
        if (!string.IsNullOrWhiteSpace(configuredEndpointRaw))
        {
            if (SkydiveEnvConfig.NormalizeEndpointComparisonKey(configuredEndpointRaw) is null)
                return false;
            // Compare normalized target URI against the canonical resolved URI so non-Azure proxy base URLs
            // (which append /openai/v1/responses or /voice-live/realtime) match while cross-host/cross-path targets fail closed.
            return SkydiveEnvConfig.AreSameNormalizedResource(targetUri.AbsoluteUri, resolvedCanonicalUri.AbsoluteUri);
        }
        return string.Equals(targetUri.Host, resolvedCanonicalUri.Host, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Applies authentication to an outgoing HTTP request: uses optional <c>AZURE_OPENAI_API_KEY</c> (<c>api-key</c> header)
    /// strictly when <paramref name="request"/> targets the configured primary resource (anti-splicing),
    /// otherwise acquires an Entra ID Bearer token.
    /// </summary>
    internal async ValueTask ApplyAuthAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? apiKey = SkydiveEnvConfig.ResolveAzureApiKey(envReader);
        if (!string.IsNullOrWhiteSpace(apiKey) &&
            MatchesConfiguredEndpoint(request.RequestUri, SkydiveEnvConfig.ResolveAzureEndpoint(envReader), ResponsesUri))
        {
            request.Headers.Remove("api-key");
            request.Headers.TryAddWithoutValidation("api-key", apiKey);
            return;
        }
        request.Headers.Authorization = await AuthorizeAsync(cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves WebSocket / HTTP handshake auth headers: uses optional <c>AZURE_OPENAI_API_KEY</c> (<c>api-key</c>) when set,
    /// otherwise acquires an Entra ID Bearer <c>Authorization</c> header.
    /// </summary>
    internal async ValueTask<IReadOnlyDictionary<string, string>> GetWebSocketAuthHeadersAsync(CancellationToken cancellation) =>
        await GetWebSocketAuthHeadersForTargetAsync(null, cancellation, forTranscription: false).ConfigureAwait(false);

    internal async ValueTask<IReadOnlyDictionary<string, string>> GetWebSocketAuthHeadersAsync(
        CancellationToken cancellation,
        bool forTranscription) =>
        await GetWebSocketAuthHeadersForTargetAsync(null, cancellation, forTranscription).ConfigureAwait(false);

    /// <summary>
    /// Target-URI-verified WebSocket / HTTP auth header resolution (macOS PR #179 anti-splicing):
    /// never splices <c>SKYDIVE_TRANSCRIPTION_API_KEY</c> or <c>AZURE_OPENAI_API_KEY</c> onto a target URI
    /// belonging to a different normalized Azure resource, falling back to Entra ID Bearer auth instead.
    /// </summary>
    internal async ValueTask<IReadOnlyDictionary<string, string>> GetWebSocketAuthHeadersForTargetAsync(
        Uri? targetUri,
        CancellationToken cancellation,
        bool forTranscription = false)
    {
        string? apiKey = null;
        if (forTranscription)
        {
            string? dedicatedSttKey = envReader is not null
                ? envReader(SkydiveEnvConfig.TranscriptionApiKeyEnvVar)?.Trim()
                : SkydiveEnvConfig.GetValue(SkydiveEnvConfig.TranscriptionApiKeyEnvVar)?.Trim();
            string? explicitSttUrl = SkydiveEnvConfig.ResolveTranscriptionUrl(envReader);
            string? primaryEndpoint = SkydiveEnvConfig.ResolveAzureEndpoint(envReader);

            if (!string.IsNullOrWhiteSpace(dedicatedSttKey))
            {
                string? effectiveSttSource = !string.IsNullOrWhiteSpace(explicitSttUrl) ? explicitSttUrl : primaryEndpoint;
                if (MatchesConfiguredEndpoint(targetUri, effectiveSttSource, VoiceLiveUri))
                    apiKey = dedicatedSttKey;
            }
            else
            {
                string? primaryKey = SkydiveEnvConfig.ResolveAzureApiKey(envReader);
                if (!string.IsNullOrWhiteSpace(primaryKey) &&
                    MatchesConfiguredEndpoint(targetUri, primaryEndpoint, VoiceLiveUri) &&
                    (string.IsNullOrWhiteSpace(explicitSttUrl) ||
                     SkydiveEnvConfig.AreSameNormalizedResource(explicitSttUrl, primaryEndpoint)))
                {
                    apiKey = primaryKey;
                }
            }
        }
        else
        {
            string? primaryKey = SkydiveEnvConfig.ResolveAzureApiKey(envReader);
            if (!string.IsNullOrWhiteSpace(primaryKey) &&
                MatchesConfiguredEndpoint(targetUri, SkydiveEnvConfig.ResolveAzureEndpoint(envReader), ResponsesUri))
            {
                apiKey = primaryKey;
            }
        }

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["api-key"] = apiKey
            };
        }

        var auth = await AuthorizeAsync(cancellation).ConfigureAwait(false);
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = auth.ToString()
        };
    }

    internal async ValueTask<AuthenticationHeaderValue> AuthorizeAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var login = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        login.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var token = await acquireToken(login.Token).ConfigureAwait(false);
            login.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(token) || token.Any(c => c is < '!' or > '~'))
                throw new AssistantException("没有取得有效的 Entra 登录凭据，未发送数据。");
            return new AuthenticationHeaderValue("Bearer", token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new AssistantException("登录已取消或超时，未发送数据。");
        }
    }
}
