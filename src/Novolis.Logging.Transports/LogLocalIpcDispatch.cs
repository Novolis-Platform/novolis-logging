using System.Text;
using System.Text.Json;
using Novolis.Logging.Contracts;
using Novolis.Logging.Core;
using Novolis.Transports.LocalIpc;

namespace Novolis.Logging.Transports;

internal static class LogLocalIpcDispatch
{
    public static async Task DispatchAsync(
        ILocalIpcConnection connection,
        LocalIpcFrame frame,
        RemoteLogHub hub,
        object subscribersGate,
        HashSet<ILocalIpcConnection> subscribers,
        CancellationToken cancellationToken)
    {
        if (string.Equals(frame.Name, LogMethodNames.Ingest, StringComparison.OrdinalIgnoreCase))
        {
            await ReplyIngest(connection, frame, hub, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.Equals(frame.Name, LogMethodNames.Tail, StringComparison.OrdinalIgnoreCase))
        {
            await ReplyTail(connection, frame, hub, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.Equals(frame.Name, LogMethodNames.Subscribe, StringComparison.OrdinalIgnoreCase))
        {
            await ReplySubscribe(connection, frame, subscribersGate, subscribers, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await ReplyUnknown(connection, frame, cancellationToken).ConfigureAwait(false);
    }

    static async Task ReplyIngest(
        ILocalIpcConnection connection,
        LocalIpcFrame frame,
        RemoteLogHub hub,
        CancellationToken cancellationToken)
    {
        var accepted = IngestPayload(frame.Payload, hub);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { ok = true, accepted }));
        await connection.SendAsync(
                new LocalIpcFrame(frame.Sequence, "response", frame.Name, bytes),
                cancellationToken)
            .ConfigureAwait(false);
    }

    static async Task ReplyTail(
        ILocalIpcConnection connection,
        LocalIpcFrame frame,
        RemoteLogHub hub,
        CancellationToken cancellationToken)
    {
        var count = ParseCount(frame.Payload) ?? 50;
        var bytes = Encoding.UTF8.GetBytes(BuildTailPayload(hub, count));
        await connection.SendAsync(
                new LocalIpcFrame(frame.Sequence, "response", frame.Name, bytes),
                cancellationToken)
            .ConfigureAwait(false);
    }

    static async Task ReplySubscribe(
        ILocalIpcConnection connection,
        LocalIpcFrame frame,
        object subscribersGate,
        HashSet<ILocalIpcConnection> subscribers,
        CancellationToken cancellationToken)
    {
        lock (subscribersGate)
            subscribers.Add(connection);
        var bytes = Encoding.UTF8.GetBytes("""{"ok":true}""");
        await connection.SendAsync(
                new LocalIpcFrame(frame.Sequence, "response", frame.Name, bytes),
                cancellationToken)
            .ConfigureAwait(false);
    }

    static async Task ReplyUnknown(
        ILocalIpcConnection connection,
        LocalIpcFrame frame,
        CancellationToken cancellationToken)
    {
        var unknown = Encoding.UTF8.GetBytes("""{"ok":false,"error":"unknown method"}""");
        await connection.SendAsync(
                new LocalIpcFrame(frame.Sequence, "fault", frame.Name, unknown),
                cancellationToken)
            .ConfigureAwait(false);
    }

    static int IngestPayload(byte[] payload, RemoteLogHub hub)
    {
        var text = Encoding.UTF8.GetString(payload);
        var accepted = 0;
        foreach (var raw in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = RemoteLogJson.TryDeserializeLine(raw);
            if (line is null)
                continue;
            hub.Append(line);
            accepted++;
        }

        return accepted;
    }

    static string BuildTailPayload(RemoteLogHub hub, int count)
    {
        var sb = new StringBuilder();
        foreach (var line in hub.Tail(count))
            sb.Append(Encoding.UTF8.GetString(RemoteLogJson.SerializeLine(line)));
        return sb.ToString();
    }

    static int? ParseCount(byte[] payload)
    {
        if (payload.Length == 0)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("count", out var count) && count.TryGetInt32(out var value))
                return value;
        }
        catch
        {
            // ignore malformed payloads
        }

        return null;
    }
}