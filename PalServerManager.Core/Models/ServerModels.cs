namespace HaoHaoTianTian.PalHR.Models;

public sealed record ServerProcessSnapshot(
    bool IsRunning,
    IReadOnlyList<int> ProcessIds,
    double TotalCpuSeconds,
    double MemoryMb,
    DateTimeOffset? StartedAt)
{
    public bool SameInstance(ServerProcessSnapshot? other) =>
        IsRunning && other is { IsRunning: true } && StartedAt == other.StartedAt && ProcessIds.SequenceEqual(other.ProcessIds);
}

public sealed record RestConfiguration(string Password, int Port);

public sealed record ServerInfo(string ServerName, string Version, string WorldGuid);

public sealed record ServerMetrics(double? ServerFps, double? ServerFrameTime, int? CurrentPlayers, int? MaxPlayers, double? UptimeSeconds);

public sealed record RestPlayer(string Name, int Level, double? Ping, string PlayerId, string UserId, string AccountName);
