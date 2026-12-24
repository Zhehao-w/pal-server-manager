using System.Text.Json;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed class SettingsService(PalContext context, SafeFileService files)
{
    private readonly SemaphoreSlim _writer = new(1, 1);
    private ManagerSettings? _pending;

    public void Stage(ManagerSettings settings) => Volatile.Write(ref _pending, settings);

    // A write may still be in flight when the UI changes again or the window closes.
    public async Task FlushAsync(CancellationToken ct = default)
    {
        await _writer.WaitAsync(ct);
        try
        {
            while (Volatile.Read(ref _pending) is { } latest)
            {
                await SaveAsync(latest, ct);
                Interlocked.CompareExchange(ref _pending, null, latest);
            }
        }
        finally { _writer.Release(); }
    }

    public async Task<ManagerSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(context.StatePaths.ManagerSettingsPath)) return new ManagerSettings();
        try
        {
            await using var stream = File.OpenRead(context.StatePaths.ManagerSettingsPath);
            var settings = await JsonSerializer.DeserializeAsync(stream, ManagerJson.Default.ManagerSettings, cancellationToken)
                ?? throw new InvalidOperationException("ManagerSettings.json 为空。");
            settings.IdleShutdownMinutes = Math.Clamp(settings.IdleShutdownMinutes, 1, 1440);
            return settings;
        }
        catch (JsonException exception) { throw new InvalidOperationException($"ManagerSettings.json 已损坏：{exception.Message}", exception); }
    }

    public async Task SaveAsync(ManagerSettings settings, CancellationToken cancellationToken = default)
    {
        settings.Version = 2;
        settings.UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O");
        await files.WriteJsonAsync(context.StatePaths.ManagerSettingsPath, settings, keepPrevious: true, cancellationToken: cancellationToken);
    }
}
