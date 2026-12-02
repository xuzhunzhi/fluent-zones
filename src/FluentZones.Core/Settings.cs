using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace FluentZones.Core;

/// <summary>点窗口关闭按钮时的行为。</summary>
public enum CloseAction
{
    /// <summary>每次都询问。</summary>
    Ask,

    /// <summary>最小化到托盘继续运行。</summary>
    MinimizeToTray,

    /// <summary>直接退出。</summary>
    Exit,
}

/// <summary>进入工作区时遇到白名单窗口的处理方式。</summary>
public enum ZoneWhitelistAction
{
    /// <summary>每次询问。</summary>
    Ask,

    /// <summary>最小化这些窗口。</summary>
    Minimize,

    /// <summary>置顶，让用户自己处理。</summary>
    Topmost,
}

/// <summary>识别到固定大小窗口时的处理方式。</summary>
public enum UnresizableWindowAction
{
    /// <summary>每次询问。</summary>
    Ask,

    /// <summary>自动加入工作区白名单。</summary>
    AddToWhitelist,

    /// <summary>只跳过，不加入白名单。</summary>
    Skip,
}

/// <summary>进入工作区时的槽位策略。</summary>
public enum ZoneSlotStrategy
{
    /// <summary>槽位数跟随窗口数；新窗口先扩容，装不下再踢出到右下角队列。</summary>
    Dynamic,

    /// <summary>槽位数固定为进入时的窗口数；新窗口踢出该槽最久未激活的窗口。</summary>
    Fixed,

    /// <summary>每次进入时询问本次策略。</summary>
    Ask,
}

/// <summary>界面语言。</summary>
public enum AppLanguage
{
    /// <summary>跟随系统（中文系统用简体中文，其余用英文）。</summary>
    System,

    /// <summary>简体中文。</summary>
    SimplifiedChinese,

    /// <summary>English.</summary>
    English,
}

/// <summary>应用主题。</summary>
public enum AppTheme
{
    /// <summary>跟随系统。</summary>
    System,

    /// <summary>浅色。</summary>
    Light,

    /// <summary>深色。</summary>
    Dark,
}

/// <summary>主窗口的窗口材质。</summary>
public enum AppMaterial
{
    /// <summary>Mica（跟随系统明暗）。</summary>
    Mica,

    /// <summary>Mica Alt（Tabbed）。</summary>
    MicaAlt,

    /// <summary>亚克力。</summary>
    Acrylic,

    /// <summary>纯色，不使用系统背景材质。</summary>
    Solid,
}

public sealed class HotkeySetting
{
    public string Action { get; set; } = string.Empty;

    public string Combo { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;
}

public sealed class AppSettings
{
    /// <summary>网格平铺的格数（"最多窗口数"）：默认、下限、上限。</summary>
    public const int GridLimitDefault = 4;
    public const int GridLimitMin = 2;
    public const int GridLimitMax = 6;

    /// <summary>左右并排每行最多几个窗口（"每行列数"）：默认、下限、上限。</summary>
    public const int ColumnsLimitDefault = 4;
    public const int ColumnsLimitMin = 3;
    public const int ColumnsLimitMax = 4;

    /// <summary>窗口在分区里的最小可用宽度/高度（"最小可用窗口"）。</summary>
    public const int MinWindowWidthDefault = 200;
    public const int MinWindowWidthMin = 120;
    public const int MinWindowWidthMax = 800;
    public const int MinWindowHeightDefault = 150;
    public const int MinWindowHeightMin = 90;
    public const int MinWindowHeightMax = 600;

    /// <summary>层叠窗口占工作区的比例（0.5–0.95，默认 0.75）。</summary>
    public const double CascadeRatioDefault = 0.75;
    public const double CascadeRatioMin = 0.5;
    public const double CascadeRatioMax = 0.95;

    public int Gap { get; set; }

    /// <summary>分区时窗口的最小可用宽度/高度；放不下时走踢出/提示。</summary>
    public int MinWindowWidth { get; set; } = MinWindowWidthDefault;

    public int MinWindowHeight { get; set; } = MinWindowHeightDefault;

    /// <summary>层叠窗口占工作区的比例；一次性层叠与分区层叠共用。</summary>
    public double CascadeSizeRatio { get; set; } = CascadeRatioDefault;

    public LayoutScope Scope { get; set; } = LayoutScope.CursorMonitor;

    /// <summary>主窗口材质：Mica / Mica Alt / 亚克力 / 纯色。</summary>
    public AppMaterial Material { get; set; } = AppMaterial.MicaAlt;

    /// <summary>界面语言：跟随系统 / 简体中文 / English；切换后重启生效。</summary>
    public AppLanguage Language { get; set; } = AppLanguage.System;

    /// <summary>应用主题：跟随系统 / 浅色 / 深色。</summary>
    public AppTheme Theme { get; set; } = AppTheme.System;

    public bool StartWithWindows { get; set; }

    /// <summary>启动时请求管理员权限（UAC），用于操作提权窗口。打包（MSIX）应用不支持。</summary>
    public bool RunAsAdmin { get; set; }

    /// <summary>交换窗口需要调整分界线/换主窗时先询问；false 表示按上次允许的方式直接处理。</summary>
    public bool ConfirmSwapOnFit { get; set; } = true;

    /// <summary>点窗口关闭按钮时的行为；默认每次询问。</summary>
    public CloseAction CloseAction { get; set; } = CloseAction.Ask;

    /// <summary>分区模式的能力开关是否开启；启动时只恢复开关，不自动进入工作区。</summary>
    public bool ZoneModeEnabled { get; set; }

    /// <summary>进入工作区时的槽位策略：动态分配 / 固定 N 格 / 每次询问。</summary>
    public ZoneSlotStrategy ZoneSlotStrategy { get; set; } = ZoneSlotStrategy.Dynamic;

    /// <summary>分区白名单：进程名（不含 .exe）或窗口标题子串，大小写不敏感。</summary>
    public List<string> ZoneWhitelist { get; set; } = new();

    /// <summary>窗口级排除规则：按进程 + 窗口类（+ 可选标题）排除某个窗口类型。</summary>
    public List<WindowRule> WindowRules { get; set; } = new();

    /// <summary>进入工作区时白名单窗口的处理方式；默认每次询问。</summary>
    public ZoneWhitelistAction ZoneWhitelistAction { get; set; } = ZoneWhitelistAction.Ask;

    /// <summary>识别到固定大小窗口时的处理方式；默认每次询问。</summary>
    public UnresizableWindowAction UnresizableWindowAction { get; set; } = UnresizableWindowAction.Ask;

    /// <summary>各布局的"最多窗口数"，键是 <see cref="LayoutKind"/> 的名字；缺失或 0 表示不限制。</summary>
    public Dictionary<string, int> LayoutLimits { get; set; } = new();

    public List<HotkeySetting> Hotkeys { get; set; } = new();

    /// <summary>取某个布局的上限；没配过就返回 <paramref name="fallback"/>。</summary>
    public int GetLimit(LayoutKind kind, int fallback = 0) =>
        LayoutLimits.TryGetValue(kind.ToString(), out var value) && value > 0 ? value : fallback;

    public void SetLimit(LayoutKind kind, int value) => LayoutLimits[kind.ToString()] = value;

    /// <summary>网格格数，范围见 <see cref="GridLimitMin"/> / <see cref="GridLimitMax"/>。</summary>
    [JsonIgnore]
    public int GridLimit
    {
        get => GetLimit(LayoutKind.Grid, GridLimitDefault);
        set => SetLimit(LayoutKind.Grid, Math.Clamp(value, GridLimitMin, GridLimitMax));
    }

    /// <summary>左右并排的每行列数，范围见 <see cref="ColumnsLimitMin"/> / <see cref="ColumnsLimitMax"/>。</summary>
    [JsonIgnore]
    public int ColumnsLimit
    {
        get => GetLimit(LayoutKind.Columns, ColumnsLimitDefault);
        set => SetLimit(LayoutKind.Columns, Math.Clamp(value, ColumnsLimitMin, ColumnsLimitMax));
    }

    public static AppSettings CreateDefault() => new()
    {
        Gap = 6,
        MinWindowWidth = MinWindowWidthDefault,
        MinWindowHeight = MinWindowHeightDefault,
        CascadeSizeRatio = CascadeRatioDefault,
        Scope = LayoutScope.CursorMonitor,
        StartWithWindows = false,
        ConfirmSwapOnFit = true,
        CloseAction = CloseAction.Ask,
        ZoneModeEnabled = false,
        ZoneSlotStrategy = ZoneSlotStrategy.Dynamic,
        ZoneWhitelist = new List<string>(),
        ZoneWhitelistAction = ZoneWhitelistAction.Ask,
        UnresizableWindowAction = UnresizableWindowAction.Ask,
        LayoutLimits = new Dictionary<string, int>
        {
            [nameof(LayoutKind.Grid)] = GridLimitDefault,
            [nameof(LayoutKind.Columns)] = ColumnsLimitDefault,
        },
        Hotkeys = new List<HotkeySetting>
        {
            new() { Action = "Cascade", Combo = "Ctrl+Alt+1" },
            new() { Action = "Columns", Combo = "Ctrl+Alt+2" },
            new() { Action = "Rows", Combo = "Ctrl+Alt+3" },
            new() { Action = "Grid", Combo = "Ctrl+Alt+4" },
            new() { Action = "MainLeft", Combo = "Ctrl+Alt+5" },
            new() { Action = "RotateQueue", Combo = "Ctrl+Alt+Tab" },
            new() { Action = "RotateQueueBackward", Combo = "Ctrl+Alt+Shift+Tab" },
            new() { Action = "Restore", Combo = "Ctrl+Alt+0" },
        },
    };
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string FolderPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluentZones");

    /// <summary>旧版本（叫 WindowLayout 时）的设置目录，用来做一次性迁移。</summary>
    private static string LegacyFolderPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowLayout");

    public static string FilePath { get; } = Path.Combine(FolderPath, "settings.json");

    public static AppSettings Load()
    {
        MigrateLegacyFolder();

        try
        {
            if (File.Exists(FilePath))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(
                    File.ReadAllText(FilePath), JsonOptions);

                if (settings != null)
                {
                    // 间隙统一由设置提供，下限 6（一次性布局与工作区共用）
                    settings.Gap = Math.Clamp(settings.Gap, 6, 40);
                    settings.MinWindowWidth = Math.Clamp(
                        settings.MinWindowWidth, AppSettings.MinWindowWidthMin, AppSettings.MinWindowWidthMax);
                    settings.MinWindowHeight = Math.Clamp(
                        settings.MinWindowHeight, AppSettings.MinWindowHeightMin, AppSettings.MinWindowHeightMax);
                    settings.CascadeSizeRatio = Math.Clamp(
                        settings.CascadeSizeRatio, AppSettings.CascadeRatioMin, AppSettings.CascadeRatioMax);
                    settings.ZoneWhitelist ??= new List<string>();
                settings.WindowRules ??= new List<WindowRule>();
                    settings.Hotkeys ??= new List<HotkeySetting>();

                    if (settings.Hotkeys.Count == 0)
                    {
                        settings.Hotkeys = AppSettings.CreateDefault().Hotkeys;
                    }
                    else
                    {
                        // 新版本新增的动作（例如队列轮换）补进老配置，避免升级后没有热键。
                        foreach (var fallback in AppSettings.CreateDefault().Hotkeys)
                        {
                            if (settings.Hotkeys.All(h => !string.Equals(
                                    h.Action, fallback.Action, StringComparison.OrdinalIgnoreCase)))
                            {
                                settings.Hotkeys.Add(fallback);
                            }
                        }
                    }

                    // 老版本的 settings.json 没有 layoutLimits，补上网格默认格数
                    settings.LayoutLimits ??= new Dictionary<string, int>();
                    if (!settings.LayoutLimits.ContainsKey(nameof(LayoutKind.Grid)))
                    {
                        settings.LayoutLimits[nameof(LayoutKind.Grid)] = AppSettings.GridLimitDefault;
                    }

                    return settings;
                }
            }
        }
        catch
        {
            // 配置损坏时静默回退到默认值
        }

        return AppSettings.CreateDefault();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(FolderPath);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch
        {
            // 写盘失败不影响当前会话
        }
    }

    /// <summary>删除设置文件；下次启动会加载默认设置。</summary>
    public static void Delete()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                File.Delete(FilePath);
            }
        }
        catch
        {
            // 删不掉就保留原设置
        }
    }

    /// <summary>把旧目录里的设置（和日志）搬过来，只搬一次。</summary>
    private static void MigrateLegacyFolder()
    {
        try
        {
            if (Directory.Exists(FolderPath) || !Directory.Exists(LegacyFolderPath))
            {
                return;
            }

            Directory.CreateDirectory(FolderPath);
            foreach (var file in Directory.GetFiles(LegacyFolderPath))
            {
                File.Copy(file, Path.Combine(FolderPath, Path.GetFileName(file)));
            }
        }
        catch
        {
            // 迁移失败就按默认设置走
        }
    }
}

/// <summary>通过 HKCU\...\Run 实现开机启动（未打包应用最省事的方式）。</summary>
public static class StartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FluentZones";
    private const string LegacyValueName = "WindowLayout";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string value && value.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException(Loc.T("无法写入开机启动项"));

        // 旧名字留下的启动项顺手清掉
        key.DeleteValue(LegacyValueName, throwOnMissingValue: false);

        if (enabled)
        {
            var exe = Environment.ProcessPath
                ?? throw new InvalidOperationException(Loc.T("无法定位程序路径"));
            key.SetValue(ValueName, $"\"{exe}\" --minimized", RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
