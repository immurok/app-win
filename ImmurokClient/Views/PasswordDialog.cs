using System.Threading.Tasks;
using System.Windows;
using ImmurokCommon.Protocol;
using System.Windows.Controls;
using ImmurokClient.Localization;
using ImmurokClient.Services;
using Wpf.Ui.Controls;
using WpfButton = Wpf.Ui.Controls.Button;

namespace ImmurokClient.Views;

/// <summary>
/// 代码构建的登录密码输入对话框：一个掩码字段，回车 / 确定时当场问 Windows 这个密码能不能用于解锁
/// （<see cref="LogonCheck"/>），不认就留在框里报错、全选等重输。纯代码，随应用主题渲染（与 FormDialog 同一套外观）。
///
/// 以前是「输入 + 确认」两个字段：那是只存不验时防手误用的。现在 Windows 自己会告诉我们对不对，
/// 再让人输两遍就是多余的。
/// </summary>
internal static class PasswordDialog
{
    // 两个设置入口都在收集密码前检查。最终授权仍由服务和设备执行。
    internal static async Task<string?> CheckDeviceAsync()
    {
        var pipe = AppServices.Pipe;
        var loc = Loc.Instance;
        string? status = await pipe.StatusAsync();
        if (status is null) return loc.T("msg.setup.pass_noservice");
        if (status.Split(IpcProtocol.Sep) is not [IpcProtocol.Status, "1", ..])
            return loc.T("wizard.pair.need.connect");

        string? pair = await pipe.PairStatusAsync();
        if (pair is null) return loc.T("msg.setup.pass_noservice");
        if (pair == $"{IpcProtocol.Ok}:PAIRED:{IpcProtocol.PairKeyMismatch}")
            return loc.T("device.pair.key_mismatch");
        if (pair == $"{IpcProtocol.Ok}:UNPAIRED" || pair == $"{IpcProtocol.Ok}:PAIRED:{IpcProtocol.PairKeyMissing}")
            return loc.T("wizard.password.need.pair");
        if (pair != $"{IpcProtocol.Ok}:PAIRED") return loc.T("common.read_fail", pair);

        // 只统计认证槽 0–4。旧固件或临时读取失败时，交由保存请求判断。
        string? slots = await pipe.FpSlotsAsync();
        if (slots?.Split(IpcProtocol.Sep) is [IpcProtocol.Ok, var bits, ..]
            && byte.TryParse(bits, out byte bitmap) && (bitmap & 0x1f) == 0)
            return loc.T("msg.setup.need_fp");
        return null;
    }

    /// <summary>
    /// 返回 (是否确定, 密码)。取消返回 (false, "")。返回 true 时密码已通过校验
    /// （或校验下不了结论——账户锁定、Entra 账户等，见 <see cref="LogonCheck"/>，照旧放行）。
    /// </summary>
    public static (bool ok, string password) Show(Window? owner, string title)
    {
        string logonName = LogonName.Current();
        var win = new FluentWindow
        {
            Title = title,
            Width = 400,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ExtendsContentIntoTitleBar = true,
            WindowBackdropType = WindowBackdropType.Mica,
            ShowInTaskbar = false,
            // FluentWindow 的默认样式带 MinWidth=460 / MinHeight=320：内容矮于 320 的小对话框
            // 会在底部多出一截空白，SizeToContent 形同虚设。清掉下限，让窗口贴合内容。
            MinWidth = 0,
            MinHeight = 0,
        };
        if (owner is not null) win.Owner = owner;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var titleBar = new TitleBar { Title = title, ShowMaximize = false, ShowMinimize = false };
        Grid.SetRow(titleBar, 0);
        root.Children.Add(titleBar);

        var panel = new StackPanel { Margin = new Thickness(24, 8, 24, 24) };
        Grid.SetRow(panel, 1);
        root.Children.Add(panel);

        panel.Children.Add(Helpers.Ui.Text(Loc.Instance.T("dialog.pass.enter"), "FieldLabel"));
        // WPF-UI 的 PasswordBox：与其它输入框同一套外观，自带「显示密码」按钮。
        var pb1 = new Wpf.Ui.Controls.PasswordBox();
        panel.Children.Add(pb1);

        // 设置页和向导都从这里输密码：无密码账户的用户在这一步最需要知道「不是你输错了」。
        if (Services.LogonName.IsEntraAccount())
        {
            var helloNote = Helpers.Ui.Text(Loc.Instance.T("features.unlock.entra_account"), "CaptionCaution");
            helloNote.Margin = new Thickness(0, 8, 0, 0);
            helloNote.TextWrapping = TextWrapping.Wrap;
            panel.Children.Add(helloNote);
        }

        var errText = Helpers.Ui.Text("", "CaptionCritical");
        errText.Margin = new Thickness(0, 8, 0, 0);
        errText.TextWrapping = TextWrapping.Wrap;
        errText.Visibility = Visibility.Collapsed;
        panel.Children.Add(errText);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 24, 0, 0),
        };
        var okBtn = new WpfButton
        {
            Content = Loc.Instance.T("common.ok"),
            Appearance = ControlAppearance.Primary,
            MinWidth = 96,
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true,
        };
        var cancelBtn = new WpfButton
        {
            Content = Loc.Instance.T("common.cancel"),
            Appearance = ControlAppearance.Secondary,
            MinWidth = 96,
            IsCancel = true,
        };
        buttons.Children.Add(okBtn);
        buttons.Children.Add(cancelBtn);
        panel.Children.Add(buttons);

        bool ok = false;
        string result = "";
        bool closed = false;
        win.Closed += (_, _) => closed = true;
        okBtn.Click += async (_, _) =>
        {
            string p1 = pb1.Password;
            if (string.IsNullOrEmpty(p1))
            {
                errText.Text = Loc.Instance.T("dialog.pass.empty");
                errText.Visibility = Visibility.Visible;
                return;
            }

            // 校验可能要一两秒（域账户会去问域控）：期间锁住输入，免得连按回车重复提交。
            okBtn.IsEnabled = pb1.IsEnabled = false;
            errText.Visibility = Visibility.Collapsed;
            LogonCheck.Result check = await System.Threading.Tasks.Task.Run(() => LogonCheck.Verify(logonName, p1));
            if (closed) return; // 校验途中点了取消

            if (check == LogonCheck.Result.Rejected)
            {
                // 本机账户一句话就够，写在框里；微软账户要讲清「密码没错也可能被拒」和三步解法，
                // 挤在 400 宽的输入框里读不下去，单独弹窗。
                if (LogonCheck.IsMicrosoftAccount())
                {
                    ShowMicrosoftAccountHelp(win, title);
                }
                else
                {
                    errText.Text = Loc.Instance.T("msg.setup.pass_rejected");
                    errText.Visibility = Visibility.Visible;
                }
                okBtn.IsEnabled = pb1.IsEnabled = true;
                // 清空重输：密码是掩码的，错了也看不出错在哪，留着没有用。
                pb1.Clear();
                pb1.Focus();
                return;
            }

            ok = true;
            result = p1;
            win.Close();
        };
        cancelBtn.Click += (_, _) => { ok = false; win.Close(); };

        win.Content = root;
        win.Loaded += (_, _) => pb1.Focus();
        win.ShowDialog();

        return (ok, result);
    }

    private static void ShowMicrosoftAccountHelp(Window owner, string title)
        => MessageDialog.Inform(owner, title, Loc.Instance.T("msg.setup.pass_rejected_msa"), MessageKind.Warning);
}
