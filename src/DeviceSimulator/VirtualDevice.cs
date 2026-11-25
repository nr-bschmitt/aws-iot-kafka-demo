using System.Text.Json.Serialization;

namespace IotDemo.DeviceSimulator;

/// <summary>A fake environmental sensor whose readings drift with a random walk.</summary>
public sealed class VirtualDevice(string id)
{
    private readonly Random _random = new(id.GetHashCode());
    private double _temperatureC = 21 + Random.Shared.NextDouble() * 4;
    private double _humidityPct = 40 + Random.Shared.NextDouble() * 10;
    private double _batteryPct = 100;

    public string Id { get; } = id;

    public DeviceReading NextReading()
    {
        _temperatureC = Math.Clamp(_temperatureC + (_random.NextDouble() - 0.48) * 0.8, -10, 45);
        _humidityPct = Math.Clamp(_humidityPct + (_random.NextDouble() - 0.5) * 1.5, 5, 95);
        _batteryPct = _batteryPct <= 5 ? 100 : _batteryPct - _random.NextDouble() * 0.05;

        return new DeviceReading(
            Math.Round(_temperatureC, 2),
            Math.Round(_humidityPct, 2),
            Math.Round(_batteryPct, 2));
    }
}

public sealed record DeviceReading(double TemperatureC, double HumidityPct, double BatteryPct);

/// <summary>JSON published to IoT Core. <c>nrTrace</c> carries the New Relic trace context.</summary>
public sealed record DevicePayload(
    [property: JsonPropertyName("deviceId")] string DeviceId,
    [property: JsonPropertyName("ts")] long TimestampMs,
    [property: JsonPropertyName("temperatureC")] double TemperatureC,
    [property: JsonPropertyName("humidityPct")] double HumidityPct,
    [property: JsonPropertyName("batteryPct")] double BatteryPct,
    [property: JsonPropertyName("firmware")] string Firmware,
    [property: JsonPropertyName("nrTrace")] IReadOnlyDictionary<string, string> Trace);
