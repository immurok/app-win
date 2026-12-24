using System.Runtime.InteropServices.WindowsRuntime;
using ImmurokCommon.Ble;
using ImmurokCommon.Diagnostics;
using ImmurokCommon.Models;
using ImmurokService.Security;
using Microsoft.Extensions.Logging;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace ImmurokService.Ble;

/// <summary>
/// WinRT GATT 通信核心，移植自 macOS <c>BLEManager.swift</c>。
///
/// 连接模型（Windows 特有，与 macOS 一致的思路）：immurok 设备是**已配对的 BLE HID 键盘**，
/// 由系统自动保持连接。因此这里**不扫描广播**，而是枚举本机已配对/已连接的蓝牙设备，
/// 找到暴露 immurok 自定义服务 UUID 的那台，直接访问其 GATT（CMD/RSP 特征）。
///
/// 封包格式（写 CMD 特征）：<c>[command:1][length:1][payload...]</c>。
/// 通知从 RSP 特征以 Notify 到达；异步事件（0x21/0x23/0x11/0xF0/0xE1）单独路由，
/// 其余视为在途命令的响应。
/// </summary>
public sealed partial class BleManager : IAsyncDisposable
{
    private readonly ILogger<BleManager> _log;
    private readonly ImmurokSecurity _security;
    private readonly UserProfiles _profiles;

    private DeviceWatcher? _watcher;
    private BluetoothLEDevice? _device;
    private GattDeviceService? _service;
    private GattCharacteristic? _cmdChar;
    private GattCharacteristic? _rspChar;

    // 向 Windows 申请的连接参数（Win11 22H2+ API）。对象存活期间申请有效，断开时释放。
    // **只做兜底，不无条件申请**：系统预设的 slave latency 全是 0（Balanced = 30–60 ms / 0 / 4 s），
    // 申请存活期间 Windows 一直按它压着，固件自己谈 latency 20 的请求全被挡掉，设备每 60 ms 醒一次。
    // 多数机器上 Windows 建链后 1 s 内就按设备 PPCP 给 60 ms / 20 / 6 s（2026-11-11 实测），不需要申请；
    // 只有个别环境（Parallels + USB dongle 见过 7.5 ms / 0 / 2 s）supervision timeout 太短，
    // 固件做 ECDSA（~2 s 阻塞）要求 timeout ≥ 3 s 否则回 0xE1 拒签，这时才申请 Balanced。
    private BluetoothLEPreferredConnectionParametersRequest? _connParamsRequest;
    private const int MinLinkTimeoutMs = 3000;
    private static readonly TimeSpan ConnParamsSettleDelay = TimeSpan.FromSeconds(3);
    /// <summary>本次会话最近一条 0xF0 通知里的 supervision timeout（10 ms 单位）；0 = 还没收到。</summary>
    private int _devLinkTimeout10ms;

    // OTA：独立服务/特征，与主命令通道分开。
    // 注意：OTA 特征是 Read/Write 型，无 Notify —— macOS 端采用「写入后轮询读取」
    // （固件异步操作未完成时返回空数据，主机每 0.2s 重读），此处照搬该模型。
    private GattDeviceService? _otaService;
    private GattCharacteristic? _otaChar;
    private readonly SemaphoreSlim _otaGate = new(1, 1);

    // 命令串行化：确保同一时刻只有一条命令在途（对齐 macOS commandInFlight）。
    private readonly SemaphoreSlim _cmdGate = new(1, 1);

    // 结果缓冲区串行化：KEY_GETPUB / KEY_GENERATE / KEY_SIGN 先把结果放进固件里唯一的一块结果缓冲区，
    // 再用若干条 KEY_RESULT 分块读出。_cmdGate 只保证单条命令不交错，管不到这「一组」命令——
    // 2026-12-13 实测：生成 SSH 钥匙后 agent 在后台重读身份，同时 Keys 页整批重读列表，两边的
    // GETPUB / RESULT 交错，列表缓存记下的 29 个指纹是两把钥匙拼出来的、对不上任何一把。
    // 签名同理（别处读公钥会覆盖签名结果），所以三处整段持有这把锁。
    private readonly SemaphoreSlim _resultGate = new(1, 1);
    private TaskCompletionSource<byte[]?>? _pendingResponse;
    private ImmurokCommand _pendingCommandCode; // 在途命令码（用于「首个进度帧兼作 ENROLL_START ack」）
    private readonly object _pendingLock = new();

    // 连接串行化：避免 DeviceWatcher.Added 与启动查找并发重复连接。
    private readonly SemaphoreSlim _connectGate = new(1, 1);

    // ---- 新配对设备插队 ----
    // 全量探测是串行占着 _connectGate 做的，不在身边的鼠标/手柄每台要等到连接超时（最长 2×20 s）。
    // 用户此时在系统蓝牙里配上 immurok，watcher 的 Added 只能排在后面——0.7.4 实测从配对到连上 54 s。
    // 所以枚举完成之后才出现的设备走优先通道：打断在途的普通探测（仅限「识别是不是 immurok」阶段，
    // 认出来之后的建链不打断），普通探测在有优先者等待时不去抢锁。
    private int _priorityWaiters;                 // 正在等 _connectGate 的优先连接数
    private readonly object _probeLock = new();
    private CancellationTokenSource? _probeCts;   // 在途普通探测的识别阶段；认出 immurok 后置空
    private string? _probeDeviceId;
    private volatile bool _watcherEnumerated;     // watcher 初始枚举已结束：此后的 Added 才是新配对的设备

    // ---- 回连看门狗 ----
    // DeviceWatcher 的 Added/Updated 原本是唯一的重连触发源，但它靠不住：
    //   · 系统睡眠/休眠恢复、蓝牙适配器重置后 watcher 会静默变成 Stopped/Aborted，
    //     之后再也不回调，服务就一直断着直到重启；
    //   · Updated 只在被监听的属性**变化**时触发，错过那个沿就永远等下去；
    //   · TryConnectDeviceAsync 中途失败（GATT 忙、特征枚举空）后没有任何重试。
    // 实测即使走运能自愈也要 30–40 秒。这里加一个低频轮询兜底，自己去找、去连。
    private Timer? _reconnectTimer;
    private int _reconnectBusy;          // 0/1：tick 防重入
    private int _backoffIndex;
    private DateTime _lastTickUtc;
    private int _lastArmedSec;
    /// <summary>
    /// 退避节奏（秒）。断开后先密集试几次（设备多半就在手边），长时间找不到就拉到 60s ——
    /// 那时设备已经不在身边，快慢没有意义，只剩待机功耗有意义。
    /// </summary>
    private static readonly int[] BackoffSec = { 2, 2, 3, 5, 8, 13, 20, 30, 60 };
    /// <summary>在线时的巡检间隔。只做「链路还活着吗 / 是不是刚睡醒」两项检查，不扫描。</summary>
    private const int ConnectedTickSec = 5;
    /// <summary>每隔多少轮退避扫描做一次「强制探测」（连系统报告未连接的设备也试）。</summary>
    private const int ForceProbeEvery = 5;
    private int _scanRounds;
    /// <summary>上次成功连上的设备 id，跨断开保留，用于优先探测。</summary>
    private string? _lastKnownDeviceId;

    /// <summary>
    /// 连接路径上每个 WinRT 调用的上限。这些调用本身没有超时：蓝牙在调用途中断电
    /// （入睡、适配器被拔）时可能永不返回，而它们是在 _connectGate 里、看门狗的一拍里等的——
    /// 卡住一次，连接锁不放、单次触发的定时器不再武装，服务就一直断到重启。
    /// </summary>
    private const int WinRtTimeoutMs = 20000;
    /// <summary>写 CMD 的上限。正常 2 s 内回 ATT ACK（slave latency 20 ≈ 1.3 s）。</summary>
    private const int WriteTimeoutMs = 10000;
    /// <summary>本次会话建立的时刻。用于忽略建链瞬间可能补发的 Connected 事件。</summary>
    private DateTime _sessionStartUtc;
    private static readonly TimeSpan SessionSettle = TimeSpan.FromSeconds(3);
    /// <summary>连续「写成功但等不到回包」的次数；收到任何通知即清零。</summary>
    private int _rspTimeouts;
    private const int RspTimeoutsBeforeRebuild = 2;
    /// <summary>在线巡检时，本拍比预期晚这么多就怀疑进程被冻过（短睡眠 / Modern Standby），主动探活。</summary>
    private const int StallProbeSec = 3;
    /// <summary>
    /// 在线且这么久没收到任何通知就主动探活一次。兜的是「链路悄悄断过又被 Windows 的 HID 拉回来、
    /// 而 ConnectionStatusChanged 一次都没来」：固件每次断连清 RSP 的 CCCD，旧会话从此收不到通知，
    /// 设备上表现为触摸只闪黄灯（hidkbd.c「app not connected」分支），服务却一直显示已连接。
    /// 空闲时没有任何命令在跑，上面几条检测都触发不了，用户只能重启。
    /// 成本：每分钟一条 GET_STATUS（latency 20 下一次往返），有通知往来时不发。
    /// </summary>
    private const int IdleProbeSec = 60;
    /// <summary>睡眠恢复后，这么近的时间内收到过设备数据就认为会话是活的，不必再探活。</summary>
    private const int ResumeRecentRxMs = 10_000;
    /// <summary>最近一次收到通知（或会话建立）的时刻，Environment.TickCount64。</summary>
    private long _lastRxTick;

    // 配对：设备按键后异步送来 33B 公钥。
    private TaskCompletionSource<byte[]>? _pendingPairPubKey;

    // 统一指纹门：命令回 [0x11 WAIT_FP] 后，等设备的最终结果通知。
    //   0x07 = 按错指纹（累计 3 次失败判负）；0x06 = 超时/终止；0x10 = 门已通过(继续等结果)；
    //   其余 = 结果字节（如 SLOT_CLEAR 的 [status]、OTP 的 [OK][6 位]）。
    private TaskCompletionSource<byte[]?>? _pendingFpGate;

    /// <summary>指纹门 / 签名失败原因，供终端提示给出明确错误。</summary>
    public enum SignFailure { None, LinkParams, FingerprintRejected, Timeout, Cancelled, Disconnected, Error }

    // 最近一次指纹门以 null 结束的原因（门内各出口在 TrySetResult(null) 之前写入）。
    private SignFailure _lastGateFailure;

    // 读秘密命令的主机侧指纹门预算（设计稿 §3.6 过渡方案），见 GateBudget 的注释。
    private readonly GateBudget _gateBudget = new();
    public GateBudget GateBudget => _gateBudget;
    private int _fpGateFails;

    /// <summary>进入指纹门（设备开始等待触摸）。用于终端提示。</summary>
    public event Action? FpGateRequired;

    /// <summary>指纹已通过、开始签名（设备回 0x10）。</summary>
    public event Action? FpGateApproved;

    /// <summary>指纹门期间按错指纹的回调（剩余次数）。</summary>
    public event Action<int>? FpGateAttemptFailed;

    private volatile bool _connected;
    private string? _connectedDeviceId;

    public bool IsConnected => _connected;
    public string? DeviceName { get; private set; }

    // ---- 对外事件（供 Worker / 上层订阅）----

    /// <summary>收到并通过 HMAC 验签的签名指纹匹配（0x21）。参数：pageId。</summary>
    public event Action<ushort>? SignedFingerprintMatched;
    public event Action? SignedScreenUnlockMatched;

    /// <summary>
    /// 设备的长按锁屏请求（0x23，手指在传感器上按住 ≥1.6s）。与 0x21 指纹匹配相互独立，
    /// 无论指纹是否匹配都会触发，由消费方决定忽略还是执行（见 Worker.OnLockRequested）。
    /// </summary>
    public event Action? LockRequested;

    // 指纹诊断模式（FP:DIAG 流开着、且设备已确认）。此时 0x24 帧读作触摸上报，0x23 长按只转给
    // 测试窗口、不锁屏。只在模式开着时认 0x24，免得 8 字节的命令回包被误读。
    private volatile bool _fpDiagActive;

    /// <summary>诊断模式下的一次触摸结局（0x24）。</summary>
    public event Action<FpDiagEvent>? FpDiagTouch;

    /// <summary>诊断模式下的长按（0x23）：只显示，不触发 <see cref="LockRequested"/>。</summary>
    public event Action? FpDiagLongPress;

    /// <summary>指纹录入进度事件（0x11）。参数：事件、当前次数 current、总次数 total。</summary>
    public event Action<FpEnrollEvent, int, int>? EnrollProgress;

    /// <summary>配对流程的实时阶段。</summary>
    public enum PairStage
    {
        /// <summary>登记第二台主机的第 1 步：设备在等已登记指纹。</summary>
        WaitFingerprint,
        /// <summary>等物理按键。首次配对是唯一一步；登记第二台主机时是第 2 步。</summary>
        WaitButton,
        /// <summary>已按键，设备正在算 ECDH。</summary>
        Computing,
        /// <summary>指纹门里按错了手指，设备仍在等（参数=剩余次数）。</summary>
        FingerprintRejected,
    }

    /// <summary>配对进度。参数：阶段、剩余重试次数（仅 FingerprintRejected 有意义，其余为 -1）。</summary>
    public event Action<PairStage, int>? PairProgress;

    /// <summary>当前配对指纹门里已按错的次数（对齐固件 FP_GATE_MAX_RETRIES=3）。</summary>
    private int _pairFpFails;
    private const int PairFpMaxRetries = 3;

    /// <summary>连接状态变化。</summary>
    public event Action<bool>? ConnectionChanged;

    public BleManager(ILogger<BleManager> log, ImmurokSecurity security, UserProfiles profiles)
    {
        _log = log;
        _security = security;
        _profiles = profiles;
        _profiles.ActiveChanged += OnActiveUserChanged;
    }

    /// <summary>
    /// 当前用户换了人：正连着的设备是上一个用户的，绑定密钥也换成了新用户的那一把。
    /// 丢掉这条会话，回到最快的节奏去找新用户自己的设备（他认领过的优先）。
    /// </summary>
    private void OnActiveUserChanged()
    {
        _log.LogInformation("当前用户已切换，重新选择设备");
        _lastKnownDeviceId = _profiles.ActiveDeviceId;
        _gateBudget.Reset(); // 上一个用户触摸换来的免门额度不能留给下一个用户
        // 「不连」的原因是相对上一个用户说的，换人后重新判断、重新记日志。
        Volatile.Write(ref _claimedSkipTick, long.MinValue);
        Interlocked.Exchange(ref _lastRefusal, -1);
        if (_connected) HandleDisconnect();
        else KickReconnect();
    }

    // ---- 「不连」的原因：给日志和界面 ----
    // MayConnect 拒绝时以前一声不吭，日志里只剩一句「未在已配对设备中找到 immurok」，
    // 和设备真不在身边分不出来（2026-12 用户报告排查时踩到）。

    private long _claimedSkipTick = long.MinValue;
    private int _lastRefusal = -1;            // 上次记日志时的 ConnectVerdict
    private long _lastRefusalLogTick;
    /// <summary>看门狗最慢 60 s 扫一轮，留出一轮半的余量。</summary>
    private const int ClaimedHintWindowMs = 90_000;
    private const int RefusalLogEveryMs = 10 * 60_000;

    /// <summary>
    /// 最近一轮扫描里，有一台系统蓝牙已连接的设备因为记在本机另一个 Windows 账户名下而没去连。
    /// 仅供界面提示：被认领的 id 不一定就是用户手里这台，但「系统显示已连接、App 却不连」时多半是。
    /// </summary>
    public bool ClaimedByOtherUserSeen
    {
        get
        {
            long t = Volatile.Read(ref _claimedSkipTick);
            return !_connected && t != long.MinValue && Environment.TickCount64 - t < ClaimedHintWindowMs;
        }
    }

    /// <summary>原因变了立刻记一条，不变则十分钟一条——扫描每几秒一轮，不能每轮都刷。</summary>
    private void NoteConnectRefused(UserProfiles.ConnectVerdict verdict)
    {
        long now = Environment.TickCount64;
        int v = (int)verdict;
        if (Interlocked.Exchange(ref _lastRefusal, v) == v
            && now - Volatile.Read(ref _lastRefusalLogTick) < RefusalLogEveryMs) return;
        Volatile.Write(ref _lastRefusalLogTick, now);

        if (verdict == UserProfiles.ConnectVerdict.NoActiveUser)
            _log.LogWarning("不连接设备：还没认出当前用户（控制台上没人登录，或用户只在远程桌面会话里）");
        else
            _log.LogWarning("不连接设备：它记在本机另一个 Windows 账户名下（那个账户登录时才连；要换人用需先在那个账户里解除绑定）");
    }

    // ============ 发现 / 连接（枚举已配对设备）============

    /// <summary>
    /// 启动设备发现：先立即查一遍已配对设备，再用 DeviceWatcher 持续监听
    /// 设备的出现/消失（用于重连）。
    /// </summary>
    public void StartScan()
    {
        if (_watcher is not null) return;

        // 选择器：已配对的 BLE 设备。逐个探测是否暴露 immurok 服务。
        string selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
        _watcher = DeviceInformation.CreateWatcher(
            selector,
            new[] { "System.Devices.Aep.IsConnected" },
            DeviceInformationKind.AssociationEndpoint);

        _watcher.Added += OnDeviceAdded;
        _watcher.Updated += OnDeviceUpdated;
        _watcher.Removed += OnDeviceRemoved;
        _watcherEnumerated = false;
        _watcher.EnumerationCompleted += OnEnumerationCompleted;
        _watcher.Start();
        _log.LogInformation("开始查找已配对的 immurok 设备…");

        // 启动即查一遍，命中立即连（不必等 watcher 回调）。
        _ = ScanOnceAsync(verbose: true, probeAll: true);

        StartReconnectWatchdog();
    }

    // ============ 回连看门狗 ============

    private void StartReconnectWatchdog()
    {
        if (_reconnectTimer is not null) return;
        _lastTickUtc = DateTime.UtcNow;
        _lastArmedSec = BackoffSec[0];
        _reconnectTimer = new Timer(OnReconnectTick, null,
            TimeSpan.FromSeconds(_lastArmedSec), Timeout.InfiniteTimeSpan);
    }

    private void ArmReconnect(int seconds)
    {
        _lastArmedSec = seconds;
        try { _reconnectTimer?.Change(TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { /* 服务停止中 */ }
    }

    private async void OnReconnectTick(object? _)
    {
        // 单次触发 + 每拍重新武装，所以正常不会重入；扫描慢过一拍时这道闸兜底。
        if (Interlocked.Exchange(ref _reconnectBusy, 1) == 1) return;
        try
        {
            // _lastTickUtc 在上一拍的 finally 里记（即武装定时器的时刻），所以 gap 不含扫描耗时。
            // 以前在拍首记：一次全量探测超过 20 s 就被误判成「刚睡醒」，把刚建好的链路强拆一次。
            TimeSpan gap = DateTime.UtcNow - _lastTickUtc;

            // 睡眠/休眠检测：进程被冻住时定时器不走，醒来后这一拍的实际间隔远大于预期。
            // 不用 SystemEvents.PowerModeChanged —— 服务跑在 Session 0，那套广播到不到手
            // 取决于系统版本，靠不住；时间跳变是自证的。
            if (gap > TimeSpan.FromSeconds(_lastArmedSec + 20))
            {
                _log.LogInformation("检测到系统从睡眠/休眠恢复（本拍实际间隔 {Sec}s），重建设备监听并复核会话",
                    (int)gap.TotalSeconds);
                _backoffIndex = 0;

                // 以前这里不问青红皂白把手里的会话强拆重连，理由是「醒来时链路多半已经没了」。
                // 两种真机情况都不是这样，强拆只会制造一段设备认为 App 没连着的空档——
                // 这段时间触摸只闪一下黄灯就被丢掉，用户在锁屏上摸了没反应：
                //   · 会话是醒来后新建的：定时器要过好几秒才补上这一拍，而用户摸一下设备、watcher 的
                //     回调 2 秒内就把会话建好了。拆掉后在 60 ms / latency 20 的链路上重做服务发现要
                //     十来秒（2026-11-30 用户日志：07:54:53 建好，:57 被拆，07:55:10 才重新建好）。
                //   · 会话活过了睡眠：只支持 S0 低电量待机（Modern Standby）的机器，蓝牙链路在待机
                //     期间一直连着。2026-12-02 开发机：待机 14 分钟后醒来，指纹匹配通知从旧会话上
                //     照常收到并解了锁，2.5 秒后会话被强拆重建。
                // 所以改成求证：系统说断了才按断开处理；系统说连着就看醒来后有没有收到过设备的数据，
                // 没有再发一条命令探活（固件每次断连都清通知订阅，链路断过又被 HID 拉回来的话，
                // 探活收不到回包，照样会重建）。
                RestartWatcher(); // watcher 在睡眠后可能已停摆；已连接时它内部那次扫描不会碰设备
                MarkDisconnectedIfLinkDead(force: false);
                if (_connected)
                {
                    long idleMs = Environment.TickCount64 - Volatile.Read(ref _lastRxTick);
                    if (idleMs <= ResumeRecentRxMs)
                        _log.LogInformation("醒来后已从设备收到过数据（{Ms} ms 前），会话保留", idleMs);
                    else
                    {
                        _log.LogInformation("系统报告链路仍在，探活确认会话");
                        await ProbeLinkAsync("睡眠恢复").ConfigureAwait(false);
                        if (_connected) _log.LogInformation("探活有回包，会话保留");
                    }
                }
                return;
            }

            // 漏掉的断开：ConnectionStatusChanged 偶尔不来（尤其恢复之后），
            // 直接读设备的连接状态复核，免得抱着一条死链路当成在线。
            MarkDisconnectedIfLinkDead(force: false);

            if (_connected)
            {
                _backoffIndex = 0;
                // 这一拍明显来晚了但又没到「睡眠恢复」的阈值：进程被短暂冻过。期间链路可能断了又被
                // Windows 的 HID 拉回来，ConnectionStatus 读出来是 Connected，可固件每次断连都清 RSP 的
                // CCCD，旧会话已经收不到通知。发一条命令看有没有回包。
                if (gap > TimeSpan.FromSeconds(_lastArmedSec + StallProbeSec))
                    await ProbeLinkAsync($"巡检间隔异常（{(int)gap.TotalSeconds}s）").ConfigureAwait(false);
                else
                {
                    long idleSec = (Environment.TickCount64 - Volatile.Read(ref _lastRxTick)) / 1000;
                    if (idleSec >= IdleProbeSec)
                        await ProbeLinkAsync($"空闲 {idleSec}s").ConfigureAwait(false);
                }
                return;
            }

            // watcher 停摆后不会再有任何回调，必须重建。
            DeviceWatcherStatus? st = _watcher?.Status;
            if (_watcher is null || st is DeviceWatcherStatus.Stopped or DeviceWatcherStatus.Aborted)
            {
                _log.LogWarning("设备监听已停止（Status={Status}），重建", st);
                RestartWatcher();
                return;
            }

            // 稳态只探测系统报告已连接的 AEP（近乎零成本）；每 ForceProbeEvery 轮强制全探一次，
            // 兜住「设备在身边、Windows 却还没把 HID 链路拉起来」这种需要我们主动捅一下的情况。
            bool probeAll = _scanRounds++ % ForceProbeEvery == 0;
            await ScanOnceAsync(verbose: false, probeAll).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "回连轮询异常");
        }
        finally
        {
            Interlocked.Exchange(ref _reconnectBusy, 0);
            _lastTickUtc = DateTime.UtcNow;
            if (_connected)
            {
                _backoffIndex = 0;
                ArmReconnect(ConnectedTickSec);
            }
            else
            {
                ArmReconnect(BackoffSec[Math.Min(_backoffIndex, BackoffSec.Length - 1)]);
                if (_backoffIndex < BackoffSec.Length - 1) _backoffIndex++;
            }
        }
    }

    /// <summary>
    /// 复核链路是否真的还活着。<paramref name="force"/> 用于睡眠恢复：此时
    /// ConnectionStatus 也可能还没刷新，与其信它不如一律按断开重来。
    /// </summary>
    private void MarkDisconnectedIfLinkDead(bool force)
    {
        if (!_connected) return;
        bool dead = force || _device is null;
        if (!dead)
        {
            try { dead = _device!.ConnectionStatus == BluetoothConnectionStatus.Disconnected; }
            catch { dead = true; } // 对象已失效
        }
        if (!dead) return;

        _log.LogWarning("看门狗复核：链路已失效，按断开处理");
        HandleDisconnect();
    }

    /// <summary>
    /// 主动探活：发 GET_STATUS，等不到回包就认定会话已失效（通知订阅丢了）并重建。
    /// 有指纹门 / 命令 / OTA 在途时不探——它们自己会暴露死链路，也免得插进别人的时序。
    /// </summary>
    private async Task ProbeLinkAsync(string why)
    {
        BluetoothLEDevice? dev = _device;
        if (!_connected || dev is null) return;
        if (_pendingFpGate is not null || _cmdGate.CurrentCount == 0 || _otaGate.CurrentCount == 0) return;

        // 先推后计时：探活失败但没重建（期间换了会话）时也别每 5 s 一拍连着探。
        Volatile.Write(ref _lastRxTick, Environment.TickCount64);
        byte[]? r = await SendCommandAsync(ImmurokCommand.GetStatus, timeoutMs: 4000).ConfigureAwait(false);
        if (r is not null) return;
        if (!_connected || !ReferenceEquals(_device, dev)) return; // 期间已经断开 / 重建过

        _log.LogWarning("{Why}后探活无回包，会话已失效（通知订阅丢失），重建", why);
        HandleDisconnect();
    }

    /// <summary>回到最快的重试节奏，下一轮强制全探。</summary>
    private void KickReconnect()
    {
        _backoffIndex = 0;
        _scanRounds = 0;
        ArmReconnect(BackoffSec[0]);
    }

    /// <summary>给 WinRT 异步调用加上限；超时则取消并抛 <see cref="TimeoutException"/>。</summary>
    private static async Task<T> Bounded<T>(Windows.Foundation.IAsyncOperation<T> op, int timeoutMs = WinRtTimeoutMs,
        CancellationToken ct = default)
    {
        try
        {
            // AsTask(ct)：ct 取消时连同底层 WinRT 操作一起取消。
            return await op.AsTask(ct).WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            try { op.Cancel(); } catch { /* ignore */ }
            throw;
        }
    }

    private void RestartWatcher()
    {
        StopScan();
        StartScan(); // 重建 watcher 并立即查一遍
    }

    public void StopScan()
    {
        if (_watcher is null) return;
        _watcher.Added -= OnDeviceAdded;
        _watcher.Updated -= OnDeviceUpdated;
        _watcher.Removed -= OnDeviceRemoved;
        _watcher.EnumerationCompleted -= OnEnumerationCompleted;
        _watcherEnumerated = false;
        try { _watcher.Stop(); } catch { /* ignore */ }
        _watcher = null;
    }

    private const string AepIsConnected = "System.Devices.Aep.IsConnected";

    /// <summary>
    /// 枚举已配对 BLE 设备，探测 immurok 服务并尝试连接。
    /// 启动时跑一次，之后由回连看门狗按退避节奏反复跑，所以要控制成本：
    ///
    /// <para><paramref name="verbose"/>=false 时日志压到 Debug，否则断开期间几秒刷一屏。</para>
    ///
    /// <para><paramref name="probeAll"/>=false 时**只探测系统报告已连接的 AEP**。
    /// FindAllAsync 读的是 PnP 存储，不动射频，基本免费；真正贵的是
    /// FromIdAsync + GetGattServicesAsync(Uncached)——对不在身边的设备，它会发起一次
    /// 连接尝试直到超时，在待机状态下反复做就是实打实的射频功耗。设备不在身边时
    /// 常态就退化成一次注册表查询，由看门狗每隔几轮再强制探一次兜底。</para>
    /// </summary>
    private async Task ScanOnceAsync(bool verbose, bool probeAll)
    {
        LogLevel lvl = verbose ? LogLevel.Information : LogLevel.Debug;
        try
        {
            string selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
            DeviceInformationCollection infos = await Bounded(DeviceInformation.FindAllAsync(
                selector, new[] { AepIsConnected }));

            // 当前用户认领的那台最优先，其次是上次连上的：稳态下一次就命中，不必把耳机鼠标挨个做服务发现。
            string? claimed = _profiles.ActiveDeviceId;
            var ordered = infos.OrderByDescending(i => i.Id == claimed)
                .ThenByDescending(i => i.Id == _lastKnownDeviceId).ToList();

            int probed = 0;
            foreach (DeviceInformation info in ordered)
            {
                if (_connected) break;
                bool aepConnected = info.Properties.TryGetValue(AepIsConnected, out object? v) && v is true;
                if (!probeAll && !aepConnected) continue;
                // 系统蓝牙里连着、却因为记在别的账户名下而不去连的设备：记个时间，界面据此换一句提示
                // （否则用户看到的是「系统显示已连接，App 一直等待蓝牙连接」）。
                if (aepConnected && _profiles.CheckConnect(info.Id) == UserProfiles.ConnectVerdict.ClaimedByOther)
                    Volatile.Write(ref _claimedSkipTick, Environment.TickCount64);
                probed++;
                await TryConnectDeviceAsync(info.Id, info.Name);
            }

            _log.Log(lvl, "已配对 BLE 设备 {Count} 台，探测 {Probed} 台（probeAll={All}）",
                infos.Count, probed, probeAll);
            if (!_connected)
                _log.Log(verbose ? LogLevel.Warning : LogLevel.Debug,
                    "未在已配对设备中找到 immurok（请确认设备已在系统蓝牙里配对并连接）");
        }
        catch (Exception ex)
        {
            _log.Log(lvl, ex, "查找 immurok 设备失败");
        }
    }

    private void OnEnumerationCompleted(DeviceWatcher sender, object args)
    {
        // 只认当前这只 watcher：重建后旧 watcher 迟到的回调不能把新一轮枚举提前标成结束。
        if (ReferenceEquals(sender, _watcher)) _watcherEnumerated = true;
    }

    private async void OnDeviceAdded(DeviceWatcher sender, DeviceInformation info)
    {
        if (_connected) return;
        // 初始枚举期间的 Added 是既有设备（与启动全探重复），照常排队；
        // 枚举结束后才冒出来的是用户刚在系统蓝牙里配对的，插队。
        bool fresh = _watcherEnumerated && ReferenceEquals(sender, _watcher);
        // 不记设备名：这时还不知道它是不是 immurok，用户别的蓝牙设备的名字（常带人名）不该进日志。
        if (fresh) _log.LogInformation("检测到新配对的 BLE 设备，优先探测");
        await TryConnectDeviceAsync(info.Id, info.Name, priority: fresh);
    }

    /// <summary>打断在途的普通探测（识别阶段），给优先连接腾出 _connectGate。正在探的就是同一台时不打断。</summary>
    private void CancelProbeInFlight(string exceptDeviceId)
    {
        lock (_probeLock)
        {
            if (_probeCts is null || _probeDeviceId == exceptDeviceId) return;
            try { _probeCts.Cancel(); } catch (ObjectDisposedException) { /* 刚好结束 */ }
        }
    }

    private async void OnDeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate update)
    {
        // 设备从断开变为已连接时，尝试接上。
        if (_connected) return;
        await TryConnectDeviceAsync(update.Id, null);
        if (_connected) return;

        // 设备刚被 Windows 拉起（IsConnected 变 true）这一下常常接不上：链路还在加密 / GATT 忙。
        // Updated 只在属性变化时来一次，不会再有第二次；而看门狗此时可能已经退避到 60 s 一拍
        // （电脑醒来几分钟后才去摸设备就是这样），于是「摸了没反应，过一分钟自己好了」。
        // 所以这里把节奏拉回最快。只认上次连过的那台，别让鼠标耳机的上下线也来重置退避。
        bool nowConnected = update.Properties.TryGetValue(AepIsConnected, out object? v) && v is true;
        if (nowConnected && (_lastKnownDeviceId is null || update.Id == _lastKnownDeviceId))
        {
            _log.LogInformation("设备已被系统连上但 GATT 会话未建成，回到快速重试");
            KickReconnect();
        }
    }

    private void OnDeviceRemoved(DeviceWatcher sender, DeviceInformationUpdate update)
    {
        if (_connected && update.Id == _connectedDeviceId)
        {
            _log.LogWarning("已连接的 immurok 设备被移除");
            HandleDisconnect();
        }
    }

    /// <summary>
    /// 尝试把某个已配对设备当作 immurok 连接：打开设备 → 查 immurok 服务 UUID →
    /// 若存在则认定为目标设备，拿 CMD/RSP 特征并订阅通知。
    /// </summary>
    private async Task TryConnectDeviceAsync(string deviceId, string? name, bool priority = false)
    {
        if (priority)
        {
            // 先登记再打断：普通探测拿到锁后会复查这个计数，两边总有一边看得到对方。
            Interlocked.Increment(ref _priorityWaiters);
            try
            {
                CancelProbeInFlight(exceptDeviceId: deviceId);
                await _connectGate.WaitAsync();
            }
            finally { Interlocked.Decrement(ref _priorityWaiters); }
        }
        else
        {
            // SemaphoreSlim 不保证先来后到，所以普通探测主动让：有优先者在等就不抢，抢到了也还回去。
            while (true)
            {
                while (Volatile.Read(ref _priorityWaiters) > 0) await Task.Delay(100);
                await _connectGate.WaitAsync();
                if (Volatile.Read(ref _priorityWaiters) == 0) break;
                _connectGate.Release();
            }
        }

        CancellationTokenSource? probeCts = null;

        // 没被会话接管（adopted）的对象统一在 finally 里释放——包括中途超时 / 抛异常的情况。
        BluetoothLEDevice? device = null;
        GattDeviceService? service = null;
        GattDeviceService? otaService = null;
        GattCharacteristic? rsp = null;
        bool rspHooked = false;
        bool adopted = false;
        try
        {
            if (_connected) return;
            // 别的用户认领的设备不碰；控制台上还没人登录时谁的也不连（见 UserProfiles）。
            UserProfiles.ConnectVerdict verdict = _profiles.CheckConnect(deviceId);
            if (verdict != UserProfiles.ConnectVerdict.Allowed)
            {
                NoteConnectRefused(verdict);
                return;
            }

            // 识别阶段（下面两个调用）可被新配对的设备打断；优先连接自己不可打断。
            CancellationToken idCt = default;
            if (!priority)
            {
                probeCts = new CancellationTokenSource();
                lock (_probeLock) { _probeCts = probeCts; _probeDeviceId = deviceId; }
                idCt = probeCts.Token;
                // 登记之前刚好来了优先者（它的打断没看到我们）：直接让位，本轮跳过这台。
                if (Volatile.Read(ref _priorityWaiters) > 0) return;
            }

            device = await Bounded(BluetoothLEDevice.FromIdAsync(deviceId), ct: idCt);
            if (device is null) return;

            // 一次性枚举全部服务（对齐 macOS discoverServices 的做法）——同一设备上
            // 连续多次 GetGattServicesForUuidAsync 会触发 0x80070016 ERROR_BAD_COMMAND。
            GattDeviceServicesResult svc = await Bounded(device.GetGattServicesAsync(BluetoothCacheMode.Uncached), ct: idCt);

            // 识别阶段结束：往后（认出 immurok 后的建链）不再接受打断。
            if (probeCts is not null)
                lock (_probeLock) { if (ReferenceEquals(_probeCts, probeCts)) { _probeCts = null; _probeDeviceId = null; } }

            if (svc.Status != GattCommunicationStatus.Success)
            {
                if (deviceId == _lastKnownDeviceId)
                    _log.LogDebug("枚举 GATT 服务失败: {Status}", svc.Status);
                return;
            }

            foreach (GattDeviceService s in svc.Services)
            {
                if (s.Uuid == BleConstants.ImmurokService && service is null) service = s;
                else if (s.Uuid == BleConstants.OtaService && otaService is null) otaService = s;
                else s.Dispose(); // 不用的服务立即释放
            }

            // 无 immurok 服务 = 不是我们的设备。
            if (service is null) return;

            _log.LogInformation("找到 immurok 设备: {Name} ({Id})", device.Name, deviceId);

            // 请求对该 GATT 服务的访问（部分场景下不请求会拿不到特征）。
            try
            {
                DeviceAccessStatus access = await Bounded(service.RequestAccessAsync());
                if (access != DeviceAccessStatus.Allowed)
                    _log.LogWarning("RequestAccessAsync: {Access}", access);
            }
            catch (Exception ex) { _log.LogWarning(ex, "RequestAccessAsync 异常"); }

            // 首次枚举特征偶尔因 GATT 缓存/连接尚未稳定返回空，重试若干次并打印诊断。
            GattCharacteristic? cmd = null;
            for (int attempt = 1; attempt <= 4; attempt++)
            {
                cmd = await GetCharacteristicAsync(service, BleConstants.CmdCharacteristic);
                rsp = await GetCharacteristicAsync(service, BleConstants.RspCharacteristic);
                if (cmd is not null && rsp is not null) break;

                // 诊断：列出该服务下实际存在的所有特征 UUID。
                GattCharacteristicsResult all = await Bounded(service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached));
                if (all.Status == GattCommunicationStatus.Success)
                    _log.LogWarning("第 {A}/4 次未取到 CMD/RSP；该服务实际特征: [{List}]",
                        attempt, string.Join(", ", all.Characteristics.Select(c => c.Uuid.ToString())));
                else
                    _log.LogWarning("第 {A}/4 次枚举全部特征失败: {Status}", attempt, all.Status);

                await Task.Delay(600);
            }

            if (cmd is null || rsp is null)
            {
                _log.LogError("未找到 CMD/RSP 特征（若反复如此，检查是否有僵尸 ImmurokService 进程占用设备，或重置设备蓝牙）");
                return;
            }

            // 订阅 RSP 通知。
            rsp.ValueChanged += OnRspValueChanged;
            rspHooked = true;
            GattCommunicationStatus cccd = await Bounded(rsp.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify));
            if (cccd != GattCommunicationStatus.Success)
            {
                _log.LogError("订阅 RSP 通知失败: {Status}", cccd);
                return;
            }

            _device = device;
            _service = service;
            _cmdChar = cmd;
            _rspChar = rsp;
            _connectedDeviceId = deviceId;
            _lastKnownDeviceId = deviceId; // 跨断开保留，下次扫描优先探它
            DeviceName = device.Name;
            _rspTimeouts = 0;
            _sessionStartUtc = DateTime.UtcNow;
            Volatile.Write(ref _lastRxTick, Environment.TickCount64);
            Volatile.Write(ref _devLinkTimeout10ms, 0);
            _device.ConnectionStatusChanged += OnConnectionStatusChanged;
            _connected = true;
            adopted = true;
            _ = EnsureLinkTimeoutAsync(device);

            // OTA 特征（可选，不影响主功能）。服务已在上面的单次枚举中取得；
            // 只缓存不订阅 —— OTA 特征无 Notify，响应走「写入后轮询读取」（对齐 macOS otaWriteAndRead）。
            if (otaService is not null)
            {
                try
                {
                    _otaService = otaService;
                    _otaChar = await GetCharacteristicAsync(otaService, BleConstants.OtaCharacteristic);
                    if (_otaChar is not null)
                        _log.LogInformation("OTA 特征就绪");
                }
                catch (Exception ex) { _log.LogWarning(ex, "OTA 特征发现失败（不影响主功能）"); }
            }

            _log.LogInformation("已连接 immurok: {Name}", DeviceName);
            ConnectionChanged?.Invoke(true);
            StartKeyCheck();
        }
        catch (OperationCanceledException) when (probeCts is { IsCancellationRequested: true })
        {
            _log.LogDebug("探测让位给新配对的设备，本轮跳过: {Id}", deviceId);
        }
        catch (TimeoutException)
        {
            _log.LogWarning("连接设备超时（{Ms}ms 内蓝牙栈无响应），放弃本次尝试: {Id}", WinRtTimeoutMs, deviceId);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "连接设备失败: {Id}", deviceId);
        }
        finally
        {
            if (probeCts is not null)
            {
                lock (_probeLock) { if (ReferenceEquals(_probeCts, probeCts)) { _probeCts = null; _probeDeviceId = null; } }
                probeCts.Dispose();
            }
            if (!adopted)
            {
                if (rspHooked) { try { rsp!.ValueChanged -= OnRspValueChanged; } catch { /* ignore */ } }
                try { otaService?.Dispose(); } catch { /* ignore */ }
                try { service?.Dispose(); } catch { /* ignore */ }
                try { device?.Dispose(); } catch { /* ignore */ }
            }
            _connectGate.Release();
        }
    }

    /// <summary>
    /// 建链后看主机侧的实际链路参数：supervision timeout 够用就什么都不申请（让设备 PPCP / 固件的
    /// 参数请求生效，拿到 slave latency）；不够则等几秒让 Windows 把 PPCP 套上，仍不够才申请 Balanced 兜底。
    /// </summary>
    private async Task EnsureLinkTimeoutAsync(BluetoothLEDevice device)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
        {
            _log.LogInformation("系统低于 Win11 22H2，无法读取/申请 BLE 连接参数（SSH 签名可能被设备以 0xE1 拒绝）");
            return;
        }
        try
        {
            if (LinkTimeoutOk(device, "建链时")) return;
            await Task.Delay(ConnParamsSettleDelay);
            // 等待期间可能已断开或换了设备对象（HandleDisconnect 会 Dispose 它）。
            if (!_connected || !ReferenceEquals(_device, device)) return;
            if (LinkTimeoutOk(device, "稳定后")) return;

            // 主机侧读数不够，先向设备求证再动手。GetConnectionParameters() 在睡眠恢复后会滞后：
            // 用户日志（2026-11-25，0.7.4）里设备 07:09:22 已通知 60ms/20/6s，主机 3 s 后读到的仍是
            // 15ms/0/2s，于是误申请了 Balanced——latency 被压成 0、timeout 反而从 6 s 降到 4 s，
            // 申请对象一直持有到下次断连，设备每 60 ms 醒一次耗了近 6 小时。
            int? devTimeoutMs = await DeviceLinkTimeoutMsAsync().ConfigureAwait(false);
            if (!_connected || !ReferenceEquals(_device, device)) return;
            if (devTimeoutMs >= MinLinkTimeoutMs)
            {
                _log.LogInformation("主机侧读数滞后：设备侧 supervision timeout 已是 {Timeout}ms，不申请兜底", devTimeoutMs);
                return;
            }

            _connParamsRequest?.Dispose();
            _connParamsRequest = device.RequestPreferredConnectionParameters(
                BluetoothLEPreferredConnectionParameters.Balanced);
            _log.LogInformation("supervision timeout 不足，申请 BLE 连接参数 Balanced 兜底: {Status}",
                _connParamsRequest.Status);
        }
        catch (Exception ex) { _log.LogWarning(ex, "检查/申请 BLE 连接参数失败"); }
    }

    /// <summary>
    /// 设备侧看到的 supervision timeout（ms）。优先现问（GET_CONN_PARAMS），老固件不认这条命令或
    /// 无回包时退回本次会话最近一条 0xF0 参数更新通知；两者都没有返回 null（照旧按主机读数处理）。
    /// </summary>
    private async Task<int?> DeviceLinkTimeoutMsAsync()
    {
        try
        {
            var p = await GetConnParamsAsync().ConfigureAwait(false);
            if (p is not null) return p.Value.Timeout * 10;
        }
        catch (Exception ex) { _log.LogDebug(ex, "读取设备侧连接参数失败"); }
        int notified = Volatile.Read(ref _devLinkTimeout10ms);
        return notified > 0 ? notified * 10 : null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.22621.0")]
    private bool LinkTimeoutOk(BluetoothLEDevice device, string when)
    {
        BluetoothLEConnectionParameters p = device.GetConnectionParameters();
        int timeoutMs = p.LinkTimeout * 10;
        _log.LogInformation("{When}链路参数: interval={Interval}×1.25ms latency={Latency} timeout={Timeout}ms",
            when, p.ConnectionInterval, p.ConnectionLatency, timeoutMs);
        return timeoutMs >= MinLinkTimeoutMs;
    }

    private static async Task<GattCharacteristic?> GetCharacteristicAsync(GattDeviceService service, Guid uuid)
    {
        GattCharacteristicsResult r = await Bounded(service.GetCharacteristicsForUuidAsync(uuid, BluetoothCacheMode.Uncached));
        return r.Status == GattCommunicationStatus.Success && r.Characteristics.Count > 0
            ? r.Characteristics[0] : null;
    }

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (!_connected) return;

        BluetoothConnectionStatus status;
        try { status = sender.ConnectionStatus; }
        catch { status = BluetoothConnectionStatus.Disconnected; } // 对象已失效

        if (status == BluetoothConnectionStatus.Disconnected)
        {
            _log.LogWarning("设备连接状态变为断开");
            HandleDisconnect();
            return;
        }

        // 读到 Connected：说明这次回调对应的断开已经被 Windows（HID）抢先拉回来了——回调跑到时
        // 状态已翻回去（睡眠恢复后事件成批补发时最常见）。链路是新的，而固件每次断连都清 RSP 的
        // CCCD，旧会话收不到任何通知：表现为「显示已连接、指纹无反应、命令全超时」。按断开重建。
        // 刚建好的会话不算（建链瞬间的 Connected 事件不代表断过）。
        if (DateTime.UtcNow - _sessionStartUtc < SessionSettle) return;
        _log.LogWarning("链路断开后已被系统重新建立，旧会话的通知订阅失效，重建");
        HandleDisconnect();
    }

    private int _connectionGeneration;

    private void HandleDisconnect()
    {
        bool was = _connected;
        _connected = false;
        Interlocked.Increment(ref _connectionGeneration);
        _connectedDeviceId = null;
        _keyCheck = KeyCheck.Unknown; // 下次连上的可能是另一个槽，结论不跨会话

        if (_rspChar is not null) { try { _rspChar.ValueChanged -= OnRspValueChanged; } catch { } _rspChar = null; }
        _cmdChar = null;
        _service?.Dispose();
        _service = null;
        _otaChar = null;
        _otaService?.Dispose();
        _otaService = null;
        try { _connParamsRequest?.Dispose(); } catch { /* ignore */ }
        _connParamsRequest = null;
        if (_device is not null)
        {
            _device.ConnectionStatusChanged -= OnConnectionStatusChanged;
            _device.Dispose();
            _device = null;
        }

        // 完成所有在途等待，避免悬挂。
        lock (_pendingLock)
        {
            _pendingResponse?.TrySetResult(null);
            _pendingResponse = null;
            _routeGate?.TrySetResult(null);
            _routeGateArmed = false;
        }
        _pendingPairPubKey?.TrySetCanceled();
        if (_pendingFpGate is not null) _lastGateFailure = SignFailure.Disconnected;
        _pendingFpGate?.TrySetResult(null);
        _pendingFpGate = null;
        _fpGateFails = 0;
        _rspTimeouts = 0;
        _gateBudget.Reset();
        _fpDiagActive = false; // 设备断开即忘掉诊断模式；FP:DIAG 流会在重连后重新打开

        if (was) ConnectionChanged?.Invoke(false);

        // DeviceWatcher 的 Added/Updated 可能带我们回来，但不能只指望它（见看门狗注释）。
        // 断开即回到最快的重试节奏：别让上一轮长时间找不到攒下的退避拖慢这次回连。
        // _scanRounds 一并归零，保证断开后的头一次扫描就是强制全探。
        _backoffIndex = 0;
        _scanRounds = 0;
        ArmReconnect(BackoffSec[0]);
    }

    // ============ 命令发送 ============

    /// <summary>
    /// 开关设备的指纹诊断模式。开着的时候要每 20 秒左右重发一次续期。
    /// 设备接受返回 true；旧固件不认这条命令、或命令超时返回 false。
    /// </summary>
    public async Task<bool> SetFpDiagAsync(bool on)
    {
        // 关的时候先停收，开的时候等设备确认再收。
        if (!on) _fpDiagActive = false;
        if (!_connected) return false;
        byte[]? r = await SendCommandAsync(ImmurokCommand.FpDiag, new[] { (byte)(on ? 1 : 0) }, timeoutMs: 4000)
            .ConfigureAwait(false);
        bool ok = r is { Length: 1 } && r[0] == (byte)ImmurokStatus.Ok;
        if (on) _fpDiagActive = ok;
        return ok;
    }

    /// <summary>
    /// 发送命令并等待响应。封包 <c>[cmd][len][payload]</c>。同一时刻只允许一条命令在途。
    /// 返回响应字节；超时或断开返回 null。
    /// </summary>
    public async Task<byte[]?> SendCommandAsync(
        ImmurokCommand command, byte[]? payload = null, int timeoutMs = 5000, CancellationToken ct = default)
    {
        int generation = Volatile.Read(ref _connectionGeneration);
        var link = _cmdChar;
        if (!_connected || link is null) return null;
        await _cmdGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return generation == Volatile.Read(ref _connectionGeneration) && ReferenceEquals(link, _cmdChar)
                ? await SendCommandLockedAsync(command, payload ?? [], timeoutMs, ct, link).ConfigureAwait(false)
                : null;
        }
        finally { _cmdGate.Release(); }
    }

    private async Task<byte[]?> SendCommandLockedAsync(
        ImmurokCommand command, byte[] payload, int timeoutMs, CancellationToken ct,
        GattCharacteristic? expectedLink = null)
    {
        if (!_connected || _cmdChar is not { } characteristic ||
            (expectedLink is not null && !ReferenceEquals(expectedLink, characteristic)))
            return null;

        var tcs = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingLock) { _pendingResponse = tcs; _pendingCommandCode = command; }

        byte[] packet = new byte[2 + payload.Length];
        packet[0] = (byte)command;
        packet[1] = (byte)payload.Length;
        Array.Copy(payload, 0, packet, 2, payload.Length);

        _log.LogDebug("TX cmd=0x{Cmd:X2} [{Hex}]", (byte)command,
            IsSecretBearing(command) ? RedactFrame(packet) : Convert.ToHexString(packet));

        // WriteWithResponse 要等对端 ATT ACK。设备执行完命令立刻重启的场景（SLOT_CLEAR
        // 自清槽、FACTORY_RESET）里这个 ACK 永远不会回来，链路断开时 WinRT 直接抛
        // OperationCanceledException/COMException，而不是给一个失败的 GattWriteResult。
        // 让它冒出去会把整条 IPC 请求变成 ERROR，调用方（如 ClearOwnSlotAsync）后面
        // 「清本地绑定」的收尾就跑不到了——本机于是留着一把设备已经作废的 shared_key。
        // 本方法对外的契约本就是「超时或断开返回 null」，这里补齐实现。
        GattWriteResult w;
        try
        {
            w = await Bounded(
                characteristic.WriteValueWithResultAsync(packet.AsBuffer(), GattWriteOption.WriteWithResponse),
                WriteTimeoutMs);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "写 CMD 0x{Cmd:X2} 时链路中断", (byte)command);
            lock (_pendingLock) { if (_pendingResponse == tcs) _pendingResponse = null; }
            return null;
        }

        if (w.Status != GattCommunicationStatus.Success)
        {
            _log.LogError("写 CMD 失败: {Status}", w.Status);
            lock (_pendingLock) { if (_pendingResponse == tcs) _pendingResponse = null; }
            return null;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _log.LogWarning("命令 0x{Cmd:X2} 超时", (byte)command);
            lock (_pendingLock) { if (_pendingResponse == tcs) _pendingResponse = null; }

            // 写成功（设备回了 ATT ACK）却连着几条命令都等不到回包、期间也没收到过任何通知：
            // 链路是活的但通知订阅丢了（漏掉的断开重连，见 OnConnectionStatusChanged）。重建会话。
            // 调用方主动取消的不算；指纹门挂着时不拆（设备在等触摸，门自己有超时）。
            if (!ct.IsCancellationRequested
                && Interlocked.Increment(ref _rspTimeouts) >= RspTimeoutsBeforeRebuild
                && _pendingFpGate is null && _connected)
            {
                _log.LogWarning("连续 {N} 条命令无回包，通知订阅疑已失效，重建会话", RspTimeoutsBeforeRebuild);
                HandleDisconnect();
            }
            return null;
        }
    }

    private TaskCompletionSource<byte?>? _routeGate;
    private bool _routeGateArmed;
    private bool _managedDeleteGate;

    public async Task<byte[]?> ReadRoutingAsync(byte index, CancellationToken ct)
    {
        if (await GetKeyCheckAsync(1500).ConfigureAwait(false) != KeyCheck.Verified)
            return null;
        await _cmdGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_keyCheck != KeyCheck.Verified || _pendingFpGate is not null)
                return null;
            return await SendCommandLockedAsync(ImmurokCommand.RouteRead, [index], 5000, ct)
                .ConfigureAwait(false);
        }
        finally { _cmdGate.Release(); }
    }

    public async Task<byte?> ChangeRoutingAsync(byte[] payload, CancellationToken ct)
        => await RunManagementCommandAsync(ImmurokCommand.RouteWrite, payload, ct).ConfigureAwait(false);

    private async Task<byte?> RunManagementCommandAsync(
        ImmurokCommand command, byte[] payload, CancellationToken ct, int? expectedGeneration = null)
    {
        int generation = expectedGeneration ?? Volatile.Read(ref _connectionGeneration);
        var link = _cmdChar;
        bool SameLink() => generation == Volatile.Read(ref _connectionGeneration) && ReferenceEquals(link, _cmdChar);
        if (await GetKeyCheckAsync(1500).ConfigureAwait(false) != KeyCheck.Verified)
            return null;
        await _cmdGate.WaitAsync(ct).ConfigureAwait(false);
        var terminal = new TaskCompletionSource<byte?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (_keyCheck != KeyCheck.Verified || _pendingFpGate is not null ||
                link is null || !SameLink())
                return (byte)ImmurokStatus.ErrBusy;
            bool unlinkSelf = false;
            bool managedDelete = command == ImmurokCommand.RouteWrite && payload.Length >= 4 &&
                payload[2] == (byte)RoutingAction.DeleteFingerprint;
            string? pairingDevice = _profiles.ActiveDeviceId;
            if (payload.Length >= 4 && payload[2] == (byte)RoutingAction.Unlink)
            {
                byte[]? own = await SendCommandLockedAsync(ImmurokCommand.SlotStatus, [], 5000, ct, link)
                    .ConfigureAwait(false);
                if (own is not [(byte)ImmurokCommand.SlotStatus, 0, _, 1 or 2] ||
                    !SameLink() || _keyCheck != KeyCheck.Verified)
                    return null;
                unlinkSelf = own[3] == payload[3];
            }

            ct.ThrowIfCancellationRequested();
            lock (_pendingLock)
            {
                _routeGate = terminal;
                _routeGateArmed = false;
                _managedDeleteGate = managedDelete;
            }
            byte[]? response = await SendCommandLockedAsync(command, payload, 5000, ct, link)
                .ConfigureAwait(false);
            if (managedDelete && response is [0])
                response = null;
            if (response is { Length: 1 } && response[0] != (byte)ImmurokStatus.WaitFingerprint)
            {
                if (command is ImmurokCommand.AuthRequest or ImmurokCommand.CredentialConfirm && response[0] == 0)
                    return null;
                return response[0];
            }

            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(30000);
            byte? result = null;
            if (response is { Length: 1 })
            {
                try { result = await terminal.Task.WaitAsync(timer.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }

            if (result is null)
            {
                // Cancel while still holding the transaction lock so an
                // unrelated command cannot consume the cancellation reply.
                lock (_pendingLock)
                {
                    if (unlinkSelf || managedDelete)
                        _routeGateArmed = true;
                    else
                    {
                        _routeGate = null;
                        _routeGateArmed = false;
                    }
                }
                if (SameLink())
                {
                    bool legacy = command is ImmurokCommand.AuthRequest or ImmurokCommand.DeleteFp;
                    var cancelCommand = legacy ? ImmurokCommand.GateCancel : ImmurokCommand.ManagementCancel;
                    byte[]? cancelled = await SendCommandLockedAsync(cancelCommand, [], 3000, CancellationToken.None, link)
                        .ConfigureAwait(false);
                    if (unlinkSelf && cancelled is [(byte)ImmurokCommand.ManagementCancel, FingerprintRouting.UnlinkCommitted])
                        result = 0;
                    if (managedDelete && cancelled is [(byte)ImmurokCommand.ManagementCancel, var deletion])
                    {
                        if (deletion == FingerprintRouting.DeleteCommitted) result = 0;
                        if (deletion == FingerprintRouting.DeleteFailed) result = (byte)ImmurokStatus.ErrUnknown;
                    }
                    if ((legacy || cancelled is not [(byte)ImmurokCommand.ManagementCancel, _]) &&
                        SameLink())
                        HandleDisconnect();
                }
            }
            if (managedDelete && result is null && terminal.Task.IsCompletedSuccessfully)
                result = terminal.Task.Result;
            if (unlinkSelf && _profiles.ActiveDeviceId == pairingDevice &&
                (result == 0 || (terminal.Task.IsCompletedSuccessfully && terminal.Task.Result == 0)))
            {
                ResetPairing();
                result = 0;
            }
            return result;
        }
        finally
        {
            lock (_pendingLock) { _routeGate = null; _routeGateArmed = false; _managedDeleteGate = false; }
            _cmdGate.Release();
        }
    }

    // ============ 日志脱敏 ============
    //
    // 日志文件 owner 可读（%ProgramData%\immurok\logs），而且会被用户原样贴进工单 / issue。
    // 收发帧里会出现秘密原文：KEY_WRITE 的载荷是 API key / TOTP 种子，KEY_READ 的回包是 API key，
    // KEY_OTP_GET 的回包（或指纹门结果帧）是当前验证码。这些帧只记「首字节 + 长度」，其余照常整帧转储。

    /// <summary>载荷或回包可能带秘密 / 密钥材料的命令：收发都不整帧转储。</summary>
    private static bool IsSecretBearing(ImmurokCommand c) => c is
        ImmurokCommand.KeyRead or ImmurokCommand.KeyWrite or ImmurokCommand.KeyOtpGet
        or ImmurokCommand.KeyResult or ImmurokCommand.KeySign or ImmurokCommand.KeyGetPub
        or ImmurokCommand.KeyGenerate
        or ImmurokCommand.PairInit or ImmurokCommand.PairConfirm or ImmurokCommand.Challenge
        or ImmurokCommand.RouteRead or ImmurokCommand.RouteWrite;

    /// <summary>只留首字节（命令码 / 状态码）与总长度。</summary>
    private static string RedactFrame(byte[] frame)
        => frame.Length == 0 ? "len=0" : $"{frame[0]:X2}.. len={frame.Length}";

    /// <summary>
    /// 收到的帧怎么进日志。只有两类整帧转储：不超过 2 字节的状态帧（装不下秘密），
    /// 以及「在途命令不带秘密、且没有指纹门挂着」时的回包。指纹门挂着时结果帧可能是验证码；
    /// 没有在途命令时来的长帧可能是迟到的 KEY_READ 回包——都只记首字节与长度。
    /// </summary>
    private string RxForLog(byte[] data)
    {
        if (data.Length <= 2) return Convert.ToHexString(data);
        // 已知的异步事件帧：指纹匹配通知（page id + MAC）、录入进度、连接参数更新，不含秘密。
        if ((data[0] == NotifyOpcode.SignedFpMatch && data.Length == 11)
            || (data[0] == NotifyOpcode.EnrollProgress && data.Length == 4)
            || (data[0] == NotifyOpcode.PairStatus && data.Length == 6))
            return Convert.ToHexString(data);

        bool plain;
        lock (_pendingLock)
            plain = _pendingResponse is not null && !IsSecretBearing(_pendingCommandCode);
        return plain && _pendingFpGate is null ? Convert.ToHexString(data) : RedactFrame(data);
    }

    // ============ 通知分发 ============

    private void OnRspValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        int generation = Volatile.Read(ref _connectionGeneration);
        if (!ReferenceEquals(sender, _rspChar)) return;
        byte[] data = args.CharacteristicValue.ToArray();
        if (data.Length == 0) return;

        _log.LogDebug("RX [{Hex}]", RxForLog(data));
        _rspTimeouts = 0; // 通知通道是活的
        Volatile.Write(ref _lastRxTick, Environment.TickCount64);

        // 异步事件优先分发；否则视为在途命令响应。
        if (_fpDiagActive)
        {
            if (FpDiagEvent.TryParse(data, out FpDiagEvent diag))
            {
                _log.LogInformation("指纹诊断：outcome={Outcome} ack=0x{Ack:X2} slot={Slot} score={Score} ms={Ms}",
                    (byte)diag.Outcome, diag.Ack, diag.Slot, diag.Score, diag.ElapsedMs);
                FpDiagTouch?.Invoke(diag);
                return;
            }
            if (data[0] == NotifyOpcode.FpMatchEvent)
            {
                _log.LogInformation("指纹诊断：长按（不锁屏）");
                FpDiagLongPress?.Invoke();
                return;
            }
        }

        switch (data[0])
        {
            case NotifyOpcode.SignedScreenUnlock:
                if (_keyCheck == KeyCheck.Verified && _security.VerifyScreenUnlock(data))
                {
                    _log.LogInformation("Verified screen-only fingerprint match");
                    _ = AcknowledgeScreenMatchAsync(sender, generation);
                    SignedScreenUnlockMatched?.Invoke();
                }
                else
                {
                    _log.LogWarning("Rejected screen-only fingerprint match");
                }
                return;

            case NotifyOpcode.SignedFpMatch when data.Length == 11:
                HandleSignedFpMatch(data);
                return;

            case NotifyOpcode.EnrollProgress when data.Length == 4:
                HandleEnrollProgress(data);
                return;

            case NotifyOpcode.PairStatus when data.Length == 6:
                // [0xF0][interval:2 BE][latency:1][timeout:2 BE] 实为 BLE 连接参数更新通知，非配对。
                // 记下设备侧的 timeout（10 ms 单位），供 EnsureLinkTimeoutAsync 与主机读数互证。
                Volatile.Write(ref _devLinkTimeout10ms, data[4] << 8 | data[5]);
                _log.LogDebug("连接参数更新通知 0xF0");
                return;

            case NotifyOpcode.FpMatchEvent:
                // 0x23 是设备的「长按锁屏请求」（手指按住 ≥1.6s 触发），不是普通的指纹匹配事件。
                // ⚠️ 固件在每次触摸的上升沿之后固定 1.6s 就发这一帧，与指纹是否匹配无关，
                //    因此消费方必须做抑制（见 Worker.OnLockRequested）。
                // 不限定长度：早先要求 len==1，一旦固件带了 payload 就匹配不上，
                // 会一路掉到「在途命令响应」被静默吞掉，表现为长按毫无反应。
                _log.LogInformation("收到长按锁屏请求 0x23 [{Hex}]", Convert.ToHexString(data));
                LockRequested?.Invoke();
                return;

            case (byte)ImmurokCommand.PairButton when data.Length == 2: // 0x34
                HandlePairButtonEvent(data[1]);
                return;
        }

        // 统一指纹门结果分发（SLOT_CLEAR 跨槽 / KEY_DELETE / KEY_COMMIT / OTP 取码 等）。
        lock (_pendingLock)
        {
            if (_routeGate is { } gate && _routeGateArmed &&
                data is not [(byte)ImmurokCommand.ManagementCancel, _])
            {
                if (data is [(byte)ImmurokCommand.CredentialConfirm, 0] &&
                    _pendingCommandCode == ImmurokCommand.CredentialConfirm)
                    gate.TrySetResult(0);
                else if (_managedDeleteGate && data is [(byte)ImmurokCommand.RouteWrite, var deleteResult])
                    gate.TrySetResult(deleteResult);
                else if (data.Length == 1 &&
                         data[0] is not ((byte)ImmurokStatus.ErrFpNotMatch or (byte)ImmurokStatus.WaitFingerprint) &&
                         (data[0] != 0 || (!_managedDeleteGate && _pendingCommandCode != ImmurokCommand.CredentialConfirm)))
                    gate.TrySetResult(data[0]);
                return;
            }
        }

        if (_pendingFpGate is not null && data[0] != NotifyOpcode.FpMatchEvent)
        {
            // 0xE1：设备拒绝做长 ECC 运算（KEY_SIGN 等）——链路 supervision timeout 不足 3 s，
            // 设备申请新参数 5 s 内没被批准（hidkbd.c LONG_ECC REJECTED）。门到此终止；
            // 以前这帧被排除在门之外、落到「无在途命令」丢掉，签名一直挂到 ssh 自己超时。
            if (data.Length == 1 && data[0] == NotifyOpcode.LinkParams)
            {
                _log.LogWarning("设备拒绝执行：BLE 链路参数不足（0xE1），稍后重试");
                _lastGateFailure = SignFailure.LinkParams;
                var g = _pendingFpGate; _pendingFpGate = null;
                g.TrySetResult(null);
                return;
            }
            if (data.Length == 1 && data[0] == (byte)ImmurokStatus.ErrFpNotMatch) // 0x07 按错
            {
                _fpGateFails++;
                FpGateAttemptFailed?.Invoke(3 - _fpGateFails);
                if (_fpGateFails >= 3)
                {
                    _lastGateFailure = SignFailure.FingerprintRejected;
                    var g = _pendingFpGate; _pendingFpGate = null;
                    g.TrySetResult(null);
                }
                return;
            }
            if (data.Length == 1 && data[0] == (byte)ImmurokStatus.ErrTimeout) // 0x06 终止
            {
                // 按错 3 次后设备也发 0x06；那种情况 0x07 计数已先记成 FingerprintRejected。
                _lastGateFailure = _fpGateFails >= 3 ? SignFailure.FingerprintRejected : SignFailure.Timeout;
                var g = _pendingFpGate; _pendingFpGate = null;
                g.TrySetResult(null);
                return;
            }
            if (data.Length == 1 && data[0] == 0x10) // FP_GATE_APPROVED：门过了但结果随后到，继续等
            {
                _gateBudget.Touched();
                FpGateApproved?.Invoke();
                return;
            }

            // 门期间发出的命令（FP_MATCH_ACK、GATE_CANCEL、页面查询等）的回包归它自己：
            // 以前门优先，0x22 的 [00] 被当成签名结果，接着读到结果缓冲区里残留的公钥当签名回给 ssh。
            bool cmdInFlight;
            lock (_pendingLock) cmdInFlight = _pendingResponse is not null;
            if (!cmdInFlight)
            {
                // 其余 = 结果。走到这里说明设备上刚过了一次真实指纹门（按错是 0x07、终止是 0x06）。
                _gateBudget.Touched();
                var gr = _pendingFpGate; _pendingFpGate = null;
                gr.TrySetResult(data);
                return;
            }
        }

        // 配对：设备按键后送来的 33B 公钥（部分固件路径把公钥放在 [0x30][33B]）。
        var pairTcs = _pendingPairPubKey;
        if (pairTcs is not null && data.Length >= 34 && data[0] == (byte)ImmurokCommand.PairInit)
        {
            _pendingPairPubKey = null;
            pairTcs.TrySetResult(data[1..34]);
            return;
        }

        // 登记第二台主机时固件先挂指纹门，按错手指发 [0x07]、连错 3 次或门超时发 [0x06]
        // （hidkbd.c:3210 / 3197）。这两帧不带命令码，_pendingFpGate 在配对期间又是空的，
        // 原来会一路掉到下面的「在途命令响应」被当成未识别通知丢掉：用户按错手指界面毫无
        // 反应，设备放弃后还要干等外层 60s 才报失败。
        if (pairTcs is not null && data.Length == 1)
        {
            if (data[0] == (byte)ImmurokStatus.ErrFpNotMatch) // 0x07：还能再试
            {
                _pairFpFails++;
                int left = PairFpMaxRetries - _pairFpFails;
                _log.LogWarning("配对指纹门：不匹配，剩余 {Left} 次", left);
                PairProgress?.Invoke(PairStage.FingerprintRejected, left < 0 ? 0 : left);
                return;
            }
            if (data[0] == (byte)ImmurokStatus.ErrTimeout) // 0x06：设备已放弃指纹门
            {
                _log.LogWarning("配对指纹门：设备已终止（按错次数用尽或超时）");
                _pendingPairPubKey = null;
                pairTcs.TrySetException(new TimeoutException("pair fingerprint gate aborted"));
                return;
            }
        }

        // 其余：在途命令响应。
        lock (_pendingLock)
        {
            if (data is [(byte)ImmurokCommand.CredentialConfirm or (byte)ImmurokCommand.RouteWrite, _])
                return;
            bool cancelReply = data is [(byte)ImmurokCommand.ManagementCancel, _];
            if (cancelReply != (_pendingResponse is not null && _pendingCommandCode == ImmurokCommand.ManagementCancel))
                return;
            var tcs = _pendingResponse;
            _pendingResponse = null;
            if (tcs is null)
            {
                // 没有在途命令却收到帧 —— 这是一条我们尚未识别的设备事件。
                // 抬到 Information：不出声的话，固件发了什么永远查不出来。
                // 只记首字节与长度：迟到的 KEY_READ / OTP 回包也会落到这里，整帧转储会把秘密写进日志。
                _log.LogInformation("收到未识别的设备通知（无在途命令）: [{Hex}]", RedactFrame(data));
                return;
            }
            if (_routeGate is not null &&
                _pendingCommandCode is ImmurokCommand.RouteWrite or ImmurokCommand.CredentialConfirm
                    or ImmurokCommand.AuthRequest or ImmurokCommand.DeleteFp &&
                data is [(byte)ImmurokStatus.WaitFingerprint])
                _routeGateArmed = true;
            tcs.TrySetResult(data);
        }
    }

    private async Task AcknowledgeScreenMatchAsync(GattCharacteristic sender, int generation)
    {
        await _cmdGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generation != Volatile.Read(ref _connectionGeneration) ||
                !ReferenceEquals(sender, _rspChar) || _cmdChar is not { } characteristic)
                return;
            // The concurrent ACK requests no application-level response.
            byte[] packet = [(byte)ImmurokCommand.FpMatchAck, 1, 1];
            await Bounded(characteristic.WriteValueWithResultAsync(packet.AsBuffer(),
                GattWriteOption.WriteWithResponse), WriteTimeoutMs).ConfigureAwait(false);
        }
        catch (Exception ex) { _log.LogDebug(ex, "Screen match acknowledgement failed"); }
        finally { _cmdGate.Release(); }
    }

    private void HandleSignedFpMatch(byte[] data)
    {
        var (pageId, valid) = _security.VerifyFingerprintMatch(data);
        if (valid)
        {
            _log.LogInformation("签名指纹匹配通过 pageId={PageId}", pageId);
            _ = SendCommandAsync(ImmurokCommand.FpMatchAck, timeoutMs: 3000);
            SignedFingerprintMatched?.Invoke(pageId);
        }
        else
        {
            _log.LogWarning("签名指纹匹配验签失败，忽略");
            // 连接时那次校验没得出结论（超时 / 当时未配对）的话，这里补一次，
            // 让界面能说出「钥匙对不上」而不是只表现为触摸没反应。
            if (_keyCheck is KeyCheck.Unknown or KeyCheck.Verified) StartKeyCheck();
        }
    }

    // ============ 连接后的共享密钥校验（CHALLENGE 0x38）============

    /// <summary>本机 shared_key 与设备当前活跃槽的密钥是否一致。</summary>
    public enum KeyCheck
    {
        /// <summary>还没有结论：未连接、本机未配对、校验进行中、设备无应答或固件不认这条命令。</summary>
        Unknown,
        /// <summary>设备用同一把密钥答对了挑战。</summary>
        Verified,
        /// <summary>
        /// 设备答了，但用的不是本机这把密钥。典型成因：设备切到了另一台主机的槽位，而本机
        /// 系统蓝牙里留着那个槽位地址的旧绑定，照样连得上（2026-11-30 实机：显示已连接已配对，
        /// 触摸解锁全部「HMAC 不匹配」）；或设备被重置后由别的主机重新配过。
        /// </summary>
        Mismatch,
        /// <summary>设备说活跃槽没有密钥（<c>[0x38][0xFF]</c>）。</summary>
        DeviceUnpaired,
    }

    private volatile KeyCheck _keyCheck = KeyCheck.Unknown;
    private readonly object _keyCheckLock = new();
    private Task _keyCheckTask = Task.CompletedTask;

    /// <summary>
    /// 校验结论。仅供界面提示与日志（同 SECURITY:STATUS，不是放行依据）——真正的把关仍是
    /// 每条 0x21 通知各自的 HMAC。
    /// </summary>
    public KeyCheck KeyCheckState => _keyCheck;

    /// <summary>取校验结论；校验正在进行时最多等 <paramref name="waitMs"/>，免得刚连上就查到 Unknown。</summary>
    public async Task<KeyCheck> GetKeyCheckAsync(int waitMs)
    {
        Task t;
        lock (_keyCheckLock) t = _keyCheckTask;
        if (!t.IsCompleted && waitMs > 0)
            await Task.WhenAny(t, Task.Delay(waitMs)).ConfigureAwait(false);
        return _keyCheck;
    }

    /// <summary>后台发起一次校验；已有一次在跑就不重复。</summary>
    private void StartKeyCheck()
    {
        lock (_keyCheckLock)
        {
            if (!_keyCheckTask.IsCompleted) return;
            _keyCheckTask = Task.Run(VerifyPairingKeyAsync);
        }
    }

    private async Task VerifyPairingKeyAsync()
    {
        try
        {
            DateTime session = _sessionStartUtc;
            bool Stale() => !_connected || _sessionStartUtc != session;

            if (!_security.IsPaired) { _keyCheck = KeyCheck.Unknown; return; }

            // 整轮重试用同一个 nonce：上一发超时后迟到的回包会被配给下一发（SendCommandAsync
            // 按到达顺序配对），换 nonce 的话那条迟到的正确答案会被判成「密钥不一致」。
            byte[] nonce = _security.GenerateChallenge();
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0) await Task.Delay(2000).ConfigureAwait(false);
                if (Stale()) return;

                byte[]? r = await SendCommandAsync(ImmurokCommand.Challenge, nonce, timeoutMs: 4000).ConfigureAwait(false);
                if (Stale()) return;
                if (r is null) continue; // 超时：刚连上时命令密集，过会儿再试

                // 回包 [0x38][hmac:8B]；活跃槽无密钥时 [0x38][0xFF]。
                if (r.Length == 9 && r[0] == (byte)ImmurokCommand.Challenge)
                {
                    if (_security.VerifyChallengeResponse(nonce, r.AsSpan(1, 8)))
                    {
                        _keyCheck = KeyCheck.Verified;
                        _log.LogInformation("共享密钥校验通过");
                        // 设备证明了它持有当前用户的密钥：记在他名下（旧版迁移过来的绑定、
                        // 或设备在系统蓝牙里重新配对后换了 id，都靠这里补上认领）。
                        if (_connectedDeviceId is { } verifiedId) _profiles.ActiveDeviceId = verifiedId;
                        return;
                    }
                    _keyCheck = KeyCheck.Mismatch;
                    await LogKeyCheckFailureAsync("设备活跃槽的密钥与本机保存的不一致").ConfigureAwait(false);
                    return;
                }
                if (r.Length == 2 && r[0] == (byte)ImmurokCommand.Challenge && r[1] == 0xFF)
                {
                    _keyCheck = KeyCheck.DeviceUnpaired;
                    await LogKeyCheckFailureAsync("设备活跃槽没有配对密钥").ConfigureAwait(false);
                    return;
                }

                // 其它回包：固件不认这条命令，或回包错位。不下结论，也不再重试。
                _log.LogDebug("共享密钥校验无结论，回包 [{Hex}]", Convert.ToHexString(r));
                return;
            }
            _log.LogDebug("共享密钥校验无结论：设备未应答");
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "共享密钥校验异常");
        }
    }

    private async Task LogKeyCheckFailureAsync(string what)
    {
        var slots = await GetHostSlotStatusAsync().ConfigureAwait(false);
        string where = slots is { Supported: true } s
            ? $"活跃槽 {s.Active}，占用位图 0x{s.Bitmap:X2}"
            : "槽位状态未知";
        _log.LogWarning(
            "共享密钥校验失败：{What}（{Where}）。指纹解锁 / 注入在此状态下不会生效：" +
            "设备可能切到了另一台主机的槽位（触摸切换指纹切回），否则需要重新配对",
            what, where);
    }

    private void HandleEnrollProgress(byte[] data)
    {
        // 格式：[0x11, status, current, total]
        byte status = data[1];
        int current = data[2];
        int total = data[3];
        FpEnrollEvent ev = status switch
        {
            0x00 => FpEnrollEvent.Waiting,
            0x01 => FpEnrollEvent.Captured,
            0x02 => FpEnrollEvent.Processing,
            0x03 => FpEnrollEvent.LiftFinger,
            0x04 => FpEnrollEvent.Complete,
            0x06 => FpEnrollEvent.Overlap,
            0x07 => FpEnrollEvent.ImageSmall,
            0x08 => FpEnrollEvent.ImageMessy,
            0xFD or 0xFE or 0xFF => FpEnrollEvent.Failed,
            _ => (current == total && total > 0) ? FpEnrollEvent.Complete : FpEnrollEvent.Waiting,
        };

        // 首个进度帧兼作 ENROLL_START 的 ack（固件不单独回 ack）。
        lock (_pendingLock)
        {
            if (_pendingResponse is not null && _pendingCommandCode == ImmurokCommand.EnrollStart)
            {
                var tcs = _pendingResponse;
                _pendingResponse = null;
                tcs.TrySetResult(new byte[] { (byte)ImmurokStatus.Ok });
            }
        }

        // 失败帧的 current 字节是原因码（FpEnrollFailReason），只有 0xFF 帧带；0xFD / 0xFE 一律按通用失败。
        if (ev == FpEnrollEvent.Failed && status != 0xFF) current = FpEnrollFailReason.Generic;

        _log.LogDebug("录入进度: {Event} {Cur}/{Total}", ev, current, total);
        EnrollProgress?.Invoke(ev, current, total);
    }

    /// <summary>
    /// 配对按键事件 <c>[0x34][status]</c>：
    /// 0x03=指纹已通过改等按键（登记第二台主机时出现）、0x01=已按键正在 ECDH、
    /// 0x00=30s 超时、0x02=取消。0x00/0x02 直接让配对等待失败；公钥 [0x30][33B] 才是成功信号。
    /// </summary>
    private void HandlePairButtonEvent(byte status)
    {
        switch (status)
        {
            case 0x03:
                _log.LogInformation("配对：指纹已通过，请按设备物理按键（登记第二台主机）");
                PairProgress?.Invoke(PairStage.WaitButton, -1);
                break;
            case 0x01:
                _log.LogInformation("配对：已按键，正在进行 ECDH…");
                PairProgress?.Invoke(PairStage.Computing, -1);
                break;
            case 0x00:
                _log.LogWarning("配对：按键 30s 超时");
                _pendingPairPubKey?.TrySetException(new TimeoutException("pair button timeout"));
                _pendingPairPubKey = null;
                break;
            case 0x02:
                _log.LogWarning("配对：已取消");
                _pendingPairPubKey?.TrySetException(new OperationCanceledException("pair cancelled"));
                _pendingPairPubKey = null;
                break;
        }
    }

    // ============ 高层操作 ============

    public async Task<bool> GetStatusAsync()
    {
        byte[]? r = await SendCommandAsync(ImmurokCommand.GetStatus);
        return r is { Length: >= 1 } && r[0] == (byte)ImmurokStatus.Ok;
    }

    /// <summary>
    /// 主机槽位状态（双主机）。响应 <c>[0x39][OK][bitmap][active]</c>：bit0=槽1、bit1=槽2；
    /// active=当前活跃槽（即本机）。旧固件回 <c>[0x39][0xFE]</c> 表示不支持双主机。
    /// 返回 Supported=false 表示不支持；null 表示无响应/未连接。
    /// </summary>
    public async Task<(bool Supported, byte Bitmap, byte Active)?> GetHostSlotStatusAsync()
    {
        byte[]? r = await SendCommandAsync(ImmurokCommand.SlotStatus);
        if (r is not { Length: >= 2 }) return null;
        if (r[1] != (byte)ImmurokStatus.Ok || r.Length < 4)
            return (false, 0, 0); // 旧固件/不支持
        return (true, r[2], r[3]);
    }

    /// <summary>
    /// 链路层当前实际生效的连接参数（GET_CONN_PARAMS 0x03，固件 1.7.2+），不是 PPCP 里的期望值。
    /// 响应 <c>[0x03][OK][interval:2 BE][latency:2 BE][timeout:2 BE]</c>，BLE 原生单位
    /// （interval ×1.25ms、latency 连接事件数、timeout ×10ms）。旧固件 / 无响应返回 null。
    /// </summary>
    public async Task<(ushort Interval, ushort Latency, ushort Timeout)?> GetConnParamsAsync()
    {
        byte[]? r = await SendCommandAsync(ImmurokCommand.GetConnParams, timeoutMs: 3000);
        if (r is not { Length: >= 8 } || r[0] != (byte)ImmurokCommand.GetConnParams || r[1] != (byte)ImmurokStatus.Ok)
            return null;
        return ((ushort)(r[2] << 8 | r[3]), (ushort)(r[4] << 8 | r[5]), (ushort)(r[6] << 8 | r[7]));
    }

    /// <summary>解绑本机的结果。</summary>
    public enum ClearOwnResult
    {
        /// <summary>设备在线：已通知设备清槽，本地也已清。</summary>
        ClearedOnDevice,
        /// <summary>设备不在线：只清了本地绑定数据，设备侧的槽仍占用。</summary>
        ClearedLocalOnly,
        /// <summary>设备明确拒绝（活跃槽不是本机）。</summary>
        Rejected,
        Unconfirmed,
    }

    /// <summary>
    /// 解绑本机所在的槽（SLOT_CLEAR 无 payload，无指纹门）。设备清槽后**重启**，
    /// 仅确认成功或已知旧协议设备断开时清本地 shared_key。
    ///
    /// <para>待解绑的设备不在身边（未连接）时不能直接失败：否则本机会被旧绑定永久卡住、
    /// 无法改配新设备。此时退化为「只清本地绑定数据」——本机随后即可与新设备配对，
    /// 旧设备上的槽位等它下次连上再由用户清理。</para>
    /// </summary>
    public async Task<ClearOwnResult> ClearOwnSlotAsync()
    {
        if (!IsConnected)
        {
            _security.ClearPairing();
            _log.LogInformation("解绑本机：设备未连接，仅清除本地绑定数据");
            return ClearOwnResult.ClearedLocalOnly;
        }

        var (response, disconnected) = await SendLegacySlotClearAsync([], 10000).ConfigureAwait(false);
        if (response is [(byte)ImmurokCommand.SlotClear, 0xF2])
            return ClearOwnResult.Rejected;
        if (response is not ([0] or [(byte)ImmurokCommand.SlotClear, 0]) &&
            !(response is null && disconnected))
            return ClearOwnResult.Unconfirmed;

        _security.ClearPairing();
        _log.LogInformation("解绑本机完成，本地绑定数据已清除");
        return ClearOwnResult.ClearedOnDevice;
    }

    /// <summary>
    /// 解绑另一台主机的槽（SLOT_CLEAR 带 [slot]，有指纹门）。设备先回 [0x11]，
    /// 用户触摸已登记指纹后回 1 字节状态。设备不重启，连接不断。
    /// </summary>
    public async Task<bool> ClearOtherSlotAsync(byte slot)
    {
        var (r, _) = await SendLegacySlotClearAsync([slot], 5000).ConfigureAwait(false);
        if (r is not { Length: >= 1 }) return false;

        if (r[0] == (byte)ImmurokStatus.WaitFingerprint) // 0x11 → 等指纹
        {
            byte[]? res = await RunFpGateAsync(30000).ConfigureAwait(false);
            return res is { Length: >= 1 } && res[0] == (byte)ImmurokStatus.Ok;
        }
        // 无门路径 [0x3C][status]
        return r is [0] or [(byte)ImmurokCommand.SlotClear, 0];
    }

    private async Task<(byte[]? Response, bool Disconnected)> SendLegacySlotClearAsync(
        byte[] payload, int timeoutMs)
    {
        int generation = Volatile.Read(ref _connectionGeneration);
        var link = _cmdChar;
        if (link is null || await GetKeyCheckAsync(1500).ConfigureAwait(false) != KeyCheck.Verified)
            return (null, false);

        bool SameLink() => generation == Volatile.Read(ref _connectionGeneration) && ReferenceEquals(link, _cmdChar);
        await _cmdGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!SameLink() || _keyCheck != KeyCheck.Verified || _pendingFpGate is not null)
                return (null, false);
            byte[]? capabilities = await SendCommandLockedAsync(ImmurokCommand.RouteRead,
                [FingerprintRouting.StatusIndex], 5000, CancellationToken.None, link).ConfigureAwait(false);
            if (!SameLink() || !FingerprintRouting.IsLegacyStatusResponse(capabilities))
                return (null, false);
            byte[]? response = await SendCommandLockedAsync(ImmurokCommand.SlotClear,
                payload, timeoutMs, CancellationToken.None, link).ConfigureAwait(false);
            return (response, !SameLink());
        }
        finally { _cmdGate.Release(); }
    }

    /// <summary>
    /// 取消当前指纹门：给设备发 GATE_CANCEL(0x37) 停止闪灯等待，并让本地等待立即失败。
    /// 用于客户端断开（Ctrl+C）时释放设备。
    /// </summary>
    public async Task CancelGateAsync()
    {
        lock (_pendingLock)
        {
            if (_routeGate is { } route)
            {
                route.TrySetResult(null);
                return;
            }
        }
        if (_pendingFpGate is null) return;
        _log.LogInformation("取消指纹门（客户端断开）");
        try { await SendCommandAsync(ImmurokCommand.GateCancel, timeoutMs: 3000); }
        catch { /* 尽力而为 */ }
        var g = _pendingFpGate;
        _pendingFpGate = null;
        _lastGateFailure = SignFailure.Cancelled;
        g?.TrySetResult(null);
    }

    /// <summary>
    /// 命令回 WAIT_FP 后，等待指纹门结果。返回结果字节；失败/超时返回 null，原因记在 _lastGateFailure。
    /// approved：命令回复本身就是 0x10（门已过、结果随后到）——cooldown 内或刚过完 AUTH_REQUEST
    /// 预算门时如此，这帧不经门内分发，得在这里补发 FpGateApproved，否则终端签名期间还停在「请按指纹」。
    /// </summary>
    private async Task<byte[]?> RunFpGateAsync(int timeoutMs, bool approved = false)
    {
        _fpGateFails = 0;
        _lastGateFailure = SignFailure.None;
        var g = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingFpGate = g;
        FpGateRequired?.Invoke();
        if (approved) FpGateApproved?.Invoke();
        using var cts = new CancellationTokenSource(timeoutMs);
        try { return await g.Task.WaitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { _pendingFpGate = null; _lastGateFailure = SignFailure.Timeout; return null; }
    }

    /// <summary>
    /// 指纹位图。命令 <c>FP_LIST(0x13)</c>，响应 <c>[status][bitmap]</c>，bit0-4 对应槽 0-4（最多 5 枚）。
    /// 返回 null 表示读取失败（未连接/超时）。
    /// </summary>
    public async Task<byte?> GetFingerprintBitmapAsync()
    {
        byte[]? r = await SendCommandAsync(ImmurokCommand.FpList);
        if (r is { Length: >= 2 } && r[0] == (byte)ImmurokStatus.Ok)
            return r[1];
        return null;
    }

    /// <summary>指纹槽列表（最多 5 槽）。读取失败返回 null。</summary>
    public async Task<List<FingerprintSlot>?> GetFingerprintListAsync()
    {
        byte? bitmap = await GetFingerprintBitmapAsync();
        if (bitmap is null) return null;
        var slots = new List<FingerprintSlot>();
        for (byte i = 0; i < 5; i++)
            slots.Add(new FingerprintSlot { SlotId = i, Enrolled = (bitmap.Value & (1 << i)) != 0 });
        return slots;
    }

    public async Task<bool> StartEnrollmentAsync(byte slotId) => (await StartEnrollmentGatedAsync(slotId)).Started;

    /// <summary>
    /// 发 ENROLL_START。WaitFingerprint = 设备回了 WAIT_FP：已有认证指纹，要先用旧手指过门，
    /// 门过了设备才开始推 0x11 进度帧（门期间不会有任何帧）。
    /// </summary>
    public async Task<(bool Started, bool WaitFingerprint)> StartEnrollmentGatedAsync(byte slotId)
    {
        byte[]? r = await SendCommandAsync(ImmurokCommand.EnrollStart, new[] { slotId });
        if (r is not { Length: >= 1 }) return (false, false);
        byte s = r[0];
        if (s == (byte)ImmurokStatus.WaitFingerprint) return (true, true);
        return (s == (byte)ImmurokStatus.Ok, false);
    }

    public async Task<bool> CancelEnrollmentAsync()
    {
        byte[]? r = await SendCommandAsync(ImmurokCommand.EnrollCancel);
        return r is { Length: >= 1 } && r[0] == (byte)ImmurokStatus.Ok;
    }

    /// <summary>
    /// 删除指纹（含指纹门）。设备回 0x11 时**必须**等门结果再返回：
    /// 早先直接把 WAIT_FP 当成功返回，客户端会在用户还没触摸传感器时就刷新列表，
    /// 于是显示「已删除」但槽位仍在——删除看起来没生效。
    /// </summary>
    public async Task<bool> DeleteFingerprintAsync(byte slotId, CancellationToken ct)
        => await RunManagementCommandAsync(ImmurokCommand.DeleteFp, [slotId], ct).ConfigureAwait(false) == 0;

    /// <summary>
    /// ECDH 配对。流程：PAIR_INIT → 设备回 WAIT_BUTTON(0xF0) → 用户按设备键 →
    /// 设备送 33B 公钥 → 我方 PAIR_CONFIRM(附我方公钥) → 完成 HKDF 并存 shared_key。
    /// </summary>
    /// <param name="fpGateFirst">
    /// 设备上已有另一台主机时为 true：固件会先挂指纹门、通过后才挂按键门
    /// （hidkbd.c 的 slot2_enroll 分支）。两条路径的 PAIR_INIT 响应都是 WAIT_BUTTON，
    /// 从响应里分不出来，只能由调用方按槽位状态告诉我们，用于发出正确的起始阶段。
    /// </param>
    public async Task<PairFailureReason> StartPairingAsync(
        bool fpGateFirst = false, int retries = 3, CancellationToken ct = default)
    {
        LastPairFailureDetail = null;
        if (!_connected) return PairFail("NOT_CONNECTED");
        _pairFpFails = 0;

        byte[]? initResp = await SendCommandAsync(ImmurokCommand.PairInit, timeoutMs: 5000, ct: ct);
        if (initResp is not { Length: >= 1 })
            return PairFail("INIT_NO_RESPONSE");

        if (initResp[0] == NotifyOpcode.LinkParams)
        {
            if (retries <= 0) return PairFailureReason.LinkParams;
            await Task.Delay(5000, ct);
            return await StartPairingAsync(fpGateFirst, retries - 1, ct);
        }

        if (initResp.Length < 2 || initResp[0] != (byte)ImmurokCommand.PairInit)
            return PairFail($"INIT_UNEXPECTED_{Convert.ToHexString(initResp)}");

        byte[] devicePubKey;

        if (initResp.Length == 2)
        {
            byte code = initResp[1];
            if (code == (byte)ImmurokStatus.ErrNeedsReset) return PairFailureReason.NeedsReset;
            if (code != (byte)ImmurokStatus.ErrWaitButton) return PairFail($"INIT_STATUS_{code:X2}");

            // 设备已进入等待：告诉界面现在该做什么。后续 0x34 通知会把阶段推着往前走。
            PairProgress?.Invoke(
                fpGateFirst ? PairStage.WaitFingerprint : PairStage.WaitButton, -1);

            var pairTcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingPairPubKey = pairTcs;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(60000);
                devicePubKey = await pairTcs.Task.WaitAsync(cts.Token);
            }
            catch (Exception ex)
            {
                // 超时(0x34 00)/取消(0x34 02)/外层 60s 兜底 均归为按键步骤未完成。
                _pendingPairPubKey = null;
                _log.LogWarning("配对等待结束: {Msg}", ex.Message);
                return PairFailureReason.WaitButtonTimeout;
            }
        }
        else if (initResp.Length >= 34)
        {
            devicePubKey = initResp[1..34];
        }
        else
        {
            return PairFail($"INIT_SHORT_{Convert.ToHexString(initResp)}");
        }

        byte[] appPubKey = _security.StartPairing();
        byte[]? confirmResp = await SendCommandAsync(ImmurokCommand.PairConfirm, appPubKey, timeoutMs: 8000, ct: ct);
        if (confirmResp is not { Length: >= 2 }
            || confirmResp[0] != (byte)ImmurokCommand.PairConfirm
            || confirmResp[1] != (byte)ImmurokStatus.Ok)
        {
            return PairFail(confirmResp is null
                ? "CONFIRM_NO_RESPONSE"
                : $"CONFIRM_{Convert.ToHexString(confirmResp)}");
        }

        bool ok = _security.CompletePairing(devicePubKey);
        if (!ok) return PairFail("KEY_DERIVE_FAILED");
        // 这台设备从此记在当前用户名下，别的用户当前时服务不去连它。
        if (_connectedDeviceId is { } pairedId) _profiles.ActiveDeviceId = pairedId;

        // 钥匙换了：旧结论作废，用新钥匙再校验一次。
        _keyCheck = KeyCheck.Unknown;
        StartKeyCheck();
        return PairFailureReason.None;
    }

    /// <summary>
    /// 最近一次配对落到 <see cref="PairFailureReason.Generic"/> 的具体位置（阶段 + 设备原始回包十六进制），
    /// 跟在 <c>ERROR:GENERIC:</c> 后面回给客户端显示。只含协议字节，不含密钥材料。
    /// </summary>
    public string? LastPairFailureDetail { get; private set; }

    private PairFailureReason PairFail(string detail)
    {
        LastPairFailureDetail = detail;
        _log.LogWarning("配对失败: {Detail}", detail);
        return PairFailureReason.Generic;
    }

    public void ResetPairing()
    {
        _security.ClearPairing();
        _profiles.ActiveDeviceId = null;
        _keyCheck = KeyCheck.Unknown;
    }

    // ============ 设备信息（GET_STATUS 0x01）============

    /// <summary>设备信息：是否已配对（设备侧）、电量%、固件版本、指纹数。</summary>
    public async Task<(bool Paired, int? Battery, string? Firmware, int FpCount)?> GetDeviceInfoAsync()
    {
        byte[]? r = await SendCommandAsync(ImmurokCommand.GetStatus);
        if (r is not { Length: >= 3 } || r[0] != (byte)ImmurokStatus.Ok)
            return null;

        byte bitmap = r[1];
        bool paired = r[2] != 0;
        int? battery = r.Length >= 4 ? r[3] : null;
        string? fw = null;
        if (r.Length >= 9)
        {
            int build = (r[7] << 8) | r[8];
            fw = $"{r[4]}.{r[5]}.{r[6]}.{build:x}";
        }
        else if (r.Length >= 7)
        {
            fw = $"{r[4]}.{r[5]}.{r[6]}";
        }
        int fpCount = 0;
        for (int i = 0; i < 5; i++) if ((bitmap & (1 << i)) != 0) fpCount++;
        return (paired, battery, fw, fpCount);
    }

    // ============ OTA 传输 ============

    public bool OtaAvailable => _connected && _otaChar is not null;

    /// <summary>
    /// 写 OTA 特征后轮询读取响应（对齐 macOS <c>otaWriteAndRead</c>）：
    /// 固件异步操作（如 ERASE）未完成时读到空数据，每 200ms 重读，直到非空或超时。
    /// </summary>
    public async Task<byte[]?> OtaWriteReadAsync(byte[] data, int timeoutMs)
    {
        var otaChar = _otaChar;
        if (otaChar is null) return null;
        await _otaGate.WaitAsync().ConfigureAwait(false);
        try
        {
            GattWriteResult w = await otaChar.WriteValueWithResultAsync(data.AsBuffer(), GattWriteOption.WriteWithResponse);
            if (w.Status != GattCommunicationStatus.Success)
            {
                _log.LogError("OTA 写失败: {Status}", w.Status);
                return null;
            }

            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                try
                {
                    GattReadResult r = await otaChar.ReadValueAsync(BluetoothCacheMode.Uncached);
                    if (r.Status == GattCommunicationStatus.Success)
                    {
                        byte[] resp = r.Value.ToArray();
                        if (resp.Length > 0)
                        {
                            _log.LogDebug("OTA RX [{Hex}]", Convert.ToHexString(resp));
                            return resp;
                        }
                        // 空数据 = 固件异步操作仍在进行，继续轮询。
                    }
                }
                catch (Exception ex) { _log.LogDebug(ex, "OTA 轮询读异常，重试"); }
                await Task.Delay(200).ConfigureAwait(false);
            }
            _log.LogWarning("OTA 读超时 ({Timeout}ms)", timeoutMs);
            return null;
        }
        finally { _otaGate.Release(); }
    }

    /// <summary>
    /// 写 OTA 特征的 PROM 数据块。
    ///
    /// <para><paramref name="sync"/>=false 用 Write Command（无响应），最快但**无背压**：
    /// WinRT 把包交给系统蓝牙栈缓冲后立即返回，并不代表已经上天线。macOS 侧靠
    /// CoreBluetooth 的 <c>canSendWriteWithoutResponse</c> 天然限流，Windows 无对等 API，
    /// 于是全部数据块会在几秒内排队完毕、进度瞬间冲到 100%，而实际射频传输还要 70~80s。</para>
    ///
    /// <para><paramref name="sync"/>=true 改用 Write Request（有响应）作为**顺序屏障**：
    /// ATT 保证同一连接上的操作按序处理，因此该响应返回时，此前排队的所有 Write Command
    /// 都已被对端消费掉。每隔若干块插一次即可把队列深度钳住，让进度反映真实传输进度。
    /// 应用层命令字节完全相同（仍是 0x80 数据块），固件侧处理逻辑不变；该特征本就支持
    /// 有响应写（INFO/ERASE/HEADER/END 走的就是这条路径）。</para>
    /// </summary>
    public async Task<bool> OtaWriteChunkAsync(byte[] data, bool sync = false)
    {
        if (_otaChar is null) return false;
        try
        {
            GattWriteResult w = await _otaChar.WriteValueWithResultAsync(
                data.AsBuffer(),
                sync ? GattWriteOption.WriteWithResponse : GattWriteOption.WriteWithoutResponse);
            return w.Status == GattCommunicationStatus.Success;
        }
        catch (Exception ex) { _log.LogError(ex, "OTA 数据块写失败 (sync={Sync})", sync); return false; }
    }

    /// <summary>写 OTA 特征（无响应，用于 PROM 数据块）。</summary>
    public Task<bool> OtaWriteNoResponseAsync(byte[] data) => OtaWriteChunkAsync(data, sync: false);

    // ============ 密钥库（SSH=0 / OTP=1 / API=2）============

    public const byte CatSsh = 0, CatOtp = 1, CatApi = 2;

    private static int NameLen(byte cat) => cat switch { CatSsh => 16, CatOtp => 30, _ => 32 };

    /// <summary>某类密钥条目数（KEY_COUNT）。响应 [OK][count][checksum:4B]。</summary>
    /// <summary>各类密钥的容量上限（与固件 / macOS 一致），用来识别错位的 KEY_COUNT 应答。</summary>
    private static int MaxEntries(byte cat) => cat switch { CatSsh => 32, CatOtp => 128, _ => 50 };

    /// <summary>
    /// 某类密钥的条目数 + 校验和（同一条 KEY_COUNT）。超时 / 断开 / 应答错位返回 null，
    /// 调用方不要把它当成 0 条。
    /// </summary>
    public async Task<KeyDigest?> GetKeyDigestAsync(byte cat)
    {
        byte[]? r = await SendCommandAsync(ImmurokCommand.KeyCount, new[] { cat });
        return r is null ? null : KeyDigest.Parse(r, MaxEntries(cat));
    }

    public async Task<int> GetKeyCountAsync(byte cat)
    {
        byte[]? r = await SendCommandAsync(ImmurokCommand.KeyCount, new[] { cat });
        if (r is { Length: >= 2 } && r[0] == (byte)ImmurokStatus.Ok) return r[1];
        return 0;
    }

    /// <summary>读条目名（KEY_READ offset 0）。响应 [OK][total][off][data...]。</summary>
    public async Task<string?> ReadKeyNameAsync(byte cat, byte idx)
    {
        byte[]? r = await SendCommandAsync(ImmurokCommand.KeyRead, new[] { cat, idx, (byte)0 });
        if (r is not { Length: > 3 } || r[0] != (byte)ImmurokStatus.Ok) return null;
        int n = Math.Min(NameLen(cat), r.Length - 3);
        return CStr(r, 3, n);
    }

    /// <summary>读 OTP 条目名 + 服务（name 0-29, service 30-59）。</summary>
    public async Task<(string Name, string Service)?> ReadOtpNameServiceAsync(byte idx)
    {
        byte[]? r = await SendCommandAsync(ImmurokCommand.KeyRead, new[] { CatOtp, idx, (byte)0 });
        if (r is not { Length: > 3 } || r[0] != (byte)ImmurokStatus.Ok) return null;
        int dataLen = r.Length - 3;
        string name = CStr(r, 3, Math.Min(30, dataLen));
        string svc = dataLen > 30 ? CStr(r, 33, Math.Min(30, dataLen - 30)) : "";
        return (name, svc);
    }

    /// <summary>读取整条条目（分块 KEY_READ，off 递增至设备报告的可读大小）。用于 imk get 读 API 值。</summary>
    public async Task<byte[]?> ReadKeyEntryAsync(byte cat, byte idx)
    {
        if (!await EnsureSecretBudgetAsync("KEY_READ").ConfigureAwait(false)) return null;
        byte[]? acc = null;
        int total = 0, off = 0;
        for (int guard = 0; guard < 64; guard++)
        {
            byte[]? r = await SendCommandAsync(ImmurokCommand.KeyRead, new[] { cat, idx, (byte)off });
            if (r is { Length: >= 1 } && r[0] == (byte)ImmurokStatus.WaitFingerprint)
            {
                // 固件对 KEY_READ 回 WAIT_FP 时**不挂待执行命令**（hidkbd.c KEY_READ：直接 break），
                // 触摸后不会有结果帧——那次触摸只被当成普通匹配（0x21）。以前这里用 RunFpGateAsync 干等
                // 结果，永远等不到（客户端认证窗不关，30s 超时）；只有 GateBudget 恰好耗尽、上面先走了
                // AUTH_REQUEST 时才读得出来。正确做法：发 AUTH_REQUEST 过一次真实触摸（它会置 AUTH
                // cooldown，KEY_READ 的秘密区认 KEYSTORE 或 AUTH 任一 cooldown），再重读同一偏移。
                if (!await AuthenticateAsync().ConfigureAwait(false)) return null;
                _gateBudget.Touched();
                r = await SendCommandAsync(ImmurokCommand.KeyRead, new[] { cat, idx, (byte)off });
            }
            if (r is not { Length: > 3 } || r[0] != (byte)ImmurokStatus.Ok) return null;
            int devTotal = r[1], roff = r[2], chunk = r.Length - 3;
            if (acc is null) { total = devTotal > 0 ? devTotal : 160; acc = new byte[total]; }
            int copy = Math.Min(chunk, total - roff);
            if (copy <= 0) return null;
            Array.Copy(r, 3, acc, roff, copy);
            off = roff + copy;
            if (off >= total) return acc;
        }
        return acc;
    }

    /// <summary>
    /// 读秘密命令（OTP 取码 / API 值 / 签名）转发前的预算检查。预算耗尽就先发 AUTH_REQUEST——
    /// 固件对它永远要求新触摸——逼一次真实触摸；用户没摸 / 按错 / 超时返回 false，调用方按拒绝处理。
    /// 不能只依赖固件自己的门：它的 cooldown 会被每次通过续期（见 <see cref="Ble.GateBudget"/>）。
    /// </summary>
    private async Task<bool> EnsureSecretBudgetAsync(string what)
    {
        if (_gateBudget.TryUse()) return true;
        _log.LogInformation("{What}：指纹门预算耗尽，要求重新触摸", what);
        if (!await AuthenticateAsync().ConfigureAwait(false))
        {
            _log.LogInformation("{What}：重新触摸未通过，拒绝", what);
            return false;
        }
        return _gateBudget.TryUse();
    }

    public enum GateOutcome { Ok, Rejected, Timeout, NoFingerprint }

    public async Task<GateOutcome> ConfirmCredentialChangeAsync(CancellationToken ct)
    {
        int generation = Volatile.Read(ref _connectionGeneration);
        var link = _cmdChar;
        byte[]? capabilities = await ReadRoutingAsync(FingerprintRouting.StatusIndex, ct).ConfigureAwait(false);
        if (link is null || !ReferenceEquals(link, _cmdChar) ||
            generation != Volatile.Read(ref _connectionGeneration))
            return GateOutcome.Timeout;
        if (capabilities is [(byte)ImmurokStatus.ErrNoFpEnrolled])
            return GateOutcome.NoFingerprint;
        bool legacy = FingerprintRouting.IsLegacyStatusResponse(capabilities);
        if (!legacy && (capabilities is null || FingerprintRouting.ParseStatus(capabilities) is null))
            return GateOutcome.Timeout;
        var command = legacy ? ImmurokCommand.AuthRequest : ImmurokCommand.CredentialConfirm;
        byte? status = await RunManagementCommandAsync(command, [], ct, generation).ConfigureAwait(false);
        return status switch
        {
            0 when ReferenceEquals(link, _cmdChar) &&
                generation == Volatile.Read(ref _connectionGeneration) => GateOutcome.Ok,
            (byte)ImmurokStatus.ErrNoFpEnrolled => GateOutcome.NoFingerprint,
            null => GateOutcome.Timeout,
            _ => GateOutcome.Rejected,
        };
    }

    /// <summary>裸指纹认证（AUTH_REQUEST 0x33，含指纹门）。用于 imk agent 运行高危命令前的用户在场确认。</summary>
    public async Task<bool> AuthenticateAsync(int timeoutMs = 30000)
        => await AuthenticateDetailedAsync(timeoutMs).ConfigureAwait(false) == GateOutcome.Ok;

    /// <summary>
    /// 同 <see cref="AuthenticateAsync"/>，但区分「超时 / 取消」与「按错 / 被拒」——拒绝要有话说（设计稿 §9.9）。
    /// 固件对 AUTH_REQUEST 永远要求一次新触摸（hidkbd.c:5908），不看 cooldown。
    /// </summary>
    public async Task<GateOutcome> AuthenticateDetailedAsync(int timeoutMs = 30000)
    {
        byte[]? r = await SendCommandAsync(ImmurokCommand.AuthRequest, Array.Empty<byte>());
        if (r is not { Length: >= 1 }) return GateOutcome.Timeout;
        if (r[0] == (byte)ImmurokStatus.WaitFingerprint)
        {
            byte[]? res = await RunFpGateAsync(timeoutMs);
            if (res is null) return GateOutcome.Timeout;
            return res is { Length: >= 1 } && res[0] == (byte)ImmurokStatus.Ok ? GateOutcome.Ok : GateOutcome.Rejected;
        }
        // 设备上一枚指纹都没有时固件直接拒（不亮灯、不等触摸）。单独报出来，
        // 否则界面只能显示「被拒」，新设备在录指纹之前设密码就是这个结果。
        if (r[0] == (byte)ImmurokStatus.ErrNoFpEnrolled) return GateOutcome.NoFingerprint;
        return GateOutcome.Rejected;
    }

    /// <summary>取 TOTP 当前验证码（KEY_OTP_GET，含指纹门）。返回 6 位数字或 null。</summary>
    public async Task<string?> GetOtpCodeAsync(byte idx)
    {
        if (!await EnsureSecretBudgetAsync("KEY_OTP_GET").ConfigureAwait(false)) return null;
        uint ts = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        byte[] payload = { idx, (byte)ts, (byte)(ts >> 8), (byte)(ts >> 16), (byte)(ts >> 24) };
        byte[]? r = await SendCommandAsync(ImmurokCommand.KeyOtpGet, payload);
        if (r is not { Length: >= 1 }) return null;

        if (r[0] == (byte)ImmurokStatus.Ok && r.Length >= 7)
            return Ascii(r, 1, 6);
        if (r[0] == (byte)ImmurokStatus.WaitFingerprint)
        {
            byte[]? res = await RunFpGateAsync(30000);
            if (res is { Length: >= 7 } && res[0] == (byte)ImmurokStatus.Ok)
                return Ascii(res, 1, 6);
        }
        return null;
    }

    /// <summary>删除密钥条目（KEY_DELETE，含指纹门）。</summary>
    public async Task<bool> DeleteKeyAsync(byte cat, byte idx)
    {
        byte[]? r = await SendCommandAsync(ImmurokCommand.KeyDelete, new[] { cat, idx });
        if (r is not { Length: >= 1 }) return false;
        if (r[0] == (byte)ImmurokStatus.Ok) return true;
        if (r[0] == (byte)ImmurokStatus.WaitFingerprint)
        {
            byte[]? res = await RunFpGateAsync(30000);
            return res is { Length: >= 1 } && res[0] == (byte)ImmurokStatus.Ok;
        }
        return false;
    }

    /// <summary>读结果缓冲区（KEY_RESULT 分块）。</summary>
    private async Task<byte[]?> ReadResultBufferAsync()
    {
        byte[]? acc = null;
        int off = 0;
        for (int guard = 0; guard < 64; guard++)
        {
            byte[]? r = await SendCommandAsync(ImmurokCommand.KeyResult, new[] { (byte)off });
            if (r is not { Length: > 3 } || r[0] != (byte)ImmurokStatus.Ok) return null;
            int total = r[1];
            int roff = r[2];
            int chunk = r.Length - 3;
            acc ??= new byte[total];
            int copy = Math.Min(chunk, total - roff);
            if (copy <= 0) return null;
            Array.Copy(r, 3, acc, roff, copy);
            off = roff + copy;
            if (off >= total) return acc;
        }
        return acc;
    }

    /// <summary>取 SSH 公钥（64B 大端 x||y）。KEY_GETPUB 后读结果缓冲区。</summary>
    public async Task<byte[]?> SshGetPubAsync(byte idx)
    {
        await _resultGate.WaitAsync().ConfigureAwait(false);
        try
        {
            byte[]? r = await SendCommandAsync(ImmurokCommand.KeyGetPub, new[] { (byte)0, idx });
            if (r is not { Length: >= 1 } || r[0] != (byte)ImmurokStatus.Ok) return null;
            byte[]? le = await ReadResultBufferAsync();
            if (le is not { Length: 64 }) return null;
            return ToBigEndian64(le);
        }
        finally { _resultGate.Release(); }
    }

    /// <summary>SSH 公钥的 OpenSSH 指纹：SHA256:&lt;base64 无填充&gt;。输入 64B 大端 x||y。</summary>
    public static string SshFingerprint(byte[] pubBe64)
    {
        byte[] blob = BuildSshBlob(pubBe64);
        byte[] hash = System.Security.Cryptography.SHA256.HashData(blob);
        return "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
    }

    /// <summary>SSH 公钥 authorized_keys 一行：ecdsa-sha2-nistp256 &lt;base64 blob&gt; &lt;comment&gt;。</summary>
    public static string SshAuthorizedKey(byte[] pubBe64, string comment)
        => $"ecdsa-sha2-nistp256 {Convert.ToBase64String(BuildSshBlob(pubBe64))} {comment}";

    private static byte[] BuildSshBlob(byte[] pubBe64)
    {
        // [len]"ecdsa-sha2-nistp256"[len]"nistp256"[len=65]0x04||x||y  = 104B
        static void PutStr(List<byte> b, byte[] s)
        {
            b.Add((byte)(s.Length >> 24)); b.Add((byte)(s.Length >> 16));
            b.Add((byte)(s.Length >> 8)); b.Add((byte)s.Length);
            b.AddRange(s);
        }
        var blob = new List<byte>(104);
        PutStr(blob, "ecdsa-sha2-nistp256"u8.ToArray());
        PutStr(blob, "nistp256"u8.ToArray());
        blob.Add(0); blob.Add(0); blob.Add(0); blob.Add(65);
        blob.Add(0x04);
        blob.AddRange(pubBe64);
        return blob.ToArray();
    }

    private static byte[] ToBigEndian64(byte[] le)
    {
        var be = new byte[64];
        for (int i = 0; i < 32; i++) be[i] = le[31 - i];       // x
        for (int i = 0; i < 32; i++) be[32 + i] = le[63 - i];  // y
        return be;
    }

    private static string CStr(byte[] b, int start, int len)
    {
        int end = start;
        int limit = Math.Min(start + len, b.Length);
        while (end < limit && b[end] != 0) end++;
        return System.Text.Encoding.UTF8.GetString(b, start, end - start);
    }

    private static string Ascii(byte[] b, int start, int len)
        => System.Text.Encoding.ASCII.GetString(b, start, Math.Min(len, b.Length - start));

    /// <summary>写入完整条目（分块 KEY_WRITE + KEY_COMMIT）。idx=0xFF 为新增。提交走指纹门。</summary>
    public async Task<bool> WriteKeyEntryAsync(byte cat, byte idx, byte[] data)
    {
        const int chunk = 59;
        int off = 0;
        while (off < data.Length)
        {
            int len = Math.Min(chunk, data.Length - off);
            byte[] payload = new byte[3 + len];
            payload[0] = cat; payload[1] = idx; payload[2] = (byte)off;
            Array.Copy(data, off, payload, 3, len);
            byte[]? r = await SendCommandAsync(ImmurokCommand.KeyWrite, payload);
            if (r is not { Length: >= 1 } || r[0] != (byte)ImmurokStatus.Ok) return false;
            off += len;
        }
        // 提交（可能指纹门）
        byte[]? c = await SendCommandAsync(ImmurokCommand.KeyCommit, new[] { cat, idx });
        if (c is not { Length: >= 1 }) return false;
        if (c[0] == (byte)ImmurokStatus.Ok) return true;
        if (c[0] == (byte)ImmurokStatus.WaitFingerprint)
        {
            byte[]? res = await RunFpGateAsync(30000);
            return res is { Length: >= 1 } && res[0] == (byte)ImmurokStatus.Ok;
        }
        return false;
    }

    /// <summary>片上生成 SSH（ECDSA P-256）密钥（KEY_GENERATE，指纹门）。返回 (idx, 64B 大端公钥)。</summary>
    public async Task<(byte Idx, byte[] PubBe)?> SshGenerateAsync(string name)
    {
        await _resultGate.WaitAsync().ConfigureAwait(false);
        try { return await SshGenerateCoreAsync(name).ConfigureAwait(false); }
        finally { _resultGate.Release(); }
    }

    private async Task<(byte Idx, byte[] PubBe)?> SshGenerateCoreAsync(string name)
    {
        byte[] payload = new byte[17];
        payload[0] = CatSsh;
        byte[] nb = System.Text.Encoding.UTF8.GetBytes(name);
        Array.Copy(nb, 0, payload, 1, Math.Min(16, nb.Length));

        byte[]? r = await SendCommandAsync(ImmurokCommand.KeyGenerate, payload, timeoutMs: 15000);
        if (r is not { Length: >= 1 }) return null;

        byte newIdx = 0;
        if (r[0] == (byte)ImmurokStatus.Ok)
        {
            if (r.Length >= 3) newIdx = r[2];
        }
        else if (r[0] == (byte)ImmurokStatus.WaitFingerprint)
        {
            byte[]? res = await RunFpGateAsync(30000);
            if (res is null) return null;
            int count = await GetKeyCountAsync(CatSsh);
            newIdx = (byte)Math.Max(0, count - 1);
        }
        else return null;

        byte[]? le = await ReadResultBufferAsync();
        if (le is not { Length: 64 }) return null;
        return (newIdx, ToBigEndian64(le));
    }

    /// <summary>
    /// ECDSA P-256 签名（KEY_SIGN，指纹门）。输入 32B 哈希，成功返回 64B 大端 r||s；
    /// 失败时 Sig 为 null，Failure 给出原因（终端提示用）。
    /// </summary>
    public async Task<(byte[]? Sig, SignFailure Failure)> SshSignAsync(byte idx, byte[] hash32)
    {
        await _resultGate.WaitAsync().ConfigureAwait(false);
        try { return await SshSignCoreAsync(idx, hash32).ConfigureAwait(false); }
        finally { _resultGate.Release(); }
    }

    private async Task<(byte[]? Sig, SignFailure Failure)> SshSignCoreAsync(byte idx, byte[] hash32)
    {
        if (hash32.Length != 32) return (null, SignFailure.Error);
        if (!_connected) return (null, SignFailure.Disconnected);
        _lastGateFailure = SignFailure.None; // 预算门没进门就失败时，别读到上一次的原因
        if (!await EnsureSecretBudgetAsync("KEY_SIGN").ConfigureAwait(false))
            return (null, GateFailureOr(SignFailure.Error));
        byte[] payload = new byte[3 + 32];
        payload[0] = CatSsh; payload[1] = idx; payload[2] = 0;
        Array.Copy(hash32, 0, payload, 3, 32);

        byte[]? r = await SendCommandAsync(ImmurokCommand.KeySign, payload, timeoutMs: 15000);
        if (r is not { Length: >= 1 })
            return (null, _connected ? SignFailure.Timeout : SignFailure.Disconnected);
        if (r[0] == (byte)ImmurokStatus.Ok) { /* 直接完成 */ }
        else if (r[0] == (byte)ImmurokStatus.WaitFingerprint || r[0] == 0x10)
        {
            // 签名完成帧是 [OK][0x40]；其它结果说明没签，别去读结果缓冲区（里面是上一次的残留）。
            byte[]? g = await RunFpGateAsync(45000, approved: r[0] == 0x10);
            if (g is null) return (null, GateFailureOr(SignFailure.Error));
            if (g[0] != (byte)ImmurokStatus.Ok)
            {
                _log.LogWarning("KEY_SIGN 门结果异常: [{Hex}]", RedactFrame(g));
                return (null, SignFailure.Error);
            }
        }
        else if (r[0] == NotifyOpcode.LinkParams)
        {
            _log.LogWarning("设备拒绝执行 KEY_SIGN：BLE 链路参数不足（0xE1），稍后重试");
            return (null, SignFailure.LinkParams);
        }
        else return (null, SignFailure.Error);

        byte[]? le = await ReadResultBufferAsync();
        if (le is not { Length: 64 }) return (null, _connected ? SignFailure.Error : SignFailure.Disconnected);
        return (ToBigEndian64(le), SignFailure.None);
    }

    private SignFailure GateFailureOr(SignFailure fallback)
        => _lastGateFailure == SignFailure.None ? fallback : _lastGateFailure;

    /// <summary>列出全部 SSH 密钥（含 64B 大端公钥），供 SSH agent 构建身份列表。</summary>
    /// <param name="knownCount">调用方已经读过数量时传进来，省一条 KEY_COUNT。</param>
    public async Task<List<(byte Idx, string Name, byte[] PubBe)>> SshListWithPubAsync(int? knownCount = null)
    {
        var list = new List<(byte, string, byte[])>();
        int count = knownCount ?? await GetKeyCountAsync(CatSsh);
        for (byte i = 0; i < count; i++)
        {
            string name = await ReadKeyNameAsync(CatSsh, i) ?? "";
            byte[]? pub = await SshGetPubAsync(i);
            if (pub is not null) list.Add((i, name, pub));
        }
        return list;
    }

    /// <summary>SSH 公钥 blob（104B），供 agent 作身份 keyBlob / 匹配签名请求。</summary>
    public static byte[] SshBlob(byte[] pubBe64) => BuildSshBlob(pubBe64);

    /// <summary>零填充定长字段。</summary>
    /// <summary>
    /// 名字写进 size 字节的定长字段后、再按读取路径（截到首个 NUL、UTF-8 解码）读回来的样子。
    /// 写入后就地补丁本地列表缓存时用：缓存里存的必须和重读设备得到的一字不差（超长名字会被截断）。
    /// </summary>
    public static string FieldText(string value, int size) => CStr(BuildField(value, size), 0, size);

    /// <summary>名字字段长度（KEY_READ 读名字的长度，与写入时的字段一致）。</summary>
    public static int NameFieldLen(byte cat) => NameLen(cat);

    public static byte[] BuildField(string value, int size)
    {
        byte[] f = new byte[size];
        byte[] u = System.Text.Encoding.UTF8.GetBytes(value);
        Array.Copy(u, 0, f, 0, Math.Min(size, u.Length));
        return f;
    }

    public async ValueTask DisposeAsync()
    {
        if (_reconnectTimer is not null)
        {
            await _reconnectTimer.DisposeAsync();
            _reconnectTimer = null;
        }
        StopScan();
        if (_rspChar is not null) { try { _rspChar.ValueChanged -= OnRspValueChanged; } catch { } }
        _service?.Dispose();
        _otaService?.Dispose();
        _connParamsRequest?.Dispose();
        _device?.Dispose();
        _cmdGate.Dispose();
        _connectGate.Dispose();
        _otaGate.Dispose();
        await Task.CompletedTask;
    }
}
