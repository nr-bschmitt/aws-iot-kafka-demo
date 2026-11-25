using System.Text.Json.Serialization;

namespace IotDemo.IngestConsumer;

/// <summary>The device payload as reshaped by the IoT Core rule SQL (adds iotReceivedTs).</summary>
public sealed record IngestMessage(
    [property: JsonPropertyName("deviceId")] string DeviceId,
    [property: JsonPropertyName("ts")] long DeviceTimestampMs,
    [property: JsonPropertyName("temperatureC")] double? TemperatureC,
    [property: JsonPropertyName("humidityPct")] double? HumidityPct,
    [property: JsonPropertyName("batteryPct")] double? BatteryPct,
    [property: JsonPropertyName("iotReceivedTs")] long? IotReceivedTimestampMs);
