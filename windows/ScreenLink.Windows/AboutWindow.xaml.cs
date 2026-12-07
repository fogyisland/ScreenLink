using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media.Imaging;
using ScreenLink.Windows.Localization;

namespace ScreenLink.Windows;

/// <summary>
/// 「关于」窗口：项目介绍 / 作者 / 邮箱 / 项目地址 / 捐赠。
///
/// ⚠️ 文案（项目介绍 / Star 提示 / PayPal / 各类标签）都在
///    Localization/Strings.About.*.json 里 —— 界面文案走 XAML 的 {loc:Loc Key=...} 绑定，
///    只有代码里才拼的（版本号、PayPal 链接文字、报错弹窗）才用 Loc.Get。
///    <see cref="Author"/> / <see cref="Mail"/> / <see cref="ProjectUrl"/> 是**数据**不是文案，不要翻。
/// </summary>
public partial class AboutWindow : Window
{
    // ═══════════════════════════════════════════════════════════
    //  要改的内容都在这里
    // ═══════════════════════════════════════════════════════════

    private const string Author = "徐鹏";
    private const string Mail = "10853913@qq.com";
    private const string ProjectUrl = "https://github.com/fogyisland/ScreenLink";

    /// <summary>PayPal 链接。留空则显示「即将开放」。</summary>
    private const string PaypalUrl = "";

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

        // ---- 文案（数据，不是多语言）----
        AuthorText.Text = Author;
        MailText.Text = Mail;
        UrlText.Text = ProjectUrl;
        // IntroText / StarText 由 XAML 的 {loc:Loc} 绑定提供，这里不要再赋值（会盖掉绑定）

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
                VersionText.Text = Loc.Get("About_Version", ver);
            }
        }
        catch { /* 读不到就保持 XAML 里的默认「版本 —」 */ }

        // ---- PayPal ----
        if (!string.IsNullOrWhiteSpace(PaypalUrl))
        {
            // XAML 里的默认文案是「即将开放」—— 给链接后换成可点的
            // （直接赋 Text 会顶掉 XAML 的绑定，所以这一项不会随语言切换自动刷新；
            //   反正它只在有 PayPal 链接时才出现，而链接是编译期常量）
            PaypalText.Text = Loc.Get("About_Paypal_Link");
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
                Loc.Get("About_OpenUrl_Failed", url, ex.Message),
                "ScreenLink", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
