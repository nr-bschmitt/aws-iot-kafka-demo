using Confluent.Kafka;

namespace IotDemo.Shared;

/// <summary>MSK connection settings (SASL/SCRAM-SHA-512 over TLS on port 9096).</summary>
public sealed record KafkaSettings(string BootstrapServers, string Username, string Password)
{
    public static KafkaSettings FromEnvironment() => new(
        Env.Required("KAFKA_BOOTSTRAP_SERVERS"),
        Env.Required("KAFKA_USERNAME"),
        Env.Required("KAFKA_PASSWORD"));

    public ConsumerConfig ToConsumerConfig(string groupId) => new()
    {
        BootstrapServers = BootstrapServers,
        SecurityProtocol = SecurityProtocol.SaslSsl,
        SaslMechanism = SaslMechanism.ScramSha512,
        SaslUsername = Username,
        SaslPassword = Password,
        // MSK broker certs chain to Amazon Trust Services, which is in the Debian CA bundle.
        SslCaLocation = "/etc/ssl/certs/ca-certificates.crt",
        GroupId = groupId,
        ClientId = $"{groupId}-{Environment.MachineName}",
        AutoOffsetReset = AutoOffsetReset.Latest,
        EnableAutoCommit = true,
    };
}
