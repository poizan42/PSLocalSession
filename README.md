# PSLocalSession

`New-LocalPSSession` is a "su" for PowerShell: it starts `pwsh.exe` or `powershell.exe`
as another local account, built-in service account, or Windows virtual account, connects
a runspace to it over a local named pipe, and returns a normal `PSSession`.

```powershell
$cred = Get-Credential 'CONTOSO\alice'
$session = New-LocalPSSession -Credential $cred -Name Alice

Invoke-Command -Session $session -ScriptBlock { whoami; $PSVersionTable.PSVersion }
Enter-PSSession -Session $session
Remove-PSSession -Session $session
```

Built-in passwordless service accounts and Windows virtual accounts use `-Identity` from
an elevated PowerShell:

```powershell
$system = New-LocalPSSession -Identity 'NT AUTHORITY\SYSTEM' -NoProfile
Invoke-Command -Session $system -ScriptBlock { whoami }
Remove-PSSession -Session $system

$pool = New-LocalPSSession -Identity 'IIS APPPOOL\DefaultAppPool' -NoProfile
Invoke-Command -Session $pool -ScriptBlock { whoami; $env:USERPROFILE }
Remove-PSSession -Session $pool
```

The returned object is a real `PSSession` (`Transport = NamedPipe` on 7.1+; 5.1 has no
`Transport` property). It appears in `Get-PSSession`, works with `Invoke-Command`,
`Enter-PSSession`, `Copy-Item -ToSession`, and the other session cmdlets, and is removed
with `Remove-PSSession`.

## Requirements

- Windows.
- Windows PowerShell 5.1 or PowerShell 7.1+, both in the calling session and at the
  target executable. PowerShell 7.0/6.2 are not supported.
- For `-Credential`, a target account with a password. The user name can be
  `DOMAIN\user`, `MACHINE\user`, a UPN, or `.\user` to force a local account.
- For `-Identity`, a passwordless account:
  - a built-in service account: `NT AUTHORITY\SYSTEM`, `NT AUTHORITY\LOCAL SERVICE`, or
    `NT AUTHORITY\NETWORK SERVICE`; or
  - a Windows virtual account in the VIRTUAL-provider SID band (base RID 81..111 except
    87), such as `IIS APPPOOL\<pool>`, `NT VIRTUAL MACHINE\*`, `Window Manager\*`, or
    `Font Driver Host\*`. Pass virtual accounts by name; `LogonUserExW` takes the split
    `DOMAIN\name` form, not a raw SID.

  `-Identity` always requires an elevated caller (or `LocalSystem`). gMSAs, `NT SERVICE\*`,
  and `NT TASK\*` are not supported.
- The target must be able to read and execute the chosen `pwsh.exe`/`powershell.exe`. For
  a virtual account, the SYSTEM launcher also runs that executable.
- For a different target account, the target must be able to read the module's
  `PSLocalSession.Bootstrap.ps1` and pipe-server `.cs` files. A module under the caller's
  profile is staged immediately; for other paths the module checks the target's effective
  read/traverse rights with `GetEffectiveRightsFromAclW`. If needed, it copies those static
  files to `%ProgramData%\PSLocalSession-<guid>\` with a caller/target-only DACL. For a
  virtual launch it also checks `LocalSystem`'s read/traverse rights to the launcher script
  and `VirtualLaunch.cs`; if either check fails, the staged copy includes those files and
  grants `LocalSystem` read/execute access.
- Logon rights depend on the launch path:
  - **Built-in `-Identity`** starts the target through a temporary scheduled task with a
    *service-account* logon (`ServiceAccount`). No password is stored. The caller must be
    elevated or `LocalSystem`.
  - **Virtual `-Identity`** runs a temporary SYSTEM task that logs the virtual account on
    with `LogonUserExW` (`LOGON32_PROVIDER_VIRTUAL`). It requests a *service* logon and
    falls back to a *batch* logon if the service right is denied (1385). The account needs
    **Log on as a service** or **Log on as a batch job**. A newly created or never-run IIS
    application pool may not have either right until IIS starts it or you grant one.
  - **Elevated caller with `-Credential`** starts the target through a temporary scheduled
    task, which is a *batch* logon. The account needs **Log on as a batch job**.
  - **Non-elevated caller with `-Credential`** uses `CreateProcessWithLogonW`, which is an
    *interactive* logon. The account needs **Log on locally**, and the Secondary Logon
    service must be enabled.

`-CurrentUser` is a diagnostic/testing mode that starts a session as the caller without
using a password or a second account.

## Parameters

| Parameter | Meaning |
|---|---|
| `-Credential` | Account with a password to run the target session as. |
| `-Identity` | Passwordless account: built-in `NT AUTHORITY\SYSTEM`, `NT AUTHORITY\LOCAL SERVICE`, or `NT AUTHORITY\NETWORK SERVICE`; or a Windows virtual account by name, such as `IIS APPPOOL\<pool>`. Requires an elevated caller or `LocalSystem`. |
| `-CurrentUser` | Run as the current user instead of a supplied credential. |
| `-Name` | Friendly name for the returned `PSSession`. |
| `-NoProfile` | Start the target with `-NoProfile`. |
| `-PowerShellPath` | Target executable. Defaults to `$PSHOME\pwsh.exe` on 7.1+, or `$PSHOME\powershell.exe` on 5.1. |
| `-RunLevel` | `Highest` (default) or `Limited` for the temporary scheduled task. Applies to `-Identity` and to `-Credential` when the caller is elevated. |
| `-StartupTimeoutSeconds` | How long to wait for the target to become ready (default 30). |

The returned session also carries diagnostic note properties:

- `LocalPSSessionProcessId`
- `LocalPSSessionUserName`
- `LocalPSSessionConnectionMode` (`Custom` or `Default`)
- `LocalPSSessionPipeName` (the custom pipe name, or `<default IPC pipe>`)
- `LocalPSSessionRunLevel` (`Highest`, `Limited`, or `Inherited`)
- `LocalPSSessionLaunchMethod` (`CurrentUser`, `CreateProcessWithLogon`, `ScheduledTask`, or `VirtualLogon`)

## How it works

1. The caller creates a short-lived control pipe with an explicit DACL for the caller and
   target. A virtual-account launch also includes `LocalSystem`, because the SYSTEM
   launcher uses this pipe to report a failure before the target exists. In 7.1+
   custom-pipe mode the caller also chooses a random session-pipe name.
2. If the target is another user, the caller stages a copy when the module is under its
   profile; otherwise it checks whether the target SID can read and traverse the module's
   bootstrap files. If needed, it copies the static scripts and C# helpers to a unique
   directory under `%ProgramData%`. For a virtual launch it checks both the virtual target
   (bootstrap and pipe helpers) and `LocalSystem` (launcher and `VirtualLaunch.cs`); if
   either check fails, the staged copy is readable by the caller, target, and
   `LocalSystem`.
3. A target `pwsh.exe` (7.1+) or `powershell.exe` (5.1) is started:
   - directly for `-CurrentUser`;
   - through a temporary scheduled task with a service-account principal for built-in
     `-Identity` (no stored password), or with a batch logon for an elevated caller with
     `-Credential`, using `Highest` by default and falling back to `Limited` if the caller
     cannot create a highest-privilege task;
   - through `CreateProcessWithLogonW` for a non-elevated caller (interactive logon);
   - for a virtual `-Identity`, a temporary SYSTEM task runs the static
     `PSLocalSession.VirtualLauncher.ps1` (and `PSLocalSession.VirtualLaunch.cs`). The
     launcher logs the virtual account on with `LogonUserExW` using the split
     `DOMAIN\name` form and `LOGON32_PROVIDER_VIRTUAL` (service logon, falling back to
     batch if 1385), loads the account profile with `LoadUserProfileW`, builds its
     environment block, starts the target with `CreateProcessAsUserW`, and waits for it.
     It keeps the profile loaded while the target runs. The launcher task is registered
     with `Highest` by default and the same `Limited` fallback.

   The command line contains `-File <bootstrap.ps1>` or `-File <VirtualLauncher.ps1>` and
   the per-session arguments, never the script body.
4. The target runs the static bootstrap:
   - it selects the 5.1 or 7.1+ `.cs` pipe helper at runtime;
   - 7.1+ with a 7.1+ caller creates a custom session pipe with the explicit DACL and
     starts the internal PSRP server;
   - 5.1, or any session involving a 5.1 caller, replaces the target's default IPC
     server with an ACL-adjusted clone using the same default AppDomain pipe name.
5. The target writes `OK <pid> Custom` or `OK <pid> Default` (or `ERROR <message>`) to
   the control pipe.
6. The caller opens the session pipe with `NamedPipeConnectionInfo`: the string constructor
   for `Custom`, the process-id constructor for `Default`. It creates the remote runspace
   with the caller host and a default type table, then wraps it in a `PSSession` using the
   public `PSSession.Create` on 7.3+, or the internal-constructor fallback on 5.1/7.1/7.2.
7. The temporary staging copy is removed after the target reports readiness. When the
   `PSSession` is removed, or the calling PowerShell process exits, the pipe disconnects
   and the target process exits by itself; for a virtual account the SYSTEM launcher then
   sees the target exit, unloads the profile, and exits. If startup fails after the
   virtual target was created, stopping the launcher closes its kill-on-close job and
   terminates the target.

### Token elevation

- `-CurrentUser` inherits the caller's token exactly: an elevated caller gives an elevated
  target, and a non-elevated caller gives a limited target.
- `-Identity` requires an elevated caller or `LocalSystem`; a non-elevated caller is
  rejected before any pipe or process is started.
  - Built-in service accounts use a temporary task with a `ServiceAccount` principal. The
    built-in account's own service token is used, and no password is stored.
  - Virtual accounts use a temporary SYSTEM task as a launcher. Only SYSTEM holds
    `SeTcbPrivilege`, which `LogonUserExW` with `LOGON32_PROVIDER_VIRTUAL` requires. The
    target process runs with the token returned by that logon (not the caller's or
    SYSTEM's token). The task uses `Highest` by default with the same `Limited` fallback.
- `-Credential` with an elevated caller or `LocalSystem` uses the scheduled-task path. The
  task is registered with `Highest` by default; if the caller is not allowed to create a
  highest-privilege task, it falls back to `Limited`. Use `-RunLevel Limited` to request
  limited explicitly.
- `-Credential` from a non-elevated caller uses an interactive logon. Whether that token
  is filtered depends on the target account and UAC policy. Ordinary local administrator
  accounts are commonly filtered; domain administrator and built-in `Administrator`
  accounts can receive a full token on the same path. There is no UAC prompt in a
  non-interactive session.

### Why not `pwsh -CustomPipeName`?

`-CustomPipeName` would work for an elevated caller (or a session as the current user),
because PowerShell's pipe DACL includes the target user and `BUILTIN\Administrators`.
For a non-elevated caller that started the target as *another* user, the caller is in
neither group.

The server handle itself lacks `WRITE_DAC`. `ReOpenFile` can return a second handle with
`WRITE_DAC` to the same pipe instance while it is idle, but `ConsoleHost` begins waiting
in `ConnectNamedPipe` during startup; by the time the bootstrap runs, `ReOpenFile` fails
with `ERROR_PIPE_BUSY` (231). Opening `\\.\pipe\name` instead creates a client connection
and consumes the single server instance. This module therefore creates the pipe itself
with the right DACL, then starts the same internal PSRP server that `-CustomPipeName`
uses. Calling `RemoteSessionNamedPipeServer.CreateCustomNamedPipeServer()` directly is
equivalent to `-CustomPipeName` - it uses the same default DACL and starts listening
before returning - so it has the same limitation.

Windows PowerShell 5.1 has no `-CustomPipeName` and no custom-pipe-name
`NamedPipeConnectionInfo` constructor. A custom AppDomain/pipe name also did not complete
the 5.1 PSRP handshake, so the 5.1 path instead clones the default IPC server with the
caller/target DACL and connects through the process-id constructor. The module supports
Windows PowerShell 5.1 and PowerShell 7.1+.

## Security notes

- The control and session pipes are local-only. The session pipe's DACL contains only
  the target account and the caller. For a virtual-account launch, the short-lived
  control pipe also contains `LocalSystem` so the SYSTEM launcher can report a logon or
  process-creation failure before the target exists. In the 5.1/default mode the target's
  default IPC server is replaced with an ACL-adjusted clone; the original inherited
  server is disposed. No network listener is created.
- The bootstrap, virtual launcher, and plain C# files are static files shipped with the
  module, executed by path. When a target-readable copy is needed, the staging directory
  has a caller/target DACL (plus `LocalSystem` read/execute for a virtual launch) and is
  removed after the target starts. Other users cannot read or modify it.
- The non-elevated path never puts the password on a command line; `ProcessStartInfo`
  carries it as a `SecureString`.
- `-Identity` stores no password. Built-in accounts use a `ServiceAccount` task
  principal; virtual accounts use a SYSTEM launcher that logs the account on with
  `LogonUserExW` and stores no secret. The task definition is unregistered as soon as the
  target reports readiness (for a virtual launch, after the PSSession pipe is open).
- The `-Credential` scheduled-task path must give Task Scheduler a plaintext password for
  the duration of task registration. The task is unregistered as soon as the target
  process reports readiness, and stale `session-*` tasks older than ten minutes are swept
  before the next scheduled-task launch. If the caller is killed at exactly the wrong
  moment, a task can remain and hold the stored credential; the warning/cleanup path
  reports its name.
- The target process is launched with `-NonInteractive`. Target profiles still load unless
  `-NoProfile` is used, but profile prompts fail rather than consume startup input.

## Limitations

- Windows only; Windows PowerShell 5.1 or PowerShell 7.1+. PowerShell 7.0/6.2 are not
  supported; see `docs/compatibility.md`.
- Built-in `SYSTEM`, `LOCAL SERVICE`, and `NETWORK SERVICE`, and Windows virtual accounts
  such as `IIS APPPOOL\<pool>`, are supported through `-Identity`. gMSAs and `NT SERVICE\*`
  are not supported yet. `NT TASK\*` is not a user account identity; it is a task-scoped
  group SID added to the owning task's process token and is rejected by `-Identity`.
- Virtual accounts must be given by name (`IIS APPPOOL\<pool>`). A raw virtual SID is
  classified as virtual but rejected before launch because the VIRTUAL logon provider
  takes the split `DOMAIN\name` form.
- A virtual account needs `SeServiceLogonRight` or `SeBatchLogonRight`. A newly created or
  never-run IIS application pool may not have either until IIS starts it or you grant one.
  The SYSTEM launcher loads (creating when absent) and unloads the account's profile; the
  target must also be able to read and execute the chosen PowerShell executable, as must
  the SYSTEM launcher.
- `-Identity` requires an elevated caller or `LocalSystem`; there is no non-elevated
  fallback for a passwordless account.
- A non-elevated, non-interactive caller cannot silently obtain a full administrator token
  for an ordinary local administrator account. Run the caller elevated/`LocalSystem`, use
  the UAC credential prompt where available, or pre-provision a privileged task/service.
- `-RunLevel Highest` only has an effect when the caller uses the scheduled-task path
  (`-Identity`, or `-Credential` from an elevated caller). The non-elevated interactive
  path inherits the target's logon token.
- No reconnect after the pipe to the target process breaks or the target exits; create a
  new session instead. `Disconnect-PSSession` is not supported for the `NamedPipe`
  transport.
- The target process must allow `Add-Type`; the bootstrap compiles a small C# helper
  in-process. Constrained Language Mode, AppLocker/WDAC, and execution policy can block
  that. `-ExecutionPolicy Bypass` is passed, but Group Policy `AllSigned`/`Restricted`
  can still win over it.
- The named-pipe server uses PowerShell's internal remoting types, so a future PowerShell
  version that changes them needs a module update.
- Loading the target profile can run arbitrary code as the target, exactly like starting a
  shell as that user. Use `-NoProfile` for a deterministic environment.

## Development and testing

```powershell
Import-Module Pester -MinimumVersion 6.0
Invoke-Pester ./tests -Output Detailed
```

The suite covers:

- the public surface and command-line quoting;
- current-user sessions end to end (real process, real pipe, real PSSession);
- a Windows PowerShell 5.1 target through the default IPC pipe clone;
- concurrent sessions and process cleanup;
- passwordless identity resolution, including the virtual-account SID band, built-in and
  virtual service-account task principals, and launcher arguments;
- the scheduled-task plumbing, including static bootstrap-file delivery;
- end-to-end sessions for `SYSTEM`, `LOCAL SERVICE`, and `NETWORK SERVICE`, and for
  `IIS APPPOOL\DefaultAppPool`, when the test host is elevated (the virtual test also
  requires that IIS app pool to exist);
- basic error cases.

The scheduled-task test needs an interactive logged-on session and permission to
register a task for the current user. The elevated tests are tagged `ServiceAccount` and
`VirtualAccount` and skip themselves when the host is not elevated. On a headless agent,
exclude `ScheduledTask`, `ServiceAccount`, and `VirtualAccount`. The suite requires Pester
6 installed for the host; the inbox Windows PowerShell Pester 3.4 is not enough. Use the
manual 5.1 script below when testing from Windows PowerShell 5.1 without Pester 6.

The automated suite does not cover a *different* account's password on either the 5.1 or
7.1+ path. Run the appropriate manual scripts in both elevated and non-elevated PowerShell
windows:

```powershell
./tools/Test-PowerShell51.ps1
./tools/Test-LocalPSSessionAnotherUser.ps1
# Run from an elevated PowerShell; tests all three built-in accounts.
./tools/Test-BuiltInServiceAccounts.ps1
# Run from an elevated PowerShell; virtual account (default IIS APPPOOL\DefaultAppPool).
./tools/Test-VirtualAccountSession.ps1
```

### Verification notes

- On 2026-11-09 the full suite passed on Windows build 26300 with PowerShell 7.6.9.
- Target processes 7.1.7, 7.2.24, 7.3.12, 7.4.22, 7.5.9, and 7.6.9 were exercised with
  `-CurrentUser` from a 7.6.9 caller. Caller/target combinations across 7.1.7, 7.2.24, and
  7.6.9 also worked, including the 7.1/7.2 `PSSession` fallback.
- Windows PowerShell 5.1 target and caller combinations (5.1->5.1, 5.1->7.1/7.2/7.6,
  7.1/7.2/7.6->5.1) were exercised. The 5.1 scheduled-task path was exercised with both a
  5.1 and a 7.6 target. A cross-user matrix (5.1 caller->5.1 target, 7.6 caller->5.1
  target, and 7.6 caller->7.6 target) passed against a temporary local account. Because
  that module was under a user profile, the effective-rights check selected the staged
  copy; the staging directory was removed after each session.
- The non-elevated `CreateProcessWithLogonW` path was exercised end to end against a
  temporary local account: the target ran with the correct SID, loaded its own profile,
  could write to its own TEMP directory, and exited when the PSSession was removed. The
  temporary account and its profile were deleted afterwards.
- From an elevated caller, the default `-RunLevel Highest` scheduled-task path was
  exercised against a temporary administrator account. The target reported High integrity
  and `IsInRole(Administrator) = true`; the task and staging copy were removed.
- Interactive `Enter-PSSession` was exercised in a real console with `-NoProfile` on both
  sides. Commands such as `whoami` and `Get-Location` produced output after the remote
  runspace was created with a type table (without it, commands ran but output was dropped).
- The scheduled-task path was exercised with an interactive-token task (registration,
  static bootstrap-file delivery, unregister-while-running, and disconnect cleanup). The
  stored-password / batch-logon variant shares that plumbing; the password-registration
  error path was also exercised.
- Built-in `SYSTEM`, `LOCAL SERVICE`, and `NETWORK SERVICE` sessions were exercised end to
  end from an elevated 7.6.9 caller against 7.6.9 and Windows PowerShell 5.1 targets, from
  a Windows PowerShell 5.1 caller against 5.1 and 7.6.9 targets, and from a `LocalSystem`
  caller against a 7.6.9 target. Every target reported its expected SID, `ScheduledTask`
  launch with the `Highest` run level, a writable TEMP, and exited when the session was
  removed. The 7.1+ caller/target and `LocalSystem` pairs used `Custom`; any pair involving
  a 5.1 caller or target used `Default`. An explicit `-RunLevel Limited` session as SYSTEM
  also reported `Limited`.
- On 2026-12-22, virtual-account sessions were exercised end to end with
  `IIS APPPOOL\DefaultAppPool` from an elevated 7.6.11 caller against 7.6.11 and Windows
  PowerShell 5.1 targets, from a Windows PowerShell 5.1 caller against 5.1 and 7.6.11
  targets, and from a `LocalSystem` caller against a 7.6.11 target. The target reported
  the DefaultAppPool SID, `VirtualLogon` launch, a writable TEMP under its own profile,
  and exited when the session was removed. The 7.1+ `DefaultAppPool` test used `Custom`;
  any pair involving 5.1 used `Default`. An explicit `-RunLevel Limited` 7.6.11->5.1
  session reported `Limited`.
- The elevated full Pester suite passed 38 tests with 0 failures and 2 deliberate skips
  (the non-elevated-only rejection tests). The non-elevated full suite passed 36 tests
  with the four elevated-only end-to-end built-in/virtual tests skipped.
- An attempt against a freshly created, never-run scratch application pool failed with
  the expected 1385 error because IIS had not yet granted that identity a service or
  batch logon right; the launcher's message names the missing rights. The scratch pool
  and profile were removed afterwards.

## Layout

```text
LICENSE                             MIT license
PSLocalSession.psd1                 module manifest
PSLocalSession.psm1                 module implementation
PSLocalSession.Bootstrap.ps1        target-side bootstrap
PSLocalSession.VirtualLauncher.ps1  SYSTEM worker for virtual-account launches
PSLocalSession.VirtualLaunch.cs     virtual-account logon/profile/process helper
PSLocalSession.PipeServer.Core.cs   7.1+ pipe helper
PSLocalSession.PipeServer.Desktop.cs 5.1 pipe helper
PSLocalSession.AccessCheck.cs       caller-side effective-rights check
tests/PSLocalSession.Tests.ps1      Pester 6 suite
tools/Test-PowerShell51.ps1         manual 5.1 caller/target check
tools/Test-LocalPSSessionAnotherUser.ps1
tools/Test-BuiltInServiceAccounts.ps1  manual elevated built-in account check
tools/Test-VirtualAccountSession.ps1   manual elevated virtual account check
```

## Author and license

Kasper Fabæch Brandt

Copyright (c) 2026 Kasper Fabæch Brandt

Released under the [MIT License](LICENSE).
