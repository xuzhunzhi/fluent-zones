using FluentZones.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentZones.UI;

/// <summary>
/// XAML 里的静态中文在界面加载后按 <see cref="Loc"/> 的英文表替换。
/// 代码动态创建的文字直接用 <see cref="Loc.T"/> / <see cref="Loc.F"/>，这里只兜底静态 XAML。
/// </summary>
internal static class UiLocalizer
{
    public static void Apply(DependencyObject root)
    {
        if (root == null)
        {
            return;
        }

        Walk(root);
    }

    /// <summary>
    /// NavigationView 的菜单项由 ItemsRepeater 生成，启动时不一定在可视化树里；
    /// 直接对菜单项对象再扫一遍，保证英文启动时导航文字也一起切换。
    /// </summary>
    public static void ApplyNavigationItems(NavigationView nav)
    {
        foreach (var item in nav.MenuItems)
        {
            if (item is DependencyObject dependencyObject)
            {
                Walk(dependencyObject);
            }
        }

        foreach (var item in nav.FooterMenuItems)
        {
            if (item is DependencyObject dependencyObject)
            {
                Walk(dependencyObject);
            }
        }
    }

    private static void Walk(DependencyObject node)
    {
        // 白名单表格里的文字是用户数据（窗口标题、进程名），不要拿它们做翻译。
        if (node is FrameworkElement { DataContext: WindowWhitelistItem })
        {
            return;
        }

        switch (node)
        {
            case TextBlock text when !string.IsNullOrEmpty(text.Text):
                text.Text = Loc.T(text.Text);
                break;

            case TextBox box when !string.IsNullOrEmpty(box.PlaceholderText):
                box.PlaceholderText = Loc.T(box.PlaceholderText);
                break;

            case ContentControl content when content.Content is string value:
                content.Content = Loc.T(value);
                break;

            case ToggleSwitch toggle:
                if (toggle.OnContent is string on)
                {
                    toggle.OnContent = Loc.T(on);
                }

                if (toggle.OffContent is string off)
                {
                    toggle.OffContent = Loc.T(off);
                }

                break;

            case NumberBox numberBox when numberBox.Header is string numberHeader:
                numberBox.Header = Loc.T(numberHeader);
                break;
        }

        if (node is Expander { Header: string header })
        {
            ((Expander)node).Header = Loc.T(header);
        }

        if (node is ComboBox combo)
        {
            TranslateComboItems(combo);
        }

        TranslateAttachedText(node);
        TranslateToolTip(node);

        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            Walk(VisualTreeHelper.GetChild(node, i));
        }

        // 展开卡的标题不一定在可视化树里，单独走一遍。
        if (node is Expander { Header: DependencyObject headerRoot })
        {
            Walk(headerRoot);
        }
    }

    private static void TranslateComboItems(ComboBox combo)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem { Content: string content } itemControl)
            {
                itemControl.Content = Loc.T(content);
            }
        }
    }

    private static void TranslateAttachedText(DependencyObject node)
    {
        var name = AutomationProperties.GetName(node);
        if (!string.IsNullOrEmpty(name))
        {
            AutomationProperties.SetName(node, Loc.T(name));
        }

        var help = AutomationProperties.GetHelpText(node);
        if (!string.IsNullOrEmpty(help))
        {
            AutomationProperties.SetHelpText(node, Loc.T(help));
        }
    }

    private static void TranslateToolTip(DependencyObject node)
    {
        var tip = ToolTipService.GetToolTip(node);
        switch (tip)
        {
            case string text:
                ToolTipService.SetToolTip(node, Loc.T(text));
                break;

            case ToolTip { Content: string content } toolTip:
                toolTip.Content = Loc.T(content);
                break;
        }
    }
}
