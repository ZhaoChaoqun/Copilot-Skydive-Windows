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

    public static AzureConnection Connect()
    {
        EnsureCli();
        var credential = new AzureCliCredential(new AzureCliCredentialOptions { ProcessTimeout = TimeSpan.FromSeconds(30) });
        return new AzureConnection(async cancellation =>
        {
            try
            {
                var access = await credential.GetTokenAsync(Scope, cancellation).ConfigureAwait(false);
                return access.Token;
            }
            catch (AuthenticationFailedException)
            {
                cancellation.ThrowIfCancellationRequested();
                throw new AssistantException("Azure CLI 未能取得登录凭据。请点“登录 Azure CLI”，登录后重试。");
            }
        });
    }

    public static async Task LoginAsync(CancellationToken cancellation)
    {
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
