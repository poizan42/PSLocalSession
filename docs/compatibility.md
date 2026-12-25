# PowerShell version compatibility

## What the module supports

`PSLocalSession.psd1`, the `#Requires` line, the public cmdlet, and the target bootstrap
accept:

- **Windows PowerShell 5.1** (`PSEdition = Desktop`), on both the caller and target sides;
- **PowerShell Core 7.1 or later** (`PSEdition = Core`), on both the caller and target
  sides.

PowerShell 7.0 and 6.2 remain unsupported; see [If support is extended
further](#if-support-is-extended-further).

The caller and target do not have to be the same edition or version. The static bootstrap,
virtual-account launcher, and C# helper files ship with the module. The target selects the
pipe helper at runtime, and selects the connection mode from its own edition plus the
caller-edition argument.

## Measured behaviour

These results were measured on 2026-11-09 with portable release builds on Windows build 26300
and the inbox Windows PowerShell 5.1. Compatibility runs used `-CurrentUser`; the
cross-user matrix used a temporary local account.

### Target executable

| Target | Result | Notes |
|---|---|---|
| 7.6.9, 7.5.9, 7.4.22, 7.3.12, 7.2.24, 7.1.7 | **supported** | custom session pipe; exercised end to end |
| Windows PowerShell 5.1 | **supported** | default IPC pipe clone; exercised end to end |
| 7.0.13 | **unsupported** | `NamedPipeServerStreamAcl` does not exist in .NET Core 3.1; would need a portable `CreateNamedPipeW`/P-Invoke pipe-creation path |
| 6.2.7 | **unsupported** | same as 7.0; .NET Core 2.1 has no `NamedPipeServerStreamAcl` |

The 7.1 target needs the conditional `Add-Type -ReferencedAssemblies` block in the
bootstrap. From 7.2 onward the default `Add-Type` reference set is sufficient. The
bootstrap deliberately does not use `PipeOptions.FirstPipeInstance`, which is .NET 8+.

### Caller

| Caller | Result | Notes |
|---|---|---|
| 7.6.9, 7.5, 7.4, 7.3 | **supported** | all required public APIs are present |
| 7.2 / 7.1 | **supported** | internal `PSSession(RemoteRunspace)` constructor plus `RunspaceRepository.Add`; public `PSSession.Create` starts in 7.3 |
| Windows PowerShell 5.1 | **supported** | default IPC pipe mode, `ProcessStartInfo.Arguments`, internal `PSSession` constructor |
| 7.0 / 6.2 | **unsupported** | no `NamedPipeServerStreamAcl` for the control pipe; would need the portable named-pipe creation helper |

Exercised caller/target combinations:

| Caller | Target | Connection mode |
|---|---|---|
| 5.1 | 5.1 | Default |
| 5.1 | 7.1.7, 7.2.24, 7.6.9 | Default |
| 7.1.7, 7.2.24, 7.6.9 | 5.1 | Default |
| 7.1.7, 7.2.24, 7.6.9 | 7.1.7, 7.2.24, 7.6.9 | Custom |

Cross-user sessions (`-Credential` through `CreateProcessWithLogonW`) passed for
5.1 caller -> 5.1 target, 7.6 caller -> 5.1 target, and 7.6 caller -> 7.6 target against a
temporary local account. The target wrote to its own TEMP and exited when the session was
removed. The temporary account and profile were deleted afterwards.

The scheduled-task path was exercised for both a 5.1 target and a 7.6 target. It used the
test-only `-InteractiveToken` registration, which shares the target launch/cleanup plumbing
with the production stored-password/batch-logon path. The production stored-password path
was also exercised from an elevated caller against a temporary administrator account with
the default `Highest` run level; the target reported High integrity. The task and staging
copy were removed afterwards.

Built-in `SYSTEM`, `LOCAL SERVICE`, and `NETWORK SERVICE` sessions use Task Scheduler's
`ServiceAccount` logon type and require an elevated caller or `LocalSystem`. On 2026-11-11
all three were exercised end to end from an elevated 7.6.9 caller against 7.6.9 and 5.1
targets, from a 5.1 caller against 5.1 and 7.6.9 targets, and from a `LocalSystem` caller
against a 7.6.9 target. Each target reported its expected SID, `ScheduledTask` launch with
the `Highest` run level, and a writable TEMP. An explicit `-RunLevel Limited` session as
SYSTEM also reported `Limited`. The 7.1+ caller/target and `LocalSystem` pairs used
`Custom`; any pair involving a 5.1 caller or target used `Default`. The elevated Pester
suite passed 33 tests with 1 deliberate non-elevated-only skip.

Windows virtual accounts (for example `IIS APPPOOL\DefaultAppPool`) are launched by a
temporary SYSTEM task running the static `PSLocalSession.VirtualLauncher.ps1` and
`PSLocalSession.VirtualLaunch.cs` helper. On 2026-12-22, virtual sessions were exercised
for `IIS APPPOOL\DefaultAppPool` from an elevated 7.6.11 caller against 7.6.11 and 5.1
targets, from a 5.1 caller against 5.1 and 7.6.11 targets, and from a `LocalSystem` caller
against a 7.6.11 target. The target reported the pool SID, `VirtualLogon` launch, its own
profile/TEMP (writable), and exited on session removal. `-RunLevel Limited` reported
`Limited`; 7.1+ caller/target and `LocalSystem` used `Custom`, and pairs involving 5.1
used `Default`. The elevated Pester suite passed 38 tests with 2 deliberate
non-elevated-only skips; the non-elevated suite passed 36 with the four elevated-only
end-to-end tests skipped.

The virtual helper uses the public `LogonUserExW` with `LOGON32_PROVIDER_VIRTUAL` and the
split `DOMAIN\name` form (for example domain `IIS APPPOOL`, user `DefaultAppPool`), request
service logon (type 5) then batch logon (type 4) on 1385, loads the profile with
`LoadUserProfileW`, and starts the target with `CreateProcessAsUserW` and a
`CreateEnvironmentBlock` environment. `LogonUserExExW` is not needed. A freshly created,
never-run scratch app pool failed with the expected 1385 error because IIS had not granted
it a service/batch logon right; the helper's message names the missing rights. The scratch
pool and profile were removed afterwards.

## Connection modes

### `Custom` (7.1+ caller and 7.1+ target)

The caller chooses the pipe name. The target creates the session pipe itself with a DACL
containing only the target account and the caller, swaps the stream into PowerShell's
internal `RemoteSessionNamedPipeServer`, and the caller connects with
`NamedPipeConnectionInfo(string customPipeName)`.

### `Default` (any 5.1 caller or 5.1 target)

Windows PowerShell 5.1 has no `NamedPipeConnectionInfo(string customPipeName)` constructor
and no `-CustomPipeName`. Both editions also expose different internal
`RemoteSessionNamedPipeServer` shapes, so the module embeds a reflection-only 5.1-specific
helper alongside the 7.1+ one. The target compiles only the helper matching its edition.

For a 5.1 target, the 5.1 helper:

1. sets `RemoteSessionNamedPipeServer.IPCNamedPipeServerEnabled = false`;
2. reads the pipe name from the existing default `IPCNamedPipeServer` and disposes it;
3. creates a replacement internal `RemoteSessionNamedPipeServer` with the same **default
   AppDomain pipe name**;
4. replaces its `_serverPipeStream` field with a `NamedPipeServerStream` created through the
   .NET Framework constructor that takes a `PipeSecurity`;
5. starts the listener through a reflection-created delegate to the internal
   `NamedPipeProcessMediator.Run(string, RemoteSessionNamedPipeServer)`.

The caller then connects with `NamedPipeConnectionInfo(targetProcessId)`. The session
records `LocalPSSessionConnectionMode = 'Default'` and
`LocalPSSessionPipeName = '<default IPC pipe>'`.

The default AppDomain pipe name is mandatory. A custom AppDomain name / custom pipe name
connected but did not complete the 5.1 PSRP handshake, while the default name did. A 7.1+
target uses its own `StartDefault` path when the caller is 5.1, because that caller can
only use the process-id constructor. That path performs the same replace-and-ACL operation
but swaps the 7.1+ `<Stream>k__BackingField`.

## Relevant API history

- `NamedPipeConnectionInfo(string customPipeName)` and the `-CustomPipeName` target switch
  exist from **6.2**. Windows PowerShell 5.1 only has the process-id/app-domain constructors.
- `RemoteSessionNamedPipeServer`, `StartListening`, and
  `NamedPipeProcessMediator.Run(string, RemoteSessionNamedPipeServer)` exist from **6.2**.
  In 5.1 they are internal, the stream is stored in `_serverPipeStream`, and the type has no
  public `NamedPipeServerStream` ACL factory.
- `RunspaceFactory.CreateRunspace(RunspaceConnectionInfo)` accepts `NamedPipeConnectionInfo`
  in 5.1 and all 6.2+ versions.
- `PSSession.Create(Runspace, string, PSCmdlet)` became public in **7.3.0**
  (`Add Custom Remote Connections Feature`, #17011). 5.1-7.2 only expose the internal
  `PSSession(RemoteRunspace)` constructor.
- `NamedPipeServerStreamAcl` is a .NET **5.0+** API, so it exists in PowerShell **7.1+**.
  It is absent in 7.0, 6.2, and 5.1. On 7.1 the related types are type-forwarded and
  `Add-Type` needs explicit references to `System.IO.Pipes.AccessControl.dll`.
- `PipeOptions.FirstPipeInstance` is a .NET **8.0+** API, so it exists in PowerShell
  **7.4+** but not 7.1-7.3. The bootstrap does not use it; the old pipe is disposed
  before the replacement is created.
- `ProcessStartInfo.ArgumentList` exists from .NET Core 2.1 (PowerShell 6.2+), but not in
  Windows PowerShell 5.1. The module falls back to
  `ProcessStartInfo.Arguments` with explicit Windows command-line quoting.
- `PipesAclExtensions.SetAccessControl` exists in 6.2/7.0 but fails on an unconnected server
  pipe handle with an unauthorized-operation error; it is not a substitute for creating
  the pipe with the desired DACL.
- `GetEffectiveRightsFromAclW` is available on every supported Windows version. It is
  deprecated in favor of the Authz API, but it evaluates a DACL for a SID without a token,
  which is enough for the conservative "can the target read this?" check. Any failure or
  ambiguity falls back to staging a copy.
- Virtual-account launch uses the standard `LogonUserExW` (with
  `LOGON32_PROVIDER_VIRTUAL`), `LoadUserProfileW`, `CreateEnvironmentBlock`,
  `CreateProcessAsUserW`, and a kill-on-close job object. `LogonUserExExW` is not used: the
  reference and probe measured `LogonUserExW` equivalent for the virtual provider.

## Bootstrap delivery

The static `PSLocalSession.Bootstrap.ps1`, `PSLocalSession.VirtualLauncher.ps1`, and their
plain C# helper files ship as module files. Every launch path uses the same delivery
mechanism: the target or launcher command line contains
`-ExecutionPolicy Bypass -File <script.ps1>` plus the per-session parameters, never the
script text:

```text
-File C:\...\PSLocalSession.Bootstrap.ps1
-PipeName PSLocalSession...
-ControlPipeName PSLocalSession.Ctl...
-CallerSid S-1-5-...
-ConnectTimeoutSeconds 90
-CallerIsDesktop 0|1
```

For `-CurrentUser`, the bootstrap is loaded from the module directory. For `-Credential` or
built-in `-Identity`, a module under the caller profile is staged immediately. For other
locations, the caller checks the target SID's effective read access to the bootstrap and
pipe-helper files, and traverse access to their parent directories, using
`GetEffectiveRightsFromAclW`. This does not require a token for the target account. If the
check fails for any reason (including an unreachable domain group or an inherited deny
ACE), the module treats it as no access and stages a copy under
`%ProgramData%\PSLocalSession-<guid>` with a caller/target-only DACL. For virtual-account
launches, the check covers both the virtual target (bootstrap and pipe helpers) and
`LocalSystem` (the launcher script and `VirtualLaunch.cs`); if either fails, the staged
copy includes the launcher script and `VirtualLaunch.cs` with a caller/target/`LocalSystem`
DACL (the SYSTEM launcher reads the launcher and C# while the virtual target reads the
bootstrap). The virtual-launch control pipe also includes `LocalSystem`, so the launcher
can report a logon or CreateProcessAsUser failure before the target exists; session pipes
remain target/caller only. The caller uses the module path when the target and launcher
can read it, and removes any staged copy after the target reports readiness.

This keeps the command line under `CreateProcessWithLogonW`'s 1024-character limit and well
under Task Scheduler's action-argument limit (`0x800700CE`). It also gives antivirus
software static scripts and C# files on disk to inspect, and allows them to be code-signed
later. No script, base64 blob, or reader stub is placed on the command line or executed
from a pipe.

## Elevation and run level

- `-CurrentUser` inherits the caller token. An elevated caller gives an elevated target; a
  non-elevated caller gives a limited target.
- `-Identity` requires an elevated caller or `LocalSystem`; a non-elevated caller is
  rejected before a pipe or process is created. Built-in accounts use a temporary task
  with a `ServiceAccount` principal and no stored password. Virtual accounts use a
  temporary task with a `ServiceAccount` principal for `LocalSystem`; the SYSTEM launcher
  holds `SeTcbPrivilege` and calls `LogonUserExW` with `LOGON32_PROVIDER_VIRTUAL` to obtain
  the virtual account's token, then `LoadUserProfileW` and `CreateProcessAsUserW`. Both
  paths use `Highest` by default with the same `Limited` fallback as the `-Credential`
  scheduled-task path.
- An elevated caller or `LocalSystem` with `-Credential` uses Task Scheduler. The default
  requested run level is `Highest`; if task registration is denied, the module retries with
  `Limited`. `-RunLevel Limited` forces the limited level.
- `LocalSystem` is treated as privileged even though it is not a member of the local
  Administrators group.
- A non-elevated caller with `-Credential` uses an interactive logon. Token filtering
  depends on the target account and UAC policy: ordinary local administrator accounts are
  commonly filtered, while domain administrator and built-in `Administrator` accounts can
  receive a full token on the same path.
- A non-elevated, non-interactive caller has no supported way to obtain a full token for an
  ordinary local administrator account from credentials alone; it needs an elevated/SYSTEM
  caller, a UAC prompt where available, or a pre-provisioned privileged task/service.

## If support is extended further

1. **7.0/6.2** - replace `NamedPipeServerStreamAcl` with a portable
   `CreateNamedPipeW`/security-descriptor helper in both the target and the caller control
   pipe. The 5.1 default-IPC-clone path is not a substitute because those editions still
   lack the public ACL type.
2. Other Windows PowerShell 5.1 configurations - Constrained Language Mode, AppLocker/WDAC,
   or a read-only target TEMP can block the in-process `Add-Type`; the module currently
   requires the target to compile the helper.
3. gMSAs and `NT SERVICE\*` still need their own launch designs. gMSAs use a `Password`
   task principal with no password. `NT SERVICE` (base RID 80) is reached by the service
   that owns it. RID 80 stays excluded from the virtual-logon band; raw virtual SIDs in the
   remaining band are classified but rejected before launch because `LogonUserExW` takes
   the split `DOMAIN\name` form.

`NT TASK\*` (base RID 87) is not on this list: there is no account launch path to add. It
is a task-scoped group SID derived from the scheduled task's full path and added to that
task's process token, not a passwordless user account. Task registration rejects it as a
principal, and the module's SYSTEM launcher is not the Schedule service even though LSASS
reserves RID 87 virtual logons to that service. It stays rejected by `-Identity` and
excluded from the virtual-logon band. Task-specific ACL support would be a separate
feature, not virtual-account support.
