namespace FctAggregator;

/// <summary>测量值分组统计（聚合查询产物，供漂移/CPK 纯函数消费）。</summary>
public sealed class MeasureStatsRow
{
    public string Model = "";
    public string TestName = "";
    public int N;
    public double Mean;
    public double Sigma;
    public double? Lolim;
    public double? Hilim;
    public string? Unit;
}

/// <summary>归因聚合源（SQL 产物）：全局计数 + 三维桶 + 逐小时失败数。</summary>
public sealed class AttrBucketRow
{
    public string Dim = "";
    public string Key = "";
    public long N;
    public long Fails;
    public long PanelNg;
}

public sealed class AttributionSource
{
    public long TotalN;
    public long TotalFails;
    public List<AttrBucketRow> Buckets = new();
    public Dictionary<int, long> HourlyFails = new();
}

public sealed class TesterStatsRow
{
    public string Model = "";
    public string TestName = "";
    public string Tester = "";
    public int N;
    public double Mean;
    public double Sigma;
    public double? Lolim;
    public double? Hilim;
    public string? Unit;
}
