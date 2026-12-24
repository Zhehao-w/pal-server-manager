using System.Globalization;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

internal static partial class RegressionCases
{
    internal static Task FlushManagerSettingsAsync() => InTempAsync(async root =>
    {
        var env = CreateEnvironment(root);
        var settings = new SettingsService(env.Context, env.Files);
        await settings.FlushAsync();
        True(!File.Exists(env.Context.StatePaths.ManagerSettingsPath), "initialization wrote defaults");
        settings.Stage(new ManagerSettings { IdleShutdownMinutes = 11 });
        var first = settings.FlushAsync();
        settings.Stage(new ManagerSettings { IdleShutdownMinutes = 21 });
        settings.Stage(new ManagerSettings { IdleShutdownMinutes = 31, ExitAfterStop = true, IdleShutdownEnabled = false });
        await Task.WhenAll(first, settings.FlushAsync());
        var saved = await settings.LoadAsync();
        Equal(31, saved.IdleShutdownMinutes);
        True(saved.ExitAfterStop && !saved.IdleShutdownEnabled, "lost settings on immediate close");
    });

    internal static Task WorldOptionAsync() => InTempAsync(async root =>
    {
        var env = CreateEnvironment(root); var uid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var registry = new SaveSlotRegistry { ActiveSlotId = 0, Slots = [new SaveSlot { Id = 0, Tag = "test", WorldGuid = uid, ParkedFolder = "0 - Slot 000 - test" }] };
        var world = Path.Combine(env.Context.ServerPaths.ActivePath, uid); CreateWorld(world, "live");
        var one = Path.Combine(world, "WorldOption.sav"); var many = Path.Combine(world, "WorldOptions.sav");
        await File.WriteAllTextAsync(one, "one"); await File.WriteAllTextAsync(many, "many");
        var service = new WorldOptionService(env.Slots, env.Log); var found = service.Detect(registry, 0);
        Equal(2, found.Count); var disabled = await service.BackupAndDisableAsync(found[0]);
        True(!File.Exists(found[0].FilePath) && File.Exists(disabled), "WorldOption disable was not reversible");
    });

    internal static void WorldSettingRangesAreEnforced()
    {
        var valid = SyntheticProfileValues();
        WorldSettingsService.ValidateProfileValues(valid);

        var bounded = WorldSettingsService.ProfileDefinitions.First(definition =>
            definition.Kind is WorldSettingKind.Number or WorldSettingKind.Integer &&
            double.IsFinite(definition.Maximum));
        var invalid = new Dictionary<string, string>(valid, StringComparer.OrdinalIgnoreCase)
        {
            [bounded.Key] = (bounded.Maximum + 1).ToString(CultureInfo.InvariantCulture)
        };
        Throws<InvalidOperationException>(() => WorldSettingsService.ValidateProfileValues(invalid));

        var document = PalWorldIniDocument.Parse("[/Script/Pal.PalGameWorldSettings]\nOptionSettings=(ServerPlayerMaxNum=32)");
        Throws<InvalidOperationException>(() => document.SetValue("ServerPlayerMaxNum", "129"));
        document.SetValue("ServerPlayerMaxNum", "128");
    }

    internal static string RenderProfileIni(IReadOnlyDictionary<string, string> values) =>
        "[/Script/Pal.PalGameWorldSettings]\nOptionSettings=(" +
        string.Join(',', WorldSettingsService.ProfileDefinitions.Select(definition => $"{definition.Key}={values[definition.Key]}")) + ")";
}
