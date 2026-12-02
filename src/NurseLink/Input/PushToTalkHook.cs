using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NurseLink.Input;

/// <summary>
/// 전역 저수준 키보드 훅. 다른 프로그램(EMR 등)에 포커스가 있어도 키 입력을 받습니다.
/// 블루투스 마이크/헤드셋 버튼도 대부분 미디어 키(재생/일시정지 등)로 들어오므로 같은 훅으로 잡힙니다.
/// </summary>
public sealed class KeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    /// <summary>(가상키, 눌림 여부) → true 를 반환하면 그 키를 다른 프로그램에 전달하지 않음</summary>
    private readonly Func<int, bool, bool> _handler;
    private readonly LowLevelKeyboardProc _proc; // GC 되지 않도록 필드로 보관
    private IntPtr _hook;

    public KeyboardHook(Func<int, bool, bool> handler)
    {
        _handler = handler;
        _proc = HookCallback;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = (int)wParam;
            var vk = Marshal.ReadInt32(lParam);
            bool? down = msg is WM_KEYDOWN or WM_SYSKEYDOWN ? true : msg is WM_KEYUP or WM_SYSKEYUP ? false : null;
            if (down is { } d && _handler(vk, d)) return 1;
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }
}

/// <summary>지정한 키 하나의 누름/뗌만 알려주는 말하기 버튼 훅. 그 키는 다른 프로그램으로 전달되지 않습니다.</summary>
public sealed class PushToTalkHook : IDisposable
{
    private readonly KeyboardHook _hook;
    private readonly int _vk;
    private bool _down;

    public event Action? Pressed;
    public event Action? Released;

    public PushToTalkHook(int virtualKey)
    {
        _vk = virtualKey;
        _hook = new KeyboardHook(OnKey);
    }

    private bool OnKey(int vk, bool down)
    {
        if (vk != _vk) return false;
        if (down && !_down) // 키 반복 무시
        {
            _down = true;
            Pressed?.Invoke();
        }
        else if (!down && _down)
        {
            _down = false;
            Released?.Invoke();
        }
        return true;
    }

    public void Dispose() => _hook.Dispose();
}

/// <summary>설정 창에서 "아무 키나 눌러 등록"할 때 쓰는 일회성 캡처. 캡처 중엔 모든 키를 가로챕니다.</summary>
public sealed class KeyCapture : IDisposable
{
    public const int VK_ESCAPE = 0x1B;

    private readonly KeyboardHook _hook;
    private readonly Stopwatch _sw = new();
    private int _vk = -1;
    private bool _finished;

    /// <summary>(가상키, 누르고 있던 시간 ms). Esc 를 누르면 가상키 VK_ESCAPE 로 옴.</summary>
    public event Action<int, double>? Captured;

    public KeyCapture() => _hook = new KeyboardHook(OnKey);

    /// <summary>눌림은 왔는데 뗌 신호가 아직 없는 키 (뗌 신호를 안 보내는 장치 대비)</summary>
    public int PendingVirtualKey => _finished ? -1 : _vk;

    private bool OnKey(int vk, bool down)
    {
        if (_finished) return false;
        if (down && _vk < 0)
        {
            _vk = vk;
            _sw.Restart();
        }
        else if (!down && vk == _vk)
        {
            _finished = true;
            Captured?.Invoke(vk, _sw.Elapsed.TotalMilliseconds);
        }
        return true;
    }

    public void Dispose() => _hook.Dispose();
}
