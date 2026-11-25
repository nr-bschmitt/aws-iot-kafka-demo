using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using NR = NewRelic.Api.Agent.NewRelic;

namespace IotDemo.Shared.Logging;

/// <summary>
/// Single-line console format with the New Relic linking token at the end of each line.
/// <para>
/// The .NET agent's local decoration only puts NR-LINKING into a logging scope for
/// Microsoft.Extensions.Logging, and the built-in console formatters don't write it into
/// the message, so Fluent Bit ships lines that New Relic can't link to an entity or trace.
/// This formatter asks the agent for the linking metadata and writes the token itself.
/// ConsoleLogger formats on the calling thread, so the metadata belongs to the active span.
/// </para>
/// </summary>
public sealed class NewRelicConsoleFormatter : ConsoleFormatter
{
    public const string FormatterName = "newrelic";

    private readonly Func<IReadOnlyDictionary<string, string>> _linkingMetadata;

    public NewRelicConsoleFormatter() : this(AgentLinkingMetadata)
    {
    }

    internal NewRelicConsoleFormatter(Func<IReadOnlyDictionary<string, string>> linkingMetadata) : base(FormatterName)
    {
        _linkingMetadata = linkingMetadata;
    }

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        var message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
        if (message is null && logEntry.Exception is null)
        {
            return;
        }

        textWriter.Write(DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        textWriter.Write(' ');
        textWriter.Write(LevelName(logEntry.LogLevel));
        textWriter.Write(": ");
        textWriter.Write(logEntry.Category);
        textWriter.Write('[');
        textWriter.Write(logEntry.EventId.Id);
        textWriter.Write("] ");
        textWriter.Write(OneLine(message));

        if (logEntry.Exception is { } exception)
        {
            textWriter.Write(' ');
            textWriter.Write(OneLine(exception.ToString()));
        }

        var token = LinkingToken.Build(_linkingMetadata());
        if (token.Length > 0)
        {
            textWriter.Write(' ');
            textWriter.Write(token);
        }

        textWriter.Write(Environment.NewLine);
    }

    // Fluent Bit treats each stdout line as one record, so keep stack traces on one line.
    internal static string OneLine(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : text.ReplaceLineEndings("\\n");

    // Same level names as the built-in SimpleConsole formatter.
    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "trce",
        LogLevel.Debug => "dbug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warn",
        LogLevel.Error => "fail",
        LogLevel.Critical => "crit",
        _ => level.ToString(),
    };

    private static IReadOnlyDictionary<string, string> AgentLinkingMetadata()
    {
        try
        {
            // Without the profiler attached this is the API's no-op agent, which returns an empty dictionary.
            return NR.GetAgent().GetLinkingMetadata();
        }
        catch (Exception)
        {
            // Never let a logging call fail because of the agent.
            return EmptyMetadata;
        }
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyMetadata = new Dictionary<string, string>();
}
