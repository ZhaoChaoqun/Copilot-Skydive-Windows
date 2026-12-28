using System.IO;
using Azure.Core;
using Azure.Identity;
using Skydive.Core;

namespace Skydive.Windows;

internal static class AzureCliSignIn
{
    private const string TokenCacheName = "CopilotSkydiveEntraTokenCache";
    private static readonly TokenRequestContext Scope = new(["https://ai.azure.com/.default"]);
    private static readonly SemaphoreSlim TokenGate = new(1, 1);

    private static readonly object CacheSync = new();
    private static AccessToken? _cachedToken;
    private static InteractiveBrowserCredential? _browserCredential;
    private static AzureCliCredential? _cliCredential;
    private static bool _preferBrowserCredential;

    private static string AuthRecordPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CopilotSkydive",
        "entra-auth-record.json");

    public static void ClearCachedToken()
    {
        lock (CacheSync)
        {
            _cachedToken = null;
            _cliCredential = null;
        }
    }

    public static AzureConnection Connect()
    {
        return new AzureConnection(async cancellation =>
        {
            lock (CacheSync)
            {
                if (_cachedToken is { } fast && fast.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
                    return fast.Token;
            }

            await TokenGate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                lock (CacheSync)
                {
                    if (_cachedToken is { } hit && hit.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
                        return hit.Token;
                }

                string? tenantId = SkydiveEnvConfig.ResolveAzureTenantId();
                AuthenticationRecord? savedRecord = TryLoadAuthRecord(tenantId);

                // 1. If the user has not explicitly switched to browser sign-in and has no saved browser record yet,
                //    try existing local `az login` silently first so developers with Azure CLI get zero browser popups.
                if (!_preferBrowserCredential && savedRecord is null && TryEnsureCli())
                {
                    try
                    {
                        AzureCliCredential cliCred;
                        lock (CacheSync)
                        {
                            if (_cliCredential is null)
                            {
                                var cliOpts = new AzureCliCredentialOptions { ProcessTimeout = TimeSpan.FromSeconds(15) };
                                if (!string.IsNullOrWhiteSpace(tenantId))
                                    cliOpts.TenantId = tenantId;
                                _cliCredential = new AzureCliCredential(cliOpts);
                            }
                            cliCred = _cliCredential;
                        }
                        var cliAccess = await cliCred.GetTokenAsync(Scope, cancellation).ConfigureAwait(false);
                        lock (CacheSync)
                            _cachedToken = cliAccess;
                        return cliAccess.Token;
                    }
                    catch (AuthenticationFailedException)
                    {
                        // Azure CLI not signed in, unavailable, or expired — fall through cleanly to native browser Entra sign-in.
                    }
                }

                // 2. Built-in Microsoft Entra ID interactive browser sign-in with Windows DPAPI persistent token cache
                //    (works with ZERO Azure CLI installation; reuses persisted AuthenticationRecord silently across restarts).
                var browserCred = GetOrCreateBrowserCredential(tenantId, savedRecord);
                if (savedRecord is null)
                {
                    AuthenticationRecord record = await browserCred.AuthenticateAsync(Scope, cancellation).ConfigureAwait(false);
                    TrySaveAuthRecord(record);
                    _browserCredential = CreateBrowserCredential(tenantId, record);
                    browserCred = _browserCredential;
                }

                var access = await browserCred.GetTokenAsync(Scope, cancellation).ConfigureAwait(false);
                lock (CacheSync)
                    _cachedToken = access;
                _preferBrowserCredential = true;
                return access.Token;
            }
            catch (AuthenticationFailedException ex)
            {
                ClearCachedToken();
                cancellation.ThrowIfCancellationRequested();
                throw new AssistantException($"微软 Entra ID 登录失败：{ex.Message} 请在托盘菜单或完整面板点“重新登录”重试。");
            }
            finally
            {
                TokenGate.Release();
            }
        }, onAuthRejected: ClearCachedToken);
    }

    /// <summary>
    /// Explicitly opens the user's default browser for Microsoft Entra ID sign-in (no Azure CLI required),
    /// persists the refreshed <see cref="AuthenticationRecord"/> and DPAPI MSAL token cache, and verifies access.
    /// </summary>
    public static async Task LoginAsync(CancellationToken cancellation)
    {
        await TokenGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ClearCachedToken();
            _browserCredential = null;
            TryDeleteAuthRecord();

            string? tenantId = SkydiveEnvConfig.ResolveAzureTenantId();
            var freshCred = CreateBrowserCredential(tenantId, savedRecord: null);
            AuthenticationRecord record = await freshCred.AuthenticateAsync(Scope, cancellation).ConfigureAwait(false);
            TrySaveAuthRecord(record);

            var persistedCred = CreateBrowserCredential(tenantId, record);
            AccessToken access = await persistedCred.GetTokenAsync(Scope, cancellation).ConfigureAwait(false);
            _browserCredential = persistedCred;
            lock (CacheSync)
                _cachedToken = access;
            _preferBrowserCredential = true;
        }
        catch (AuthenticationFailedException ex)
        {
            ClearCachedToken();
            cancellation.ThrowIfCancellationRequested();
            throw new AssistantException($"微软账号登录未完成：{ex.Message}");
        }
        finally
        {
            TokenGate.Release();
        }
    }

    private static InteractiveBrowserCredential GetOrCreateBrowserCredential(
        string? tenantId,
        AuthenticationRecord? savedRecord)
    {
        if (_browserCredential is not null)
            return _browserCredential;

        _browserCredential = CreateBrowserCredential(tenantId, savedRecord);
        return _browserCredential;
    }

    private static InteractiveBrowserCredential CreateBrowserCredential(
        string? tenantId,
        AuthenticationRecord? savedRecord)
    {
        var options = new InteractiveBrowserCredentialOptions
        {
            TokenCachePersistenceOptions = new TokenCachePersistenceOptions
            {
                Name = TokenCacheName
            },
            AuthenticationRecord = savedRecord,
            DisableAutomaticAuthentication = false
        };
        if (!string.IsNullOrWhiteSpace(tenantId))
            options.TenantId = tenantId;

        return new InteractiveBrowserCredential(options);
    }

    private static AuthenticationRecord? TryLoadAuthRecord(string? expectedTenantId)
    {
        try
        {
            string path = AuthRecordPath;
            if (!File.Exists(path))
                return null;
            using var stream = File.OpenRead(path);
            AuthenticationRecord record = AuthenticationRecord.Deserialize(stream);
            if (!string.IsNullOrWhiteSpace(expectedTenantId) &&
                !string.Equals(record.TenantId, expectedTenantId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return record;
        }
        catch
        {
            return null;
        }
    }

    private static void TrySaveAuthRecord(AuthenticationRecord record)
    {
        try
        {
            string path = AuthRecordPath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            using (var stream = File.Create(tmp))
                record.Serialize(stream);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Non-fatal: MSAL token cache still works for the current session.
        }
    }

    private static void TryDeleteAuthRecord()
    {
        try
        {
            string path = AuthRecordPath;
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore cleanup failures.
        }
    }

    private static bool TryEnsureCli()
    {
        // Explorer may still have the PATH from before the user's CLI installation.
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        static bool HasCli(string directory) => Path.IsPathFullyQualified(directory) &&
            (File.Exists(Path.Combine(directory, "az.cmd")) || File.Exists(Path.Combine(directory, "az.exe")));
        if (path.Split(Path.PathSeparator).Any(HasCli))
            return true;

        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "AzureCLI", "bin");
        if (!HasCli(local))
            return false;

        Environment.SetEnvironmentVariable("PATH", path + Path.PathSeparator + local);
        return true;
    }
}
