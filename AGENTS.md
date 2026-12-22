# AGENTS.md

## What this is

Windows-only PowerShell module. One public cmdlet, `New-LocalPSSession`, implemented in the
single file `PSLocalSession.psm1`. There is no build, lint, typecheck, or codegen step.

Read `README.md` for behavior and `docs/compatibility.md` before changing version checks,
the pipe ACL, or the target bootstrap. Compatibility is version-sensitive.

## Commands

```powershell
# Full suite (requires Pester 6 for the host; inbox Windows PowerShell Pester 3.4 is not enough)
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
hang startup.

`-CurrentUser` exists for local iteration and does **not** exercise the cross-user ACL or
logon paths. The scheduled-task test registers a task under the current user and needs an
interactive logged-on session.

## Architecture invariants

- Two pipes per session: a short-lived control pipe carrying
  `OK <pid> Custom|Default`/`ERROR <message>`, and the PSRP session pipe. The caller then
  opens `NamedPipeConnectionInfo`, `RunspaceFactory.CreateRunspace`, and wraps it in a
  `PSSession`.
- There are two connection modes:
  - `Custom`: 7.1+ caller and 7.1+ target. The target creates the session pipe itself with
    the explicit DACL before starting the listener; the embedded 7.1+ C# helper swaps the
    stream into `RemoteSessionNamedPipeServer` and starts `NamedPipeProcessMediator.Run`.
    The caller uses `NamedPipeConnectionInfo(string)`.
  - `Default`: any 5.1 caller or 5.1 target. The target's matching C# helper disables and
    disposes the default `IPCNamedPipeServer`, then recreates it with the same default
    AppDomain pipe name and the explicit DACL. The caller uses
    `NamedPipeConnectionInfo(targetProcessId)`.
- Do not replace `Default` with a custom pipe name for 5.1. A custom AppDomain/pipe name
  connected but failed the 5.1 PSRP handshake; only the default name works.
- The bootstrap is a static script file shipped with the module. It selects the 5.1 or
  7.1+ `.cs` pipe helper at runtime; do not reintroduce a caller-side target preflight just
  to select one helper.
- Per-session bootstrap values are parameters on the static script. Do not regenerate,
  substitute, base64-encode, or pipe the script body per session.
- On 7.3+, pass `$PSCmdlet` to `PSSession.Create`; that is what registers the session in
  `Get-PSSession`. On 5.1/7.1/7.2 use the internal `PSSession(RemoteRunspace)` constructor
  plus `RunspaceRepository.Add`; do not mix the branches.
- Create the remote runspace with the caller's `$Host` and a default `TypeTable`, matching
  `New-PSSession`. Without the type table, `Enter-PSSession` executes commands but silently
  drops their output.
- Pipe DACLs contain only the target account and the caller, except that the short-lived
  virtual-launch control pipe also contains `LocalSystem` so the SYSTEM launcher can report
  a logon/process-creation failure before the target exists. Session pipes still contain
  only target and caller. Do not broaden any pipe to `Everyone`/`Authenticated Users` to
  work around access failures; fix the SID/ACL.
- Do **not** replace this with `pwsh -CustomPipeName`, `CreateCustomNamedPipeServer`, or
  `ReOpenFile`-then-`SetSecurityInfo`. `CustomPipeName` starts `ConnectNamedPipe` before
  the bootstrap runs, so `ReOpenFile` on its listening handle fails with
  `ERROR_PIPE_BUSY (231)`. Opening `\\.\pipe\name` is a client connection and consumes the
  single server instance. The current helper exists specifically to place the ACL before
  listening.
- Launch matrix is intentional:
  - `-Identity` built-in account -> temporary scheduled task -> `ServiceAccount` logon
    (no password), elevated caller or `LocalSystem` only;
  - `-Identity` virtual account -> temporary SYSTEM scheduled task -> static
    `PSLocalSession.VirtualLauncher.ps1` -> `LogonUserExW` with
    `LOGON32_PROVIDER_VIRTUAL` -> `CreateProcessAsUserW` target; elevated caller or
    `LocalSystem` only;
  - elevated caller or `LocalSystem` with `-Credential` -> temporary scheduled task ->
    batch logon;
  - non-elevated caller with `-Credential` -> `CreateProcessWithLogonW` -> interactive
    logon;
  - `-CurrentUser` -> direct child process.
- The public passwordless selector is `-Identity`, matching the reference project. Do not
  add a `-ServiceAccount` argument. It accepts the three built-in service accounts and
  Windows virtual accounts in the VIRTUAL-provider SID band (base RID 81..111 except 87;
  for example `IIS APPPOOL\*`, `NT VIRTUAL MACHINE\*`, `Window Manager\*`,
  `Font Driver Host\*`). `NT SERVICE\*` (RID 80), `NT TASK\*` (RID 87), and gMSAs stay
  rejected. Virtual accounts must be given by name (not a raw SID), because
  `LogonUserExW` takes the split `DOMAIN\name` form.
- `-Identity` resolves/classifies the account before the elevation check, so an ordinary
  account gets the "use -Credential" error even from a non-elevated caller. A non-elevated
  caller with a valid built-in or virtual identity is rejected before any pipe or process
  is created. A raw virtual SID is classified as virtual, then rejected by the
  elevated-only name-form check before staging.
- Built-in and virtual `-Identity` task registration uses `New-ScheduledTaskPrincipal
  -LogonType ServiceAccount` with no `-User`/`-Password`: the target for built-ins, and
  `NT AUTHORITY\SYSTEM` for the virtual launcher. Do not pass an empty password or fall
  back to `CreateProcessWithLogonW`; neither account type can use it.
- Virtual launch is a static SYSTEM worker, never an inline script or command line. The
  launcher process:
  - runs `PSLocalSession.VirtualLauncher.ps1` as a temporary task under
    `\PSLocalSession\` (`session-*`), loads `PSLocalSession.VirtualLaunch.cs` by
    `Add-Type -Path`;
  - calls `LogonUserExW` with split domain/user and `LOGON32_PROVIDER_VIRTUAL` (public
    API; do not reintroduce `LogonUserExExW`), requesting service logon (type 5) then
    batch logon (type 4) only on 1385;
  - calls `LoadUserProfileW` and keeps the profile loaded while the target runs,
    `CreateEnvironmentBlock` for the target environment, `CreateProcessAsUserW` with
    `CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT | CREATE_SUSPENDED`, assigns the child
    to a kill-on-close job, resumes it, and waits for it to exit;
  - unloads the profile and exits after the target exits. If the launcher is stopped on a
    failed startup, the job's close kills the target. On success the caller keeps the
    launcher task registered until the PSSession pipe is open, then unregisters it; the
    launcher and target keep running.
  - `VirtualLaunch.cs` must stay compatible with C# 5/CodeDOM on 5.1 as well as Roslyn on
    7.1+.
- Virtual launch always stages the static bootstrap, launcher, and C# helpers under
  `%ProgramData%\PSLocalSession-<guid>` with caller/target/`LocalSystem` read access. The
  control pipe for virtual launch includes `LocalSystem` for launcher errors; the session
  pipe does not.
- Never run virtual accounts directly from `CreateProcessWithLogonW` or as a task
  principal; Task Scheduler rejects them and the VIRTUAL logon needs `SeTcbPrivilege`
  (SYSTEM). Do not bypass the SYSTEM worker or load the virtual profile from the caller.
- The scheduled-task path defaults to `-RunLevel Highest` and retries with `Limited` only
  when task registration fails with access denied / privilege-not-held. `-RunLevel Limited`
  skips the Highest attempt. Do not silently downgrade for other errors.
- `Test-PSLocalSessionElevated` must treat `S-1-5-18` (`LocalSystem`) as privileged. SYSTEM
  is not a member of Administrators, but it can register tasks and cannot use
  `CreateProcessWithLogonW`.
- On the scheduled-task success path, unregister the task after the target reports
  `OK`, but do **not** call `Stop-ScheduledTask`; unregistering leaves the already-started
  process alive, and stopping it would kill the session.
- Every launch path passes `-ExecutionPolicy Bypass -File <bootstrap.ps1>` plus the
  per-session parameters. Do not put the script, a compressed script, an encoded script,
  or a pipe-executed reader stub on the command line: `CreateProcessWithLogonW` has a
  1024-character limit, and Task Scheduler rejects long action arguments with
  `LastTaskResult 0x800700CE`.
- Keep the target command line under 1024 characters for the non-elevated
  `CreateProcessWithLogonW` path. The static path and arguments leave ample room; do not
  add large inline data.
- For a different target user, stage a copy when the module is under the caller profile.
  For other locations use `Test-PSLocalSessionTargetCanRead`, which calls
  `GetEffectiveRightsFromAclW` for the target SID and checks file read plus
  parent-directory traverse. Any failure means "cannot read"; stage a copy. Do not broaden
  the module ACL. Virtual launches always stage, because both the target (virtual SID)
  and the SYSTEM launcher must read the staged files.
- A staged copy lives directly under `%ProgramData%\PSLocalSession-<guid>` with an
  explicit caller/target DACL; virtual launches add `LocalSystem` ReadAndExecute for the
  launcher and its C# helper. Remove it after the target reports readiness; a one-day
  stale sweep handles caller crashes.
- The target exits when the PSRP pipe disconnects; that is the session lifecycle. Do not
  add a second shutdown mechanism or kill processes on the success path. For a virtual
  launch the SYSTEM launcher waits for the target, unloads the profile, and exits; a
  kill-on-close job is only cleanup if the launcher is stopped during a failed startup.
- The target C# helpers are `PSLocalSession.PipeServer.Core.cs` (7.1+) and
  `PSLocalSession.PipeServer.Desktop.cs` (5.1), compiled by `Add-Type -Path` **inside the
  target process**. The virtual launcher compiles `PSLocalSession.VirtualLaunch.cs` in the
  SYSTEM worker; the caller's effective-rights helper is `PSLocalSession.AccessCheck.cs`.
  There is no separate C# project; C# changes are only exercised by starting a real
  target/launcher.
- Keep the target bootstrap and virtual launcher as static module files. The target
  account may not be able to read the caller's module directory; stage a copy rather than
  using `Import-Module`, a generated script, or an inline `-Command` payload.
- The 7.1+ helper depends on `RemoteSessionNamedPipeServer`,
  `<Stream>k__BackingField`, `StartListening`, and `NamedPipeProcessMediator.Run`. The 5.1
  helper uses `IPCNamedPipeServerEnabled`, `IPCNamedPipeServer`, `_serverPipeStream`, and
  the same mediator. A PowerShell upgrade may require updating them; run the suite if
  touching either helper.
- Target accounts need a password unless selected by `-Identity` as one of the three
  built-in service accounts or a Windows virtual account in the VIRTUAL-provider band.
  gMSA, `NT SERVICE\*`, and `NT TASK\*` are still unsupported; do not route them through
  the `ServiceAccount` or virtual-launcher paths. Virtual accounts need service or batch
  logon rights; a newly created/never-run IIS app pool may lack both until IIS starts it
  or the right is granted.

## Testing traps

- Current-user tests can pass while cross-user ACLs are broken. Use the manual second-account
  script for ACL, profile, TEMP, and logon-right changes; run it from both 7.x and 5.1 when
  touching the 5.1 path.
- When the module is under a user profile, a cross-user run must stage a copy under
  `%ProgramData%\PSLocalSession-<guid>`; use `-Verbose` to confirm the access check chose
  staging, and verify no staging directories remain afterwards. If the access check fails
  for domain groups, that is expected and must fall back to staging, not fail the session.
- Windows PowerShell 5.1 target sessions use the target's default AppDomain pipe. The 5.1
  Pester test creates and removes one; always wait for its target PID to exit before the
  next test.
- The scheduled-task test leaves tasks under `\PSLocalSession\` if the process is killed;
  clean those by hand before rerunning.
- The suite reads local accounts and registers real scheduled tasks; avoid parallel runs.
- The scheduled-task test uses the test-only `-InteractiveToken` path. Production uses
  `-Credential` and a stored-password/batch logon, or `-Identity` and a service-account
  logon; do not "simplify" either production path to the test path.
- The built-in service-account tests are tagged `ServiceAccount` and skip themselves when
  the host is not elevated. They must also exercise a writable target TEMP, because the
  target compiles its pipe helper with `Add-Type`; a service-account profile/TEMP problem
  otherwise looks like a pipe-startup failure. Use `tools/Test-BuiltInServiceAccounts.ps1`
  for the manual elevated check, including a 5.1 target via `-PowerShellPath`.
- The virtual-account test is tagged `VirtualAccount` and skips itself when the host is not
  elevated or `IIS APPPOOL\DefaultAppPool` is unavailable. It must check target SID, TEMP
  writability, profile/LocalAppData not resolving to the SYSTEM profile, and cleanup.
  Use `tools/Test-VirtualAccountSession.ps1` for the manual elevated check, including
  5.1 caller/target combinations via `-PowerShellPath` and `-RunLevel Limited`.
- A never-run IIS app pool has no service/batch logon right until IIS starts it or the
  right is granted. A launch failing with 1385 is expected then; the launcher message
  names the missing rights. If a test creates a scratch pool, grant the right, then remove
  the pool, `Win32_UserProfile`/profile directory, and any granted right afterwards.
- For a virtual session, verify the target PID exits on `Remove-PSSession`; the SYSTEM
  launcher waits for the target, unloads the profile, and exits. Also check no
  `\PSLocalSession\session-*` task, staging directory, or SYSTEM launcher process remains.
  The launcher task stays registered until the PSSession pipe is open, unlike the
  built-in/credential path, so a failure can stop the launcher and its kill-on-close job.
- Do not add `LocalSystem` to virtual session pipes or broaden the virtual control pipe
  beyond caller/target/`LocalSystem`. Do not add `Everyone`/`Authenticated Users` to any
  pipe. Virtual account raw SIDs are classified but must be rejected before launch (name
  only).
- Do not assume `CreateProcessWithLogonW` can start `SYSTEM`, `LOCAL SERVICE`,
  `NETWORK SERVICE`, or a virtual account. Passwordless accounts have no password; the
  routes are the `ServiceAccount` task principal or the SYSTEM virtual launcher.
- The Pester scheduled-task test runs non-elevated, so default `Highest` registration is
  expected to fall back to `Limited`. Do not assert that the registered run level is
  Highest there; test Highest separately from an elevated caller.
- When adding a test that creates a session, always remove it and wait for the target PID
  from `LocalPSSessionProcessId` to exit; otherwise later tests inherit live pipes/processes.
- PowerShell 5.1 has no `PSSession.Transport` property. Check
  `LocalPSSessionConnectionMode` / `LocalPSSessionProcessId` instead.

## Git commits

- AI-authored commits use an imperative subject, then a short body (1-3 sentences) for
  non-trivial changes explaining what changed and why. Omit the body for truly trivial
  changes; never restate the subject.
- End the message with a `Co-Authored-By` trailer naming the model and its version:
  `Co-Authored-By: <Model name and version> (<provider-id>/<model-id>) <noreply@localhost>`
  Use the real model identity reported by the current harness or model metadata. If the
  display name has no version, include the exact model ID (and a release date if useful);
  never invent a version. Use a provider/harness `noreply` address when one is known;
  `noreply@localhost` is the neutral fallback because the trailer is a record, not a
  deliverable mailbox. If no model identity is exposed at all, use
  `Co-Authored-By: AI assistant <noreply@localhost>` rather than guessing.
- One trailer per model that materially contributed, all at the end after a blank line.
  Human-authored commits are unaffected.
- Do not carry a model identity over from another session or harness. If you switch
  models, use the model that actually authored the commit.

### OpenCode-specific model discovery

The system prompt's `Your Model` block is authoritative under OpenCode: Name, Provider ID,
and Model ID. Current session example:

`Co-Authored-By: DeepSeek V4.1 Flash (opencode-go/deepseek-v4.1-flash) <noreply@opencode.ai>`

`OPENCODE_*` environment variables do not expose the model. `tools.opencode.models` can
confirm the display name and model ID. Other harnesses should use their equivalent model
metadata (system prompt, CLI, config, or model catalog); the general trailer rule above
still applies.

## Version compatibility

The manifest, `#Requires`, public cmdlet, and target bootstrap accept Windows PowerShell 5.1
and PowerShell Core 7.1+ (`Desktop,Core`). Do not lower the Core guard to 7.0/6.2:
`docs/compatibility.md` contains the measured blockers and required patches.

Deliberate compatibility branches:

- Any 5.1 caller or 5.1 target uses `Default` pipe mode; do not substitute a custom pipe
  name. Only 7.1+ on both sides uses `Custom`.
- Target 7.1 needs the conditional `Add-Type -ReferencedAssemblies` block;
  `PipeOptions.FirstPipeInstance` must stay out of the bootstrap (it is .NET 8+/7.4+).
- Caller 5.1/7.1/7.2 needs the internal `PSSession(RemoteRunspace)` plus
  `RunspaceRepository.Add` fallback; public `PSSession.Create` only exists from 7.3.
- 5.1 lacks `NamedPipeServerStreamAcl`, `ProcessStartInfo.ArgumentList`,
  `NamedPipeConnectionInfo(string)`, and `$IsWindows`; use the .NET Framework
  `NamedPipeServerStream(PipeSecurity)` constructor, `ProcessStartInfo.Arguments`, the
  process-id connection constructor, and `PSEdition` respectively.
- The bootstrap must stay a static file executed by path; see the bootstrap bullets above.
- `PSLocalSession.VirtualLaunch.cs` is compiled by `Add-Type -Path` in the launcher host on
  both Windows PowerShell 5.1 (CodeDOM/C# 5) and 7.1+ (Roslyn). Keep it C# 5-compatible
  and avoid pipe-ACL types/`ReferencedAssemblies` needs; `VirtualLauncher.ps1` and
  `VirtualLaunch.cs` must work when invoked with `-File` and `Add-Type -Path` on both.

If you change a guard or an API used by the bootstrap, update `docs/compatibility.md` and
rerun the relevant target-version checks. Notable thresholds:

- `NamedPipeServerStreamAcl`: .NET 5 / PowerShell 7.1+.
- Public `PSSession.Create`: PowerShell 7.3+.
- `NamedPipeConnectionInfo(string customPipeName)`: PowerShell 6.2+.
- `NamedPipeServerStream(PipeSecurity)` constructor: .NET Framework / Windows PowerShell 5.1.
- `ProcessStartInfo.ArgumentList`: .NET Core 2.1 / PowerShell 6.2+.
