# RID 87 (`NT TASK`) and `LsapCheckVirtualAccountRestriction`

Notes from investigating whether `-Identity 'NT TASK\...'` can or should be supported. The
module deliberately excludes RID 87 from the virtual-account band; this explains why the
LSASS virtual-account exception for the Task Scheduler service does not change that.

## Question

`LsapCheckVirtualAccountRestriction` permits an RID 87 virtual-account logon when the
caller's token contains the Schedule service SID (`g_pScheduleServiceSid`). If Task
Scheduler is allowed to perform RID 87 virtual logons, is supporting `NT TASK\*` simply a
matter of adding RID 87 to the module's virtual-account band?

No.

## What the LSASS check actually restricts

The reversed LSASS check ([tyranid gist](https://gist.github.com/tyranid/6693b94462dd62b917b063e30717534e))
reserves the virtual-account RID bands:

- RID 80 (`NT SERVICE`) is restricted to the SCM process.
- RID 87 (`NT TASK`) is restricted to a caller whose impersonated token is a member of the
  Schedule service SID.
- Other RIDs in the VIRTUAL-provider band (81..111) are available through the normal
  virtual-account provider rules.

This is an ownership/authorization guard for the RID 80/RID 87 virtual SID bands. It means
Task Scheduler (and only the Schedule service context) may create/manage RID 87 virtual
identities. It is not a statement that `NT TASK\*` is a resolvable account or an accepted
Task Scheduler principal, and it does not grant the privilege to a scheduled task's SYSTEM
child process.

## What Task Scheduler actually does with RID 87

Inspection of `C:\Windows\System32\ubpm.dll` (version `10.0.26100.6725`) shows Task
Scheduler's task-SID handling:

- UBPM imports `RtlCreateVirtualAccountSid` and computes the task SID locally using base
  RID `0x57` (87), with the `NT TASK` prefix and the full task path modified (`\` becomes
  `-`). This is the same SID shown by `schtasks /showsid /tn <full task path>`.
- The task SID is passed as an additional **group** SID in the task token. The token-creation
  path uses `LogonUserExExW` with the principal's normal account/domain and the
  `pTokenGroups` parameter carrying extra group SIDs. The process's user SID remains the
  principal (for example Local Service, Network Service, SYSTEM, or a user account).
- This matches the documented Task Security Hardening behavior: with the default
  `ProcessTokenSidType=Unrestricted`, `S-1-5-87-<hash>` is added to the process token's
  group list and the token default DACL is adjusted. `NT TASK\<modified task path>` is the
  well-known group name; it is not the user account.

`ubpm.dll` also imports `LsaLookupManageSidNameMapping` and uses it around virtual-account
SID/name handling, consistent with the Schedule service owning the RID 87 name mappings.
The exact internal caller of `LsapCheckVirtualAccountRestriction` (virtual logon provider
versus SID-name mapping maintenance) was not needed to establish the token-shape result.

## Why `NT TASK\*` is not a valid `-Identity` target

1. **No account exists to resolve.** The `S-1-5-87-...` SID is synthesized from a task's
   full path. Task registration/principal resolution rejects `NT TASK\...`; the observed
   failure was `No mapping between account names and security IDs was done. (9,8):UserId:`.
   The Task Scheduler schema's `ProcessTokenSidType` validation explicitly limits the
   principal account to `NETWORK SERVICE` or `LOCAL SERVICE` when that field is present.
2. **A scheduled-task SYSTEM launcher cannot exercise the Schedule service exception.**
   The module's virtual-account path runs a temporary SYSTEM task, then calls
   `LogonUserExW(..., LOGON32_PROVIDER_VIRTUAL)`. That launcher is a task child, not the
   Schedule service process, and its token does not carry the Schedule service SID.
   Relying on any inherited/undocumented service-SID behavior would not be supported.
3. **It is the wrong kind of identity.** `NT TASK\...` is a task-scoped group SID, not a
   passwordless user account. It has no normal account semantics, logon rights, or user
   profile. Using it as `-Identity` would require a separate task-scoped group/ACL feature,
   not adding RID 87 to the virtual-account band.

## Conclusion

Keep RID 87 (`NT TASK\*`) out of `Test-PSLocalSessionVirtualSid` and unsupported by
`-Identity`. The module's error message describes `NT TASK\*` as a task-scoped group SID
derived from a scheduled task's full path and added to that task's process token, not as a
user account.

## References

- Reversed LSASS check: <https://gist.github.com/tyranid/6693b94462dd62b917b063e30717534e>
- Creating your own virtual service accounts:
  <https://www.tiraniddo.dev/2020/10/creating-your-own-virtual-service.html>
- Using `LsaManageSidNameMapping`:
  <https://www.tiraniddo.dev/2020/10/using-lsamanagesidnamemapping-to-add.html>
- Task Scheduler service-account usage:
  <https://www.tiraniddo.dev/2021/06/a-little-more-on-task-schedulers.html>
- Task Security Hardening:
  <https://learn.microsoft.com/en-us/windows/win32/taskschd/task-security-hardening>
- `TASK_PROCESSTOKENSID_TYPE`:
  <https://learn.microsoft.com/en-us/windows/win32/api/taskschd/ne-taskschd-task_processtokensid_type>
- `LogonUserExExW` (`pTokenGroups`):
  <https://learn.microsoft.com/en-us/windows/win32/secauthn/logonuserexexw>
