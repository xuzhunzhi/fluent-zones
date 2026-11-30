using System.Runtime.InteropServices;

namespace FluentZones.Core;

/// <summary>
/// 规则模式下的窗口拾取器：装一个低层鼠标 + 键盘钩子，下一次左键点击时吞掉点击，
/// 把目标顶层窗口句柄交给 UI；Esc 取消。只在拾取期间存在。
/// </summary>
public sealed class WindowRulePicker : IDisposable
{
    private const int WmQuit = 0x0012;

    private readonly ManualResetEventSlim _ready = new(false);
    private readonly object _gate = new();

    private Thread? _thread;
    private uint _threadId;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private NativeMethods.HookProc? _mouseProc;
    private NativeMethods.HookProc? _keyProc;
    private Exception? _startupError;
    private volatile bool _stop;
    private IntPtr _pendingPick;
    private bool _swallowUp;

    /// <summary>已经完成拾取（在钩子线程触发，UI 需切回自己的线程）。</summary>
    public event Action<IntPtr>? Picked;

    public event Action? Cancelled;

    public void Start()
    {
        lock (_gate)
        {
            if (_thread is { IsAlive: true })
            {
                return;
            }

            _stop = false;
            _pendingPick = IntPtr.Zero;
            _swallowUp = false;
            _ready.Reset();
            _thread = new Thread(HookLoop)
            {
                IsBackground = true,
                Name = "FluentZones.WindowRulePicker",
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        if (!_ready.Wait(TimeSpan.FromSeconds(5)) || _startupError != null ||
            _mouseHook == IntPtr.Zero || _keyboardHook == IntPtr.Zero)
        {
            throw new InvalidOperationException("规则窗口拾取器启动失败", _startupError);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _stop = true;

            if (_mouseHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }

            if (_keyboardHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_keyboardHook);
                _keyboardHook = IntPtr.Zero;
            }

            if (_thread != null && _thread.IsAlive)
            {
                NativeMethods.PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
                _thread.Join(TimeSpan.FromSeconds(2));
            }

            _thread = null;
        }
    }

    public void Dispose()
    {
        Stop();
        _ready.Dispose();
    }

    private void HookLoop()
    {
        _threadId = NativeMethods.GetCurrentThreadId();

        try
        {
            _mouseProc = MouseProc;
            _keyProc = KeyProc;

            _mouseHook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_MOUSE_LL, _mouseProc, NativeMethods.GetModuleHandle(null), 0);
            _keyboardHook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_KEYBOARD_LL, _keyProc, NativeMethods.GetModuleHandle(null), 0);

            if (_mouseHook == IntPtr.Zero || _keyboardHook == IntPtr.Zero)
            {
                throw new InvalidOperationException("SetWindowsHookEx 失败");
            }
        }
        catch (Exception ex)
        {
            _startupError = ex;
            _ready.Set();
            return;
        }

        _ready.Set();

        while (!_stop && NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessage(ref msg);
        }

        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }

        if (_keyboardHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
    }

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var message = wParam.ToInt32();
            if (message == NativeMethods.WM_LBUTTONDOWN)
            {
                var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                var under = NativeMethods.WindowFromPoint(info.pt);
                var root = under == IntPtr.Zero
                    ? IntPtr.Zero
                    : NativeMethods.GetAncestor(under, NativeMethods.GA_ROOT);

                // 点到自己程序的窗口不拾取：让点击正常落到按钮/对话框上。
                NativeMethods.GetWindowThreadProcessId(root, out var pid);
                if (root == IntPtr.Zero || pid == (uint)Environment.ProcessId)
                {
                    return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                }

                _pendingPick = root;
                _swallowUp = true;
                return new IntPtr(1);
            }

            if (message == NativeMethods.WM_LBUTTONUP && _swallowUp)
            {
                _swallowUp = false;
                var picked = _pendingPick;
                _pendingPick = IntPtr.Zero;
                if (picked != IntPtr.Zero)
                {
                    Picked?.Invoke(picked);
                }

                return new IntPtr(1);
            }

            if (message == NativeMethods.WM_MOUSEMOVE)
            {
                NativeMethods.SetCursor(NativeMethods.LoadCursor(
                    IntPtr.Zero, NativeMethods.IDC_CROSS));
            }
        }

        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && wParam.ToInt32() == NativeMethods.WM_KEYDOWN)
        {
            var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
            if (info.vkCode == NativeMethods.VK_ESCAPE)
            {
                _pendingPick = IntPtr.Zero;
                _swallowUp = false;
                Cancelled?.Invoke();
                return new IntPtr(1);
            }
        }

        return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }
}
