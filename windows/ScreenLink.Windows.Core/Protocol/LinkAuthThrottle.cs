namespace ScreenLink.Windows.Core.Protocol;

/// <summary>
/// 在线尝试次数限制（防暴力猜配对码）。
///
/// 配对码只有 6 位数字（约 20 bit），如果对手能一直试，几小时就穷举完了。
/// 所以同一个 `deviceId`（**电脑标识**，来自平板握手时带的 deviceId）连续失败时
/// **逐次拉长间隔**，超过 <see cref="HardLockAfter"/> 次直接锁 <see cref="HardLockMs"/>。
///
/// ⚠️ 这是**纯逻辑**，不起定时器也不用真实时钟 —— 时间来源由构造参数注入，
///    单测能精确控制"过了多久"，不用 sleep。
///
/// ⚠️ 必须与 Android 侧 `LinkAuthThrottle.kt` 的**语义**一致（间隔序列、阈值）。
///    两端各限各的，不共享状态。
/// </summary>
public sealed class LinkAuthThrottle
{
    /// <summary>
    /// 连续失败 1..7 次后的等待时间：1s, 2s, 4s, 8s, 16s, 30s, 30s。
    ///
    /// 前几次很短，因为用户手输错了要能立刻改（打错一位太常见）；
    /// 从第 6 次开始封顶 30s —— 再长就变成"用户以为程序坏了"。
    /// </summary>
    private static readonly TimeSpan[] DelaySteps =
    {
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(30),
    };

    /// <summary>连续失败到这个次数 → 硬锁。</summary>
    public const int HardLockAfter = 8;

    /// <summary>硬锁时长（15 分钟）。</summary>
    public static readonly TimeSpan HardLockMs = TimeSpan.FromMinutes(15);

    private sealed class Record
    {
        public int ConsecutiveFailures;
        public DateTime AllowedAt = DateTime.MinValue;
        public DateTime LockedUntil = DateTime.MinValue;
    }

    private readonly Dictionary<string, Record> _records = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTime> _now;
    private readonly object _lock = new();

    /// <param name="now">时间来源。默认 <see cref="DateTime.UtcNow"/>，单测可注入假时钟。</param>
    public LinkAuthThrottle(Func<DateTime>? now = null)
    {
        _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>这台电脑现在被锁着吗（且锁还没到期）。</summary>
    public bool IsLocked(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return false;

        lock (_lock)
        {
            if (!_records.TryGetValue(deviceId, out Record? r)) return false;

            DateTime t = _now();
            if (r.LockedUntil > t) return true;

            if (r.LockedUntil != DateTime.MinValue && r.LockedUntil <= t)
            {
                // 硬锁过期 → **不清零**，只保留 1 次失败计数。
                // 清零等于白送对手又 8 次机会；留 1 次让它下一次失败立刻重新进入退避。
                r.LockedUntil = DateTime.MinValue;
                r.ConsecutiveFailures = 1;
                r.AllowedAt = t + DelayForFailure(1);
            }

            return false;
        }
    }

    /// <summary>还要等多久才能再试（<see cref="TimeSpan.Zero"/> = 现在就可以）。</summary>
    public TimeSpan DelayFor(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return TimeSpan.Zero;

        lock (_lock)
        {
            if (!_records.TryGetValue(deviceId, out Record? r)) return TimeSpan.Zero;

            DateTime t = _now();
            if (r.LockedUntil > t) return r.LockedUntil - t;

            TimeSpan wait = r.AllowedAt - t;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// 记一次失败（调用方应当在**验完 MAC 之后**调，成功就走 <see cref="RecordSuccess"/>）。
    /// </summary>
    public void RecordFailure(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return;

        DateTime t = _now();
        lock (_lock)
        {
            if (!_records.TryGetValue(deviceId, out Record? r))
            {
                r = new Record();
                _records[deviceId] = r;
            }

            r.ConsecutiveFailures++;
            if (r.ConsecutiveFailures >= HardLockAfter)
                r.LockedUntil = t + HardLockMs;
            else
                r.AllowedAt = t + DelayForFailure(r.ConsecutiveFailures);
        }
    }

    /// <summary>
    /// 记一次成功 → 全部清零。
    ///
    /// 必须真的清掉记录（而不是只把计数归零）：用户配对成功后，
    /// 之前的失败历史没有任何价值，留着只会让下一次改码时白等。
    /// </summary>
    public void RecordSuccess(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return;
        lock (_lock) _records.Remove(deviceId);
    }

    /// <summary>清掉所有状态（改了配对码 / 用户手动重试时用）。</summary>
    public void Clear()
    {
        lock (_lock) _records.Clear();
    }

    /// <summary>第 n 次连续失败后要等多久（n 从 1 开始，超出序列就取最后一个）。</summary>
    private static TimeSpan DelayForFailure(int n)
    {
        if (n <= 0) return TimeSpan.Zero;
        return n <= DelaySteps.Length ? DelaySteps[n - 1] : DelaySteps[^1];
    }
}
