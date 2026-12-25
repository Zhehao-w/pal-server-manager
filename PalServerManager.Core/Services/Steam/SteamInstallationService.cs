using HaoHaoTianTian.PalHR.Models;
using static HaoHaoTianTian.PalHR.Services.PathSafety;

namespace HaoHaoTianTian.PalHR.Services;

public sealed class SteamInstallationService(AppPaths app, ServerRegistryService registry)
{
    private readonly SteamCmdProvider provider = new();

    internal SteamInstallationService(AppPaths app, ServerRegistryService registry, SteamCmdProvider simulated)
        : this(app, registry) => provider = simulated;

    public async Task<SteamCmdInstallation> InstallAsync(string tools, string game, string args, RegisteredServer? source,
        bool registered, RegisteredServer? recover, IProgress<string> progress, CancellationToken ct, bool resume = false)
    {
        tools = ExplicitRoot(tools);
        game = ExplicitRoot(game);
        var paths = new ServerPaths(game);
        if (!resume) SteamServerOptions.Parse(args);
        ValidateDestination(tools, game, app, source);
        if (!resume && recover is null && Directory.Exists(paths.SavedRoot) && Directory.EnumerateFileSystemEntries(paths.SavedRoot).Any())
            throw new InvalidOperationException("目标已有存档或配置，不会覆盖。若已完成复制，请使用「重新定位」。");
        var document = await registry.LoadAsync(ct);
        if (document.Servers.Any(item => Overlaps(item.ServerRoot, tools) ||
                item.Id != recover?.Id && Overlaps(item.ServerRoot, game)))
            throw new InvalidOperationException("工具或安装目录与已有服务器重叠。");
        if (source is not null)
        {
            var context = PalContext.ForRegisteredServer(app, source);
            new ServerProcessService(context, new LoggingService(context)).RequireStopped();
            var state = new ServerStateService(app, new SafeFileService());
            if (registered && (await state.AssessAsync(source, ct)).Kind != ServerStateKind.Ready)
                throw new InvalidOperationException("请先完成原服务器接入，再迁移。");
            if (!registered && !(await state.CheckAttachAsync(source, ct)).CanAttach)
                throw new InvalidOperationException("请先解决原服务器的接入问题，再迁移。");
        }
        if (resume)
        {
            if (source is null || recover is not null || SteamCmdProvider.IsUpdatePending(game))
                throw new InvalidOperationException("请先完成 SteamCMD 安装，再继续迁移。");
            await provider.RequireApprovedToolAsync(game, tools, ct);
            var existing = provider.InspectInstallation(game);
            _ = SteamServerOptions.Read(paths);
            var migration = new SteamSavedMigrationService(app, progress);
            if (registered) await migration.MigrateRegisteredAsync(registry, source, game, ct, resume: true);
            else await migration.CopySavedAsync(source, game, ct, resume: true);
            return existing;
        }
        if (recover is not null) await provider.RequireApprovedToolAsync(game, tools, ct);
        var installed = await provider.InstallOrUpdatePalServerAsync(tools, game, ct, progress: progress);
        if (source is not null)
        {
            progress.Report("正在复制并校验存档和配置，请保持旧服务器关闭…");
            await SteamServerOptions.SaveAsync(paths, args, ct);
            var migration = new SteamSavedMigrationService(app, progress);
            if (registered) await migration.MigrateRegisteredAsync(registry, source, game, ct);
            else await migration.CopySavedAsync(source, game, ct);
        }
        else if (recover is null && !File.Exists(paths.SettingsPath) && File.Exists(paths.DefaultWorldSettingsPath))
            await new SafeFileService().WriteBytesAsync(paths.SettingsPath,
                await File.ReadAllBytesAsync(paths.DefaultWorldSettingsPath, ct), createOnly: true, cancellationToken: ct);
        return installed;
    }

    public static void ValidateDestination(string cmd, string target, AppPaths app, RegisteredServer? source)
    {
        if (Overlaps(cmd, target) || Overlaps(cmd, app.LocalStateRoot) ||
            Overlaps(target, app.InstallRoot) || Overlaps(target, app.LocalStateRoot) ||
            (source is not null && (Overlaps(source.ServerRoot, target) || Overlaps(source.ServerRoot, cmd))))
            throw new InvalidOperationException("SteamCMD、服务器、原服务器与管理器数据不能重叠。");
        if (SteamDesktopProvenance.IsSteamLibraryInstall(cmd, tool: true) || SteamDesktopProvenance.IsSteamLibraryInstall(target))
            throw new InvalidOperationException("请使用 Steam 游戏库以外的目录。");
    }

    public static string ExplicitRoot(string value)
    {
        if (!Path.IsPathFullyQualified(value)) throw new InvalidOperationException("请输入完整路径，例如 D:\\PalServers\\Palworld。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
    }

}
