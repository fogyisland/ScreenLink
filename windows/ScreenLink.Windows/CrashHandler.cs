using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ScreenLink.Windows.Core.Diagnostics;
using ScreenLink.Windows.Localization;

namespace ScreenLink.Windows;

/// <summary>
/// 全局异常兜底（界面进程）。
///
/// ⚠️ 为什么必须有（实测踩过）：以前整个 WPF 界面**没有任何全局 handler** ——
///    界面上任何一处抛异常（XAML 里的事件处理器、后台线程、没 await 的 Task）
///    都是「窗口直接消失、进程静默退出」，托盘图标也没了。
///    用户看到的现象是"程序自己关了"，日志目录里**一条记录都没有**
///    （界面只把日志显示在屏幕上，从来不落盘）。
///
/// 三条兜底：
///   1. <see cref="DispatcherUnhandledException"/> —— UI 线程的异常。
///      记日志 + 提示用户；**默认继续运行**（用户点掉提示后界面还能用）。
///      但短时间内连续崩太多次就判定"状态已经坏了" → 直接退出，
///      免得变成一个每秒弹一次框的死循环。
///   2. <see cref="AppDomain.UnhandledException"/> —— 非 UI 线程的异常。
///      这条**改不了命运**（进程马上就死），只求把现场写进文件。
///   3. <see cref="TaskScheduler.UnobservedTaskException"/> —— 后台任务里
///      忘了 await 的异常。默认会把整个进程的未观察异常计数推高，
///      在 .NET Core 下不致命但会静默丢失 → 记下来并标记为已观察。
///
/// 另外：崩溃日志写到**日志目录**（和服务/代理同一个地方），
/// 这样用户在「打开日志目录」里就能看到，界面的日志区也会把它读进来。
/// </summary>
internal static class CrashHandler
{
    /// <summary>60 秒内 UI 线程崩超过这么多次，就不再"继续运行"了。</summary>
    private const int MaxUiCrashesPerWindow = 5;
    private static readonly TimeSpan CrashWindow = TimeSpan.FromSeconds(60);

    private static LogFileWriter? _log;
    private static readonly object _gate = new();
    private static int _uiCrashes;
    private static long _windowStart = Environment.TickCount64;

    /// <summary>挂上三个 handler。必须在 <c>OnStartup</c> 最开头调用。</summary>
    public static void Install(global::System.Windows.Application app)
    {
        try
        {
            app.DispatcherUnhandledException += OnDispatcherException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
            app.Exit += (_, _) => Flush();
        }
        catch
        {
            // 挂 handler 都失败的话，程序已经没有救 —— 但不能在这里再抛
        }
    }

    // ---------- ① UI 线程 ----------

    private static void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // ⚠️ 整个 handler 必须自保：兜底代码抛异常是最糟的情况
        //    （用户看不到提示，异常还会盖掉原始异常）。这里任何意外都吞掉，
        //    并尽量把原始异常写进文件。
        try
        {
            string detail;
            try { detail = Describe(e.Exception); }
            catch { detail = "(异常描述失败) " + e.Exception?.GetType().Name; }

            WriteLog("UI 线程异常", detail);

            bool tooMany;
            lock (_gate)
            {
                long now = Environment.TickCount64;
                if (now - _windowStart > CrashWindow.TotalMilliseconds)
                {
                    _windowStart = now;
                    _uiCrashes = 0;
                }
                _uiCrashes++;
                tooMany = _uiCrashes > MaxUiCrashesPerWindow;
            }

            if (tooMany)
            {
                // 状态已经坏了（同一个异常每秒弹一次框）→ 不再继续
                e.Handled = true;
                TryShowMessage(
                    SafeText("UI_Crash_TooMany", _uiCrashes, LogDirectory()),
                    SafeText("UI_Crash_Title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                ShutdownSafely(exitCode: 1);
                return;
            }

            // 默认继续：用户关掉提示后界面还能用（大多数异常只是某个操作失败）
            e.Handled = true;
            TryShowMessage(
                SafeText("UI_Crash_Message", detail, LogDirectory()),
                SafeText("UI_Crash_Title"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch (Exception inner)
        {
            // 连兜底都崩了 —— 至少标记已处理，别让它再往外冒
            try { e.Handled = true; } catch { }
            try { Debug.WriteLine("CrashHandler 自身失败: " + inner); } catch { }
        }
    }

    // ---------- ② 非 UI 线程（进程必然结束）----------

    private static void OnDomainException(object sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            string detail = e.ExceptionObject is Exception ex
                ? Describe(ex)
                : (e.ExceptionObject?.ToString() ?? "(无异常对象)");
            WriteLog(e.IsTerminating ? "后台线程异常（进程即将退出）" : "后台线程异常", detail);
        }
        catch (Exception inner)
        {
            try { Debug.WriteLine("CrashHandler(AppDomain) 自身失败: " + inner); } catch { }
        }
    }

    // ---------- ③ 未观察的 Task 异常 ----------

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try
        {
            WriteLog("未观察的任务异常", Describe(e.Exception));
        }
        catch (Exception inner)
        {
            try { Debug.WriteLine("CrashHandler(Task) 自身失败: " + inner); } catch { }
        }
        finally
        {
            // 标记为已观察：不让它继续累积（.NET Core 下不会杀进程，但会静默丢失）
            try { e.SetObserved(); } catch { }
        }
    }

    // ---------- 落盘 ----------

    /// <summary>
    /// 安全取文案：<see cref="Loc"/> 在异常路径上**也可能失败**
    /// （资源文件读不出、System.Text.Json 版本冲突、初始化没跑完…）——
    /// 兜底代码自己抛异常是最糟的情况：用户什么提示都看不到，
    /// 而且异常会盖掉原始异常。
    /// </summary>
    private static string SafeText(string key, params object?[] args)
    {
        try
        {
            return args.Length == 0 ? Loc.Get(key) : Loc.Get(key, args);
        }
        catch
        {
            return key;   // 退化成 key 本身，至少不会崩
        }
    }

    private static void WriteLog(string kind, string detail)
    {
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {kind}: {detail}";
        try
        {
            // 界面进程的日志前缀用 ui；和 agent / screenlink 一起淘汰。
            _log ??= new LogFileWriter(LogDirectory(), "ui", new[] { "ui", "agent", "screenlink" });
            _log.Open();
            _log.Write(line);
        }
        catch
        {
            // 写日志失败就算了 —— 但至少要留个痕迹
            Debug.WriteLine(line);
        }

        try { Debug.WriteLine(line); } catch { }
    }

    private static void Flush()
    {
        try { _log?.Close(); } catch { }
        _log = null;
    }

    /// <summary>
    /// 异常摘要：类型 + 消息 + 关键栈帧（不超过 5 帧，避免把日志刷满）。
    /// </summary>
    private static string Describe(Exception? ex)
    {
        if (ex is null) return "(无异常)";

        var sb = new System.Text.StringBuilder();
        int depth = 0;
        Exception? cur = ex;
        while (cur is not null && depth < 4)
        {
            if (depth > 0)
            {
                sb.Append(" ← ").Append(cur.GetType().Name).Append(": ").Append(cur.Message);
            }
            else
            {
                sb.Append(cur.GetType().FullName).Append(": ").Append(cur.Message);
            }
            cur = cur.InnerException;
            depth++;
        }

        sb.AppendLine();
        // 只取前 5 帧：完整栈写进日志也就几百行，用户看不懂还占地方
        string[] frames = (ex.StackTrace ?? "").Split('\n');
        int n = 0;
        foreach (string frame in frames)
        {
            string f = frame.Trim();
            if (f.Length == 0) continue;
            sb.Append("  ").AppendLine(f);
            if (++n >= 5) break;
        }

        return sb.ToString().TrimEnd();
    }

    private static string LogDirectory()
    {
        try { return LogPaths.Directory; }
        catch { return "(未知)"; }
    }

    private static void TryShowMessage(string text, string caption, MessageBoxButton buttons, MessageBoxImage icon)
    {
        try
        {
            Window? owner = null;
            try
            {
                if (global::System.Windows.Application.Current?.MainWindow is { IsVisible: true } mw) owner = mw;
            }
            catch { }

            if (owner is not null)
                global::System.Windows.MessageBox.Show(owner, text, caption, buttons, icon);
            else
                global::System.Windows.MessageBox.Show(text, caption, buttons, icon);
        }
        catch
        {
            // 连弹框都弹不出来（比如消息循环已经死了）→ 只能靠日志
        }
    }

    private static void ShutdownSafely(int exitCode)
    {
        try
        {
            // 先落盘再退：异常之后 Dispatcher 可能下一拍就死
            Flush();
            Environment.Exit(exitCode);
        }
        catch
        {
            // 最后手段
        }
    }
}
