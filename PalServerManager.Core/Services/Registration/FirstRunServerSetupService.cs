using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

// Keeps first-run registration and attachment one logical operation for callers.
public sealed class FirstRunServerSetupService(ServerRegistryService registry, ServerStateService serverState)
{
    public async Task<ServerAttachCheck> CheckAttachAsync(string serverExe, CancellationToken cancellationToken = default)
    {
        var root = ServerRegistryService.ValidateSelectedExe(serverExe);
        var document = await registry.LoadAsync(cancellationToken);
        var server = document.Servers.FirstOrDefault(item => string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.ServerRoot)), Path.TrimEndingDirectorySeparator(root),
            StringComparison.OrdinalIgnoreCase)) ?? RegisteredServer.Create("预检", root);
        return await serverState.CheckAttachAsync(server, cancellationToken);
    }

    public async Task<RegisteredServer> RegisterAndAttachAsync(string serverExe, string displayName,
        CancellationToken cancellationToken = default)
    {
        var check = await CheckAttachAsync(serverExe, cancellationToken);
        if (!check.CanAttach) throw new InvalidOperationException(string.Join(Environment.NewLine, check.Issues));
        var registered = await registry.RegisterFromExeAsync(serverExe, displayName, cancellationToken);
        try
        {
            await serverState.AttachAsync(registered, cancellationToken);
            return registered;
        }
        catch
        {
            // Attachment stages Manager state transactionally. Remove only the new registry entry so a
            // failed first run remains a pending selection rather than a misleading registered server.
            await registry.RemoveRegistrationAsync(registered.Id, CancellationToken.None);
            throw;
        }
    }
}
