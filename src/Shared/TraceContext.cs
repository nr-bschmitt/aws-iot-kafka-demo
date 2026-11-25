using System.Text;

namespace IotDemo.Shared;

/// <summary>
/// Helpers for moving New Relic / W3C trace context across carriers the APM
/// agents cannot instrument on their own (MQTT, a Postgres row read by Debezium).
/// </summary>
public static class TraceContext
{
    public const string TraceParent = "traceparent";
    public const string TraceState = "tracestate";
    public const string NewRelic = "newrelic";

    /// <summary>The W3C keys Debezium's OpenTelemetry propagator understands.</summary>
    public static readonly IReadOnlyList<string> W3CKeys = [TraceParent, TraceState];

    /// <summary>
    /// Serializes W3C headers in <c>java.util.Properties</c> text format. That's the
    /// format Debezium's <c>ActivateTracingSpan</c> SMT expects in the
    /// <c>tracingspancontext</c> column. The proprietary <c>newrelic</c> header is
    /// left out on purpose: OpenTelemetry would ignore it, and New Relic accepts W3C.
    /// </summary>
    public static string ToJavaProperties(IReadOnlyDictionary<string, string> headers)
    {
        var sb = new StringBuilder();
        foreach (var key in W3CKeys)
        {
            if (TryGet(headers, key, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                sb.Append(key).Append('=').Append(EscapePropertyValue(value)).Append('\n');
            }
        }
        return sb.ToString();
    }

    /// <summary>Minimal java.util.Properties reader (enough for tests and debugging).</summary>
    public static Dictionary<string, string> FromJavaProperties(string? text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(text)) return result;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').TrimStart();
            if (line.Length == 0 || line[0] is '#' or '!') continue;

            var sep = line.IndexOfAny(['=', ':']);
            if (sep <= 0) continue;

            result[line[..sep].Trim()] = UnescapePropertyValue(line[(sep + 1)..].TrimStart());
        }
        return result;
    }

    /// <summary>Gets the 32-hex trace id from a W3C traceparent (<c>00-traceid-spanid-flags</c>).</summary>
    public static string? TraceIdFromTraceParent(string? traceParent)
    {
        if (string.IsNullOrEmpty(traceParent)) return null;
        var parts = traceParent.Split('-');
        return parts.Length >= 4 && parts[1].Length == 32 ? parts[1] : null;
    }

    private static bool TryGet(IReadOnlyDictionary<string, string> headers, string key, out string value)
    {
        if (headers.TryGetValue(key, out value!)) return true;
        foreach (var kv in headers)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = kv.Value;
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    private static string EscapePropertyValue(string value) => value
        .Replace("\\", "\\\\")
        .Replace("\n", "\\n")
        .Replace("\r", "\\r");

    private static string UnescapePropertyValue(string value) => value
        .Replace("\\n", "\n")
        .Replace("\\r", "\r")
        .Replace("\\\\", "\\");
}
