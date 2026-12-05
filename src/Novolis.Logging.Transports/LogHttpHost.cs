using System.Net;
using System.Text;
using Novolis.Logging.Contracts;
using Novolis.Logging.Core;

namespace Novolis.Logging.Transports;

/// <summary>
/// HTTP host for remote logs: <c>POST /log/ingest</c> (NDJSON), <c>GET /log/tail</c>, <c>GET /log/events</c> (SSE).
/// </summary>
public sealed class LogHttpHost : IAsyncDisposable
{
    private readonly RemoteLogHub _hub;
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly object _sseGate = new();
    private readonly HashSet<HttpListenerResponse> _sseClients = new();
    private readonly string _markerPath;
    private bool _disposed;

    private LogHttpHost(RemoteLogHub hub, int port, string markerPrefix)
    {
        _hub = hub;
        Port = port;
        BaseUrl = $"http://127.0.0.1:{port}/";
        _markerPath = Path.Combine(Path.GetTempPath(), $"{markerPrefix}.http");
        _listener = new HttpListener();
        _listener.Prefixes.Add(BaseUrl);
        _listener.Start();
        WriteMarker();
        _hub.LineAppended += OnLine;
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public int Port { get; }

    public string BaseUrl { get; }

    public static LogHttpHost Attach(RemoteLogHub hub, int port = 18869, string markerPrefix = "novolis-logging-transport")
    {
        ArgumentNullException.ThrowIfNull(hub);
        return new LogHttpHost(hub, port, markerPrefix);
    }

    private void WriteMarker()
    {
        try
        {
            File.WriteAllText(_markerPath, $"{Environment.ProcessId}\n{Port}\n{BaseUrl}\n");
        }
        catch
        {
            // ignore marker failures
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var context = await _listener.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
                _ = Task.Run(() => HandleAsync(context, cancellationToken), cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (HttpListenerException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken) =>
        LogHttpHostHandlers.DispatchAsync(
            context,
            _hub,
            cancellationToken,
            (ctx, token) => LogHttpHostHandlers.IngestAsync(ctx, _hub, token),
            ctx => LogHttpHostHandlers.TailAsync(ctx, _hub),
            (ctx, token) => LogHttpHostSseSession.RunAsync(
                ctx,
                _hub,
                _sseGate,
                _sseClients,
                WriteSseAsync,
                token));

    private void OnLine(RemoteLogLine line)
    {
        HttpListenerResponse[] clients;
        lock (_sseGate)
            clients = _sseClients.ToArray();

        foreach (var client in clients)
        {
            try
            {
                WriteSseAsync(client, line, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            }
            catch
            {
                lock (_sseGate)
                    _sseClients.Remove(client);
                try { client.Close(); }
                catch { /* ignore */ }
            }
        }
    }

    private static async ValueTask WriteSseAsync(
        HttpListenerResponse response,
        RemoteLogLine line,
        CancellationToken cancellationToken)
    {
        var json = Encoding.UTF8.GetString(RemoteLogJson.SerializeLine(line)).TrimEnd('\n');
        var payload = Encoding.UTF8.GetBytes($"event: log\ndata: {json}\n\n");
        await response.OutputStream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await response.OutputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        _hub.LineAppended -= OnLine;
        _cts.Cancel();
        try { _listener.Stop(); }
        catch { /* ignore */ }
        _listener.Close();
        try { await _loop.ConfigureAwait(false); }
        catch { /* ignore */ }
        _cts.Dispose();
        try { File.Delete(_markerPath); }
        catch { /* ignore */ }
    }
}
