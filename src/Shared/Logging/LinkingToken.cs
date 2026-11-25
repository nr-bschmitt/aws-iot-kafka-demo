namespace IotDemo.Shared.Logging;

/// <summary>
/// Builds the New Relic logs-in-context suffix
/// <c>NR-LINKING|{entity.guid}|{hostname}|{trace.id}|{span.id}|{entity.name}|</c>.
/// New Relic parses it out of the log message and turns it into attributes, which links
/// the line to the APM entity and, inside a transaction, to the trace and span.
/// </summary>
public static class LinkingToken
{
    /// <summary>Returns the token, or an empty string when there is no entity GUID (no agent attached).</summary>
    public static string Build(IReadOnlyDictionary<string, string> metadata)
    {
        if (!metadata.TryGetValue("entity.guid", out var guid) || string.IsNullOrEmpty(guid))
        {
            return string.Empty;
        }

        return string.Join('|',
            "NR-LINKING",
            guid,
            Get(metadata, "hostname"),
            Get(metadata, "trace.id"),
            Get(metadata, "span.id"),
            Uri.EscapeDataString(Get(metadata, "entity.name")),
            string.Empty);
    }

    private static string Get(IReadOnlyDictionary<string, string> metadata, string key) =>
        metadata.TryGetValue(key, out var value) ? value : string.Empty;
}
