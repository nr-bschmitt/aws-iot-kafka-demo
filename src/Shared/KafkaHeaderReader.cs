using System.Text;
using Confluent.Kafka;

namespace IotDemo.Shared;

/// <summary>
/// Getter used with New Relic's <c>ITransaction.AcceptDistributedTraceHeaders</c>,
/// which needs a <c>Func&lt;TCarrier, string, IEnumerable&lt;string&gt;&gt;</c>.
/// </summary>
public static class KafkaHeaderReader
{
    public static IEnumerable<string> GetValues(Headers? headers, string key)
    {
        if (headers is null) yield break;

        foreach (var header in headers)
        {
            if (!string.Equals(header.Key, key, StringComparison.OrdinalIgnoreCase)) continue;

            var bytes = header.GetValueBytes();
            if (bytes is { Length: > 0 })
            {
                yield return Encoding.UTF8.GetString(bytes);
            }
        }
    }

    public static string? GetLast(Headers? headers, string key) => GetValues(headers, key).LastOrDefault();
}
