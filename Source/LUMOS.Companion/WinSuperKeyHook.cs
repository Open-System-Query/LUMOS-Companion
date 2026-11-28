using System.Runtime.InteropServices;

namespace LUMOS.Companion;

/// <summary>
/// Focus-scoped Windows low-level keyboard hook that captures the physical Windows (Super) key
/// ONLY while the LUMOS-Companion window is active and connected, preventing the host Start Menu
/// from stealing Super press/hold gestures used for LUMOS Start and 2-App Side-by-Side Multitask.
/// No-op on Linux and macOS (which deliver Super/Meta events natively via Avalonia).
/// </summary>
internal sealed class WinSuperKeyHook : IDisposable
{
    private const Int32 WhKeyboardLl = 13;
    private const Int32 WmKeyDown = 0x0100;
    private const Int32 WmKeyUp = 0x0101;
    private const Int32 WmSysKeyDown = 0x0104;
    private const Int32 WmSysKeyUp = 0x0105;
    private const Int32 VkLWin = 0x5B;
    private const Int32 VkRWin = 0x5C;

    private delegate IntPtr LowLevelKeyboardProc(Int32 nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public UInt32 VkCode;
        public UInt32 ScanCode;
        public UInt32 Flags;
        public UInt32 Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(Int32 idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, UInt32 dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern Boolean UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, Int32 nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(String? lpModuleName);

    private readonly Func<Boolean> _shouldCapture;
    private readonly Action<Boolean> _onSuperChanged;
    private readonly LowLevelKeyboardProc _proc;
    private IntPtr _hookHandle;
    private Boolean _superPressed;

    public WinSuperKeyHook(Func<Boolean> shouldCapture, Action<Boolean> onSuperChanged)
    {
        _shouldCapture = shouldCapture;
        _onSuperChanged = onSuperChanged;
        _proc = HookCallback;

        if (OperatingSystem.IsWindows())
        {
            _hookHandle = SetWindowsHookExW(WhKeyboardLl, _proc, GetModuleHandleW(null), 0);
        }
    }

    private IntPtr HookCallback(Int32 nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            KbdLlHookStruct info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            if (info.VkCode == VkLWin || info.VkCode == VkRWin)
            {
                Int32 msg = wParam.ToInt32();
                Boolean isDown = msg == WmKeyDown || msg == WmSysKeyDown;
                Boolean isUp = msg == WmKeyUp || msg == WmSysKeyUp;

                if (isDown && _shouldCapture())
                {
                    if (!_superPressed)
                    {
                        _superPressed = true;
                        _onSuperChanged(true);
                    }

                    return new IntPtr(1);
                }

                if (isUp && _superPressed)
                {
                    _superPressed = false;
                    _onSuperChanged(false);
                    return new IntPtr(1);
                }
            }
        }

        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
    }
}
