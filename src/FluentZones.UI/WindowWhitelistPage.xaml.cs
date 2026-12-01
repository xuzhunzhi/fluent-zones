using System.Collections.ObjectModel;
using System.ComponentModel;
using FluentZones.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentZones.UI;

/// <summary>
/// 独立窗口白名单表格：类似任务管理器的 ListView，勾选某个窗口即排除它（仅分区工作区），
/// 右上角「置顶」把窗口钉在最前面，方便一边看列表一边点目标窗口。
/// </summary>
public sealed partial class WindowWhitelistPage : Page
{
    private readonly AppSettings _settings;
    private readonly Action _onChanged;
    private readonly Action<bool>? _setTopmost;
    private readonly List<WindowWhitelistItem> _all = new();
    private bool _syncing;

    public ObservableCollection<WindowWhitelistItem> VisibleItems { get; } = new();

    public WindowWhitelistPage(
        AppSettings settings, Action onChanged, Action<bool>? setTopmost = null)
    {
        _settings = settings;
        _onChanged = onChanged;
        _setTopmost = setTopmost;
        InitializeComponent();
        UiLocalizer.Apply(this);
        RefreshItems();
    }

    /// <summary>语言切换后重排静态文字和表格内容。</summary>
    public void Relocalize()
    {
        UiLocalizer.Apply(this);
        RefreshItems();
    }

    private void RefreshItems()
    {
        _all.Clear();
        var windows = WindowCollector.Collect()
            .OrderBy(w => w.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(w => w.ClassName, StringComparer.OrdinalIgnoreCase);

        foreach (var window in windows)
        {
            _all.Add(new WindowWhitelistItem(window, WindowRuleStore.IsExcluded(window)));
        }

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var query = SearchBox?.Text?.Trim() ?? string.Empty;
        _syncing = true;
        try
        {
            VisibleItems.Clear();
            foreach (var item in _all)
            {
                if (query.Length == 0 ||
                    item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    item.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.ClassName.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    VisibleItems.Add(item);
                }
            }
        }
        finally
        {
            _syncing = false;
        }

        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var excluded = _all.Count(i => i.IsExcluded);
        SummaryText.Text =
            Loc.F($"共 {_all.Count} 个窗口 · 当前排除 {excluded} 个 · 已保存 {_settings.WindowRules.Count} 条规则");
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshItems();

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.WindowRules.Count == 0)
        {
            return;
        }

        _settings.WindowRules.Clear();
        SettingsStore.Save(_settings);
        WindowRuleStore.SetRules(_settings.WindowRules);

        _syncing = true;
        try
        {
            foreach (var item in _all)
            {
                item.IsExcluded = false;
            }
        }
        finally
        {
            _syncing = false;
        }

        UpdateSummary();
        _onChanged?.Invoke();
    }

    private void ExclusionCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        if (sender is not CheckBox check ||
            check.DataContext is not WindowWhitelistItem item)
        {
            return;
        }

        Toggle(item, check.IsChecked == true);
        check.IsChecked = item.IsExcluded;
    }

    private void Toggle(WindowWhitelistItem item, bool excluded)
    {
        if (excluded)
        {
            if (!WindowRuleStore.IsExcluded(item.Window))
            {
                // 列表按“进程 + 窗口类”勾选；类名为空时才退到标题。
                var rule = WindowRule.Capture(item.Window.Handle);
                rule.MatchProcess = rule.ProcessName.Length > 0;
                rule.MatchClass = rule.ClassName.Length > 0;
                rule.MatchTitle = rule.ClassName.Length == 0 && rule.TitleContains.Length > 0;
                if (rule.MatchProcess || rule.MatchClass || rule.MatchTitle)
                {
                    _settings.WindowRules.Add(rule);
                    SettingsStore.Save(_settings);
                    WindowRuleStore.SetRules(_settings.WindowRules);
                }
            }
        }
        else
        {
            _settings.WindowRules.RemoveAll(r => r.Matches(item.Window));
            SettingsStore.Save(_settings);
            WindowRuleStore.SetRules(_settings.WindowRules);
        }

        _syncing = true;
        try
        {
            // 同一进程+类的其它窗口会一起变化，统一刷新勾选状态。
            foreach (var other in _all)
            {
                other.IsExcluded = WindowRuleStore.IsExcluded(other.Window);
            }
        }
        finally
        {
            _syncing = false;
        }

        UpdateSummary();
        _onChanged?.Invoke();
    }

    private void TopmostToggle_Changed(object sender, RoutedEventArgs e) =>
        _setTopmost?.Invoke(TopmostToggle.IsChecked == true);
}

/// <summary>表格一行：窗口信息 + 是否排除。</summary>
public sealed class WindowWhitelistItem : INotifyPropertyChanged
{
    private bool _isExcluded;

    public WindowWhitelistItem(WindowInfo window, bool isExcluded)
    {
        Window = window;
        _isExcluded = isExcluded;
    }

    public WindowInfo Window { get; }

    public string Title => string.IsNullOrWhiteSpace(Window.Title) ? Loc.T("(无标题)") : Window.Title;

    public string ProcessName => ZoneWhitelist.ProcessName(Window.ProcessId);

    public string ClassName => Window.ClassName;

    public string ExcludeAutomationName => Loc.F($"排除 {Title}");

    public bool IsExcluded
    {
        get => _isExcluded;
        set
        {
            if (_isExcluded == value)
            {
                return;
            }

            _isExcluded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExcluded)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
