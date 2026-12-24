using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Strictly opt-in Windows IPC bridge for automated QA audio-fixture injection and <c>ui_snapshot</c> RPC
/// (aligned with macOS PR #69 <c>QAAudioFixtureBridge</c> &amp; 3/3 Windows roundtable consensus).
/// Supports BOTH native Windows Named Pipes (<c>\\.\pipe\&lt;name&gt;</c> with <see cref="PipeOptions.CurrentUserOnly"/>)
/// and Windows 10/11 <c>AF_UNIX</c> sockets (with CurrentUser-only parent directory ACL and guaranteed unlink on exit).
/// </summary>
public sealed class QAAudioFixtureBridge : IDisposable
{
    private const int MaxConcurrentClients = 4;
    private const int MaxInFlightRequestsPerClient = 4;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly QAAudioFixtureConfiguration _config;
    private readonly QARpcDispatcher _dispatcher;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _clientSlots = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly object _gate = new();

    private Socket? _unixListener;
    private Task? _serverTask;
    private bool _started;
    private bool _disposed;

    public QAAudioFixtureBridge(QAAudioFixtureConfiguration config, IQARpcHostActions hostActions)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _dispatcher = new QARpcDispatcher(hostActions ?? throw new ArgumentNullException(nameof(hostActions)));
    }

    public QAAudioFixtureConfiguration Configuration => _config;
    public bool IsRunning { get { lock (_gate) return _started && !_disposed; } }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _started)
                return;
            _started = true;
            if (_config.IsNamedPipe)
            {
                _serverTask = Task.Run(() => RunNamedPipeServerLoopAsync(_cts.Token));
            }
            else
            {
                _unixListener = CreateBoundUnixSocket(_config.EndpointPath);
                _serverTask = Task.Run(() => RunUnixSocketServerLoopAsync(_unixListener, _cts.Token));
            }
        }
    }

    private static Socket CreateBoundUnixSocket(string socketPath)
    {
        string fullPath = Path.GetFullPath(socketPath);
        string? parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            // Claude P0: NEVER strip inherited ACLs from pre-existing shared directories (e.g. %TEMP%)!
            // Tighten CurrentUser-only ACL strictly when THIS process newly creates a dedicated subdirectory
            // under SandboxRootDirectory.
            bool existed = Directory.Exists(parentDir);
            Directory.CreateDirectory(parentDir);
            if (!existed && IsDedicatedSandboxSubdirectory(parentDir))
                TryApplyCurrentUserDirectoryAcl(parentDir);
        }

        TryDeleteFile(fullPath);

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(fullPath));
            listener.Listen(backlog: MaxConcurrentClients);
            return listener;
        }
        catch
        {
            listener.Dispose();
            TryDeleteFile(fullPath);
            throw;
        }
    }

    private static bool IsDedicatedSandboxSubdirectory(string dirPath)
    {
        string fullDir = Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string sandboxRoot = QAAudioFixtureConfiguration.SandboxRootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return fullDir.Equals(sandboxRoot, StringComparison.OrdinalIgnoreCase) ||
               fullDir.StartsWith(sandboxRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryApplyCurrentUserDirectoryAcl(string dirPath)
    {
        try
        {
            var identity = WindowsIdentity.GetCurrent();
            var userSid = identity.User;
            if (userSid is null)
                return;

            var dirInfo = new DirectoryInfo(dirPath);
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                userSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            dirInfo.SetAccessControl(security);
        }
        catch
        {
            // Best-effort tightening on restricted temp filesystems; never crash test harnesses.
        }
    }

    private async Task RunNamedPipeServerLoopAsync(CancellationToken ct)
    {
        string pipeName = _config.PipeName;
        var activeClientTasks = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _clientSlots.WaitAsync(ct).ConfigureAwait(false);
                NamedPipeServerStream? server = null;
                try
                {
                    server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.InOut,
                        maxNumberOfServerInstances: MaxConcurrentClients,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    NamedPipeServerStream connected = server;
                    server = null;

                    var clientTask = Task.Run(async () =>
                    {
                        try
                        {
                            await HandleClientStreamAsync(connected, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            try { if (connected.IsConnected) connected.Disconnect(); } catch { }
                            try { connected.Dispose(); } catch { }
                            _clientSlots.Release();
                        }
                    });
                    activeClientTasks.RemoveAll(static t => t.IsCompleted);
                    activeClientTasks.Add(clientTask);
                }
                catch (OperationCanceledException)
                {
                    if (server is not null) { try { server.Dispose(); } catch { } }
                    _clientSlots.Release();
                    break;
                }
                catch
                {
                    if (server is not null) { try { server.Dispose(); } catch { } }
                    _clientSlots.Release();
                    if (!ct.IsCancellationRequested)
                    {
                        try { await Task.Delay(50, ct).ConfigureAwait(false); } catch { break; }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        finally
        {
            try { await Task.WhenAll(activeClientTasks).ConfigureAwait(false); } catch { }
        }
    }

    private async Task RunUnixSocketServerLoopAsync(Socket listener, CancellationToken ct)
    {
        var activeClientTasks = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _clientSlots.WaitAsync(ct).ConfigureAwait(false);
                Socket? client = null;
                try
                {
                    client = await listener.AcceptAsync(ct).ConfigureAwait(false);
                    Socket connected = client;
                    client = null;

                    var clientTask = Task.Run(async () =>
                    {
                        try
                        {
                            using var stream = new NetworkStream(connected, ownsSocket: true);
                            await HandleClientStreamAsync(stream, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            _clientSlots.Release();
                        }
                    });
                    activeClientTasks.RemoveAll(static t => t.IsCompleted);
                    activeClientTasks.Add(clientTask);
                }
                catch (OperationCanceledException)
                {
                    try { client?.Dispose(); } catch { }
                    _clientSlots.Release();
                    break;
                }
                catch (ObjectDisposedException)
                {
                    try { client?.Dispose(); } catch { }
                    _clientSlots.Release();
                    break;
                }
                catch
                {
                    try { client?.Dispose(); } catch { }
                    _clientSlots.Release();
                    if (!ct.IsCancellationRequested)
                    {
                        try { await Task.Delay(50, ct).ConfigureAwait(false); } catch { break; }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        finally
        {
            try { await Task.WhenAll(activeClientTasks).ConfigureAwait(false); } catch { }
        }
    }

    private async Task HandleClientStreamAsync(Stream stream, CancellationToken ct)
    {
        // Claude P0 + Codex P1: decouple request reading from long-running `play_wav` execution while
        // serializing response line writes under `writeGate` so `cancel_playback` / `ui_snapshot` / `interrupt`
        // NEVER deadlock behind an active `play_wav`!
        using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        using var writeGate = new SemaphoreSlim(1, 1);
        using var inflightSlots = new SemaphoreSlim(MaxInFlightRequestsPerClient, MaxInFlightRequestsPerClient);
        var pendingHandlers = new List<Task>();

        async Task WriteResponseAsync(string responseJson)
        {
            byte[] payload = Utf8NoBom.GetBytes(responseJson + "\n");
            await writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(payload, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                writeGate.Release();
            }
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var (line, exceededLimit) = await ReadBoundedLineAsync(reader, QARpcDispatcher.MaxLineBytes, ct).ConfigureAwait(false);
                if (exceededLimit)
                {
                    // Claude P1 DoS fix: reject oversized stream immediately and terminate client connection.
                    string err = "{\"ok\":false,\"error\":\"request_too_large\",\"message\":\"RPC line exceeds maximum size.\"}";
                    try { await WriteResponseAsync(err).ConfigureAwait(false); } catch { }
                    break;
                }
                if (line is null)
                    break;

                // Codex R2 FIFO ordering fix: execute fast state-mutating commands strictly in arrival order on
                // the connection read loop, and offload ONLY long-running `play_wav` playback asynchronously so
                // `cancel_playback`/`ui_snapshot`/`interrupt` stay non-blocking while `start_voice`/`stop_voice` never reorder.
                if (IsAsyncPlaybackCommand(line))
                {
                    await inflightSlots.WaitAsync(ct).ConfigureAwait(false);
                    string capturedLine = line;
                    var handler = Task.Run(async () =>
                    {
                        try
                        {
                            string response = await _dispatcher.HandleRequestLineAsync(capturedLine, ct).ConfigureAwait(false);
                            await WriteResponseAsync(response).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Connection closed or cancelled.
                        }
                        finally
                        {
                            inflightSlots.Release();
                        }
                    });
                    pendingHandlers.RemoveAll(static t => t.IsCompleted);
                    pendingHandlers.Add(handler);
                }
                else
                {
                    string response = await _dispatcher.HandleRequestLineAsync(line, ct).ConfigureAwait(false);
                    await WriteResponseAsync(response).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try { await Task.WhenAll(pendingHandlers).ConfigureAwait(false); } catch { }
        }
    }

    private static bool IsAsyncPlaybackCommand(string line) =>
        line.Contains("\"play_wav\"", StringComparison.OrdinalIgnoreCase);

    private static async Task<(string? Line, bool ExceededLimit)> ReadBoundedLineAsync(
        StreamReader reader,
        int maxBytes,
        CancellationToken ct)
    {
        var sb = new StringBuilder(256);
        var buf = new char[1];
        int approxBytes = 0;
        bool readAny = false;

        while (!ct.IsCancellationRequested)
        {
            int n = await reader.ReadAsync(buf.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0)
                return (readAny ? sb.ToString() : null, false);

            readAny = true;
            char ch = buf[0];
            if (ch == '\n')
                return (sb.ToString().TrimEnd('\r'), false);

            approxBytes += ch <= 0x7F ? 1 : 3;
            if (approxBytes > maxBytes)
                return (null, true);
            sb.Append(ch);
        }

        ct.ThrowIfCancellationRequested();
        return (null, false);
    }

    public void Dispose()
    {
        Socket? listenerToClose;
        Task? serverToWait;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            listenerToClose = _unixListener;
            _unixListener = null;
            serverToWait = _serverTask;
            _serverTask = null;
        }

        try { _cts.Cancel(); } catch { }
        try { listenerToClose?.Dispose(); } catch { }
        if (!_config.IsNamedPipe)
            TryDeleteFile(_config.EndpointPath);

        // Claude P1: only dispose _cts and _clientSlots once the server loop has cleanly completed!
        if (serverToWait is null || serverToWait.Wait(TimeSpan.FromMilliseconds(500)))
        {
            _cts.Dispose();
            _clientSlots.Dispose();
        }
        else
        {
            _ = serverToWait.ContinueWith(_ =>
            {
                try { _cts.Dispose(); } catch { }
                try { _clientSlots.Dispose(); } catch { }
            }, TaskScheduler.Default);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort unlink.
        }
    }
}
