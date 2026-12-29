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
    private static CancellationTokenSource _backgroundAuthCts = new();
    private static AccessToken? _cachedToken;
    private static string? _lastIssuedToken;
    private static ulong _tokenGeneration;
    private static string? _rejectedBearerToken;
    private static bool _forceFreshAuthAfterRejection;
    private static DateTimeOffset _lastForcedRefreshUtc = DateTimeOffset.MinValue;
    private static InteractiveBrowserCredential? _browserCredential;
    private static AzureCliCredential? _cliCredential;
    private static bool _preferBrowserCredential;
    internal static Func<CancellationToken, Task<AccessToken>>? BackgroundAcquireOverrideForTesting { get; set; }
    internal static Func<CancellationToken, Task<AccessToken>>? InteractiveLoginOverrideForTesting { get; set; }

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
            _rejectedBearerToken = null;
            _forceFreshAuthAfterRejection = false;
            _tokenGeneration++;
        }
    }

    /// <summary>
    /// Invalidates ONLY when <paramref name="rejectedBearerToken"/> matches the latest issued Bearer token
    /// (preventing late 401/403 responses from an older T1 token from overwriting T2's rejection record or
    /// clobbering a newer token) and arms forced refresh so MSAL/CLI cannot replay the rejected JWT (v1.30 R2 P1).
    /// </summary>
    internal static void HandleAuthRejected(string? rejectedBearerToken)
    {
        if (string.IsNullOrEmpty(rejectedBearerToken))
            return;
        lock (CacheSync)
        {
            if (!string.Equals(_lastIssuedToken, rejectedBearerToken, StringComparison.Ordinal))
                return;
            // v1.30 R3 P1: Idempotent on duplicate 401/403 for the same already-rejected token so
            // concurrent failures during an in-flight refresh never bump _tokenGeneration or drop T2!
            if (_forceFreshAuthAfterRejection &&
                string.Equals(_rejectedBearerToken, rejectedBearerToken, StringComparison.Ordinal))
            {
                return;
            }
            _cachedToken = null;
            _cliCredential = null;
            _rejectedBearerToken = rejectedBearerToken;
            _forceFreshAuthAfterRejection = true;
            _tokenGeneration++;
        }
    }

    internal static (string? LastIssued, string? Rejected, bool ForceFresh, ulong Generation) InspectRejectionStateForTesting()
    {
        lock (CacheSync)
            return (_lastIssuedToken, _rejectedBearerToken, _forceFreshAuthAfterRejection, _tokenGeneration);
    }

    internal static void SeedIssuedTokenForTesting(string token)
    {
        lock (CacheSync)
        {
            _cachedToken = new AccessToken(token, DateTimeOffset.UtcNow.AddHours(1));
            _lastIssuedToken = token;
            _rejectedBearerToken = null;
            _forceFreshAuthAfterRejection = false;
            _tokenGeneration++;
        }
    }

    public static AzureConnection Connect() => Connect(cachedOnly: false);

    internal static AzureConnection Connect(bool cachedOnly)
    {
        return new AzureConnection(async cancellation =>
        {
            lock (CacheSync)
            {
                if (!_forceFreshAuthAfterRejection &&
                    _cachedToken is { } fast &&
                    fast.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
                {
                    return fast.Token;
                }
            }

            if (cachedOnly)
                throw new AssistantException("没有可用的已登录凭据。");

            CancellationToken bgToken;
            lock (CacheSync)
                bgToken = _backgroundAuthCts.Token;

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation, bgToken);
            CancellationToken effectiveCt = linkedCts.Token;

            bool entered = false;
            try
            {
                await TokenGate.WaitAsync(effectiveCt).ConfigureAwait(false);
                entered = true;

                for (int fetchAttempt = 0; fetchAttempt < 2; fetchAttempt++)
                {
                    string? rejectedTokenSnapshot;
                    bool forceFresh;
                    ulong genAtStart;
                    lock (CacheSync)
                    {
                        if (!_forceFreshAuthAfterRejection &&
                            _cachedToken is { } hit &&
                            hit.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
                        {
                            return hit.Token;
                        }
                        rejectedTokenSnapshot = _rejectedBearerToken;
                        forceFresh = _forceFreshAuthAfterRejection;
                        genAtStart = _tokenGeneration;
                    }

                    if (BackgroundAcquireOverrideForTesting is { } bgOverride)
                    {
                        AccessToken overridden = await bgOverride(effectiveCt).ConfigureAwait(false);
                        bool publishedOverride = false;
                        lock (CacheSync)
                        {
                            if (_tokenGeneration == genAtStart)
                            {
                                _cachedToken = overridden;
                                _lastIssuedToken = overridden.Token;
                                _rejectedBearerToken = null;
                                _forceFreshAuthAfterRejection = false;
                                _tokenGeneration++;
                                publishedOverride = true;
                            }
                        }
                        if (publishedOverride)
                            return overridden.Token;
                        continue;
                    }

                    string? tenantId = SkydiveEnvConfig.ResolveAzureTenantId();
                    AuthenticationRecord? savedRecord = TryLoadAuthRecord(tenantId);

                    // 1. If the user has not explicitly switched to browser sign-in, has no saved browser record yet,
                    //    AND we are NOT recovering from a 401/403 rejection (where Azure CLI could mint another token
                    //    for the same unauthorized account), try existing local `az login` silently first.
                    if (!forceFresh && !_preferBrowserCredential && savedRecord is null && TryEnsureCli())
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
                            var cliAccess = await cliCred.GetTokenAsync(Scope, effectiveCt).ConfigureAwait(false);
                            // Reject replaying the exact same CLI token that just failed with 401/403!
                            if (!forceFresh || !string.Equals(cliAccess.Token, rejectedTokenSnapshot, StringComparison.Ordinal))
                            {
                                bool published = false;
                                lock (CacheSync)
                                {
                                    if (_tokenGeneration == genAtStart)
                                    {
                                        _cachedToken = cliAccess;
                                        _lastIssuedToken = cliAccess.Token;
                                        _rejectedBearerToken = null;
                                        _forceFreshAuthAfterRejection = false;
                                        _tokenGeneration++;
                                        published = true;
                                    }
                                }
                                if (published)
                                    return cliAccess.Token;
                                continue; // Generation invalidated mid-fetch (e.g. ClearCachedToken) -> re-fetch cleanly!
                            }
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
                        AuthenticationRecord record = await browserCred.AuthenticateAsync(Scope, effectiveCt).ConfigureAwait(false);
                        TrySaveAuthRecord(record);
                        _browserCredential = CreateBrowserCredential(tenantId, record);
                        browserCred = _browserCredential;
                    }

                    var access = await browserCred.GetTokenAsync(Scope, effectiveCt).ConfigureAwait(false);

                    // v1.30 Round-1/2/3 P1 #2: If MSAL's persistent DPAPI cache returned the EXACT same unexpired JWT that
                    // upstream just rejected with 401/403, bypass the stale cache once (with a 30s anti-popup cooldown)
                    // by re-authenticating interactively with an uncached credential so newly granted RBAC claims take effect!
                    if (forceFresh &&
                        !string.IsNullOrEmpty(rejectedTokenSnapshot) &&
                        string.Equals(access.Token, rejectedTokenSnapshot, StringComparison.Ordinal))
                    {
                        DateTimeOffset now = DateTimeOffset.UtcNow;
                        bool canForceInteractive;
                        lock (CacheSync)
                            canForceInteractive = now - _lastForcedRefreshUtc >= TimeSpan.FromSeconds(30);

                        if (!canForceInteractive)
                        {
                            throw new AssistantException(
                                "当前缓存的微软账号令牌刚被 Azure 拒绝（401/403），请在托盘或悬浮球右键菜单点击“登录 / 切换微软账号”重新获取新令牌。");
                        }

                        lock (CacheSync)
                            _lastForcedRefreshUtc = now;

                        // Create a fresh credential without reusing the stale persistent access-token cache entry
                        var freshCred = CreateBrowserCredential(tenantId, savedRecord: null, usePersistentCache: false);
                        AuthenticationRecord refreshedRecord = await freshCred.AuthenticateAsync(Scope, effectiveCt).ConfigureAwait(false);
                        access = await freshCred.GetTokenAsync(Scope, effectiveCt).ConfigureAwait(false);
                        TrySaveAuthRecord(refreshedRecord);
                        _browserCredential = freshCred;
                    }

                    bool committed = false;
                    lock (CacheSync)
                    {
                        if (_tokenGeneration == genAtStart)
                        {
                            _cachedToken = access;
                            _lastIssuedToken = access.Token;
                            _rejectedBearerToken = null;
                            _forceFreshAuthAfterRejection = false;
                            _tokenGeneration++;
                            committed = true;
                        }
                    }
                    if (committed)
                    {
                        _preferBrowserCredential = true;
                        return access.Token;
                    }
                }

                throw new AssistantException("微软账号凭据状态在刷新期间发生变更，请重试或重新登录。");
            }
            catch (OperationCanceledException) when (bgToken.IsCancellationRequested && !cancellation.IsCancellationRequested)
            {
                throw new AssistantException("正在切换微软账号，请先完成浏览器登录。");
            }
            catch (AuthenticationFailedException ex)
            {
                ClearCachedToken();
                cancellation.ThrowIfCancellationRequested();
                throw new AssistantException($"微软 Entra ID 登录失败：{ex.Message} 请在托盘或悬浮球右键菜单点“登录 / 切换微软账号”重试。");
            }
            finally
            {
                if (entered)
                    TokenGate.Release();
            }
        }, onAuthRejected: HandleAuthRejected);
    }

    /// <summary>
    /// Explicitly opens the user's default browser for Microsoft Entra ID sign-in (no Azure CLI required),
    /// persists the refreshed <see cref="AuthenticationRecord"/> and DPAPI MSAL token cache, and verifies access.
    /// </summary>
    public static async Task LoginAsync(CancellationToken cancellation)
    {
        // Preempt any in-flight background token acquisition (e.g. Listening reconnect) holding TokenGate
        // so explicit interactive sign-in appears immediately without requiring the user to stop listening (Issue #2).
        CancellationTokenSource oldBg;
        lock (CacheSync)
        {
            oldBg = _backgroundAuthCts;
            _backgroundAuthCts = new CancellationTokenSource();
            _tokenGeneration++;
        }
        try { oldBg.Cancel(); } catch { }
        try { oldBg.Dispose(); } catch { }

        await TokenGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ClearCachedToken();
            _browserCredential = null;

            AccessToken access;
            if (InteractiveLoginOverrideForTesting is { } loginOverride)
            {
                access = await loginOverride(cancellation).ConfigureAwait(false);
            }
            else
            {
                TryDeleteAuthRecord();
                string? tenantId = SkydiveEnvConfig.ResolveAzureTenantId();
                var freshCred = CreateBrowserCredential(tenantId, savedRecord: null);
                AuthenticationRecord record = await freshCred.AuthenticateAsync(Scope, cancellation).ConfigureAwait(false);
                TrySaveAuthRecord(record);

                var persistedCred = CreateBrowserCredential(tenantId, record);
                access = await persistedCred.GetTokenAsync(Scope, cancellation).ConfigureAwait(false);
                _browserCredential = persistedCred;
            }
            lock (CacheSync)
            {
                _cachedToken = access;
                _lastIssuedToken = access.Token;
                _rejectedBearerToken = null;
                _forceFreshAuthAfterRejection = false;
                _tokenGeneration++;
            }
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
        AuthenticationRecord? savedRecord,
        bool usePersistentCache = true)
    {
        var options = new InteractiveBrowserCredentialOptions
        {
            AuthenticationRecord = savedRecord,
            DisableAutomaticAuthentication = false
        };
        if (usePersistentCache)
        {
            options.TokenCachePersistenceOptions = new TokenCachePersistenceOptions
            {
                Name = TokenCacheName
            };
        }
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
