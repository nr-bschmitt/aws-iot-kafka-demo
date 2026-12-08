using System.Runtime.CompilerServices;
using System.Text.Json;
using Confluent.Kafka;
using IotDemo.Shared;
using NewRelic.Api.Agent;
using NR = NewRelic.Api.Agent.NewRelic;

namespace IotDemo.OpenSearchIndexer;

/// <summary>
/// Reads Debezium change events and indexes each row into OpenSearch. It has its own
/// consumer group, so it receives every event the CDC consumer does. It continues the trace
/// from the W3C headers Debezium put on the record, so its transaction is a sibling of
/// <c>Kafka/ProcessTelemetryChange</c> under <c>db-log-write</c>.
/// </summary>
public sealed class IndexWorker(KafkaSettings kafka, OpenSearchClient search, ILogger<IndexWorker> logger) : BackgroundService
{
    private readonly string _topic = Env.Get("CDC_TOPIC", "iot.public.telemetry");
    private readonly string _groupId = Env.Get("KAFKA_GROUP_ID", "iot-opensearch-indexer");
    private readonly LogLevel _perMessageLevel = Env.GetLogLevel("LOG_PER_MESSAGE_LEVEL", LogLevel.Information);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Factory.StartNew(() => Run(stoppingToken), stoppingToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .Unwrap();

    private async Task Run(CancellationToken ct)
    {
        try
        {
            await search.EnsureIndexAsync(logger, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var consumer = new ConsumerBuilder<string, string>(kafka.ToConsumerConfig(_groupId))
            .SetErrorHandler((_, e) => logger.LogWarning("Kafka error: {Reason}", e.Reason))
            .Build();

        consumer.Subscribe(_topic);
        logger.LogInformation("Subscribed to {Topic} as group {GroupId}; indexing into {Index}", _topic, _groupId, search.Index);

        while (!ct.IsCancellationRequested)
        {
            ConsumeResult<string, string>? result;
            try
            {
                result = consumer.Consume(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ConsumeException ex)
            {
                logger.LogWarning(ex, "Consume error: {Reason}", ex.Error.Reason);
                continue;
            }

            if (result?.Message?.Value is null) continue;

            try
            {
                HandleChangeEvent(result);
            }
            catch (Exception ex)
            {
                // The offset still advances, so one bad event cannot stall the group.
                logger.LogError(ex, "Failed to index event at {TopicPartitionOffset}", result.TopicPartitionOffset);
            }
        }

        logger.LogInformation("Stopping; closing consumer for group {GroupId}", _groupId);
        consumer.Close();
    }

    /// <summary>See IngestWorker.HandleMessage for why the transaction is explicit.</summary>
    [Transaction]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void HandleChangeEvent(ConsumeResult<string, string> result)
    {
        NR.SetTransactionName("Kafka", "IndexTelemetry");
        var agent = NR.GetAgent();
        var transaction = agent.CurrentTransaction;

        transaction.AcceptDistributedTraceHeaders(result.Message.Headers, KafkaHeaderReader.GetValues, TransportType.Kafka);

        var change = JsonSerializer.Deserialize<TelemetryChangeEvent>(result.Message.Value)
                     ?? throw new InvalidOperationException("Empty change event");

        transaction
            .AddCustomAttribute("device.id", change.DeviceId)
            .AddCustomAttribute("telemetry.id", change.Id)
            .AddCustomAttribute("kafka.topic", result.Topic)
            .AddCustomAttribute("kafka.partition", result.Partition.Value)
            .AddCustomAttribute("kafka.offset", result.Offset.Value)
            .AddCustomAttribute("opensearch.index", search.Index);

        var traceId = agent.TraceMetadata.TraceId;
        search.IndexDocument(change.Id, new Dictionary<string, object?>
        {
            // Epoch millis of the device reading, mapped as the index's date field.
            ["@timestamp"] = change.DeviceTimestampMs,
            ["device_id"] = change.DeviceId,
            ["temperature_c"] = change.TemperatureC,
            ["humidity_pct"] = change.HumidityPct,
            ["battery_pct"] = change.BatteryPct,
            ["ingested_ts_ms"] = change.IngestedTimestampMs,
            // Lets you jump from a document in OpenSearch to its trace in New Relic.
            ["trace_id"] = traceId,
        });

        // Device reading to document indexed: how long an item took to appear in OpenSearch.
        // OpenSearch's refresh interval (1 s by default) adds a little before it is searchable.
        var e2eLatencyMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - change.DeviceTimestampMs;
        transaction.AddCustomAttribute("e2e.latency.ms", e2eLatencyMs);

        logger.Log(_perMessageLevel, "Indexed telemetry.id={Id} device={DeviceId} into {Index} e2e={E2E}ms trace.id={TraceId}",
            change.Id, change.DeviceId, search.Index, e2eLatencyMs, traceId);
    }
}
