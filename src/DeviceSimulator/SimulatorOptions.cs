using IotDemo.Shared;

namespace IotDemo.DeviceSimulator;

public sealed record SimulatorOptions(
    string IotEndpoint,
    string CertPath,
    string KeyPath,
    string ClientId,
    int DeviceCount,
    int PublishIntervalMs,
    int StartupDelaySeconds,
    string TopicTemplate)
{
    public static SimulatorOptions FromEnvironment() => new(
        IotEndpoint: Env.Required("IOT_ENDPOINT"),
        CertPath: Env.Get("IOT_CERT_PATH", "/etc/iot/cert.pem"),
        KeyPath: Env.Get("IOT_KEY_PATH", "/etc/iot/private.key"),
        // The IoT policy only allows client ids starting with "sim-".
        ClientId: Env.Get("IOT_CLIENT_ID", $"sim-{Environment.MachineName}"),
        DeviceCount: Env.GetInt("DEVICE_COUNT", 5),
        PublishIntervalMs: Env.GetInt("PUBLISH_INTERVAL_MS", 5000),
        // Give the New Relic agent time to connect so the first traces aren't lost.
        StartupDelaySeconds: Env.GetInt("STARTUP_DELAY_SECONDS", 20),
        TopicTemplate: Env.Get("TOPIC_TEMPLATE", "devices/{0}/telemetry"));
}
