using System.Windows;
using System.Windows.Controls;

namespace ScreenLink.Windows;

/// <summary>
/// 「使用帮助」窗口：左侧章节，右侧内容。
///
/// ⚠️ 内容和界面上实际的选项必须对得上 —— 写之前先看 MainWindow.xaml 和
///    android/app/src/main/res/layout/activity_main.xml，别凭印象写。
///    改了设置项之后记得回来同步这里。
/// </summary>
public partial class HelpWindow : Window
{
    /// <summary>章节面板，和 NavList 的项一一对应。</summary>
    private readonly StackPanel[] _pages;

    public HelpWindow()
    {
        InitializeComponent();

        _pages = new[] { Page0, Page1, Page2, Page3, Page4, Page5, Page6, Page7 };

        // 图标
        try
        {
            var icon = WindowIconSource.Load();
            if (icon is not null)
            {
                Icon = icon;
                if (AppIcon is not null) AppIcon.Source = icon;
            }
        }
        catch { /* 图标只是装饰 */ }

        // 默认停在「快速开始」
        NavList.SelectedIndex = 0;
    }

    private void OnNavChanged(object sender, SelectionChangedEventArgs e)
    {
        int idx = NavList.SelectedIndex;
        if (idx < 0 || idx >= _pages.Length) return;

        for (int i = 0; i < _pages.Length; i++)
            _pages[i].Visibility = i == idx ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
