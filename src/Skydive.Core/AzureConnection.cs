using System.Net.Http.Headers;

namespace Skydive.Core;

public sealed class AzureConnection(Func<CancellationToken, ValueTask<string>> acquireToken)
{
    public const string Resource = "voice-live-tip-resource";
    public const string ChatModel = "gpt-6.1-terra";
    public const string SpeechModel = "mai-transcribe-2-streaming";
    internal static readonly Uri Responses = new($"https://{Resource}.openai.azure.com/openai/v1/responses");
    internal static readonly Uri VoiceLive = new(
        $"wss://{Resource}.cognitiveservices.azure.com/voice-live/realtime?api-version=v1&intent=transcription");
    internal const string AccessDenied = "当前 Azure CLI 账号无法访问此服务，请用有资源权限的工作账号重新登录。";

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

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
