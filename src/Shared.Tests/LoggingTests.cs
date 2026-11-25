using IotDemo.Shared.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IotDemo.Shared.Tests;

public class LinkingTokenTests
{
    [Fact]
    public void Build_WritesFieldsInNewRelicOrder_WithTrailingPipe()
    {
        var metadata = new Dictionary<string, string>
        {
            ["entity.name"] = "iot-ingest-consumer",
            ["span.id"] = "00f067aa0ba902b7",
            ["trace.id"] = "4bf92f3577b34da6a3ce929d0e0e4736",
            ["hostname"] = "ingest-consumer-7d9f",
            ["entity.guid"] = "MTIzfEFQTXxBUFBMSUNBVElPTnw0NTY",
            ["entity.type"] = "SERVICE",
        };

        Assert.Equal(
            "NR-LINKING|MTIzfEFQTXxBUFBMSUNBVElPTnw0NTY|ingest-consumer-7d9f|4bf92f3577b34da6a3ce929d0e0e4736|00f067aa0ba902b7|iot-ingest-consumer|",
            LinkingToken.Build(metadata));
    }

    [Fact]
    public void Build_LeavesTraceFieldsEmpty_OutsideATransaction()
    {
        var metadata = new Dictionary<string, string>
        {
            ["entity.guid"] = "GUID",
            ["hostname"] = "host",
            ["entity.name"] = "my app",
        };

        Assert.Equal("NR-LINKING|GUID|host|||my%20app|", LinkingToken.Build(metadata));
    }

    [Fact]
    public void Build_ReturnsEmpty_WithoutAnAgent()
    {
        Assert.Equal(string.Empty, LinkingToken.Build(new Dictionary<string, string>()));
    }
}

public class NewRelicConsoleFormatterTests
{
    private static string Format(
        NewRelicConsoleFormatter formatter, string message, Exception? exception = null, LogLevel level = LogLevel.Information)
    {
        var entry = new LogEntry<string>(level, "IotDemo.Test", new EventId(0), message, exception, (s, _) => s);
        using var writer = new StringWriter();
        formatter.Write(entry, scopeProvider: null, writer);
        return writer.ToString();
    }

    [Fact]
    public void Write_ProducesOneLine_WithoutTokenWhenNoAgent()
    {
        var line = Format(new NewRelicConsoleFormatter(), "Published sensor-001");

        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z info: IotDemo\.Test\[0\] Published sensor-001\r?\n$", line);
        Assert.DoesNotContain("NR-LINKING", line);
    }

    [Fact]
    public void Write_KeepsExceptionOnTheSameLine_AndAppendsToken()
    {
        var formatter = new NewRelicConsoleFormatter(() => new Dictionary<string, string>
        {
            ["entity.guid"] = "GUID",
            ["hostname"] = "host",
            ["trace.id"] = "trace",
            ["span.id"] = "span",
            ["entity.name"] = "app",
        });

        var line = Format(formatter, "Failed\nto ingest", new InvalidOperationException("line1\r\nline2"), LogLevel.Error);

        Assert.Single(line.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains(" fail: IotDemo.Test[0] Failed\\nto ingest System.InvalidOperationException: line1\\nline2", line);
        Assert.EndsWith(" NR-LINKING|GUID|host|trace|span|app|" + Environment.NewLine, line);
    }
}

public class EnvLogLevelTests
{
    private const string Name = "IOTDEMO_TEST_LOG_LEVEL";

    [Theory]
    [InlineData("debug", LogLevel.Debug)]
    [InlineData("Warning", LogLevel.Warning)]
    [InlineData("nonsense", LogLevel.Information)]
    [InlineData("42", LogLevel.Information)]
    [InlineData("", LogLevel.Information)]
    public void GetLogLevel_ParsesCaseInsensitively_AndFallsBack(string value, LogLevel expected)
    {
        Environment.SetEnvironmentVariable(Name, value);
        try
        {
            Assert.Equal(expected, Env.GetLogLevel(Name, LogLevel.Information));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Name, null);
        }
    }
}
