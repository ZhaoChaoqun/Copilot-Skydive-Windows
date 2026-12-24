using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Azure.Core;
using Azure.Identity;
using Skydive.Core;

namespace Skydive.Windows;

internal static class AzureCliSignIn
{
    private static readonly TokenRequestContext Scope = new(["https://ai.azure.com/.default"]);
    private static readonly SemaphoreSlim TokenGate = new(1, 1);
    private static AccessToken? _cachedToken;

    public static void ClearCachedToken()
    {
        _cachedToken = null;
    }

    public static AzureConnection Connect()
    {
        AzureCliCredential? credential = null;
        return new AzureConnection(async cancellation =>
        {
            if (_cachedToken is { } fast && fast.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
                return fast.Token;

            await TokenGate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                if (_cachedToken is { } hit && hit.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
                    return hit.Token;

                EnsureCli();
                credential ??= new AzureCliCredential(new AzureCliCredentialOptions { ProcessTimeout = TimeSpan.FromSeconds(30) });
                var access = await credential.GetTokenAsync(Scope, cancellation).ConfigureAwait(false);
                _cachedToken = access;
                return access.Token;
            }
            catch (AuthenticationFailedException)
            {
                _cachedToken = null;
                cancellation.ThrowIfCancellationRequested();
                throw new AssistantException("Azure CLI 未能取得登录凭据。请在完整面板点“重新登录”，登录后重试。");
            }
            finally
            {
                TokenGate.Release();
            }
        });
    }

    public static async Task LoginAsync(CancellationToken cancellation)
    {
        ClearCachedToken();
        EnsureCli();
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /c az login --only-show-errors --output none")
        {
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = false,
            Environment = { ["AZURE_CORE_LOGIN_EXPERIENCE_V2"] = "off" }
        };
        try
        {
            using var login = Process.Start(start) ?? throw new AssistantException("无法启动 Azure CLI。");
            try
            {
                await login.WaitForExitAsync(cancellation);
            }
            catch (OperationCanceledException)
            {
                if (!login.HasExited) login.Kill(entireProcessTree: true);
                throw;
            }
            if (login.ExitCode != 0)
                throw new AssistantException("Azure CLI 登录未完成。请重试或在终端运行 az login。");
        }
        catch (Win32Exception)
        {
            throw new AssistantException("无法控制 Azure CLI 登录窗口，请在终端运行 az login。");
        }
    }

    private static void EnsureCli()
    {
        // Explorer may still have the PATH from before the user's CLI installation.
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        static bool HasCli(string directory) => Path.IsPathFullyQualified(directory) &&
            (File.Exists(Path.Combine(directory, "az.cmd")) || File.Exists(Path.Combine(directory, "az.exe")));
        if (path.Split(Path.PathSeparator).Any(HasCli)) return;
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "AzureCLI", "bin");
        if (!HasCli(local)) throw new AssistantException("未找到 Azure CLI。请安装后重新打开助手。");
        Environment.SetEnvironmentVariable("PATH", path + Path.PathSeparator + local);
    }
}
