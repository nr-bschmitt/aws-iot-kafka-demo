using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using IotDemo.Shared;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using NewRelic.Api.Agent;
using NR = NewRelic.Api.Agent.NewRelic;

namespace IotDemo.DeviceSimulator;

/// <summary>
/// Publishes telemetry for N virtual devices to AWS IoT Core over MQTT 5 + mTLS.
/// Each publish is a New Relic non-web transaction and the ROOT of the distributed trace.
/// </summary>
public sealed class SimulatorWorker(SimulatorOptions options, ILogger<SimulatorWorker> logger) : BackgroundService
{
    private const string Firmware = "sim-1.4.2";

    // Level for the one-line-per-publish log. Set LOG_PER_MESSAGE_LEVEL=Debug to quiet it.
    private readonly LogLevel _perMessageLevel = Env.GetLogLevel("LOG_PER_MESSAGE_LEVEL", LogLevel.Information);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation(
            "Starting {DeviceCount} devices every {IntervalMs}ms to {Endpoint} topic {TopicTemplate} as {ClientId}",
            options.DeviceCount, options.PublishIntervalMs, options.IotEndpoint, options.TopicTemplate, options.ClientId);
        logger.LogInformation("Waiting {Delay}s for the New Relic agent to connect", options.StartupDelaySeconds);
        await Task.Delay(TimeSpan.FromSeconds(options.StartupDelaySeconds), stoppingToken);

        using var client = new MqttFactory().CreateMqttClient();
        var mqttOptions = BuildMqttOptions();

        var devices = Enumerable.Range(1, options.DeviceCount)
            .Select(i => new VirtualDevice($"sensor-{i:D3}"))
            .ToArray();

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.PublishIntervalMs));
        try
        {
            do
            {
                if (!client.IsConnected)
                {
                    await ConnectAsync(client, mqttOptions, stoppingToken);
                }

                foreach (var device in devices)
                {
                    try
                    {
                        await PublishTelemetryAsync(client, device, stoppingToken);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogError(ex, "Publish failed for {DeviceId}", device.Id);
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }

        logger.LogInformation("Stopping; disconnecting from {Endpoint}", options.IotEndpoint);
        await DisconnectAsync(client);
    }

    private async Task DisconnectAsync(IMqttClient client)
    {
        if (!client.IsConnected) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.DisconnectAsync(new MqttClientDisconnectOptions(), timeout.Token);
            logger.LogInformation("Disconnected from {Endpoint}", options.IotEndpoint);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "MQTT disconnect failed");
        }
    }

    /// <summary>
    /// The root transaction. The agent creates the trace here. We then insert the
    /// distributed tracing headers into both carriers (MQTT 5 user properties and
    /// the payload), because MQTT is a protocol the agent doesn't instrument.
    /// </summary>
    [Transaction]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task PublishTelemetryAsync(IMqttClient client, VirtualDevice device, CancellationToken ct)
    {
        NR.SetTransactionName("IoT", "PublishTelemetry");
        var agent = NR.GetAgent();
        var transaction = agent.CurrentTransaction;

        var traceHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        transaction.InsertDistributedTraceHeaders(traceHeaders, static (carrier, key, value) => carrier[key] = value);

        var reading = device.NextReading();
        var payload = new DevicePayload(
            device.Id,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            reading.TemperatureC,
            reading.HumidityPct,
            reading.BatteryPct,
            Firmware,
            traceHeaders);

        var topic = string.Format(options.TopicTemplate, device.Id);

        transaction
            .AddCustomAttribute("device.id", device.Id)
            .AddCustomAttribute("device.firmware", Firmware)
            .AddCustomAttribute("mqtt.topic", topic)
            .AddCustomAttribute("telemetry.temperatureC", reading.TemperatureC);

        await PublishToIotCoreAsync(client, topic, payload, traceHeaders, ct);

        logger.Log(_perMessageLevel,
            "Published {DeviceId} temp={Temp}C to {Topic} trace.id={TraceId}",
            device.Id, reading.TemperatureC, topic, agent.TraceMetadata.TraceId);
    }

    /// <summary>A child span covering the MQTT publish round trip (PUBACK at QoS 1).</summary>
    [Trace]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task PublishToIotCoreAsync(
        IMqttClient client, string topic, DevicePayload payload, IReadOnlyDictionary<string, string> traceHeaders, CancellationToken ct)
    {
        var builder = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(JsonSerializer.SerializeToUtf8Bytes(payload))
            .WithContentType("application/json")
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);

        // MQTT 5 user properties: the protocol-native place for trace context.
        foreach (var (key, value) in traceHeaders)
        {
            builder.WithUserProperty(key, value);
        }
        logger.LogDebug("Publishing to {Topic} with MQTT user properties {TraceHeaders}", topic, traceHeaders.Keys);

        var span = NR.GetAgent().CurrentSpan;
        span.AddCustomAttribute("messaging.system", "aws_iot_core")
            .AddCustomAttribute("messaging.destination.name", topic)
            .AddCustomAttribute("messaging.protocol", "mqtt")
            .AddCustomAttribute("messaging.protocol.version", "5.0");

        var result = await client.PublishAsync(builder.Build(), ct);
        if (result.ReasonCode != MqttClientPublishReasonCode.Success)
        {
            throw new InvalidOperationException($"IoT Core rejected publish to {topic}: {result.ReasonCode} {result.ReasonString}");
        }
    }

    private async Task ConnectAsync(IMqttClient client, MqttClientOptions mqttOptions, CancellationToken ct)
    {
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await client.ConnectAsync(mqttOptions, ct);
                logger.LogInformation("Connected to {Endpoint} as {ClientId}: {Result}",
                    options.IotEndpoint, options.ClientId, result.ResultCode);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var delay = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, ++attempt)));
                logger.LogWarning(ex, "MQTT connect failed (attempt {Attempt}); retrying in {Delay}", attempt, delay);
                await Task.Delay(delay, ct);
            }
        }
    }

    private MqttClientOptions BuildMqttOptions()
    {
        var certificate = LoadClientCertificate(options.CertPath, options.KeyPath);

        return new MqttClientOptionsBuilder()
            .WithTcpServer(options.IotEndpoint, 8883)
            .WithClientId(options.ClientId)
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithTlsOptions(tls => tls
                .UseTls()
                .WithSslProtocols(SslProtocols.Tls12 | SslProtocols.Tls13)
                .WithClientCertificates(new[] { certificate }))
            .Build();
    }

    private static X509Certificate2 LoadClientCertificate(string certPath, string keyPath)
    {
        // Round-trip through PKCS#12 so the private key is usable by SslStream.
        using var pem = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), password: null);
    }
}
