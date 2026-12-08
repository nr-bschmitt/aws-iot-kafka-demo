using System.Text.Json.Serialization;

namespace IotDemo.OpenSearchIndexer;

/// <summary>
/// A row from public.telemetry, flattened by Debezium's ExtractNewRecordState SMT.
/// Same shape the CDC consumer reads (this service reads the same topic).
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
    [property: JsonPropertyName("__op")] string? Operation);
