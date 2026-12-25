using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using H.NotifyIcon;
using ImmurokCommon.Protocol;

namespace ImmurokClient;

public partial class App : Application
{
    private const string ShowSignalName = "immurok-client-show";
    private static Mutex? _mutex;
    /// <summary>本进程是否持有 <see cref="_mutex"/>。第二个实例只是打开了它，没有持有。</summary>
    private static bool _ownsMutex;
    private EventWaitHandle? _showSignal;
    private RegisteredWaitHandle? _showWait;
    private TaskbarIcon? _tray;
    private MainWindow? _window;
    private Views.SetupWizardWindow? _wizard;
    private bool _forceExit;

    protected override void OnStartup(StartupEventArgs e)
    {
        _mutex = new Mutex(true, "immurok-client-singleton", out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            // 已有一个实例驻在托盘：请它把窗口亮出来，自己退出。以前这里什么都不做，
            // 用户从开始菜单再点一次图标只会觉得「点了没反应」。
            try
            {
                if (EventWaitHandle.TryOpenExisting(ShowSignalName, out EventWaitHandle? signal))
                    using (signal) signal.Set();
            }
            catch { /* 叫不醒就算了，照常退出 */ }
            Shutdown();
            return;
        }
        base.OnStartup(e);

        // 第二个实例启动时会置位这个事件（名字不带 Global\，按会话隔离，与上面的互斥量一致）。
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showSignal,
            (_, _) => Dispatcher.BeginInvoke(new Action(ShowExistingUi)), null, Timeout.Infinite, executeOnlyOnce: false);

        // 软件渲染。硬件加速时显卡驱动会在本进程里分配一百多 MB，而且窗口关掉后 WPF 也不归还
        // （2026-11-30 实测：打开过主窗口后私有内存 210 MB → 关窗后仍有 190 MB；软件渲染下是
        // 85 MB → 69 MB）。这里只有设置页和几个小动画，CPU 画绰绰有余；Mica 背景由 DWM 合成，不受影响。
        // 必须在创建任何窗口之前设。
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        // 全局异常兜底：记录到 %AppData%\immurok\client-error.log 并弹窗，避免静默崩溃。
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // 多语言：按已保存的语言初始化，未设置则默认英语（与 macOS 支持语言一致）。
        ImmurokClient.Localization.Loc.Instance.SetLanguage(
            ImmurokClient.Services.ClientSettings.Language ?? ImmurokClient.Localization.Loc.DefaultLanguage);

        // 托盘常驻：关闭主窗口不退出进程，退出走托盘菜单。
        // 主窗口用到才建、关掉就销毁（见 EnsureWindow）：进程大部分时间只是驻在托盘里等指纹信号，
        // 以前开机就把整个窗口和导航页建好、关窗只是隐藏，白占着一百多 MB。
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _tray = new TaskbarIcon
        {
            ToolTipText = "immurok",
            // 必须指向 .ico（H.NotifyIcon 要把流转成 System.Drawing.Icon，PNG 会抛 ArgumentException）
            IconSource = new BitmapImage(new Uri("pack://application:,,,/Assets/immurok.ico")),
        };
        var menu = new ContextMenu();
        var openItem = new MenuItem { Header = Localization.Loc.Instance.T("tray.open") };
        openItem.Click += (_, _) => ShowWindow();
        var wizardItem = new MenuItem { Header = Localization.Loc.Instance.T("tray.wizard") };
        wizardItem.Click += (_, _) => ShowSetupWizard();
        var exitItem = new MenuItem { Header = Localization.Loc.Instance.T("tray.exit") };
        exitItem.Click += (_, _) =>
        {
            _forceExit = true;
            _tray?.Dispose();
            Shutdown();
        };
        menu.Items.Add(openItem);
        menu.Items.Add(wizardItem);
        menu.Items.Add(exitItem);
        _tray.ContextMenu = menu;
        _tray.TrayMouseDoubleClick += (_, _) => ShowWindow();
        _tray.ForceCreate();

        // 首屏：该走向导就只弹向导；否则已绑定的机器上启动（通常是开机自启）不弹主窗口，只驻托盘。
        _ = ShowStartupUiAsync();

        // 开机自启：首次运行默认开启；之后只在安装路径变化时校正，不覆盖用户的选择。
        // 注入必须由本进程（用户会话）完成，客户端不常驻就等于功能静默失效。
        Services.AutoStart.SyncOnStartup();

        // 指纹触发注入：后台轮询服务端信号，命中前台注入项时自动填入密码。
        Services.AppServices.Injection.Start();

        // 应用升级检查：每天自动查一次 GitHub Release，发现新版只用托盘通知提示（不自动下载安装），
        // 点通知打开关于页，由用户点「立即更新」。同一版本只提示一次；关于页一直能看到并手动再查。
        _tray.TrayBalloonTipClicked += (_, _) => GoToAbout();
        Services.AppUpdate.StartDailyCheck(release =>
        {
            try
            {
                _tray?.ShowNotification(
                    Localization.Loc.Instance.T("msg.appupdate.notify_title"),
                    Localization.Loc.Instance.T("msg.appupdate.notify_body", release.Version));
            }
            catch { /* 通知被系统禁用等：关于页仍会显示新版本 */ }
        });
    }

    /// <summary>
    /// 首屏决策（docs/setup-wizard-flow.md「何时弹出」的 Windows 版）：
    /// 用户从未点过向导的「完成 / 稍后再说」，或本机还没绑定设备，或服务连不上、锁屏组件（CP）没登记，
    /// 就弹设置向导（未绑定时不看「稍后再说」标记——没绑定什么功能都用不了）；否则只驻托盘。
    /// </summary>
    private async System.Threading.Tasks.Task ShowStartupUiAsync()
    {
        // 开机自启时服务可能比客户端晚几秒就绪：多问几次再下「服务没起来」的结论，
        // 否则每次开机都会误弹一次向导。
        string? pair = null;
        for (int i = 0; i < 5 && pair is null; i++)
        {
            if (i > 0) await System.Threading.Tasks.Task.Delay(2000);
            pair = await Services.AppServices.Pipe.SendAsync(
                $"{IpcProtocol.Pair}:{IpcProtocol.PairStatus}", timeoutMs: 3000);
        }
        bool serviceUp = pair is not null;
        bool paired = pair?.Contains("PAIRED") == true && !pair.Contains("UNPAIRED");

        if (!Services.ClientSettings.SetupCompleted || !serviceUp || !paired
            || !Services.SystemComponents.IsCredentialProviderRegistered())
            ShowSetupWizard();
    }

    /// <summary>打开设置向导（已开着就提到前台）。托盘菜单、设置页、启动时共用。</summary>
    public void ShowSetupWizard()
    {
        if (_wizard is not null)
        {
            _wizard.WindowState = WindowState.Normal;
            _wizard.Activate();
            return;
        }
        _wizard = new Views.SetupWizardWindow();
        _wizard.Closed += (_, _) =>
        {
            _wizard = null;
            if (!_forceExit)
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(ReleaseMemory));
        };
        _wizard.Show();
        _wizard.Activate();
    }

    /// <summary>
    /// 主窗口按需创建。关闭即销毁：摘掉引用，等界面线程空下来做一次回收，把窗口、导航页
    /// 和它们的渲染资源还给系统。再次打开是重新建一个，慢几百毫秒，换来驻托盘时的内存。
    /// </summary>
    private MainWindow EnsureWindow()
    {
        if (_window is not null) return _window;

        var window = new MainWindow();
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window)) _window = null;
            if (_forceExit) return;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(ReleaseMemory));
        };
        return _window = window;
    }

    /// <summary>
    /// 窗口关掉之后的回收。跑两轮：第一轮让终结器把 WPF 的非托管渲染资源放掉，第二轮收它们留下的对象。
    /// Aggressive 会把腾出来的堆退还给系统，而不是留着等下次分配——驻托盘时没有「下次」。
    /// </summary>
    private void ReleaseMemory()
    {
        if (_window is not null || _wizard is not null) return; // 又打开了，别在用户操作时卡一下
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    private void ShowWindow()
    {
        MainWindow window = EnsureWindow();
        window.Show();
        window.WindowState = WindowState.Normal;
        window.Activate();
    }

    /// <summary>应用更新通知的落点：关于页。</summary>
    public void GoToAbout() { ShowWindow(); _window?.GoToAbout(); }

    /// <summary>「功能」页安全横幅「查看详情」的落点：状态页。</summary>
    public void GoToStatus() { ShowWindow(); _window?.GoToStatus(); }

    /// <summary>未配对引导的落点：设备页的配对按钮。</summary>
    public void GoToPairing() { ShowWindow(); _window?.GoToPairing(); }

    protected override void OnExit(ExitEventArgs e)
    {
        // 第二个实例（发现已有实例后直接 Shutdown 的那个）也会走到这里：它没启动过注入、没建托盘，
        // 也不持有互斥量。以前无条件 ReleaseMutex，在它身上抛 ApplicationException，
        // 每多点一次图标就在事件日志里留一条崩溃记录（2026-12 用户报告）。
        if (_ownsMutex)
        {
            Services.AppServices.Injection.Stop();
            _showWait?.Unregister(null);
            _showSignal?.Dispose();
            _tray?.Dispose();
            try { _mutex?.ReleaseMutex(); } catch (ApplicationException) { /* 不在创建它的线程上退出 */ }
        }
        _mutex?.Dispose();
        base.OnExit(e);
    }

    /// <summary>用户又启动了一次客户端：向导开着就把向导提到前台，否则打开主窗口。</summary>
    private void ShowExistingUi()
    {
        if (_forceExit) return;
        if (_wizard is not null) ShowSetupWizard();
        else ShowWindow();
    }

    /// <summary>
    /// 全局未处理异常兜底：写日志 + 弹窗给出可见错误，并标记已处理避免直接崩溃。
    /// 之前缺这个处理器，UI 里任何异常都会静默终止进程（如「点确定后没反应/没保存」）。
    /// </summary>
    private void OnDispatcherUnhandledException(
        object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs args)
    {
        try
        {
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "immurok");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "client-error.log"),
                $"[{DateTime.Now:O}] {args.Exception.GetType().Name} (0x{args.Exception.HResult:X8})\n{new System.Diagnostics.StackTrace(args.Exception, false)}\n\n");
        }
        catch { /* 记录失败就算了 */ }

        try
        {
            MessageBox.Show(args.Exception.ToString(), "immurok",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch { /* 弹窗失败也不再抛 */ }

        args.Handled = true; // 不让未处理异常直接终止进程
    }
}
