using System;
using System.Windows;
using ScreenLink.Windows.Core.Configuration;
using ScreenLink.Windows.Localization;

namespace ScreenLink.Windows
{
    /// <summary>
    /// 「设置锁」管理窗口：设置 / 修改 / 移除"配置密码"。
    ///
    /// <para><b>它防的是什么</b>：任何本机登录用户双击 ScreenLink.exe 都能打开界面。
    /// 配了锁之后，别人改了设置也**保存不进去**（要密码），
    /// 而且配置目录本身的写权限也只给拥有者（服务端 ACL 管着）。</para>
    ///
    /// <para>⚠️ 只有**拥有者**能开这个窗口改锁（<see cref="UiLock.IsOwner"/>）。</para>
    /// </summary>
    public partial class UiLockWindow : Window
    {
        public UiLockWindow()
        {
            InitializeComponent();
            RefreshStatus();
        }

        private void RefreshStatus()
        {
            bool owner = UiLock.IsOwner;
            bool locked = UiLock.IsEnabled;

            StatusText.Text = locked
                ? Loc.Get("Lock_Status_Locked")
                : Loc.Get("Lock_Status_Open");

            OwnerText.Text = owner
                ? Loc.Get("Lock_Owner_You")
                : Loc.Get("Lock_Owner_Other");

            ApplyButton.IsEnabled = owner;
            ClearButton.IsEnabled = owner && locked;
            PasswordBox.IsEnabled = owner;
        }

        private void OnApply(object sender, RoutedEventArgs e)
        {
            ErrorText.Visibility = Visibility.Collapsed;
            string pwd = PasswordBox.Password;
            if (pwd.Length < 4)
            {
                ErrorText.Text = Loc.Get("Lock_Err_TooShort");
                ErrorText.Visibility = Visibility.Visible;
                return;
            }

            // ⚠️ 已经设过锁 → 改密码前**必须先输入当前密码**：
            //    配置是用旧密钥加密的，不解开就换密钥 = 谁都解不开（配置报废）。
            if (UiLock.IsEnabled && !UiLock.IsUnlocked)
            {
                string? old = PasswordPromptWindow.Ask(this, Loc.Get("Lock_Change_AskOldPwd"));
                if (old is null) return;
                if (!UiLock.Verify(old))
                {
                    ErrorText.Text = Loc.Get("Lock_Err_OldPwdWrong");
                    ErrorText.Visibility = Visibility.Visible;
                    return;
                }
            }

            if (!UiLock.Set(pwd))
            {
                // 把真实原因带出来（"磁盘满 / 文件被占用 / 权限不够"…），
                // 只报一句"设置失败"用户完全没法判断该做什么。
                ErrorText.Text = Loc.Get("Lock_Err_SetFailed") +
                    (UiLock.LastError.Length > 0 ? "：" + UiLock.LastError : "");
                ErrorText.Visibility = Visibility.Visible;
                return;
            }

            PasswordBox.Clear();
            RefreshStatus();
            System.Windows.MessageBox.Show(this, Loc.Get("Lock_Msg_SetOk"), Loc.Get("Lock_Window_Title"),
                MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void OnClear(object sender, RoutedEventArgs e)
        {
            ErrorText.Visibility = Visibility.Collapsed;

            // ⚠️ 移除锁**必须**输入当前密码：
            //    配置是用「密码派生的密钥」加密的，没有密码就解不开 ——
            //    解不开还硬删锁文件 = 配置从此谁都读不了（服务/代理也读不了）。
            string? pwd = PasswordPromptWindow.Ask(this, Loc.Get("Lock_Clear_AskPwd"));
            if (pwd is null) return;

            if (!UiLock.Clear(pwd))
            {
                ErrorText.Text = Loc.Get("Lock_Err_ClearFailed") +
                    (UiLock.LastError.Length > 0 ? "：" + UiLock.LastError : "");
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
            RefreshStatus();
        }

        private void OnClose(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
