using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Win10MediaOsd;

/// <summary>
/// Event-driven low-level keyboard hook that listens only for media and volume keys.
/// Posts directly to the UI window message queue with zero heap allocations.
/// </summary>
internal sealed class MediaKeyHook : IDisposable
{
    private readonly NativeMethods.LowLevelKeyboardProc _proc;
    private readonly IntPtr _targetHwnd;
    private IntPtr _hookId;
    private bool _disposed;

    public MediaKeyHook(IntPtr targetHwnd)
    {
        _targetHwnd = targetHwnd;
        _proc = HookCallback;
        using Process curProcess = Process.GetCurrentProcess();
        using ProcessModule? curModule = curProcess.MainModule;
        IntPtr moduleHandle = NativeMethods.GetModuleHandle(curModule?.ModuleName);
        _hookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _proc, moduleHandle, 0);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            if (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN)
            {
                int vkCode = Marshal.ReadInt32(lParam);
                if (IsMediaOrVolumeKey(vkCode))
                {
                    NativeMethods.PostMessage(_targetHwnd, NativeMethods.WM_APP_MEDIAKEY, (IntPtr)vkCode, IntPtr.Zero);
                }
            }
        }

        return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private static bool IsMediaOrVolumeKey(int vkCode) => vkCode is
        NativeMethods.VK_VOLUME_MUTE or
        NativeMethods.VK_VOLUME_DOWN or
        NativeMethods.VK_VOLUME_UP or
        NativeMethods.VK_MEDIA_NEXT_TRACK or
        NativeMethods.VK_MEDIA_PREV_TRACK or
        NativeMethods.VK_MEDIA_STOP or
        NativeMethods.VK_MEDIA_PLAY_PAUSE;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_hookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }
}
