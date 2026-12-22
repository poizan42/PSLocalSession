<#
.SYNOPSIS
    Exercises New-LocalPSSession with a Windows virtual account.

.DESCRIPTION
    Run this from an elevated PowerShell window (or as LocalSystem). Defaults to the IIS
    application pool identity IIS APPPOOL\DefaultAppPool; pass another existing virtual
    account with -Identity. The account is launched through the module's temporary SYSTEM
    worker using LogonUserExW (LOGON32_PROVIDER_VIRTUAL).

    The script verifies the target identity, SID, PID, TEMP writability, and profile paths,
    then removes the session and waits for the target process to exit. Use -PowerShellPath
    to test a Windows PowerShell 5.1 target from a 7.1+ caller, or a 7.1+ target from 5.1.

.PARAMETER Identity
    Virtual account name, such as IIS APPPOOL\DefaultAppPool. Must exist.

.PARAMETER PowerShellPath
    Target executable. Defaults to the current PowerShell installation.

.PARAMETER RunLevel
    Task run level to request: Highest (default) or Limited.

.PARAMETER LoadProfile
    Load the target profile. By default the script passes -NoProfile for a deterministic
    startup.

.NOTES
    A newly created or never-run IIS application pool has no service or batch logon right
    until IIS starts it or you grant SeServiceLogonRight/SeBatchLogonRight. A launch then
    fails with 1385 and reports the missing rights. Use an existing pool such as
    DefaultAppPool, or grant the right before testing.
#>
[CmdletBinding()]
param(
    [string]$Identity = 'IIS APPPOOL\DefaultAppPool',
    [string]$PowerShellPath,
    [ValidateSet('Highest', 'Limited')]
    [string]$RunLevel = 'Highest',
    [switch]$LoadProfile
)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot '..\PSLocalSession.psd1') -Force

$caller = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$elevated = if ($caller.User.Value -eq 'S-1-5-18') {
    $true
}
else {
    [System.Security.Principal.WindowsPrincipal]::new($caller).IsInRole(
        [System.Security.Principal.WindowsBuiltInRole]::Administrator)
}
if (-not $elevated) {
    throw 'Run this script from an elevated PowerShell window or as LocalSystem.'
}
if ($Identity -match '^S-1-') {
    throw 'Pass the virtual account name (for example IIS APPPOOL\DefaultAppPool), not a raw SID.'
}

$sid = $null
try {
    $sid = ([System.Security.Principal.NTAccount]::new($Identity)).Translate(
        [System.Security.Principal.SecurityIdentifier])
}
catch {
    throw "Cannot resolve virtual account '$Identity': $($_.Exception.Message)"
}
$canonical = $sid.Translate([System.Security.Principal.NTAccount]).Value

Write-Host "Caller:   $($caller.Name)"
Write-Host "Elevated: $elevated"
Write-Host "Target:   $canonical ($($sid.Value))"
Write-Host ''

$session = $null
$targetPid = 0
try {
    $sessionParameters = @{
        Identity             = $Identity
        StartupTimeoutSeconds = 60
        RunLevel             = $RunLevel
        NoProfile            = -not $LoadProfile
    }
    if ($PowerShellPath) {
        $sessionParameters['PowerShellPath'] = $PowerShellPath
    }
    $session = New-LocalPSSession @sessionParameters -Verbose
    $targetPid = [int]$session.LocalPSSessionProcessId

    $info = Invoke-Command -Session $session -ScriptBlock {
        $current = [System.Security.Principal.WindowsIdentity]::GetCurrent()
        $tempDirectory = [System.IO.Path]::GetTempPath()
        $probe = Join-Path $tempDirectory (
            'PSLocalSession-probe-{0}.txt' -f [guid]::NewGuid().ToString('N'))
        try {
            'probe' | Set-Content -LiteralPath $probe -ErrorAction Stop
            $tempWritable = (Get-Content -LiteralPath $probe -Raw).Trim() -eq 'probe'
        }
        finally {
            Remove-Item -LiteralPath $probe -Force -ErrorAction SilentlyContinue
        }

        [pscustomobject]@{
            UserName     = $current.Name
            Sid          = $current.User.Value
            ProcessId    = $PID
            Edition      = $PSVersionTable.PSEdition
            PowerShell   = $PSVersionTable.PSVersion.ToString()
            Temp         = $tempDirectory
            TempWritable = $tempWritable
            UserProfile  = $env:USERPROFILE
            LocalAppData = [Environment]::GetFolderPath('LocalApplicationData')
        }
    }

    [pscustomobject]@{
        Identity       = $Identity
        CanonicalName  = $info.UserName
        Sid            = $info.Sid
        ExpectedSid    = $sid.Value
        LaunchMethod   = $session.LocalPSSessionLaunchMethod
        RunLevel       = $session.LocalPSSessionRunLevel
        ConnectionMode = $session.LocalPSSessionConnectionMode
        TargetPid      = $targetPid
        Edition        = $info.Edition
        PowerShell     = $info.PowerShell
        Temp           = $info.Temp
        TempWritable   = $info.TempWritable
        UserProfile    = $info.UserProfile
        LocalAppData   = $info.LocalAppData
    } | Format-List

    if ($info.UserName -ne $canonical) {
        throw "Target reported '$($info.UserName)', expected '$canonical'."
    }
    if ($info.Sid -ne $sid.Value) {
        throw "Expected SID $($sid.Value), got $($info.Sid)."
    }
    if ($info.ProcessId -ne $targetPid) {
        throw "PID mismatch: session says $targetPid, target says $($info.ProcessId)."
    }
    if ($session.LocalPSSessionLaunchMethod -ne 'VirtualLogon') {
        throw "Expected VirtualLogon launch, got '$($session.LocalPSSessionLaunchMethod)'."
    }
    if ($RunLevel -eq 'Limited' -and $session.LocalPSSessionRunLevel -ne 'Limited') {
        throw "Requested Limited, got '$($session.LocalPSSessionRunLevel)'."
    }
    if (-not $info.TempWritable) {
        throw "The target could not write to its TEMP directory '$($info.Temp)'."
    }
    if ($info.LocalAppData -match '\\systemprofile\\' -or
        $info.UserProfile -match '\\systemprofile$') {
        throw "The target profile resolved to the SYSTEM profile: '$($info.UserProfile)'."
    }

    Write-Host ''
    Write-Host 'Virtual account session works.' -ForegroundColor Green
}
finally {
    if ($session) {
        Remove-PSSession -Session $session -ErrorAction SilentlyContinue
    }
    if ($targetPid) {
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while ((Get-Process -Id $targetPid -ErrorAction SilentlyContinue) -and
               [DateTime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 200
        }
        if (Get-Process -Id $targetPid -ErrorAction SilentlyContinue) {
            Write-Warning "Target process $targetPid did not exit; stopping it."
            Stop-Process -Id $targetPid -Force -ErrorAction SilentlyContinue
        }
    }
}
