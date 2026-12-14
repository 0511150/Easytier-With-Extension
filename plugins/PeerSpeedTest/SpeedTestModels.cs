using System.Globalization;
using EasyTierExt.Contracts.Models;
using PeerSpeedTest.Engine;

namespace PeerSpeedTest;

internal sealed class SpeedSettings
{
    /// <summary>上次选择的并发线程（弹出菜单里的勾选项 / 旧主程序选择行的默认值）。</summary>
    public int Streams { get; set; } = 8;

    public void Normalize()
    {
        if (Streams is not (1 or 8)) Streams = 8; // 旧版的 4 线程归为多线程
    }
}

/// <summary>一条测速记录（history.json）。</summary>
public sealed class HistoryEntry
{
    /// <summary>记录 id（展开详情用）；2.0.0 的旧记录没有，加载时补上。</summary>
    public string Id { get; set; } = string.Empty;
    public DateTime Time { get; set; }
    public string NetworkName { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string Ipv4 { get; set; } = string.Empty;
    public string RouteType { get; set; } = string.Empty;
    public int Streams { get; set; }
    public double? PingMs { get; set; }
    public int? PingSent { get; set; }
    public int? PingReceived { get; set; }
    public double? JitterMs { get; set; }
    /// <summary>上传最后 5 秒均值（Mbps）。</summary>
    public double? UpMbps { get; set; }
    /// <summary>下载最后 5 秒均值（Mbps）。</summary>
    public double? DownMbps { get; set; }
    public long? SentBytes { get; set; }
    public long? ReceivedBytes { get; set; }
    public string? Error { get; set; }

    /// <summary>
    /// 上传方向的实际采样 <c>[秒, Mbps]</c>（2.0.1 起保存，只保留最近 <see cref="MaxCurves"/> 条记录的曲线）。
    /// 没有采样的记录展开时只显示摘要，不生成曲线。
    /// </summary>
    public List<double[]>? UpCurve { get; set; }

    /// <summary>下载方向的实际采样 <c>[秒, Mbps]</c>。</summary>
    public List<double[]>? DownCurve { get; set; }

    /// <summary>保存曲线的最近记录条数（每条约 300 个点，history.json 不超过约 200 KB）。</summary>
    public const int MaxCurves = 30;

    /// <summary>每个方向最多保存的点数（15 秒 / 100 毫秒 = 150，留余量）。</summary>
    public const int MaxCurvePoints = 400;

    public bool HasCurve => UpCurve is { Count: > 0 } || DownCurve is { Count: > 0 };

    public static List<double[]>? ToCurve(IReadOnlyList<SpeedSample> samples) =>
        samples.Count == 0
            ? null
            : samples.Take(MaxCurvePoints).Select(s => new[] { Math.Round(s.Seconds, 2), Math.Round(s.Bps / 1e6, 3) }).ToList();

    public static IReadOnlyList<SpeedSample> FromCurve(List<double[]>? curve) =>
        curve is null ? [] : curve.Where(p => p is { Length: >= 2 }).Select(p => new SpeedSample(p[0], p[1] * 1e6)).ToList();

    public string Summary()
    {
        var parts = new List<string>();
        if (UpMbps is { } u) parts.Add($"↑ {SpeedFormat.Rate(u)}");
        if (DownMbps is { } d) parts.Add($"↓ {SpeedFormat.Rate(d)}");
        if (parts.Count == 0 && PingMs is { } p) parts.Add($"{SpeedFormat.Number(p)} ms");
        if (Error is not null) parts.Add(Error);
        return string.Join(" · ", parts);
    }
}

/// <summary>数字显示（与主程序悬停提示的规则一致：10 及以上取整，以下保留一位小数）。</summary>
public static class SpeedFormat
{
    public static string Number(double value) => UiNumberFormat.Number(value);

    public static string Rate(double mbps) =>
        Math.Round(mbps) >= 1000 ? $"{Number(mbps / 1000)} Gbps" : $"{Number(mbps)} Mbps";

    public static string Bps(double bps) => Rate(bps / 1e6);

    /// <summary>拆成数字与单位（大号数字 + 小号单位）。</summary>
    public static (string Value, string Unit) RateParts(double mbps)
    {
        string s = Rate(mbps);
        int i = s.LastIndexOf(' ');
        return i > 0 ? (s[..i], s[(i + 1)..]) : (s, string.Empty);
    }

    public static string Bytes(long bytes) => UiNumberFormat.Scaled(bytes, 1024, ["B", "KB", "MB", "GB", "TB"]);

    public static string Latency(string? raw) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms)
            ? $"{ms:0.#} ms"
            : string.IsNullOrWhiteSpace(raw) ? "-" : raw;

    public static string Route(string? routeType) => string.IsNullOrEmpty(routeType) ? "-" : routeType.ToUpperInvariant();
}
