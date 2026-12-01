using System.Text;

namespace FluentZones.Core;

/// <summary>
/// 窗口级排除规则：按进程 + 窗口类（+ 可选标题子串）排除某个窗口类型，
/// 而不是整个程序。例如只排除 QQ 的图片查看器 / QQ 空间窗口，其它 QQ 窗口照常参与。
/// </summary>
public sealed class WindowRule
{
    public string ProcessName { get; set; } = string.Empty;

    public string ClassName { get; set; } = string.Empty;

    public string TitleContains { get; set; } = string.Empty;

    public bool MatchProcess { get; set; } = true;

    public bool MatchClass { get; set; } = true;

    public bool MatchTitle { get; set; }

    public bool Matches(WindowInfo window)
    {
        var hasCriterion =
            (MatchProcess && ProcessName.Length > 0) ||
            (MatchClass && ClassName.Length > 0) ||
            (MatchTitle && TitleContains.Length > 0);
        if (!hasCriterion)
        {
            return false;
        }

        if (MatchProcess && ProcessName.Length > 0)
        {
            var process = ZoneWhitelist.ProcessName(window.ProcessId);
            if (!process.Equals(ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (MatchClass && ClassName.Length > 0 &&
            !ClassName.Equals(window.ClassName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (MatchTitle && TitleContains.Length > 0 &&
            !window.Title.Contains(TitleContains, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public string Display
    {
        get
        {
            var parts = new List<string>();
            if (MatchProcess && ProcessName.Length > 0)
            {
                parts.Add(ProcessName);
            }

            if (MatchClass && ClassName.Length > 0)
            {
                parts.Add(Loc.F($"类 {ClassName}"));
            }

            if (MatchTitle && TitleContains.Length > 0)
            {
                parts.Add(Loc.F($"标题含“{TitleContains}”"));
            }

            return parts.Count > 0 ? string.Join(" · ", parts) : Loc.T("(空规则)");
        }
    }

    /// <summary>从窗口句柄抓取进程名、类名、标题，生成一条默认规则的草稿。</summary>
    public static WindowRule Capture(IntPtr hwnd)
    {
        var rule = new WindowRule();
        if (hwnd == IntPtr.Zero)
        {
            return rule;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var processId);
        rule.ProcessName = ZoneWhitelist.ProcessName(processId);

        var className = new StringBuilder(256);
        NativeMethods.GetClassName(hwnd, className, className.Capacity);
        rule.ClassName = className.ToString();

        var title = new StringBuilder(512);
        NativeMethods.GetWindowText(hwnd, title, title.Capacity);
        rule.TitleContains = title.ToString();

        // 默认按“进程 + 类名”排除这个窗口类型；类名为空时才退到标题。
        rule.MatchProcess = rule.ProcessName.Length > 0;
        rule.MatchClass = rule.ClassName.Length > 0;
        rule.MatchTitle = rule.ClassName.Length == 0 && rule.TitleContains.Length > 0;
        return rule;
    }
}

/// <summary>分区工作区窗口规则仓库。LayoutService.GetZoneWindows 枚举时过滤；一次性布局不受影响。</summary>
public static class WindowRuleStore
{
    private static volatile WindowRule[] _rules = Array.Empty<WindowRule>();

    public static IReadOnlyList<WindowRule> Rules => _rules;

    public static void SetRules(IEnumerable<WindowRule>? rules) =>
        _rules = rules?.ToArray() ?? Array.Empty<WindowRule>();

    public static bool IsExcluded(WindowInfo window)
    {
        var rules = _rules;
        foreach (var rule in rules)
        {
            if (rule.Matches(window))
            {
                return true;
            }
        }

        return false;
    }
}
