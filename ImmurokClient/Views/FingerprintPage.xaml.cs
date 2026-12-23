using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ImmurokCommon.Ble;
using ImmurokClient.Helpers;
using ImmurokClient.Localization;
using ImmurokClient.Services;
using ImmurokCommon.Protocol;

namespace ImmurokClient.Views;

public partial class FingerprintPage : Page
{
    private static string T(string k, params object[] a) => Loc.Instance.T(k, a);

    private const int AuthSlotCount = 5; // 认证槽 0–4
    private const byte SwitchSlot = 5;   // 切换指纹槽
    private bool _busy;
    private bool _refreshing;
    private RoutingStatus? _routing;
    private readonly DispatcherTimer _routePoll = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _switchEnrolled;
    private int _enrolledCount; // 已登记的认证指纹数（>0 时录入前需先用旧指纹验证）

    public FingerprintPage()
    {
        InitializeComponent();
        _routePoll.Tick += async (_, _) =>
        {
            if (IsVisible && !_busy) await RefreshAsync(poll: true);
        };
        Loaded += async (_, _) =>
        {
            Loc.Instance.LanguageChanged -= OnLanguageChanged;
            Loc.Instance.LanguageChanged += OnLanguageChanged;
            await RefreshAsync();
            if (IsLoaded) _routePoll.Start();
        };
        Unloaded += (_, _) =>
        {
            _routePoll.Stop();
            _routing = null;
            Loc.Instance.LanguageChanged -= OnLanguageChanged;
        };
    }

    private async void OnLanguageChanged() => await RefreshAsync();

    private async Task RefreshAsync(bool poll = false)
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            RoutingStatus? routing = await AppServices.Pipe.RoutingStatusAsync();
            if (poll && routing == _routing) return;

            if (!poll) await PairBanner.RefreshAsync();
            int bitmap;
            var routes = new FingerprintRoute?[AuthSlotCount];
            if (routing is { } status)
            {
                bitmap = status.Fingers;
                for (byte i = 0; i < AuthSlotCount; i++)
                {
                    if ((bitmap & (1 << i)) == 0) continue;
                    routes[i] = await AppServices.Pipe.FingerprintRouteAsync(i);
                    if (routes[i]?.Revision != status.Revision)
                    {
                        // A writer changed the revision while we fetched the rows.
                        // Keep the previous view and retry on the next poll.
                        return;
                    }
                }
            }
            else
            {
                string? reply = await AppServices.Pipe.FpSlotsAsync();
                if (reply is null || !reply.StartsWith(IpcProtocol.Ok))
                {
                    CountText.Text = reply is null ? T("common.no_service_resp")
                        : reply.Contains("NOT_CONNECTED") ? T("common.dev_disconnected")
                        : T("common.read_fail", reply);
                    SlotPanel.ItemsSource = null;
                    SwitchState.Text = "—";
                    _routing = null;
                    return;
                }
                string[] parts = reply.Split(IpcProtocol.Sep);
                bitmap = parts.Length >= 2 && int.TryParse(parts[1], out int bits) ? bits : 0;
            }

            _routing = routing;
            SwitchCard.Visibility = routing.HasValue ? Visibility.Collapsed : Visibility.Visible;
            var rows = new System.Collections.Generic.List<UIElement>();
            _enrolledCount = System.Numerics.BitOperations.PopCount((uint)(bitmap & 31));
            for (byte i = 0; i < AuthSlotCount; i++)
                rows.Add(BuildRow(i, (bitmap & (1 << i)) != 0, routes[i]));
            CountText.Text = T("msg.fp.count", _enrolledCount, AuthSlotCount);
            SlotPanel.ItemsSource = rows;
            _switchEnrolled = (bitmap & (1 << SwitchSlot)) != 0;
            SwitchState.Text = _switchEnrolled ? T("msg.fp.switch_enrolled") : T("msg.fp.switch_none");
            SwitchBtn.Content = _switchEnrolled ? T("msg.fp.switch_delete") : T("fp.switch.enroll");
        }
        finally { _refreshing = false; }
    }

    /// <summary>一行一个槽位：左侧状态图标 + 槽位名 + 状态，操作按钮靠右对齐。</summary>
    private UIElement BuildRow(byte slot, bool enrolled, FingerprintRoute? route)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 72 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 已录入 = 实心绿勾；空槽 = 灰色空圈。一眼能数出录了几枚。
        var icon = new Wpf.Ui.Controls.SymbolIcon
        {
            Symbol = enrolled ? Wpf.Ui.Controls.SymbolRegular.CheckmarkCircle24 : Wpf.Ui.Controls.SymbolRegular.Circle24,
            Filled = enrolled,
        };
        icon.SetResourceReference(ForegroundProperty, enrolled ? Ui.Success : Ui.Tertiary);
        grid.Children.Add(new Viewbox
        {
            Child = icon, Width = 18, Height = 18,
            Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
        });

        var name = Ui.Text(T("msg.fp.slot", slot), "BodyStrong");
        name.TextWrapping = TextWrapping.NoWrap;
        name.VerticalAlignment = VerticalAlignment.Center;
        name.Margin = new Thickness(0, 0, 12, 0);
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);

        var state = Ui.Text(enrolled ? T("msg.fp.enrolled") : T("msg.slot.empty"), enrolled ? "Body" : "BodySecondary");
        state.TextWrapping = TextWrapping.NoWrap;
        state.TextTrimming = TextTrimming.CharacterEllipsis;
        state.VerticalAlignment = VerticalAlignment.Center;
        UIElement detail = route is { } configured ? BuildRouteEditor(slot, configured) : state;
        Grid.SetColumn(detail, 2);
        grid.Children.Add(detail);

        var btn = new Wpf.Ui.Controls.Button
        {
            Content = enrolled ? T("common.delete") : T("msg.fp.enroll_btn"),
            MinWidth = 84,
            Appearance = Wpf.Ui.Controls.ControlAppearance.Secondary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (enrolled && _routing is not null && _enrolledCount == 1)
        {
            btn.IsEnabled = false;
            btn.ToolTip = T("routing.keep_finger");
            ToolTipService.SetShowOnDisabled(btn, true);
        }
        if (enrolled) btn.Click += async (_, _) => await DeleteAsync(slot);
        else btn.Click += async (_, _) => await EnrollAsync(slot);
        Grid.SetColumn(btn, 3);
        grid.Children.Add(btn);

        return Ui.Row(grid);
    }

    private UIElement BuildRouteEditor(byte slot, FingerprintRoute route)
    {
        var name = new TextBox
        {
            Text = route.Name, MinWidth = 100, MaxWidth = 200,
            ToolTip = T("routing.name_hint"), Margin = new Thickness(0, 0, 6, 4),
        };
        System.Windows.Automation.AutomationProperties.SetName(name, T("routing.name"));
        var rename = new Wpf.Ui.Controls.Button
        {
            Content = T("routing.save_name"), Margin = new Thickness(0, 0, 8, 4),
        };
        rename.Click += async (_, _) =>
        {
            if (FingerprintRouting.EncodeName(name.Text) is not { } value)
            {
                StatusText.Text = T("routing.name_hint");
                return;
            }
            await SaveRouteAsync(route.Revision, RoutingAction.Rename, slot, value);
        };

        var host = new ComboBox { MinWidth = 115, Margin = new Thickness(0, 0, 6, 4) };
        host.Items.Add(T("routing.unassigned"));
        for (int i = 1; i <= 2; i++)
        {
            int bit = 1 << (i - 1);
            string key = (_routing?.Hosts & bit) == 0 ? "routing.pc_empty"
                : (_routing?.Dormant & bit) != 0 ? "routing.pc_dormant" : "routing.pc";
            host.Items.Add(T(key, i));
        }
        host.SelectedIndex = route.Destination;
        host.SelectionChanged += async (_, _) =>
        {
            if (_busy || host.SelectedIndex < 0 || host.SelectedIndex == route.Destination) return;
            if (!await SaveRouteAsync(route.Revision, RoutingAction.Destination, slot, [(byte)host.SelectedIndex]))
            {
                _busy = true;
                host.SelectedIndex = route.Destination;
                _busy = false;
            }
        };
        System.Windows.Automation.AutomationProperties.SetName(host, T("routing.destination"));
        return new WrapPanel { Children = { name, rename, host } };
    }

    private async Task<bool> SaveRouteAsync(ushort revision, RoutingAction action, byte slot, byte[] value)
    {
        if (_busy) return false;
        _busy = true;
        try
        {
            string? result = action == RoutingAction.Rename
                ? await AppServices.Pipe.ChangeRoutingAsync(revision, action, slot, value)
                : FpAuthDialog.Run(Window.GetWindow(this), T("routing.confirm_destination"),
                    () => AppServices.Pipe.ChangeRoutingAsync(revision, action, slot, value));
            await RefreshAsync();
            StatusText.Text = RoutingResult(result);
            return result == IpcProtocol.Ok;
        }
        finally { _busy = false; }
    }

    internal static string RoutingResult(string? result) => result switch
    {
        IpcProtocol.Ok => T("routing.saved"),
        "ERROR:STALE" => T("routing.stale"),
        "ERROR:BUSY" => T("routing.busy"),
        null or "ERROR:TIMEOUT" => T("routing.incomplete"),
        _ => T("routing.failed", result),
    };

    // ---- 认证指纹 ----

    private async Task EnrollAsync(byte slot)
    {
        if (_busy) return;
        if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;

        // 设备上已有指纹时，固件会先要求用「已登记的手指」验证一次，通过后才开始采集新指纹。
        // 不先说明的话，用户会在该换手指的时候继续按旧手指（对齐 macOS enroll.confirm.newfinger）。
        if (_enrolledCount > 0)
        {
            if (!MessageDialog.Confirm(Window.GetWindow(this), T("msg.enroll.newfinger_title"),
                    T("msg.enroll.newfinger_message"), MessageKind.Info))
                return;
        }

        _busy = true;
        try
        {
            string title = slot == SwitchSlot ? T("fp.switch") : T("msg.fp.slot", slot);
            string terminal = EnrollDialog.Show(Window.GetWindow(this), slot, T("enroll.title") + " · " + title,
                expectVerify: _enrolledCount > 0);
            if (terminal.Contains("DUPLICATE"))
                MessageDialog.Inform(Window.GetWindow(this), T("msg.enroll.failed"),
                    T("msg.enroll.failed_duplicate"), MessageKind.Warning);
            StatusText.Text = terminal switch
            {
                var s when s.Contains("COMPLETE") => T("msg.fp.enroll_ok", slot),
                var s when s.Contains("TIMEOUT") => T("msg.fp.enroll_timeout"),
                var s when s.Contains("NOT_CONNECTED") => T("common.dev_disconnected"),
                var s when s.Contains("DUPLICATE") => T("msg.enroll.failed_duplicate"),
                "CANCELLED" => T("msg.enroll.cancelled"),
                _ => T("msg.fp.enroll_fail", terminal),
            };
            await RefreshAsync();
        }
        finally { _busy = false; }
    }

    private async Task DeleteAsync(byte slot)
    {
        if (_busy) return;
        if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;
        _busy = true;
        try
        {
            // 删除指纹要在设备上过指纹门，弹认证窗（含 30s 倒计时）。
            string? r = FpAuthDialog.Run(Window.GetWindow(this),
                T("msg.fpauth.fp_delete", slot),
                () => AppServices.Pipe.FpDeleteAsync(slot));
            StatusText.Text = r?.Contains("DELETED") == true ? T("msg.fp.delete_ok", slot) : T("common.delete_fail", r ?? "");
            await RefreshAsync();
        }
        finally { _busy = false; }
    }

    // ---- 切换指纹 ----

    private async void OnSwitchClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_switchEnrolled)
        {
            // 录入分支走 EnrollAsync，它自己会拦；这里只管删除分支。
            if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;
            _busy = true;
            try
            {
                string? r = FpAuthDialog.Run(Window.GetWindow(this),
                    T("msg.fpauth.fp_delete_switch"),
                    () => AppServices.Pipe.FpDeleteAsync(SwitchSlot));
                StatusText.Text = r?.Contains("DELETED") == true ? T("msg.fp.switch_del_ok") : T("common.delete_fail", r ?? "");
                await RefreshAsync();
            }
            finally { _busy = false; }
        }
        else
        {
            await EnrollAsync(SwitchSlot);
        }
    }

    // ---- 识别测试 ----

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;
        _busy = true;
        try
        {
            // INFO -> OK:<paired>:<battery>:<fw>:<fpcount>。诊断模式要固件 1.9.5+，旧固件不认这条命令。
            string? info = await AppServices.Pipe.InfoAsync();
            if (info is null) { StatusText.Text = T("common.no_service_resp"); return; }
            string[] p = info.Split(IpcProtocol.Sep);
            if (!info.StartsWith(IpcProtocol.Ok) || p.Length < 4)
            {
                StatusText.Text = info.Contains("NOT_CONNECTED") ? T("common.dev_disconnected") : T("common.read_fail", info);
                return;
            }
            if (!ImmurokCommon.Diagnostics.FpDiagLog.SupportedBy(p[3]))
            {
                MessageDialog.Inform(Window.GetWindow(this), T("diag.title"), T("diag.unsupported"), MessageKind.Info);
                return;
            }
            StatusText.Text = "";
            FpDiagDialog.Show(Window.GetWindow(this), p[3]);
        }
        finally { _busy = false; }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
}
