#requires -Version 5.1
<#
.SYNOPSIS
  immurok Windows 兼容性快速检测（给用户自己跑，不需要管理员，不改任何系统设置）。

  自动检测：系统版本 / 架构 / S 模式 / 蓝牙 LE / 账户类型 / 远程桌面 / 虚拟机 / 管理员 /
           企业策略 / 是否已装 immurok。
  问一题：这个账户能不能用密码登录（指纹解锁靠的是替你输密码，没有密码就解不了锁）。

  报告里不含用户名、计算机名、邮箱、蓝牙地址，可以直接贴给客服。

.PARAMETER NonInteractive
  不提问、结束不等按键（给客服远程跑或批量收集用）。

.PARAMETER Lang
  zh / en，默认跟随系统界面语言。

.NOTES
  本文件含中文，必须保存为 UTF-8 with BOM（Windows PowerShell 5.1 按 ANSI 读无 BOM 文件会把代码吃掉）。
  WinRT 蓝牙查询只在 Windows PowerShell 5.1 里可用；用 pwsh 7 跑时退回到 PnP 设备列表，结论会粗一些。
#>
param(
    [switch]$NonInteractive,
    [ValidateSet('', 'zh', 'en')][string]$Lang = ''
)

$ErrorActionPreference = 'Stop'
$ScriptVersion = '1.0'

# ---------------------------------------------------------------- 语言

if ($Lang -eq '') {
    $Lang = 'en'
    try { if ((Get-UICulture).Name -like 'zh*') { $Lang = 'zh' } } catch {}
}
$Zh = ($Lang -eq 'zh')
function T([string]$zh, [string]$en) { if ($Zh) { $zh } else { $en } }

try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}

# ---------------------------------------------------------------- 结果收集

$Results = New-Object System.Collections.Generic.List[object]

function Add-Result([string]$Level, [string]$Item, [string]$Detail, [string]$Fix = '') {
    $Results.Add([pscustomobject]@{ Level = $Level; Item = $Item; Detail = $Detail; Fix = $Fix })
    $tag   = @{ OK = '[ OK ]'; WARN = '[WARN]'; FAIL = '[FAIL]'; INFO = '[INFO]' }[$Level]
    $color = @{ OK = 'Green'; WARN = 'Yellow'; FAIL = 'Red'; INFO = 'Gray' }[$Level]
    Write-Host ("{0} {1}: {2}" -f $tag, $Item, $Detail) -ForegroundColor $color
    if ($Fix) { Write-Host ("       -> {0}" -f $Fix) -ForegroundColor $color }
}

function Get-RegValue([string]$Path, [string]$Name) {
    try { (Get-ItemProperty -Path $Path -Name $Name -ErrorAction Stop).$Name } catch { $null }
}

Write-Host ''
Write-Host (T "immurok Windows 兼容性检测 v$ScriptVersion" "immurok Windows compatibility check v$ScriptVersion") -ForegroundColor Cyan
Write-Host (T '只读检测，不会修改系统。' 'Read-only: nothing on this PC is changed.') -ForegroundColor DarkGray
Write-Host ''

# ---------------------------------------------------------------- 1. 系统版本

$cv = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$build = [int](Get-RegValue $cv 'CurrentBuildNumber')
$ubr = Get-RegValue $cv 'UBR'
$displayVer = Get-RegValue $cv 'DisplayVersion'
if (-not $displayVer) { $displayVer = Get-RegValue $cv 'ReleaseId' }
$productName = Get-RegValue $cv 'ProductName'
$installType = Get-RegValue $cv 'InstallationType'   # Client / Server / Server Core
# 注册表 ProductName 在 Windows 11 上仍写 "Windows 10 ..."，按 build 号纠正
if ($build -ge 22000 -and $productName -like 'Windows 10*') { $productName = $productName -replace '^Windows 10', 'Windows 11' }
$osText = "$productName $displayVer (build $build.$ubr)"

if ($build -lt 17763) {
    Add-Result FAIL (T '系统版本' 'Windows version') $osText `
        (T '需要 Windows 10 1809 或更新版本，请先升级系统。' 'Requires Windows 10 version 1809 or later. Please update Windows first.')
} elseif ($installType -like 'Server*') {
    Add-Result WARN (T '系统版本' 'Windows version') $osText `
        (T 'Windows Server 未经测试，可能可用，但不提供支持。' 'Windows Server is untested. It may work but is not supported.')
} else {
    Add-Result OK (T '系统版本' 'Windows version') $osText
}

# ---------------------------------------------------------------- 2. 架构

$arch = 'unknown'
try {
    switch ((Get-CimInstance Win32_Processor -ErrorAction Stop | Select-Object -First 1).Architecture) {
        12 { $arch = 'arm64' }
        9  { $arch = 'x64' }
        0  { $arch = 'x86' }
    }
} catch {}
if ($arch -eq 'unknown') {
    $pa = $env:PROCESSOR_ARCHITEW6432; if (-not $pa) { $pa = $env:PROCESSOR_ARCHITECTURE }
    switch ($pa) { 'ARM64' { $arch = 'arm64' } 'AMD64' { $arch = 'x64' } 'x86' { $arch = 'x86' } }
}
$os64 = [Environment]::Is64BitOperatingSystem

if (-not $os64 -or $arch -eq 'x86') {
    Add-Result FAIL (T '处理器架构' 'CPU architecture') (T '32 位系统' '32-bit Windows') `
        (T '只支持 64 位 Windows（x64 或 Arm64）。' 'Only 64-bit Windows (x64 or Arm64) is supported.')
} elseif ($arch -eq 'arm64') {
    Add-Result OK (T '处理器架构' 'CPU architecture') 'Arm64' `
        (T '请下载 Arm64 安装包，x64 安装包在这台电脑上无法解锁屏幕。' 'Download the Arm64 installer. The x64 installer cannot unlock the screen on this PC.')
} elseif ($arch -eq 'x64') {
    Add-Result OK (T '处理器架构' 'CPU architecture') 'x64' (T '请下载 x64 安装包。' 'Download the x64 installer.')
} else {
    Add-Result WARN (T '处理器架构' 'CPU architecture') (T '无法识别' 'unknown')
}

# ---------------------------------------------------------------- 3. S 模式

$sMode = (Get-RegValue 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy' 'SkuPolicyRequired') -eq 1
if ($sMode) {
    Add-Result FAIL (T 'S 模式' 'S mode') (T '这台电脑处于 S 模式' 'This PC is in S mode') `
        (T 'S 模式只能装应用商店的应用。可在 设置 > 系统 > 激活 中免费退出 S 模式（不可逆）。' `
           'S mode only allows Store apps. You can switch out for free in Settings > System > Activation (one-way).')
} else {
    Add-Result OK (T 'S 模式' 'S mode') (T '未开启' 'off')
}

# ---------------------------------------------------------------- 4. 蓝牙

$btLevel = $null
$btDetail = ''
$btFix = ''
$btItem = (T '蓝牙 (BLE)' 'Bluetooth (BLE)')

function Invoke-WinRtAwait($op, [Type]$resultType) {
    $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
    } | Select-Object -First 1
    $task = $asTask.MakeGenericMethod($resultType).Invoke($null, @($op))
    if (-not $task.Wait(8000)) { throw 'timeout' }
    $task.Result
}

$winrtDone = $false
if ($PSVersionTable.PSEdition -ne 'Core') {
    try {
        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $null = [Windows.Devices.Bluetooth.BluetoothAdapter,Windows.Devices.Bluetooth,ContentType=WindowsRuntime]
        $null = [Windows.Devices.Radios.Radio,Windows.System.Devices,ContentType=WindowsRuntime]
        $adapter = Invoke-WinRtAwait ([Windows.Devices.Bluetooth.BluetoothAdapter]::GetDefaultAsync()) ([Windows.Devices.Bluetooth.BluetoothAdapter])
        $winrtDone = $true
        if ($null -eq $adapter) {
            $btLevel = 'FAIL'
            $btDetail = (T '没有找到蓝牙适配器' 'No Bluetooth adapter found')
            $btFix = (T '台式机通常没有内置蓝牙，可以买一个支持蓝牙 4.0 以上的 USB 蓝牙适配器。如果有蓝牙但被关了驱动，请在设备管理器里启用。' `
                        'Many desktops have no built-in Bluetooth. A USB Bluetooth 4.0+ adapter works. If you do have one, check it is enabled in Device Manager.')
        } elseif (-not $adapter.IsLowEnergySupported -or -not $adapter.IsCentralRoleSupported) {
            $btLevel = 'FAIL'
            $btDetail = (T '蓝牙适配器不支持低功耗蓝牙 (BLE)' 'The Bluetooth adapter does not support Bluetooth Low Energy')
            $btFix = (T '需要支持蓝牙 4.0 以上的适配器（大多数 USB 蓝牙 5.x 适配器都可以）。' 'A Bluetooth 4.0+ adapter is required (most USB Bluetooth 5.x adapters work).')
        } else {
            $radioState = $null
            try {
                $radio = Invoke-WinRtAwait ($adapter.GetRadioAsync()) ([Windows.Devices.Radios.Radio])
                if ($radio) { $radioState = $radio.State.ToString() }
            } catch {}
            if ($radioState -eq 'On' -or $null -eq $radioState) {
                $btLevel = 'OK'
                $btDetail = (T '支持 BLE，蓝牙已打开' 'BLE supported, Bluetooth is on')
                if ($null -eq $radioState) { $btDetail = (T '支持 BLE（开关状态读不到）' 'BLE supported (could not read on/off state)') }
            } else {
                $btLevel = 'WARN'
                $btDetail = (T "支持 BLE，但蓝牙当前是关闭的 ($radioState)" "BLE supported, but Bluetooth is currently off ($radioState)")
                $btFix = (T '使用前在 设置 > 蓝牙和其他设备 中打开蓝牙。' 'Turn Bluetooth on in Settings > Bluetooth & devices before use.')
            }
        }
    } catch {
        $winrtDone = $false
    }
}

if (-not $winrtDone) {
    # 退路：只看 PnP 里有没有正常工作的蓝牙设备，判断不了 BLE 支持
    try {
        $bt = @(Get-PnpDevice -Class Bluetooth -PresentOnly -ErrorAction Stop |
                Where-Object { $_.FriendlyName -notmatch 'Enumerator|RFCOMM|LE Generic|Device Identification' })
        if ($bt.Count -eq 0) {
            $btLevel = 'FAIL'
            $btDetail = (T '没有找到蓝牙适配器' 'No Bluetooth adapter found')
            $btFix = (T '可以买一个支持蓝牙 4.0 以上的 USB 蓝牙适配器。' 'A USB Bluetooth 4.0+ adapter works.')
        } elseif (@($bt | Where-Object { $_.Status -eq 'OK' }).Count -eq 0) {
            $btLevel = 'WARN'
            $btDetail = (T '有蓝牙设备但状态异常（可能被禁用或驱动有问题）' 'Bluetooth hardware found but not working (disabled or driver problem)')
            $btFix = (T '在设备管理器里检查蓝牙驱动。' 'Check the Bluetooth driver in Device Manager.')
        } else {
            $btLevel = 'OK'
            $btDetail = (T '有蓝牙适配器（未能确认是否支持 BLE，近 8 年的电脑基本都支持）' 'Bluetooth adapter present (BLE support not confirmed; nearly all PCs from the last 8 years have it)')
        }
    } catch {
        $btLevel = 'WARN'
        $btDetail = (T '无法查询蓝牙状态' 'Could not query Bluetooth')
    }
}
Add-Result $btLevel $btItem $btDetail $btFix

# ---------------------------------------------------------------- 5. 虚拟机 / 远程桌面

try {
    $cs = Get-CimInstance Win32_ComputerSystem -ErrorAction Stop
    $model = "$($cs.Manufacturer) $($cs.Model)"
    if ($cs.HypervisorPresent -and $model -match 'Virtual|VMware|Parallels|QEMU|UTM|VirtualBox|KVM|Xen|Hyper-V') {
        Add-Result WARN (T '运行环境' 'Environment') (T "虚拟机 ($model)" "Virtual machine ($model)") `
            (T '虚拟机里需要把 USB 蓝牙适配器直通进来，连接稳定性不如实体机。' 'In a VM you must pass a USB Bluetooth adapter through; the link is less stable than on real hardware.')
    }
} catch {}

$isRemote = $false
try { Add-Type -AssemblyName System.Windows.Forms; $isRemote = [System.Windows.Forms.SystemInformation]::TerminalServerSession } catch {}
if (-not $isRemote -and $env:SESSIONNAME -like 'RDP-*') { $isRemote = $true }
if ($isRemote) {
    Add-Result WARN (T '远程桌面' 'Remote Desktop') (T '当前是远程桌面会话' 'You are in a Remote Desktop session') `
        (T '指纹设备只对坐在电脑前登录的用户生效，远程桌面登录用不了。本检测请在电脑前直接运行。' `
           'The fingerprint device only works for the user signed in at the PC itself, not over Remote Desktop. Run this check at the PC.')
}

# ---------------------------------------------------------------- 6. 账户类型

$id = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$sid = $id.User.Value
$principal = New-Object System.Security.Principal.WindowsPrincipal($id)
$isAdminGroup = $false
try {
    # 看是否在 Administrators 组里（UAC 过滤后的令牌也算）
    $isAdminGroup = [bool]($id.Groups | Where-Object { $_.Value -eq 'S-1-5-32-544' }) -or
                    $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
} catch {}

$accountType = 'local'
if ($sid -like 'S-1-12-1-*') {
    $accountType = 'entra'
} elseif ($env:USERDOMAIN -and $env:USERDOMAIN -ne $env:COMPUTERNAME) {
    $accountType = 'domain'
} else {
    try {
        $lu = Get-LocalUser -SID $sid -ErrorAction Stop
        if ("$($lu.PrincipalSource)" -eq 'MicrosoftAccount') { $accountType = 'msa' }
    } catch {
        # Get-LocalUser 不可用时看 IdentityCRL 里有没有已登录的微软账户
        if (Test-Path 'HKCU:\Software\Microsoft\IdentityCRL\UserExtendedProperties') { $accountType = 'msa' }
    }
}

$accountText = switch ($accountType) {
    'local'  { T '本地账户' 'Local account' }
    'msa'    { T '微软账户 (Microsoft 账户)' 'Microsoft account' }
    'domain' { T '公司域账户 (Active Directory)' 'Work domain account (Active Directory)' }
    'entra'  { T '工作/学校账户 (Microsoft Entra ID)' 'Work or school account (Microsoft Entra ID)' }
}
Add-Result INFO (T '账户类型' 'Account type') $accountText

if (-not $isAdminGroup) {
    Add-Result WARN (T '管理员权限' 'Administrator rights') (T '当前账户不是管理员' 'This account is not an administrator') `
        (T '安装时需要管理员密码，请让电脑管理员帮忙安装。' 'Installing needs an administrator password. Ask whoever manages this PC to install it.')
} else {
    Add-Result OK (T '管理员权限' 'Administrator rights') (T '可以安装' 'can install')
}

# ---------------------------------------------------------------- 7. 企业管理 / 策略

$managed = @()
try {
    $ds = (& dsregcmd.exe /status) 2>$null | Out-String
    if ($ds -match 'AzureAdJoined\s*:\s*YES') { $managed += 'Entra joined' }
    if ($ds -match 'DomainJoined\s*:\s*YES') { $managed += 'AD domain joined' }
} catch {}
$mdm = $false
try {
    $mdm = @(Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Enrollments' -ErrorAction Stop |
             Where-Object { (Get-RegValue $_.PSPath 'ProviderID') -in @('MS DM Server', 'WMI_Bridge_SCCM_Server') }).Count -gt 0
} catch {}
if ($mdm) { $managed += 'MDM (Intune)' }

$excluded = Get-RegValue 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System' 'ExcludedCredentialProviders'
$cpClsid = '{C433E3A5-FA34-42B1-A94C-5D793D2EEA83}'
$cpBlocked = $false
if ($excluded) { $cpBlocked = ("$excluded" -match [regex]::Escape($cpClsid)) }

if ($cpBlocked) {
    Add-Result FAIL (T '组策略' 'Group Policy') (T 'IT 策略禁用了 immurok 的登录组件' 'IT policy blocks the immurok sign-in component') `
        (T '指纹解锁屏幕用不了，需要 IT 管理员放行。' 'Fingerprint screen unlock will not work unless your IT admin allows it.')
} elseif ($excluded) {
    Add-Result WARN (T '组策略' 'Group Policy') (T 'IT 策略屏蔽了部分第三方登录组件' 'IT policy excludes some third-party sign-in components') `
        (T '目前没有屏蔽 immurok，但 IT 以后可能会改。' 'immurok is not blocked now, but IT may change this.')
}
if ($managed.Count -gt 0) {
    Add-Result WARN (T '公司管理' 'Managed PC') (T "这台电脑由公司/学校管理 ($($managed -join ', '))" "This PC is managed by an organization ($($managed -join ', '))") `
        (T 'IT 策略可能禁止安装软件或第三方登录组件。用于工作电脑前建议先问一下 IT。' 'IT policy may block installing apps or third-party sign-in components. Check with IT before using it on a work PC.')
}

# ---------------------------------------------------------------- 8. 已安装的 immurok

$installed = $null
foreach ($root in 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall') {
    $k = Join-Path $root '{8D3A1F2C-7B54-4E19-9C6A-2F81D4E7B035}_is1'
    if (Test-Path $k) { $installed = Get-RegValue $k 'DisplayVersion'; if (-not $installed) { $installed = '?' }; break }
}
if ($installed) {
    $svc = Get-Service -Name 'ImmurokService' -ErrorAction SilentlyContinue
    $svcState = if ($svc) { "$($svc.Status)" } else { T '未找到' 'not found' }
    if ($svc -and $svc.Status -ne 'Running') {
        Add-Result WARN 'immurok' (T "已安装 $installed，后台服务未运行 ($svcState)" "installed $installed, background service not running ($svcState)") `
            (T '重启电脑试试；还不行请重新运行安装包。' 'Restart the PC; if that does not help, run the installer again.')
    } else {
        Add-Result INFO 'immurok' (T "已安装 $installed，服务 $svcState" "installed $installed, service $svcState")
    }
}

# ---------------------------------------------------------------- 9. 问答：有没有登录密码

# 指纹解锁 = 触摸后由 immurok 代你提交 Windows 登录密码。PIN、人脸、通行密钥都不能代替密码。
$pwAnswer = 'unknown'
if (-not $NonInteractive) {
    Write-Host ''
    Write-Host (T '最后一个问题' 'One question') -ForegroundColor Cyan
    $acctHint = switch ($accountType) {
        'msa'    { T '（微软账户的密码 = 登录 outlook.com / microsoft.com 用的那个密码）' '(For a Microsoft account this is the password you use on outlook.com / microsoft.com.)' }
        'entra'  { T '（工作/学校账户的密码 = 登录公司邮箱或 Office 365 用的那个密码）' '(For a work/school account this is the password you use for work email or Microsoft 365.)' }
        'domain' { T '（就是你在公司电脑登录界面输入的域密码）' '(Your company domain password.)' }
        default  { '' }
    }
    Write-Host (T '你知道这个 Windows 账户的「密码」吗？不是 PIN，也不是人脸/指纹。' `
                  'Do you know the PASSWORD of this Windows account? Not the PIN, not face or fingerprint.')
    if ($acctHint) { Write-Host $acctHint -ForegroundColor DarkGray }
    Write-Host (T '  [Y] 知道   [N] 不知道 / 我只用 PIN 或人脸   [?] 不确定' '  [Y] Yes   [N] No / I only use a PIN or face   [?] Not sure')
    while ($true) {
        $a = (Read-Host (T '请输入 Y / N / ?' 'Enter Y / N / ?')).Trim().ToUpperInvariant()
        if ($a -in @('Y', 'N', '?')) { break }
    }
    $pwAnswer = @{ 'Y' = 'yes'; 'N' = 'no'; '?' = 'unsure' }[$a]
    Write-Host ''
}

$unlockItem = T '指纹解锁屏幕' 'Fingerprint screen unlock'
switch ($pwAnswer) {
    'yes' {
        Add-Result OK $unlockItem (T '可以使用（在 immurok 里保存一次登录密码即可）' 'Will work (save your sign-in password in immurok once)')
    }
    'no' {
        $fix = switch ($accountType) {
            'local'  { T '本地账户可以在 设置 > 账户 > 登录选项 > 密码 中设置一个密码，之后就能用。' 'Set a password in Settings > Accounts > Sign-in options > Password, then it will work.' }
            'msa'    { T '微软账户如果开了「无密码账户」，需要在 account.microsoft.com > 安全 里关掉无密码并设置密码；忘了密码可以在那里重置。' 'If your Microsoft account is passwordless, turn that off and set a password at account.microsoft.com > Security. You can also reset a forgotten password there.' }
            default  { T '工作/学校账户的密码由 IT 管理，请问 IT 要密码或重置。无密码（只用通行密钥）的账户无法使用指纹解锁。' 'Work/school passwords are managed by IT; ask them for one. Passwordless (passkey-only) accounts cannot use fingerprint unlock.' }
        }
        Add-Result FAIL $unlockItem (T '没有密码就无法解锁：指纹触摸后 immurok 是替你提交登录密码的' 'Needs a password: after your touch, immurok submits your sign-in password for you') $fix
    }
    'unsure' {
        Add-Result WARN $unlockItem (T '取决于你是否有登录密码' 'Depends on whether you have a sign-in password') `
            (T '锁屏 (Win+L) > 登录选项 > 点钥匙图标，试试能不能用密码登录。能登就可以用。' 'Lock the PC (Win+L) > Sign-in options > key icon, and try signing in with a password. If that works, immurok will work.')
    }
    default {
        Add-Result INFO $unlockItem (T '需要账户有登录密码（不是 PIN），本次未询问' 'Needs an account password (not a PIN); not asked in non-interactive mode')
    }
}
if ($accountType -eq 'domain' -and $pwAnswer -eq 'yes') {
    Add-Result INFO (T '域账户' 'Domain account') (T '域账户解锁已支持，但测试较少；遇到问题请导出诊断信息联系我们。' 'Domain accounts are supported but less tested. If unlock fails, export diagnostics from the app and contact us.')
}

# ---------------------------------------------------------------- 总结

$fails = @($Results | Where-Object Level -eq 'FAIL')
$warns = @($Results | Where-Object Level -eq 'WARN')

Write-Host ''
Write-Host ('=' * 60) -ForegroundColor Cyan
$unlockFailOnly = ($fails.Count -gt 0) -and (@($fails | Where-Object { $_.Item -ne $unlockItem -and $_.Item -ne (T '组策略' 'Group Policy') }).Count -eq 0)
if ($fails.Count -eq 0 -and $warns.Count -eq 0) {
    Write-Host (T '结论：这台电脑可以使用 immurok。' 'Result: this PC can use immurok.') -ForegroundColor Green
} elseif ($fails.Count -eq 0) {
    Write-Host (T '结论：可以使用，但请先看上面黄色 [WARN] 的提示。' 'Result: immurok can be used. Please read the yellow [WARN] notes above.') -ForegroundColor Yellow
} elseif ($unlockFailOnly) {
    Write-Host (T '结论：可以安装，但指纹解锁屏幕暂时用不了（见红色 [FAIL]）。SSH 签名、动态验证码等其他功能不受影响。' `
                  'Result: immurok can be installed, but fingerprint screen unlock will not work yet (see red [FAIL]). SSH signing and one-time codes still work.') -ForegroundColor Yellow
} else {
    Write-Host (T '结论：目前无法使用，请先解决红色 [FAIL] 的问题。' 'Result: not usable yet. Fix the red [FAIL] items first.') -ForegroundColor Red
}
Write-Host ('=' * 60) -ForegroundColor Cyan

# 报告文本（不含用户名 / 计算机名 / SID / 蓝牙地址）
$report = New-Object System.Text.StringBuilder
[void]$report.AppendLine("immurok compat check v$ScriptVersion  $(Get-Date -Format 'yyyy-MM-dd HH:mm')")
[void]$report.AppendLine("PS $($PSVersionTable.PSVersion) $($PSVersionTable.PSEdition)  lang=$Lang  password=$pwAnswer")
foreach ($r in $Results) {
    [void]$report.AppendLine(("[{0}] {1}: {2}" -f $r.Level, $r.Item, $r.Detail))
}

if (-not $NonInteractive) {
    Write-Host ''
    Write-Host (T '按 C 复制检测报告（可直接发给客服，不含用户名等个人信息），按其他键退出。' `
                  'Press C to copy the report (safe to send to support; no user name or personal info). Any other key to exit.')
    try {
        $k = [Console]::ReadKey($true)
        if ($k.KeyChar -eq 'c' -or $k.KeyChar -eq 'C') {
            Set-Clipboard -Value $report.ToString()
            Write-Host (T '已复制。' 'Copied.') -ForegroundColor Green
            Start-Sleep -Seconds 1
        }
    } catch {
        Write-Host ''
        Write-Host $report.ToString()
    }
} else {
    Write-Output $report.ToString()
}

if ($fails.Count -gt 0) { exit 2 } elseif ($warns.Count -gt 0) { exit 1 } else { exit 0 }
