using System;
using System.Linq;
using ImmurokCommon.Diagnostics;
using Xunit;

namespace ImmurokTests;

/// <summary>
/// 指纹识别测试的帧解析、统计和结论。规则对齐 macOS FingerprintDiagViewModel
/// 与 Linux immurok-client/src/fp_diag.rs，三端要从同样的触摸得出同样的结论。
/// </summary>
public class FpDiagTests
{
    [Fact]
    public void ScoreFloorTracksDeviceSettingInReport()
    {
        var log = new FpDiagLog { Relaxed = true };
        Assert.Equal(100, log.ScoreFloor);
        Assert.Contains("score floor 100", log.Report("h"));
        log.Relaxed = false;
        Assert.Equal(150, log.ScoreFloor);
        Assert.Contains("score floor 150", log.Report("h"));
    }

    private static readonly DateTime T0 = new(2026, 12, 13, 22, 31, 40);

    private static FpDiagEvent Ev(FpDiagOutcome o, byte ack = 0, byte slot = 0, int score = 0, int ms = 0)
        => new(o, ack, slot, score, ms);

    private static FpDiagLog LogWith(int matches, int tooShort, int low)
    {
        var log = new FpDiagLog();
        for (int i = 0; i < matches; i++) log.AddTouch(T0, Ev(FpDiagOutcome.Match, score: 240, ms: 500));
        for (int i = 0; i < tooShort; i++) log.AddTouch(T0, Ev(FpDiagOutcome.NoFinger, ms: 180));
        for (int i = 0; i < low; i++) log.AddTouch(T0, Ev(FpDiagOutcome.BelowFloor, score: 90, ms: 510));
        return log;
    }

    [Fact]
    public void Parses_a_match_notification()
    {
        // score 238 = 0x00EE, 503 ms = 0x01F7
        Assert.True(FpDiagEvent.TryParse(new byte[] { 0x24, 0, 0, 1, 0xEE, 0x00, 0xF7, 0x01 }, out var e));
        Assert.Equal(new FpDiagEvent(FpDiagOutcome.Match, 0, 1, 238, 503), e);
    }

    [Fact]
    public void Rejects_other_frames()
    {
        Assert.False(FpDiagEvent.TryParse(new byte[] { 0x24, 0, 0, 1, 0, 0, 0 }, out _));
        Assert.False(FpDiagEvent.TryParse(new byte[] { 0x21, 0, 0, 1, 0, 0, 0, 0 }, out _));
        Assert.False(FpDiagEvent.TryParse(new byte[] { 0x24, 9, 0, 1, 0, 0, 0, 0 }, out _));
    }

    [Fact]
    public void Frames_round_trip()
    {
        var touch = Ev(FpDiagOutcome.NoImage, ack: 7, ms: 1840);
        Assert.Equal("TOUCH:3:7:0:0:1840", FpDiagFrame.Touch(touch));
        Assert.True(FpDiagFrame.TryParseTouch(FpDiagFrame.Touch(touch), out var back));
        Assert.Equal(touch, back);

        foreach (FpDiagState s in Enum.GetValues<FpDiagState>())
        {
            Assert.True(FpDiagFrame.TryParseState(FpDiagFrame.State(s), out var parsed));
            Assert.Equal(s, parsed);
        }
        Assert.Equal("STATE:RUNNING", FpDiagFrame.State(FpDiagState.Running));
    }

    [Theory]
    [InlineData("ERROR:CALLER_NOT_TRUSTED")]
    [InlineData("TOUCH:0:0:1")]
    [InlineData("TOUCH:7:0:1:2:3")]
    [InlineData("TOUCH:0:0:1:-2:3")]
    [InlineData("STATE:7")]
    [InlineData("STATE:BOGUS")]
    public void Junk_frames_are_ignored(string frame)
    {
        Assert.False(FpDiagFrame.TryParseTouch(frame, out _));
        Assert.False(FpDiagFrame.TryParseState(frame, out _));
    }

    [Fact]
    public void No_image_ack_picks_the_reason()
    {
        Assert.Equal(FpDiagKind.ImageMessy, Ev(FpDiagOutcome.NoImage, ack: 0x06).ToKind());
        Assert.Equal(FpDiagKind.ImageSmall, Ev(FpDiagOutcome.NoImage, ack: 0x07).ToKind());
        Assert.Equal(FpDiagKind.NoImage, Ev(FpDiagOutcome.NoImage).ToKind());
    }

    [Fact]
    public void Unmatched_touches_carry_no_slot_or_score()
    {
        var log = new FpDiagLog();
        var r = log.AddTouch(T0, Ev(FpDiagOutcome.NoMatch, ack: 9, ms: 620));
        Assert.Null(r.Slot);
        Assert.Null(r.Score);
        Assert.Equal(620, r.ElapsedMs);
        Assert.Empty(log.SlotStats);
    }

    [Fact]
    public void Stats_for_a_mixed_session()
    {
        // 24 次里 19 次成功 = 79%
        var log = LogWith(19, 2, 3);
        Assert.Equal(24, log.Touches);
        Assert.Equal(79, log.SuccessRate);
        Assert.Equal(240, log.AverageScore);
        Assert.Equal(500, log.AverageMatchMs);
        Assert.Equal(new[] { (FpDiagKind.BelowFloor, 3), (FpDiagKind.NoFinger, 2) }, log.FailureCounts);
        Assert.Equal(new FpDiagSlotStat(0, 22, 90, 219, 240), Assert.Single(log.SlotStats));
        Assert.Equal(FpDiagAdvice.Template, log.Advice);
    }

    [Fact]
    public void Long_press_is_not_a_touch()
    {
        var log = LogWith(1, 0, 0);
        log.AddLongPress(T0);
        Assert.Equal(1, log.Touches);
        Assert.Equal(100, log.SuccessRate);
        Assert.Equal(FpDiagKind.LongPress, log.Records[0].Kind);
    }

    [Fact]
    public void Advice_thresholds()
    {
        Assert.Equal(FpDiagAdvice.More, new FpDiagLog().Advice);
        Assert.Equal(FpDiagAdvice.More, LogWith(9, 0, 0).Advice);
        Assert.Equal(FpDiagAdvice.Good, LogWith(10, 0, 0).Advice);
        Assert.Equal(FpDiagAdvice.Good, LogWith(9, 1, 0).Advice);
        Assert.Equal(FpDiagAdvice.Image, LogWith(6, 3, 1).Advice);
        // 一半一半算采图问题，和 macOS 一致
        Assert.Equal(FpDiagAdvice.Image, LogWith(6, 2, 2).Advice);
        Assert.Equal(FpDiagAdvice.Template, LogWith(6, 1, 3).Advice);
    }

    [Fact]
    public void Keeps_only_the_newest_records()
    {
        var log = new FpDiagLog();
        for (int i = 0; i < FpDiagLog.RecordCap + 20; i++)
            log.AddTouch(T0, Ev(FpDiagOutcome.Match, score: i, ms: 1));
        Assert.Equal(FpDiagLog.RecordCap, log.Records.Count);
        Assert.Equal(FpDiagLog.RecordCap + 19, log.Records[0].Score);
    }

    [Fact]
    public void Report_is_oldest_first_and_matches_the_other_apps()
    {
        var log = new FpDiagLog();
        log.AddTouch(T0, Ev(FpDiagOutcome.NoFinger, ms: 182));
        log.AddTouch(T0.AddSeconds(2), Ev(FpDiagOutcome.Match, slot: 1, score: 238, ms: 503));
        log.AddLongPress(T0.AddSeconds(4));
        Assert.Equal(string.Join("\n",
            "immurok fingerprint test",
            "app 0.7.9 / firmware 1.9.5 / Windows",
            "touches 2, matched 1 (50%)",
            "avg score 238, avg match time 503 ms, score floor 150",
            "slot 1: hits 1, score min/avg/max 238/238/238",
            "noFinger: 1",
            "--",
            "22:31:40 noFinger 182ms",
            "22:31:42 match slot=1 score=238 503ms",
            "22:31:44 longPress"),
            log.Report("app 0.7.9 / firmware 1.9.5 / Windows"));
    }

    [Fact]
    public void Empty_report_uses_dashes()
    {
        string report = new FpDiagLog().Report("h");
        Assert.Contains("touches 0, matched 0\n", report);
        Assert.Contains("avg score -, avg match time -, score floor 150", report);
    }

    [Theory]
    [InlineData("1.9.5", true)]
    [InlineData("1.9.5.1f0", true)] // 服务端给的是 a.b.c.<build 十六进制>
    [InlineData("1.10.0", true)]
    [InlineData("1.9.4.7a", false)]
    [InlineData("-", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Firmware_gate(string? firmware, bool expected)
        => Assert.Equal(expected, FpDiagLog.SupportedBy(firmware));

    [Fact]
    public void Kind_keys_match_the_string_tables()
    {
        Assert.Equal("diag.kind.belowFloor", FpDiagKind.BelowFloor.TitleKey());
        Assert.Equal("longPress", FpDiagKind.LongPress.ReportKey());
        Assert.Equal(8, Enum.GetValues<FpDiagKind>().Select(k => k.TitleKey()).Distinct().Count());
    }
}
