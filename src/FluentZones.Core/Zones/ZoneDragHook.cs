using System.Runtime.InteropServices;
using System.Text;

namespace FluentZones.Core;

/// <summary>
/// 工作区拖拽器：不创建任何窗口、不画任何东西，只装一个低层鼠标钩子。
/// 鼠标在分隔线附近按下 → 进入拖拽；移动 → 改切分比例并重排两侧窗口；
/// 离开分隔线 → 恢复箭头。因为屏幕上没有覆盖层，所以不会抢窗口的 hover/点击。
/// </summary>
public sealed class ZoneDragHook : IDisposable
{
    private const int HitRadius = 10;

    private readonly object _gate = new();
    private readonly ManualResetEventSlim _ready = new(false);

    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hook;
    private NativeMethods.HookProc? _proc;
    private ZoneWorkspace? _workspace;
    private ZoneNode? _dragging;

    /// <summary>正在拖分隔线（这时外部窗口变化不要抢着重排）。</summary>
    public bool IsDragging
    {
        get
        {
            lock (_gate)
            {
                return _dragging != null;
            }
        }
    }
    private WindowRect _area;
    private Exception? _startupError;

    /// <summary>拖拽改变了比例（参数是当前工作区，外部据此重排窗口）。</summary>
    public event Action<ZoneWorkspace>? Changed;

    public void Start()
    {
        if (_thread != null)
        {
            return;
        }

        _thread = new Thread(HookLoop)
        {
            IsBackground = true,
            Name = "FluentZones.ZoneDragHook",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();

        if (!_ready.Wait(TimeSpan.FromSeconds(10)) || _startupError != null || _hook == IntPtr.Zero)
        {
            throw new InvalidOperationException(Loc.T("分区拖拽钩子启动失败"), _startupError);
        }
    }

    public void Show(ZoneWorkspace workspace)
    {
        lock (_gate)
        {
            _workspace = workspace;
            _area = workspace.Area;
        }
    }

    public void Refresh(ZoneWorkspace workspace) => Show(workspace);

    public void Hide()
    {
        lock (_gate)
        {
            _dragging = null;
            _workspace = null;
        }
    }

    private void HookLoop()
    {
        _threadId = NativeMethods.GetCurrentThreadId();

        try
        {
            _proc = HookProc;
            _hook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_MOUSE_LL, _proc, NativeMethods.GetModuleHandle(null), 0);

            if (_hook == IntPtr.Zero)
            {
                throw new InvalidOperationException(Loc.T("SetWindowsHookEx 失败"));
            }
        }
        catch (Exception ex)
        {
            _startupError = ex;
            _ready.Set();
            return;
        }

        _ready.Set();

        while (NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessage(ref msg);
        }

        NativeMethods.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
            var message = wParam.ToInt32();

            if (message == NativeMethods.WM_LBUTTONDOWN)
            {
                var node = FindDivider(info.pt.X, info.pt.Y);

                // 落在窗口之间的缝隙里：抢点击。
                // 落在窗口的缩放边框上（贴着分隔线）：也抢——否则会变成原生窗口缩放，
                // 工作区大小反而不动。窗口的标题栏/客户区仍然放行。
                if (node != null &&
                    (!IsOverWindow(info.pt.X, info.pt.Y) ||
                     IsOverResizeBorder(info.pt.X, info.pt.Y)))
                {
                    lock (_gate)
                    {
                        _dragging = node;
                    }

                    SetCursor(horizontal: node.Horizontal);
                    return new IntPtr(1);   // 吃掉这次点击，别传给下面的窗口
                }
            }
            else if (message == NativeMethods.WM_MOUSEMOVE)
            {
                ZoneNode? dragging;
                ZoneWorkspace? ws;
                lock (_gate)
                {
                    dragging = _dragging;
                    ws = _workspace;
                }

                if (dragging != null && ws != null)
                {
                    // 按住 Ctrl 只动当前这条缝（拆开两个日）；否则同高的两条横缝合并成一条一起走
                    var snap = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) == 0;
                    if (ws.Drag(dragging, info.pt.X, info.pt.Y, snap))
                    {
                        Changed?.Invoke(ws);
                    }

                    return CallNext(nCode, wParam, lParam);
                }

                var hover = FindDivider(info.pt.X, info.pt.Y);
                if (hover != null && !IsOverWindow(info.pt.X, info.pt.Y))
                {
                    SetCursor(horizontal: hover.Horizontal);
                }
            }
            else if (message == NativeMethods.WM_LBUTTONUP)
            {
                bool wasDragging;
                lock (_gate)
                {
                    wasDragging = _dragging != null;
                    _dragging = null;
                }

                if (wasDragging)
                {
                    return new IntPtr(1);
                }
            }
        }

        return CallNext(nCode, wParam, lParam);
    }

    private IntPtr CallNext(int nCode, IntPtr wParam, IntPtr lParam) =>
        NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);

    private static void SetCursor(bool horizontal) =>
        NativeMethods.SetCursor(NativeMethods.LoadCursor(
            IntPtr.Zero,
            horizontal ? NativeMethods.IDC_SIZEWE : NativeMethods.IDC_SIZENS));

    /// <summary>
    /// 点是否落在一个可见窗口的矩形里（桌面/任务栏不算）。落在窗口里时不能抢点击，
    /// 否则标题栏按钮、窗口拖动都会被钩子吃掉。
    /// </summary>
    private static bool IsOverWindow(int x, int y)
    {
        var hwnd = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = x, Y = y });
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        if (root == IntPtr.Zero)
        {
            return false;
        }

        var className = new StringBuilder(64);
        NativeMethods.GetClassName(root, className, className.Capacity);
        var cls = className.ToString();
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
        {
            return false;
        }

        var size = Marshal.SizeOf<NativeMethods.RECT>();
        if (NativeMethods.DwmGetWindowAttribute(
                root, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS, out var frame, size) == 0)
        {
            return x >= frame.Left - 1 && x < frame.Right + 1 &&
                   y >= frame.Top - 1 && y < frame.Bottom + 1;
        }

        return NativeMethods.GetWindowRect(root, out var rect) &&
               x >= rect.Left - 1 && x < rect.Right + 1 &&
               y >= rect.Top - 1 && y < rect.Bottom + 1;
    }

    /// <summary>点是否落在窗口的原生缩放边框上（贴着分隔线时优先按分隔线处理）。</summary>
    private static bool IsOverResizeBorder(int x, int y)
    {
        var hwnd = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = x, Y = y });
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        if (root == IntPtr.Zero || NativeMethods.IsHungAppWindow(root))
        {
            return false;
        }

        var lParam = unchecked((IntPtr)((y << 16) | (x & 0xFFFF)));
        var result = NativeMethods.SendMessageTimeout(
            root, NativeMethods.WM_NCHITTEST, IntPtr.Zero, lParam,
            NativeMethods.SMTO_ABORTIFHUNG, 50, out var hit);
        if (result == IntPtr.Zero)
        {
            return false;
        }

        var code = (int)hit.ToInt64();
        return code is NativeMethods.HTLEFT or NativeMethods.HTRIGHT or
            NativeMethods.HTTOP or NativeMethods.HTTOPLEFT or NativeMethods.HTTOPRIGHT or
            NativeMethods.HTBOTTOM or NativeMethods.HTBOTTOMLEFT or NativeMethods.HTBOTTOMRIGHT;
    }

    private ZoneNode? FindDivider(int x, int y)    {
        ZoneWorkspace? ws;
        lock (_gate)
        {
            ws = _workspace;
        }

        if (ws == null)
        {
            return null;
        }

        foreach (var divider in ws.Dividers())
        {
            if (HitRect(divider, ws.Gap, _area).Contains(x, y))
            {
                return divider.Node;
            }
        }

        return null;
    }

    private static NativeMethods.RECT HitRect(ZoneDivider divider, int gap, WindowRect area)
    {
        var region = divider.Region;

        if (divider.Horizontal)
        {
            var usable = Math.Max(region.Width - gap, 2);
            var firstWidth = (int)Math.Round(usable * divider.Node.Ratio);
            var x = region.Left + firstWidth + gap / 2;
            return new NativeMethods.RECT
            {
                Left = x - HitRadius,
                Right = x + HitRadius,
                Top = region.Top,
                Bottom = region.Bottom,
            };
        }

        var usableHeight = Math.Max(region.Height - gap, 2);
        var firstHeight = (int)Math.Round(usableHeight * divider.Node.Ratio);
        var y = region.Top + firstHeight + gap / 2;
        return new NativeMethods.RECT
        {
            Left = region.Left,
            Right = region.Right,
            Top = y - HitRadius,
            Bottom = y + HitRadius,
        };
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _dragging = null;
            _workspace = null;
        }

        if (_thread != null && _thread.IsAlive && _hook != IntPtr.Zero)
        {
            NativeMethods.PostThreadMessage(
                _threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
        }

        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
        _hook = IntPtr.Zero;
        _ready.Dispose();
    }
}
