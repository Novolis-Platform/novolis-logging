using System.Net;
using Novolis.Logging.Contracts;
using Novolis.Logging.Core;

namespace Novolis.Logging.Transports;

internal static class LogHttpHostSseSession
{
    public static async Task RunAsync(
        HttpListenerContext context,
        RemoteLogHub hub,
        object sseGate,
        HashSet<HttpListenerResponse> sseClients,
        Func<HttpListenerResponse, RemoteLogLine, CancellationToken, ValueTask> writeSse,
        CancellationToken cancellationToken)
    {
        context.Response.StatusCode = 200;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers["Cache-Control"] = "no-cache";
        context.Response.SendChunked = true;

        lock (sseGate)
            sseClients.Add(context.Response);

        try
        {
            await ReplayTail(context.Response, hub, writeSse, cancellationToken).ConfigureAwait(false);
            await HoldConnection(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            RemoveClient(sseGate, sseClients, context.Response);
        }
    }

    static async Task ReplayTail(
        HttpListenerResponse response,
        RemoteLogHub hub,
        Func<HttpListenerResponse, RemoteLogLine, CancellationToken, ValueTask> writeSse,
        CancellationToken cancellationToken)
    {
        foreach (var line in hub.Tail())
            await writeSse(response, line, cancellationToken).ConfigureAwait(false);
    }

    static async Task HoldConnection(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
            await Task.Delay(15_000, cancellationToken).ConfigureAwait(false);
    }

    static void RemoveClient(
        object sseGate,
        HashSet<HttpListenerResponse> sseClients,
        HttpListenerResponse response)
    {
        lock (sseGate)
            sseClients.Remove(response);
        try { response.Close(); }
        catch { /* ignore */ }
    }
}