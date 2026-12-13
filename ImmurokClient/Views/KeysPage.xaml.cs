using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ImmurokClient.Controls;
using ImmurokClient.Helpers;
using ImmurokClient.Localization;
using ImmurokClient.Services;
using ImmurokCommon.Protocol;
using Wpf.Ui.Controls;
using WpfButton = Wpf.Ui.Controls.Button;

namespace ImmurokClient.Views;

public partial class KeysPage : Page
{
    private static string T(string k, params object[] a) => Loc.Instance.T(k, a);

    private const byte CatSsh = 0, CatOtp = 1, CatApi = 2;

    /// <summary>TOTP 周期（秒）。验证码显示到当前周期结束为止——过期的码留在屏幕上只会误导。</summary>
    private const int TotpPeriodSeconds = 30;
    /// <summary>倒计时环最后几秒变红（对齐 macOS / Linux）。</summary>
    private const int TotpUrgentSeconds = 5;

    /// <summary>固件每类的槽位上限（firmware KEY_MAX_*，与 Linux immurok-common 一致）。</summary>
    private static int Capacity(byte cat) => cat switch { CatSsh => 32, CatOtp => 128, _ => 50 };

    /// <summary>成功提示自动收起的秒数（Linux 的 toast 也是 2 秒）；失败提示留着，可手动关。</summary>
    private static readonly TimeSpan NotifyAutoClose = TimeSpan.FromSeconds(2);
    private readonly DispatcherTimer _notifyTimer = new() { Interval = NotifyAutoClose };

    /// <summary>API 值进剪贴板后多久清掉（若剪贴板仍是该值）。</summary>
    private static readonly TimeSpan ClipboardClearAfter = TimeSpan.FromSeconds(30);

    // 卡片展开状态：默认全收起，本页实例存活期间记住。
    private readonly HashSet<byte> _expanded = new();

    // 当前行内显示着的验证码怎么收回（同一时刻只显示一个）。
    private Action? _clearShownCode;

    private bool _busy;

    // 管理模式：只有点了页头「管理」才显示每行的复选框 / 重命名 / 删除（_manageOnly）；
    // 同时收起各行的主操作按钮（取码 / 公钥 / 复制，_normalOnly）和页头的「刷新」。
    private bool _manage;
    private readonly List<UIElement> _manageOnly = new();
    private readonly List<UIElement> _normalOnly = new();

    // 批量删除选择集（跨类别，按 类+索引 标识）
    private readonly HashSet<(byte cat, byte idx)> _selected = new();

    private record KeyEntry(byte Index, string Name, string Extra);

    public KeysPage()
    {
        InitializeComponent();
        _notifyTimer.Tick += (_, _) => { _notifyTimer.Stop(); ResultBar.IsOpen = false; };
        Loaded += async (_, _) =>
        {
            Loc.Instance.LanguageChanged -= OnLanguageChanged;
            Loc.Instance.LanguageChanged += OnLanguageChanged;
            await RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            Loc.Instance.LanguageChanged -= OnLanguageChanged;
            ClearShownCode(); // 离开页面即收起验证码
        };
    }

    private async void OnLanguageChanged()
    {
        ManageBtn.Content = T(_manage ? "keys.manage_done" : "keys.manage");
        await RefreshAsync();
    }

    // 刷新进行中再要求刷新（点刷新、改名 / 删除后、切语言）：不并发跑第二遍，记下来，这一遍完了再补一遍。
    private bool _refreshing, _refreshAgain;

    private async Task RefreshAsync()
    {
        if (_refreshing) { _refreshAgain = true; return; }
        _refreshing = true;
        RefreshBtn.IsEnabled = false;
        LoadingText.Text = T("keys.loading_start");
        LoadingBar.IsIndeterminate = true;
        LoadingPanel.Visibility = Visibility.Visible;
        try
        {
            do
            {
                _refreshAgain = false;
                await RefreshOnceAsync();
            } while (_refreshAgain);
        }
        finally
        {
            _refreshing = false;
            RefreshBtn.IsEnabled = true;
            LoadingPanel.Visibility = Visibility.Collapsed;
        }
    }

    private async Task RefreshOnceAsync()
    {
        ClearShownCode();
        _manageOnly.Clear();
        _normalOnly.Clear();
        _selected.Clear();
        UpdateDelSelectedBtn();
        ApplyExpanded();
        await PairBanner.RefreshAsync();
        await LoadCategoryAsync(CatOtp);
        await LoadCategoryAsync(CatApi);
        await LoadCategoryAsync(CatSsh);
    }

    private (SettingCard card, ItemsControl panel, ContentControl empty, WpfButton add, WpfButton chevron, StackPanel body, string titleKey) Parts(byte cat) => cat switch
    {
        CatOtp => (OtpCard, OtpPanel, OtpEmpty, OtpAddBtn, OtpChevron, OtpBody, "keys.totp"),
        CatApi => (ApiCard, ApiPanel, ApiEmpty, ApiAddBtn, ApiChevron, ApiBody, "keys.api"),
        _ => (SshCard, SshPanel, SshEmpty, SshAddBtn, SshChevron, SshBody, "keys.ssh"),
    };

    private async Task LoadCategoryAsync(byte cat)
    {
        var (card, panel, empty, add, _, _, titleKey) = Parts(cat);
        string label = T(titleKey);
        LoadingText.Text = T("keys.loading", label);
        LoadingBar.IsIndeterminate = true;
        // 进度帧来自后台线程；只在百分比变了时才排一次界面更新。
        int lastPct = -1;
        string? r = await AppServices.Pipe.KeyListStreamAsync(cat, (done, total) =>
        {
            if (total <= 0) return;
            int pct = (int)(done * 100L / total);
            if (pct == lastPct) return;
            lastPct = pct;
            Dispatcher.BeginInvoke(() =>
            {
                if (!_refreshing) return;
                LoadingBar.IsIndeterminate = false;
                LoadingBar.Value = pct;
                LoadingText.Text = T("keys.loading_progress", label, pct, done, total);
            });
        });
        bool ok = r is not null && r.StartsWith(IpcProtocol.Ok);
        var entries = ParseList(r);
        var rows = new List<UIElement>();
        foreach (var e in entries) rows.Add(BuildRow(cat, e));
        panel.ItemsSource = rows;

        // 标题带「已用/容量」；读不到时不报数，免得 0/N 冒充真实情况。
        int cap = Capacity(cat);
        card.Title = ok ? $"{T(titleKey)} ({entries.Count}/{cap})" : T(titleKey);
        bool full = ok && entries.Count >= cap;
        add.IsEnabled = !full;
        add.ToolTip = full ? T("keys.full") : null;
        ToolTipService.SetShowOnDisabled(add, true); // 置灰的按钮也要能看到「为什么」

        // 列表为空要分清「真的没有」和「读不到」：设备断开 / 服务没起来时显示「无」是在说谎。
        // 真的没有时给一行可点的「添加第一个…」，读不到时只给原因。
        empty.Content = ok ? BuildEmptyHint(cat)
            : Ui.Text(r is null ? T("common.no_service_resp")
                : r.Contains("NOT_CONNECTED") ? T("common.dev_disconnected")
                : T("common.read_fail", r), "CaptionTertiary");
        empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>空类别的提示行：加号 + 「添加第一个…」+ 一句说明，整行可点，等同标题行的添加按钮。</summary>
    private UIElement BuildEmptyHint(byte cat)
    {
        string k = cat switch { CatOtp => "keys.totp", CatApi => "keys.api", _ => "keys.ssh" };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Ui.Text(T(k + ".empty")));
        text.Children.Add(Ui.Text(T(k + ".empty_desc"), "Caption"));
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new SymbolIcon { Symbol = SymbolRegular.Add24, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(text);
        var btn = new WpfButton
        {
            Content = content,
            Appearance = ControlAppearance.Transparent,
            BorderBrush = System.Windows.Media.Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 8, 8, 8),
        };
        System.Windows.Automation.AutomationProperties.SetName(btn, T(k + ".empty"));
        btn.Click += (s, e) =>
        {
            if (cat == CatOtp) OnAddOtpClick(s, e);
            else if (cat == CatApi) OnAddApiClick(s, e);
            else OnGenSshClick(s, e);
        };
        return btn;
    }

    // ---- 展开 / 收起 ----

    private void OnChevronClick(object sender, RoutedEventArgs e)
    {
        byte cat = ((sender as FrameworkElement)?.Tag as string) switch { "Otp" => CatOtp, "Api" => CatApi, _ => CatSsh };
        if (!_expanded.Remove(cat)) _expanded.Add(cat);
        ApplyExpanded();
    }

    private void ApplyExpanded()
    {
        foreach (byte cat in new[] { CatOtp, CatApi, CatSsh })
        {
            var (_, _, _, _, chevron, body, _) = Parts(cat);
            bool open = _expanded.Contains(cat);
            body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            chevron.Icon = new SymbolIcon { Symbol = open ? SymbolRegular.ChevronUp24 : SymbolRegular.ChevronDown24 };
            string tip = T(open ? "keys.collapse" : "keys.expand");
            chevron.ToolTip = tip;
            System.Windows.Automation.AutomationProperties.SetName(chevron, tip);
        }
    }

    private static List<KeyEntry> ParseList(string? r)
    {
        var list = new List<KeyEntry>();
        if (r is null || !r.StartsWith(IpcProtocol.Ok)) return list;
        // OK:<idx,b64name,b64extra>;...
        int c = r.IndexOf(IpcProtocol.Sep);
        string payload = c >= 0 ? r[(c + 1)..] : "";
        if (payload.Length == 0) return list;
        foreach (string ent in payload.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = ent.Split(',');
            if (f.Length < 2 || !byte.TryParse(f[0], out byte idx)) continue;
            string name = FromB64(f[1]);
            string extra = f.Length > 2 ? FromB64(f[2]) : "";
            list.Add(new KeyEntry(idx, name, extra));
        }
        return list;
    }

    // ---- 结果条 ----

    /// <summary>页头下方的结果条。成功绿、2 秒后自动收起；失败红、留到手动关或下一条提示。</summary>
    private void Notify(string message, bool ok = true)
    {
        _notifyTimer.Stop();
        ResultBar.Message = message;
        ResultBar.Severity = ok ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        ResultBar.IsOpen = !string.IsNullOrEmpty(message);
        if (ok && ResultBar.IsOpen) _notifyTimer.Start();
    }

    // ---- 行 ----

    /// <summary>
    /// 一行一个条目：[复选框] 名称 + 附加信息 …… [主操作] [重命名] [删除]。
    /// 主操作（取码 / 复制公钥 / 复制 API 值）是文字按钮；重命名 / 删除是次要操作，收成图标按钮。
    /// 复选框、重命名、删除只在管理模式下显示（<see cref="_manageOnly"/>）。
    /// </summary>
    private UIElement BuildRow(byte cat, KeyEntry e)
    {
        Visibility manageVis = _manage ? Visibility.Visible : Visibility.Collapsed;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });               // 复选框
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 名称
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });               // 操作

        // 选择复选框（批量删除）
        var cb = new CheckBox
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            MinWidth = 0,
            IsChecked = _selected.Contains((cat, e.Index)),
            Visibility = manageVis,
        };
        _manageOnly.Add(cb);
        System.Windows.Automation.AutomationProperties.SetName(cb, e.Name);
        cb.Checked += (_, _) => { _selected.Add((cat, e.Index)); UpdateDelSelectedBtn(); };
        cb.Unchecked += (_, _) => { _selected.Remove((cat, e.Index)); UpdateDelSelectedBtn(); };
        Grid.SetColumn(cb, 0);
        grid.Children.Add(cb);

        // 名称为主，附加信息（OTP 服务名 / SSH 指纹）在下一行、降一级；过长时各自省略，不把操作按钮顶出去。
        var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var nameText = Ui.Text(e.Name);
        nameText.TextWrapping = TextWrapping.NoWrap;
        nameText.TextTrimming = TextTrimming.CharacterEllipsis;
        label.Children.Add(nameText);
        if (!string.IsNullOrEmpty(e.Extra))
        {
            var extraText = Ui.Text(e.Extra, "Caption");
            extraText.TextWrapping = TextWrapping.NoWrap;
            extraText.TextTrimming = TextTrimming.CharacterEllipsis;
            extraText.Margin = new Thickness(0, 2, 0, 0);
            if (cat == CatSsh) extraText.FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas");
            label.Children.Add(extraText);
        }
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 0, 0) };
        Grid.SetColumn(actions, 2);

        if (cat == CatOtp) AddOtpActions(actions, e);
        else if (cat == CatSsh) AddSshActions(actions, e);
        else if (cat == CatApi) AddApiActions(actions, e);

        var editBtn = Ui.IconButton(SymbolRegular.Edit24, T("keys.rename"));
        editBtn.Click += async (_, _) => await RenameAsync(cat, e);
        editBtn.Visibility = manageVis;
        _manageOnly.Add(editBtn);
        actions.Children.Add(editBtn);

        var delBtn = Ui.IconButton(SymbolRegular.Delete24, T("common.delete"));
        delBtn.Click += async (_, _) => await DeleteAsync(cat, e);
        delBtn.Visibility = manageVis;
        _manageOnly.Add(delBtn);
        actions.Children.Add(delBtn);

        grid.Children.Add(actions);
        return Ui.Row(grid);
    }

    /// <summary>
    /// TOTP 行：取码按钮。取到码后行内显示验证码（等宽、三位一组），按钮区只剩倒计时环和「复制」，
    /// 取码按钮先藏起来；到当前 TOTP 周期结束（或刷新 / 离开页面 / 进管理模式 / 另一行取码）
    /// 收回码和环、恢复取码按钮。环是剩余时间，绿色，最后 5 秒变红。和 Linux 一样不自动复制。
    /// </summary>
    private void AddOtpActions(StackPanel actions, KeyEntry e)
    {
        var codeText = Ui.Text("", "Subtitle");
        codeText.FontSize = 16;
        codeText.TextWrapping = TextWrapping.NoWrap;
        codeText.VerticalAlignment = VerticalAlignment.Center;
        codeText.Margin = new Thickness(0, 0, 10, 0);
        codeText.FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas");
        codeText.Visibility = Visibility.Collapsed;

        // 圆形倒计时：底环 + 随剩余时间缩短的弧（12 点方向起、顺时针）。
        const double ringSize = 18, ringStroke = 2.5, ringRadius = (ringSize - ringStroke) / 2;
        var ringTrack = new System.Windows.Shapes.Ellipse { StrokeThickness = ringStroke };
        ringTrack.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "ControlStrokeColorDefaultBrush");
        var ringArc = new System.Windows.Shapes.Path
        {
            StrokeThickness = ringStroke,
            StrokeStartLineCap = System.Windows.Media.PenLineCap.Round,
            StrokeEndLineCap = System.Windows.Media.PenLineCap.Round,
        };
        var ring = new Grid
        {
            Width = ringSize,
            Height = ringSize,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Visibility = Visibility.Collapsed,
            ToolTip = T("keys.otp_time_left"),
        };
        ring.Children.Add(ringTrack);
        ring.Children.Add(ringArc);

        bool urgent = false;
        void SetRing(long remainMs, long periodMs)
        {
            bool u = remainMs <= TotpUrgentSeconds * 1000L;
            if (u != urgent || ringArc.Stroke is null)
            {
                urgent = u;
                ringArc.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, u ? Ui.Critical : Ui.Success);
            }
            // 整圆用 ArcSegment 画不出来（起点 = 终点），封顶到略小于一圈。
            double angle = Math.Clamp((double)remainMs / periodMs, 0, 0.9999) * 2 * Math.PI;
            double cx = ringSize / 2, cy = ringSize / 2;
            var end = new Point(cx + ringRadius * Math.Sin(angle), cy - ringRadius * Math.Cos(angle));
            var fig = new System.Windows.Media.PathFigure { StartPoint = new Point(cx, cy - ringRadius) };
            fig.Segments.Add(new System.Windows.Media.ArcSegment(end, new Size(ringRadius, ringRadius), 0,
                angle > Math.PI, System.Windows.Media.SweepDirection.Clockwise, true));
            var geo = new System.Windows.Media.PathGeometry();
            geo.Figures.Add(fig);
            ringArc.Data = geo;
        }

        var copyBtn = Ui.IconButton(SymbolRegular.Copy24, T("keys.copy_code"));
        copyBtn.Visibility = Visibility.Collapsed;
        copyBtn.Margin = new Thickness(0, 0, 8, 0);

        var codeBtn = new WpfButton
        {
            Content = T("msg.keys.getcode"),
            MinWidth = 72,
            Margin = new Thickness(0, 0, 8, 0),
            Appearance = ControlAppearance.Secondary,
        };

        string code = "";
        long expiresAtMs = 0;
        long periodMs = TotpPeriodSeconds * 1000L;
        var clearTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };

        void Clear()
        {
            clearTimer.Stop();
            code = "";
            codeText.Text = "";
            codeText.Visibility = ring.Visibility = copyBtn.Visibility = Visibility.Collapsed;
            codeBtn.Visibility = _manage ? Visibility.Collapsed : Visibility.Visible;
            if (_clearShownCode == Clear) _clearShownCode = null;
        }

        clearTimer.Tick += (_, _) =>
        {
            long remainMs = expiresAtMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (remainMs > 0) SetRing(remainMs, periodMs);
            else Clear();
        };
        // 页面刷新 / 离开后这一行已不在界面上，别让计时器空转。
        ring.Unloaded += (_, _) => clearTimer.Stop();

        copyBtn.Click += (_, _) =>
        {
            if (code.Length == 0) return;
            try { Clipboard.SetText(code); Notify(T("keys.code_copied")); }
            catch { Notify(T("keys.copy_fail"), ok: false); }
        };

        // 认证窗内部同步阻塞（ShowDialog）；async 只为先过一道未配对拦截。
        codeBtn.Click += async (_, _) =>
        {
            if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;
            string? cr = FpAuthDialog.Run(Window.GetWindow(this),
                T("msg.fpauth.otp_code", e.Name),
                () => AppServices.Pipe.KeyOtpAsync(e.Index));
            if (cr is null || !cr.StartsWith(IpcProtocol.Ok))
            {
                Notify(T("msg.keys.getcode_fail"), ok: false);
                return;
            }
            if (_manage) return; // 等触摸期间进了管理模式：不再摆出来

            ClearShownCode(); // 同一时刻只显示一个码
            code = cr[(cr.IndexOf(IpcProtocol.Sep) + 1)..];
            codeText.Text = GroupDigits(code);
            // 距当前周期结束还剩多久就显示多久（周期中途取的码可能只剩几秒有效）；圆环同步走。
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            expiresAtMs = nowMs - nowMs % periodMs + periodMs;
            SetRing(expiresAtMs - nowMs, periodMs);
            codeText.Visibility = ring.Visibility = copyBtn.Visibility = Visibility.Visible;
            codeBtn.Visibility = Visibility.Collapsed;
            clearTimer.Start();
            _clearShownCode = Clear;
            copyBtn.Focus();
        };
        actions.Children.Add(codeText);
        actions.Children.Add(ring);
        actions.Children.Add(copyBtn);
        AddNormalOnly(actions, codeBtn);
    }

    /// <summary>收回当前行内显示着的验证码（没有就什么都不做）。</summary>
    private void ClearShownCode() => _clearShownCode?.Invoke();

    /// <summary>SSH 行：复制公钥（authorized_keys 格式）到剪贴板。</summary>
    private void AddSshActions(StackPanel actions, KeyEntry e)
    {
        var pubBtn = new WpfButton
        {
            Content = T("msg.keys.pubkey"),
            Icon = new SymbolIcon { Symbol = SymbolRegular.Copy24 },
            MinWidth = 72,
            Margin = new Thickness(0, 0, 8, 0),
            Appearance = ControlAppearance.Secondary,
        };
        pubBtn.Click += async (_, _) =>
        {
            if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;
            string? pr = await AppServices.Pipe.KeySshPubAsync(e.Index);
            // OK:<b64authkey>:<b64fp>
            string[] pp = pr?.Split(IpcProtocol.Sep) ?? Array.Empty<string>();
            if (pr is null || !pr.StartsWith(IpcProtocol.Ok) || pp.Length < 3)
            {
                Notify(T("msg.keys.pub_fail"), ok: false);
                return;
            }
            try { Clipboard.SetText(FromB64(pp[1])); } catch { }
            Notify(T("msg.keys.ssh_pub", e.Name, FromB64(pp[2])));
        };
        AddNormalOnly(actions, pubBtn);
    }

    /// <summary>
    /// API 行：复制值到剪贴板（过指纹门）。和 SSH 行的「公钥」一样只复制、不在界面上显示。
    /// </summary>
    private void AddApiActions(StackPanel actions, KeyEntry e)
    {
        var copyBtn = new WpfButton
        {
            Content = T("msg.keys.copy"),
            Icon = new SymbolIcon { Symbol = SymbolRegular.Copy24 },
            MinWidth = 72,
            Margin = new Thickness(0, 0, 8, 0),
            Appearance = ControlAppearance.Secondary,
        };
        // 认证窗内部同步阻塞（ShowDialog）；async 只为先过一道未配对拦截。
        copyBtn.Click += async (_, _) =>
        {
            if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;
            string? r = FpAuthDialog.Run(Window.GetWindow(this),
                T("msg.fpauth.api_read", e.Name),
                () => AppServices.Pipe.KeyApiAsync(e.Index));
            if (r is null || !r.StartsWith(IpcProtocol.Ok + IpcProtocol.Sep))
            {
                Notify(T("msg.keys.api_read_fail"), ok: false);
                return;
            }
            try
            {
                string value = FromB64(r[(r.IndexOf(IpcProtocol.Sep) + 1)..]);
                Clipboard.SetText(value);
                ClearClipboardLater(value);
                Notify(T("msg.keys.api_copied", e.Name, (int)ClipboardClearAfter.TotalSeconds));
            }
            catch { Notify(T("msg.keys.api_read_fail"), ok: false); }
        };
        AddNormalOnly(actions, copyBtn);
    }

    /// <summary>
    /// 过 <see cref="ClipboardClearAfter"/> 后，若剪贴板里还是这个值就清掉；用户期间复制了别的就不动。
    /// 计时器挂在 Dispatcher 上，不随页面卸载停止——离开密钥页照样到点清。
    /// </summary>
    private static void ClearClipboardLater(string value)
    {
        var t = new DispatcherTimer { Interval = ClipboardClearAfter };
        t.Tick += (_, _) =>
        {
            t.Stop();
            try { if (Clipboard.ContainsText() && Clipboard.GetText() == value) Clipboard.Clear(); }
            catch { /* 剪贴板被别的进程占着：放弃这次 */ }
        };
        t.Start();
    }

    // ---- 管理模式 ----

    /// <summary>加入一个只在非管理模式下显示的主操作按钮。</summary>
    private void AddNormalOnly(StackPanel actions, UIElement el)
    {
        el.Visibility = _manage ? Visibility.Collapsed : Visibility.Visible;
        _normalOnly.Add(el);
        actions.Children.Add(el);
    }

    private void OnManageClick(object sender, RoutedEventArgs e)
    {
        _manage = !_manage;
        if (_manage) ClearShownCode(); // 管理模式只做管理：先收起行内验证码
        ManageBtn.Content = T(_manage ? "keys.manage_done" : "keys.manage");
        ManageBtn.Appearance = _manage ? ControlAppearance.Primary : ControlAppearance.Secondary;
        foreach (UIElement el in _manageOnly)
        {
            el.Visibility = _manage ? Visibility.Visible : Visibility.Collapsed;
            // 退出管理模式即放弃勾选：看不见的复选框不该还留着待删除的选择。
            if (!_manage && el is CheckBox cb) cb.IsChecked = false;
        }
        foreach (UIElement el in _normalOnly)
            el.Visibility = _manage ? Visibility.Collapsed : Visibility.Visible;
        RefreshBtn.Visibility = _manage ? Visibility.Collapsed : Visibility.Visible;
        if (!_manage) _selected.Clear();
        UpdateDelSelectedBtn();
    }

    /// <summary>6 位码显示成「123 456」，8 位「1234 5678」；其它长度原样。</summary>
    private static string GroupDigits(string code) => code.Length switch
    {
        6 => code[..3] + " " + code[3..],
        8 => code[..4] + " " + code[4..],
        _ => code,
    };

    /// <summary>批量删除按钮只在有勾选时出现，文案带上已选数量。</summary>
    private void UpdateDelSelectedBtn()
    {
        DelSelectedBtn.Visibility = _manage && _selected.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DelSelectedBtn.Content = $"{T("keys.delete_selected")} ({_selected.Count})";
        DelSelectedBtn.IsEnabled = !_busy;
    }

    // ---- 重命名 ----

    private async Task RenameAsync(byte cat, KeyEntry e)
    {
        if (_busy) return;
        if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;
        bool isOtp = cat == CatOtp;

        var fields = new List<FormField> { new(T("ph.name"), e.Name) };
        if (isOtp) fields.Add(new FormField(T("ph.service"), e.Extra, Required: false));
        string[]? v = FormDialog.Show(Window.GetWindow(this), T("keys.rename_title"), fields,
            requiredMessage: T("msg.keys.need_name"));
        if (v is null) return;

        string name = v[0].Trim();
        string svc = isOtp ? v[1].Trim() : "";
        _busy = true;
        UpdateDelSelectedBtn();
        try
        {
            string? r = FpAuthDialog.Run(Window.GetWindow(this),
                T("msg.fpauth.rename", e.Name),
                () => AppServices.Pipe.KeyUpdateAsync(cat, e.Index, name, svc));
            if (r == IpcProtocol.Ok) Notify(T("keys.rename_ok", name));
            else Notify(T("keys.rename_fail"), ok: false);
            await RefreshAsync();
        }
        finally { _busy = false; UpdateDelSelectedBtn(); }
    }

    // ---- 删除 ----

    private async Task DeleteAsync(byte cat, KeyEntry e)
    {
        if (_busy) return;
        if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;
        if (!MessageDialog.Confirm(Window.GetWindow(this), T("msg.keys.del_title"),
                T("msg.keys.del_confirm", e.Name), MessageKind.Danger, T("common.delete")))
            return;

        _busy = true;
        UpdateDelSelectedBtn();
        try
        {
            string? r = FpAuthDialog.Run(Window.GetWindow(this),
                T("msg.fpauth.key_delete", e.Name),
                () => AppServices.Pipe.KeyDeleteAsync(cat, e.Index));
            if (r == IpcProtocol.Ok) Notify(T("msg.keys.del_ok", e.Name));
            else Notify(T("msg.keys.del_fail"), ok: false);
            await RefreshAsync();
        }
        finally { _busy = false; UpdateDelSelectedBtn(); }
    }

    private async void OnDeleteSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;
        var sel = _selected.ToList();
        if (sel.Count == 0) { Notify(T("keys.none_selected"), ok: false); return; }
        if (!MessageDialog.Confirm(Window.GetWindow(this), T("msg.keys.del_title"),
                T("keys.del_sel_confirm", sel.Count), MessageKind.Danger, T("common.delete")))
            return;

        _busy = true;
        UpdateDelSelectedBtn();
        try
        {
            int total = sel.Count;
            // 每删一项设备都要单独过一次指纹门，因此用一个认证窗贯穿全程，
            // 每项开始时重置倒计时（step 回调），而不是弹 N 个窗。
            int done = FpAuthDialog.RunSteps(Window.GetWindow(this),
                T("msg.fpauth.key_delete_batch", 1, total),
                async step =>
                {
                    int n = 0, i = 0;
                    // 同类内按索引降序删（固件 swap-delete：删高索引不影响低索引）。
                    foreach (var grp in sel.GroupBy(s => s.cat))
                    {
                        foreach (var (cat, idx) in grp.OrderByDescending(s => s.idx))
                        {
                            step(T("msg.fpauth.key_delete_batch", ++i, total));
                            string? r = await AppServices.Pipe.KeyDeleteAsync(cat, idx);
                            if (r == IpcProtocol.Ok) n++;
                        }
                    }
                    return n;
                });
            _selected.Clear();
            // 一项都没删掉（取消 / 超时）或只删了一部分，都不算成功。
            Notify(T("keys.del_sel_done", done), ok: done == total);
            await RefreshAsync();
        }
        finally { _busy = false; UpdateDelSelectedBtn(); }
    }

    private static string FromB64(string s)
    {
        try { return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch { return s; }
    }

    // ---- 添加 / 生成（对话框里填，密钥字段掩码输入）----

    private async void OnAddOtpClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;

        string[]? v = FormDialog.Show(Window.GetWindow(this), T("keys.totp.add"),
            new[]
            {
                new FormField(T("ph.name")),
                new FormField(T("ph.service"), Required: false),
                new FormField(T("ph.secret"), Secret: true),
            },
            okText: T("common.add"), requiredMessage: T("msg.keys.need_name_secret"));
        if (v is null) return;

        string name = v[0].Trim(), svc = v[1].Trim(), secret = v[2].Trim();
        _busy = true;
        UpdateDelSelectedBtn();
        try
        {
            string? r = FpAuthDialog.Run(Window.GetWindow(this),
                T("msg.fpauth.key_add", name),
                () => AppServices.Pipe.KeyAddOtpAsync(name, svc, secret));
            if (r == IpcProtocol.Ok)
            {
                Notify(T("msg.keys.add_totp_ok", name));
                await RefreshAsync();
            }
            else Notify(T("msg.keys.add_totp_fail"), ok: false);
        }
        finally { _busy = false; UpdateDelSelectedBtn(); }
    }

    private async void OnAddApiClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;

        string[]? v = FormDialog.Show(Window.GetWindow(this), T("keys.api.add"),
            new[]
            {
                new FormField(T("ph.name")),
                new FormField(T("ph.value"), Secret: true),
            },
            okText: T("common.add"), requiredMessage: T("msg.keys.need_name_value"));
        if (v is null) return;

        string name = v[0].Trim(), value = v[1]; // 值不 Trim：首尾空白也可能是密钥的一部分
        _busy = true;
        UpdateDelSelectedBtn();
        try
        {
            string? r = FpAuthDialog.Run(Window.GetWindow(this),
                T("msg.fpauth.key_add", name),
                () => AppServices.Pipe.KeyAddApiAsync(name, value));
            if (r == IpcProtocol.Ok)
            {
                Notify(T("msg.keys.add_api_ok", name));
                await RefreshAsync();
            }
            else Notify(T("msg.keys.add_fail"), ok: false);
        }
        finally { _busy = false; UpdateDelSelectedBtn(); }
    }

    private async void OnGenSshClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;

        string[]? v = FormDialog.Show(Window.GetWindow(this), T("keys.ssh"),
            new[] { new FormField(T("ph.name")) },
            okText: T("common.generate"), description: T("keys.ssh.gen"),
            requiredMessage: T("msg.keys.need_name"));
        if (v is null) return;

        string name = v[0].Trim();
        _busy = true;
        UpdateDelSelectedBtn();
        try
        {
            string? r = FpAuthDialog.Run(Window.GetWindow(this),
                T("msg.fpauth.ssh_gen", name),
                () => AppServices.Pipe.KeySshGenAsync(name));
            if (r is not null && r.StartsWith(IpcProtocol.Ok))
            {
                // OK:<b64authkey>:<b64fp>；公钥顺手放进剪贴板，文案里已说明。
                string[] pp = r.Split(IpcProtocol.Sep);
                string fp = pp.Length >= 3 ? FromB64(pp[2]) : "";
                if (pp.Length >= 2)
                {
                    try { Clipboard.SetText(FromB64(pp[1])); } catch { }
                }
                Notify(T("msg.keys.gen_ok", name, fp));
                await RefreshAsync();
            }
            else Notify(T("msg.keys.gen_fail"), ok: false);
        }
        finally { _busy = false; UpdateDelSelectedBtn(); }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
}
