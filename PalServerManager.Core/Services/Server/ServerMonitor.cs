using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public enum RestEndpoint { Info, Metrics, Players }

public sealed class ServerMonitor
{
    public ServerProcessSnapshot? Current { get; private set; }
    private DateTimeOffset _previousAt;
    private readonly Dictionary<RestEndpoint, int> _failures = [];

    public bool Connected { get; private set; }
    public bool IdentityFailed => _failures.GetValueOrDefault(RestEndpoint.Info) > 0;
    public bool HasFailures => _failures.Count > 0;
    public bool Degraded => _failures.Values.Any(count => count >= 2);

    public int Failed(RestEndpoint endpoint) => _failures[endpoint] = _failures.GetValueOrDefault(endpoint) + 1;
    public void Succeeded(RestEndpoint endpoint)
    {
        _failures.Remove(endpoint);
        Connected = true;
    }

    public void Reset()
    {
        Current = null;
        _failures.Clear();
        Connected = false;
    }

    public double? SampleCpu(ServerProcessSnapshot sample, DateTimeOffset now)
    {
        var elapsed = (now - _previousAt).TotalSeconds;
        double? delta = sample.SameInstance(Current) ? sample.TotalCpuSeconds - Current!.TotalCpuSeconds : null;
        if (delta is null) Reset();
        Current = sample.IsRunning ? sample : null;
        _previousAt = now;
        return elapsed > 0 && delta is >= 0
            ? Math.Clamp(delta.Value / elapsed * 100 / Environment.ProcessorCount, 0, 100) : null;
    }
}
