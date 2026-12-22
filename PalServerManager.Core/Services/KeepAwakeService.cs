using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HaoHaoTianTian.PalHR.Services;

// A process-owned power request survives async thread switches and ends with the Manager.
public sealed class KeepAwakeService : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Func<IDisposable> _acquire;
    private IDisposable? _request;
    private bool _disposed;

    public KeepAwakeService() : this(() => new SystemRequest()) { }
    internal KeepAwakeService(Func<IDisposable> acquire) => _acquire = acquire;

    public bool IsProtectionActive { get { lock (_gate) return _request != null; } }

    public void SetRunning(bool running)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (running) _request ??= _acquire();
            else Release();
        }
    }

    private void Release()
    {
        _request?.Dispose();
        _request = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Release();
        }
    }

    private sealed class SystemRequest : IDisposable
    {
        // REASON_CONTEXT on Windows x64 includes a 24-byte union. Only use SimpleReasonString.
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Size = 32)]
        private struct ReasonContext
        {
            public uint Version;
            public uint Flags;
            [MarshalAs(UnmanagedType.LPWStr)] public string Reason;
        }

        private const int SystemRequired = 1;
        private readonly SafeFileHandle _handle;

        public SystemRequest()
        {
            var reason = new ReasonContext { Version = 0, Flags = 1, Reason = "PalServerManager · PalServer 正在运行" };
            _handle = PowerCreateRequest(ref reason);
            if (_handle.IsInvalid || !PowerSetRequest(_handle, SystemRequired))
            {
                var error = Marshal.GetLastWin32Error();
                _handle.Dispose();
                throw new Win32Exception(error);
            }
        }

        public void Dispose()
        {
            PowerClearRequest(_handle, SystemRequired);
            _handle.Dispose();
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext context);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool PowerSetRequest(SafeFileHandle handle, int type);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool PowerClearRequest(SafeFileHandle handle, int type);
    }
}
