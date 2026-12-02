namespace FluentZones.Core;

public static class LayoutNames
{
    public static string Display(LayoutKind kind) => kind switch
    {
        LayoutKind.Cascade => Loc.T("层叠窗口"),
        LayoutKind.Columns => Loc.T("左右并排"),
        LayoutKind.Rows => Loc.T("上下堆叠"),
        LayoutKind.Grid => Loc.T("网格平铺"),
        LayoutKind.MainLeft => Loc.T("主窗在左"),
        _ => kind.ToString(),
    };

    public static string Description(LayoutKind kind) => kind switch
    {
        LayoutKind.Cascade => Loc.T("按 Z 序错开，露出每个窗口的标题栏"),
        LayoutKind.Columns => Loc.T("按各窗口最小宽度分配，放不下自动分行"),
        LayoutKind.Rows => Loc.T("单列纵向堆叠，按各窗口最小高度分配"),
        LayoutKind.Grid => Loc.T("自动挑一个放得下最小尺寸的宫格"),
        LayoutKind.MainLeft => Loc.T("前台窗口在左，其余按最小高度在右侧堆叠"),
        _ => string.Empty,
    };
}

/// <summary>热键对应的动作，例如 "Cascade"、"Grid:All"、"Restore"、"Zones"。</summary>
public readonly record struct HotkeyAction(
    bool IsRestore,
    LayoutKind Kind,
    LayoutScope Scope,
    bool IsZones = false,
    bool IsRotate = false,
    bool IsRotateBackward = false)
{
    public static HotkeyAction Zones => new(false, default, LayoutScope.CursorMonitor, true);

    /// <summary>队列轮换：把队首窗口轮到主槽；反向从队尾取。</summary>
    public static HotkeyAction RotateQueue(bool backward) =>
        new(false, default, LayoutScope.CursorMonitor, false, true, backward);

    public string DisplayName => IsZones
        ? Loc.T("分区模式（拖拽分隔线）")
        : IsRotate
            ? (IsRotateBackward ? Loc.T("队列轮换（上一个）") : Loc.T("队列轮换（下一个）"))
            : IsRestore
                ? Loc.T("还原上一次布局")
                : LayoutNames.Display(Kind) + (Scope == LayoutScope.AllMonitors ? Loc.T("（所有显示器）") : string.Empty);

    public static bool TryParse(string? text, out HotkeyAction action)
    {
        action = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        var scope = LayoutScope.CursorMonitor;
        var colon = value.IndexOf(':');
        if (colon > 0)
        {
            var suffix = value[(colon + 1)..];
            if (suffix.Equals("All", StringComparison.OrdinalIgnoreCase))
            {
                scope = LayoutScope.AllMonitors;
            }

            value = value[..colon];
        }

        if (value.Equals("Zones", StringComparison.OrdinalIgnoreCase))
        {
            action = new HotkeyAction(false, default, scope, true);
            return true;
        }

        if (value.Equals("RotateQueue", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("RotateQueueForward", StringComparison.OrdinalIgnoreCase))
        {
            action = HotkeyAction.RotateQueue(backward: false);
            return true;
        }

        if (value.Equals("RotateQueueBackward", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("RotateQueueBack", StringComparison.OrdinalIgnoreCase))
        {
            action = HotkeyAction.RotateQueue(backward: true);
            return true;
        }

        if (value.Equals("Restore", StringComparison.OrdinalIgnoreCase))
        {
            action = new HotkeyAction(true, default, scope);
            return true;
        }

        if (Enum.TryParse<LayoutKind>(value, ignoreCase: true, out var kind))
        {
            action = new HotkeyAction(false, kind, scope);
            return true;
        }

        return false;
    }

    public override string ToString()
    {
        if (IsZones)
        {
            return "Zones";
        }

        if (IsRotate)
        {
            return IsRotateBackward ? "RotateQueueBackward" : "RotateQueue";
        }

        if (IsRestore)
        {
            return "Restore";
        }

        return Scope == LayoutScope.AllMonitors ? $"{Kind}:All" : Kind.ToString();
    }
}
