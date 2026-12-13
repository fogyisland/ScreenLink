using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using ScreenLink.Windows.Core.Configuration;
using ScreenLink.Windows.Localization;

namespace ScreenLink.Windows;

/// <summary>
/// 「安装后台服务」确认窗口。
///
/// 为什么要有这个窗口：
///   服务没装的时候，界面会退化成「自己推流」——能用，但没有开机自启、
///   关掉窗口就断了。用户根本不知道自己少装了什么。
///   与其让人去翻文档跑 PowerShell 脚本，不如启动时把要装的东西**列清楚**
///   （服务名 / 路径 / 日志目录），点一下装好。
///
/// 这里做的其实就是 <c>tools/install-service.ps1</c> 里的那几步，
/// 但**不重新发布程序**——程序已经在 installDir 里了（用户就是从那里启动的），
/// 只需要注册服务 + 建配置目录。
///
/// ⚠️ 文案分工：XAML 里的初值走 loc:Loc 标记扩展（Setup_ 前缀）；
///    代码里**会覆盖**的（进度标题、进度日志、按钮文字）用 <see cref="Loc.Get(string)"/>。
///    两边都要本地化，别只改一处 —— 否则「初始文案是中文、点完按钮变英文」。
/// </summary>
public partial class ServiceSetupWindow : Window
{
    private readonly string _installDir;
    private readonly string _serviceExe;
    private readonly string _configDir;

    public ServiceSetupWindow()
    {
        InitializeComponent();

        _installDir = AppContext.BaseDirectory.TrimEnd('\\');
        _serviceExe = Path.Combine(_installDir, "ScreenLink.Service.exe");
        _configDir = OptionsStore.ConfigDirectory;

        FillValues();
        Loaded += (_, _) => { ChkDontAsk.IsChecked = ServiceInstaller.SkipPrompt; };

        // 服务程序不在 → 明显是「只拷了一个 exe 出来跑」，直接说清楚
        if (!File.Exists(_serviceExe))
        {
            ProgressTitle.Text = Loc.Get("Setup_Progress_CannotInstall");
            ProgressLog.Text = Loc.Get("Setup_Log_ServiceExeMissing", _serviceExe);
            BtnInstall.IsEnabled = false;
        }
        else
        {
            ProgressLog.Text = string.Join("\n", new[]
            {
                Loc.Get("Setup_Plan_1"),
                Loc.Get("Setup_Plan_2"),
                Loc.Get("Setup_Plan_3"),
                "",
                Loc.Get("Setup_Plan_Elevation"),
            });
        }
    }

    private void FillValues()
    {
        ValServiceName.Text = ServiceInstaller.ServiceName;
        ValDisplayName.Text = ServiceInstaller.DisplayName;
        ValInstallDir.Text = _installDir;
        ValServiceExe.Text = _serviceExe;
        ValConfigFile.Text = OptionsStore.ConfigPath;
        ValLogDir.Text = Path.Combine(_configDir, "logs");
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        // 用户明确不要 → 记下来，但**不**写「不再询问」，那是勾选框的事
        DialogResult = false;
        Close();
    }

    private async void OnInstall(object sender, RoutedEventArgs e)
    {
        BtnInstall.IsEnabled = false;
        BtnCancel.IsEnabled = false;
        ChkDontAsk.IsEnabled = false;
        ProgressTitle.Text = Loc.Get("Setup_Progress_Installing");
        ProgressLog.Text = "";

        try
        {
            var progress = new Progress<string>(line =>
            {
                ProgressLog.Text = ProgressLog.Text.Length == 0
                    ? line
                    : ProgressLog.Text + "\n" + line;
            });

            var result = await ServiceInstaller.InstallAsync(progress);

            if (result.Success)
            {
                // ⚠️ 两个方向都要写：用户可能**取消勾选**（以前只在勾上时写 true，
                //    取消勾选后那个标记永远留着 → 下次启动还是自动装，用户改不回来）。
                ServiceInstaller.SkipPrompt = ChkDontAsk.IsChecked == true;

                ProgressTitle.Text = Loc.Get("Setup_Progress_Done");
                ProgressLog.Text += "\n\n" + Loc.Get("Setup_Log_ServiceStarted");
                BtnCancel.Content = Loc.Get("Setup_Btn_Finish");
                BtnCancel.IsEnabled = true;
                // 一秒后自动关，让用户看到「完成」
                await Task.Delay(900);
                DialogResult = true;
                Close();
            }
            else
            {
                ProgressTitle.Text = Loc.Get("Setup_Progress_Failed");
                ProgressLog.Text += "\n\n" + result.Message;
                if (result.NeedElevation)
                {
                    ProgressLog.Text += "\n\n" + Loc.Get("Setup_Log_ElevationHint");
                }
                BtnInstall.IsEnabled = true;
                BtnInstall.Content = Loc.Get("Common_Retry");
                BtnCancel.IsEnabled = true;
                ChkDontAsk.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            ProgressTitle.Text = Loc.Get("Setup_Progress_Failed");
            ProgressLog.Text += "\n\n" + ex.Message;
            BtnInstall.IsEnabled = true;
            BtnCancel.IsEnabled = true;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // 安装过程中不许关窗口（Sc 调用可能正在跑）
        if (!BtnCancel.IsEnabled)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }
}
