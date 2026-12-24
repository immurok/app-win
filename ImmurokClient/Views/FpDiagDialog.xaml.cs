using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Threading;
using ImmurokClient.Helpers;
using ImmurokClient.Localization;
using ImmurokClient.Services;
using ImmurokCommon.Diagnostics;
using ImmurokCommon.Protocol;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace ImmurokClient.Views;

/// <summary>
/// 指纹识别测试窗（固件 1.9.5+），对齐 macOS 的 FingerprintDiagSheet。
///
/// <para>窗口开着期间设备处于诊断模式：每次触摸把结局报上来（哪一步失败、命中的槽位、分数、耗时），
/// 不解锁；长按只在这里显示，不锁屏。这里统计成功率并给出失败原因分布，用来分清识别率低
/// 是采图、模板还是门槛的问题。</para>
///
/// <para>诊断模式跟 <c>FP:DIAG</c> 那条管道连接同生共死：关窗即断开，服务端随即让设备退出。</para>
/// </summary>
public partial class FpDiagDialog : FluentWindow
{
    private static string T(string k, params object[] a) => Loc.Instance.T(k, a);

    private const byte SwitchSlot = 5;

    private readonly FpDiagLog _log = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly string _reportHeader;
    private readonly DispatcherTimer _copiedTimer = new() { Interval = TimeSpan.FromMilliseconds(1500) };

    private FpDiagDialog(string firmware)
    {
        InitializeComponent();
        _reportHeader = $"app {AboutPage.AppVersion} / firmware {firmware} / {Environment.OSVersion.VersionString}";
        SlotsTitle.Text = T("diag.slots", _log.ScoreFloor);
        _copiedTimer.Tick += (_, _) =>
        {
            _copiedTimer.Stop();
            CopyBtn.Content = T("diag.copy");
        };
        Loaded += async (_, _) => await RunStreamAsync();
        Refresh();
    }

    /// <summary>弹出测试窗，关闭后返回。<paramref name="firmware"/> 只用于报告抬头。</summary>
    public static void Show(System.Windows.Window? owner, string firmware)
    {
        var dlg = new FpDiagDialog(firmware);
        if (owner is not null) dlg.Owner = owner;
        else dlg.WindowStartupLocation = System.Windows.WindowStartupLocation.CenterScreen;
        dlg.ShowDialog();
    }

    private static string SlotName(int slot) => slot == SwitchSlot ? T("fp.switch") : T("msg.fp.slot", slot);

    // ---- 流 ----

    private async Task RunStreamAsync()
    {
        _log.Relaxed = await AppServices.Pipe.GetFpRelaxedAsync(_cts.Token) == true;
        if (_cts.IsCancellationRequested) return;
        SlotsTitle.Text = T("diag.slots", _log.ScoreFloor);
        string? end = await AppServices.Pipe.FpDiagStreamAsync(
            frame => Dispatcher.BeginInvoke(() => OnFrame(frame)), _cts.Token);
        if (end is null || _cts.IsCancellationRequested) return; // 自己关的
        ShowNotice(end switch
        {
            var s when s.Contains("NOSERVICE") || s.Contains("DISCONNECTED") => T("common.no_service_resp"),
            var s when s.Contains("NOT_CONNECTED") => T("common.dev_disconnected"),
            _ => T("common.op_fail", end),
        });
    }

    private void OnFrame(string frame)
    {
        if (_cts.IsCancellationRequested) return;
        if (FpDiagFrame.TryParseState(frame, out FpDiagState state))
        {
            ShowNotice(state switch
            {
                FpDiagState.Unsupported => T("diag.unsupported"),
                FpDiagState.Disconnected => T("common.dev_disconnected"),
                _ => null,
            });
            return;
        }

        FpDiagRecord record;
        if (FpDiagFrame.TryParseTouch(frame, out FpDiagEvent ev)) record = _log.AddTouch(DateTime.Now, ev);
        else if (frame == FpDiagFrame.LongPress) record = _log.AddLongPress(DateTime.Now);
        else return;

        LogPanel.Children.Insert(0, BuildRecordRow(record));
        while (LogPanel.Children.Count > FpDiagLog.RecordCap)
            LogPanel.Children.RemoveAt(LogPanel.Children.Count - 1);
        Refresh();
    }

    private void ShowNotice(string? text)
    {
        NoticeText.Text = text ?? "";
        NoticeText.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---- 渲染 ----

    private static string ToneBrush(FpDiagTone tone) => tone switch
    {
        FpDiagTone.Good => Ui.Success,
        FpDiagTone.Bad => Ui.Critical,
        FpDiagTone.Warn => Ui.Caution,
        _ => Ui.Tertiary,
    };

    private static Ellipse Dot(FpDiagTone tone)
    {
        var dot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
        dot.SetResourceReference(Shape.FillProperty, ToneBrush(tone));
        return dot;
    }

    private static TextBlock Cell(string text, string style = "Caption", HorizontalAlignment align = HorizontalAlignment.Left)
    {
        TextBlock t = Ui.Text(text, style);
        t.TextWrapping = TextWrapping.NoWrap;
        t.TextTrimming = TextTrimming.CharacterEllipsis;
        t.VerticalAlignment = VerticalAlignment.Center;
        t.HorizontalAlignment = align;
        return t;
    }

    private static T At<T>(T element, int column) where T : UIElement
    {
        Grid.SetColumn(element, column);
        return element;
    }

    /// <summary>根据记录重算所有统计。</summary>
    private void Refresh()
    {
        TouchesText.Text = _log.Touches.ToString();
        int? rate = _log.SuccessRate;
        RateText.Text = rate is { } r ? $"{r}%" : "-";
        // 次数太少不下判断：数字不着色。
        string rateBrush = rate is { } v && _log.Touches >= 5
            ? (v >= 90 ? Ui.Success : v >= 70 ? Ui.Caution : Ui.Critical)
            : Ui.Primary;
        RateText.SetResourceReference(TextBlock.ForegroundProperty, rateBrush);
        ScoreText.Text = _log.AverageScore?.ToString() ?? "-";
        TimeText.Text = _log.AverageMatchMs is { } ms ? $"{ms} ms" : "-";
        AdviceText.Text = T(_log.Advice switch
        {
            FpDiagAdvice.Good => "diag.advice.good",
            FpDiagAdvice.Image => "diag.advice.image",
            FpDiagAdvice.Template => "diag.advice.template",
            _ => "diag.advice.more",
        });

        SlotsPanel.Children.Clear();
        var stats = _log.SlotStats;
        if (stats.Count == 0) SlotsPanel.Children.Add(Cell(T("diag.slots.empty"), "BodySecondary"));
        foreach (FpDiagSlotStat s in stats)
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(Cell(SlotName(s.Slot), "Body"));
            TextBlock hits = At(Cell(T("diag.slots.hits", s.Hits), "BodySecondary"), 1);
            hits.Margin = new Thickness(8, 0, 10, 0);
            row.Children.Add(hits);
            TextBlock spread = At(Cell($"{s.Min} / {s.Avg} / {s.Max}", "Body"), 2);
            if (s.Min < _log.ScoreFloor) spread.SetResourceReference(TextBlock.ForegroundProperty, Ui.Critical);
            row.Children.Add(spread);
            SlotsPanel.Children.Add(row);
        }

        FailuresPanel.Children.Clear();
        var failures = _log.FailureCounts;
        if (failures.Count == 0) FailuresPanel.Children.Add(Cell(T("diag.failures.empty"), "BodySecondary"));
        foreach (var (kind, count) in failures)
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Ellipse dot = Dot(kind.Tone());
            dot.HorizontalAlignment = HorizontalAlignment.Left;
            row.Children.Add(dot);
            row.Children.Add(At(Cell(T(kind.TitleKey()), "Body"), 1));
            row.Children.Add(At(Cell(count.ToString(), "Body"), 2));
            FailuresPanel.Children.Add(row);
        }

        bool empty = _log.IsEmpty;
        LogEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearBtn.IsEnabled = !empty;
        CopyBtn.IsEnabled = !empty;
    }

    /// <summary>一条触摸记录：时间 · 圆点 · 结局 · 指纹 · 分数条 · 分数 · 耗时。</summary>
    private UIElement BuildRecordRow(FpDiagRecord r)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        foreach (double w in new double[] { 62, 16, 170, 110 })
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });

        FpDiagTone tone = r.Kind.Tone();
        row.Children.Add(Cell(r.Time.ToString("HH:mm:ss"), "CaptionTertiary"));
        Ellipse dot = At(Dot(tone), 1);
        dot.HorizontalAlignment = HorizontalAlignment.Left;
        row.Children.Add(dot);
        row.Children.Add(At(Cell(T(r.Kind.TitleKey()), tone == FpDiagTone.Dim ? "CaptionTertiary" : "Caption"), 2));
        if (r.Slot is { } slot) row.Children.Add(At(Cell(SlotName(slot)), 3));
        if (r.Score is { } score)
        {
            row.Children.Add(At(ScoreBar(score), 4));
            row.Children.Add(At(Cell(score.ToString(), align: HorizontalAlignment.Right), 5));
        }
        if (r.ElapsedMs is { } ms)
            row.Children.Add(At(Cell($"{ms} ms", "CaptionTertiary", HorizontalAlignment.Right), 6));
        return row;
    }

    /// <summary>分数条，竖线是固件的过线分数。宽度用星号列按比例分，不依赖实际像素宽。</summary>
    private UIElement ScoreBar(int score)
    {
        int clamped = Math.Clamp(score, 0, FpDiagLog.ScoreScale);
        var bar = new Grid { Height = 5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };

        var track = new Border { CornerRadius = new CornerRadius(2.5), Opacity = 0.35 };
        track.SetResourceReference(Border.BackgroundProperty, Ui.ControlStroke);
        bar.Children.Add(track);

        var fillGrid = new Grid();
        fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(clamped, 4), GridUnitType.Star) });
        fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(FpDiagLog.ScoreScale - clamped, GridUnitType.Star) });
        var fill = new Border { CornerRadius = new CornerRadius(2.5) };
        fill.SetResourceReference(Border.BackgroundProperty, score >= _log.ScoreFloor ? Ui.Success : Ui.Critical);
        fillGrid.Children.Add(fill);
        bar.Children.Add(fillGrid);

        var tickGrid = new Grid();
        tickGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_log.ScoreFloor, GridUnitType.Star) });
        tickGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(FpDiagLog.ScoreScale - _log.ScoreFloor, GridUnitType.Star) });
        var tick = new Rectangle { Width = 1, HorizontalAlignment = HorizontalAlignment.Left, Opacity = 0.6 };
        tick.SetResourceReference(Shape.FillProperty, Ui.Primary);
        tickGrid.Children.Add(At(tick, 1));
        bar.Children.Add(tickGrid);
        return bar;
    }

    // ---- 按钮 ----

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _log.Clear();
        LogPanel.Children.Clear();
        Refresh();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        // 剪贴板被别的进程占着时 SetText 会抛，不值得为此弹错。
        try { Clipboard.SetText(_log.Report(_reportHeader)); }
        catch (Exception) { return; }
        CopyBtn.Content = T("diag.copied");
        _copiedTimer.Stop();
        _copiedTimer.Start();
    }

    private void OnDoneClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        // 断开管道 = 让设备退出诊断模式。
        _cts.Cancel();
        _copiedTimer.Stop();
        base.OnClosed(e);
    }
}
