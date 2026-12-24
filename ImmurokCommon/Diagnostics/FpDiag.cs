using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ImmurokCommon.Ble;

namespace ImmurokCommon.Diagnostics;

// 指纹识别测试（固件 1.9.5+ 的诊断模式）。对齐 macOS FingerprintDiagViewModel 和
// Linux immurok-client/src/fp_diag.rs：同样的触摸，三端得出同样的结论。
//
// 诊断模式开着时设备不解锁，而是把每次触摸的结局报上来（哪一步失败、命中的槽位、
// 分数、耗时）；长按也只上报、不锁屏。设备侧 60 秒不续期自动退出，所以客户端崩了
// 也不会把触摸解锁一直关着。

/// <summary>固件对一次触摸结局的分类（FP_DIAG_*）。</summary>
public enum FpDiagOutcome : byte
{
    /// <summary>命中且分数过线。</summary>
    Match = 0,
    /// <summary>模组说命中，但分数低于固件门槛。</summary>
    BelowFloor = 1,
    /// <summary>模组搜索未命中。</summary>
    NoMatch = 2,
    /// <summary>超时没搜成；ack 是最后一次提特征失败的确认码（0x06 太乱 / 0x07 太小 / 0 没采到图）。</summary>
    NoImage = 3,
    /// <summary>传感器上电后没看到手指（一碰即走）。</summary>
    NoFinger = 4,
}

/// <summary>一次触摸上报：<c>[0x24][code][ack][slot][score:2 LE][ms:2 LE]</c>。</summary>
public readonly record struct FpDiagEvent(FpDiagOutcome Outcome, byte Ack, byte Slot, int Score, int ElapsedMs)
{
    public static bool TryParse(ReadOnlySpan<byte> data, out FpDiagEvent ev)
    {
        ev = default;
        if (data.Length != 8 || data[0] != NotifyOpcode.FpDiag || data[1] > (byte)FpDiagOutcome.NoFinger)
            return false;
        ev = new FpDiagEvent((FpDiagOutcome)data[1], data[2], data[3],
            data[4] | data[5] << 8, data[6] | data[7] << 8);
        return true;
    }
}

public enum FpDiagState { Running, Unsupported, Disconnected }

/// <summary>
/// <c>FP:DIAG</c> 流上的帧。服务端 → 客户端，一帧一条：
/// <c>STATE:RUNNING|UNSUPPORTED|DISCONNECTED</c>、<c>TOUCH:code:ack:slot:score:ms</c>（十进制）、<c>LONGPRESS</c>。
/// 与 Linux 的 <c>SUBSCRIBE:FP_DIAG</c> 行格式相同。
/// </summary>
public static class FpDiagFrame
{
    public const string LongPress = "LONGPRESS";

    public static string State(FpDiagState s) => "STATE:" + s.ToString().ToUpperInvariant();

    public static string Touch(FpDiagEvent e)
        => string.Create(CultureInfo.InvariantCulture, $"TOUCH:{(byte)e.Outcome}:{e.Ack}:{e.Slot}:{e.Score}:{e.ElapsedMs}");

    public static bool TryParseState(string frame, out FpDiagState state)
    {
        state = default;
        return frame.StartsWith("STATE:", StringComparison.Ordinal)
            && Enum.TryParse(frame.AsSpan(6), ignoreCase: true, out state)
            && Enum.IsDefined(state);
    }

    public static bool TryParseTouch(string frame, out FpDiagEvent ev)
    {
        ev = default;
        if (!frame.StartsWith("TOUCH:", StringComparison.Ordinal)) return false;
        string[] p = frame.Split(':');
        if (p.Length != 6) return false;
        const NumberStyles N = NumberStyles.None;
        var inv = CultureInfo.InvariantCulture;
        if (!byte.TryParse(p[1], N, inv, out byte code) || code > (byte)FpDiagOutcome.NoFinger
            || !byte.TryParse(p[2], N, inv, out byte ack)
            || !byte.TryParse(p[3], N, inv, out byte slot)
            || !ushort.TryParse(p[4], N, inv, out ushort score)
            || !ushort.TryParse(p[5], N, inv, out ushort ms))
            return false;
        ev = new FpDiagEvent((FpDiagOutcome)code, ack, slot, score, ms);
        return true;
    }
}

/// <summary>界面上一条记录的种类。名字即报告里的标识（camelCase 后与 macOS 的 rawValue 一致）。</summary>
public enum FpDiagKind { Match, BelowFloor, NoMatch, ImageMessy, ImageSmall, NoImage, NoFinger, LongPress }

/// <summary>种类在界面上的色调。</summary>
public enum FpDiagTone { Good, Bad, Warn, Dim }

public static class FpDiagKindExtensions
{
    public static FpDiagKind ToKind(this FpDiagEvent e) => e.Outcome switch
    {
        FpDiagOutcome.Match => FpDiagKind.Match,
        FpDiagOutcome.BelowFloor => FpDiagKind.BelowFloor,
        FpDiagOutcome.NoMatch => FpDiagKind.NoMatch,
        // ack 是模组最后一次提特征失败的确认码
        FpDiagOutcome.NoImage => e.Ack switch { 0x06 => FpDiagKind.ImageMessy, 0x07 => FpDiagKind.ImageSmall, _ => FpDiagKind.NoImage },
        _ => FpDiagKind.NoFinger,
    };

    public static bool IsTouch(this FpDiagKind k) => k != FpDiagKind.LongPress;

    /// <summary>失败发生在采图阶段（手指 / 传感器状况），而不是比对阶段。</summary>
    public static bool IsImageProblem(this FpDiagKind k)
        => k is FpDiagKind.ImageMessy or FpDiagKind.ImageSmall or FpDiagKind.NoImage or FpDiagKind.NoFinger;

    public static FpDiagTone Tone(this FpDiagKind k) => k switch
    {
        FpDiagKind.Match => FpDiagTone.Good,
        FpDiagKind.LongPress => FpDiagTone.Dim,
        FpDiagKind.BelowFloor or FpDiagKind.NoMatch => FpDiagTone.Bad,
        _ => FpDiagTone.Warn,
    };

    /// <summary>报告里的标识：match / belowFloor / noMatch / imageMessy / …（与 macOS 相同，客服只看一种格式）。</summary>
    public static string ReportKey(this FpDiagKind k)
    {
        string n = k.ToString();
        return char.ToLowerInvariant(n[0]) + n[1..];
    }

    /// <summary>文案键：diag.kind.match / diag.kind.belowFloor / …</summary>
    public static string TitleKey(this FpDiagKind k) => "diag.kind." + k.ReportKey();
}

public sealed record FpDiagRecord(DateTime Time, FpDiagKind Kind, int? Slot, int? Score, int? ElapsedMs);

public readonly record struct FpDiagSlotStat(int Slot, int Hits, int Min, int Avg, int Max);

public enum FpDiagAdvice { More, Good, Image, Template }

/// <summary>触摸记录 + 统计 + 结论 + 文本报告。最新的记录在最前。不做任何 I/O。</summary>
public sealed class FpDiagLog
{
    /// <summary>固件侧的二次分数门槛（FP_MIN_MATCH_SCORE），只用于界面标注，设备已经按它判过了。</summary>
    public bool Relaxed { get; set; }
    public int ScoreFloor => Relaxed ? 100 : 150;
    /// <summary>分数条的满刻度。R559S 的分数大致在 0–400。</summary>
    public const int ScoreScale = 400;
    /// <summary>最早带诊断模式的固件。</summary>
    public const string MinFirmware = "1.9.5";
    public const int RecordCap = 500;
    private const int MinTouchesForAdvice = 10;

    private readonly List<FpDiagRecord> _records = new();

    public IReadOnlyList<FpDiagRecord> Records => _records;
    public bool IsEmpty => _records.Count == 0;

    public void Clear() => _records.Clear();

    public FpDiagRecord AddTouch(DateTime time, FpDiagEvent e)
    {
        FpDiagKind kind = e.ToKind();
        // 槽位和分数只有模组认出了槽位才有意义
        bool scored = kind is FpDiagKind.Match or FpDiagKind.BelowFloor;
        return Add(new FpDiagRecord(time, kind, scored ? e.Slot : null, scored ? e.Score : null, e.ElapsedMs));
    }

    public FpDiagRecord AddLongPress(DateTime time) => Add(new FpDiagRecord(time, FpDiagKind.LongPress, null, null, null));

    private FpDiagRecord Add(FpDiagRecord r)
    {
        _records.Insert(0, r);
        if (_records.Count > RecordCap) _records.RemoveRange(RecordCap, _records.Count - RecordCap);
        return r;
    }

    public int Touches => _records.Count(r => r.Kind.IsTouch());
    public int Matches => _records.Count(r => r.Kind == FpDiagKind.Match);

    /// <summary>整数百分比（四舍五入）；还没有触摸时为 null。</summary>
    public int? SuccessRate
    {
        get
        {
            int total = Touches;
            return total == 0 ? null : (int)Math.Round(Matches * 100.0 / total, MidpointRounding.AwayFromZero);
        }
    }

    public int? AverageScore => Average(_records.Where(r => r.Kind == FpDiagKind.Match).Select(r => r.Score));
    public int? AverageMatchMs => Average(_records.Where(r => r.Kind == FpDiagKind.Match).Select(r => r.ElapsedMs));

    private static int? Average(IEnumerable<int?> values)
    {
        int sum = 0, n = 0;
        foreach (int? v in values)
            if (v is { } x) { sum += x; n++; }
        return n == 0 ? null : sum / n;
    }

    /// <summary>模组认出来的每个槽位的分数分布（含分数没过线的那些），按槽位排序。</summary>
    public IReadOnlyList<FpDiagSlotStat> SlotStats => _records
        .Where(r => r.Slot is not null && r.Score is not null)
        .GroupBy(r => r.Slot!.Value)
        .OrderBy(g => g.Key)
        .Select(g =>
        {
            var scores = g.Select(r => r.Score!.Value).ToList();
            return new FpDiagSlotStat(g.Key, scores.Count, scores.Min(), scores.Sum() / scores.Count, scores.Max());
        })
        .ToList();

    /// <summary>各失败原因的次数，多的在前；次数相同按枚举顺序。</summary>
    public IReadOnlyList<(FpDiagKind Kind, int Count)> FailureCounts => _records
        .Where(r => r.Kind.IsTouch() && r.Kind != FpDiagKind.Match)
        .GroupBy(r => r.Kind)
        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
        .Select(g => (g.Key, g.Count()))
        .ToList();

    public FpDiagAdvice Advice
    {
        get
        {
            if (Touches < MinTouchesForAdvice || SuccessRate is not { } rate) return FpDiagAdvice.More;
            if (rate >= 90) return FpDiagAdvice.Good;
            var failed = _records.Where(r => r.Kind.IsTouch() && r.Kind != FpDiagKind.Match).ToList();
            int image = failed.Count(r => r.Kind.IsImageProblem());
            return image * 2 >= failed.Count ? FpDiagAdvice.Image : FpDiagAdvice.Template;
        }
    }

    /// <summary>
    /// 给客服的纯文本报告，固定英文。只带槽位编号。<paramref name="header"/> 是
    /// <c>app … / firmware … / &lt;系统&gt;</c> 那一行。
    /// </summary>
    public string Report(string header)
    {
        var inv = CultureInfo.InvariantCulture;
        var lines = new List<string>
        {
            "immurok fingerprint test",
            header,
            $"touches {Touches}, matched {Matches}" + (SuccessRate is { } rate ? $" ({rate}%)" : ""),
            $"avg score {AverageScore?.ToString(inv) ?? "-"}, avg match time "
                + (AverageMatchMs is { } ms ? $"{ms} ms" : "-") + $", score floor {ScoreFloor}",
        };
        foreach (var s in SlotStats)
            lines.Add($"slot {s.Slot}: hits {s.Hits}, score min/avg/max {s.Min}/{s.Avg}/{s.Max}");
        foreach (var (kind, count) in FailureCounts)
            lines.Add($"{kind.ReportKey()}: {count}");
        lines.Add("--");
        for (int i = _records.Count - 1; i >= 0; i--)
        {
            FpDiagRecord r = _records[i];
            string line = r.Time.ToString("HH:mm:ss", inv) + " " + r.Kind.ReportKey();
            if (r.Slot is { } slot) line += $" slot={slot}";
            if (r.Score is { } score) line += $" score={score}";
            if (r.ElapsedMs is { } t) line += $" {t}ms";
            lines.Add(line);
        }
        return string.Join("\n", lines);
    }

    /// <summary>设备固件（3 段或 4 段版本号）是否带诊断模式。</summary>
    public static bool SupportedBy(string? firmware)
    {
        if (string.IsNullOrWhiteSpace(firmware)) return false;
        string[] p = firmware.Trim().TrimStart('v', 'V').Split('.');
        if (p.Length < 3) return false;
        return Version.TryParse(string.Join('.', p.Take(3)), out Version? dev)
            && dev >= Version.Parse(MinFirmware);
    }
}
