using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using NewRelic.Api.Agent;
using NR = NewRelic.Api.Agent.NewRelic;

namespace IotDemo.OpenSearchIndexer;

/// <summary>
/// Minimal OpenSearch REST client. It uses plain HttpClient on purpose: OpenSearch emits no
/// spans, so the call shows up in the trace only as this client-side span.
/// </summary>
public sealed class OpenSearchClient(HttpClient http, string index)
{
    public string Index => index;

    // @timestamp is the device time so Discover / time filters line up with the telemetry.
    private const string IndexBody = """
        {
          "settings": { "number_of_shards": 1, "number_of_replicas": 0 },
          "mappings": {
            "properties": {
              "@timestamp":     { "type": "date", "format": "epoch_millis" },
              "device_id":      { "type": "keyword" },
              "temperature_c":  { "type": "float" },
              "humidity_pct":   { "type": "float" },
              "battery_pct":    { "type": "float" },
              "ingested_ts_ms": { "type": "long" },
              "trace_id":       { "type": "keyword" }
            }
          }
        }
        """;

    /// <summary>Creates the index if it does not exist. Retries until OpenSearch is up.</summary>
    public async Task EnsureIndexAsync(ILogger logger, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var content = new StringContent(IndexBody, System.Text.Encoding.UTF8, "application/json");
                using var response = await http.PutAsync(Uri.EscapeDataString(index), content, ct);
                var body = await response.Content.ReadAsStringAsync(ct);
                if (response.IsSuccessStatusCode || body.Contains("resource_already_exists_exception"))
                {
                    logger.LogInformation("OpenSearch index {Index} ready", index);
                    return;
                }
                logger.LogWarning("Creating index {Index} failed ({Status}): {Body}", index, (int)response.StatusCode, body);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("OpenSearch not reachable yet (attempt {Attempt}): {Message}", attempt, ex.Message);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    /// <summary>Indexes one document, using the telemetry id as the document id (idempotent on retry).</summary>
    [Trace]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void IndexDocument(long id, object document)
    {
        var span = NR.GetAgent().CurrentSpan;
        span.AddCustomAttribute("db.system", "opensearch");
        span.AddCustomAttribute("db.operation", "index");
        span.AddCustomAttribute("db.collection", index);
        span.AddCustomAttribute("server.address", http.BaseAddress!.Host);
        span.AddCustomAttribute("server.port", http.BaseAddress.Port);

        // Blocking on purpose: the consume loop runs on its own thread, and awaiting here keeps
        // the agent's HttpClient instrumentation on the call.
        using var response = http.PutAsJsonAsync($"{Uri.EscapeDataString(index)}/_doc/{id}", document)
            .GetAwaiter().GetResult();
        span.AddCustomAttribute("http.status_code", (int)response.StatusCode);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created))
        {
            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            throw new InvalidOperationException($"OpenSearch index failed ({(int)response.StatusCode}): {body}");
        }
    }
}
