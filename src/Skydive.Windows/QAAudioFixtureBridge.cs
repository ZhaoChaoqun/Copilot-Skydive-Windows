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
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly QAAudioFixtureConfiguration _config;
    private readonly QARpcDispatcher _dispatcher;
    private readonly CancellationTokenSource _cts = new();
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
            Directory.CreateDirectory(parentDir);
            TryApplyCurrentUserDirectoryAcl(parentDir);
        }

        TryDeleteFile(fullPath);

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(fullPath));
            listener.Listen(backlog: 4);
            return listener;
        }
        catch
        {
            listener.Dispose();
            TryDeleteFile(fullPath);
            throw;
        }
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
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                await HandleClientStreamAsync(server, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (!ct.IsCancellationRequested)
                {
                    try { await Task.Delay(50, ct).ConfigureAwait(false); } catch { break; }
                }
            }
            finally
            {
                if (server is not null)
                {
                    try { if (server.IsConnected) server.Disconnect(); } catch { }
                    try { server.Dispose(); } catch { }
                }
            }
        }
    }

    private async Task RunUnixSocketServerLoopAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket? client = null;
            try
            {
                client = await listener.AcceptAsync(ct).ConfigureAwait(false);
                using var stream = new NetworkStream(client, ownsSocket: true);
                client = null;
                await HandleClientStreamAsync(stream, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (!ct.IsCancellationRequested)
                {
                    try { await Task.Delay(50, ct).ConfigureAwait(false); } catch { break; }
                }
            }
            finally
            {
                try { client?.Dispose(); } catch { }
            }
        }
    }

    private async Task HandleClientStreamAsync(Stream stream, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        while (!ct.IsCancellationRequested)
        {
            string? line = await ReadBoundedLineAsync(reader, QARpcDispatcher.MaxLineBytes, ct).ConfigureAwait(false);
            if (line is null)
                break;

            string response = await _dispatcher.HandleRequestLineAsync(line, ct).ConfigureAwait(false);
            byte[] payload = Utf8NoBom.GetBytes(response + "\n");
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task<string?> ReadBoundedLineAsync(StreamReader reader, int maxBytes, CancellationToken ct)
    {
        var sb = new StringBuilder(256);
        var buf = new char[1];
        int approxBytes = 0;
        bool readAny = false;

        while (!ct.IsCancellationRequested)
        {
            int n = await reader.ReadAsync(buf.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0)
                return readAny ? sb.ToString() : null;

            readAny = true;
            char ch = buf[0];
            if (ch == '\n')
                return sb.ToString().TrimEnd('\r');

            approxBytes += ch <= 0x7F ? 1 : 3;
            if (approxBytes <= maxBytes + 128)
                sb.Append(ch);
        }

        ct.ThrowIfCancellationRequested();
        return null;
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
        if (serverToWait is not null)
        {
            try { serverToWait.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        }
        if (!_config.IsNamedPipe)
            TryDeleteFile(_config.EndpointPath);
        _cts.Dispose();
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
