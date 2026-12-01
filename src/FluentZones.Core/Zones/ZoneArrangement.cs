namespace FluentZones.Core;

/// <summary>
/// 窗口与槽位的排列回退搜索。
///
/// 现有 <see cref="ZoneWorkspace.FitToMinimumSizes"/> 只能在一个“固定拓扑 + 固定窗口顺序”下
/// 把分界线推到刚好满足最小尺寸；推不动时上层只能最小化窗口。这里补上“换排列”的解空间：
/// 先保持用户/自然主窗与当前拓扑，只重新分配窗口；必要时再换主窗（由调用方决定是否询问）。
/// </summary>
public static class ZoneArrangement
{
    private const int MaxPermutationWindows = 7;
    private const int DefaultEvaluationBudget = 20000;

    /// <summary>
    /// 标题栏交换的回退：保持当前拓扑与分隔线，只把 <paramref name="firstHandle"/> 放到
    /// <paramref name="secondHandle"/> 原来的叶子，反向同理，其余窗口做排列。
    /// 返回 null 表示当前拓扑下无论怎么换都放不下。
    /// </summary>
    public static ZoneWorkspace? FindForSwap(
        ZoneWorkspace workspace,
        IntPtr firstHandle,
        IntPtr secondHandle,
        out int movedCount,
        int budget = 5000)
    {
        movedCount = 0;

        var ordered = workspace.WindowsInOrder();
        var firstIndex = IndexOf(ordered, firstHandle);
        var secondIndex = IndexOf(ordered, secondHandle);
        if (firstIndex < 0 || secondIndex < 0 || firstIndex == secondIndex)
        {
            return null;
        }

        // 拖拽语义：first 必须落到 second 原来的槽位；second 不强制回 first 的旧槽位，
        // 它可以和其余窗口一起被重新分配，否则“原主窗塞不下”时永远救不回来。
        var firstWindow = ordered[firstIndex];
        var restPositions = Enumerable.Range(0, ordered.Count)
            .Where(index => index != secondIndex)
            .ToArray();
        var restWindows = ordered
            .Where(window => window.Handle != firstWindow.Handle)
            .ToArray();

        ZoneWorkspace? best = null;
        var bestMoved = int.MaxValue;

        void Consider(WindowInfo[] order)
        {
            if (budget-- <= 0)
            {
                return;
            }

            var moved = 0;
            for (var i = 0; i < order.Length; i++)
            {
                if (order[i].Handle != ordered[i].Handle)
                {
                    moved++;
                }
            }

            if (moved >= bestMoved)
            {
                return;
            }

            var candidate = workspace.Clone();
            if (!candidate.ReassignWindows(order) || !candidate.TryFitToMinimumSizes())
            {
                return;
            }

            best = candidate;
            bestMoved = moved;
        }

        // 直接交换（其余窗口原地不动）是改动最小的候选，先试。
        var direct = ordered.ToArray();
        direct[firstIndex] = ordered[secondIndex];
        direct[secondIndex] = ordered[firstIndex];
        Consider(direct);
        if (best != null && bestMoved <= 2)
        {
            movedCount = bestMoved;
            return best;
        }

        // 再排列所有其余窗口，让原主窗可以落到其他更宽/更高的槽位。
        foreach (var tail in Permutations(restWindows))
        {
            if (budget <= 0)
            {
                break;
            }

            var order = new WindowInfo[ordered.Count];
            order[secondIndex] = firstWindow;
            for (var i = 0; i < restPositions.Length; i++)
            {
                order[restPositions[i]] = tail[i];
            }

            Consider(order);
        }

        movedCount = best == null ? 0 : bestMoved;
        return best;
    }

    /// <summary>
    /// 进入工作区/新窗口入槽的回退：按布局类型枚举窗口顺序，找到一组按声明最小尺寸
    /// 能放下的分配。自然主窗（windows[0]）优先；只有 <paramref name="allowMainSwap"/>
    /// 时才返回需要换主窗的解，并通过 <paramref name="mainSwap"/> 交给 UI 确认。
    /// </summary>
    public static ZoneWorkspace? FindForWindows(
        LayoutKind kind,
        IReadOnlyList<WindowInfo> windows,
        WindowRect area,
        int gap,
        int columnsLimit,
        bool allowMainSwap,
        out WindowInfo? mainSwap,
        int budget = DefaultEvaluationBudget)
    {
        mainSwap = null;
        if (windows.Count == 0)
        {
            return null;
        }

        // 3–6 窗的 Grid 已有一套全排列搜索（且带换主窗），直接复用，避免重复搜索。
        if (kind == LayoutKind.Grid && windows.Count is >= 3 and <= 6)
        {
            var plan = ZoneWorkspace.PlanGrid(windows, area, gap, keepMain: !allowMainSwap);
            if (plan != null && plan.Value.Workspace.TryFitToMinimumSizes())
            {
                return plan.Value.Workspace;
            }

            if (allowMainSwap && plan?.MainSwapRequested is { } requested)
            {
                if (plan.Value.Workspace.TryFitToMinimumSizes())
                {
                    mainSwap = requested;
                    return plan.Value.Workspace;
                }
            }
        }

        var natural = windows.ToArray();
        if (TryBuild(kind, natural, area, gap, columnsLimit, out var workspace))
        {
            return workspace;
        }

        if (windows.Count > MaxPermutationWindows)
        {
            foreach (var order in HeuristicOrders(windows, allowMainSwap))
            {
                if (!allowMainSwap && order[0].Handle != windows[0].Handle)
                {
                    continue;
                }

                if (TryBuild(kind, order, area, gap, columnsLimit, out workspace))
                {
                    if (order[0].Handle != windows[0].Handle)
                    {
                        mainSwap = order[0];
                    }

                    return workspace;
                }
            }

            return null;
        }

        // 自然主窗优先：固定 first，只排其余窗口。
        foreach (var tail in Permutations(windows.Skip(1).ToArray()))
        {
            if (budget-- <= 0)
            {
                return null;
            }

            var order = new[] { windows[0] }.Concat(tail).ToArray();
            if (TryBuild(kind, order, area, gap, columnsLimit, out workspace))
            {
                return workspace;
            }
        }

        if (!allowMainSwap)
        {
            return null;
        }

        // 自然主窗无解：逐个换主窗，其余窗口全排列。
        for (var mainIndex = 1; mainIndex < windows.Count; mainIndex++)
        {
            var main = windows[mainIndex];
            var rest = windows.Where((_, index) => index != mainIndex).ToArray();
            foreach (var tail in Permutations(rest))
            {
                if (budget-- <= 0)
                {
                    return null;
                }

                var order = new[] { main }.Concat(tail).ToArray();
                if (TryBuild(kind, order, area, gap, columnsLimit, out workspace))
                {
                    mainSwap = main;
                    return workspace;
                }
            }
        }

        return null;
    }

    private static bool TryBuild(
        LayoutKind kind,
        WindowInfo[] order,
        WindowRect area,
        int gap,
        int columnsLimit,
        out ZoneWorkspace workspace)
    {
        workspace = kind == LayoutKind.Columns
            ? ZoneWorkspace.PlanColumns(order, area, gap, columnsLimit)
            : ZoneWorkspace.Create(kind, order, area, gap);
        return workspace.TryFitToMinimumSizes();
    }

    private static IEnumerable<WindowInfo[]> Permutations(IReadOnlyList<WindowInfo> items)
    {
        if (items.Count == 0)
        {
            yield return Array.Empty<WindowInfo>();
            yield break;
        }

        if (items.Count == 1)
        {
            yield return new[] { items[0] };
            yield break;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var head = items[i];
            var rest = new WindowInfo[items.Count - 1];
            var write = 0;
            for (var j = 0; j < items.Count; j++)
            {
                if (j != i)
                {
                    rest[write++] = items[j];
                }
            }

            foreach (var tail in Permutations(rest))
            {
                var order = new WindowInfo[items.Count];
                order[0] = head;
                Array.Copy(tail, 0, order, 1, tail.Length);
                yield return order;
            }
        }
    }

    private static IEnumerable<WindowInfo[]> HeuristicOrders(
        IReadOnlyList<WindowInfo> windows, bool allowMainSwap)
    {
        yield return windows.ToArray();

        var byArea = windows
            .OrderByDescending(RequiredArea)
            .ToArray();
        yield return byArea;

        var mains = allowMainSwap
            ? byArea.Take(4)
            : new[] { windows[0] };

        foreach (var main in mains)
        {
            var rest = windows
                .Where(window => window.Handle != main.Handle)
                .OrderByDescending(RequiredArea);
            yield return new[] { main }.Concat(rest).ToArray();
        }
    }

    private static long RequiredArea(WindowInfo window) =>
        (long)ZoneWorkspace.DeclaredMinWidth(window) *
        ZoneWorkspace.DeclaredMinHeight(window);

    private static int IndexOf(IReadOnlyList<WindowInfo> windows, IntPtr handle)
    {
        for (var i = 0; i < windows.Count; i++)
        {
            if (windows[i].Handle == handle)
            {
                return i;
            }
        }

        return -1;
    }
}
