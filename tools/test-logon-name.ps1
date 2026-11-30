#requires -Version 5.1
<#
.SYNOPSIS
  Ask LSA directly whether a given "user name form + password" would be accepted for
  interactive logon / unlock -- the same decision the Credential Provider gets on the
  lock screen, without locking the screen, touching the device or the service.

.DESCRIPTION
  For the current user (or -Account) it tries each candidate name form:
    1. <COMPUTER>\<sam name>            what the client sends today for local / Microsoft accounts
    2. MicrosoftAccount\<email>         only when the account is linked to a Microsoft account
    3. AzureAD\<upn>                    only when the session is an Entra ID account
  and reports the Win32 error for LOGON32_LOGON_INTERACTIVE (2) and LOGON32_LOGON_UNLOCK (7).

  The password is read with a masked prompt, never echoed, logged or put on a command line.
  Run it from a normal (non-elevated) PowerShell window:
      powershell -ExecutionPolicy Bypass -File .\tools\test-logon-name.ps1

  NOTE: every failed attempt counts toward the account lockout threshold (Windows 11
  default: 10). One run makes at most 2 attempts per name form.

.PARAMETER Account
  SAM name of another local account to probe (default: the current user).

.PARAMETER Name
  Extra fully qualified name(s) to try, e.g. 'MicrosoftAccount\someone@outlook.com'.

.PARAMETER SelfTest
  No password prompt: probes a non-existent account to check the script itself works
  (expects 1326 everywhere, does not touch any real account's lockout counter).
#>
param(
    [string]$Account = $env:USERNAME,
    [string[]]$Name = @(),
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ImkLogonProbe
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct USER_INFO_24
    {
        [MarshalAs(UnmanagedType.Bool)] public bool internet_identity;
        public int flags;
        public string internet_provider_name;
        public string internet_principal_name;
        public IntPtr user_sid;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    static extern int NetUserGetInfo(string server, string user, int level, out IntPtr buf);
    [DllImport("netapi32.dll")]
    static extern int NetApiBufferFree(IntPtr buf);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool LogonUserW(string user, string domain, IntPtr password, int type, int provider, out IntPtr token);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);
    [DllImport("secur32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool GetUserNameExW(int format, System.Text.StringBuilder buf, ref uint size);

    // Microsoft-account e-mail linked to a local SAM account, or null.
    public static string MsaPrincipal(string sam)
    {
        IntPtr p;
        if (NetUserGetInfo(null, sam, 24, out p) != 0) return null;
        try
        {
            var i = (USER_INFO_24)Marshal.PtrToStructure(p, typeof(USER_INFO_24));
            return i.internet_identity && !string.IsNullOrEmpty(i.internet_principal_name)
                ? i.internet_principal_name : null;
        }
        finally { NetApiBufferFree(p); }
    }

    public static string Upn()
    {
        var sb = new System.Text.StringBuilder(512);
        uint n = (uint)sb.Capacity;
        return GetUserNameExW(8, sb, ref n) && sb.ToString().Contains("@") ? sb.ToString() : null;
    }

    // 0 = accepted, otherwise the Win32 error.
    public static int Try(string domain, string user, IntPtr password, int type)
    {
        IntPtr token;
        if (LogonUserW(user, domain, password, type, 0, out token)) { CloseHandle(token); return 0; }
        return Marshal.GetLastWin32Error();
    }
}
'@

function Describe([int]$rc) {
    switch ($rc) {
        0    { 'ACCEPTED' }
        1326 { 'REJECTED 1326 (unknown user name or bad password)' }
        1327 { 'REJECTED 1327 (account restriction, e.g. blank password / policy)' }
        1385 { 'REJECTED 1385 (logon type not granted)' }
        1909 { 'REJECTED 1909 (account locked out)' }
        1311 { 'REJECTED 1311 (no logon servers available)' }
        default { "REJECTED $rc ($([ComponentModel.Win32Exception]::new($rc).Message))" }
    }
}

$candidates = New-Object System.Collections.Generic.List[string]
if ($SelfTest) {
    $candidates.Add("$env:COMPUTERNAME\immurok-probe-nonexistent")
    $candidates.Add('MicrosoftAccount\immurok-probe-nonexistent@example.invalid')
} else {
    $candidates.Add("$env:COMPUTERNAME\$Account")
    $msa = [ImkLogonProbe]::MsaPrincipal($Account)
    if ($msa) { $candidates.Add("MicrosoftAccount\$msa") }
    if ($Account -eq $env:USERNAME -and $env:USERDOMAIN -eq 'AzureAD') {
        $upn = [ImkLogonProbe]::Upn()
        if ($upn) { $candidates.Add("AzureAD\$upn") }
    }
    foreach ($n in $Name) { if ($n -and -not $candidates.Contains($n)) { $candidates.Add($n) } }

    Write-Host "Account          : $Account"
    Write-Host "Microsoft account: $(if ($msa) { 'yes' } else { 'no (local account)' })"
    $pl = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device' -ErrorAction SilentlyContinue).DevicePasswordLessBuildVersion
    Write-Host "Hello-only sign-in for Microsoft accounts: $(if ($pl -eq 2) { 'ON' } else { 'off' })"
    Write-Host ''
}

$pw = [IntPtr]::Zero
try {
    if ($SelfTest) {
        $pw = [Runtime.InteropServices.Marshal]::StringToHGlobalUni([Guid]::NewGuid().ToString())
    } else {
        # Drop keystrokes already sitting in the console buffer (e.g. a pasted trailing Enter),
        # otherwise the masked prompt returns at once with an empty value.
        try { $Host.UI.RawUI.FlushInputBuffer() } catch { }
        $sec = $null
        for ($try = 0; $try -lt 3; $try++) {
            $sec = Read-Host -AsSecureString "Password to test for '$Account'"
            if ($sec.Length -gt 0) { break }
            Write-Host '  (empty input, type the password and press Enter)'
        }
        if ($sec.Length -eq 0) { throw 'Empty password, nothing to test.' }
        $pw = [Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($sec)
    }

    foreach ($c in $candidates) {
        $i = $c.IndexOf('\')
        $domain = $c.Substring(0, $i); $user = $c.Substring($i + 1)
        Write-Host $c
        Write-Host ("    interactive (2): " + (Describe ([ImkLogonProbe]::Try($domain, $user, $pw, 2))))
        Write-Host ("    unlock      (7): " + (Describe ([ImkLogonProbe]::Try($domain, $user, $pw, 7))))
    }
}
finally {
    if ($pw -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($pw) }
}
