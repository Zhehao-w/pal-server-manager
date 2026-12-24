using System.Text.Json;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

internal static partial class RegressionCases
{
    internal static async Task WriteSyntheticIniAsync(string serverRoot)
    {
        var ini = Path.Combine(serverRoot, "Pal", "Saved", "Config", "WindowsServer", "PalWorldSettings.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(ini)!);
        await File.WriteAllTextAsync(ini, RenderProfileIni(SyntheticProfileValues()));
        var user = Path.Combine(Path.GetDirectoryName(ini)!, "GameUserSettings.ini");
        if (!File.Exists(user)) await File.WriteAllTextAsync(user, "DedicatedServerName=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
    }

    internal static Dictionary<string, string> SnapshotFiles(string root) => Directory.Exists(root)
        ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(root, path), path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))),
                StringComparer.OrdinalIgnoreCase)
        : new(StringComparer.OrdinalIgnoreCase);

    internal static void EqualFileSnapshots(Dictionary<string, string> expected, Dictionary<string, string> actual)
    {
        Equal(expected.Count, actual.Count);
        foreach (var item in expected) True(actual.TryGetValue(item.Key, out var hash) && hash == item.Value, "file changed: " + item.Key);
    }

    internal static void FakeServer(string path)
    {
        Directory.CreateDirectory(Path.Combine(path, "Pal", "Saved"));
        File.WriteAllBytes(Path.Combine(path, "PalServer.exe"), [1]);
    }

    internal static Dictionary<string,string> SyntheticProfileValues() => WorldSettingsService.ProfileDefinitions.ToDictionary(def => def.Key, def => def.Kind switch
    {
        WorldSettingKind.Boolean => "False", WorldSettingKind.Choice => def.Choices![0],
        WorldSettingKind.Integer => Math.Ceiling(def.Minimum).ToString(System.Globalization.CultureInfo.InvariantCulture),
        WorldSettingKind.Number => Math.Max(def.Minimum, def.Minimum == 0 ? 1 : def.Minimum).ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => ""
    }, StringComparer.OrdinalIgnoreCase);

    internal static string FindSourceRoot()
    {
        for (var cursor = new DirectoryInfo(AppContext.BaseDirectory); cursor is not null; cursor = cursor.Parent)
            if (File.Exists(Path.Combine(cursor.FullName, "PalServerManager.WinUI", "PalServerManager.WinUI.csproj"))) return cursor.FullName;
        throw new DirectoryNotFoundException("Cannot locate source checkout from test output directory.");
    }

    internal static TestEnvironment CreateEnvironment(string root)
    {
        var server = Path.Combine(root, "PalServer"); var app = Path.Combine(root, "App"); var state = Path.Combine(root, "State");
        Directory.CreateDirectory(server); Directory.CreateDirectory(app); Directory.CreateDirectory(state);
        File.WriteAllBytes(Path.Combine(server, "PalServer.exe"), [0]);
        var registered = RegisteredServer.Create("synthetic server", server);
        var context = PalContext.ForRegisteredServer(new AppPaths(app, state), registered);
        var files = new SafeFileService(); var log = new LoggingService(context);
        var processes = new ServerProcessService(context, log); var slots = new SaveSlotService(context, processes, log, files);
        var worldSettings = new WorldSettingsService(context, log, files);
        return new TestEnvironment(context, files, log, processes, slots, worldSettings);
    }

    internal static SaveSlotRegistry Registry(string uid0, string uid1) => new()
    {
        ActiveSlotId = 0, NextSlotId = 2,
        Slots =
        [
            new SaveSlot { Id = 0, Tag = "zero", WorldGuid = uid0, ParkedFolder = "0 - Slot 000 - zero" },
            new SaveSlot { Id = 1, Tag = "one", WorldGuid = uid1, ParkedFolder = "0 - Slot 001 - one" }
        ]
    };

    internal static void CreateWorld(string path, string level = "synthetic-world")
    { Directory.CreateDirectory(Path.Combine(path, "Players")); File.WriteAllText(Path.Combine(path, "Level.sav"), level); File.WriteAllText(Path.Combine(path, "LevelMeta.sav"), "synthetic-meta"); }

    internal static Task WriteProfileAsync(TestEnvironment env, SaveSlot slot, string uid)
    {
        var values = SyntheticProfileValues();
        var profile = new WorldSettingsProfile { SlotId = slot.Id, WorldGuid = uid, Tag = slot.Tag, Values = values };
        return env.Files.WriteJsonAsync(env.WorldSettings.GetProfilePath(slot.Id), profile);
    }

    internal static async Task InTempAsync(Func<string, Task> body)
    {
        var path = Path.Combine(FindSourceRoot(), "TestRuns", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try { await body(path); } finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }
    internal static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}"); }
    internal static void Equal<T>(T expected, T actual) where T : notnull { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}"); }
    internal static void True(bool value, string message) { if (!value) throw new Exception(message); }
    internal static void Throws<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }
}
sealed record TestEnvironment(PalContext Context, SafeFileService Files, LoggingService Log, ServerProcessService Processes, SaveSlotService Slots, WorldSettingsService WorldSettings)
{
    public WorldDiscoveryService Discovery => new(Context.ServerPaths, Context.StatePaths);
    public BackupService Backups { get; } = new(Context, Processes, Slots, WorldSettings, Files, Log);
    public BackupService WithBackupHooks(Action<BackupCheckpoint, string>? checkpoint = null,
        Func<string, long, bool>? capacityProbe = null, Func<string, string>? volumeIdentity = null) =>
        new(Context, Processes, Slots, WorldSettings, Files, Log, checkpoint, capacityProbe, volumeIdentity);
    public WorldIdentityAuditService Identity => new(Context, Slots, WorldSettings);
    public ServerManagerService Manager(HttpClient http) => new(Context, Processes, new PalRestApiService(Context, http, (_, _) => { }),
        Slots, WorldSettings, new KeepAwakeService(() => new MemoryStream()), Backups, Identity,
        new WorldOptionService(Slots, Log), new PalServerBuildService(Context, Files),
        new OperationJournalService(Context, Files), Files, new RejectPower(), Log);
}
sealed record RestoreFixture(TestEnvironment Env, SaveSlotRegistry Registry, string World, BackupEntry Native);
sealed record DeleteFixture(TestEnvironment Env, string ActiveUid, string ParkedUid, string ParkedPath);

sealed class SyntheticRest : HttpMessageHandler
{
    public string? Payload { get; set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Payload is null) throw new TaskCanceledException("synthetic request timeout");
        return Task.FromResult(new HttpResponseMessage { Content = new StringContent(Payload) });
    }
}

sealed class RejectPower : IPowerService
{
    public int SecondsRemaining => 0;
    public Task CancelShutdownAsync() => throw new Exception("unexpected cancellation");
    public Task ScheduleShutdownAsync() => throw new Exception("unexpected shutdown");
}
