using System;
using System.Collections.Generic;
using System.Linq;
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
    private sealed record RouteEditor(byte Slot, FingerprintRoute Route, string DisplayName, TextBox Name, ComboBox Host);
    private readonly List<RouteEditor> _editors = [];
    private bool HasEdits => _editors.Any(editor =>
        editor.Name.Text != editor.DisplayName || editor.Host.SelectedIndex != editor.Route.Destination);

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
            if (IsVisible && !_busy && !HasEdits) await RefreshAsync(poll: true);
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
            _editors.Clear();
            Loc.Instance.LanguageChanged -= OnLanguageChanged;
        };
    }

    private async void OnLanguageChanged()
    {
        if (!HasEdits) await RefreshAsync();
    }

    private async Task<bool> RefreshAsync(bool poll = false, bool requireRouting = false)
    {
        if (_refreshing) return false;
        _refreshing = true;
        try
        {
            RoutingStatus? routing = await AppServices.Pipe.RoutingStatusAsync();
            if (poll && (HasEdits || routing == _routing)) return false;
            if (routing is null && requireRouting) return false;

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
                        return false;
                    }
                }
                if (requireRouting && await AppServices.Pipe.RoutingStatusAsync() != routing)
                    return false;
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
                    _editors.Clear();
                    UpdateSaveButton();
                    return false;
                }
                string[] parts = reply.Split(IpcProtocol.Sep);
                bitmap = parts.Length >= 2 && int.TryParse(parts[1], out int bits) ? bits : 0;
            }

            if (poll && HasEdits) return false;
            _routing = routing;
            _editors.Clear();
            SwitchCard.Visibility = routing.HasValue ? Visibility.Collapsed : Visibility.Visible;
            AuthCard.Description = T(routing.HasValue ? "routing.fingerprint_desc" : "fp.auth.desc");
            var rows = new List<UIElement>();
            _enrolledCount = System.Numerics.BitOperations.PopCount((uint)(bitmap & 31));
            byte? freeSlot = null;
            for (byte i = 0; i < AuthSlotCount; i++)
            {
                bool enrolled = (bitmap & (1 << i)) != 0;
                if (enrolled || !routing.HasValue) rows.Add(BuildRow(i, enrolled, routes[i]));
                else freeSlot ??= i;
            }
            if (freeSlot is { } nextSlot) rows.Add(BuildAddRow(nextSlot));
            CountText.Text = T("msg.fp.count", _enrolledCount, AuthSlotCount);
            SlotPanel.ItemsSource = rows;
            UpdateSaveButton();
            _switchEnrolled = (bitmap & (1 << SwitchSlot)) != 0;
            SwitchState.Text = _switchEnrolled ? T("msg.fp.switch_enrolled") : T("msg.fp.switch_none");
            SwitchBtn.Content = _switchEnrolled ? T("msg.fp.switch_delete") : T("fp.switch.enroll");
            return true;
        }
        finally
        {
            _refreshing = false;
            UpdateSaveButton();
        }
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
        var statusIcon = new Viewbox
        {
            Child = icon, Width = 18, Height = 18,
            Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
        };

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
        Grid.SetColumn(state, 2);
        grid.Children.Add(state);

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
        if (route is { } configured)
            return BuildRouteEditor(slot, configured, btn, statusIcon);

        grid.Children.Add(statusIcon);
        Grid.SetColumn(btn, 3);
        grid.Children.Add(btn);
        return Ui.Row(grid);
    }

    private UIElement BuildAddRow(byte slot)
    {
        var add = new Wpf.Ui.Controls.Button
        {
            Icon = new Wpf.Ui.Controls.SymbolIcon { Symbol = Wpf.Ui.Controls.SymbolRegular.Add24 },
            ToolTip = T("routing.add_fingerprint"),
            Appearance = Wpf.Ui.Controls.ControlAppearance.Secondary,
        };
        System.Windows.Automation.AutomationProperties.SetName(add, T("routing.add_fingerprint"));
        add.Click += async (_, _) => await EnrollAsync(slot);
        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(add, Dock.Right);
        row.Children.Add(add);
        var label = Ui.Text(T("routing.add_fingerprint"), "BodyStrong");
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);
        return Ui.Row(row);
    }

    private UIElement BuildRouteEditor(byte slot, FingerprintRoute route, UIElement delete, Viewbox icon)
    {
        string displayName = RoutingDisplayName(slot, route.Name);
        var name = new TextBox
        {
            Text = displayName, MinWidth = 90,
            ToolTip = T("routing.name_edit_hint"), VerticalAlignment = VerticalAlignment.Center,
        };
        System.Windows.Automation.AutomationProperties.SetName(name, T("routing.name"));

        var host = new ComboBox { MinWidth = 112, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        host.Items.Add(new ComboBoxItem { Content = T("routing.unassigned") });
        for (int i = 1; i <= 2; i++)
        {
            int bit = 1 << (i - 1);
            string key = (_routing?.Hosts & bit) == 0 ? "routing.pc_empty"
                : (_routing?.Dormant & bit) != 0 ? "routing.pc_dormant" : "routing.pc";
            host.Items.Add(new ComboBoxItem
            {
                Content = T(key, i),
                IsEnabled = (_routing?.Hosts & bit) != 0,
            });
        }
        host.SelectedIndex = route.Destination;
        System.Windows.Automation.AutomationProperties.SetName(host, T("routing.destination"));

        _editors.Add(new RouteEditor(slot, route, displayName, name, host));
        name.TextChanged += (_, _) => UpdateSaveButton();
        host.SelectionChanged += (_, _) => UpdateSaveButton();

        var main = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        main.Children.Add(icon);
        main.Children.Add(name);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { host, delete },
        };
        return Ui.Row(new ImmurokClient.Controls.AdaptiveRow
        {
            MinMainWidth = 120, Gap = 12, StackedGap = 6,
            Children = { main, actions },
        });
    }

    private void UpdateSaveButton()
    {
        SaveButton.Visibility = _routing.HasValue ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.IsEnabled = !_busy && !_refreshing && HasEdits;
    }

    private void DiscardEdits()
    {
        foreach (RouteEditor editor in _editors)
        {
            editor.Name.Text = editor.DisplayName;
            editor.Host.SelectedIndex = editor.Route.Destination;
        }
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _refreshing || _routing is not { } status || !HasEdits) return;

        var changes = new List<(RoutingAction Action, byte Slot, byte[] Value)>();
        foreach (RouteEditor editor in _editors)
        {
            if (editor.Name.Text != editor.DisplayName)
            {
                if (FingerprintRouting.EncodeName(editor.Name.Text) is not { } name)
                {
                    StatusText.Text = T("routing.name_edit_hint");
                    editor.Name.Focus();
                    return;
                }
                changes.Add((RoutingAction.Rename, editor.Slot, name));
            }
            if (editor.Host.SelectedIndex >= 0 && editor.Host.SelectedIndex != editor.Route.Destination)
                changes.Add((RoutingAction.Destination, editor.Slot, [(byte)editor.Host.SelectedIndex]));
        }

        _busy = true;
        UpdateSaveButton();
        SlotPanel.IsEnabled = false;
        string? result = null;
        try
        {
            ushort revision = status.Revision;
            foreach (var change in changes)
            {
                result = change.Action == RoutingAction.Rename
                    ? await AppServices.Pipe.ChangeRoutingAsync(revision, change.Action, change.Slot, change.Value)
                    : FpAuthDialog.RunCancellable(Window.GetWindow(this), T("routing.confirm_destination"),
                        ct => AppServices.Pipe.ChangeRoutingAsync(revision, change.Action, change.Slot, change.Value, ct));
                if (result != IpcProtocol.Ok) break;
                // Each accepted firmware write advances the revision once.
                // Using that exact successor rejects intervening writes from the other PC.
                revision = unchecked((ushort)(revision + 1));
            }
            if (!await RefreshAsync(requireRouting: true) && !await RefreshAsync(requireRouting: true))
            {
                StatusText.Text = T("routing.save_unknown");
                return;
            }
            bool reviewRequired = result == "ERROR:STALE" || _routing?.Revision != revision;
            int saved = 0;
            foreach (var change in changes)
            {
                RouteEditor? editor = _editors.Find(row => row.Slot == change.Slot);
                if (editor is null) continue;
                if (change.Action == RoutingAction.Rename)
                {
                    string name = System.Text.Encoding.UTF8.GetString(change.Value);
                    if (editor.Route.Name == name) saved++;
                    else if (!reviewRequired) editor.Name.Text = name;
                }
                else if (editor.Route.Destination == change.Value[0])
                    saved++;
                else if (!reviewRequired)
                    editor.Host.SelectedIndex = change.Value[0];
            }
            StatusText.Text = reviewRequired ? T("routing.save_review", saved, changes.Count)
                : saved == changes.Count ? T("routing.saved")
                : T("routing.save_progress", saved, changes.Count, RoutingResult(result));
        }
        finally
        {
            SlotPanel.IsEnabled = true;
            _busy = false;
            UpdateSaveButton();
        }
    }

    private bool ConfirmDiscardEdits() => !HasEdits || MessageDialog.Confirm(
        Window.GetWindow(this), T("routing.discard_title"), T("routing.discard_changes"), MessageKind.Info);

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
        if (_busy || HasEdits)
        {
            if (HasEdits) StatusText.Text = T("routing.save_first");
            return;
        }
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

    internal static string RoutingDisplayName(byte slot, string name) =>
        string.IsNullOrEmpty(name) ? T("routing.finger", slot + 1) : name;

    private async Task DeleteAsync(byte slot)
    {
        if (_busy || HasEdits)
        {
            if (HasEdits) StatusText.Text = T("routing.save_first");
            return;
        }
        ushort? revision = _routing?.Revision;
        string name = _editors.Find(row => row.Slot == slot)?.DisplayName ?? RoutingDisplayName(slot, "");
        if (!await PairingGuard.EnsurePairedAsync(Window.GetWindow(this))) return;
        _busy = true;
        try
        {
            // 删除指纹要在设备上过指纹门，弹认证窗（含 30s 倒计时）。
            string? r = FpAuthDialog.RunCancellable(Window.GetWindow(this),
                revision.HasValue ? T("routing.confirm_delete", name) : T("msg.fpauth.fp_delete", slot),
                ct => revision is { } expected
                    ? AppServices.Pipe.ChangeRoutingAsync(expected, RoutingAction.DeleteFingerprint, slot, ct: ct)
                    : AppServices.Pipe.FpDeleteAsync(slot, ct));
            bool refreshed = await RefreshAsync(requireRouting: revision.HasValue);
            if (revision.HasValue && r is null)
            {
                StatusText.Text = refreshed && _routing is { } current
                    ? T((current.Fingers & (1 << slot)) == 0 ? "routing.delete_done" : "routing.delete_present", name)
                    : T("routing.delete_unknown");
            }
            else
            {
                StatusText.Text = r == "ERROR:STALE" ? T("routing.stale")
                    : r is "OK:DELETED" or IpcProtocol.Ok
                        ? revision.HasValue ? T("routing.delete_done", name) : T("msg.fp.delete_ok", slot)
                        : T("common.delete_fail", r ?? "");
            }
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
                string? r = FpAuthDialog.RunCancellable(Window.GetWindow(this),
                    T("msg.fpauth.fp_delete_switch"),
                    ct => AppServices.Pipe.FpDeleteAsync(SwitchSlot, ct));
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

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _refreshing || !ConfirmDiscardEdits()) return;
        DiscardEdits();
        await RefreshAsync();
    }
}
