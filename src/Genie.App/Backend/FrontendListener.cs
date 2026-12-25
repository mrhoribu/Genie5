using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Genie.App.Backend;

/// <summary>
/// The socket a frontend attaches to in <c>--backend</c>: 127.0.0.1 only, one
/// frontend at a time, no key or login. It speaks what a Lich detachable client
/// does (<c>--headless PORT</c>), the game's XML down and command lines up, so a
/// frontend that can attach to a running Lich can attach here.
///
/// <para>Like Lich's, the port is open to every program on this computer. A web
/// page is a program too: a browser can be made to send a request to a local
/// port. So nothing counts as attached until its first bytes had a moment to
/// arrive, and anything that opens with a web request or a TLS handshake is
/// dropped before it can log a character in or send a line.</para>
///
/// <para>Events come on pool threads. <see cref="IsAttached"/> changes before the
/// event that reports it.</para>
/// </summary>
internal sealed partial class FrontendListener : IDisposable
{
    private const int MaxLine          = 8 * 1024;
    private const int MaxUnsentBytes   = 16 * 1024 * 1024;
    private static readonly TimeSpan FirstBytesWait = TimeSpan.FromMilliseconds(300);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private Client? _client;

    public FrontendListener(int port)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        // Windows would otherwise let a second program share the port.
        if (OperatingSystem.IsWindows()) _listener.ExclusiveAddressUse = true;
    }

    public event Action? Attached;
    public event Action? Detached;
    public event Action<string>? LineReceived;

    public bool IsAttached => Volatile.Read(ref _client) is not null;
    public int  Port       => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Start listening. Throws <see cref="SocketException"/> when the port is taken.</summary>
    public void Start()
    {
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    /// <summary>Queue bytes for the attached frontend; dropped when there is none.</summary>
    public void Send(byte[] bytes) => Volatile.Read(ref _client)?.Queue(bytes);

    public void Send(string markup) => Send(Encoding.ASCII.GetBytes(markup));

    /// <summary>Let what is queued go out, then close the frontend's connection.</summary>
    public async Task CloseClientAsync()
    {
        if (Volatile.Read(ref _client) is { } c) await c.FinishAsync(TimeSpan.FromSeconds(2));
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (Exception) when (_stop.IsCancellationRequested) { /* shutting down */ }
        catch (Exception ex) { Diagnostics.ErrorLog.Log("Backend.Accept", ex); }
    }

    private async Task ServeAsync(TcpClient tcp)
    {
        var client  = new Client(tcp);
        var ours    = false;
        try
        {
            tcp.NoDelay = true;
            var stream  = tcp.GetStream();
            var buffer  = new byte[4096];
            var pending = new List<byte>();

            var read = stream.ReadAsync(buffer, _stop.Token).AsTask();
            await Task.WhenAny(read, Task.Delay(FirstBytesWait, _stop.Token));
            // A frontend may well say nothing until the player types.
            if (read.IsCompleted)
            {
                var n = await read;
                if (n == 0 || !LooksLikeFrontend(buffer.AsSpan(0, n))) return;
            }

            lock (_gate)
            {
                if (_client is null) { _client = client; ours = true; }
            }
            if (!ours)
            {
                client.Queue(Encoding.ASCII.GetBytes(FrontendMarkup.Line(
                    "[backend] Another frontend is already attached to this Genie.")));
                await client.FinishAsync(TimeSpan.FromSeconds(1));
                return;
            }
            Attached?.Invoke();

            var first = true;
            while (await read is var got and > 0)
            {
                if (first && !LooksLikeFrontend(buffer.AsSpan(0, got))) return;
                first = false;
                foreach (var b in buffer.AsSpan(0, got))
                {
                    if (b != '\n') { pending.Add(b); continue; }
                    var line = Decode(pending);
                    pending.Clear();
                    LineReceived?.Invoke(line);
                }
                if (pending.Count > MaxLine) return;
                read = stream.ReadAsync(buffer, _stop.Token).AsTask();
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The frontend is gone, or we are.
        }
        finally
        {
            client.Dispose();
            if (ours)
            {
                Volatile.Write(ref _client, null);
                Detached?.Invoke();
            }
        }
    }

    [GeneratedRegex(@"^[A-Z]{3,10} \S+ HTTP/\d")]
    private static partial Regex WebRequest();

    /// <summary>False for a browser's request or a TLS handshake (record type 0x16).</summary>
    internal static bool LooksLikeFrontend(ReadOnlySpan<byte> first) =>
        first[0] != 0x16 && !WebRequest().IsMatch(Encoding.Latin1.GetString(first));

    /// <summary>UTF-8 when it is valid, else one byte per character.</summary>
    private static string Decode(List<byte> line)
    {
        var bytes = line.ToArray();
        string text;
        try { text = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { text = Encoding.Latin1.GetString(bytes); }
        return text.TrimEnd('\r');
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        Volatile.Read(ref _client)?.Dispose();
    }

    /// <summary>One connection and its outgoing queue. A frontend that stops
    /// reading must hold up neither the game nor memory without end.</summary>
    private sealed class Client : IDisposable
    {
        private readonly TcpClient _tcp;
        private readonly Channel<byte[]> _out = Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleReader = true });
        private readonly Task _writer;
        private int _unsent;

        public Client(TcpClient tcp)
        {
            _tcp    = tcp;
            _writer = Task.Run(WriteLoopAsync);
        }

        public void Queue(byte[] bytes)
        {
            if (Interlocked.Add(ref _unsent, bytes.Length) > MaxUnsentBytes) { Dispose(); return; }
            _out.Writer.TryWrite(bytes);
        }

        private async Task WriteLoopAsync()
        {
            try
            {
                var stream = _tcp.GetStream();
                await foreach (var bytes in _out.Reader.ReadAllAsync())
                {
                    await stream.WriteAsync(bytes);
                    Interlocked.Add(ref _unsent, -bytes.Length);
                }
            }
            catch { Dispose(); }   // the read side sees it and reports the detach
        }

        public async Task FinishAsync(TimeSpan limit)
        {
            _out.Writer.TryComplete();
            await Task.WhenAny(_writer, Task.Delay(limit));
            Dispose();
        }

        public void Dispose()
        {
            _out.Writer.TryComplete();
            _tcp.Dispose();
        }
    }
}
