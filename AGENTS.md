# AGENTS.md

## What this is

Windows-only PowerShell module with one public cmdlet, `New-LocalPSSession`, implemented in
`PSLocalSession.psm1`. There is no build, lint, typecheck, or codegen step.

Read `README.md` for behavior and `docs/compatibility.md` before changing version checks,
pipe ACLs, the target bootstrap, or the virtual launcher. `docs/nt-task-rid87.md` records
why `NT TASK\*` is not a user account.

## Commands

```powershell
# Full suite (requires Pester 6 for the host; inbox Pester 3.4 is not enough)
pwsh -NoProfile -Command "Import-Module Pester -MinimumVersion 6.0; Invoke-Pester ./tests -Output Detailed"

# One test / one area
pwsh -NoProfile -Command "Import-Module Pester -MinimumVersion 6.0; Invoke-Pester ./tests -FullNameFilter '*stops the target process*' -Output Detailed"

# Headless agent: skip the task-scheduler and elevated passwordless-account tests
pwsh -NoProfile -Command "Import-Module Pester -MinimumVersion 6.0; Invoke-Pester ./tests -ExcludeTagFilter ScheduledTask,ServiceAccount,VirtualAccount -Output Detailed"

# Manual Windows PowerShell 5.1 caller/target check
powershell.exe -NoProfile -File ./tools/Test-PowerShell51.ps1

# Manual second-account test; run once elevated and once non-elevated,
# and once from Windows PowerShell 5.1 when touching the 5.1 path
pwsh -NoProfile -File ./tools/Test-LocalPSSessionAnotherUser.ps1

# Manual built-in service-account test; run elevated (or as LocalSystem)
pwsh -NoProfile -File ./tools/Test-BuiltInServiceAccounts.ps1

# Manual virtual-account test; run elevated, default IIS APPPOOL\DefaultAppPool
pwsh -NoProfile -File ./tools/Test-VirtualAccountSession.ps1
```

The suite spawns real `pwsh`/`powershell.exe` processes and real named pipes; there are no
mocks for the launch path. Use `-NoProfile` in tests and smoke runs; a target profile can
hang startup. Avoid parallel suite runs.

`-CurrentUser` is for local iteration and does not exercise cross-user ACL or logon paths.
The scheduled-task test registers a task under the current user and needs an interactive
logged-on session.

## Architecture invariants

- Two pipes per session: a short-lived control pipe carrying
  `OK <pid> Custom|Default` / `ERROR <message>`, and the PSRP session pipe. The caller then
  opens `NamedPipeConnectionInfo`, creates a runspace with the caller's `$Host` and a
  default `TypeTable`, and wraps it in a `PSSession`.
  - `Custom`: 7.1+ caller and 7.1+ target. The target creates the session pipe with the
    explicit DACL before listening, swaps the stream into `RemoteSessionNamedPipeServer`,
    and starts `NamedPipeProcessMediator.Run`; the caller uses
    `NamedPipeConnectionInfo(string)`.
  - `Default`: any 5.1 caller or target. The target disables/disposes the default
    `IPCNamedPipeServer`, recreates the same default AppDomain pipe name with the explicit
    DACL, and the caller uses `NamedPipeConnectionInfo(targetProcessId)`. Do not substitute
    a custom name for 5.1; only the default name completes the PSRP handshake.
- Do not use `pwsh -CustomPipeName`, `CreateCustomNamedPipeServer`, or
  `ReOpenFile`-then-`SetSecurityInfo`. A listening handle has already started
  `ConnectNamedPipe` (`ERROR_PIPE_BUSY` / 231) and opening `\\.\pipe\name` consumes the
  single server instance. The helper exists to place the DACL before listening.
- The bootstrap and virtual launcher are static files shipped with the module. Every launch
  path uses `-ExecutionPolicy Bypass -File <script.ps1>` plus per-session parameters; never
  regenerate, substitute, base64-encode, or inline the script body. `CreateProcessWithLogonW`
  limits the command line to 1024 characters and long task actions fail with `0x800700CE`.
- On 7.3+, pass `$PSCmdlet` to `PSSession.Create` so the session appears in
  `Get-PSSession`. On 5.1/7.1/7.2 use the internal `PSSession(RemoteRunspace)` constructor
  plus `RunspaceRepository.Add`; do not mix branches. Without a type table,
  `Enter-PSSession` executes commands but silently drops output.
- Pipe DACLs contain only the target account and caller. The short-lived virtual-launch
  control pipe additionally contains `LocalSystem` so the SYSTEM launcher can report a
  logon/process-creation failure before the target exists; session pipes do not. Do not
  broaden any pipe to `Everyone`/`Authenticated Users`.
- Launch matrix:
  - `-Identity` built-in account -> temporary task with `ServiceAccount` principal ->
    service logon, no password; elevated caller or `LocalSystem` only.
  - `-Identity` virtual account -> temporary SYSTEM task -> static
    `PSLocalSession.VirtualLauncher.ps1` -> `LogonUserExW` with
    `LOGON32_PROVIDER_VIRTUAL` -> `CreateProcessAsUserW` target; elevated caller or
    `LocalSystem` only.
  - elevated caller or `LocalSystem` with `-Credential` -> temporary task -> batch logon.
  - non-elevated caller with `-Credential` -> `CreateProcessWithLogonW` -> interactive logon.
  - `-CurrentUser` -> direct child process.
- The public passwordless selector is `-Identity`; do not add `-ServiceAccount`. It accepts
  the three built-in accounts and virtual accounts in the VIRTUAL-provider SID band (base
  RID 81..111 except 87: `IIS APPPOOL\*`, `NT VIRTUAL MACHINE\*`, `Window Manager\*`,
  `Font Driver Host\*`, etc.). Reject gMSAs, `NT SERVICE\*` (RID 80), and `NT TASK\*`
  (RID 87). `NT TASK\*` is a task-scoped group SID derived from a task path, not a
  passwordless user account; do not add it to the virtual band or launcher path. Virtual
  accounts must be passed by name, not raw SID, because `LogonUserExW` takes the split
  `DOMAIN\name` form.
- `-Identity` resolves/classifies before the elevation check: ordinary accounts get the
  `-Credential` error even from a non-elevated caller. A non-elevated caller with a valid
  built-in or virtual identity is rejected before any pipe/process is created. A raw
  virtual SID is classified as virtual, then rejected by the elevated-only name-form check
  before staging.
- Built-in and virtual `-Identity` task principals use
  `New-ScheduledTaskPrincipal -LogonType ServiceAccount` with no `-User`/`-Password`: the
  target account for built-ins, `NT AUTHORITY\SYSTEM` for the virtual launcher. Never pass
  an empty password or fall back to `CreateProcessWithLogonW`; passwordless accounts cannot
  use it.
- Virtual launch is a static SYSTEM worker, never an inline script or command line:
  - runs `PSLocalSession.VirtualLauncher.ps1` as a temporary task under `\PSLocalSession\`
    (`session-*`), loading `PSLocalSession.VirtualLaunch.cs` by `Add-Type -Path`;
  - calls public `LogonUserExW` with split domain/user and `LOGON32_PROVIDER_VIRTUAL`
    (do not reintroduce `LogonUserExExW`), requesting service logon (type 5) then batch
    logon (type 4) only on 1385;
  - calls `LoadUserProfileW` and keeps the profile loaded while the target runs,
    `CreateEnvironmentBlock` for the environment, `CreateProcessAsUserW` with
    `CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT | CREATE_SUSPENDED`, assigns the child
    to a kill-on-close job, resumes it, and waits for exit;
  - unloads the profile and exits after the target exits. On failed startup, stopping the
    launcher closes the job and kills the target. On success the caller keeps the launcher
    task registered until the PSSession pipe is open, then unregisters it; launcher and
    target keep running.
  - `VirtualLaunch.cs` must stay C# 5/CodeDOM-compatible for 5.1 as well as Roslyn for
    7.1+, with no pipe-ACL types or `ReferencedAssemblies` needs; both
    `VirtualLauncher.ps1` and `VirtualLaunch.cs` must work with `-File` and `Add-Type -Path`
    on both editions.
- Virtual launch stages when the module is under the caller profile or when
  `Test-PSLocalSessionTargetCanRead` cannot confirm that both the virtual target
  (bootstrap/pipe helpers) and `LocalSystem` (launcher/`VirtualLaunch.cs`) can read and
  traverse the module files. A staged copy is under `%ProgramData%\PSLocalSession-<guid>`
  with caller/target/`LocalSystem` access.
- Never run virtual accounts directly from `CreateProcessWithLogonW` or as a task
  principal; Task Scheduler rejects them and the VIRTUAL provider needs `SeTcbPrivilege`
  (SYSTEM). Do not bypass the SYSTEM worker or load the virtual profile from the caller.
- The scheduled-task path defaults to `-RunLevel Highest` and retries with `Limited` only
  when registration fails with access denied / privilege-not-held. `-RunLevel Limited`
  skips the Highest attempt; do not downgrade for other errors.
- `Test-PSLocalSessionElevated` must treat `S-1-5-18` (`LocalSystem`) as privileged. SYSTEM
  is not in Administrators, but can register tasks and cannot use
  `CreateProcessWithLogonW`.
- On scheduled-task success, unregister the task after the target reports `OK` (after the
  PSSession pipe opens for virtual launch), but do not call `Stop-ScheduledTask`;
  unregistering leaves the already-started process alive.
- For a different target user, stage when the module is under the caller profile. Otherwise
  call `Test-PSLocalSessionTargetCanRead` (`GetEffectiveRightsFromAclW` for file read plus
  parent traverse); any failure means "cannot read" and stages a copy. Do not broaden the
  module ACL. A staged copy lives directly under `%ProgramData%\PSLocalSession-<guid>` with
  an explicit caller/target DACL (plus `LocalSystem` ReadAndExecute for virtual launches),
  is removed after readiness, and has a one-day stale sweep for caller crashes.
- The target exits when the PSRP pipe disconnects; that is the session lifecycle. Do not add
  a second shutdown mechanism or kill processes on the success path. The virtual launcher
  waits for the target and unloads the profile; the kill-on-close job is only failed-startup
  cleanup.
- Target C# helpers are `PSLocalSession.PipeServer.Core.cs` (7.1+) and
  `PSLocalSession.PipeServer.Desktop.cs` (5.1), compiled by `Add-Type -Path` inside the
  target. The launcher compiles `PSLocalSession.VirtualLaunch.cs`; the caller's
  effective-rights helper is `PSLocalSession.AccessCheck.cs`. There is no C# project; C#
  changes are only exercised by starting a real target/launcher.
- The 7.1+ helper depends on `RemoteSessionNamedPipeServer`, `<Stream>k__BackingField`,
  `StartListening`, and `NamedPipeProcessMediator.Run`. The 5.1 helper uses
  `IPCNamedPipeServerEnabled`, `IPCNamedPipeServer`, `_serverPipeStream`, and the same
  mediator. A PowerShell upgrade may break these; run the suite when touching either
  helper. Keep the bootstrap static and stage it rather than using `Import-Module`, a
  generated script, or inline `-Command`.
- Target accounts need a password unless selected via `-Identity`. Virtual accounts need
  service or batch logon rights; a never-run IIS app pool may lack both until IIS starts it
  or the right is granted. Target accounts and the SYSTEM launcher must be able to read the
  chosen PowerShell executable; the target also needs a writable TEMP and the ability to
  run `Add-Type`.

## Testing traps

- Current-user tests can pass while cross-user ACLs/logons are broken. Use the manual
  second-account script for ACL, profile, TEMP, and logon-right changes; run it from both
  7.x and 5.1. When the module is under a profile, `-Verbose` confirms that staging was
  chosen; verify no staging directories remain. An access-check failure for domain groups is
  expected and must fall back to staging, not fail the session.
- Scheduled task leftovers under `\PSLocalSession\` can survive a killed test process; clean
  them before rerunning. The test-only `-InteractiveToken` path must not replace production
  password/batch or `ServiceAccount` routing.
- Windows PowerShell 5.1 target tests use the default AppDomain pipe. Wait for that
  target's PID to exit before the next test. 5.1 has no `PSSession.Transport`; check
  `LocalPSSessionConnectionMode` / `LocalPSSessionProcessId` instead.
- The non-elevated scheduled-task test expects `Highest` registration to fall back to
  `Limited`; do not assert `Highest` there. Test `Highest` separately from an elevated
  caller.
- `ServiceAccount` and `VirtualAccount` tests skip when not elevated; the virtual test also
  skips without `IIS APPPOOL\DefaultAppPool`. Keep checks for target SID, writable TEMP,
  virtual profile/LocalAppData not resolving to the SYSTEM profile, and cleanup. Manual
  scripts accept `-PowerShellPath` (and virtual accepts `-Identity`) for 5.1 targets and
  run-level checks.
- A scratch IIS app pool fails with 1385 until granted a service/batch logon right; that is
  expected and the launcher message names the missing rights. Remove any scratch pool,
  `Win32_UserProfile`/profile directory, and granted right afterwards.
- For a virtual session, verify the target PID exits on `Remove-PSSession`, the launcher
  unloads the profile and exits, and no `\PSLocalSession\session-*` task, staging directory,
  or SYSTEM launcher remains. The launcher task stays registered until the PSSession pipe
  opens, unlike the built-in/credential path.
- Tests that create a session must remove it and wait for the PID from
  `LocalPSSessionProcessId` to exit; otherwise later tests inherit live pipes/processes.

## Git commits

- AI-authored commits use an imperative subject, then a short body (1-3 sentences) only for
  non-trivial changes explaining what changed and why; omit the body for trivial changes
  and never restate the subject.
- End AI commits with a blank line and a `Co-Authored-By` trailer per model that materially
  contributed:
  `Co-Authored-By: <Model name and version> (<provider-id>/<model-id>) <noreply@opencode.ai>`
  (use the harness's known noreply address, or `noreply@localhost` as fallback). Under
  OpenCode, read the `Your Model` block in the system prompt for Name, Provider ID, and Model
  ID (`tools.opencode.models` can confirm; `OPENCODE_*` env vars do not expose it). Include
  the exact model ID if the display name has no version; never invent a version, carry over
  another session/harness's identity, or guess a provider address.

## Version compatibility

The manifest, `#Requires`, public cmdlet, and target bootstrap accept Windows PowerShell 5.1
and PowerShell Core 7.1+ (`Desktop,Core`). Do not lower the Core guard to 7.0/6.2;
`docs/compatibility.md` has measured blockers and required patches.

- Any 5.1 caller or target uses `Default`; only 7.1+ on both sides uses `Custom`.
- Target 7.1 needs the conditional `Add-Type -ReferencedAssemblies` block;
  `PipeOptions.FirstPipeInstance` (`.NET 8`/PS 7.4+) must stay out of the bootstrap.
- Caller 5.1/7.1/7.2 needs the internal `PSSession(RemoteRunspace)` plus
  `RunspaceRepository.Add` fallback; public `PSSession.Create` starts in 7.3.
- 5.1 lacks `NamedPipeServerStreamAcl` (.NET 5/7.1+), `ProcessStartInfo.ArgumentList`
  (.NET Core 2.1/6.2+), `NamedPipeConnectionInfo(string)` (6.2+), and `$IsWindows`; use the
  .NET Framework `NamedPipeServerStream(PipeSecurity)` constructor,
  `ProcessStartInfo.Arguments`, the process-id connection constructor, and `PSEdition`.
- If you change a guard or bootstrap API, update `docs/compatibility.md` and rerun the
  relevant target-version checks.
