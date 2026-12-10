# immurok Windows 兼容性快速检测

给用户自己跑：双击 `immurok-check.cmd`（两个文件放同一目录）。只读、不需要管理员，约 5 秒，中间问一个问题。

自动检测：

| 项 | 不通过时 |
|---|---|
| 系统版本 ≥ Win10 1809 (17763) | FAIL；Windows Server 为 WARN |
| 64 位，告诉用户该下 x64 还是 Arm64 包 | 32 位 FAIL |
| S 模式 | FAIL（只能装商店应用） |
| 蓝牙适配器 / 支持 BLE / 开关状态（WinRT，pwsh 7 下退回 PnP 粗查） | 无适配器或不支持 BLE 为 FAIL，关着为 WARN |
| 虚拟机、远程桌面会话 | WARN（远程桌面用户用不了解锁） |
| 账户类型：本地 / 微软 / AD 域 / Entra（按 SID `S-1-12-1-` 认） | 仅提示 |
| 是否管理员 | WARN（安装要管理员） |
| `ExcludedCredentialProviders` 策略是否屏蔽我们的 CP CLSID；是否被公司管理（dsregcmd / Intune） | 屏蔽为 FAIL，被管理为 WARN |
| 已装 immurok 的版本和服务状态 | 服务没跑为 WARN |

唯一的问题：「你知道这个账户的密码吗（不是 PIN）」。指纹解锁是替用户提交登录密码，没有密码（只用 PIN / 人脸 / 通行密钥）就解不了锁，按账户类型给出设置密码的办法。

结论分四档：能用 / 能用但看 WARN / 能装但解锁不可用（SSH、OTP 不受影响）/ 不能用。最后按 C 把报告复制到剪贴板发给客服，报告里没有用户名、计算机名、SID、蓝牙地址。

客服远程收集：`powershell -ExecutionPolicy Bypass -File immurok-check.ps1 -NonInteractive`，报告走 stdout，退出码 0 = 全过 / 1 = 有 WARN / 2 = 有 FAIL。`-Lang zh|en` 强制语言，默认跟系统界面语言。

注意：`.ps1` 含中文，必须保持 UTF-8 with BOM。

## 和官网的关系

官网问答页 `/windows/check/`（片段 `website/tools/pages/windows-check.html`，逻辑 `website/js/windows-check.js`）**不提供本脚本下载**（2026-12-09 用户决定）。页面上给的是一段裸 PowerShell 命令，只测最关键的一件事：Windows 认不认这个账户的密码。做法照搬 `ImmurokClient/Services/LogonCheck.cs`（`LogonUser` 类型 7）和 `ImmurokCommon/Security/LogonNameFormat.cs`（Entra 账户用 `AzureAD\UPN`），再配一张错误码对照表（1326/1327/1330/1907/1311/受限语言模式）。改了这两处逻辑要同步网页。本脚本留给客服排查用。
