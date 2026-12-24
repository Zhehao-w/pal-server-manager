using System.Collections.Concurrent;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

// One writer per local installation, including services built from separate registrations.
// User commands never queue behind other user commands. Daily maintenance may finish first.
internal sealed class ServerOperations
{
    private static readonly ConcurrentDictionary<string, ServerOperations> ByRoot = new(StringComparer.OrdinalIgnoreCase);
    internal static ServerOperations For(PalContext context) =>
        ByRoot.GetOrAdd(PathSafety.Normalize(context.ServerPaths.ServerRoot), static _ => new());

    private readonly SemaphoreSlim _writer = new(1, 1);
    private int _requested;
    internal bool IsBusy => Volatile.Read(ref _requested) != 0;

    internal async Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _requested, 1) != 0)
            throw new InvalidOperationException("另一个服务器操作正在进行，请稍候。");
        try
        {
            await _writer.WaitAsync(ct);
            try { return await work(); }
            finally { _writer.Release(); }
        }
        finally { Volatile.Write(ref _requested, 0); }
    }

    internal Task RunAsync(Func<Task> work, CancellationToken ct = default) =>
        RunAsync(async () => { await work(); return true; }, ct);

    internal async Task MaintainAsync(Func<Task> work)
    {
        await _writer.WaitAsync();
        try { await work(); }
        finally { _writer.Release(); }
    }
}
