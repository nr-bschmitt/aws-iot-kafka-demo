using System.Runtime.CompilerServices;
using System.Text.Json;
using Confluent.Kafka;
using IotDemo.Shared;
using NewRelic.Api.Agent;
using Npgsql;
using NpgsqlTypes;
using NR = NewRelic.Api.Agent.NewRelic;

namespace IotDemo.IngestConsumer;

/// <summary>
/// Reads raw telemetry that IoT Core wrote to MSK and inserts it into Postgres.
/// It continues the device's trace from the Kafka headers, then writes the
/// outgoing trace context into the row so Debezium can pick it up.
/// </summary>
public sealed class IngestWorker(
    KafkaSettings kafka,
    NpgsqlDataSource dataSource,
    ILogger<IngestWorker> logger) : BackgroundService
{
    private const string InsertSql = """
        INSERT INTO public.telemetry
            (device_id, temperature_c, humidity_pct, battery_pct, payload,
             device_ts_ms, iot_received_ts_ms, ingested_ts_ms, tracingspancontext)
        VALUES
            (@device_id, @temperature_c, @humidity_pct, @battery_pct, @payload,
             @device_ts_ms, @iot_received_ts_ms, @ingested_ts_ms, @tracingspancontext)
        RETURNING id
        """;

    private readonly string _topic = Env.Get("RAW_TOPIC", "iot.telemetry.raw");
    private readonly string _groupId = Env.Get("KAFKA_GROUP_ID", "iot-ingest-consumer");

    // Level for the one-line-per-message log. Set LOG_PER_MESSAGE_LEVEL=Debug to quiet it.
    private readonly LogLevel _perMessageLevel = Env.GetLogLevel("LOG_PER_MESSAGE_LEVEL", LogLevel.Information);

    private readonly ScenarioControl _scenario = new();

    // Kafka's Consume() blocks, so the loop runs on a dedicated thread.
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Factory.StartNew(() => Run(stoppingToken), stoppingToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void Run(CancellationToken ct)
    {
        using var consumer = new ConsumerBuilder<string, string>(kafka.ToConsumerConfig(_groupId))
            .SetErrorHandler((_, e) => logger.LogWarning("Kafka error: {Reason}", e.Reason))
            .Build();

        consumer.Subscribe(_topic);
        logger.LogInformation("Subscribed to {Topic} as group {GroupId}", _topic, _groupId);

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
                HandleMessage(result);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to ingest offset {TopicPartitionOffset}", result.TopicPartitionOffset);
            }
        }

        logger.LogInformation("Stopping; closing consumer for group {GroupId}", _groupId);
        consumer.Close();
        logger.LogInformation("Consumer closed");
    }

    /// <summary>
    /// One New Relic transaction per Kafka message.
    /// <para>
    /// The agent's Confluent.Kafka instrumentation may already have opened a consume
    /// transaction. If so, <c>[Transaction]</c> joins it and the accept call below
    /// does nothing. If not, this starts a new transaction and the accept call
    /// links it to the device's trace. Either way the trace is continued.
    /// </para>
    /// </summary>
    [Transaction]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void HandleMessage(ConsumeResult<string, string> result)
    {
        NR.SetTransactionName("Kafka", "IngestTelemetry");
        var agent = NR.GetAgent();
        var transaction = agent.CurrentTransaction;

        transaction.AcceptDistributedTraceHeaders(result.Message.Headers, KafkaHeaderReader.GetValues, TransportType.Kafka);

        var message = JsonSerializer.Deserialize<IngestMessage>(result.Message.Value)
                      ?? throw new InvalidOperationException("Empty telemetry payload");

        transaction
            .AddCustomAttribute("device.id", message.DeviceId)
            .AddCustomAttribute("kafka.topic", result.Topic)
            .AddCustomAttribute("kafka.partition", result.Partition.Value)
            .AddCustomAttribute("kafka.offset", result.Offset.Value);

        if (message.IotReceivedTimestampMs is { } iotTs)
        {
            // Time from device publish until IoT Core evaluated the rule (no spans exist for this hop).
            transaction.AddCustomAttribute("iot.core.latency.ms", iotTs - message.DeviceTimestampMs);
            // Time from IoT Core until this consumer received the message (IoT rule -> MSK -> consumer).
            transaction.AddCustomAttribute("msk.delivery.latency.ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - iotTs);
        }

        var scenarioDelayMs = _scenario.IngestDelayMs;
        transaction.AddCustomAttribute("scenario.ingest.delay.ms", scenarioDelayMs);
        if (scenarioDelayMs > 0) SimulatedSlowProcessing(scenarioDelayMs);

        var id = PersistTelemetry(message, result.Message.Value);

        logger.Log(_perMessageLevel,
            "Ingested {DeviceId} as telemetry.id={Id} from {TopicPartitionOffset} trace.id={TraceId}",
            message.DeviceId, id, result.TopicPartitionOffset, agent.TraceMetadata.TraceId);
    }

    /// <summary>
    /// Demo scenario "slow consumer": stands in for a slow downstream dependency.
    /// The loop is single-threaded, so each delayed message makes the next ones wait
    /// in the topic. That wait shows up as consumer lag and as a growing gap before
    /// <c>Kafka/IngestTelemetry</c> in the trace. Toggle with <c>make scenario-lag-on</c>.
    /// </summary>
    [Trace]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SimulatedSlowProcessing(int delayMs) => Thread.Sleep(delayMs);

    /// <summary>
    /// The trace context is written into the row while this span is active, so the
    /// Debezium span (created later from the WAL) becomes a child of this span.
    /// The INSERT itself shows up as a Postgres datastore span (Npgsql auto-instrumentation).
    /// </summary>
    [Trace]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private long PersistTelemetry(IngestMessage message, string rawJson)
    {
        var outgoing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        NR.GetAgent().CurrentTransaction.InsertDistributedTraceHeaders(
            outgoing, static (carrier, key, value) => carrier[key] = value);

        using var connection = dataSource.OpenConnection();
        using var command = new NpgsqlCommand(InsertSql, connection);
        command.Parameters.AddWithValue("device_id", message.DeviceId);
        command.Parameters.AddWithValue("temperature_c", (object?)message.TemperatureC ?? DBNull.Value);
        command.Parameters.AddWithValue("humidity_pct", (object?)message.HumidityPct ?? DBNull.Value);
        command.Parameters.AddWithValue("battery_pct", (object?)message.BatteryPct ?? DBNull.Value);
        command.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = rawJson });
        command.Parameters.AddWithValue("device_ts_ms", message.DeviceTimestampMs);
        command.Parameters.AddWithValue("iot_received_ts_ms", (object?)message.IotReceivedTimestampMs ?? DBNull.Value);
        command.Parameters.AddWithValue("ingested_ts_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("tracingspancontext", TraceContext.ToJavaProperties(outgoing));

        var id = (long)command.ExecuteScalar()!;
        logger.LogDebug("Inserted telemetry.id={Id} for {DeviceId} with trace context keys {TraceHeaders}",
            id, message.DeviceId, outgoing.Keys);
        return id;
    }
}
