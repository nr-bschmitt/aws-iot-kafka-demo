using System.Diagnostics;
using IotDemo.Shared;

namespace IotDemo.IngestConsumer;

/// <summary>
/// Live demo switch for the "slow consumer" scenario. Reads a per-message delay (ms)
/// from a file that a mounted ConfigMap keeps up to date, so the delay can change
/// without restarting the pod. A missing or invalid file means no delay.
/// </summary>
public sealed class ScenarioControl(string? path = null)
{
    private static readonly long RefreshTicks = Stopwatch.Frequency; // re-read at most once a second

    private readonly string _path = path ?? Env.Get("SCENARIO_DELAY_FILE", "/etc/scenario/ingest-delay-ms");
    private long _nextReadTicks;
    private int _delayMs;

    public int IngestDelayMs
    {
        get
        {
            var now = Stopwatch.GetTimestamp();
            if (now < Volatile.Read(ref _nextReadTicks)) return Volatile.Read(ref _delayMs);

            Volatile.Write(ref _nextReadTicks, now + RefreshTicks);
            var value = 0;
            try
            {
                if (File.Exists(_path) && int.TryParse(File.ReadAllText(_path).Trim(), out var parsed) && parsed > 0)
                    value = parsed;
            }
            catch (IOException)
            {
                // File mid-update; keep it simple and treat as off until the next read.
            }

            Volatile.Write(ref _delayMs, value);
            return value;
        }
    }
}
