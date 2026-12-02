namespace FluentZones.Core;

/// <summary>状态栏消息级别（Core 不认识 WinUI 的颜色/图标，由界面负责映射）。</summary>
public enum ZoneStatusLevel
{
    Info,
    Success,
    Warn,
    Error,
}

/// <summary>
/// 分区工作区的状态机：拥有当前 <see cref="ZoneWorkspace"/>（切分树）、参与的窗口句柄、
/// 显示器、布局类型，以及拖拽钩子、窗口事件监听和「去掉/恢复窗口缩放边框并持久化」的逻辑。
///
/// 它不引用 WinUI：枚举/摆放窗口、弹对话框、更新状态栏都通过构造时注入的委托与事件回到
/// MainWindow（UI 只做胶水）。进入 / 退出由 UI 调 <see cref="Enter"/> / <see cref="Exit"/>。
/// 行为与原先写在 MainWindow 里的实现保持一致。
/// </summary>
public sealed class ZoneSession : IDisposable
{
    private readonly Func<IReadOnlyList<WindowInfo>> _collectWindows;
    private readonly Func<IntPtr, WindowRect> _getArea;
    private readonly Func<int> _getGap;
    private readonly Func<int> _getColumnsLimit;
    private readonly Func<IReadOnlyList<string>>? _getWhitelist;
    private readonly Action<Action>? _postToUi;

    private readonly HashSet<IntPtr> _windowHandles = new();
    private readonly HashSet<IntPtr> _bordered = new();
    private readonly Dictionary<IntPtr, int> _styles = new();
    private readonly List<IntPtr> _lastOrder = new();
    private readonly List<(IntPtr Handle, bool WasTopmost)> _whitelistTopmost = new();
    private readonly HashSet<IntPtr> _initialWhitelistHandles = new();
    private readonly HashSet<uint> _fixedAskedProcesses = new();
    private readonly HashSet<uint> _fixedSkippedProcesses = new();
    private readonly HashSet<IntPtr> _unresizableHandles = new();
    private readonly Dictionary<IntPtr, int> _mismatchCounts = new();
    private readonly Dictionary<IntPtr, (int Width, int Height)> _aspectLocked = new();
    private readonly Dictionary<IntPtr, (int Width, int Height)> _lastActualSizes = new();
    private readonly Dictionary<IntPtr, int> _aspectCounts = new();
    private readonly ZonePlaceholderManager _placeholders = new();
    private readonly HashSet<IntPtr> _declinedNewcomers = new();
    private readonly HashSet<IntPtr> _pendingShow = new();

    // 最小化/最大化是“暂时离开槽位”，与关闭/移出不同：最小化会重排其它窗口，
    // 最大化保留槽位（还原后回到原位），两者都不应被 LOCATIONCHANGE 拉回。
    private readonly HashSet<IntPtr> _minimized = new();
    private readonly HashSet<IntPtr> _maximized = new();

    // 被最小尺寸卡住、不再参与 realign 的窗口：避免反复“清锁定→重排→再锁定”导致占位窗闪烁。
    private readonly HashSet<IntPtr> _pinnedByMin = new();

    // 被踢出工作区、层叠在右下角的窗口；只保留在工作区队列里，不参与槽位。
    private readonly List<WindowInfo> _parked = new();
    private readonly HashSet<IntPtr> _parkedHandles = new();

    // 每个槽位自己的 FIFO（下标与 Workspace.WindowsInOrder() 对齐）；
    // 固定 N 格下关闭/最小化某个槽位时，只从该槽位的队列补位。
    private readonly List<List<WindowInfo>> _slotQueues = new();

    // 固定 N 格：槽位数在进入时确定，之后新窗口踢出旧窗口、空槽保留。
    private bool _fixedSlots;
    private int _slotCount;

    // 被用户拖到其它显示器的窗口：拖回来时允许重新入槽。
    private readonly HashSet<IntPtr> _detached = new();
    private readonly HashSet<IntPtr> _resumeMaxQueued = new();
    private readonly HashSet<IntPtr> _nativeMoveHandled = new();
    private bool _minimizeSyncQueued;
    private bool _snappingBack;

    private ZoneDragHook? _dragHook;
    private ZoneTitleDragHook? _titleHook;
    private ZoneHoverWatcher? _hoverWatcher;
    private WinEventWatcher? _watcher;
    private bool _syncQueued;
    private bool _candidateSyncQueued;
    private bool _swapInProgress;
    private bool _whitelistIgnoredNotified;
    private bool _fixedSizeNotified;
    private int _lastCrossMonitorCount;
    private DateTime _lastCrossMonitorNotice;

    /// <summary>会话代次：Enter / Exit 时递增，异步对话框返回后据此放弃过期操作。</summary>
    private int _sessionGeneration;

    /// <param name="collectWindows">UI 用 LayoutService 枚举窗口（每次重排前重新取）。</param>
    /// <param name="getArea">UI 给出工作区可用区域（含画边框的边距）。</param>
    /// <param name="getGap">UI 给出当前窗口间隙（来自设置，与一次性布局共用）。</param>
    /// <param name="getColumnsLimit">
    /// UI 给出「左右并排」每行列数（3 / 4，来自设置）；不传按 0（不设上限）。
    /// </param>
    /// <param name="postToUi">把拖拽钩子线程的回调送回 UI 线程；不传就直接执行。</param>
    public ZoneSession(
        Func<IReadOnlyList<WindowInfo>> collectWindows,
        Func<IntPtr, WindowRect> getArea,
        Func<int> getGap,
        Func<int>? getColumnsLimit = null,
        Action<Action>? postToUi = null,
        Func<IReadOnlyList<string>>? getWhitelist = null)
    {
        _collectWindows = collectWindows;
        _getArea = getArea;
        _getGap = getGap;
        _getColumnsLimit = getColumnsLimit ?? (() => 0);
        _postToUi = postToUi;
        _getWhitelist = getWhitelist;
    }

    /// <summary>当前工作区；null = 不在工作区里。</summary>
    public ZoneWorkspace? Workspace { get; private set; }

    /// <summary>当前是否固定 N 格策略（用于状态栏显示）。</summary>
    public bool IsFixedSlotMode => _fixedSlots;

    /// <summary>当前槽位数（固定档下就是 N，含空槽）。</summary>
    public int SlotCount => Workspace?.WindowsInOrder().Count ?? 0;

    /// <summary>当前布局类型（进入时确定，切换布局时重建）。</summary>
    public LayoutKind Kind { get; private set; }

    /// <summary>槽位策略：进入时按它决定动态分配还是固定 N 格。</summary>
    public ZoneSlotStrategy SlotStrategy { get; set; } = ZoneSlotStrategy.Dynamic;

    /// <summary>
    /// 偏好为「每次询问」时，UI 弹窗选择本次策略；返回 null 表示取消进入。
    /// 勾选「记住」由 UI 写回设置。
    /// </summary>
    public Func<Task<ZoneSlotStrategy?>>? SlotStrategyRequested { get; set; }

    /// <summary>切换策略（偏好页修改后调用）；固定模式会以当前槽位数作为 N。</summary>
    public void SetSlotStrategy(ZoneSlotStrategy strategy)
    {
        SlotStrategy = strategy;
        if (Workspace == null)
        {
            return;
        }

        _fixedSlots = strategy == ZoneSlotStrategy.Fixed;
        if (_fixedSlots)
        {
            _slotCount = Workspace.WindowsInOrder().Count;
            EnsureSlotQueues(_slotCount);
        }
        else
        {
            // 动态模式统一走会话级队列；槽位队列里的窗口仍在 _parked 里，不会丢。
            _slotQueues.Clear();
        }
    }

    /// <summary>工作区所在显示器。</summary>
    public IntPtr Monitor { get; private set; }

    /// <summary>标题栏拖拽交换进行中；期间暂停 LOCATIONCHANGE 拉回与窗口事件重排。</summary>
    public bool IsSwapInProgress => _swapInProgress;

    /// <summary>上一次参与分区的窗口句柄（窗口事件靠它判断谁是新来的）。</summary>
    public IReadOnlyCollection<IntPtr> WindowHandles => _windowHandles;

    public bool IsActive => Workspace != null;

    /// <summary>算好的槽位：UI 调 LayoutService.PlaceRects 摆窗口。</summary>
    public event Action<IReadOnlyList<ZonePlacement>>? PlaceRequested;

    /// <summary>状态栏消息。</summary>
    public event Action<string, ZoneStatusLevel>? StatusRequested;

    /// <summary>是否真正创建占位窗口（UI 开启；无头测试保持 false）。</summary>
    public bool PlaceholdersEnabled
    {
        get => _placeholders.Enabled;
        set => _placeholders.Enabled = value;
    }

    /// <summary>当前占位窗口句柄（退出后应为空）。</summary>
    public IReadOnlyList<IntPtr> PlaceholderHandles => _placeholders.Handles;

    /// <summary>
    /// 工作区放不下新窗口：UI 弹「最小化 N 个 / 先不加入」的对话框。
    /// 返回 true 表示最小化这些窗口后继续加入。
    /// </summary>
    public Func<int, IReadOnlyList<WindowInfo>, Task<bool>>? OverflowRequested { get; set; }

    /// <summary>
    /// 网格只有把该窗口换到主窗才排得下：UI 弹窗请求许可。
    /// 返回 true 才允许换主窗；false / 未设置 = 保持自然主窗，按放不下处理。
    /// </summary>
    public Func<WindowInfo, Task<bool>>? MainSwapRequested { get; set; }

    /// <summary>
    /// 标题栏拖拽交换需要调分界线（或放不下）：UI 弹统一对话框。
    /// 返回 true 才应用候选；Impossible 时也应展示（左按钮置灰），返回值不应用。
    /// </summary>
    public Func<WindowInfo, WindowInfo, ZoneSwapResult, Task<bool>>? SwapConfirmationRequested { get; set; }

    /// <summary>交换已应用（UI 用来弹 toast）。</summary>
    public event Action<WindowInfo, WindowInfo, ZoneSwapOutcome>? SwapCompleted;

    /// <summary>
    /// 识别到固定大小（不可缩放）窗口：UI 询问是否加入白名单。
    /// 返回 AddToWhitelist 时 UI 负责保存规则；Skip 只跳过当前会话。
    /// </summary>
    public Func<WindowInfo, Task<ZoneWhitelistDecision>>? UnresizableWindowRequested { get; set; }

    /// <summary>UI 正在弹对话框：此时不要重排，避免和对话流程打架。</summary>
    public Func<bool>? IsInteractionBusy { get; set; }

    /// <summary>
    /// 校验通过、尚未移动窗口时回调（UI 用来记录进入前的窗口位置快照）。
    /// 进入失败时不会触发，因此失败不会污染快照。
    /// </summary>
    public Action<IReadOnlyList<WindowInfo>>? BeforeApply { get; set; }

    /// <summary>
    /// 进入工作区，或按新布局重建（窗口句柄集合按传入的窗口重置）。
    /// 返回 false = 最小尺寸放不下或换主窗未获允许，没有应用这个布局（状态栏已说明原因）。
    /// </summary>
    public async Task<bool> EnterAsync(LayoutKind kind, IReadOnlyList<WindowInfo> windows, IntPtr monitor)
    {
        _sessionGeneration++;
        var generation = _sessionGeneration;
        var wasActive = IsActive;
        _whitelistIgnoredNotified = false;

        // 槽位策略：偏好为「每次询问」时先问一次；取消则本次不进入。
        var strategy = SlotStrategy;
        if (strategy == ZoneSlotStrategy.Ask)
        {
            if (SlotStrategyRequested == null)
            {
                strategy = ZoneSlotStrategy.Dynamic;
            }
            else
            {
                var chosen = await SlotStrategyRequested();
                if (generation != _sessionGeneration)
                {
                    return false;
                }

                if (chosen is not { } picked)
                {
                    return false;
                }

                strategy = picked;
            }
        }

        _fixedSlots = strategy == ZoneSlotStrategy.Fixed;
        var keepFixedSession =
            wasActive && _fixedSlots && Workspace != null && _slotCount > 0;

        // 进入/切换布局是一次新的会话代次：之前“先不加入”的窗口要重新参与试算。
        _declinedNewcomers.Clear();
        _pendingShow.Clear();

        // 最大化窗口在新布局里应该回到槽位（Apply 会取消最大化）；
        // 仍处于最小化的窗口保持挂起，等它还原后再入槽。
        _maximized.Clear();
        _minimized.RemoveWhere(h => !NativeMethods.IsWindow(h) || !NativeMethods.IsIconic(h));
        _pinnedByMin.Clear();
        if (!keepFixedSession)
        {
            _parked.Clear();
            _parkedHandles.Clear();
            _slotQueues.Clear();
        }

        windows = await FilterUnresizableAsync(windows, monitor);
        if (keepFixedSession)
        {
            // 切换布局时 UI 会把右下角队列里的窗口也一起传进来；它们仍属于队列，
            // 不能当成新的上屏窗口，否则会挤掉现有槽位。
            windows = windows.Where(w => !_parkedHandles.Contains(w.Handle)).ToList();
        }

        // 白名单窗口不进入槽位（UI 已经过滤过一次，这里兜底；一次性布局不受影响）。
        _initialWhitelistHandles.Clear();
        var rules = _getWhitelist?.Invoke();
        if (rules != null)
        {
            foreach (var window in windows)
            {
                if (ZoneWhitelist.IsWhitelisted(window, rules))
                {
                    _initialWhitelistHandles.Add(window.Handle);
                }
            }

            windows = windows
                .Where(w => !ZoneWhitelist.IsWhitelisted(w, rules))
                .ToList();
        }

        if (windows.Count == 0)
        {
            StatusRequested?.Invoke(Loc.T("分区模式：没有可参与分区的窗口"), ZoneStatusLevel.Warn);
            return false;
        }

        if (_fixedSlots && (!wasActive || _slotCount <= 0))
        {
            _slotCount = windows.Count;
        }

        var planWindows = keepFixedSession
            ? BuildFixedLayoutWindows(windows, _slotCount)
            : windows;
        if (keepFixedSession)
        {
            windows = planWindows.Where(w => !IsEmptySlot(w)).ToList();
        }

        var (workspace, swap) = CreateWorkspace(
            kind, planWindows, _getArea(monitor), _getGap(), allowMainSwap: true);
        workspace.FitToMinimumSizes();

        if (swap != null)
        {
            var approved = MainSwapRequested != null && await MainSwapRequested(swap);
            if (generation != _sessionGeneration)
            {
                return false;
            }

            if (!approved)
            {
                StatusRequested?.Invoke(
                    IsActive
                        ? Loc.F($"分区模式（{LayoutNames.Display(kind)}）：需要把「{swap.Title}」换到主窗才能排下，") +
                          Loc.T("未获允许，保持原布局")
                        : Loc.F($"分区模式（{LayoutNames.Display(kind)}）：需要把「{swap.Title}」换到主窗才能排下，") +
                          Loc.T("未获允许，无法进入"),
                    ZoneStatusLevel.Warn);
                return false;
            }

            workspace.FitToMinimumSizes();
        }

        if (!ZoneFits(workspace))
        {
            // 先尝试“不丢窗口、只换排列”的解；比直接最小化更符合用户预期。
            var arranged = ZoneArrangement.FindForWindows(
                kind, planWindows, _getArea(monitor), _getGap(), _getColumnsLimit(),
                allowMainSwap: false, out _);
            if (arranged != null)
            {
                workspace = arranged;
            }
        }

        if (!ZoneFits(workspace) && !keepFixedSession)
        {
            // 切换布局时被“先不加入”拒绝过的窗口会重新出现；优先按本轮 newcomers
            // 重新找退让方案，放不下就再次询问用户。
            var oldHandles = new HashSet<IntPtr>(_windowHandles);
            var newcomers = windows.Where(w => !oldHandles.Contains(w.Handle)).ToList();
            var zOrder = windows.ToList();
            var candidates = windows.ToList();
            ZoneWorkspace? fitted = null;
            List<WindowInfo>? selected = null;
            List<WindowInfo>? victims = null;

            var removable = PickOverflowVictims(zOrder, candidates, newcomers);
            for (var k = 1; k <= removable.Count; k++)
            {
                var drop = removable.Take(k).ToList();
                var subset = candidates
                    .Where(w => !drop.Any(d => d.Handle == w.Handle))
                    .ToList();
                if (subset.Count == 0)
                {
                    break;
                }

                var attempt = CreateWorkspace(
                    kind, subset, _getArea(monitor), _getGap(), allowMainSwap: false).Workspace;
                attempt.FitToMinimumSizes();
                if (ZoneFits(attempt))
                {
                    fitted = attempt;
                    selected = subset;
                    victims = drop;
                    break;
                }
            }

            if (fitted != null && victims != null && selected != null &&
                OverflowRequested != null)
            {
                var accepted = await OverflowRequested(victims.Count, newcomers);
                if (generation != _sessionGeneration)
                {
                    return false;
                }

                if (!accepted)
                {
                    foreach (var newcomer in newcomers)
                    {
                        _declinedNewcomers.Add(newcomer.Handle);
                    }

                    _pendingShow.ExceptWith(newcomers.Select(w => w.Handle));
                    StatusRequested?.Invoke(
                        Loc.T("分区模式：新窗口未加入（工作区放不下）"), ZoneStatusLevel.Warn);
                    return false;
                }

                foreach (var victim in victims)
                {
                    WindowOps.Minimize(victim.Handle);
                }

                windows = selected;
                workspace = fitted;
            }

            if (!ZoneFits(workspace))
            {
                // 与 SyncAsync 的“放不下”处理一致：不静默应用，也不把窗口压到最小尺寸以下
                StatusRequested?.Invoke(
                    IsActive
                        ? Loc.F($"分区模式（{LayoutNames.Display(kind)}）：窗口最小尺寸放不下，保持原布局")
                        : Loc.F($"分区模式（{LayoutNames.Display(kind)}）：窗口最小尺寸放不下，无法进入"),
                    ZoneStatusLevel.Warn);
                return false;
            }
        }

        // 到这里才确定会应用：让 UI 记录进入前的窗口位置（失败路径不会污染快照）
        BeforeApply?.Invoke(windows);

        Kind = kind;
        Monitor = monitor;
        Workspace = workspace;
        if (_fixedSlots)
        {
            _slotCount = workspace.WindowsInOrder().Count;
        }

        _windowHandles.Clear();
        foreach (var window in windows)
        {
            _windowHandles.Add(window.Handle);
        }

        EnsureDragHook().Show(workspace);
        EnsureTitleHook();
        Apply(workspace);
        StartWatch();

        LayoutLog.Write(new[]
        {
            "=== enter " + kind,
            "  strategy=" + (strategy == ZoneSlotStrategy.Fixed ? "fixed" : strategy.ToString().ToLowerInvariant()),
            "  windows=" + windows.Count,
            "  slots=" + workspace.WindowsInOrder().Count,
            "  order=" + string.Join("|", workspace.WindowsInOrder().Select(w => w.Title)),
        });
        return true;
    }

    /// <summary>退出工作区：恢复窗口样式、摘掉拖拽钩子与窗口监听，窗口保持当前尺寸。</summary>
    public void Exit() => Close(notifyStatus: true);

    /// <summary>窗口规则变化后让当前工作区重新枚举、重新分槽（规则窗口会被移出）。</summary>
    public void Refresh()
    {
        if (Workspace == null)
        {
            return;
        }

        _ = SyncAsync();
    }

    /// <summary>布局参数变化（例如层叠比例）后按当前工作区立即重排。</summary>
    public void Reapply()
    {
        if (Workspace == null)
        {
            return;
        }

        _dragHook?.Refresh(Workspace);
        Apply(Workspace);
    }

    public void Dispose()
    {
        Close(notifyStatus: false);
        _dragHook?.Dispose();
        _dragHook = null;
        _titleHook?.Dispose();
        _titleHook = null;
        _hoverWatcher?.Dispose();
        _hoverWatcher = null;
    }

    private void Close(bool notifyStatus)
    {
        _sessionGeneration++;

        StopWatch();
        RestoreBorders();
        _dragHook?.Hide();
        _titleHook?.Hide();
        _hoverWatcher?.Stop();
        Workspace = null;
        _swapInProgress = false;
        _whitelistIgnoredNotified = false;
        _initialWhitelistHandles.Clear();
        _fixedSizeNotified = false;
        _fixedAskedProcesses.Clear();
        _fixedSkippedProcesses.Clear();
        _unresizableHandles.Clear();
        _mismatchCounts.Clear();
        _aspectLocked.Clear();
        _lastActualSizes.Clear();
        _aspectCounts.Clear();
        _placeholders.Clear();
        _declinedNewcomers.Clear();
        _pendingShow.Clear();
        _minimized.Clear();
        _maximized.Clear();
        _detached.Clear();
        _resumeMaxQueued.Clear();
        _nativeMoveHandled.Clear();
        _pinnedByMin.Clear();
        _parked.Clear();
        _parkedHandles.Clear();
        _slotQueues.Clear();
        _minimizeSyncQueued = false;
        _snappingBack = false;
        RestoreWhitelistTopmost();
        _windowHandles.Clear();
        _lastOrder.Clear();

        LayoutLog.Write(new[] { "=== exit" });

        if (notifyStatus)
        {
            StatusRequested?.Invoke(
                Loc.T("已退出分区模式，Ctrl+Alt+0 可还原到进入前的位置"), ZoneStatusLevel.Info);
        }
    }

    // ---------------- 摆放与边框 ----------------

    private void Apply(ZoneWorkspace workspace)
    {
        if (Workspace == null)
        {
            return;
        }

        var (placements, gaps) = BuildLayout(workspace);

        // 先把窗口自己的缩放边框去掉，再按分区摆放：边距只由我们的分隔线调整
        SyncBorders(placements);
        PlaceRequested?.Invoke(placements);
        _placeholders.Update(gaps);
        if (gaps.Count > 0)
        {
            LayoutLog.Write(new[]
            {
                "=== aspect placeholders",
                $"  gaps={string.Join(";", gaps.Select(g => g.Rect.ToString()))}",
                $"  created={_placeholders.Handles.Count}",
            });
        }

        // 不依赖窗口后续再发 LOCATIONCHANGE：Apply 后主动补一次观测，
        // 否则长宽比锁定窗口只会在第一次 realign 后被观测一次，永远收敛不到适配矩形。
        if (_postToUi != null)
        {
            _ = QueueRealignAsync(250, force: true);
        }

        _lastOrder.Clear();
        _lastOrder.AddRange(workspace.WindowsInOrder().Select(w => w.Handle));
    }

    /// <summary>
    /// 槽位矩形 → 实际摆放矩形：长宽比锁定窗口在槽位内等比缩放并居中，
    /// 空余条带同时算成占位窗口。realign 也只以这个结果为目标。
    /// </summary>
    private (List<ZonePlacement> Placements, List<ZonePlaceholderSpec> Gaps) BuildLayout(
        ZoneWorkspace workspace)
    {
        var source = workspace.Compute();
        var placements = new List<ZonePlacement>(source.Count);
        var gaps = new List<ZonePlaceholderSpec>();

        foreach (var placement in source)
        {
            var handle = placement.Window.Handle;

            // 最小化/最大化/被拖到其它显示器的窗口不参与摆放，也不画长宽比占位：
            // 最大化保留槽位，最小化和跨屏则等 Sync 重建工作区。
            // 固定 N 格里关闭的窗口会留下空槽（句柄失效），同样跳过。
            if (handle == IntPtr.Zero ||
                !NativeMethods.IsWindow(handle) ||
                _minimized.Contains(handle) ||
                _maximized.Contains(handle) ||
                NativeMethods.IsIconic(handle) ||
                !IsOnWorkspaceMonitor(handle))
            {
                continue;
            }

            var rect = placement.Rect;
            if (_aspectLocked.TryGetValue(handle, out var aspect))
            {
                rect = ZoneAspectFit.Fit(placement.Rect, aspect.Width, aspect.Height);
                foreach (var gap in ZoneAspectFit.Gaps(placement.Rect, rect))
                {
                    gaps.Add(new ZonePlaceholderSpec(gap, placement.Window.Title));
                }
            }

            placements.Add(new ZonePlacement(placement.Window, rect));
        }

        return (placements, gaps);
    }

    /// <summary>
    /// 从原始 Z 序（前台在前）从后往前选最久未用的旧窗口作为最小化候选；
    /// newcomers 永远排除，已经在上一轮 victims 里的窗口也不重复。
    /// </summary>
    internal static List<WindowInfo> PickOverflowVictims(
        IReadOnlyList<WindowInfo> zOrder,
        IReadOnlyList<WindowInfo> candidates,
        IReadOnlyList<WindowInfo> newcomers)
    {
        var candidateHandles = candidates.Select(w => w.Handle).ToHashSet();
        var newcomerHandles = newcomers.Select(w => w.Handle).ToHashSet();
        return zOrder
            .AsEnumerable()
            .Reverse()
            .Where(w => candidateHandles.Contains(w.Handle) &&
                        !newcomerHandles.Contains(w.Handle))
            .ToList();
    }

    private void UpdateWindowHandles(IEnumerable<WindowInfo> windows)
    {
        _windowHandles.Clear();
        foreach (var window in windows)
        {
            _windowHandles.Add(window.Handle);
        }

        _pendingShow.RemoveWhere(h => _windowHandles.Contains(h));
        _detached.RemoveWhere(h => _windowHandles.Contains(h));
        _minimized.RemoveWhere(h => _windowHandles.Contains(h) && !NativeMethods.IsIconic(h));
    }

    /// <summary>
    /// 槽位空出来时按队列顺序补位；已经被关闭/最小化/移到其它显示器的队列窗口直接丢掉。
    /// </summary>
    private void PromoteParkedWindows(List<WindowInfo> windows, IReadOnlyList<WindowInfo> all)
    {
        if (_parked.Count == 0)
        {
            return;
        }

        var missing = _windowHandles.Count - windows.Count;
        var promoted = new List<WindowInfo>();
        for (var i = 0; i < _parked.Count && missing > 0;)
        {
            var handle = _parked[i].Handle;
            var current = all.FirstOrDefault(w => w.Handle == handle);
            if (current == null ||
                current.CannotMove ||
                current.Monitor != Monitor ||
                NativeMethods.IsIconic(handle))
            {
                RemoveParked(_parked[i]);
                continue;
            }

            var promotedWindow = _parked[i];
            RemoveParked(promotedWindow);
            windows.Add(current);
            promoted.Add(current);
            missing--;
        }

        if (promoted.Count > 0)
        {
            LayoutLog.Write(new[]
            {
                "=== promote",
                "  windows=" + string.Join("|", promoted.Select(w => w.Title)),
                "  queue=" + _parked.Count,
            });
        }
    }

    /// <summary>
    /// 固定 N 格的一次同步：槽位树保持不变（比例也不动）。
    /// 新窗口先填空槽，没有空槽就踢出该槽最久未激活的窗口（层叠到右下角队列）；
    /// 关闭/最小化空出的槽位由队列补位，队列为空就留空。
    /// </summary>
    private void SyncFixedSlots(List<WindowInfo> windows, List<WindowInfo> zOrder, IReadOnlyList<WindowInfo> all)
    {
        var workspace = Workspace;
        if (workspace == null)
        {
            return;
        }

        var slots = workspace.WindowsInOrder();
        EnsureSlotQueues(slots.Count);
        var live = windows.ToDictionary(w => w.Handle);
        bool Occupied(WindowInfo slot) => live.ContainsKey(slot.Handle);
        var changed = false;
        var queueChanged = false;
        var filled = new List<WindowInfo>();
        var evicted = new List<WindowInfo>();
        var promotedWindows = new List<WindowInfo>();

        var newcomers = zOrder
            .Where(w => slots.All(s => s.Handle != w.Handle) && !_parkedHandles.Contains(w.Handle))
            .ToList();

        // 关闭/最小化空出的槽位先按该槽自己的队列补位；队列为空才留给新窗口。
        for (var i = 0; i < slots.Count; i++)
        {
            if (Occupied(slots[i]))
            {
                continue;
            }

            var promoted = TakeParkedForSlot(i, all) ?? TakeParked(all);
            if (promoted == null)
            {
                continue;
            }

            slots[i] = promoted;
            live[promoted.Handle] = promoted;
            promotedWindows.Add(promoted);
            changed = true;
        }

        foreach (var newcomer in newcomers)
        {
            var empty = slots.FindIndex(s => !Occupied(s));
            if (empty >= 0)
            {
                slots[empty] = newcomer;
                filled.Add(newcomer);
                changed = true;
                continue;
            }

            // 没有空槽：从 Z 序最底层（最久未激活）的旧窗口里踢一个出去，新窗口占它的槽。
            WindowInfo? victim = null;
            for (var i = zOrder.Count - 1; i >= 0; i--)
            {
                var candidate = zOrder[i];
                if (!_windowHandles.Contains(candidate.Handle) ||
                    slots.All(s => s.Handle != candidate.Handle))
                {
                    continue;
                }

                victim = candidate;
                break;
            }

            if (victim == null)
            {
                // 槽位里已经没有可踢的旧窗口：新窗口直接进右下角队列。
                AddParked(newcomer);
                evicted.Add(newcomer);
                queueChanged = true;
                continue;
            }

            var victimIndex = slots.FindIndex(s => s.Handle == victim.Handle);
            slots[victimIndex] = newcomer;
            AddParked(victim, victimIndex);
            evicted.Add(victim);
            queueChanged = true;
            changed = true;
        }

        if (changed)
        {
            workspace.ReassignWindows(slots);
            _dragHook?.Refresh(workspace);
        }

        // 同一个窗口从最小化恢复时槽位没变，但需要重新摆回原槽位；
        // 关闭/移出时也要把它的边框收掉，所以活动窗口集合变化同样 Apply。
        var active = slots.Where(Occupied).ToList();
        var activeChanged =
            active.Count != _windowHandles.Count ||
            active.Any(s => !_windowHandles.Contains(s.Handle));

        if (changed || activeChanged)
        {
            Apply(workspace);
        }

        if (queueChanged)
        {
            PlaceRequested?.Invoke(BuildParkedPlacements(workspace.Area));
        }

        UpdateWindowHandles(active);
        if (changed)
        {
            LayoutLog.Write(new[]
            {
                "=== fixed sync",
                "  slots=" + string.Join("|", slots.Select(s => Occupied(s) ? s.Title : "-")),
                "  filled=" + string.Join("|", filled.Select(w => w.Title)),
                "  evicted=" + string.Join("|", evicted.Select(w => w.Title)),
                "  promoted=" + string.Join("|", promotedWindows.Select(w => w.Title)),
                "  queue=" + _parked.Count,
            });
            StatusRequested?.Invoke(
                Loc.F($"分区模式：固定 {slots.Count} 格，{active.Count} 个窗口上屏")
                + (_parked.Count > 0 ? Loc.F($"，{_parked.Count} 个在右下角队列") : string.Empty),
                ZoneStatusLevel.Info);
        }
    }

    private static WindowInfo EmptySlotWindow() => new()
    {
        Handle = IntPtr.Zero,
        Title = string.Empty,
        MinWidth = 0,
        MinHeight = 0,
        Dpi = 96,
        Bounds = new WindowRect(0, 0, 0, 0),
        Monitor = IntPtr.Zero,
    };

    private static bool IsEmptySlot(WindowInfo window) => window.Handle == IntPtr.Zero;

    /// <summary>
    /// 固定 N 格切换布局时保留槽位数：按旧槽位顺序保留仍在的窗口，空槽用占位符补足；
    /// 新出现的窗口接在后面，超过 N 的回到右下角队列。占位符不会真正摆放。
    /// </summary>
    private List<WindowInfo> BuildFixedLayoutWindows(IReadOnlyList<WindowInfo> live, int slotCount)
    {
        var liveByHandle = live
            .GroupBy(w => w.Handle)
            .ToDictionary(group => group.Key, group => group.First());
        var plan = new List<WindowInfo>(slotCount);
        var previous = Workspace?.WindowsInOrder() ?? new List<WindowInfo>();

        foreach (var old in previous)
        {
            if (liveByHandle.TryGetValue(old.Handle, out var current) &&
                plan.All(p => p.Handle != current.Handle))
            {
                plan.Add(current);
            }
        }

        foreach (var window in live)
        {
            if (plan.Count >= slotCount)
            {
                AddParked(window);
                continue;
            }

            if (plan.All(p => p.Handle != window.Handle))
            {
                plan.Add(window);
            }
        }

        while (plan.Count < slotCount)
        {
            plan.Add(EmptySlotWindow());
        }

        // 布局拓扑会变，旧的“槽位 → 队列”对应关系不再可靠；窗口仍留在 _parked，
        // 空槽时按全局顺序补位。
        foreach (var queue in _slotQueues)
        {
            queue.Clear();
        }

        EnsureSlotQueues(slotCount);
        return plan;
    }

    private void EnsureSlotQueues(int count)
    {
        while (_slotQueues.Count < count)
        {
            _slotQueues.Add(new List<WindowInfo>());
        }

        while (_slotQueues.Count > count)
        {
            _slotQueues.RemoveAt(_slotQueues.Count - 1);
        }
    }

    private void AddParked(WindowInfo window, int? slotIndex = null)
    {
        if (_parkedHandles.Add(window.Handle))
        {
            _parked.Add(window);
        }

        if (slotIndex is { } index)
        {
            EnsureSlotQueues(index + 1);
            var alreadyQueued = _slotQueues.Any(q => q.Any(w => w.Handle == window.Handle));
            if (!alreadyQueued)
            {
                _slotQueues[index].Add(window);
            }
        }

        _windowHandles.Remove(window.Handle);
    }

    private void RemoveParked(WindowInfo window)
    {
        _parked.RemoveAll(w => w.Handle == window.Handle);
        _parkedHandles.Remove(window.Handle);
        foreach (var queue in _slotQueues)
        {
            queue.RemoveAll(w => w.Handle == window.Handle);
        }
    }

    private WindowInfo? TakeParkedForSlot(int slotIndex, IReadOnlyList<WindowInfo> all)
    {
        if (slotIndex < 0 || slotIndex >= _slotQueues.Count)
        {
            return null;
        }

        var queue = _slotQueues[slotIndex];
        while (queue.Count > 0)
        {
            var window = queue[0];
            queue.RemoveAt(0);
            _parked.RemoveAll(w => w.Handle == window.Handle);
            _parkedHandles.Remove(window.Handle);

            var current = UsableParked(window, all);
            if (current != null)
            {
                return current;
            }
        }

        return null;
    }

    private WindowInfo? TakeParked(IReadOnlyList<WindowInfo> all)
    {
        while (_parked.Count > 0)
        {
            var window = _parked[0];
            RemoveParked(window);

            var current = UsableParked(window, all);
            if (current != null)
            {
                return current;
            }
        }

        return null;
    }

    private WindowInfo? UsableParked(WindowInfo window, IReadOnlyList<WindowInfo> all)
    {
        var current = all.FirstOrDefault(w => w.Handle == window.Handle);
        if (current == null ||
            current.CannotMove ||
            current.Monitor != Monitor ||
            NativeMethods.IsIconic(window.Handle))
        {
            return null;
        }

        return current;
    }

    /// <summary>
    /// 队列轮换：把队首窗口换到主槽，原来的主槽窗口进入队尾；队列为空时在工作区窗口之间轮换槽位。
    /// 反向（<paramref name="backward"/>）从队尾取。返回是否真的轮换了。
    /// </summary>
    public bool RotateQueue(bool backward = false)
    {
        var workspace = Workspace;
        if (workspace == null)
        {
            StatusRequested?.Invoke(
                Loc.T("分区模式：请先进入工作区再轮换队列"), ZoneStatusLevel.Warn);
            return false;
        }

        var ordered = workspace.WindowsInOrder();
        if (ordered.Count == 0)
        {
            return false;
        }

        var beforeOrder = string.Join("|", ordered.Select(w => w.Title));

        // 关闭 / 最小化 / 移到其它显示器的队列项直接丢掉。
        for (var i = _parked.Count - 1; i >= 0; i--)
        {
            if (IsParkedWindowUsable(_parked[i]))
            {
                continue;
            }

            RemoveParked(_parked[i]);
        }

        if (_fixedSlots)
        {
            EnsureSlotQueues(ordered.Count);
        }

        var candidate = workspace.Clone();
        WindowInfo? promoted = null;
        WindowInfo? parkedVictim = null;
        var queueIndex = -1;
        var fromSlotQueue = false;

        if (_fixedSlots && _slotQueues.Count > 0 && _slotQueues[0].Count > 0)
        {
            // 主槽自己的队列：队首/队尾窗口换到主槽，原主槽窗口进入该队列尾。
            var slotQueue = _slotQueues[0];
            promoted = backward ? slotQueue[^1] : slotQueue[0];
            parkedVictim = IsEmptySlot(ordered[0]) ? null : ordered[0];
            ordered[0] = promoted;
            fromSlotQueue = true;

            if (!candidate.ReassignWindows(ordered) || !candidate.TryFitToMinimumSizes())
            {
                StatusRequested?.Invoke(
                    Loc.F($"分区模式：队列窗口「{promoted.Title}」最小尺寸放不下，未轮换"),
                    ZoneStatusLevel.Warn);
                return false;
            }
        }
        else if (!_fixedSlots && _parked.Count > 0)
        {
            queueIndex = backward ? _parked.Count - 1 : 0;
            promoted = _parked[queueIndex];
            parkedVictim = IsEmptySlot(ordered[0]) ? null : ordered[0];
            ordered[0] = promoted;

            if (!candidate.ReassignWindows(ordered) || !candidate.TryFitToMinimumSizes())
            {
                StatusRequested?.Invoke(
                    Loc.F($"分区模式：队列窗口「{promoted.Title}」最小尺寸放不下，未轮换"),
                    ZoneStatusLevel.Warn);
                return false;
            }
        }
        else
        {
            if (ordered.Count < 2)
            {
                StatusRequested?.Invoke(
                    Loc.T("分区模式：只有一个窗口，无法轮换"), ZoneStatusLevel.Warn);
                return false;
            }

            if (backward)
            {
                var last = ordered[^1];
                ordered.RemoveAt(ordered.Count - 1);
                ordered.Insert(0, last);
            }
            else
            {
                var first = ordered[0];
                ordered.RemoveAt(0);
                ordered.Add(first);
            }

            if (!candidate.ReassignWindows(ordered) || !candidate.TryFitToMinimumSizes())
            {
                StatusRequested?.Invoke(
                    Loc.T("分区模式：轮换后最小尺寸放不下，保持不变"), ZoneStatusLevel.Warn);
                return false;
            }
        }

        if (promoted != null)
        {
            RemoveParked(promoted);

            if (parkedVictim != null)
            {
                AddParked(parkedVictim, fromSlotQueue ? 0 : null);
                _windowHandles.Remove(parkedVictim.Handle);
            }

            _windowHandles.Add(promoted.Handle);
        }

        Workspace = candidate;
        _pinnedByMin.Clear();
        _dragHook?.Refresh(candidate);
        Apply(candidate);
        if (promoted != null)
        {
            // 被换下的窗口去队尾：重新铺一遍右下角层叠位置。
            PlaceRequested?.Invoke(BuildParkedPlacements(candidate.Area));
        }

        NativeMethods.SetForegroundWindow(ordered[0].Handle);

        LayoutLog.Write(new[]
        {
            "=== rotate " + (backward ? "backward" : "forward"),
            "  before=" + beforeOrder,
            "  after=" + string.Join("|", ordered.Select(w => w.Title)),
            "  queue=" + string.Join("|", _parked.Select(w => w.Title)),
        });

        var direction = backward ? Loc.T("上一个") : Loc.T("下一个");
        StatusRequested?.Invoke(
            promoted != null
                ? Loc.F($"分区模式：队列轮换（{direction}）→「{ordered[0].Title}」")
                : Loc.F($"分区模式：已在 {ordered.Count} 个窗口之间轮换（{direction}）"),
            ZoneStatusLevel.Info);
        return true;
    }

    private bool IsParkedWindowUsable(WindowInfo window) =>
        NativeMethods.IsWindow(window.Handle) &&
        !NativeMethods.IsIconic(window.Handle) &&
        IsOnWorkspaceMonitor(window.Handle);

    /// <summary>
    /// 把放不下的窗口层叠到工作区右下角并加入队列；不最小化，保持可见。
    /// </summary>
    private void ParkWindows(IReadOnlyList<WindowInfo> windows)
    {
        if (windows.Count == 0)
        {
            return;
        }

        var added = 0;
        foreach (var window in windows)
        {
            if (!_parkedHandles.Add(window.Handle))
            {
                continue;
            }

            _parked.Add(window);
            _windowHandles.Remove(window.Handle);
            added++;
        }

        if (added == 0)
        {
            return;
        }

        var area = Workspace?.Area ?? _getArea(Monitor);
        var placements = BuildParkedPlacements(area);
        foreach (var window in _parked)
        {
            WindowOps.ResetBorderColor(window.Handle);
        }

        PlaceRequested?.Invoke(placements);
        LayoutLog.Write(new[]
        {
            "=== park",
            "  windows=" + string.Join("|", windows.Select(w => w.Title)),
            "  queue=" + _parked.Count,
        });
        StatusRequested?.Invoke(
            Loc.F($"分区模式：已把 {added} 个窗口移到右下角队列"), ZoneStatusLevel.Info);
    }

    private List<ZonePlacement> BuildParkedPlacements(WindowRect area)
    {
        var placements = new List<ZonePlacement>(_parked.Count);
        if (_parked.Count == 0)
        {
            return placements;
        }

        var minWidth = _parked.Max(w => ZoneWorkspace.DeclaredMinWidth(w));
        var minHeight = _parked.Max(w => ZoneWorkspace.DeclaredMinHeight(w));
        var width = Math.Clamp(Math.Max(area.Width * 2 / 5, minWidth), 1, area.Width);
        var height = Math.Clamp(Math.Max(area.Height * 2 / 5, minHeight), 1, area.Height);
        const int step = 28;

        for (var i = 0; i < _parked.Count; i++)
        {
            var left = Math.Max(area.Left, area.Right - width - i * step);
            var top = Math.Max(area.Top, area.Bottom - height - i * step);
            placements.Add(new ZonePlacement(
                _parked[i], new WindowRect(left, top, width, height)));
        }

        return placements;
    }

    // ---------------- 白名单 ----------------

    /// <summary>进入工作区时把白名单窗口置顶，并记录原来的 topmost 状态，退出时恢复。</summary>
    public void PrepareWhitelistTopmost(IReadOnlyList<WindowInfo> windows)
    {
        RestoreWhitelistTopmost();
        foreach (var window in windows)
        {
            var style = NativeMethods.GetWindowLong(window.Handle, NativeMethods.GWL_EXSTYLE);
            var wasTopmost = (style & NativeMethods.WS_EX_TOPMOST) != 0;
            _whitelistTopmost.Add((window.Handle, wasTopmost));
            NativeMethods.SetWindowPos(
                window.Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
                NativeMethods.SWP_NOACTIVATE);
        }
    }

    /// <summary>恢复进入工作区前白名单窗口的 topmost 状态；可重复调用。</summary>
    public void RestoreWhitelistTopmost()
    {
        foreach (var (handle, wasTopmost) in _whitelistTopmost)
        {
            if (!NativeMethods.IsWindow(handle))
            {
                continue;
            }

            NativeMethods.SetWindowPos(
                handle,
                wasTopmost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_NOTOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
                NativeMethods.SWP_NOACTIVATE);
        }

        _whitelistTopmost.Clear();
    }

    /// <summary>UI 在进入时已经处理过白名单窗口：记录它们，避免随后第一次 Sync 再提示一次。</summary>
    public void MarkInitialWhitelist(IEnumerable<WindowInfo> windows)
    {
        _initialWhitelistHandles.Clear();
        foreach (var window in windows)
        {
            _initialWhitelistHandles.Add(window.Handle);
        }
    }

    private bool IsUnresizable(WindowInfo window) =>
        window.IsFixedSize || window.IsLayered || _unresizableHandles.Contains(window.Handle);

    /// <summary>
    /// 过滤固定大小/分层窗口，并对每个进程最多询问一次是否加入白名单。
    /// 无论用户选择加入还是跳过，这些窗口都不会进入当前工作区。
    /// </summary>
    private async Task<List<WindowInfo>> FilterUnresizableAsync(
        IReadOnlyList<WindowInfo> windows, IntPtr monitor)
    {
        var fixedWindows = windows
            .Where(w => !w.CannotMove && w.Monitor == monitor &&
                        IsUnresizable(w) && !IsWhitelisted(w))
            .ToList();
        var addedToWhitelist = false;

        foreach (var group in fixedWindows.GroupBy(w => w.ProcessId))
        {
            var first = group.First();
            if (_fixedAskedProcesses.Contains(first.ProcessId) ||
                _fixedSkippedProcesses.Contains(first.ProcessId))
            {
                continue;
            }

            _fixedAskedProcesses.Add(first.ProcessId);
            var decision = ZoneWhitelistDecision.Skip;
            if (UnresizableWindowRequested != null)
            {
                try
                {
                    decision = await UnresizableWindowRequested(first);
                }
                catch
                {
                    decision = ZoneWhitelistDecision.Skip;
                }
            }

            _fixedSkippedProcesses.Add(first.ProcessId);
            addedToWhitelist |= decision == ZoneWhitelistDecision.AddToWhitelist;
        }

        if (fixedWindows.Count > 0 && !_fixedSizeNotified && !addedToWhitelist)
        {
            _fixedSizeNotified = true;
            var reason = fixedWindows[0].IsLayered ? Loc.T("分层窗口") : Loc.T("固定大小窗口");
            StatusRequested?.Invoke(
                Loc.F($"分区模式：{reason}不参与分区：{fixedWindows[0].Title}"),
                ZoneStatusLevel.Warn);
        }

        return windows.Where(w => !IsUnresizable(w)).ToList();
    }

    private bool IsWhitelisted(WindowInfo window) =>
        _getWhitelist?.Invoke() is { } rules && ZoneWhitelist.IsWhitelisted(window, rules);

    private void NotifyWhitelistIgnored()
    {
        if (_whitelistIgnoredNotified)
        {
            return;
        }

        _whitelistIgnoredNotified = true;
        StatusRequested?.Invoke(Loc.T("分区模式：白名单窗口已忽略"), ZoneStatusLevel.Info);
    }

    // ---------------- 槽位交换 ----------------

    /// <summary>
    /// B3 标题栏拖拽开始：期间不因窗口位置变化被 realign 拉回，也不处理窗口事件重排；
    /// 结束（松手/取消）时调用 <see cref="EndSwap"/>。
    /// </summary>
    public void BeginSwap()
    {
        _swapInProgress = true;
        // 拖拽期间不再把此前的 SHOW 候选带到拖拽结束后触发。
        _pendingShow.Clear();
        LayoutLog.Write(new[] { "=== swap drag start" });
    }

    /// <summary>结束标题栏拖拽交换；下一轮窗口事件/重排恢复正常。</summary>
    public void EndSwap()
    {
        _swapInProgress = false;
        _pendingShow.Clear();
    }

    /// <summary>
    /// 试算把 <paramref name="first"/> 和 <paramref name="second"/> 两个窗口交换：
    /// 不修改当前工作区，返回候选工作区与结果；确认后调用 <see cref="CommitSwap"/>。
    /// 主窗永远不动，只在必要时调与目标槽位相关的分界线。
    /// </summary>
    public ZoneSwapResult TrySwap(WindowInfo first, WindowInfo second)
    {
        var workspace = Workspace;
        if (workspace == null || first.Handle == second.Handle)
        {
            return new ZoneSwapResult(ZoneSwapOutcome.Impossible, null, _sessionGeneration);
        }

        var ordered = workspace.WindowsInOrder();
        if (ordered.Count == 0 ||
            !ordered.Any(w => w.Handle == first.Handle) ||
            !ordered.Any(w => w.Handle == second.Handle))
        {
            return new ZoneSwapResult(ZoneSwapOutcome.Impossible, null, _sessionGeneration);
        }

        // 窗口本身比整块可用区域还大：任何槽位都不可能。
        if (ExceedsArea(first, workspace.Area) || ExceedsArea(second, workspace.Area))
        {
            return new ZoneSwapResult(ZoneSwapOutcome.Impossible, null, _sessionGeneration);
        }

        var swapped = workspace.Clone();
        if (!swapped.SwapWindows(first, second))
        {
            return new ZoneSwapResult(ZoneSwapOutcome.Impossible, null, _sessionGeneration);
        }

        // 现状就装得下（不改任何分界线）。
        if (ZoneFits(swapped))
        {
            return new ZoneSwapResult(ZoneSwapOutcome.Success, swapped, _sessionGeneration);
        }

        // 先让全局拟合把分界线推到刚好满足最小尺寸；能救回来就只需要一次确认。
        swapped.TryFitToMinimumSizes();
        if (ZoneFits(swapped))
        {
            return new ZoneSwapResult(
                ZoneSwapOutcome.NeedsDividerAdjustment, swapped, _sessionGeneration);
        }

        // 主窗不动：只尝试调与目标槽位相关的分界线。
        if (swapped.TryAdjustDividerFor(first))
        {
            return new ZoneSwapResult(
                ZoneSwapOutcome.NeedsDividerAdjustment, swapped, _sessionGeneration);
        }

        // 固定拓扑下重排其它窗口：把大窗口让到能放下的槽位。
        var rearranged = ZoneArrangement.FindForSwap(
            workspace, first.Handle, second.Handle, out _);
        if (rearranged != null)
        {
            return new ZoneSwapResult(
                ZoneSwapOutcome.Reordered, rearranged, _sessionGeneration);
        }

        return new ZoneSwapResult(ZoneSwapOutcome.Impossible, null, _sessionGeneration);
    }

    /// <summary>确认一次交换：把候选工作区设为当前工作区并立即重排窗口。</summary>
    public bool CommitSwap(ZoneSwapResult result)
    {
        if (result.Outcome == ZoneSwapOutcome.Impossible ||
            result.Candidate == null ||
            Workspace == null ||
            result.Generation != _sessionGeneration)
        {
            return false;
        }

        // 对话拖得久了，会话可能已切换布局/退出；只接受当前活动窗口都还在候选里的结果。
        // 固定 N 格的空槽可能还留着已关闭/隐藏窗口的句柄，它们不要求出现在活动集合里；
        // 这里只保证“当前上屏的窗口一个都没丢”，避免空槽存在时交换永远提交失败。
        var candidateHandles = result.Candidate.WindowsInOrder()
            .Select(w => w.Handle)
            .ToHashSet();
        if (!_windowHandles.All(candidateHandles.Contains))
        {
            return false;
        }

        Workspace = result.Candidate;
        _pinnedByMin.Clear();
        _dragHook?.Refresh(Workspace);
        Apply(Workspace);
        return true;
    }

    private static bool ExceedsArea(WindowInfo window, WindowRect area) =>
        ZoneWorkspace.DeclaredMinWidth(window) > area.Width ||
        ZoneWorkspace.DeclaredMinHeight(window) > area.Height;

    /// <summary>
    /// 工作区窗口：只套 DWM 强调色边框，**不改窗口样式**。
    /// 缩放边框由 <see cref="ZoneTitleDragHook"/> 在按下时吞掉，无需移除 WS_THICKFRAME；
    /// 保留原生样式可以让 Chromium 的鼠标进入/离开跟踪正常工作（Edge 垂直标签栏
    /// 不会卡在展开状态），也避免最小化/还原时改样式把窗口弄乱。
    /// </summary>
    private void SyncBorders(IReadOnlyList<ZonePlacement> placements)
    {
        var handles = placements.Select(p => p.Window.Handle).ToHashSet();

        // 最大化的窗口故意不参与摆放（槽位保留），不能把它当成“离开工作区”而恢复样式。
        foreach (var stale in _bordered
                     .Where(h => !handles.Contains(h) &&
                                 !_maximized.Contains(h) &&
                                 !_minimized.Contains(h))
                     .ToList())
        {
            WindowOps.ResetBorderColor(stale);
            RestoreStyle(stale);   // 兼容旧版本留下的“已去掉缩放边框”记录
            _bordered.Remove(stale);
        }

        foreach (var handle in handles.Where(h => !_bordered.Contains(h)))
        {
            WindowOps.SetBorderColor(handle, WindowOps.ZoneBorderColor);
            _bordered.Add(handle);
        }

        // 写盘是为了程序被强杀后下次启动还能把边框加回去
        ZoneStyleStore.Save(_styles);
    }

    private void RestoreStyle(IntPtr handle)
    {
        if (!_styles.TryGetValue(handle, out var style))
        {
            return;
        }

        _styles.Remove(handle);
        WindowOps.RestoreStyle(handle, style);
    }

    private void RestoreBorders()
    {
        foreach (var handle in _bordered)
        {
            WindowOps.ResetBorderColor(handle);
            RestoreStyle(handle);
        }

        _bordered.Clear();
        _styles.Clear();
        ZoneStyleStore.Save(_styles);
    }

    // ---------------- 拖拽分隔线 ----------------

    private ZoneDragHook EnsureDragHook()
    {
        if (_dragHook != null)
        {
            return _dragHook;
        }

        var hook = new ZoneDragHook();
        hook.Start();
        hook.Changed += workspace =>
        {
            if (_postToUi == null)
            {
                Apply(workspace);
            }
            else
            {
                _postToUi(() => Apply(workspace));
            }
        };

        _dragHook = hook;
        return hook;
    }

    private void EnsureTitleHook()
    {
        if (_hoverWatcher == null)
        {
            _hoverWatcher = new ZoneHoverWatcher(() => Workspace);
        }

        _hoverWatcher.Start();

        if (_titleHook != null)
        {
            return;
        }

        var hook = new ZoneTitleDragHook(() => Workspace);
        hook.DragStarted += BeginSwap;
        hook.DragEnded += EndSwap;
        hook.WindowDropped += OnTitleWindowDropped;

        try
        {
            hook.Start();
            _titleHook = hook;
        }
        catch (Exception ex)
        {
            hook.Dispose();
            StatusRequested?.Invoke(
                Loc.T("分区模式：标题栏交换不可用（") + ex.Message + "）", ZoneStatusLevel.Warn);
        }
    }

    private void OnTitleWindowDropped(WindowInfo source, WindowInfo target)
    {
        if (_postToUi == null)
        {
            _ = HandleTitleDropAsync(source, target);
        }
        else
        {
            _postToUi(() => _ = HandleTitleDropAsync(source, target));
        }
    }

    private async Task HandleTitleDropAsync(WindowInfo source, WindowInfo target)
    {
        var generation = _sessionGeneration;
        if (Workspace == null)
        {
            return;
        }

        var result = TrySwap(source, target);
        if (generation != _sessionGeneration || Workspace == null)
        {
            return;
        }

        if (result.Outcome == ZoneSwapOutcome.Impossible)
        {
            if (SwapConfirmationRequested != null)
            {
                await SwapConfirmationRequested(source, target, result);
            }

            return;
        }

        if (result.Outcome is ZoneSwapOutcome.NeedsDividerAdjustment or ZoneSwapOutcome.Reordered)
        {
            if (SwapConfirmationRequested == null)
            {
                return;
            }

            var approved = await SwapConfirmationRequested(source, target, result);
            if (!approved || generation != _sessionGeneration || Workspace == null)
            {
                return;
            }
        }

        if (CommitSwap(result))
        {
            SwapCompleted?.Invoke(source, target, result.Outcome);
        }
    }

    // ---------------- 窗口事件（新窗口 / 关闭 / 最小化） ----------------

    /// <summary>
    /// 工作区开启期间监听顶层窗口事件（SetWinEventHook）：新窗口 SHOW 时自动入槽，
    /// 窗口销毁/隐藏时重新铺开。事件会连发几次，用 <see cref="_syncQueued"/> 合并成一次重排。
    /// </summary>
    private void StartWatch()
    {
        if (_watcher != null)
        {
            return;
        }

        _watcher = new WinEventWatcher();
        _watcher.WindowEvent += OnWindowEvent;
    }

    private void StopWatch()
    {
        if (_watcher == null)
        {
            return;
        }

        _watcher.WindowEvent -= OnWindowEvent;
        _watcher.Dispose();
        _watcher = null;
        _syncQueued = false;
    }

    private void OnWindowEvent(IntPtr hwnd, uint eventType)
    {
        // 销毁事件总是清掉候选记录，即使当前正在拖拽/重排。
        if (eventType == NativeMethods.EVENT_OBJECT_DESTROY)
        {
            _declinedNewcomers.Remove(hwnd);
            _pendingShow.Remove(hwnd);
            _minimized.Remove(hwnd);
            _maximized.Remove(hwnd);
            _detached.Remove(hwnd);
        }

        if (Workspace == null || _swapInProgress)
        {
            return;
        }

        // 层叠模式：用户点中的窗口就是新的队首（Windows 已把它置前，这里把位置也抽到右下）。
        if (eventType == NativeMethods.EVENT_SYSTEM_FOREGROUND)
        {
            PromoteCascadeToFront(hwnd);
            return;
        }

        // 最小化：窗口离开槽位，剩余窗口重新铺开。EVENT_OBJECT 区间收不到这条事件，
        // 只靠 LOCATIONCHANGE 的话会被误当成“窗口被挪走”，反而把空槽位一直留着。
        if (eventType == NativeMethods.EVENT_SYSTEM_MINIMIZESTART)
        {
            if (_windowHandles.Contains(hwnd))
            {
                MarkMinimized(hwnd);
                _ = QueueMinimizeSyncAsync();
            }

            return;
        }

        // 还原最小化：和 SHOW 一样按“新窗口”重新入槽。
        if (eventType == NativeMethods.EVENT_SYSTEM_MINIMIZEEND)
        {
            _minimized.Remove(hwnd);
            if (!_windowHandles.Contains(hwnd))
            {
                _declinedNewcomers.Remove(hwnd);
                _pendingShow.Add(hwnd);
                _ = QueueCandidateSyncAsync(200);
            }
        }

        // 工作区窗口被外部工具（如 DSH 的 computer use）改了位置/大小：把它拉回槽位。
        // 可能是程序自己 SetWindowPos 触发的事件，RealignAsync 比较后再决定要不要重排。
        if (eventType == NativeMethods.EVENT_OBJECT_LOCATIONCHANGE)
        {
            if (_dragHook?.IsDragging == true)
            {
                return;
            }

            if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) == 0)
            {
                _nativeMoveHandled.Remove(hwnd);
            }

            if (_windowHandles.Contains(hwnd))
            {
                // 最小化动画期间窗口矩形会跑到屏幕外，不能拉回槽位。
                if (NativeMethods.IsIconic(hwnd))
                {
                    MarkMinimized(hwnd);
                    _ = QueueMinimizeSyncAsync();
                    return;
                }

                // 正在从最小化恢复（样式/可见性还没稳定）：不要发 WM_CANCELMODE，
                // 也不要把窗口扶正，否则会把任务栏的“还原”动作打断，要点好几次。
                if (_minimized.Contains(hwnd))
                {
                    if (!NativeMethods.IsIconic(hwnd))
                    {
                        _minimized.Remove(hwnd);
                        if (_windowHandles.Contains(hwnd) && Workspace != null)
                        {
                            // 等还原动画结束再扶正，别在动画中间把窗口搬走。
                            _ = QueueRealignAsync(200, force: true);
                            return;
                        }

                        _pendingShow.Add(hwnd);
                    }

                    _ = QueueCandidateSyncAsync(200);
                    return;
                }

                // 最大化：保留槽位，但不再摆放/加边框；还原后自动回到槽位。
                if (NativeMethods.IsZoomed(hwnd))
                {
                    if (!IsOnWorkspaceMonitor(hwnd))
                    {
                        DetachWindow(hwnd, Loc.T("窗口移到了其它显示器"));
                        return;
                    }

                    MarkMaximized(hwnd);
                    return;
                }

                if (_maximized.Contains(hwnd))
                {
                    ScheduleResumeMaximized(hwnd);
                    return;
                }

                // 被拖到别的显示器：移出工作区，让剩余窗口重新铺满。
                if (!IsOnWorkspaceMonitor(hwnd))
                {
                    DetachWindow(hwnd, Loc.T("窗口移到了其它显示器"));
                    return;
                }

                // 左键按住时窗口自己动了：说明标题栏拖拽没被钩子拦住（自定义标题栏、
                // 拖的是缩放边框、或应用自己实现了拖动）。先尝试取消系统的移动循环，
                // 再按槽位扶正一次；同一次按住里不重复扶正，否则会和系统 move loop
                // 来回打架，窗口一直抖。
                if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0 &&
                    !_swapInProgress)
                {
                    HandleNativeMove(hwnd);
                    return;
                }

                _ = QueueRealignAsync();
                return;
            }

            // 被拖到其它显示器、又拖回工作区所在显示器的窗口：重新按新窗口入槽。
            if (_detached.Contains(hwnd) && !NativeMethods.IsIconic(hwnd) &&
                IsOnWorkspaceMonitor(hwnd))
            {
                _detached.Remove(hwnd);
                _declinedNewcomers.Remove(hwnd);
                _pendingShow.Add(hwnd);
                _ = QueueCandidateSyncAsync(250);
                return;
            }

            // 只有 SHOW 登记过的窗口才允许用 LOCATIONCHANGE 补一次候选；
            // 任意未知窗口（尤其是被拒绝后用户拖动它）的移动不能触发 Sync。
            if (_pendingShow.Contains(hwnd))
            {
                _ = QueueCandidateSyncAsync(250);
            }

            return;
        }

        if (eventType == NativeMethods.EVENT_OBJECT_SHOW)
        {
            // 最小化窗口恢复时可能只发 SHOW（没有 MINIMIZEEND）：
            // 如果它本来就还在工作区里，直接补回边框与槽位；否则按新窗口处理。
            if (!NativeMethods.IsIconic(hwnd))
            {
                _minimized.Remove(hwnd);
                if (_windowHandles.Contains(hwnd) && Workspace != null)
                {
                    Apply(Workspace);
                }
            }

            if (!_windowHandles.Contains(hwnd))
            {
                // 重新显示（包括用户关闭/重新打开被拒绝的窗口）允许重新询问。
                _declinedNewcomers.Remove(hwnd);
                _pendingShow.Add(hwnd);

                // 恢复最小化窗口时 SHOW 可能早于 IsIconic 变 false / 标题就绪；
                // 立即 Sync 之外再延迟补一次，避免窗口永远错过加入工作区。
                _ = QueueCandidateSyncAsync(300);
            }
        }

        if (_syncQueued)
        {
            return;
        }

        _syncQueued = true;

        // 和原实现一样先回 UI 线程再重排：合并事件，也避免在 hook 回调里直接弹对话框
        if (_postToUi == null)
        {
            _ = SyncAsync();
        }
        else
        {
            _postToUi(() => _ = SyncAsync());
        }
    }

    /// <summary>
    /// 层叠模式把指定窗口抽到队首：系统已经把它置前，这里把它挪到右下角并重排层叠位置。
    /// 返回是否真的改变了顺序。
    /// </summary>
    public bool PromoteCascadeToFront(IntPtr hwnd)
    {
        var workspace = Workspace;
        if (workspace == null || !workspace.IsCascade || _dragHook?.IsDragging == true)
        {
            return false;
        }

        if (!_windowHandles.Contains(hwnd))
        {
            return false;
        }

        var ordered = workspace.WindowsInOrder();
        var index = ordered.FindIndex(w => w.Handle == hwnd);
        if (index <= 0)
        {
            return false;
        }

        var moved = ordered[index];
        ordered.RemoveAt(index);
        ordered.Insert(0, moved);

        var candidate = workspace.Clone();
        if (!candidate.ReassignWindows(ordered) || !candidate.TryFitToMinimumSizes())
        {
            return false;
        }

        Workspace = candidate;
        _pinnedByMin.Clear();
        _dragHook?.Refresh(candidate);
        Apply(candidate);
        LayoutLog.Write(new[]
        {
            "=== cascade foreground",
            "  window=" + moved.Title,
            "  order=" + string.Join("|", ordered.Select(w => w.Title)),
        });
        return true;
    }

    /// <summary>
    /// 恢复的最小化窗口进入工作区的补一次 Sync：SHOW 当下可能仍 IsIconic/无标题，
    /// 用延迟 + 去抖等它真正显示出来；期间窗口可能又关闭/退出，用 generation 放弃过期任务。
    /// </summary>
    private async Task QueueCandidateSyncAsync(int delayMs)
    {
        if (_candidateSyncQueued || _pendingShow.Count == 0)
        {
            return;
        }

        _candidateSyncQueued = true;
        var generation = _sessionGeneration;
        try
        {
            await Task.Delay(delayMs);
        }
        finally
        {
            _candidateSyncQueued = false;
        }

        if (Workspace == null || _swapInProgress || generation != _sessionGeneration ||
            _pendingShow.Count == 0)
        {
            return;
        }

        if (_postToUi == null)
        {
            await SyncAsync();
        }
        else
        {
            _postToUi(() => _ = SyncAsync());
        }
    }

    /// <summary>最小化后延迟一次重排：等最小化动画把 IsIconic/可见性稳定下来。</summary>
    private async Task QueueMinimizeSyncAsync()
    {
        if (_minimizeSyncQueued)
        {
            return;
        }

        _minimizeSyncQueued = true;
        var generation = _sessionGeneration;
        try
        {
            await Task.Delay(80);
        }
        finally
        {
            _minimizeSyncQueued = false;
        }

        if (Workspace == null || _swapInProgress || generation != _sessionGeneration)
        {
            return;
        }

        if (_postToUi == null)
        {
            await SyncAsync();
        }
        else
        {
            _postToUi(() => _ = SyncAsync());
        }
    }

    /// <summary>
    /// 窗口最小化：先暂停摆放并收掉它的边框/长宽比占位，真正的重排在
    /// <see cref="QueueMinimizeSyncAsync"/> 里做。不提前从 _windowHandles 移除，
    /// 这样 Sync 会把剩余窗口当成“离开”而不是“全是新窗口”。
    /// </summary>
    private void MarkMinimized(IntPtr handle)
    {
        if (!_minimized.Add(handle))
        {
            return;
        }

        _maximized.Remove(handle);
        _aspectLocked.Remove(handle);
        _aspectCounts.Remove(handle);
        _lastActualSizes.Remove(handle);
        _mismatchCounts.Remove(handle);

        // 不在这里恢复窗口样式：最小化时改 WS_THICKFRAME + FRAMECHANGED 会让
        // Electron/Chromium 记错还原位置，任务栏要点好几次才能正常显示。
        // 分区样式保持到退出工作区时再统一恢复。

        // 长宽比缺口是灰色占位窗：窗口一最小化先全部收掉，避免留下灰块/闪烁。
        _placeholders.Clear();
    }

    /// <summary>窗口最大化：保留槽位，但不再摆放、不再套分区边框；还原后回到槽位。</summary>
    private void MarkMaximized(IntPtr handle)
    {
        if (!_maximized.Add(handle))
        {
            return;
        }

        _minimized.Remove(handle);
        _aspectLocked.Remove(handle);
        _aspectCounts.Remove(handle);
        _lastActualSizes.Remove(handle);
        _mismatchCounts.Remove(handle);

        // 只去掉强调色边框，不动样式：把 WS_THICKFRAME 加回去会让最大化窗口
        // 立刻退回还原状态（窗口自己的 WM_NCCALCSIZE/WM_SIZE 会响应这个变化）。
        // 缩放边框继续缺失没关系，分区模式本来就不让用户拖窗口边缩放。
        if (_bordered.Contains(handle))
        {
            WindowOps.ResetBorderColor(handle);
        }

        LayoutLog.Write(new[]
        {
            "=== maximize " + $"0x{handle.ToInt64():X}",
        });

        StatusRequested?.Invoke(
            Loc.T("分区模式：窗口已最大化（槽位保留），还原后会回到原槽位"), ZoneStatusLevel.Info);
    }

    private void ScheduleResumeMaximized(IntPtr handle)
    {
        if (!_resumeMaxQueued.Add(handle))
        {
            return;
        }

        _ = ResumeMaximizedAsync(handle);
    }

    /// <summary>取消最大化后等动画/拖拽结束，再把窗口放回槽位并补回分区边框。</summary>
    private async Task ResumeMaximizedAsync(IntPtr handle)
    {
        var generation = _sessionGeneration;

        try
        {
            // 用户可能是按住标题栏把最大化窗口拖下来：等左键松开再处理，
            // 否则会在拖拽中途把窗口拉回槽位。
            var waited = 0;
            while ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0 &&
                   waited < 4000)
            {
                await Task.Delay(100);
                waited += 100;
            }

            await Task.Delay(120);

            if (Workspace == null || _swapInProgress || generation != _sessionGeneration)
            {
                return;
            }

            if (!NativeMethods.IsWindow(handle))
            {
                _maximized.Remove(handle);
                return;
            }

            // 会话已重建或已经处理过
            if (!_maximized.Contains(handle))
            {
                return;
            }

            // 还原动画期间又被最大化了：继续保持挂起，等下一次还原事件。
            if (NativeMethods.IsZoomed(handle))
            {
                return;
            }

            _maximized.Remove(handle);

            if (_minimized.Contains(handle) || NativeMethods.IsIconic(handle))
            {
                return;
            }

            // 拖到了另一台显示器：移出工作区，不再拉回。
            if (!IsOnWorkspaceMonitor(handle))
            {
                DetachWindow(handle, Loc.T("窗口移到了其它显示器"));
                return;
            }

            // 最大化时把强调色边框去掉了（样式没动），还原后补回来。
            if (_bordered.Contains(handle))
            {
                WindowOps.SetBorderColor(handle, WindowOps.ZoneBorderColor);
            }

            LayoutLog.Write(new[]
            {
                "=== unmaximize " + $"0x{handle.ToInt64():X}",
            });

            Apply(Workspace);
        }
        finally
        {
            _resumeMaxQueued.Remove(handle);
        }
    }

    /// <summary>
    /// 窗口被移到别的显示器：移出当前工作区（保留窗口本身与样式），
    /// 剩余窗口重新铺满；之后拖回来会按新窗口重新入槽。
    /// </summary>
    private void DetachWindow(IntPtr handle, string reason)
    {
        if (!_windowHandles.Contains(handle))
        {
            return;
        }

        _maximized.Remove(handle);
        _minimized.Remove(handle);
        _aspectLocked.Remove(handle);
        _aspectCounts.Remove(handle);
        _lastActualSizes.Remove(handle);
        _mismatchCounts.Remove(handle);
        _pendingShow.Remove(handle);

        if (_bordered.Remove(handle))
        {
            WindowOps.ResetBorderColor(handle);
            RestoreStyle(handle);
        }

        _placeholders.Clear();
        _detached.Add(handle);
        StatusRequested?.Invoke(
            Loc.F($"分区模式：{reason}，已移出工作区（剩余窗口重新铺开）；拖回来可重新入槽"),
            ZoneStatusLevel.Info);

        // 不手动改 _windowHandles：让 Sync 看到集合差异后重建，避免把剩余窗口误判成 newcomer。
        _ = SyncAsync();
    }

    /// <summary>窗口中心是否还在当前工作区所在显示器上（最小化窗口不做跨屏判断）。</summary>
    private bool IsOnWorkspaceMonitor(IntPtr handle)
    {
        if (NativeMethods.IsIconic(handle))
        {
            return true;
        }

        if (!NativeMethods.GetWindowRect(handle, out var rect) ||
            rect.Width <= 0 || rect.Height <= 0)
        {
            return true;
        }

        var center = new NativeMethods.POINT
        {
            X = rect.Left + rect.Width / 2,
            Y = rect.Top + rect.Height / 2,
        };
        var monitor = NativeMethods.MonitorFromPoint(center, NativeMethods.MONITOR_DEFAULTTONEAREST);
        return monitor == IntPtr.Zero || monitor == Monitor;
    }

    /// <summary>
    /// 系统自己开始移动/缩放窗口时的兜底：先发 <c>WM_CANCELMODE</c> 结束它的
    /// 模态 move/size 循环，再按槽位扶正一次。同一次按住只做一次，
    /// 避免“移动 → 扶正 → 再移动”的持续抖动。
    /// </summary>
    private void HandleNativeMove(IntPtr handle)
    {
        if (!_nativeMoveHandled.Add(handle))
        {
            return;
        }

        NativeMethods.GetCursorPos(out var cursor);
        var under = NativeMethods.WindowFromPoint(cursor);
        var root = under == IntPtr.Zero
            ? IntPtr.Zero
            : NativeMethods.GetAncestor(under, NativeMethods.GA_ROOT);

        // 光标不在这个窗口上（比如点的是任务栏图标、开始菜单）：不要发 WM_CANCELMODE，
        // 否则会把任务栏触发的还原动作打断。
        if (root != handle)
        {
            return;
        }

        var visible = WindowOps.GetVisibleBounds(handle);
        LayoutLog.Write(new[]
        {
            "=== native move " + $"0x{handle.ToInt64():X} cursor={cursor.X},{cursor.Y}",
            "  visible=" + (visible?.ToString() ?? "?"),
        });

        NativeMethods.PostMessage(handle, NativeMethods.WM_CANCELMODE, IntPtr.Zero, IntPtr.Zero);
        SnapBack(handle);
    }

    /// <summary>
    /// 左键按住时窗口被系统自己移动/缩放（标题栏拖拽没被钩子拦住，或拖的是缩放边框）：
    /// 立刻按当前槽位摆回去，让它看起来被“钉”住，不跟随鼠标。
    /// 只摆这一个窗口，不走整轮 Apply，避免牵连其它窗口和长宽比占位。
    /// </summary>
    private void SnapBack(IntPtr handle)
    {
        if (_snappingBack || Workspace == null || PlaceRequested == null)
        {
            return;
        }

        ZonePlacement? target = null;
        foreach (var placement in BuildLayout(Workspace).Placements)
        {
            if (placement.Window.Handle == handle)
            {
                target = placement;
                break;
            }
        }

        if (target == null)
        {
            return;
        }

        var actual = WindowOps.GetVisibleBounds(handle);
        if (actual == null)
        {
            return;
        }

        if (Math.Abs(actual.Value.Left - target.Rect.Left) <= 2 &&
            Math.Abs(actual.Value.Top - target.Rect.Top) <= 2 &&
            Math.Abs(actual.Value.Width - target.Rect.Width) <= 2 &&
            Math.Abs(actual.Value.Height - target.Rect.Height) <= 2)
        {
            return;
        }

        _snappingBack = true;
        try
        {
            PlaceRequested.Invoke(new[] { target });
        }
        finally
        {
            _snappingBack = false;
        }
    }

    private bool _realignQueued;
    private DateTime _lastRealign;

    /// <summary>
    /// 合并高频 LOCATIONCHANGE，延迟 150ms 再比对；<paramref name="force"/> 用于
    /// Apply 后主动探一次（不依赖窗口是否再发 LOCATIONCHANGE）。
    /// </summary>
    private async Task QueueRealignAsync(int delayMs = 150, bool force = false)
    {
        if (_realignQueued)
        {
            return;
        }

        _realignQueued = true;
        var generation = _sessionGeneration;
        await Task.Delay(delayMs);

        if (_postToUi == null)
        {
            await RealignAsync(generation, force);
        }
        else
        {
            _postToUi(() => _ = RealignAsync(generation, force));
        }
    }

    private async Task RealignAsync(int generation, bool force = false)
    {
        _realignQueued = false;

        if (Workspace == null || generation != _sessionGeneration ||
            _swapInProgress || _dragHook?.IsDragging == true)
        {
            return;
        }

        // 限频：一秒钟最多纠正一次，防止和会自行改尺寸的窗口来回打架；
        // Apply 后的主动探测可以绕过它，否则只发一次 LOCATIONCHANGE 的窗口
        // 永远等不到第二次观测，长宽比锁定就检测不出来。
        if (!force && (DateTime.UtcNow - _lastRealign).TotalMilliseconds < 1000)
        {
            return;
        }

        // 左键按住时先别抢：可能是用户正把最大化窗口拖下来/拖到另一台显示器，
        // 中途扶正会把系统拖拽拽回去。
        if (!force &&
            (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0 &&
            _swapInProgress == false && _titleHook?.IsDragging != true)
        {
            _ = QueueRealignAsync(300);
            return;
        }

        // 兜底：事件偶尔会漏（最小化动画、系统直接最大化、被其它工具跨屏移动），
        // 在比对之前先按实时状态把窗口标成挂起/移出，避免把最大化或最小化的窗口拉回槽位。
        foreach (var handle in _windowHandles.ToList())
        {
            if (!NativeMethods.IsWindow(handle) || _minimized.Contains(handle))
            {
                continue;
            }

            if (NativeMethods.IsIconic(handle))
            {
                MarkMinimized(handle);
                _ = QueueMinimizeSyncAsync();
                continue;
            }

            if (NativeMethods.IsZoomed(handle))
            {
                if (!IsOnWorkspaceMonitor(handle))
                {
                    DetachWindow(handle, Loc.T("窗口移到了其它显示器"));
                    return;
                }

                MarkMaximized(handle);
                continue;
            }

            if (_maximized.Contains(handle))
            {
                // 已经不在最大化状态（上面 IsZoomed 为 false）：等拖拽结束再放回槽位。
                ScheduleResumeMaximized(handle);
                continue;
            }

            if (!IsOnWorkspaceMonitor(handle))
            {
                DetachWindow(handle, Loc.T("窗口移到了其它显示器"));
                return;
            }
        }

        foreach (var placement in BuildLayout(Workspace).Placements)
        {
            if (IsUnresizable(placement.Window))
            {
                continue;
            }

            if (_pinnedByMin.Contains(placement.Window.Handle))
            {
                continue;
            }

            var actual = WindowOps.GetVisibleBounds(placement.Window.Handle);
            if (actual == null)
            {
                continue;
            }

            var mismatch =
                Math.Abs(actual.Value.Left - placement.Rect.Left) > 6 ||
                Math.Abs(actual.Value.Top - placement.Rect.Top) > 6 ||
                Math.Abs(actual.Value.Width - placement.Rect.Width) > 6 ||
                Math.Abs(actual.Value.Height - placement.Rect.Height) > 6;

            if (!mismatch)
            {
                _mismatchCounts.Remove(placement.Window.Handle);
                _aspectCounts.Remove(placement.Window.Handle);
                continue;
            }

            var handle = placement.Window.Handle;

            // 有些窗口只是被自己的最小尺寸卡住（例如 Agent WeChat 的内容区），
            // 并不是真的长宽比锁定。和“未适配的槽位”比较：实际尺寸贴着最小尺寸、
            // 槽位又更大时，先清掉锁定按槽位再试；连续两次还不动再按固定大小处理。
            var slot = Workspace.Compute()
                .FirstOrDefault(p => p.Window.Handle == handle)?.Rect;
            var minWidth = Math.Max(placement.Window.MinWidth, 0);
            var minHeight = Math.Max(placement.Window.MinHeight, 0);
            var pinnedByMin =
                slot is { } s &&
                ((minWidth > 0 && actual.Value.Width <= minWidth + 4 && s.Width > actual.Value.Width + 4) ||
                 (minHeight > 0 && actual.Value.Height <= minHeight + 4 && s.Height > actual.Value.Height + 4));

            if (pinnedByMin)
            {
                if (_aspectLocked.Remove(handle))
                {
                    _lastActualSizes.Remove(handle);
                }

                _aspectCounts.Remove(handle);
                _mismatchCounts.Remove(handle);

                // 只按完整槽位重排一次；之后不再对这条窗口做 realign，
                // 否则会在“适配矩形 / 完整槽位”之间来回切换，占位窗反复创建销毁。
                _pinnedByMin.Add(handle);
                _lastRealign = DateTime.UtcNow;
                Apply(Workspace);
                return;
            }

            if (_aspectLocked.ContainsKey(handle))
            {
                _lastRealign = DateTime.UtcNow;
                Apply(Workspace);
                return;
            }

            // 实际尺寸和进入工作区前完全一样，且已经贴近最小尺寸：更像固定大小/不可缩放窗口，
            // 走自适应排除；否则可能是长宽比锁定（窗口已经处在自己的比例尺寸）。
            var sameAsOriginal =
                actual.Value.Width == placement.Window.Bounds.Width &&
                actual.Value.Height == placement.Window.Bounds.Height;
            var fixedLike = sameAsOriginal &&
                            actual.Value.Width <= Math.Max(placement.Window.MinWidth, 0) + 4 &&
                            actual.Value.Height <= Math.Max(placement.Window.MinHeight, 0) + 4;
            if (fixedLike)
            {
                _mismatchCounts.TryGetValue(handle, out var count);
                count++;
                _mismatchCounts[handle] = count;
                if (count >= 2)
                {
                    _mismatchCounts.Remove(handle);
                    await HandleAdaptiveUnresizableAsync(placement.Window);
                    await SyncAsync();
                    return;
                }

                _lastRealign = DateTime.UtcNow;
                Apply(Workspace);
                return;
            }

            _mismatchCounts.Remove(handle);

            // 连续两次实际宽高比一致、且和槽位比例明显不同：长宽比锁定。
            _lastActualSizes.TryGetValue(handle, out var previous);
            var actualRatio = actual.Value.Height > 0
                ? actual.Value.Width / (double)actual.Value.Height
                : 0;
            var previousRatio = previous.Height > 0
                ? previous.Width / (double)previous.Height
                : 0;
            var stableRatio = previousRatio > 0 &&
                              Math.Abs(actualRatio - previousRatio) <= 0.02;
            if (stableRatio)
            {
                _aspectCounts.TryGetValue(handle, out var aspectCount);
                aspectCount++;
                _aspectCounts[handle] = aspectCount;
                if (aspectCount >= 2)
                {
                    var planRatio = placement.Rect.Width / (double)placement.Rect.Height;
                    if (Math.Abs(planRatio - actualRatio) > 0.02)
                    {
                        _aspectLocked[handle] = (actual.Value.Width, actual.Value.Height);
                        _aspectCounts.Remove(handle);
                        _lastActualSizes.Remove(handle);
                        _lastRealign = DateTime.UtcNow;
                        Apply(Workspace);
                        return;
                    }
                }
            }
            else
            {
                _aspectCounts[handle] = 1;
            }

            _lastActualSizes[handle] = (actual.Value.Width, actual.Value.Height);
            _lastRealign = DateTime.UtcNow;
            Apply(Workspace);
            return;
        }

        await Task.CompletedTask;
    }

    private async Task HandleAdaptiveUnresizableAsync(WindowInfo window)
    {
        _unresizableHandles.Add(window.Handle);
        if (!_fixedAskedProcesses.Contains(window.ProcessId))
        {
            _fixedAskedProcesses.Add(window.ProcessId);
            var decision = ZoneWhitelistDecision.Skip;
            if (UnresizableWindowRequested != null)
            {
                try
                {
                    decision = await UnresizableWindowRequested(window);
                }
                catch
                {
                    decision = ZoneWhitelistDecision.Skip;
                }
            }

            _fixedSkippedProcesses.Add(window.ProcessId);
            if (decision != ZoneWhitelistDecision.AddToWhitelist && !_fixedSizeNotified)
            {
                _fixedSizeNotified = true;
                StatusRequested?.Invoke(
                    Loc.F($"分区模式：固定大小窗口不参与分区：{window.Title}"),
                    ZoneStatusLevel.Warn);
            }
        }
    }

    private async Task SyncAsync()
    {
        // 合并：把标志清掉再干活（和原实现「先入队、回调里清标志」一致）
        _syncQueued = false;

        // 对话框可能挂很久；期间用户可能退出/切换布局，返回后要能认出“这是上一代会话”
        var generation = _sessionGeneration;

        try
        {
            if (Workspace == null || _swapInProgress ||
                (IsInteractionBusy?.Invoke() ?? false))
            {
                return;
            }

            var all = await FilterUnresizableAsync(_collectWindows(), Monitor);
            var rules = _getWhitelist?.Invoke();
            bool Whitelisted(WindowInfo window) =>
                rules != null && ZoneWhitelist.IsWhitelisted(window, rules);
            var whitelistedOnMonitor = all
                .Where(w => !w.CannotMove && w.Monitor == Monitor && Whitelisted(w))
                .ToList();
            if (whitelistedOnMonitor.Count > 0)
            {
                var newlyAppeared = whitelistedOnMonitor
                    .Any(w => !_initialWhitelistHandles.Contains(w.Handle));
                if (newlyAppeared)
                {
                    NotifyWhitelistIgnored();
                }
            }

            var windows = LayoutService.ZoneWindowsOnMonitor(all, Monitor)
                .Where(w => !Whitelisted(w))
                .Where(w => !_declinedNewcomers.Contains(w.Handle))
                .Where(w => !_parkedHandles.Contains(w.Handle))
                .ToList();
            var zOrder = windows.ToList();

            // 有槽位空出来时，从右下角队列补位；补位窗口重新进入正常槽位规划。
            // 固定 N 格由 SyncFixedSlots 按“每个槽位自己的队列”补位，不能先走全局队列。
            if (!_fixedSlots)
            {
                PromoteParkedWindows(windows, all);
                zOrder = windows.ToList();
            }

            // 恢复的窗口可能在另一台显示器上：当前工作区不跨屏，不能静默丢掉。
            // 白名单窗口本来就不参与，不算跨屏候选。
            var otherMonitor = all
                .Where(w => !w.CannotMove && w.Monitor != Monitor &&
                            !_windowHandles.Contains(w.Handle) &&
                            !_parkedHandles.Contains(w.Handle) &&
                            !_declinedNewcomers.Contains(w.Handle) && !Whitelisted(w))
                .ToList();
            if (otherMonitor.Count > 0)
            {
                NotifyCrossMonitor(otherMonitor.Count);
            }
            else
            {
                _lastCrossMonitorCount = 0;
            }

            // 固定 N 格：不重建工作区，只在现有槽位里换人/补位，比例保持不变。
            if (_fixedSlots && Workspace != null)
            {
                SyncFixedSlots(windows, zOrder, all);
                return;
            }

            // 粘住上一次的槽位分配：窗口短暂消失（被别的工具隐藏/最小化）再回来时，
            // 不能当成新窗口排到最后（否则原本的主窗会被挤到小格子里）。
            // 仍在列表里的老窗口按上次的顺序排，新窗口保持 Z 序接在后面。
            if (_lastOrder.Count > 0)
            {
                windows = windows
                    .OrderBy(w =>
                    {
                        var index = _lastOrder.IndexOf(w.Handle);
                        return index < 0 ? int.MaxValue : index;
                    })
                    .ToList();
            }

            if (windows.Count == 0)
            {
                // 只有确实全部最小化/关闭时才清空；暂时被 cloaked 或移到其它显示器
                // 的窗口不能当成“都走了”，否则回来时会被一起当成新窗口重排。
                var stillThere = _windowHandles.Where(NativeMethods.IsWindow).ToList();
                if (stillThere.Count > 0 && !stillThere.All(NativeMethods.IsIconic))
                {
                    return;
                }

                // 所有窗口都最小化/移走了：清掉句柄与占位，保留会话本身；
                // 任一窗口还原后会被当成新窗口重新入槽。
                SyncBorders(Array.Empty<ZonePlacement>());
                _placeholders.Clear();
                _windowHandles.Clear();
                _lastOrder.Clear();
                StatusRequested?.Invoke(
                    Loc.T("分区模式：所有窗口都已离开，等待窗口恢复后重新入槽"), ZoneStatusLevel.Info);
                return;
            }

            var handles = new HashSet<IntPtr>(windows.Select(w => w.Handle));
            if (handles.SetEquals(_windowHandles))
            {
                _pendingShow.RemoveWhere(h => _windowHandles.Contains(h));
                if (otherMonitor.Count > 0)
                {
                    NotifyCrossMonitor(otherMonitor.Count);
                }

                return;
            }

            var newcomers = zOrder.Where(w => !_windowHandles.Contains(w.Handle)).ToList();

            var gap = _getGap();
            var area = _getArea(Monitor);
            var candidates = new List<WindowInfo>(windows);
            var allowMainSwap = true;

            // 动态分配先尝试增量改树：新窗口切最大槽位、关窗让兄弟子树填满，
            // 其余分隔线保持不变；失败再退回整体重建。
            if (!_fixedSlots && Workspace != null && !Workspace.IsCascade)
            {
                var missing = _windowHandles
                    .Where(h => windows.All(w => w.Handle != h) && !_parkedHandles.Contains(h))
                    .ToList();
                ZoneWorkspace? incremental = Workspace;

                if (newcomers.Count > 0 && missing.Count == 0)
                {
                    foreach (var newcomer in newcomers)
                    {
                        incremental = incremental?.AddWindowToLargestSlot(
                            newcomer, Kind != LayoutKind.Rows);
                        if (incremental == null)
                        {
                            break;
                        }
                    }
                }
                else if (missing.Count > 0 && newcomers.Count == 0)
                {
                    foreach (var handle in missing)
                    {
                        incremental = incremental?.RemoveWindow(handle);
                        if (incremental == null)
                        {
                            break;
                        }
                    }
                }
                else
                {
                    incremental = null;
                }

                if (incremental != null &&
                    incremental.WindowsInOrder().Count == windows.Count)
                {
                    incremental.FitToMinimumSizes();
                    if (ZoneFits(incremental))
                    {
                        Workspace = incremental;
                        _pinnedByMin.Clear();
                        _dragHook?.Refresh(incremental);
                        Apply(incremental);
                        UpdateWindowHandles(windows);
                        LayoutLog.Write(new[]
                        {
                            "=== incremental " + (newcomers.Count > 0 ? "add" : "remove"),
                            "  windows=" + string.Join("|", windows.Select(w => w.Title)),
                        });
                        StatusRequested?.Invoke(
                            newcomers.Count > 0
                                ? Loc.F($"分区模式（{LayoutNames.Display(Kind)}）：新窗口已加入（{windows.Count} 个，保留分界线）")
                                : Loc.F($"分区模式（{LayoutNames.Display(Kind)}）：窗口已离开（{windows.Count} 个，保留分界线）"),
                            ZoneStatusLevel.Info);
                        return;
                    }
                }
            }

            while (true)
            {
                if (generation != _sessionGeneration || Workspace == null)
                {
                    return;
                }

                var (workspace, swap) = CreateWorkspace(
                    Kind, candidates, area, gap, allowMainSwap);
                PreserveRatios(workspace, candidates.Count);
                workspace.FitToMinimumSizes();

                if (swap != null)
                {
                    // 网格只有换主窗才排得下：先请用户许可；不同意就按“放不下”继续（不再问）
                    if (MainSwapRequested == null)
                    {
                        allowMainSwap = false;
                        continue;
                    }

                    var approved = await MainSwapRequested(swap);
                    if (generation != _sessionGeneration || Workspace == null)
                    {
                        return;
                    }

                    if (approved)
                    {
                        // 对话框期间窗口可能变化：重新枚举一次，用“批准的主窗”重新规划后应用，
                        // 让工作区与一次性布局批准后的 pinned 结果逐像素一致。
                        var latest = LayoutService.ZoneWindowsOnMonitor(_collectWindows(), Monitor);
                        if (generation != _sessionGeneration || Workspace == null)
                        {
                            return;
                        }

                        var latestMain = latest.FirstOrDefault(w => w.Handle == swap.Handle);
                        if (latest.Count == 0 || latestMain == null)
                        {
                            StatusRequested?.Invoke(
                                Loc.T("分区模式：窗口在询问期间发生变化，已取消换主窗"), ZoneStatusLevel.Warn);
                            return;
                        }

                        var pinned = new List<WindowInfo>(latest.Count) { latestMain };
                        pinned.AddRange(latest.Where(w => w.Handle != latestMain.Handle));
                        var (swapped, stillNeedsSwap) = CreateWorkspace(
                            Kind, pinned, area, gap, allowMainSwap: false);
                        PreserveRatios(swapped, pinned.Count);
                        swapped.FitToMinimumSizes();
                        if (stillNeedsSwap != null || !ZoneFits(swapped))
                        {
                            StatusRequested?.Invoke(
                                Loc.T("分区模式：窗口在询问期间发生变化，未能换主窗"), ZoneStatusLevel.Warn);
                            return;
                        }

                        Workspace = swapped;
                        _dragHook?.Refresh(swapped);
                        Apply(swapped);
                        UpdateWindowHandles(latest);

                        var swapChange = newcomers.Count > 0
                            ? Loc.F($"新窗口已加入（{latest.Count} 个，已换主窗）")
                            : Loc.F($"窗口已离开（{latest.Count} 个，已换主窗）");
                        StatusRequested?.Invoke(
                            Loc.F($"分区模式（{LayoutNames.Display(Kind)}）：{swapChange}"), ZoneStatusLevel.Info);
                        return;
                    }

                    allowMainSwap = false;
                    continue;
                }

                if (ZoneFits(workspace))
                {
                    Workspace = workspace;
                    _dragHook?.Refresh(workspace);
                    Apply(workspace);
                    UpdateWindowHandles(candidates);

                    var change = newcomers.Count > 0
                        ? Loc.F($"新窗口已加入（{candidates.Count} 个）")
                        : Loc.F($"窗口已离开（{candidates.Count} 个）");
                    StatusRequested?.Invoke(
                        Loc.F($"分区模式（{LayoutNames.Display(Kind)}）：{change}"), ZoneStatusLevel.Info);
                    return;
                }

                // 放不下时先尝试保持所有窗口、只换排列；失败后再考虑最小化。
                var arranged = ZoneArrangement.FindForWindows(
                    Kind, candidates, area, gap, _getColumnsLimit(),
                    allowMainSwap: false, out _);
                if (arranged != null)
                {
                    Workspace = arranged;
                    _pinnedByMin.Clear();
                    _dragHook?.Refresh(arranged);
                    Apply(arranged);
                    UpdateWindowHandles(candidates);
                    StatusRequested?.Invoke(
                        Loc.F($"分区模式（{LayoutNames.Display(Kind)}）：已重排其它窗口以放下最小尺寸"),
                        ZoneStatusLevel.Info);
                    return;
                }

                // 关窗 / 最小化触发时没有新窗口：不要走“最小化几个窗口腾空间”的询问，
                // 也不要把别的窗口最小化；保持原布局并说明。
                if (newcomers.Count == 0)
                {
                    StatusRequested?.Invoke(
                        Loc.F($"分区模式（{LayoutNames.Display(Kind)}）：窗口已离开，") +
                        Loc.T("剩余窗口最小尺寸放不下，保持原布局"), ZoneStatusLevel.Warn);
                    return;
                }

                // 放不下：从**原始 Z 序**最底层开始找“踢出几个才能排下”，
                // 最久没用的旧窗口优先；新窗口永远不进入 victims。
                // v0.2 动态分配：victims 不最小化，层叠到右下角并进入队列。
                var removable = PickOverflowVictims(zOrder, candidates, newcomers);

                List<WindowInfo>? victims = null;
                List<WindowInfo>? selected = null;
                ZoneWorkspace? fitted = null;
                for (var k = 1; k <= removable.Count; k++)
                {
                    var drop = removable.Take(k).ToList();
                    var subset = candidates.Where(w => !drop.Contains(w)).ToList();
                    if (subset.Count == 0)
                    {
                        break;
                    }

                    var attempt = CreateWorkspace(
                        Kind, subset, area, gap, allowMainSwap: false).Workspace;
                    PreserveRatios(attempt, subset.Count);
                    attempt.FitToMinimumSizes();
                    if (ZoneFits(attempt))
                    {
                        victims = drop;
                        selected = subset;
                        fitted = attempt;
                        break;
                    }
                }

                if (fitted == null || victims == null || selected == null)
                {
                    StatusRequested?.Invoke(
                        Loc.T("分区模式：新窗口最小尺寸比工作区还大，无法加入"), ZoneStatusLevel.Warn);
                    return;
                }

                ParkWindows(victims);
                Workspace = fitted;
                _pinnedByMin.Clear();
                _dragHook?.Refresh(fitted);
                Apply(fitted);
                UpdateWindowHandles(selected);
                StatusRequested?.Invoke(
                    Loc.F($"分区模式（{LayoutNames.Display(Kind)}）：新窗口已加入，{victims.Count} 个窗口进入右下角队列"),
                    ZoneStatusLevel.Info);
                return;
            }
        }
        catch (Exception ex)
        {
            StatusRequested?.Invoke(Loc.T("更新工作区失败：") + ex.Message, ZoneStatusLevel.Error);
        }
    }

    private void NotifyCrossMonitor(int count)
    {
        var now = DateTime.UtcNow;
        if (count == _lastCrossMonitorCount &&
            (now - _lastCrossMonitorNotice).TotalSeconds < 5)
        {
            return;
        }

        _lastCrossMonitorCount = count;
        _lastCrossMonitorNotice = now;
        StatusRequested?.Invoke(
            Loc.F($"分区模式：{count} 个窗口在另一台显示器上，未加入当前工作区"),
            ZoneStatusLevel.Warn);
    }

    // ---------------- 规划 ----------------

    /// <summary>每个窗口分到的格子都不小于它声明的最小尺寸（含绝对下限）。</summary>
    private static bool ZoneFits(ZoneWorkspace workspace) =>
        workspace.Compute().All(p =>
            p.Rect.Width >= ZoneWorkspace.DeclaredMinWidth(p.Window) &&
            p.Rect.Height >= ZoneWorkspace.DeclaredMinHeight(p.Window));

    private void PreserveRatios(ZoneWorkspace workspace, int windowCount)
    {
        var current = Workspace;
        if (current != null && current.WindowsInOrder().Count == windowCount)
        {
            workspace.CopyRatiosFrom(current);
        }
    }

    /// <summary>
    /// 规划入口：网格走 <see cref="ZoneWorkspace.PlanGrid"/>（3/4 窗左日右口 / 左右两个日，
    /// 5/6 窗逐排列拟合；<paramref name="allowMainSwap"/> 为 false 时只接受自然主窗的解），
    /// 左右并排走 <see cref="ZoneWorkspace.PlanColumns"/>（每行列数 + 舒适宽度换行），
    /// 其余（主窗在左 / 上下堆叠）仍按 <see cref="ZoneWorkspace.Create"/>。
    /// 返回值第二个元素非 null 表示“需要用户同意换主窗”，此时不能应用第一个元素。
    /// </summary>
    private (ZoneWorkspace Workspace, WindowInfo? MainSwapRequested) CreateWorkspace(
        LayoutKind kind, IReadOnlyList<WindowInfo> windows, WindowRect area, int gap,
        bool allowMainSwap = true)
    {
        ZoneWorkspace workspace;
        WindowInfo? swap = null;

        if (kind == LayoutKind.Grid)
        {
            var planned = ZoneWorkspace.PlanGrid(windows, area, gap, keepMain: !allowMainSwap);
            if (planned != null)
            {
                workspace = planned.Value.Workspace;
                swap = planned.Value.MainSwapRequested;
                return (workspace, swap);
            }
        }

        workspace = kind == LayoutKind.Columns
            ? ZoneWorkspace.PlanColumns(windows, area, gap, _getColumnsLimit())
            : ZoneWorkspace.Create(kind, windows, area, gap);
        return (workspace, swap);
    }
}
