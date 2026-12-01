using System.Globalization;

namespace FluentZones.Core;

/// <summary>
/// 轻量本地化：源代码里直接写中文，英文放在 <c>Localization.En.cs</c> 的字典里。
/// 这样中文文案保持可读，英文只维护一份；缺失的条目自动回退到中文。
/// 语言在启动时由设置决定，切换语言后需要重启。
/// </summary>
public static partial class Loc
{
    /// <summary>当前是否使用英文。</summary>
    public static bool IsEnglish { get; private set; }

    /// <summary>当前生效的语言设置（可能是跟随系统）。</summary>
    public static AppLanguage Setting { get; private set; } = AppLanguage.System;

    /// <summary>按设置决定本次会话使用的语言；应在创建任何界面之前调用。</summary>
    public static void Set(AppLanguage language)
    {
        Setting = language;
        IsEnglish = language switch
        {
            AppLanguage.English => true,
            AppLanguage.SimplifiedChinese => false,
            _ => !CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
                .Equals("zh", StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>翻译固定文案；语言可以在运行中切换，所以英文模式下查英中表，中文模式下查中英表。</summary>
    public static string T(string chinese)
    {
        if (string.IsNullOrEmpty(chinese))
        {
            return chinese;
        }

        if (IsEnglish)
        {
            return English.TryGetValue(chinese, out var english) ? english : chinese;
        }

        // 从英文切回中文时，界面里保存的是上一次的英文；用反向表换回来。
        return Chinese.Value.TryGetValue(chinese, out var back) ? back : chinese;
    }

    private static readonly Lazy<Dictionary<string, string>> Chinese =
        new(BuildChinese);

    private static Dictionary<string, string> BuildChinese()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in English)
        {
            // 多个中文对应同一个英文时保留第一条；反向切换对界面文案足够用。
            map.TryAdd(pair.Value, pair.Key);
        }

        return map;
    }

    /// <summary>
    /// 翻译带插值的文案。按 <see cref="FormattableString.Format"/> 查找英文模板，
    /// 例如 <c>$"已加入白名单：{title}"</c> 对应 <c>"已加入白名单：{0}"</c>。
    /// 英文缺失时保留中文。
    /// </summary>
    public static string F(FormattableString text)
    {
        if (!IsEnglish)
        {
            return text.ToString();
        }

        if (EnglishFormats.TryGetValue(text.Format, out var english))
        {
            return string.Format(CultureInfo.CurrentCulture, english, text.GetArguments());
        }

        return text.ToString();
    }
}
