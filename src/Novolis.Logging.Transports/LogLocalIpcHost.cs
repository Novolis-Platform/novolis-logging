using System.Text;
using System.Text.Json;
using Novolis.Logging.Contracts;
using Novolis.Logging.Core;
using Novolis.Transports.LocalIpc;

namespace Novolis.Logging.Transports;

/// <summary>LocalIpc host for <c>log.ingest</c>, <c>log.tail</c>, and <c>log.subscribe</c> (+ <c>log.line</c> events).</summary>
public sealed class LogLocalIpcHost : IAsyncDisposable
{
    private readonly RemoteLogHub _hub;
    private readonly LocalIpcEndpoint _endpoint;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _listenTask;
    private readonly object _subscribersGate = new();
    private readonly HashSet<ILocalIpcConnection> _subscribers = new();
    private readonly string _markerPath;
    private ILocalIpcListener? _listener;
    private bool _disposed;

    private LogLocalIpcHost(RemoteLogHub hub, LocalIpcEndpoint endpoint, string markerPrefix)
    {
        _hub = hub;
        _endpoint = endpoint;
        _markerPath = Path.Combine(Path.GetTempPath(), $"{markerPrefix}.ipc");
        _hub.LineAppended += OnLine;
        _listenTask = Task.Run(() => ListenAsync(_cts.Token));
    }

    public LocalIpcEndpoint Endpoint => _endpoint;

    public static LogLocalIpcHost Attach(
        RemoteLogHub hub,
        string address = "novolis-logging",
        string markerPrefix = "novolis-logging-transport")
    {
        ArgumentNullException.ThrowIfNull(hub);
        return new LogLocalIpcHost(hub, new LocalIpcEndpoint(address), markerPrefix);
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        try
        {
            await File.WriteAllTextAsync(
                    _markerPath,
                    $"{Environment.ProcessId}\n{_endpoint.Kind}\n{_endpoint.Address}\n",
                    cancellationToken)
                .ConfigureAwait(false);

            _listener = LocalIpcTransport.CreateListener(_endpoint);
            while (!cancellationToken.IsCancellationRequested)
            {
                var connection = await _listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
                _ = Task.Run(() => HandleConnectionAsync(connection, cancellationToken), cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            try
            {
                await File.WriteAllTextAsync(_markerPath + ".error", ex.ToString(), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }
    }

    private async Task HandleConnectionAsync(ILocalIpcConnection connection, CancellationToken cancellationToken)
    {
        await using (connection)
        {
            try
            {
                await foreach (var frame in connection.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (!string.Equals(frame.Kind, "request", StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        await DispatchAsync(connection, frame, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var fault = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { ok = false, error = ex.Message }));
                        await connection.SendAsync(
                                new LocalIpcFrame(frame.Sequence, "fault", frame.Name, fault),
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                lock (_subscribersGate)
                    _subscribers.Remove(connection);
            }
        }
    }

    private Task DispatchAsync(
        ILocalIpcConnection connection,
        LocalIpcFrame frame,
        CancellationToken cancellationToken) =>
        LogLocalIpcDispatch.DispatchAsync(
            connection,
            frame,
            _hub,
            _subscribersGate,
            _subscribers,
            cancellationToken);

    private void OnLine(RemoteLogLine line)
    {
        ILocalIpcConnection[] subs;
        lock (_subscribersGate)
            subs = _subscribers.ToArray();

        var payload = RemoteLogJson.SerializeLine(line);
        foreach (var sub in subs)
        {
            try
            {
                sub.SendAsync(new LocalIpcFrame(0, "event", LogMethodNames.Line, payload)).AsTask()
                    .GetAwaiter().GetResult();
            }
            catch
            {
                lock (_subscribersGate)
                    _subscribers.Remove(sub);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        _hub.LineAppended -= OnLine;
        _cts.Cancel();
        if (_listener is not null)
        {
            try { await _listener.DisposeAsync().ConfigureAwait(false); }
            catch { /* ignore */ }
        }

        try { await _listenTask.ConfigureAwait(false); }
        catch { /* ignore */ }
        _cts.Dispose();
        try { File.Delete(_markerPath); }
        catch { /* ignore */ }
    }
}
