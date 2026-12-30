using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
// Godot ships its own HttpClient; this uses the BCL one.
using HttpClient = System.Net.Http.HttpClient;

// How far away a game server is: the time of a small request to its /health on a connection that is already open.
// Only for servers with an endpoint of their own; one reached through the lobby can't be timed before joining.
public static class PingProbe
{
    private const int Tries = 3;

    private static readonly HttpClient Http = new(
        new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(40),
            AllowAutoRedirect = false,
        }
    )
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    // The endpoint as the lobby lists it: "host:port", or "wss://host" behind a TLS edge. Milliseconds, or null when
    // it does not answer.
    //
    // On a pool thread: awaits on Godot's main thread resume once a frame, which would add up to 16 ms.
    public static Task<int?> MeasureAsync(string endpoint, CancellationToken ct) =>
        Task.Run<int?>(
            async () =>
            {
                string url = endpoint.StartsWith("wss://", StringComparison.Ordinal)
                    ? $"https://{endpoint["wss://".Length..]}/health"
                    : $"http://{endpoint}/health";
                try
                {
                    double best = double.MaxValue;
                    for (int i = 0; i <= Tries; i++)
                    {
                        long began = Stopwatch.GetTimestamp();
                        using (await Http.GetAsync(url, ct).ConfigureAwait(false)) { }
                        if (i > 0) // the first one opens the connection
                            best = Math.Min(best, Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                    }
                    return Math.Max(1, (int)Math.Round(best));
                }
                catch (Exception)
                {
                    return null;
                }
            },
            ct
        );
}
