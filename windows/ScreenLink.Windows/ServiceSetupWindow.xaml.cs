using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using ScreenLink.Windows.Core.Configuration;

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
            ProgressTitle.Text = "无法安装";
            ProgressLog.Text =
                $"找不到服务程序：\n  {_serviceExe}\n\n" +
                "请把整个程序目录一起复制，不要只拷 ScreenLink.exe。\n" +
                "（发布产物在 UP\\Windows\\ 下，或从安装包安装。）";
            BtnInstall.IsEnabled = false;
        }
        else
        {
            ProgressLog.Text = string.Join("\n", new[]
            {
                "1. 注册 Windows 服务（自动启动、崩溃后 5 秒自动重启）",
                "2. 创建配置目录和日志目录（已存在则保留原文件）",
                "3. 启动服务",
                "",
                "需要管理员权限 —— 点「安装」后会弹 UAC 确认框。",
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
        ProgressTitle.Text = "正在安装…";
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
                if (ChkDontAsk.IsChecked == true)
                    ServiceInstaller.SkipPrompt = true;

                ProgressTitle.Text = "安装完成";
                ProgressLog.Text += "\n\n服务已启动。程序会自动刷新状态。";
                BtnCancel.Content = "完成";
                BtnCancel.IsEnabled = true;
                // 一秒后自动关，让用户看到「完成」
                await Task.Delay(900);
                DialogResult = true;
                Close();
            }
            else
            {
                ProgressTitle.Text = "安装失败";
                ProgressLog.Text += "\n\n" + result.Message;
                if (result.NeedElevation)
                {
                    ProgressLog.Text += "\n\n点「安装」会弹 UAC 提权确认框。";
                }
                BtnInstall.IsEnabled = true;
                BtnInstall.Content = "重试";
                BtnCancel.IsEnabled = true;
                ChkDontAsk.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            ProgressTitle.Text = "安装失败";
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