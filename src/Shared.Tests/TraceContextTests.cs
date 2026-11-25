using System.Text;
using Confluent.Kafka;
using Xunit;

namespace IotDemo.Shared.Tests;

public class TraceContextTests
{
    private const string TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
    // Real New Relic tracestate entries contain '=', '-' and '@'.
    private const string TraceState = "1234567@nr=0-0-1234567-7654321-00f067aa0ba902b7-a1b2c3d4e5f60718-1-1.23456-1700000000000";

    [Fact]
    public void ToJavaProperties_WritesOnlyW3CKeys_InStableOrder()
    {
        var headers = new Dictionary<string, string>
        {
            ["newrelic"] = "eyJ2IjpbMCwxXX0=",
            ["tracestate"] = TraceState,
            ["traceparent"] = TraceParent,
        };

        var text = TraceContext.ToJavaProperties(headers);

        Assert.Equal($"traceparent={TraceParent}\ntracestate={TraceState}\n", text);
        Assert.DoesNotContain("newrelic", text);
    }

    [Fact]
    public void ToJavaProperties_IsCaseInsensitive_AndSkipsEmptyValues()
    {
        var headers = new Dictionary<string, string> { ["TraceParent"] = TraceParent, ["tracestate"] = "" };

        Assert.Equal($"traceparent={TraceParent}\n", TraceContext.ToJavaProperties(headers));
    }

    [Fact]
    public void JavaProperties_RoundTrips_ValuesContainingSeparators()
    {
        var headers = new Dictionary<string, string> { ["traceparent"] = TraceParent, ["tracestate"] = TraceState };

        var parsed = TraceContext.FromJavaProperties(TraceContext.ToJavaProperties(headers));

        Assert.Equal(TraceParent, parsed["traceparent"]);
        Assert.Equal(TraceState, parsed["tracestate"]);
    }

    [Fact]
    public void FromJavaProperties_IgnoresCommentsAndBlankLines()
    {
        var parsed = TraceContext.FromJavaProperties("# comment\n\n! other\ntraceparent = " + TraceParent + "\r\n");

        Assert.Single(parsed);
        Assert.Equal(TraceParent, parsed["traceparent"]);
    }

    [Theory]
    [InlineData(TraceParent, "4bf92f3577b34da6a3ce929d0e0e4736")]
    [InlineData("garbage", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TraceIdFromTraceParent_ParsesW3C(string? traceParent, string? expected) =>
        Assert.Equal(expected, TraceContext.TraceIdFromTraceParent(traceParent));

    [Fact]
    public void KafkaHeaderReader_ReturnsAllMatchingValues_CaseInsensitive()
    {
        var headers = new Headers
        {
            { "traceparent", Encoding.UTF8.GetBytes("first") },
            { "other", Encoding.UTF8.GetBytes("x") },
            { "TRACEPARENT", Encoding.UTF8.GetBytes("second") },
            { "traceparent", Array.Empty<byte>() }, // empty values (e.g. a blank IoT template) are skipped
        };

        Assert.Equal(new[] { "first", "second" }, KafkaHeaderReader.GetValues(headers, "traceparent"));
        Assert.Equal("second", KafkaHeaderReader.GetLast(headers, "traceparent"));
        Assert.Empty(KafkaHeaderReader.GetValues(null, "traceparent"));
    }
}
