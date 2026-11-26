namespace FctAggregator;

/// <summary>
/// 设备在线状态跟踪：记住每个设备「从什么时候开始是现在这个状态」，用来显示「掉线 12 分钟」。
/// 只在进程内记（重启后从第一次探测算起）；第一次看到就是掉线的，时长从那一刻算，界面写「至少」。
/// </summary>
public static class DeviceUptime
{
    private sealed class State
    {
        public bool Online;
        public DateTime Since;
        public bool SeenTransition;
    }

    private static readonly object _lock = new();
    private static readonly Dictionary<string, State> _states = new(StringComparer.OrdinalIgnoreCase);

    public static string KeyOf(DeviceInfo d) => $"{d.Type}|{d.Port}|{d.Name}";

    /// <summary>喂一次探测结果。状态变了才更新起始时间；探测里消失的设备删掉。</summary>
    public static void Observe(IEnumerable<DeviceInfo> devices, DateTime now)
    {
        lock (_lock)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in devices)
            {
                if (d.Type != "com") continue;
                var key = KeyOf(d);
                seen.Add(key);
                if (!_states.TryGetValue(key, out var s))
                    _states[key] = new State { Online = d.Online, Since = now };
                else if (s.Online != d.Online)
                {
                    s.Online = d.Online;
                    s.Since = now;
                    s.SeenTransition = true;
                }
            }
            foreach (var gone in _states.Keys.Where(k => !seen.Contains(k)).ToList())
                _states.Remove(gone);
        }
    }

    /// <summary>掉线起始时间；在线或没见过返回 null。exact=false 表示程序启动时它就已经掉线（真实时长可能更长）。</summary>
    public static (DateTime Since, bool Exact)? OfflineSince(DeviceInfo d)
    {
        lock (_lock)
        {
            if (!_states.TryGetValue(KeyOf(d), out var s) || s.Online) return null;
            return (s.Since, s.SeenTransition);
        }
    }

    /// <summary>「掉线 12 分钟」/「至少掉线 3 分钟」/「刚刚掉线」。</summary>
    public static string DescribeOffline(DeviceInfo d, DateTime now)
    {
        var off = OfflineSince(d);
        if (off == null) return "";
        var text = FormatDuration(now - off.Value.Since);
        if (text == "刚刚") return "刚刚掉线";
        return off.Value.Exact ? $"掉线 {text}" : $"至少掉线 {text}";
    }

    public static string FormatDuration(TimeSpan t)
    {
        if (t < TimeSpan.FromMinutes(1)) return "刚刚";
        if (t < TimeSpan.FromHours(1)) return $"{(int)t.TotalMinutes} 分钟";
        if (t < TimeSpan.FromDays(1)) return t.Minutes == 0 ? $"{(int)t.TotalHours} 小时" : $"{(int)t.TotalHours} 小时 {t.Minutes} 分";
        return $"{(int)t.TotalDays} 天";
    }

    public static void Reset()
    {
        lock (_lock) _states.Clear();
    }
}
