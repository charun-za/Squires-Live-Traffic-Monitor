using System.Text.Json;

namespace TrafficViewer;

/// <summary>
/// Reads the server's live feed (GET /events, Server-Sent Events: one JSON
/// message per "data: " line, about one a second) and reconnects by itself.
/// Events are raised on a background thread.
/// </summary>
sealed class FeedClient : IDisposable
{
    static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(3);
    // The server sends a keep-alive line every 15 s even when it has no data,
    // so a longer silence means the connection is dead.
    static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(40);

    readonly HttpClient http = new() { Timeout = Timeout.InfiniteTimeSpan };
    readonly string server;

    /// <summary>One feed message. The handler owns the document and must dispose it.</summary>
    public event Action<JsonDocument>? Message;
    /// <summary>The connection failed or dropped; a retry follows.</summary>
    public event Action<string>? Problem;

    public FeedClient(string server) => this.server = server.TrimEnd('/');

    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var response = await http.GetAsync(server + "/events", HttpCompletionOption.ResponseHeadersRead, stop);
                response.EnsureSuccessStatusCode();
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(stop));
                while (true)
                {
                    using var silence = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    silence.CancelAfter(SilenceLimit);
                    var line = await reader.ReadLineAsync(silence.Token);
                    if (line is null)
                        break;                                  // server closed the stream
                    if (line.StartsWith("data: ", StringComparison.Ordinal))
                        Message?.Invoke(JsonDocument.Parse(line.AsMemory(6)));
                }
                Problem?.Invoke("the monitor closed the connection");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                Problem?.Invoke("no data from the monitor");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
            {
                Problem?.Invoke("monitor not reachable at " + server);
            }

            try { await Task.Delay(RetryDelay, stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Fetch one JSON document from the server, e.g. "/api/names".</summary>
    public async Task<JsonDocument> GetJsonAsync(string path, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        await using var stream = await http.GetStreamAsync(server + path, limit.Token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: limit.Token);
    }

    /// <summary>
    /// Send a JSON object to the server, e.g. to "/api/prefs". The server only
    /// accepts POSTs carrying this header (see do_POST in server.py).
    /// </summary>
    public async Task PostJsonAsync(string path, string json, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, server + path)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Traffic-Monitor", "1");
        using var response = await http.SendAsync(request, limit.Token);
        response.EnsureSuccessStatusCode();
    }

    public void Dispose() => http.Dispose();
}
