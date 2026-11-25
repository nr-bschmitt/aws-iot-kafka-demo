using System.Runtime.CompilerServices;
using System.Text.Json;
using Confluent.Kafka;
using IotDemo.Shared;
using NewRelic.Api.Agent;
using NR = NewRelic.Api.Agent.NewRelic;

namespace IotDemo.CdcConsumer;

/// <summary>
/// The final hop. It consumes Debezium change events and continues the trace from
/// the W3C headers that Debezium's OpenTelemetry tracing put on each record.
/// </summary>
public sealed class CdcWorker(KafkaSettings kafka, ILogger<CdcWorker> logger) : BackgroundService
{
    private readonly string _topic = Env.Get("CDC_TOPIC", "iot.public.telemetry");
    private readonly string _groupId = Env.Get("KAFKA_GROUP_ID", "iot-cdc-consumer");
    private readonly double _alertTemperatureC = Env.GetDouble("ALERT_TEMPERATURE_C", 30);

    // Level for the one-line-per-message log. Set LOG_PER_MESSAGE_LEVEL=Debug to quiet it.
    private readonly LogLevel _perMessageLevel = Env.GetLogLevel("LOG_PER_MESSAGE_LEVEL", LogLevel.Information);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Factory.StartNew(() => Run(stoppingToken), stoppingToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void Run(CancellationToken ct)
    {
        using var consumer = new ConsumerBuilder<string, string>(kafka.ToConsumerConfig(_groupId))
            .SetErrorHandler((_, e) => logger.LogWarning("Kafka error: {Reason}", e.Reason))
            .Build();

        consumer.Subscribe(_topic);
        logger.LogInformation("Subscribed to {Topic} as group {GroupId}; alert threshold {Threshold}C",
            _topic, _groupId, _alertTemperatureC);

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

            // Tombstones (null value) are dropped by the connector, but guard anyway.
            if (result?.Message?.Value is null)
            {
                logger.LogDebug("Skipping tombstone at {TopicPartitionOffset}", result?.TopicPartitionOffset);
                continue;
            }

            try
            {
                HandleChangeEvent(result);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to process CDC event at {TopicPartitionOffset}", result.TopicPartitionOffset);
            }
        }

        logger.LogInformation("Stopping; closing consumer for group {GroupId}", _groupId);
        consumer.Close();
        logger.LogInformation("Consumer closed");
    }

    /// <summary>See IngestWorker.HandleMessage for why the transaction is explicit.</summary>
    [Transaction]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void HandleChangeEvent(ConsumeResult<string, string> result)
    {
        NR.SetTransactionName("Kafka", "ProcessTelemetryChange");
        var agent = NR.GetAgent();
        var transaction = agent.CurrentTransaction;

        // Debezium (OpenTelemetry) sends W3C traceparent/tracestate only, which New Relic accepts.
        transaction.AcceptDistributedTraceHeaders(result.Message.Headers, KafkaHeaderReader.GetValues, TransportType.Kafka);

        var change = JsonSerializer.Deserialize<TelemetryChangeEvent>(result.Message.Value)
                     ?? throw new InvalidOperationException("Empty change event");

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var e2eLatencyMs = nowMs - change.DeviceTimestampMs;
        var cdcLatencyMs = nowMs - change.IngestedTimestampMs;
        var debeziumCaptureMs = result.Message.Timestamp.UnixTimestampMs - change.IngestedTimestampMs;

        transaction
            .AddCustomAttribute("device.id", change.DeviceId)
            .AddCustomAttribute("telemetry.id", change.Id)
            .AddCustomAttribute("cdc.op", change.Operation ?? "unknown")
            .AddCustomAttribute("kafka.topic", result.Topic)
            .AddCustomAttribute("kafka.partition", result.Partition.Value)
            .AddCustomAttribute("kafka.offset", result.Offset.Value)
            .AddCustomAttribute("e2e.latency.ms", e2eLatencyMs)
            .AddCustomAttribute("cdc.latency.ms", cdcLatencyMs)
            .AddCustomAttribute("debezium.capture.latency.ms", debeziumCaptureMs);

        var alert = EvaluateAlertRules(change);

        // A custom event for dashboards. It can be joined back to the trace via trace.id.
        var customEvent = new Dictionary<string, object>
        {
            ["deviceId"] = change.DeviceId,
            ["telemetryId"] = change.Id,
            ["alert"] = alert,
            ["e2eLatencyMs"] = e2eLatencyMs,
            ["cdcLatencyMs"] = cdcLatencyMs,
            ["trace.id"] = agent.TraceMetadata.TraceId,
        };
        if (change.TemperatureC is { } temperature) customEvent["temperatureC"] = temperature;
        NR.RecordCustomEvent("IotTelemetryProcessed", customEvent);

        logger.Log(_perMessageLevel,
            "CDC {Op} telemetry.id={Id} device={DeviceId} e2e={E2E}ms cdc={Cdc}ms incoming traceparent={TraceParent} trace.id={TraceId}",
            change.Operation, change.Id, change.DeviceId, e2eLatencyMs, cdcLatencyMs,
            KafkaHeaderReader.GetLast(result.Message.Headers, TraceContext.TraceParent) ?? "<none>",
            agent.TraceMetadata.TraceId);
    }

    /// <summary>Stand-in for business logic, so the final service has its own span.</summary>
    [Trace]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool EvaluateAlertRules(TelemetryChangeEvent change)
    {
        var alert = change.TemperatureC > _alertTemperatureC;
        NR.GetAgent().CurrentSpan.AddCustomAttribute("alert.triggered", alert);

        if (alert)
        {
            logger.LogWarning("High temperature on {DeviceId}: {Temp}C > {Threshold}C",
                change.DeviceId, change.TemperatureC, _alertTemperatureC);
        }
        else
        {
            logger.LogDebug("No alert for {DeviceId}: {Temp}C <= {Threshold}C",
                change.DeviceId, change.TemperatureC, _alertTemperatureC);
        }
        return alert;
    }
}
