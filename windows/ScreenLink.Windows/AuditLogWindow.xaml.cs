using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ScreenLink.Windows.Core.Diagnostics;
using ScreenLink.Windows.Localization;

namespace ScreenLink.Windows
{
    /// <summary>
    /// **审计日志**窗口：谁连过这台电脑、什么时候、连了多久、配对成没成功。
    ///
    /// <para>内容直接来自 <c>%ProgramData%\ScreenLink\logs\audit-YYYYMMDD.log</c>
    /// （审计日志由 Agent / 服务在连接、配对时写入）。</para>
    ///
    /// <para>窗口是**只读**的：审计日志是证据，不该被界面改。</para>
    /// </summary>
    public partial class AuditLogWindow : Window
    {
        private readonly System.Windows.Controls.ListBox _list;
        private readonly TextBlock _status;

        public AuditLogWindow()
        {
            InitializeComponent();
            Title = Loc.Get("Audit_Window_Title");
            _list = (System.Windows.Controls.ListBox)FindName("AuditList");
            _status = (TextBlock)FindName("AuditStatus");
            Refresh();
        }

        private void Refresh()
        {
            try
            {
                var lines = ConnectionAudit.ReadRecent(1000);
                _list.Items.Clear();
                foreach (string line in lines) _list.Items.Add(line);
                if (_list.Items.Count > 0) _list.ScrollIntoView(_list.Items[_list.Items.Count - 1]);

                long bytes = ConnectionAudit.TotalBytes();
                _status.Text = Loc.Get("Audit_Status", _list.Items.Count,
                    $"{bytes / 1024.0:F1} KB");
            }
            catch (Exception ex)
            {
                _status.Text = Loc.Get("Audit_Status_Failed", ex.Message);
            }
        }

        private void OnRefresh(object sender, RoutedEventArgs e) => Refresh();

        private void OnOpenFolder(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = ConnectionAudit.LogDirectory;
                Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{dir}\"",
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this,
                    Loc.Get("Audit_OpenFolder_Failed", ex.Message),
                    Loc.Get("Audit_Window_Title"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void OnClose(object sender, RoutedEventArgs e) => Close();
    }
}
