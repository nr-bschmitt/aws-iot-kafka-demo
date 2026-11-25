using System.Text.Json.Serialization;

namespace IotDemo.CdcConsumer;

/// <summary>
/// A row from public.telemetry, flattened by Debezium's ExtractNewRecordState SMT
/// (<c>add.fields=op,source.ts_ms</c> adds the <c>__op</c> / <c>__source_ts_ms</c> fields).
/// </summary>
public sealed record TelemetryChangeEvent(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("temperature_c")] double? TemperatureC,
    [property: JsonPropertyName("humidity_pct")] double? HumidityPct,
    [property: JsonPropertyName("battery_pct")] double? BatteryPct,
    [property: JsonPropertyName("device_ts_ms")] long DeviceTimestampMs,
    [property: JsonPropertyName("iot_received_ts_ms")] long? IotReceivedTimestampMs,
    [property: JsonPropertyName("ingested_ts_ms")] long IngestedTimestampMs,
    [property: JsonPropertyName("tracingspancontext")] string? TracingSpanContext,
    [property: JsonPropertyName("__op")] string? Operation,
    [property: JsonPropertyName("__source_ts_ms")] long? SourceCommitTimestampMs);
