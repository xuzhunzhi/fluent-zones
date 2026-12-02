using System.Diagnostics;
using System.Reflection;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using FluentZones.Core;

namespace FluentZones.UI;

public sealed partial class MainWindow : Window
{
    private readonly LayoutService _layouts = new();
    private readonly HotkeyManager _hotkeys = new();
    private readonly AppSettings _settings;

    private readonly Dictionary<string, HotkeyRow> _rows = new();
    private readonly Dictionary<string, TextBlock> _keycapTexts = new();
    private readonly Dictionary<string, int> _layoutHotkeyIds = new();
    private readonly Dictionary<string, int> _allMonitorHotkeyIds = new();
    private readonly Dictionary<LayoutKind, Button> _cards = new();

    private Button? _highlightedCard;
    private Button? _restoreCard;
    private string? _editingAction;
    private int _nextHotkeyId = 1;
    private bool _initializing = true;
    private bool _syncingToggle;
    private bool _syncingZoneToggle;
    private bool _hotkeysAvailable;
    private bool _prompting;
    private bool _elevationPrompted;
    private bool _closePrompting;
    private bool _allowClose;
    private bool _syncingCloseAction;
    private Window? _whitelistWindow;
    private bool _syncingWhitelistAction;
    private bool _syncingFixedAction;
    private bool _syncingMaterial;
    private bool _syncingTheme;
    private bool _syncingLanguage;
    private bool _syncingMinWindow;
    private string? _entryWhitelistNotice;
    private TrayIcon? _tray;

    // 分区工作区的状态机（切分树、窗口句柄、显示器、布局类型、边框、拖拽钩子、窗口事件）都在 Core；
    // 这里只保留开关、窗口的收集/摆放、状态栏、对话框、卡片高亮和快照这些 UI 胶水。
    private readonly ZoneSession _zones;

    private enum StatusLevel
    {
        Info,
        Success,
        Warn,
        Error,
    }

    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.8) };

    public MainWindow()
    {
        InitializeComponent();

        // 下拉菜单收起时默认带淡出/位移动画，看着拖泥带水：去掉 ComboBox 弹层动画
        AttachInstantPopup(ScopeCombo);

        _toastTimer.Tick += (_, _) => HideToast();

        // 上次被强杀 / 崩溃时可能没恢复窗口边框，启动时先补回来
        ZoneStyleStore.RestoreAll();
        ZoneStyleStore.RepairFromLog();

        _settings = SettingsStore.Load();
        Loc.Set(_settings.Language);
        ZoneWorkspace.SetMinimumSlotSize(_settings.MinWindowWidth, _settings.MinWindowHeight);
        ZoneWorkspace.SetCascadeSizeRatio(_settings.CascadeSizeRatio);
        WindowRuleStore.SetRules(_settings.WindowRules);

        // 工作区状态机在 Core：这里只注入「枚举窗口 / 量可用区域 / 取间隙 / 每行列数 / 回 UI 线程」
        _zones = new ZoneSession(
            collectWindows: () => _layouts.GetZoneWindows(),
            getArea: ZoneArea,
            getGap: () => CurrentOptions().Gap,
            getColumnsLimit: () => _settings.ColumnsLimit,
            postToUi: PostToUi,
            getWhitelist: () => _settings.ZoneWhitelist);
        // 长宽比适配留下的条带不再创建深色占位窗：占位窗会被反复 Apply
        // 创建/销毁，屏幕上的黑边会闪。留空显示桌面更稳定。
        _zones.PlaceholdersEnabled = false;
        _zones.PlaceRequested += placements =>
            _layouts.PlaceRects(placements.Select(p => (p.Window.Handle, p.Rect)));
        _zones.StatusRequested += OnZoneStatus;
        _zones.OverflowRequested = AskZoneOverflowAsync;
        _zones.MainSwapRequested = AskMainSwapAsync;
        _zones.SwapConfirmationRequested = AskSwapAsync;
        _zones.SwapCompleted += OnSwapCompleted;
        _zones.UnresizableWindowRequested = AskUnresizableAsync;
        _zones.SlotStrategy = _settings.ZoneSlotStrategy;
        _zones.SlotStrategyRequested = AskSlotStrategyAsync;
        _zones.IsInteractionBusy = () => _prompting;
        // 只记第一次进入前的窗口位置：Ctrl+Alt+0 永远回到非工作区状态；
        // 放在 EnterAsync 校验通过、尚未移动窗口时执行，进入失败不会污染快照。
        _zones.BeforeApply = windows =>
        {
            if (!_zones.IsActive)
            {
                _layouts.CaptureSnapshot(windows);
            }
        };

        Title = "Fluent Zones";
        AppWindow.Title = "Fluent Zones";
        RootGrid.Loaded += (_, _) =>
        {
            FitWindowToWorkArea();
            UiLocalizer.Apply(RootGrid);
            UiLocalizer.ApplyNavigationItems(Nav);
        };

        ApplyMaterial();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        TryStyleTitleBar();

        BuildLayoutCards();
        HookStartupCardHover();
        StartupExpander.Expanding += (_, _) => AnimateStartupContent();
        ApplyOptionsToUi();
        BuildHotkeyRows();
        BuildAboutLinks();
        AboutHero.SizeChanged += (_, e) => UpdateAboutHeroLayout(e.NewSize.Width);

        SetVersionText();
        Nav.SelectedItem = Nav.MenuItems[0];
        ApplyTheme();
        UiLocalizer.Apply(RootGrid);

        RootGrid.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnRootKeyDown), true);

        // 录制热键时窗口失焦（Alt+Tab、点别的程序）就取消录制，
        // 否则录制状态会一直挂着，全局热键也跟着被静音
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated)
            {
                CancelCapture(silent: true);
            }
        };

        _hotkeys.HotkeyPressed += OnHotkeyPressed;
        try
        {
            _hotkeys.Start();
            _hotkeysAvailable = true;
            RegisterAllHotkeys();
            if (!_hotkeys.TryRegister(
                    9000,
                    new HotkeyCombo(HotkeyCombo.ModControl | HotkeyCombo.ModAlt, 0x5A),
                    HotkeyAction.Zones,
                    out var zoneError))
            {
                UpdateStatus(Loc.T("分区模式热键 Ctrl+Alt+Z 注册失败：") + zoneError, StatusLevel.Warn);
            }
            else
            {
                UpdateStatus(
                    ZoneToggle.IsOn && !_zones.IsActive
                        ? Loc.T("分区模式已开启：选一个布局（卡片或 Ctrl+Alt+1..5）进入工作区")
                        : Loc.T("就绪：Ctrl+Alt+Z 开关分区模式；选布局进入工作区"),
                    StatusLevel.Info);
            }
        }
        catch (Exception ex)
        {
            _hotkeysAvailable = false;
            UpdateStatus(Loc.T("热键服务启动失败：") + ex.Message, StatusLevel.Error);
        }

        _initializing = false;

        try
        {
            _tray = new TrayIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"));
            _tray.OpenRequested += () => DispatcherQueue.TryEnqueue(ShowFromTray);
            _tray.ExitRequested += () => DispatcherQueue.TryEnqueue(ExitFromTray);
            _tray.Start();
        }
        catch (Exception ex)
        {
            _tray?.Dispose();
            _tray = null;
            UpdateStatus(Loc.T("托盘图标启动失败：") + ex.Message, StatusLevel.Warn);
        }

        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnClosed;
    }

    // ---------------- 窗口 ----------------

    private bool _sized;

    /// <summary>按当前显示器的缩放比例决定窗口大小（AppWindow 用的是物理像素）。</summary>
    private void FitWindowToWorkArea()
    {
        if (_sized)
        {
            return;
        }

        _sized = true;

        try
        {
            var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
            var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            var width = Math.Min((int)Math.Round(1000 * scale), (int)(work.Width * 0.95));
            var height = Math.Min((int)Math.Round(880 * scale), (int)(work.Height * 0.92));

            AppWindow.Resize(new SizeInt32(width, height));
            AppWindow.Move(new PointInt32(
                work.X + (work.Width - width) / 2,
                work.Y + (work.Height - height) / 2));

            ContentScroller.Focus(FocusState.Programmatic);
        }
        catch
        {
            // 尺寸调整失败不影响使用
        }
    }

    private bool IsDarkTheme() => _settings.Theme switch
    {
        AppTheme.Dark => true,
        AppTheme.Light => false,
        _ => Application.Current.RequestedTheme == ApplicationTheme.Dark,
    };

    private void TryStyleTitleBar()
    {
        try
        {
            StyleTitleBar(AppWindow.TitleBar, IsDarkTheme(), fillBackground: false);
        }
        catch
        {
            // 某些系统版本不支持自定义标题栏颜色
        }
    }

    private static void StyleTitleBar(AppWindowTitleBar titleBar, bool dark, bool fillBackground)
    {
        if (fillBackground)
        {
            var background = dark
                ? ColorHelper.FromArgb(0xFF, 0x20, 0x20, 0x20)
                : ColorHelper.FromArgb(0xFF, 0xF3, 0xF3, 0xF3);
            titleBar.BackgroundColor = background;
            titleBar.InactiveBackgroundColor = background;
        }

        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

        var foreground = dark ? Colors.White : Colors.Black;
        var inactive = dark
            ? ColorHelper.FromArgb(0x99, 0xFF, 0xFF, 0xFF)
            : ColorHelper.FromArgb(0x99, 0x00, 0x00, 0x00);
        var hoverBackground = dark
            ? ColorHelper.FromArgb(0x18, 0xFF, 0xFF, 0xFF)
            : ColorHelper.FromArgb(0x10, 0x00, 0x00, 0x00);
        var pressedBackground = dark
            ? ColorHelper.FromArgb(0x30, 0xFF, 0xFF, 0xFF)
            : ColorHelper.FromArgb(0x20, 0x00, 0x00, 0x00);

        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = inactive;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonHoverBackgroundColor = hoverBackground;
        titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.ButtonPressedBackgroundColor = pressedBackground;
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        // 恢复工作区里被去掉的窗口边框（并清掉落盘记录），再释放拖拽钩子与窗口监听
        _whitelistWindow?.Close();
        _whitelistWindow = null;
        _zones.Dispose();
        _hotkeys.Dispose();
        _tray?.Dispose();
        _tray = null;
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose)
        {
            return;
        }

        if (_closePrompting)
        {
            args.Cancel = true;
            return;
        }

        switch (_settings.CloseAction)
        {
            case CloseAction.Exit:
                _allowClose = true;
                return;

            case CloseAction.MinimizeToTray when _tray != null:
                args.Cancel = true;
                HideToTray();
                return;

            default:
                args.Cancel = true;
                _ = PromptCloseAsync();
                return;
        }
    }

    private async Task PromptCloseAsync()
    {
        if (_closePrompting)
        {
            return;
        }

        _closePrompting = true;

        try
        {
            CancelCapture(silent: true);
            BringWindowToFront();

            var noPrompt = new CheckBox
            {
                Content = Loc.T("不再提示"),
                IsChecked = false,
            };

            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = Loc.T("关闭后程序会退出，分区模式和全局热键都会停止。\n\n") +
                       Loc.T("也可以最小化到托盘，继续在后台运行。"),
                TextWrapping = TextWrapping.Wrap,
            });
            content.Children.Add(noPrompt);

            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = Loc.T("关闭 Fluent Zones"),
                Content = content,
                PrimaryButtonText = Loc.T("最小化到托盘"),
                SecondaryButtonText = Loc.T("直接退出"),
                CloseButtonText = Loc.T("取消"),
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = _tray != null,
            };

            var result = await dialog.ShowAsync();
            CloseAction? chosen = result switch
            {
                ContentDialogResult.Primary => CloseAction.MinimizeToTray,
                ContentDialogResult.Secondary => CloseAction.Exit,
                _ => null,
            };

            if (chosen == null)
            {
                return;
            }

            if (noPrompt.IsChecked == true)
            {
                _settings.CloseAction = chosen.Value;
                SettingsStore.Save(_settings);
                SyncCloseActionCombo();
            }

            if (chosen.Value == CloseAction.MinimizeToTray)
            {
                HideToTray();
            }
            else
            {
                ExitApplication();
            }
        }
        finally
        {
            _closePrompting = false;
        }
    }

    private void HideToTray()
    {
        if (_tray == null)
        {
            UpdateStatus(Loc.T("托盘图标不可用，无法最小化到托盘"), StatusLevel.Warn);
            return;
        }

        try
        {
            AppWindow.Hide();
            UpdateStatus(Loc.T("已最小化到托盘，热键和分区模式继续工作；双击托盘图标恢复"), StatusLevel.Info);
        }
        catch (Exception ex)
        {
            UpdateStatus(Loc.T("最小化到托盘失败：") + ex.Message, StatusLevel.Warn);
        }
    }

    private void ShowFromTray()
    {
        try
        {
            AppWindow.Show();
        }
        catch
        {
            // 窗口已经显示时 Show 可能抛异常，忽略
        }

        Activate();
    }

    private void ExitFromTray()
    {
        _tray?.Dispose();
        _tray = null;
        ExitApplication();
    }

    private void ExitApplication()
    {
        _allowClose = true;
        Close();

        try
        {
            Application.Current.Exit();
        }
        catch
        {
            // Close 已经走完清理时 Exit 可能已经无效，忽略
        }
    }

    private void SyncCloseActionCombo()
    {
        _syncingCloseAction = true;
        CloseActionCombo.SelectedIndex = _settings.CloseAction switch
        {
            CloseAction.MinimizeToTray => 1,
            CloseAction.Exit => 2,
            _ => 0,
        };
        _syncingCloseAction = false;
    }

    private SystemBackdrop? CreateBackdrop() => _settings.Material switch
    {
        AppMaterial.Mica => new MicaBackdrop { Kind = MicaKind.Base },
        AppMaterial.MicaAlt => new MicaBackdrop { Kind = MicaKind.BaseAlt },
        AppMaterial.Acrylic => new DesktopAcrylicBackdrop(),
        _ => null,
    };

    private void ApplyMaterial() => SystemBackdrop = CreateBackdrop();

    private void SyncMaterialCombo()
    {
        if (MaterialCombo == null)
        {
            return;
        }

        _syncingMaterial = true;
        try
        {
            MaterialCombo.SelectedIndex = _settings.Material switch
            {
                AppMaterial.Mica => 0,
                AppMaterial.MicaAlt => 1,
                AppMaterial.Acrylic => 2,
                _ => 3,
            };
        }
        finally
        {
            _syncingMaterial = false;
        }
    }

    private void MaterialCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _syncingMaterial)
        {
            return;
        }

        _settings.Material = MaterialCombo.SelectedIndex switch
        {
            0 => AppMaterial.Mica,
            1 => AppMaterial.MicaAlt,
            2 => AppMaterial.Acrylic,
            _ => AppMaterial.Solid,
        };
        SettingsStore.Save(_settings);
        ApplyMaterial();
    }

    // ---------------- 主题与语言 ----------------

    private void ApplyTheme()
    {
        var theme = _settings.Theme switch
        {
            AppTheme.Light => ElementTheme.Light,
            AppTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };

        RootGrid.RequestedTheme = theme;
        if (_whitelistWindow?.Content is FrameworkElement content)
        {
            content.RequestedTheme = theme;
        }

        // 扩展标题栏的按钮由 DWM 绘制，不会跟随 RootGrid.RequestedTheme；
        // 深色模式必须显式把前景色/悬停背景改成浅色，否则右上角是黑图标。
        TryStyleTitleBar();
        if (_whitelistWindow != null)
        {
            try
            {
                StyleTitleBar(_whitelistWindow.AppWindow.TitleBar, IsDarkTheme(), fillBackground: true);
            }
            catch
            {
                // 标准标题栏不支持自定义颜色时忽略
            }
        }

        // 主题变化后重新挂一次材质，避免切换深色时亚克力/云母没有重绘。
        ApplyMaterial();
    }

    private void SyncThemeCombo()
    {
        if (ThemeCombo == null)
        {
            return;
        }

        _syncingTheme = true;
        try
        {
            ThemeCombo.SelectedIndex = _settings.Theme switch
            {
                AppTheme.Light => 1,
                AppTheme.Dark => 2,
                _ => 0,
            };
        }
        finally
        {
            _syncingTheme = false;
        }
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _syncingTheme)
        {
            return;
        }

        _settings.Theme = ThemeCombo.SelectedIndex switch
        {
            1 => AppTheme.Light,
            2 => AppTheme.Dark,
            _ => AppTheme.System,
        };
        SettingsStore.Save(_settings);
        ApplyTheme();
    }

    private void SyncLanguageCombo()
    {
        if (LanguageCombo == null)
        {
            return;
        }

        _syncingLanguage = true;
        try
        {
            LanguageCombo.SelectedIndex = _settings.Language switch
            {
                AppLanguage.SimplifiedChinese => 1,
                AppLanguage.English => 2,
                _ => 0,
            };
        }
        finally
        {
            _syncingLanguage = false;
        }
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _syncingLanguage)
        {
            return;
        }

        _settings.Language = LanguageCombo.SelectedIndex switch
        {
            1 => AppLanguage.SimplifiedChinese,
            2 => AppLanguage.English,
            _ => AppLanguage.System,
        };
        SettingsStore.Save(_settings);
        ApplyLanguage();
    }

    /// <summary>
    /// 语言切换即时生效：先换 <see cref="Loc"/>，再把界面里的文字按当前语言重新映射一遍。
    /// 代码动态生成的卡片/热键/链接会重建，保证英文模式下的组合文字也一起换掉。
    /// </summary>
    private void ApplyLanguage()
    {
        CancelCapture(silent: true);
        Loc.Set(_settings.Language);

        UiLocalizer.Apply(RootGrid);
        UiLocalizer.ApplyNavigationItems(Nav);

        BuildLayoutCards();
        BuildHotkeyRows();
        RefreshHotkeyHints();
        BuildAboutLinks();

        var wasInitializing = _initializing;
        _initializing = true;
        try
        {
            ApplyOptionsToUi();
        }
        finally
        {
            _initializing = wasInitializing;
        }

        SetVersionText();
        UpdateWindowWhitelistSummary();

        if (_whitelistWindow?.Content is WindowWhitelistPage page)
        {
            page.Relocalize();
            _whitelistWindow.Title = Loc.T("窗口白名单");
        }

        UpdateStatus(Loc.T("界面语言已切换"), StatusLevel.Success);
    }

    // ---------------- 布局卡片 ----------------

    private void BuildLayoutCards()
    {
        LayoutCardsHost.Children.Clear();
        _cards.Clear();
        _keycapTexts.Clear();
        _highlightedCard = null;

        var kinds = new[]
        {
            LayoutKind.Cascade,
            LayoutKind.Columns,
            LayoutKind.Rows,
            LayoutKind.Grid,
            LayoutKind.MainLeft,
        };

        for (var i = 0; i < kinds.Length; i++)
        {
            var card = CreateLayoutCard(kinds[i]);
            var gear = CreateGearButton(kinds[i]);

            // 齿轮和卡片是兄弟而不是父子：点齿轮不会触发"单击卡片立即排布"
            var host = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
            host.Children.Add(card);
            host.Children.Add(gear);
            AttachGearHover(card, gear);

            Grid.SetColumn(host, i % 3);
            Grid.SetRow(host, i / 3);
            LayoutCardsHost.Children.Add(host);
            _cards[kinds[i]] = card;
        }

        _restoreCard = CreateRestoreCard();
        Grid.SetColumn(_restoreCard, 2);
        Grid.SetRow(_restoreCard, 1);
        LayoutCardsHost.Children.Add(_restoreCard);
        _restoreCard.IsEnabled = true;
    }

    private Button CreateLayoutCard(LayoutKind kind)
    {
        var action = kind.ToString();
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(BuildPreview(kind));

        stack.Children.Add(new TextBlock
        {
            Text = LayoutNames.Display(kind),
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
        });

        stack.Children.Add(new TextBlock
        {
            Text = LayoutNames.Description(kind),
            Style = (Style)Application.Current.Resources["SecondaryCaptionTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MinHeight = 32,
        });

        var (keycap, keycapText) = CreateKeycap(GetComboText(action));
        _keycapTexts[action] = keycapText;
        stack.Children.Add(keycap);

        var button = new Button
        {
            Content = stack,
            Style = (Style)Application.Current.Resources["LayoutCardButtonStyle"],
        };
        ToolTipService.SetToolTip(button,
            Loc.F($"{LayoutNames.Display(kind)}　{GetComboText(action)}\nShift + 热键 = 作用于所有显示器"));
        button.Click += (_, _) => ApplyLayout(kind);
        return button;
    }

    /// <summary>
    /// 卡片右上角的齿轮：打开该布局的参数设置。网格和左右并排有参数，其余三张卡片的齿轮置灰。
    /// </summary>
    private Button CreateGearButton(LayoutKind kind)
    {
        var configurable = kind is LayoutKind.Grid or LayoutKind.Columns;

        var gear = new Button
        {
            Content = new FontIcon { Glyph = "\uE713", FontSize = 14 },
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 6, 0),
            IsEnabled = configurable,
            Opacity = configurable ? 0.5 : 0.25,
        };

        AutomationProperties.SetName(
            gear,
            configurable ? Loc.F($"{LayoutNames.Display(kind)}设置") : Loc.F($"{LayoutNames.Display(kind)}暂无可调参数"));
        ToolTipService.SetToolTip(
            gear,
            kind == LayoutKind.Grid
                ? Loc.T("设置：最多窗口数")
                : kind == LayoutKind.Columns
                    ? Loc.T("设置：每行列数")
                    : Loc.T("该布局暂无可调参数"));

        if (configurable)
        {
            gear.Click += async (_, _) =>
            {
                if (kind == LayoutKind.Grid)
                {
                    await ShowGridSettingsAsync();
                }
                else
                {
                    await ShowColumnsSettingsAsync();
                }
            };
        }

        return gear;
    }

    /// <summary>齿轮平时淡显，鼠标悬停卡片时变明显。</summary>
    private static void AttachGearHover(Button card, Button gear)
    {
        var normal = gear.Opacity;

        void Enter() => gear.Opacity = gear.IsEnabled ? 0.95 : 0.35;
        void Exit() => gear.Opacity = normal;

        card.PointerEntered += (_, _) => Enter();
        card.PointerExited += (_, _) => Exit();
        gear.PointerEntered += (_, _) => Enter();
        gear.PointerExited += (_, _) => Exit();
    }

    /// <summary>
    /// 网格的设置弹窗：最多窗口数（<see cref="AppSettings.GridLimitMin"/>–<see cref="AppSettings.GridLimitMax"/>）。
    /// 「恢复默认」只把弹窗里的值改回默认，点「保存」才写入设置。
    /// </summary>
    private async Task ShowGridSettingsAsync()
    {
        if (_prompting)
        {
            return;
        }

        _prompting = true;

        try
        {
            // 正在录制热键时把录制收起来，否则弹窗里的按键会被录制流程吃掉
            CancelCapture(silent: true);
            BringWindowToFront();

            var limitBox = new NumberBox
            {
                Header = Loc.T("最多窗口数"),
                Value = _settings.GridLimit,
                Minimum = AppSettings.GridLimitMin,
                Maximum = AppSettings.GridLimitMax,
                SmallChange = 1,
                LargeChange = 1,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
                ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten,
                Width = 160,
                HorizontalAlignment = HorizontalAlignment.Left,
            };

            var content = new StackPanel { Spacing = 12, MinWidth = 340 };
            content.Children.Add(new TextBlock
            {
                Text = Loc.F($"窗口比格子多时，多出来的会被最小化（按 Z 序，最久没用的先下去），") +
                       Loc.F($"Ctrl+Alt+0 可一起还原。范围 {AppSettings.GridLimitMin}–{AppSettings.GridLimitMax}。"),
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["SecondaryCaptionTextBlockStyle"],
            });
            content.Children.Add(limitBox);

            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = Loc.T("网格平铺设置"),
                Content = content,
                PrimaryButtonText = Loc.T("保存"),
                SecondaryButtonText = Loc.T("恢复默认"),
                CloseButtonText = Loc.T("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };

            // 恢复默认不关弹窗，只把值改回默认，再点保存才生效
            dialog.SecondaryButtonClick += (_, args) =>
            {
                args.Cancel = true;
                limitBox.Value = AppSettings.GridLimitDefault;
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            var raw = limitBox.Value;
            var value = double.IsNaN(raw) ? _settings.GridLimit : (int)Math.Round(raw);
            _settings.GridLimit = Math.Clamp(value, AppSettings.GridLimitMin, AppSettings.GridLimitMax);
            SettingsStore.Save(_settings);

            UpdateStatus(
                Loc.F($"网格：最多 {_settings.GridLimit} 格（超出的窗口按 Z 序最小化）"),
                StatusLevel.Info);
        }
        catch (Exception ex)
        {
            UpdateStatus(Loc.T("打开设置失败：") + ex.Message, StatusLevel.Error);
        }
        finally
        {
            _prompting = false;
        }
    }

    /// <summary>左右并排的设置：每行列数（3 / 4），用下拉选，不要数字输入。</summary>
    private async Task ShowColumnsSettingsAsync()
    {
        if (_prompting)
        {
            return;
        }

        _prompting = true;

        try
        {
            CancelCapture(silent: true);
            BringWindowToFront();

            var combo = new ComboBox
            {
                Header = Loc.T("每行列数"),
                MinWidth = 180,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            combo.Items.Add(Loc.T("3 列"));
            combo.Items.Add(Loc.T("4 列"));
            combo.SelectedIndex = _settings.ColumnsLimit == AppSettings.ColumnsLimitMin ? 0 : 1;
            AttachInstantPopup(combo);

            var content = new StackPanel { Spacing = 12, MinWidth = 340 };
            content.Children.Add(new TextBlock
            {
                Text = Loc.F($"窗口按每行 3 或 4 个排列，放不下的自动换到下一行。") +
                       Loc.F($"范围 {AppSettings.ColumnsLimitMin}–{AppSettings.ColumnsLimitMax} 列。"),
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["SecondaryCaptionTextBlockStyle"],
            });
            content.Children.Add(combo);

            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = Loc.T("左右并排设置"),
                Content = content,
                PrimaryButtonText = Loc.T("保存"),
                SecondaryButtonText = Loc.T("恢复默认"),
                CloseButtonText = Loc.T("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };

            // 恢复默认只改弹窗里的值，点保存才写入
            dialog.SecondaryButtonClick += (_, args) =>
            {
                args.Cancel = true;
                combo.SelectedIndex = 1;
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            var value = combo.SelectedIndex == 0
                ? AppSettings.ColumnsLimitMin
                : AppSettings.ColumnsLimitMax;
            _settings.ColumnsLimit = value;
            SettingsStore.Save(_settings);
            UpdateStatus(Loc.F($"左右并排：每行最多 {value} 列"), StatusLevel.Info);
        }
        catch (Exception ex)
        {
            UpdateStatus(Loc.T("打开设置失败：") + ex.Message, StatusLevel.Error);
        }
        finally
        {
            _prompting = false;
        }
    }

    private Button CreateRestoreCard()
    {
        const string action = "Restore";
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new FontIcon
        {
            Glyph = "\uE7A7",
            FontSize = 22,
            HorizontalAlignment = HorizontalAlignment.Left,
            Style = (Style)Application.Current.Resources["AccentFontIconStyle"],
        });

        stack.Children.Add(new TextBlock
        {
            Text = Loc.T("还原布局"),
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
        });

        stack.Children.Add(new TextBlock
        {
            Text = Loc.T("把窗口放回上一次排列之前的位置"),
            Style = (Style)Application.Current.Resources["SecondaryCaptionTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MinHeight = 32,
        });

        var (keycap, keycapText) = CreateKeycap(GetComboText(action));
        _keycapTexts[action] = keycapText;
        stack.Children.Add(keycap);

        var button = new Button
        {
            Content = stack,
            Style = (Style)Application.Current.Resources["LayoutCardButtonStyle"],
        };
        ToolTipService.SetToolTip(button, Loc.T("还原上一次布局　") + GetComboText(action));
        button.Click += (_, _) => RestoreLayout();
        return button;
    }

    private static UIElement BuildPreview(LayoutKind kind)
    {
        const double width = 96;
        const double height = 54;

        var canvas = new Canvas
        {
            Width = width,
            Height = height,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        foreach (var rect in PreviewRects(kind))
        {
            var window = CreatePreviewWindow(rect.Width, rect.Height);
            Canvas.SetLeft(window, rect.X);
            Canvas.SetTop(window, rect.Y);
            canvas.Children.Add(window);
        }

        return canvas;
    }

    /// <summary>卡片缩略图里的“小窗口”：浅色底 + 细描边 + 一条标题栏，五个布局共用同一套画法。</summary>
    private static FrameworkElement CreatePreviewWindow(double width, double height)
    {
        var accent = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];

        var root = new Grid
        {
            Width = Math.Max(width, 4),
            Height = Math.Max(height, 4),
        };

        root.Children.Add(new Border
        {
            Background = accent,
            CornerRadius = new CornerRadius(2.5),
            Opacity = 0.18,
        });

        root.Children.Add(new Border
        {
            BorderBrush = accent,
            BorderThickness = new Thickness(0.8),
            CornerRadius = new CornerRadius(2.5),
            Opacity = 0.5,
        });

        if (width >= 18 && height >= 12)
        {
            root.Children.Add(new Border
            {
                Background = accent,
                CornerRadius = new CornerRadius(1.2),
                Height = 2.6,
                Width = Math.Max(width * 0.42, 6),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(2.4, 2.4, 0, 0),
                Opacity = 0.65,
            });
        }

        return root;
    }

    private static List<Rect> PreviewRects(LayoutKind kind)
    {
        const double width = 96;
        const double height = 54;
        var rects = new List<Rect>();

        switch (kind)
        {
            case LayoutKind.Cascade:
                for (var i = 0; i < 3; i++)
                {
                    rects.Add(new Rect(4 + i * 9, 4 + i * 6, 60, 38));
                }

                break;

            case LayoutKind.Columns:
                rects.Add(new Rect(0, 0, 30, height));
                rects.Add(new Rect(33, 0, 30, height));
                rects.Add(new Rect(66, 0, 30, height));
                break;

            case LayoutKind.Rows:
                rects.Add(new Rect(0, 0, width, 16));
                rects.Add(new Rect(0, 19, width, 16));
                rects.Add(new Rect(0, 38, width, 16));
                break;

            case LayoutKind.Grid:
                rects.Add(new Rect(0, 0, 58, 32));
                rects.Add(new Rect(61, 0, 35, 32));
                rects.Add(new Rect(0, 35, 46, 19));
                rects.Add(new Rect(49, 35, 47, 19));
                break;

            case LayoutKind.MainLeft:
                rects.Add(new Rect(0, 0, 58, height));
                rects.Add(new Rect(61, 0, 35, 16));
                rects.Add(new Rect(61, 19, 35, 16));
                rects.Add(new Rect(61, 38, 35, 16));
                break;
        }

        return rects;
    }

    private static (Border Border, TextBlock Text) CreateKeycap(string text)
    {
        var textBlock = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Style = (Style)Application.Current.Resources["SecondaryCaptionTextBlockStyle"],
        };

        var border = new Border
        {
            Style = (Style)Application.Current.Resources["KeycapBorderStyle"],
            Child = textBlock,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        return (border, textBlock);
    }

    // ---------------- 选项 ----------------

    private void ApplyOptionsToUi()
    {
        GapSlider.Value = Math.Clamp(_settings.Gap, 0, 40);
        GapValueText.Text = $"{(int)Math.Round(GapSlider.Value)} px";
        SyncMinWindowBoxes();
        CascadeRatioSlider.Value = Math.Clamp(
            Math.Round(_settings.CascadeSizeRatio * 100), 50, 95);
        CascadeRatioText.Text = $"{(int)Math.Round(CascadeRatioSlider.Value)} %";
        ScopeCombo.SelectedIndex = _settings.Scope == LayoutScope.AllMonitors ? 1 : 0;

        var startupEnabled = _settings.StartWithWindows || StartupRegistration.IsEnabled();
        _settings.StartWithWindows = startupEnabled;
        StartupToggle.IsOn = startupEnabled;

        // 打包（MSIX）应用不能提权：管理员模式启动在商店版里不可用
        ElevatedToggle.IsEnabled = !HostInfo.IsPackaged;
        ElevatedToggle.IsOn = _settings.RunAsAdmin && !HostInfo.IsPackaged;
        ToolTipService.SetToolTip(
            ElevatedToggle,
            HostInfo.IsPackaged
                ? Loc.T("MSIX 打包版不能请求管理员权限")
                : Loc.T("启动时请求管理员权限（UAC）"));

        UpdateToggleText(StartupStateText, StartupToggle);
        UpdateToggleText(ElevatedStateText, ElevatedToggle);

        // 恢复「分区模式」能力开关；这里只是 UI 同步，不能反过来写设置。
        _syncingZoneToggle = true;
        ZoneToggle.IsOn = _settings.ZoneModeEnabled;
        _syncingZoneToggle = false;
        UpdateToggleText(ZoneStateText, ZoneToggle);

        SlotStrategyCombo.SelectedIndex = _settings.ZoneSlotStrategy switch
        {
            ZoneSlotStrategy.Fixed => 1,
            ZoneSlotStrategy.Ask => 2,
            _ => 0,
        };

        SwapConfirmToggle.IsOn = _settings.ConfirmSwapOnFit;
        UpdateToggleText(SwapConfirmStateText, SwapConfirmToggle);
        CloseActionCombo.SelectedIndex = _settings.CloseAction switch
        {
            CloseAction.MinimizeToTray => 1,
            CloseAction.Exit => 2,
            _ => 0,
        };

        WhitelistActionCombo.SelectedIndex = _settings.ZoneWhitelistAction switch
        {
            ZoneWhitelistAction.Minimize => 1,
            ZoneWhitelistAction.Topmost => 2,
            _ => 0,
        };
        FixedWhitelistActionCombo.SelectedIndex = _settings.UnresizableWindowAction switch
        {
            UnresizableWindowAction.AddToWhitelist => 1,
            UnresizableWindowAction.Skip => 2,
            _ => 0,
        };
        RebuildWhitelistRows();
        UpdateWindowWhitelistSummary();
        SyncMaterialCombo();
        SyncThemeCombo();
        SyncLanguageCombo();
        ApplyTheme();
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var tag = args.SelectedItemContainer?.Tag as string ?? "home";
        HomePanel.Visibility = tag == "home" ? Visibility.Visible : Visibility.Collapsed;
        PrefsPanel.Visibility = tag == "prefs" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "prefs")
        {
            // 打开偏好页时刷新窗口白名单摘要
            UpdateWindowWhitelistSummary();
        }
        HotkeysPanel.Visibility = tag == "hotkeys" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        AboutPanel.Visibility = tag == "about" ? Visibility.Visible : Visibility.Collapsed;

        // 折叠的面板在启动时不在可视化树里，首次打开时再按当前语言扫一遍。
        FrameworkElement? active = tag switch
        {
            "prefs" => PrefsPanel,
            "hotkeys" => HotkeysPanel,
            "settings" => SettingsPanel,
            "about" => AboutPanel,
            _ => HomePanel,
        };
        UiLocalizer.Apply(active);
        UiLocalizer.ApplyNavigationItems(sender);

        ContentScroller.ChangeView(null, 0, null, true);
    }

    private void SetVersionText()
    {
        // 用 InformationalVersion 而不是 AssemblyVersion：打包 beta 时通过
        // -p:Version=0.2.0-beta.1 传入的预发布标识才能显示在关于/设置页。
        var assembly = typeof(MainWindow).Assembly;
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        var display = string.IsNullOrWhiteSpace(informational)
            ? assembly.GetName().Version?.ToString(3) ?? "0.1.0"
            : informational.Split('+')[0];

        var text = Loc.F($"版本 {display}");
        VersionText.Text = text;
        if (SettingsVersionText != null)
        {
            SettingsVersionText.Text = text;
        }
    }

    private void SyncMinWindowBoxes()
    {
        if (MinWindowWidthBox == null || MinWindowHeightBox == null)
        {
            return;
        }

        _syncingMinWindow = true;
        try
        {
            MinWindowWidthBox.Value = _settings.MinWindowWidth;
            MinWindowHeightBox.Value = _settings.MinWindowHeight;
        }
        finally
        {
            _syncingMinWindow = false;
        }
    }

    private void MinWindowSize_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_initializing || _syncingMinWindow)
        {
            return;
        }

        var width = double.IsNaN(MinWindowWidthBox.Value)
            ? _settings.MinWindowWidth
            : (int)Math.Round(MinWindowWidthBox.Value);
        var height = double.IsNaN(MinWindowHeightBox.Value)
            ? _settings.MinWindowHeight
            : (int)Math.Round(MinWindowHeightBox.Value);

        _settings.MinWindowWidth = Math.Clamp(
            width, AppSettings.MinWindowWidthMin, AppSettings.MinWindowWidthMax);
        _settings.MinWindowHeight = Math.Clamp(
            height, AppSettings.MinWindowHeightMin, AppSettings.MinWindowHeightMax);
        SyncMinWindowBoxes();
        SettingsStore.Save(_settings);
        ZoneWorkspace.SetMinimumSlotSize(_settings.MinWindowWidth, _settings.MinWindowHeight);

        if (_zones.IsActive)
        {
            _zones.Refresh();
        }

        UpdateStatus(
            $"最小可用窗口：{_settings.MinWindowWidth} × {_settings.MinWindowHeight} px",
            StatusLevel.Info);
    }

    private void GapSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (GapValueText != null)
        {
            GapValueText.Text = $"{(int)Math.Round(e.NewValue)} px";
        }

        if (_initializing)
        {
            return;
        }

        _settings.Gap = (int)Math.Round(e.NewValue);
        SettingsStore.Save(_settings);
    }

    private void CascadeRatioSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (CascadeRatioText != null)
        {
            CascadeRatioText.Text = $"{(int)Math.Round(e.NewValue)} %";
        }

        if (_initializing)
        {
            return;
        }

        _settings.CascadeSizeRatio = Math.Clamp(
            e.NewValue / 100.0, AppSettings.CascadeRatioMin, AppSettings.CascadeRatioMax);
        SettingsStore.Save(_settings);
        ZoneWorkspace.SetCascadeSizeRatio(_settings.CascadeSizeRatio);

        if (_zones.IsActive)
        {
            _zones.Reapply();
        }

        UpdateStatus(
            Loc.F($"层叠窗口比例：{(int)Math.Round(_settings.CascadeSizeRatio * 100)} %"),
            StatusLevel.Info);
    }

    private void ScopeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        _settings.Scope = ScopeCombo.SelectedIndex == 1
            ? LayoutScope.AllMonitors
            : LayoutScope.CursorMonitor;
        SettingsStore.Save(_settings);
        UpdateStatus(
            Loc.T("作用范围：") + (_settings.Scope == LayoutScope.AllMonitors ? Loc.T("所有显示器") : Loc.T("鼠标所在显示器")),
            StatusLevel.Info);
    }

    private void SlotStrategyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        _settings.ZoneSlotStrategy = SlotStrategyCombo.SelectedIndex switch
        {
            1 => ZoneSlotStrategy.Fixed,
            2 => ZoneSlotStrategy.Ask,
            _ => ZoneSlotStrategy.Dynamic,
        };
        SettingsStore.Save(_settings);
        _zones.SetSlotStrategy(_settings.ZoneSlotStrategy);
        UpdateStatus(
            Loc.T("槽位策略：") + (_settings.ZoneSlotStrategy switch
            {
                ZoneSlotStrategy.Fixed => Loc.T("固定 N 格"),
                ZoneSlotStrategy.Ask => Loc.T("每次询问"),
                _ => Loc.T("动态分配"),
            }),
            StatusLevel.Info);
    }

    /// <summary>
    /// ComboBox 的下拉弹层默认带 PopupThemeTransition（淡出 + 位移），收起时看着拖泥带水。
    /// 这里把模板里 Popup 的转场去掉，让展开/收起即时完成。
    /// </summary>
    private static void AttachInstantPopup(ComboBox combo)
    {
        combo.Loaded += (_, _) => DisablePopupAnimations(combo);
        combo.DropDownOpened += (_, _) => DisablePopupAnimations(combo);
    }

    private static void DisablePopupAnimations(ComboBox combo)
    {
        combo.ApplyTemplate();

        var popup = FindPopup(combo);
        if (popup?.Child is not DependencyObject child)
        {
            return;
        }

        // 弹层卡片、列表项各自都有转场（淡出/位移/入场），收起时会各动各的；
        // 全部清掉，卡片和文字作为一个整体即时收起。
        ClearTransitions(child);
    }

    private static void ClearTransitions(DependencyObject root)
    {
        if (root is UIElement element)
        {
            element.Transitions = null;
        }

        if (root is Panel panel)
        {
            panel.ChildrenTransitions = null;
        }

        if (root is ItemsControl items)
        {
            items.ItemContainerTransitions = null;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            ClearTransitions(VisualTreeHelper.GetChild(root, i));
        }
    }

    private static Popup? FindPopup(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Popup popup)
            {
                return popup;
            }

            var nested = FindPopup(child);
            if (nested != null)
            {
                return nested;
            }
        }

        return null;
    }

    private void StartupToggle_Toggled(object sender, RoutedEventArgs e)
    {
        UpdateToggleText(StartupStateText, StartupToggle);

        if (_initializing || _syncingToggle)
        {
            return;
        }

        try
        {
            StartupRegistration.SetEnabled(StartupToggle.IsOn);
            _settings.StartWithWindows = StartupToggle.IsOn;
            SettingsStore.Save(_settings);
            UpdateStatus(StartupToggle.IsOn ? Loc.T("已设置为开机启动") : Loc.T("已取消开机启动"), StatusLevel.Info);
        }
        catch (Exception ex)
        {
            _syncingToggle = true;
            StartupToggle.IsOn = !StartupToggle.IsOn;
            _syncingToggle = false;
            UpdateStatus(Loc.T("设置开机启动失败：") + ex.Message, StatusLevel.Error);
        }
    }

    private void ElevatedToggle_Toggled(object sender, RoutedEventArgs e)
    {
        UpdateToggleText(ElevatedStateText, ElevatedToggle);

        if (_initializing)
        {
            return;
        }

        _settings.RunAsAdmin = ElevatedToggle.IsOn;
        SettingsStore.Save(_settings);
        UpdateStatus(
            ElevatedToggle.IsOn
                ? Loc.T("管理员模式启动：下次启动会请求管理员权限（UAC）")
                : Loc.T("已关闭管理员模式启动"),
            StatusLevel.Info);
    }

    /// <summary>
    /// 悬停时整张“启动”卡片变灰（和 Windows 设置里的可展开卡片一致）。
    /// Expander 标题本身是个按钮，会把指针事件吃掉，所以在根节点用 PointerMoved 判断位置。
    /// </summary>
    private void HookStartupCardHover()
    {
        RootGrid.AddHandler(
            UIElement.PointerMovedEvent,
            new PointerEventHandler((_, e) => UpdateStartupCardHover(e.GetCurrentPoint(RootGrid).Position)),
            true);
        RootGrid.AddHandler(
            UIElement.PointerExitedEvent,
            new PointerEventHandler((_, _) => SetStartupCardHover(false)),
            true);
    }

    private void UpdateStartupCardHover(Point position)
    {
        if (StartupCard.ActualWidth <= 0 || StartupCard.ActualHeight <= 0)
        {
            return;
        }

        var transform = StartupCard.TransformToVisual(RootGrid);
        var bounds = transform.TransformBounds(
            new Rect(0, 0, StartupCard.ActualWidth, StartupCard.ActualHeight));
        SetStartupCardHover(bounds.Contains(position));
    }

    private void SetStartupCardHover(bool hover)
    {
        StartupCard.Style = (Style)Application.Current.Resources[
            hover ? "StartupCardHoverStyle" : "StartupCardNormalStyle"];
    }

    /// <summary>关于页的资源磁贴：每个磁贴是一个可点击卡片，2 列排布，最后一项占满整行。</summary>
    private void BuildAboutLinks()
    {
        AboutLinksHost.Children.Clear();

        var links = new (string Glyph, string Title, string Subtitle, string Url)[]
        {
            ("\uE8A7", "GitHub 仓库", "源码、提交与版本", "https://github.com/xuzhunzhi/fluent-zones"),
            ("\uE896", "最新版本", "下载与更新日志", "https://github.com/xuzhunzhi/fluent-zones/releases/latest"),
            ("\uE736", "使用说明", "README 与已知限制", "https://github.com/xuzhunzhi/fluent-zones/blob/main/README.md"),
            ("\uE7BA", "问题反馈", "GitHub Issues", "https://github.com/xuzhunzhi/fluent-zones/issues"),
            ("\uE73E", "MIT License", "自由使用与修改", "https://github.com/xuzhunzhi/fluent-zones/blob/main/LICENSE"),
        };

        for (var i = 0; i < links.Length; i++)
        {
            var tile = CreateAboutTile(links[i].Glyph, links[i].Title, links[i].Subtitle, links[i].Url);
            Grid.SetColumn(tile, i % 2);
            Grid.SetRow(tile, i / 2);
            if (i == links.Length - 1)
            {
                Grid.SetColumnSpan(tile, 2);
            }

            AboutLinksHost.Children.Add(tile);
        }
    }

    private Button CreateAboutTile(string glyph, string title, string subtitle, string url)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = 18,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["AccentFontIconStyle"],
        };
        row.Children.Add(icon);

        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = Loc.T(title),
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        text.Children.Add(new TextBlock
        {
            Text = Loc.T(subtitle),
            Style = (Style)Application.Current.Resources["SecondaryCaptionTextBlockStyle"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        var chevron = new FontIcon
        {
            Glyph = "\uE76C",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["TertiaryFontIconStyle"],
        };
        Grid.SetColumn(chevron, 2);
        row.Children.Add(chevron);

        var button = new Button
        {
            Content = row,
            Style = (Style)Application.Current.Resources["AboutTileButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(button, $"{Loc.T(title)} - {Loc.T(subtitle)}");
        ToolTipService.SetToolTip(button, url);

        button.Click += async (_, _) =>
        {
            try
            {
                await Windows.System.Launcher.LaunchUriAsync(new Uri(url));
            }
            catch
            {
                // 打不开浏览器就忽略
            }
        };

        return button;
    }

    private void UpdateAboutHeroLayout(double width)
    {
        var narrow = width > 0 && width < 620;
        AboutHeroArt.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        AboutHeroArtColumn.Width = narrow ? new GridLength(0) : new GridLength(220);
    }

    private void CopySettingsPath_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(SettingsStore.FilePath);
            Clipboard.SetContent(package);
            UpdateStatus("设置路径已复制", StatusLevel.Success);
        }
        catch (Exception ex)
        {
            UpdateStatus("复制失败：" + ex.Message, StatusLevel.Error);
        }
    }

    private static void UpdateToggleText(TextBlock label, ToggleSwitch toggle)
    {        label.Text = toggle.IsOn ? Loc.T("开") : Loc.T("关");
    }

    // ---------------- 设置页动作 ----------------

    private void OpenSettingsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(SettingsStore.FolderPath);
            Process.Start(new ProcessStartInfo(SettingsStore.FolderPath)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            UpdateStatus(Loc.T("打开设置文件夹失败：") + ex.Message, StatusLevel.Error);
        }
    }

    private async void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_prompting)
        {
            return;
        }

        _prompting = true;
        try
        {
            CancelCapture(silent: true);
            BringWindowToFront();

            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = Loc.T("重置所有设置"),
                Content =
                    Loc.T("将清除所有偏好、窗口白名单、窗口规则和热键，然后重新启动 Fluent Zones。\n\n") +
                    Loc.T("已经排列好的窗口不会移动。"),
                PrimaryButtonText = Loc.T("重置并重启"),
                CloseButtonText = Loc.T("取消"),
                DefaultButton = ContentDialogButton.Close,
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            try
            {
                StartupRegistration.SetEnabled(false);
            }
            catch
            {
                // 注册表项删不掉也继续重置设置
            }

            SettingsStore.Delete();
            RestartApplication();
        }
        finally
        {
            _prompting = false;
        }
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(
                new Uri("https://github.com/xuzhunzhi/fluent-zones/releases/latest"));
        }
        catch (Exception ex)
        {
            UpdateStatus(Loc.T("打开版本页面失败：") + ex.Message, StatusLevel.Error);
        }
    }

    /// <summary>重启自己：先释放单实例锁，否则新进程会被判成第二个实例直接退出。</summary>
    private void RestartApplication()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                UpdateStatus(Loc.T("找不到程序路径，无法重启"), StatusLevel.Error);
                return;
            }

            SingleInstance.Release();
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            ExitApplication();
        }
        catch (Exception ex)
        {
            UpdateStatus(Loc.T("重启失败：") + ex.Message, StatusLevel.Error);
        }
    }

    /// <summary>展开「启动」卡片时，内容淡入并从上方滑入；卡片之间的位移由 RepositionThemeTransition 补。</summary>
    private void AnimateStartupContent()
    {
        if (StartupContent.RenderTransform is not TranslateTransform slide)
        {
            return;
        }

        StartupContent.Opacity = 0;
        slide.Y = 12;

        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(fade, StartupContent);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var move = new DoubleAnimation
        {
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(move, slide);
        Storyboard.SetTargetProperty(move, "Y");

        storyboard.Children.Add(fade);
        storyboard.Children.Add(move);
        storyboard.Begin();
    }

    // ---------------- 热键表 ----------------

    private void BuildHotkeyRows()
    {
        HotkeyRowsHost.Children.Clear();
        _rows.Clear();

        var first = true;
        foreach (var setting in _settings.Hotkeys)
        {
            if (!HotkeyAction.TryParse(setting.Action, out var action))
            {
                continue;
            }

            if (!first)
            {
                HotkeyRowsHost.Children.Add(new Rectangle
                {
                    Style = (Style)Application.Current.Resources["HotkeyDividerStyle"],
                });
            }

            first = false;

            var row = new Grid
            {
                Padding = new Thickness(0, 8, 0, 8),
                ColumnSpacing = 12,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            label.Children.Add(new TextBlock { Text = action.DisplayName });
            var hint = new TextBlock
            {
                Text = Loc.T("未注册"),
                Style = (Style)Application.Current.Resources["SecondaryCaptionTextBlockStyle"],
            };
            label.Children.Add(hint);

            row.Children.Add(label);

            var (keycap, keycapText) = CreateKeycap(setting.Combo);
            Grid.SetColumn(keycap, 1);
            row.Children.Add(keycap);

            var toggle = new ToggleSwitch
            {
                IsOn = setting.Enabled,
                OnContent = string.Empty,
                OffContent = string.Empty,
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(toggle, 2);
            row.Children.Add(toggle);

            var editButton = new Button
            {
                Content = Loc.T("修改"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(editButton, 3);
            row.Children.Add(editButton);

            HotkeyRowsHost.Children.Add(row);

            var hotkeyRow = new HotkeyRow(setting, action.DisplayName, keycapText, hint, toggle, editButton);
            _rows[setting.Action] = hotkeyRow;
            _keycapTexts[setting.Action] = keycapText;

            toggle.Toggled += (_, _) => OnHotkeyEnabledChanged(hotkeyRow, toggle.IsOn);
            editButton.Click += (_, _) => BeginCapture(setting.Action);
        }
    }

    private void RegisterAllHotkeys()
    {
        foreach (var row in _rows.Values)
        {
            if (!row.Setting.Enabled)
            {
                SetHint(row, Loc.T("已禁用"), false);
                continue;
            }

            if (TryRegisterSetting(row.Setting, out var error) ||
                TryRotationFallback(row, out error))
            {
                SetHint(row, Loc.T("生效中"), false);
            }
            else
            {
                SetHint(row, Loc.T("注册失败：") + (error ?? Loc.T("未知原因")), true);
            }
        }

        // Ctrl+Alt+Tab 常被系统占用：正向失败但反向成功时，在热键页说明可用的回退键。
        if (!_layoutHotkeyIds.ContainsKey("RotateQueue") &&
            _layoutHotkeyIds.ContainsKey("RotateQueueBackward") &&
            _rows.TryGetValue("RotateQueueBackward", out var rotateRow))
        {
            SetHint(
                rotateRow,
                Loc.T("生效中（Ctrl+Alt+Tab 已被占用，可改用此键）"),
                false);
        }
    }

    /// <summary>语言切换后重建热键行时，按现有注册状态恢复提示文字（不重复注册热键）。</summary>
    private void RefreshHotkeyHints()
    {
        foreach (var row in _rows.Values)
        {
            if (!row.Setting.Enabled)
            {
                SetHint(row, Loc.T("已禁用"), false);
            }
            else if (_layoutHotkeyIds.ContainsKey(row.Setting.Action))
            {
                SetHint(row, Loc.T("生效中"), false);
            }
            else
            {
                SetHint(row, _hotkeysAvailable ? Loc.T("未注册") : Loc.T("热键服务不可用"), !_hotkeysAvailable);
            }
        }
    }

    /// <summary>
    /// 队列轮换的主热键（Ctrl+Alt+Tab / Ctrl+Alt+Shift+Tab）常被系统占用：
    /// 注册失败时自动换用 PageUp / PageDown，并写回设置，避免功能完全不可用。
    /// </summary>
    private bool TryRotationFallback(HotkeyRow row, out string? error)
    {
        error = null;
        if (!HotkeyAction.TryParse(row.Setting.Action, out var action) || !action.IsRotate)
        {
            return false;
        }

        var combo = action.IsRotateBackward ? "Ctrl+Alt+PageUp" : "Ctrl+Alt+PageDown";
        if (string.Equals(row.Setting.Combo, combo, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        row.Setting.Combo = combo;
        if (!TryRegisterSetting(row.Setting, out error))
        {
            return false;
        }

        row.ComboText.Text = combo;
        UpdateKeycap(row.Setting.Action);
        SettingsStore.Save(_settings);
        return true;
    }

    private bool TryRegisterSetting(HotkeySetting setting, out string? error)
    {
        error = null;

        if (!HotkeyAction.TryParse(setting.Action, out var action))
        {
            error = Loc.T("动作无效");
            return false;
        }

        if (!HotkeyParser.TryParse(setting.Combo, out var combo, out var parseError))
        {
            error = parseError ?? Loc.T("热键格式不正确");
            return false;
        }

        var id = _nextHotkeyId++;
        if (!_hotkeys.TryRegister(id, combo, action, out error))
        {
            error ??= Loc.T("注册失败");
            return false;
        }

        _layoutHotkeyIds[setting.Action] = id;

        // 自动附加 Shift 变体：作用于所有显示器（队列轮换是反向热键，不加）
        if (!action.IsRestore &&
            !action.IsRotate &&
            action.Scope == LayoutScope.CursorMonitor &&
            (combo.Modifiers & HotkeyCombo.ModShift) == 0)
        {
            var shiftId = _nextHotkeyId++;
            var shiftCombo = new HotkeyCombo(combo.Modifiers | HotkeyCombo.ModShift, combo.VirtualKey);
            var shiftAction = new HotkeyAction(false, action.Kind, LayoutScope.AllMonitors);
            if (_hotkeys.TryRegister(shiftId, shiftCombo, shiftAction, out _))
            {
                _allMonitorHotkeyIds[setting.Action] = shiftId;
            }
        }

        return true;
    }

    private void UnregisterSetting(string action)
    {
        if (_layoutHotkeyIds.Remove(action, out var id))
        {
            _hotkeys.Unregister(id);
        }

        if (_allMonitorHotkeyIds.Remove(action, out var shiftId))
        {
            _hotkeys.Unregister(shiftId);
        }
    }

    private void OnHotkeyEnabledChanged(HotkeyRow row, bool enabled)
    {
        if (_initializing || _syncingToggle)
        {
            return;
        }

        row.Setting.Enabled = enabled;

        if (!_hotkeysAvailable)
        {
            row.Setting.Enabled = false;
            _syncingToggle = true;
            row.Toggle.IsOn = false;
            _syncingToggle = false;
            SetHint(row, Loc.T("热键服务不可用"), true);
            return;
        }

        if (enabled)
        {
            if (!TryRegisterSetting(row.Setting, out var error))
            {
                row.Setting.Enabled = false;
                _syncingToggle = true;
                row.Toggle.IsOn = false;
                _syncingToggle = false;
                SetHint(row, Loc.T("注册失败：") + error, true);
                UpdateStatus(Loc.F($"「{row.Description}」启用失败：{error}"), StatusLevel.Error);
                SettingsStore.Save(_settings);
                return;
            }

            SetHint(row, Loc.T("生效中"), false);
            UpdateStatus(Loc.F($"「{row.Description}」已启用：{row.Setting.Combo}"), StatusLevel.Success);
        }
        else
        {
            UnregisterSetting(row.Setting.Action);
            SetHint(row, Loc.T("已禁用"), false);
            UpdateStatus(Loc.F($"「{row.Description}」热键已禁用"), StatusLevel.Info);
        }

        SettingsStore.Save(_settings);
    }

    private void BeginCapture(string action)
    {
        if (!_rows.TryGetValue(action, out var row))
        {
            return;
        }

        if (_editingAction != null)
        {
            CancelCapture(silent: true);
        }

        _editingAction = action;
        row.EditButton.Content = Loc.T("按键…");
        row.EditButton.Focus(FocusState.Programmatic);
        UpdateStatus(Loc.F($"正在设置「{row.Description}」：请按下新的组合键，Esc 取消"), StatusLevel.Info);
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_editingAction == null)
        {
            return;
        }

        var virtualKey = (uint)e.Key;
        e.Handled = true;

        if (virtualKey == 0x1B) // Esc
        {
            CancelCapture();
            return;
        }

        if (HotkeyCombo.IsModifierKey(virtualKey))
        {
            return;
        }

        var combo = HotkeyCombo.FromParts(
            IsDown(VirtualKey.Control),
            IsDown(VirtualKey.Menu),
            IsDown(VirtualKey.Shift),
            IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows),
            virtualKey);

        if (!combo.IsValid)
        {
            UpdateStatus(Loc.T("热键必须包含 Ctrl、Alt 或 Win 之一"), StatusLevel.Warn);
            return;
        }

        ApplyCapturedCombo(combo);
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void ApplyCapturedCombo(HotkeyCombo combo)
    {
        var action = _editingAction;
        if (action == null || !_rows.TryGetValue(action, out var row))
        {
            return;
        }

        _editingAction = null;
        row.EditButton.Content = Loc.T("修改");

        var oldCombo = row.Setting.Combo;
        var enabled = row.Setting.Enabled;
        UnregisterSetting(action);
        row.Setting.Combo = combo.ToDisplayString();

        if (!enabled)
        {
            row.ComboText.Text = row.Setting.Combo;
            UpdateKeycap(action);
            SettingsStore.Save(_settings);
            SetHint(row, Loc.T("已禁用"), false);
            UpdateStatus(Loc.F($"热键改为 {row.Setting.Combo}（该动作当前为禁用状态）"), StatusLevel.Info);
            return;
        }

        if (!TryRegisterSetting(row.Setting, out var error))
        {
            row.Setting.Combo = oldCombo;
            TryRegisterSetting(row.Setting, out _);
            SetHint(row, Loc.T("注册失败：") + error, true);
            UpdateStatus(Loc.F($"热键无效：{error}"), StatusLevel.Error);
            return;
        }

        row.ComboText.Text = row.Setting.Combo;
        UpdateKeycap(action);
        SetHint(row, Loc.T("生效中"), false);
        SettingsStore.Save(_settings);
        UpdateStatus(Loc.F($"「{row.Description}」热键已改为 {row.Setting.Combo}"), StatusLevel.Success);
    }

    private void CancelCapture(bool silent = false)
    {
        if (_editingAction == null)
        {
            return;
        }

        if (_rows.TryGetValue(_editingAction, out var row))
        {
            row.EditButton.Content = Loc.T("修改");
        }

        _editingAction = null;
        if (!silent)
        {
            UpdateStatus(Loc.T("已取消热键修改"), StatusLevel.Info);
        }
    }

    // ---------------- 执行 ----------------

    private enum FitChoice
    {
        Minimize,
        Cascade,
        Cancel,
    }

    private async void ApplyLayout(LayoutKind kind) =>
        await ApplyLayoutAsync(kind, CurrentOptions().Scope);

    private async Task ApplyLayoutAsync(
        LayoutKind kind,
        LayoutScope scope,
        IntPtr forcedMain = default,
        bool allowMainSwap = true,
        int minimizeOldest = 0)
    {
        // 分区能力开启时：选布局 = 按该布局进入工作区（层叠没有可拖的分隔线，仍按一次性排）
        if (kind != LayoutKind.Cascade && (ZoneToggle.IsOn || _zones.IsActive))
        {
            // 分区模式只作用于鼠标所在显示器：Shift/AllMonitors 在 Zone 路径等价于当前屏
            await EnterZonesAsync(kind);
            return;
        }

        if (_zones.IsActive)
        {
            _zones.Exit();
        }

        try
        {
            var options = new LayoutOptions(
                (int)Math.Round(GapSlider.Value), scope, _settings.GridLimit, _settings.ColumnsLimit);
            var result = _layouts.Apply(
                kind, options, minimizeOldest: minimizeOldest,
                mainSlot: forcedMain, allowMainSwap: allowMainSwap);

            // 自然主窗排不下、但换主窗能排下：必须先问用户，不能静默换
            if (result.NeedsConfirmMain && result.SuggestedMain is { } swapMain)
            {
                if (await AskMainSwapAsync(swapMain))
                {
                    await ApplyLayoutAsync(
                        kind, scope, swapMain.Handle, allowMainSwap: false, minimizeOldest);
                }
                else
                {
                    // 不同意换主窗：回到“放不下”的兜底流程（少排 / 最小化 / 提示），且不再问换主窗
                    await ApplyLayoutAsync(
                        kind, scope, forcedMain, allowMainSwap: false, minimizeOldest);
                }

                return;
            }

            if (result.NeedsChoice)
            {
                var victims = result.SuggestedMinimize?.Count ?? 0;
                var choice = await AskFitAsync(kind, victims);

                switch (choice)
                {
                    case FitChoice.Minimize:
                        await ApplyLayoutAsync(
                            kind, scope, forcedMain, allowMainSwap, victims);
                        return;
                    case FitChoice.Cascade:
                        result = _layouts.Apply(LayoutKind.Cascade, options);
                        break;
                    default:
                        UpdateStatus(Loc.T("已取消排列"), StatusLevel.Info);
                        return;
                }
            }

            ShowResult(result);
            if (result.Success)
            {
                HighlightCard(result.Kind ?? kind);

                if (ZoneToggle.IsOn && kind == LayoutKind.Cascade)
                {
                    UpdateStatus(result.Message + Loc.T("（层叠没有可拖的分隔线，按一次性排列）"), StatusLevel.Success);
                }

                // 有些应用会在收到尺寸变化后自己微调窗口，过一会儿再扶正一次
                await Task.Delay(600);
                var fixedCount = _layouts.RealignDrifted();
                if (fixedCount > 0)
                {
                    UpdateStatus(
                        result.Message + Loc.F($"（已扶正 {fixedCount} 个自行偏移的窗口）"),
                        StatusLevel.Success);
                }
            }

            var blocked = result.Unmovable?.Where(w => w.CannotMove).ToList();
            if (blocked is { Count: > 0 } && !_elevationPrompted)
            {
                _elevationPrompted = true;
                await AskElevateAsync(kind, blocked);
            }
        }
        catch (Exception ex)
        {
            UpdateStatus(Loc.T("排列失败：") + ex.Message, StatusLevel.Error);
        }
    }

    private async Task<FitChoice> AskFitAsync(LayoutKind kind, int victims)
    {
        if (_prompting)
        {
            return FitChoice.Cancel;
        }

        _prompting = true;

        try
        {
            BringWindowToFront();

            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = Loc.T("这个布局放不下"),
                Content =
                    Loc.F($"有窗口声明的最小尺寸太大，装不进「{LayoutNames.Display(kind)}」。\n\n") +
                    Loc.F($"可以把最久未使用（Z 序最底层）的 {victims} 个窗口最小化，再排列剩下的窗口。"),
                PrimaryButtonText = Loc.F($"最小化 {victims} 个并排列"),
                SecondaryButtonText = Loc.T("改用层叠"),
                CloseButtonText = Loc.T("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };

            var result = await dialog.ShowAsync();
            return result switch
            {
                ContentDialogResult.Primary => FitChoice.Minimize,
                ContentDialogResult.Secondary => FitChoice.Cascade,
                _ => FitChoice.Cancel,
            };
        }
        finally
        {
            _prompting = false;
        }
    }

    /// <summary>
    /// 网格只有把某个窗口换到主窗才排得下：必须先得到用户许可。
    /// 一次性布局和分区工作区共用这个对话框。
    /// </summary>
    private async Task<bool> AskMainSwapAsync(WindowInfo window)
    {
        if (_prompting)
        {
            UpdateStatus(Loc.T("正在处理另一个对话框，请稍后再试"), StatusLevel.Warn);
            return false;
        }

        _prompting = true;

        try
        {
            CancelCapture(silent: true);
            BringWindowToFront();

            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = Loc.T("网格排不下，需要换主窗"),
                Content =
                    Loc.F($"需要把「{window.Title}」换到主窗才能排下，是否允许？\n\n") +
                    Loc.T("不允许的话会保持自然主窗，按“放不下”处理。"),
                PrimaryButtonText = Loc.T("允许换主窗"),
                CloseButtonText = Loc.T("不允许"),
                DefaultButton = ContentDialogButton.Primary,
            };

            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            _prompting = false;
        }
    }

    private async Task<bool> AskSwapAsync(
        WindowInfo source, WindowInfo target, ZoneSwapResult result)
    {
        var needsAdjust = result.Outcome is
            ZoneSwapOutcome.NeedsDividerAdjustment or ZoneSwapOutcome.Reordered;
        var reordered = result.Outcome == ZoneSwapOutcome.Reordered;

        // 偏好关闭 = 需要调分界线/重排时直接执行；Impossible 仍提示一次（左按钮置灰）。
        if (needsAdjust && !_settings.ConfirmSwapOnFit)
        {
            return true;
        }

        if (_prompting)
        {
            UpdateStatus(Loc.T("正在处理另一个对话框，请稍后再试"), StatusLevel.Warn);
            return false;
        }

        _prompting = true;

        try
        {
            CancelCapture(silent: true);
            BringWindowToFront();

            var message = reordered
                ? Loc.F($"「{source.Title}」和「{target.Title}」交换后，原窗口塞不进槽位，需要重排其它窗口才能放下。\n\n") +
                  Loc.T("会保持当前布局，只调整其它窗口的槽位；是否继续？")
                : needsAdjust
                    ? Loc.F($"「{source.Title}」和「{target.Title}」交换后需要调整分界线才能放下。\n\n") +
                      Loc.T("会调整相关分界线以放下最小尺寸；是否继续？")
                    : Loc.F($"「{source.Title}」和「{target.Title}」交换后即使只调整相关分界线也放不下。\n\n") +
                      Loc.T("主窗保持原位，已取消这次交换。");

            var noPrompt = new CheckBox
            {
                Content = Loc.T("不再提示"),
                IsChecked = false,
                Visibility = needsAdjust ? Visibility.Visible : Visibility.Collapsed,
            };

            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(noPrompt);

            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = Loc.T("交换窗口"),
                Content = content,
                PrimaryButtonText = Loc.T(reordered ? "重排并交换" : "调整并交换"),
                CloseButtonText = Loc.T("取消"),
                DefaultButton = needsAdjust
                    ? ContentDialogButton.Primary
                    : ContentDialogButton.Close,
                IsPrimaryButtonEnabled = needsAdjust,
            };

            var choice = await dialog.ShowAsync();
            if (choice != ContentDialogResult.Primary)
            {
                return false;
            }

            if (needsAdjust && noPrompt.IsChecked == true)
            {
                _settings.ConfirmSwapOnFit = false;
                SettingsStore.Save(_settings);
                SwapConfirmToggle.IsOn = false;
                UpdateToggleText(SwapConfirmStateText, SwapConfirmToggle);
            }

            return true;
        }
        finally
        {
            _prompting = false;
        }
    }

    private async Task<bool> AskWhitelistAsync(IReadOnlyList<WindowInfo> windows)
    {
        if (_settings.ZoneWhitelistAction == ZoneWhitelistAction.Minimize)
        {
            foreach (var window in windows)
            {
                WindowOps.Minimize(window.Handle);
            }

            return true;
        }

        if (_settings.ZoneWhitelistAction == ZoneWhitelistAction.Topmost)
        {
            _zones.PrepareWhitelistTopmost(windows);
            return true;
        }

        if (_prompting)
        {
            UpdateStatus(Loc.T("正在处理另一个对话框，请稍后再试"), StatusLevel.Warn);
            return false;
        }

        _prompting = true;

        try
        {
            CancelCapture(silent: true);
            BringWindowToFront();

            var names = string.Join("、", windows.Take(5).Select(w => w.Title));
            if (windows.Count > 5)
            {
                names += Loc.F($" 等 {windows.Count} 个");
            }

            var noPrompt = new CheckBox
            {
                Content = Loc.T("不再提示"),
                IsChecked = false,
            };

            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = Loc.F($"当前显示器上有白名单窗口：{names}。\n\n") +
                       Loc.T("它们不会进入分区，也不参与重排。请选择处理方式："),
                TextWrapping = TextWrapping.Wrap,
            });
            content.Children.Add(noPrompt);

            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = Loc.T("白名单窗口"),
                Content = content,
                PrimaryButtonText = Loc.T("最小化它们"),
                SecondaryButtonText = Loc.T("置顶，自己处理"),
                CloseButtonText = Loc.T("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };

            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.Primary)
            {
                if (noPrompt.IsChecked == true)
                {
                    _settings.ZoneWhitelistAction = ZoneWhitelistAction.Minimize;
                    SettingsStore.Save(_settings);
                    SyncWhitelistActionCombo();
                }

                foreach (var window in windows)
                {
                    WindowOps.Minimize(window.Handle);
                }

                return true;
            }

            if (choice == ContentDialogResult.Secondary)
            {
                if (noPrompt.IsChecked == true)
                {
                    _settings.ZoneWhitelistAction = ZoneWhitelistAction.Topmost;
                    SettingsStore.Save(_settings);
                    SyncWhitelistActionCombo();
                }

                _zones.PrepareWhitelistTopmost(windows);
                return true;
            }

            return false;
        }
        finally
        {
            _prompting = false;
        }
    }

    private async Task<ZoneWhitelistDecision> AskUnresizableAsync(WindowInfo window)
    {
        if (_settings.UnresizableWindowAction == UnresizableWindowAction.AddToWhitelist)
        {
            AddWhitelistRule(window);
            _entryWhitelistNotice = Loc.F($"；已加入白名单：{window.Title}");
            return ZoneWhitelistDecision.AddToWhitelist;
        }

        if (_settings.UnresizableWindowAction == UnresizableWindowAction.Skip)
        {
            return ZoneWhitelistDecision.Skip;
        }

        if (_prompting)
        {
            return ZoneWhitelistDecision.Skip;
        }

        _prompting = true;
        try
        {
            CancelCapture(silent: true);
            BringWindowToFront();

            var noPrompt = new CheckBox
            {
                Content = Loc.T("不再提示"),
                IsChecked = false,
            };

            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = window.IsLayered
                    ? Loc.F($"「{window.Title}」是分层窗口（WS_EX_LAYERED），改大小后内容会透明、点击会失效，无法放进工作区。\n\n") +
                      Loc.T("要把它加入工作区白名单（以后不参与分区）吗？")
                    : Loc.F($"「{window.Title}」不能缩放（最小/最大尺寸相同），无法放进工作区。\n\n") +
                      Loc.T("要把它加入工作区白名单（以后不参与分区）吗？"),
                TextWrapping = TextWrapping.Wrap,
            });
            content.Children.Add(noPrompt);

            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = window.IsLayered ? Loc.T("分层窗口") : Loc.T("固定大小窗口"),
                Content = content,
                PrimaryButtonText = Loc.T("加入白名单"),
                SecondaryButtonText = Loc.T("这次先跳过"),
                DefaultButton = ContentDialogButton.Primary,
            };

            var choice = await dialog.ShowAsync();
            var decision = choice == ContentDialogResult.Primary
                ? ZoneWhitelistDecision.AddToWhitelist
                : ZoneWhitelistDecision.Skip;

            if (noPrompt.IsChecked == true)
            {
                _settings.UnresizableWindowAction = decision == ZoneWhitelistDecision.AddToWhitelist
                    ? UnresizableWindowAction.AddToWhitelist
                    : UnresizableWindowAction.Skip;
                SettingsStore.Save(_settings);
                SyncFixedWhitelistActionCombo();
            }

            if (decision == ZoneWhitelistDecision.AddToWhitelist)
            {
                AddWhitelistRule(window);
                _entryWhitelistNotice = Loc.F($"；已加入白名单：{window.Title}");
            }

            return decision;
        }
        finally
        {
            _prompting = false;
        }
    }

    private void AddWhitelistRule(WindowInfo window) =>
        AddWhitelistRule(ZoneWhitelist.ProcessRule(window), window.Title);

    private void AddWhitelistRule(string rule, string display)
    {
        if (string.IsNullOrWhiteSpace(rule))
        {
            UpdateStatus(Loc.T("无法生成白名单规则"), StatusLevel.Warn);
            return;
        }

        if (!_settings.ZoneWhitelist.Any(r =>
                r.Equals(rule, StringComparison.OrdinalIgnoreCase)))
        {
            _settings.ZoneWhitelist.Add(rule);
            SettingsStore.Save(_settings);
            RebuildWhitelistRows();
        }

        UpdateStatus(Loc.F($"已加入白名单：{display}"), StatusLevel.Success);
    }

    private void OnSwapCompleted(
        WindowInfo source, WindowInfo target, ZoneSwapOutcome outcome)
    {
        var suffix = outcome switch
        {
            ZoneSwapOutcome.NeedsDividerAdjustment => Loc.T("，已调整分界线"),
            ZoneSwapOutcome.Reordered => Loc.T("，已重排其它槽位"),
            _ => string.Empty,
        };
        UpdateStatus(Loc.F($"已交换「{source.Title}」和「{target.Title}」{suffix}"), StatusLevel.Success);
    }

    private void BringWindowToFront()
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State == OverlappedPresenterState.Minimized)
            {
                presenter.Restore();
            }

            Activate();
        }
        catch
        {
            // 提不到前台也不影响弹窗
        }
    }

    private async Task AskElevateAsync(LayoutKind kind, IReadOnlyList<WindowInfo> blocked)
    {
        if (_prompting)
        {
            return;
        }

        _prompting = true;

        try
        {
            BringWindowToFront();

            var names = string.Join("、", blocked.Select(w => w.Title).Take(4));
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = Loc.T("有窗口动不了"),
                Content =
                    Loc.F($"{names} 以管理员权限运行，本工具权限不足，系统（UIPI）不允许移动它们的窗口。\n\n") +
                    Loc.T("要以管理员身份重启本工具吗？重启后会自动重试这次排列。"),
                PrimaryButtonText = Loc.T("以管理员身份重启"),
                CloseButtonText = Loc.T("先不用"),
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                RestartElevated(kind);
            }
        }
        finally
        {
            _prompting = false;
        }
    }

    private void RestartElevated(LayoutKind kind)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                UpdateStatus(Loc.T("找不到程序路径，无法以管理员身份重启"), StatusLevel.Error);
                return;
            }

            Process.Start(new ProcessStartInfo(exe, $"--apply {kind}")
            {
                UseShellExecute = true,
                Verb = "runas",
            });

            Close();
        }
        catch (Exception ex)
        {
            UpdateStatus(Loc.T("以管理员身份重启失败：") + ex.Message, StatusLevel.Error);
        }
    }

    /// <summary>带 --apply 参数启动时，加载完自动排一次。</summary>
    public void ApplyOnStartup(LayoutKind kind)
    {
        RootGrid.Loaded += async (_, _) => await ApplyLayoutAsync(kind, CurrentOptions().Scope);
    }

    private void RestoreLayout()
    {
        if (_zones.IsActive)
        {
            _zones.Exit();
        }

        try
        {
            ShowResult(_layouts.Restore());
        }
        catch (Exception ex)
        {
            UpdateStatus(Loc.T("还原失败：") + ex.Message, StatusLevel.Error);
        }
    }

    // ---------------- 分区模式 ----------------

    private void ZoneToggle_Toggled(object sender, RoutedEventArgs e)
    {
        UpdateToggleText(ZoneStateText, ZoneToggle);

        if (_syncingZoneToggle)
        {
            return;
        }

        _settings.ZoneModeEnabled = ZoneToggle.IsOn;
        SettingsStore.Save(_settings);

        // 开关只表示「开启分区能力」：打开时不动窗口，等你选一个布局再进工作区
        if (ZoneToggle.IsOn)
        {
            if (!_zones.IsActive)
            {
                UpdateStatus(Loc.T("分区模式已开启：选一个布局（卡片或 Ctrl+Alt+1..5）进入工作区"), StatusLevel.Info);
            }

            return;
        }

        if (_zones.IsActive)
        {
            _zones.Exit();
            UpdateStatus(Loc.T("分区模式已关闭，窗口保持当前布局；Ctrl+Alt+0 可还原"), StatusLevel.Info);
        }
        else
        {
            UpdateStatus(Loc.T("分区模式已关闭"), StatusLevel.Info);
        }
    }

    private void SwapConfirmToggle_Toggled(object sender, RoutedEventArgs e)
    {
        UpdateToggleText(SwapConfirmStateText, SwapConfirmToggle);
        if (_initializing)
        {
            return;
        }

        _settings.ConfirmSwapOnFit = SwapConfirmToggle.IsOn;
        SettingsStore.Save(_settings);
    }

    private void CloseActionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _syncingCloseAction)
        {
            return;
        }

        _settings.CloseAction = CloseActionCombo.SelectedIndex switch
        {
            1 => CloseAction.MinimizeToTray,
            2 => CloseAction.Exit,
            _ => CloseAction.Ask,
        };
        SettingsStore.Save(_settings);
    }

    private void WhitelistActionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _syncingWhitelistAction)
        {
            return;
        }

        _settings.ZoneWhitelistAction = WhitelistActionCombo.SelectedIndex switch
        {
            1 => ZoneWhitelistAction.Minimize,
            2 => ZoneWhitelistAction.Topmost,
            _ => ZoneWhitelistAction.Ask,
        };
        SettingsStore.Save(_settings);
    }

    private void FixedWhitelistActionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _syncingFixedAction)
        {
            return;
        }

        _settings.UnresizableWindowAction = FixedWhitelistActionCombo.SelectedIndex switch
        {
            1 => UnresizableWindowAction.AddToWhitelist,
            2 => UnresizableWindowAction.Skip,
            _ => UnresizableWindowAction.Ask,
        };
        SettingsStore.Save(_settings);
    }

    private void SyncFixedWhitelistActionCombo()
    {
        _syncingFixedAction = true;
        FixedWhitelistActionCombo.SelectedIndex = _settings.UnresizableWindowAction switch
        {
            UnresizableWindowAction.AddToWhitelist => 1,
            UnresizableWindowAction.Skip => 2,
            _ => 0,
        };
        _syncingFixedAction = false;
    }

    private void SyncWhitelistActionCombo()
    {
        _syncingWhitelistAction = true;
        WhitelistActionCombo.SelectedIndex = _settings.ZoneWhitelistAction switch
        {
            ZoneWhitelistAction.Minimize => 1,
            ZoneWhitelistAction.Topmost => 2,
            _ => 0,
        };
        _syncingWhitelistAction = false;
    }

    private void RebuildWhitelistRows()
    {
        WhitelistRowsHost.Children.Clear();
        if (_settings.ZoneWhitelist.Count == 0)
        {
            WhitelistRowsHost.Children.Add(new TextBlock
            {
                Text = Loc.T("还没有白名单规则"),
                Style = (Style)Application.Current.Resources["SecondaryCaptionTextBlockStyle"],
            });
            return;
        }

        foreach (var rule in _settings.ZoneWhitelist.ToList())
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new TextBlock
            {
                Text = rule,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            var remove = new Button
            {
                Content = Loc.T("删除"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            remove.Click += (_, _) =>
            {
                _settings.ZoneWhitelist.Remove(rule);
                SettingsStore.Save(_settings);
                RebuildWhitelistRows();
            };

            Grid.SetColumn(remove, 1);
            row.Children.Add(text);
            row.Children.Add(remove);
            WhitelistRowsHost.Children.Add(row);
        }
    }

    private void UpdateWindowWhitelistSummary()
    {
        WindowWhitelistSummary.Text = _settings.WindowRules.Count == 0
            ? Loc.T("还没有窗口白名单规则")
            : Loc.F($"已保存 {_settings.WindowRules.Count} 条窗口白名单规则");
    }

    private void OpenWindowWhitelistButton_Click(object sender, RoutedEventArgs e)
    {
        if (_whitelistWindow != null)
        {
            _whitelistWindow.Activate();
            return;
        }

        var window = new Window { Title = Loc.T("窗口白名单") };
        var page = new WindowWhitelistPage(
            _settings,
            () =>
            {
                UpdateWindowWhitelistSummary();
                _zones.Refresh();
            },
            topmost => WindowOps.SetTopmost(
                WinRT.Interop.WindowNative.GetWindowHandle(window), topmost));
        window.Content = page;
        window.SystemBackdrop = CreateBackdrop();
        if (window.Content is FrameworkElement content)
        {
            content.RequestedTheme = _settings.Theme switch
            {
                AppTheme.Light => ElementTheme.Light,
                AppTheme.Dark => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
        }

        try
        {
            StyleTitleBar(window.AppWindow.TitleBar, IsDarkTheme(), fillBackground: true);
        }
        catch
        {
            // 标准标题栏不支持自定义颜色时忽略
        }

        window.AppWindow.Resize(new SizeInt32(1040, 680));
        window.Closed += (_, _) =>
        {
            _whitelistWindow = null;
            UpdateWindowWhitelistSummary();
        };
        window.Activate();
        _whitelistWindow = window;
    }

    private async void AddWhitelistButton_Click(object sender, RoutedEventArgs e)
    {
        var window = _layouts.GetForegroundZoneWindow();
        if (window == null)
        {
            UpdateStatus(Loc.T("当前前台窗口不在可加入白名单的窗口里"), StatusLevel.Warn);
            return;
        }

        if (_prompting)
        {
            return;
        }

        _prompting = true;
        try
        {
            CancelCapture(silent: true);
            BringWindowToFront();

            var processRule = ZoneWhitelist.ProcessRule(window);
            var titleRule = window.Title;
            var combo = new ComboBox
            {
                Header = Loc.T("匹配方式"),
                MinWidth = 360,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            combo.Items.Add(Loc.F($"按进程名：{processRule}"));
            if (!string.IsNullOrWhiteSpace(titleRule))
            {
                combo.Items.Add(Loc.F($"按窗口标题包含：{titleRule}"));
            }

            combo.SelectedIndex = 0;
            var content = new StackPanel { Spacing = 10, MinWidth = 360 };
            content.Children.Add(new TextBlock
            {
                Text = Loc.F($"前台窗口：{window.Title}"),
                TextWrapping = TextWrapping.Wrap,
            });
            content.Children.Add(combo);
            content.Children.Add(new TextBlock
            {
                Text = Loc.T("匹配不区分大小写；白名单窗口不会进入分区，也不会参与重排。"),
                Style = (Style)Application.Current.Resources["SecondaryCaptionTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap,
            });

            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = Loc.T("加入工作区白名单"),
                Content = content,
                PrimaryButtonText = Loc.T("添加"),
                CloseButtonText = Loc.T("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            var rule = combo.SelectedIndex == 0 ? processRule : titleRule;
            if (string.IsNullOrWhiteSpace(rule))
            {
                UpdateStatus(Loc.T("无法生成白名单规则"), StatusLevel.Warn);
                return;
            }

            AddWhitelistRule(rule, rule);
        }
        finally
        {
            _prompting = false;
        }
    }

    /// <summary>
    /// 热键 Ctrl+Alt+Z：只开关「分区模式」能力，不直接铺窗口；
    /// 进入工作区仍然靠选布局（卡片或 Ctrl+Alt+1..5）。
    /// </summary>
    private void ToggleZones()
    {
        if (ZoneToggle.IsOn)
        {
            SetZoneToggle(false);
            if (_zones.IsActive)
            {
                _zones.Exit();
                UpdateStatus(Loc.T("分区模式已关闭，窗口保持当前布局；Ctrl+Alt+0 可还原"), StatusLevel.Info);
            }
            else
            {
                UpdateStatus(Loc.T("分区模式已关闭"), StatusLevel.Info);
            }

            return;
        }

        SetZoneToggle(true);
        UpdateStatus(Loc.T("分区模式已开启：选一个布局（卡片或 Ctrl+Alt+1..5）进入工作区"), StatusLevel.Info);
    }

    /// <summary>
    /// 进入工作区；已经在工作区里就按新布局重建。
    /// <paramref name="kind"/> 为空时按窗口数量自动选（≤3 左右并排，否则网格）。
    /// 这里只做窗口筛选、首次快照和状态栏；切分树 / 边框 / 拖拽 / 窗口事件都在 <see cref="ZoneSession"/>。
    /// </summary>
    private async Task EnterZonesAsync(LayoutKind? kind = null)
    {
        try
        {
            _entryWhitelistNotice = null;

            // 分区工作区只作用于鼠标所在显示器：不按 Scope 取窗口，也不跨屏回落
            var all = _layouts.GetZoneWindows();
            var monitor = _layouts.GetCursorMonitor();
            var unmovable = all.Where(w => w.CannotMove && w.Monitor == monitor).ToList();

            if (!LayoutService.TryGetZoneWindows(all, monitor, out var windows))
            {
                UpdateStatus(
                    unmovable.Count > 0
                        ? Loc.F($"当前显示器上可移动窗口不足两个（有 {unmovable.Count} 个提权窗口无法操作）")
                        : Loc.F($"当前显示器上可移动窗口不足两个（{windows.Count} 个）"),
                    StatusLevel.Warn);
                return;
            }

            var effective = kind ?? (windows.Count <= 3 ? LayoutKind.Columns : LayoutKind.Grid);

            // 工作区所在显示器上的白名单窗口：进入前统一询问/处理，不参与槽位。
            var whitelisted = windows
                .Where(w => ZoneWhitelist.IsWhitelisted(w, _settings.ZoneWhitelist))
                .ToList();
            if (whitelisted.Count > 0 &&
                !await AskWhitelistAsync(whitelisted))
            {
                _zones.RestoreWhitelistTopmost();
                return;
            }

            if (whitelisted.Count > 0)
            {
                var skipped = whitelisted.Select(w => w.Handle).ToHashSet();
                windows = windows.Where(w => !skipped.Contains(w.Handle)).ToList();
                if (windows.Count < 2)
                {
                    _zones.RestoreWhitelistTopmost();
                    UpdateStatus(Loc.T("白名单之外可移动窗口不足两个，未进入工作区"), StatusLevel.Warn);
                    return;
                }

                effective = kind ?? (windows.Count <= 3 ? LayoutKind.Columns : LayoutKind.Grid);
            }

            // Core 会先校验最小尺寸 / 换主窗许可：失败时状态栏已经说明，不要在这里再显示“已进入”
            if (!await _zones.EnterAsync(effective, windows, monitor))
            {
                _zones.RestoreWhitelistTopmost();
                return;
            }

            SetZoneToggle(true);
            _zones.MarkInitialWhitelist(whitelisted);
            HighlightCard(effective);
            var blockedNote = unmovable.Count > 0
                ? Loc.F($"；无法移动：{string.Join("、", unmovable.Select(w => w.Title))}（管理员权限）")
                : string.Empty;
            UpdateStatus(
                Loc.F($"分区模式（{LayoutNames.Display(effective)}，鼠标所在显示器）：拖动分隔线同时调整两侧窗口") +
                Loc.F($"（{windows.Count} 个），Ctrl+Alt+0 还原并退出{blockedNote}{_entryWhitelistNotice}") +
                Loc.F($"；策略：{(_zones.IsFixedSlotMode ? Loc.F($"固定 {_zones.SlotCount} 格") : Loc.T("动态分配"))}"),
                StatusLevel.Info);
        }
        catch (Exception ex)
        {
            UpdateStatus(Loc.T("进入分区模式失败：") + ex.Message, StatusLevel.Error);
            _zones.Exit();
        }
    }

    /// <summary>程序改开关状态时不要再触发一次进入/退出。</summary>
    private void SetZoneToggle(bool on)
    {
        _syncingZoneToggle = true;
        ZoneToggle.IsOn = on;
        _syncingZoneToggle = false;
        UpdateToggleText(ZoneStateText, ZoneToggle);

        if (!_initializing && _settings.ZoneModeEnabled != on)
        {
            _settings.ZoneModeEnabled = on;
            SettingsStore.Save(_settings);
        }
    }

    /// <summary>
    /// 工作区里窗口的可用区域：四边留出画边框的边距（内缩量在 Core 的
    /// <see cref="ZoneWorkspace.InsetArea"/> 里，一次性布局用同一份）。
    /// </summary>
    private WindowRect ZoneArea(IntPtr monitor) => _layouts.GetMonitorArea(monitor);

    /// <summary>偏好为「每次询问」时，进入工作区前选本次槽位策略；取消返回 null。</summary>
    private async Task<ZoneSlotStrategy?> AskSlotStrategyAsync()
    {
        if (_prompting)
        {
            return ZoneSlotStrategy.Dynamic;
        }

        _prompting = true;
        try
        {
            CancelCapture(silent: true);
            BringWindowToFront();

            var combo = new ComboBox
            {
                MinWidth = 230,
                SelectedIndex = 0,
            };
            combo.Items.Add(Loc.T("动态分配（跟随窗口数）"));
            combo.Items.Add(Loc.T("固定 N 格（保持槽位数）"));

            var remember = new CheckBox
            {
                Content = Loc.T("记住这个选择"),
            };

            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(new TextBlock
            {
                Text = Loc.T("本次进入工作区如何分配槽位？"),
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(combo);
            panel.Children.Add(remember);

            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = Loc.T("选择槽位策略"),
                Content = panel,
                PrimaryButtonText = Loc.T("开始排布"),
                CloseButtonText = Loc.T("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return null;
            }

            var strategy = combo.SelectedIndex == 1
                ? ZoneSlotStrategy.Fixed
                : ZoneSlotStrategy.Dynamic;

            if (remember.IsChecked == true)
            {
                _settings.ZoneSlotStrategy = strategy;
                SettingsStore.Save(_settings);
                SlotStrategyCombo.SelectedIndex = strategy == ZoneSlotStrategy.Fixed ? 1 : 0;
            }

            return strategy;
        }
        finally
        {
            _prompting = false;
        }
    }

    private async Task<bool> AskZoneOverflowAsync(int victims, IReadOnlyList<WindowInfo> newcomers)
    {
        if (_prompting)
        {
            return false;
        }

        _prompting = true;

        try
        {
            CancelCapture(silent: true);
            BringWindowToFront();

            var newcomer = newcomers.FirstOrDefault()?.Title ?? Loc.T("新窗口");
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = Loc.T("工作区放不下新窗口"),
                Content =
                    Loc.F($"「{newcomer}」加入后，有窗口的最小尺寸超过了分到的格子。\n\n") +
                    Loc.F($"可以最小化最久未使用的 {victims} 个窗口腾出空间，或者让它先留在工作区外。"),
                PrimaryButtonText = Loc.F($"最小化 {victims} 个并加入"),
                CloseButtonText = Loc.T("先不加入"),
                DefaultButton = ContentDialogButton.Primary,
            };

            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            _prompting = false;
        }
    }

    /// <summary>把拖拽钩子 / 窗口事件的回调送回 UI 线程（与原来 DispatcherQueue.TryEnqueue 的时序一致）。</summary>
    private void PostToUi(Action action) => DispatcherQueue.TryEnqueue(() => action());

    /// <summary>ZoneSession 的状态栏消息映射到界面的 <see cref="StatusLevel"/>（标注当前显示器）。</summary>
    private void OnZoneStatus(string message, ZoneStatusLevel level) =>
        UpdateStatus(Loc.T("当前显示器：") + message, level switch
        {
            ZoneStatusLevel.Success => StatusLevel.Success,
            ZoneStatusLevel.Warn => StatusLevel.Warn,
            ZoneStatusLevel.Error => StatusLevel.Error,
            _ => StatusLevel.Info,
        });

    private LayoutOptions CurrentOptions() => new(
        (int)Math.Round(GapSlider.Value),
        ScopeCombo.SelectedIndex == 1 ? LayoutScope.AllMonitors : LayoutScope.CursorMonitor);

    private void OnHotkeyPressed(object? sender, HotkeyEventArgs e)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            HandleHotkey(e.Action);
        }
        else
        {
            DispatcherQueue.TryEnqueue(() => HandleHotkey(e.Action));
        }
    }

    private void HandleHotkey(HotkeyAction action)
    {
        // 录制热键时不响应全局热键，否则改键会顺手把窗口排一遍
        if (_editingAction != null)
        {
            return;
        }

        if (action.IsZones)
        {
            ToggleZones();
            return;
        }

        if (action.IsRotate)
        {
            _zones.RotateQueue(action.IsRotateBackward);
            return;
        }

        if (action.IsRestore)
        {
            RestoreLayout();
            return;
        }

        _ = ApplyLayoutAsync(action.Kind, action.Scope);
    }

    private void ShowResult(LayoutResult result)
    {
        UpdateStatus(result.Message, result.Success ? StatusLevel.Success : StatusLevel.Warn);
        if (_restoreCard != null)
        {
            _restoreCard.IsEnabled = _layouts.CanRestore;
        }
    }

    private void HighlightCard(LayoutKind kind)
    {
        if (!_cards.TryGetValue(kind, out var card))
        {
            return;
        }

        if (_highlightedCard != null && _highlightedCard != card)
        {
            _highlightedCard.Style = (Style)Application.Current.Resources["LayoutCardButtonStyle"];
        }

        card.Style = (Style)Application.Current.Resources["HighlightedLayoutCardStyle"];
        _highlightedCard = card;
    }

    // ---------------- 状态栏 ----------------

    private void UpdateStatus(string message, StatusLevel level)
    {
        ToastText.Text = message;

        ToastIcon.Glyph = level switch
        {
            StatusLevel.Success => "\uE73E",
            StatusLevel.Warn => "\uE7BA",
            StatusLevel.Error => "\uEA39",
            _ => "\uE946",
        };

        var styleKey = level switch
        {
            StatusLevel.Success => "SuccessFontIconStyle",
            StatusLevel.Warn => "WarningFontIconStyle",
            StatusLevel.Error => "ErrorFontIconStyle",
            _ => "SecondaryFontIconStyle",
        };

        ToastIcon.Style = (Style)Application.Current.Resources[styleKey];
        ShowToast();
    }

    private void ShowToast()
    {
        _toastTimer.Stop();
        Toast.Visibility = Visibility.Visible;
        Toast.Opacity = 0;

        var fade = new Storyboard();
        var animation = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(120),
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(animation, Toast);
        Storyboard.SetTargetProperty(animation, "Opacity");
        fade.Children.Add(animation);
        fade.Begin();

        _toastTimer.Start();
    }

    private void HideToast()
    {
        _toastTimer.Stop();

        var fade = new Storyboard();
        var animation = new DoubleAnimation
        {
            From = Toast.Opacity,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(150),
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(animation, Toast);
        Storyboard.SetTargetProperty(animation, "Opacity");
        fade.Children.Add(animation);
        fade.Completed += (_, _) => Toast.Visibility = Visibility.Collapsed;
        fade.Begin();
    }

    // ---------------- 小工具 ----------------

    private string GetComboText(string action)
    {
        var setting = _settings.Hotkeys.FirstOrDefault(
            h => string.Equals(h.Action, action, StringComparison.OrdinalIgnoreCase));
        return setting?.Combo ?? Loc.T("未设置");
    }

    private void UpdateKeycap(string action)
    {
        if (_keycapTexts.TryGetValue(action, out var text))
        {
            text.Text = GetComboText(action);
        }
    }

    private void SetHint(HotkeyRow row, string text, bool isError)
    {
        row.HintText.Text = text;
        row.HintText.Style = (Style)Application.Current.Resources[
            isError ? "CriticalCaptionTextBlockStyle" : "SecondaryCaptionTextBlockStyle"];
    }

    private sealed class HotkeyRow
    {
        public HotkeyRow(
            HotkeySetting setting,
            string description,
            TextBlock comboText,
            TextBlock hintText,
            ToggleSwitch toggle,
            Button editButton)
        {
            Setting = setting;
            Description = description;
            ComboText = comboText;
            HintText = hintText;
            Toggle = toggle;
            EditButton = editButton;
        }

        public HotkeySetting Setting { get; }

        public string Description { get; }

        public TextBlock ComboText { get; }

        public TextBlock HintText { get; }

        public ToggleSwitch Toggle { get; }

        public Button EditButton { get; }
    }
}
