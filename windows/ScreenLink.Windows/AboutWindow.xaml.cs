using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media.Imaging;

namespace ScreenLink.Windows;

/// <summary>
/// 「关于」窗口：项目介绍 / 作者 / 邮箱 / 项目地址 / 捐赠。
///
/// ⚠️ 文案集中放在下面的常量区 —— 以后要改只改这一处，
///    不用去 XAML 里翻。
/// </summary>
public partial class AboutWindow : Window
{
    // ═══════════════════════════════════════════════════════════
    //  要改的内容都在这里
    // ═══════════════════════════════════════════════════════════

    private const string Author = "徐鹏";
    private const string Mail = "10853913@qq.com";
    private const string ProjectUrl = "https://github.com/fogyisland/ScreenLink";

    /// <summary>「项目地址」下面那句红色的 Star 提示。</summary>
    private const string StarHint = "如果你觉得很有帮助，记得去 GitHub Star 一下";

    /// <summary>PayPal 链接。留空则显示「即将支持」。</summary>
    private const string PaypalUrl = "";

    private const string Intro =
        "ScreenLink 把 Windows 桌面投到安卓平板，平板当第二块屏，支持触摸与键盘回传。\n\n"
        + "链路：屏幕采集 → H.264 编码 → USB / WiFi 传输 → 平板解码显示；"
        + "平板上的触摸、按键再回传到 Windows。\n\n"
        + "Windows 端以服务方式常驻，用户登录后自动开始投屏。";

    // ═══════════════════════════════════════════════════════════

    /// <summary>收款码在 Core 程序集里的资源名（见 Core.csproj 的 EmbeddedResource）。</summary>
    private const string QrResourceName = "ScreenLink.Windows.Core.Assets.receiveMark.jpg";

    public AboutWindow()
    {
        InitializeComponent();

        // ---- 图标 ----
        try
        {
            var icon = WindowIconSource.Load();
            if (icon is not null)
            {
                Icon = icon;
                if (AppIcon is not null) AppIcon.Source = icon;
            }
        }
        catch { /* 图标只是装饰，失败就算了 */ }

        // ---- 文案 ----
        IntroText.Text = Intro;
        AuthorText.Text = Author;
        MailText.Text = Mail;
        UrlText.Text = ProjectUrl;
        StarText.Text = StarHint;

        // ---- 版本号：读程序集，不硬编码 ----
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            string? ver = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (string.IsNullOrWhiteSpace(ver))
                ver = asm.GetName().Version?.ToString();

            // InformationalVersion 后面常跟 "+<commit hash>"，去掉
            if (!string.IsNullOrWhiteSpace(ver))
            {
                int plus = ver.IndexOf('+');
                if (plus > 0) ver = ver[..plus];
                VersionText.Text = "版本 " + ver;
            }
        }
        catch { /* 读不到就保持「版本 —」 */ }

        // ---- PayPal ----
        if (!string.IsNullOrWhiteSpace(PaypalUrl))
        {
            // XAML 里的默认文案是「支持美元支付，即将开放」—— 给链接后换成可点的
            PaypalText.Text = "点击这里通过 PayPal 支持（美元）";
            PaypalText.Style = (Style)FindResource("LinkText");
            PaypalText.Cursor = System.Windows.Input.Cursors.Hand;
            PaypalText.MouseLeftButtonUp += (_, _) => OpenUrl(PaypalUrl);
        }

        // ---- 微信收款码 ----
        try
        {
            var img = LoadQr();
            if (img is not null) WechatQr.Source = img;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("载入收款码失败: " + ex.Message);
        }
    }

    /// <summary>从 Core 程序集的嵌入资源里读收款码。</summary>
    private static BitmapSource? LoadQr()
    {
        Assembly asm = typeof(ScreenLink.Windows.Core.Ui.TrayIconImage).Assembly;
        using Stream? s = asm.GetManifestResourceStream(QrResourceName);
        if (s is null) return null;

        var decoder = BitmapDecoder.Create(
            s,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        frame.Freeze();     // 冻结后才能跨线程用
        return frame;
    }

    private void OnMailClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => OpenUrl("mailto:" + Mail);

    private void OnUrlClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => OpenUrl(ProjectUrl);

    /// <summary>用系统默认程序打开链接（浏览器 / 邮件客户端）。</summary>
    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,   // 必须 true，否则 .NET Core 打不开 URL
            });
        }
        catch (Exception ex)
        {
            // ⚠️ 必须写全限定名：UseWindowsForms=true 让 System.Windows.Forms 也进了
            //    隐式 using，裸写 MessageBox 是二义的（编译报错）。
            System.Windows.MessageBox.Show(
                "打不开链接：\n" + url + "\n\n" + ex.Message,
                "ScreenLink", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
