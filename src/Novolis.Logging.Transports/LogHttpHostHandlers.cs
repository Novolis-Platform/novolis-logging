using System.Net;
using System.Text;
using Novolis.Logging.Contracts;
using Novolis.Logging.Core;

namespace Novolis.Logging.Transports;

internal static class LogHttpHostHandlers
{
    public static async Task DispatchAsync(
        HttpListenerContext context,
        RemoteLogHub hub,
        CancellationToken cancellationToken,
        Func<HttpListenerContext, CancellationToken, Task> ingest,
        Func<HttpListenerContext, Task> tail,
        Func<HttpListenerContext, CancellationToken, Task> sse)
    {
        var path = context.Request.Url?.AbsolutePath.TrimEnd('/') ?? "";
        try
        {
            LogHttpHostCors.Write(context.Response);

            if (context.Request.HttpMethod == "OPTIONS")
            {
                context.Response.StatusCode = 204;
                context.Response.Close();
                return;
            }

            if (await TryRouteAsync(context, path, cancellationToken, ingest, tail, sse).ConfigureAwait(false))
                return;

            context.Response.StatusCode = 404;
            context.Response.Close();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            TryWriteServerError(context.Response);
        }
    }

    static async Task<bool> TryRouteAsync(
        HttpListenerContext context,
        string path,
        CancellationToken cancellationToken,
        Func<HttpListenerContext, CancellationToken, Task> ingest,
        Func<HttpListenerContext, Task> tail,
        Func<HttpListenerContext, CancellationToken, Task> sse)
    {
        if (path.Equals("/log/ingest", StringComparison.OrdinalIgnoreCase)
            && context.Request.HttpMethod == "POST")
        {
            await ingest(context, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (path.Equals("/log/tail", StringComparison.OrdinalIgnoreCase)
            && context.Request.HttpMethod == "GET")
        {
            await tail(context).ConfigureAwait(false);
            return true;
        }

        if (path.Equals("/log/events", StringComparison.OrdinalIgnoreCase)
            && context.Request.HttpMethod == "GET")
        {
            await sse(context, cancellationToken).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    static void TryWriteServerError(HttpListenerResponse response)
    {
        try
        {
            response.StatusCode = 500;
            response.Close();
        }
        catch
        {
            // ignore
        }
    }

    public static async Task IngestAsync(HttpListenerContext context, RemoteLogHub hub, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        var accepted = AcceptNdjsonBody(hub, body);

        var bytes = Encoding.UTF8.GetBytes($"{{\"ok\":true,\"accepted\":{accepted}}}\n");
        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/json";
        await context.Response.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        context.Response.Close();
    }

    static int AcceptNdjsonBody(RemoteLogHub hub, string body)
    {
        var accepted = 0;
        foreach (var raw in body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = RemoteLogJson.TryDeserializeLine(raw);
            if (line is null)
                continue;
            hub.Append(line);
            accepted++;
        }

        return accepted;
    }

    public static async Task TailAsync(HttpListenerContext context, RemoteLogHub hub)
    {
        var count = ParseTailCount(context.Request.QueryString["count"]);
        var bytes = Encoding.UTF8.GetBytes(BuildTailPayload(hub, count));
        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/x-ndjson";
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        context.Response.Close();
    }

    static int ParseTailCount(string? query)
    {
        if (!string.IsNullOrEmpty(query) && int.TryParse(query, out var parsed))
            return parsed;
        return 50;
    }

    static string BuildTailPayload(RemoteLogHub hub, int count)
    {
        var sb = new StringBuilder();
        foreach (var line in hub.Tail(count))
            sb.Append(Encoding.UTF8.GetString(RemoteLogJson.SerializeLine(line)));
        return sb.ToString();
    }
}