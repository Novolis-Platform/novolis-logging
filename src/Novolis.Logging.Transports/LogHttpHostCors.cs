using System.Net;

namespace Novolis.Logging.Transports;

internal static class LogHttpHostCors
{
    public static void Write(HttpListenerResponse response)
    {
        response.Headers["Access-Control-Allow-Origin"] = "*";
        response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
        response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
    }
}