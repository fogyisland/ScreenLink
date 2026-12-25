using System.Windows;

namespace ScreenLink.Windows
{
    /// <summary>
    /// 密码输入框（模态）。用于"设置已锁定"时索要解锁密码。
    /// </summary>
    public partial class PasswordPromptWindow : Window
    {
        /// <summary>用户输入的密码（点确定后有效）。</summary>
        public string Password { get; private set; } = "";

        public PasswordPromptWindow()
        {
            InitializeComponent();
            Loaded += (_, _) => PasswordBox.Focus();
        }

        private void OnPasswordChanged(object sender, RoutedEventArgs e)
        {
            OkButton.IsEnabled = PasswordBox.Password.Length > 0;
        }

        private void OnOk(object sender, RoutedEventArgs e)
        {
            Password = PasswordBox.Password;
            DialogResult = true;
        }

        private void OnCancel(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        /// <summary>弹窗问密码；返回 null 表示用户取消。</summary>
        public static string? Ask(Window? owner, string? message = null)
        {
            var dlg = new PasswordPromptWindow();
            if (owner is not null && owner.IsLoaded)
            {
                dlg.Owner = owner;
                dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            return dlg.ShowDialog() == true && dlg.Password.Length > 0 ? dlg.Password : null;
        }
    }
}
