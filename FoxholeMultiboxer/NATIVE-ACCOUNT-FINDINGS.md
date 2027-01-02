# Native Windows account implementation and findings

## Native Steam isolation and launch flow

Each native account starts Steam from its own directory under
`C:\\ProgramData\\FoxholeMultiboxerV2\\SteamInstances\\<account-id>`.
Only the initial Steam executable is copied. Steam bootstraps its client files
into that directory. Its `steamapps` directory is a junction to the configured
Foxhole library, so game files remain shared while Steam userdata, login state,
and caches stay under the native Windows profile. Each client uses a stable,
account-specific `-master_ipc_name_override` value.

On 2026-12-19, a live native client repeatedly failed to create Steam's
`SteamController_Master_mem` mapping and related controller IPC objects with
Windows error 5 (access denied); Steam then restarted `steamwebhelper` every
10 seconds. The 2026-12-22 retest showed that `-nojoy` does not suppress these
Steam-side IPC failures: the arguments contained `-nojoy` while account 8's
WebHelper still logged the mapping errors and restarted repeatedly.

The same retest found `RTSSHooks64.dll` loaded in the native Steam clients,
Steam WebHelpers, and Foxhole. With the RTSS server stopped, a fresh launch
settled after its initial WebHelper restarts and both account 7 and account 8
had live `War-Win64-Shipping.exe` processes at the same time. Account 7's game
remained alive during account 8's launch. This is strong evidence that RTSS is
the trigger in this setup.

Native Steam launch requires RTSS per-app profiles to disable hooking for
`steam.exe` and `steamwebhelper.exe`. When RTSS is detected and the user has
not completed the fix, startup offers to run it. Choosing not now leaves
native Steam launches blocked until the Settings **Run RTSS fix now** button
succeeds. The fix verifies and, if needed, repairs exclusions through the
elevated helper. Native launches also check the actual profiles. If approval
is canceled or a change cannot be verified, a native Steam launch is blocked.
Existing profile files are backed up before changes, and Foxhole's RTSS
profile is left unchanged. Existing Steam clients need to be restarted after
the profile update to load the exclusions. RTSS is skipped when it is not
installed.

For a Foxhole launch, Foxhole Multiboxer 2.0 follows BitCraft Preview's restart sequence. It runs
`taskkill.exe` as the target Windows account with `/F /T`, filtering for that
account's `steam.exe` and `War-Win64-Shipping.exe`; waits for those processes to
exit; waits for `HKEY_USERS\\<SID>` to disappear; and starts the isolated Steam
copy with its IPC override. Once that client is signed in, Foxhole Multiboxer 2.0 launches a short
helper under the same Windows account with `-silent -applaunch 505460` and the
`steam_master_ipc_name_override` environment variable. The helper omits
`-master_ipc_name_override` from its command line: passing it there starts a
second Steam master, which signs in again and replaces the running client's
session. The forwarding environment is built from the selected account's
registered Windows profile and includes that account's stable IPC name. Foxhole Multiboxer 2.0
then verifies a responsive Foxhole process owned by the selected SID. A
per-account semaphore prevents concurrent requests from racing profile teardown
or starting duplicate clients. The launcher does not consult Steam's shared
machine-wide `SteamPID` value. Launching Foxhole intentionally restarts that
account's current Steam and Foxhole processes.

For first sign-in, launch Steam, sign in through its UI, complete Steam Guard if
requested, choose the remember-login option, then close Steam normally once so
it saves the session. The Foxhole path is used to validate the executable and
resolve the shared `steamapps` folder; the game executable itself is not started
directly.

Prior live trials recorded two Foxhole windows under different Windows users
with the shared library. Those trials do not verify the current restart flow,
Steam Guard, long-term WebHelper health, or Foxhole login.

## 2026-12-24 live launch routing retest

The direct Shipping-executable experiment did create game processes owned by
the selected native users, but Foxhole's own `War.log` recorded `Game
restarting within Steam client, exiting`. The earlier launcher then started a
second Steam master using `-master_ipc_name_override` on a helper command line;
Steam signed in again and replaced the session. Omitting the command-line
override alone also failed to forward the launch request. The fix combines a
helper process under the selected Windows account with its IPC name in a custom
environment block based on that account's registered profile.

The corrected route passed a live retest. Accounts 7 and 8 each reached stable
Foxhole windows under their respective Windows SIDs (`FMB_25F6470AA25F` and
`FMB_8F005C0097C4`), each with one managed Steam process; the primary Steam
process remained alive. Account 8 was clicked through the start screen and
Deploy and reached the in-world training area. Account 7 remained in-world.
The app log recorded account 8's game process becoming responsive and stable
before launch completion. This verifies two simultaneous Windows-user game
processes and successful in-game connection on this machine.

The implementation follows [BitCraft Preview native setup](https://github.com/KaiEKum/bitcraft-preview/blob/main/bitcraft_preview/native/setup_service.py)
and its [account launch/restart flow](https://github.com/KaiEKum/bitcraft-preview/blob/main/bitcraft_preview/native/process_control.py),
and uses the same process-creation API documented by Microsoft for starting a
process under a user's credentials with their profile loaded.

## WebHelper diagnostics

Prior tests found over 6,000 `Out of thread local storage!` entries in an
isolated client's WebHelper log. The current live retest also found RTSS hooks
in Steam, WebHelper, and Foxhole while the WebHelper restart loop recurred.
Stopping the RTSS server allowed a fresh second-account Steam and Foxhole
launch while the first Foxhole remained running. Automatic exclusion repair
and per-account restart enforcement now run on native Steam launches; fresh
live validation with RTSS running remains necessary.

The previous launcher used TLS log counts and the machine-wide Steam
`SteamPID` as launch gates. The TLS check was a symptom-based heuristic, and
the machine-wide PID cannot reliably identify one of several Steam clients.
Both launch gates have been removed. Those logs remain useful diagnostics, but
no longer prevent a launch.

## Managed account lifecycle

Foxhole Multiboxer 2.0 has a **Create native user** action on the Accounts/Dashboard toolbar. It
creates one local standard Windows user for a Foxhole Multiboxer 2.0 game account. The application
generates a random local username and strong random password, uses an on-demand
elevated helper for `NetUserAdd`, saves the password in the current user's
Windows Credential Manager, and records the created user's SID in Foxhole Multiboxer 2.0
configuration. A Foxhole Multiboxer 2.0/account ownership comment is written to the local account.

Creation asks for administrator approval at the point of action. Before changing
Windows, Foxhole Multiboxer 2.0 saves the account recovery record and its generated credential. If
setup is interrupted after the Windows user is created, the row remains
available; Foxhole Multiboxer 2.0 can recover its SID only when the generated name, Windows comment,
and machine registry marker match. The helper secret is sent through a
short-lived named pipe whose ACL permits only the initiating Windows user and
Administrators. No password appears in a command line, launch argument, config
file, or application log. Normal launching does not require administrator
elevation.

Removing a Foxhole Multiboxer 2.0-created account opens an itemized review before any system change.
The review displays the local Windows username, SID, registered profile path,
estimated profile size, and detected processes. Foxhole Multiboxer 2.0 blocks removal while that
user's processes run or its profile hive is loaded, requires typing the exact
generated username, then asks Windows for administrator approval. The elevated
helper rechecks the generated name, exact SID, Windows comment marker, and Foxhole Multiboxer 2.0
machine-registry marker before removing the account and its registered profile.
If cleanup fails, the Foxhole Multiboxer 2.0 record and ownership marker remain for safe retry.

Manually configured existing Windows users remain supported for launching, but
Foxhole Multiboxer 2.0 never changes or deletes those Windows accounts or profiles. Their optional
Foxhole Multiboxer 2.0 Credential Manager entry can still be removed with the Foxhole Multiboxer 2.0 account record.
This lifecycle has not been exercised against a live Windows SAM/profile.

## Remaining validation gaps

This live check verified accounts 7 and 8 on this Windows installation. Steam
Guard, concurrent shared-library updates, process shutdown, shared-library
access permissions, cross-user window discovery, and DWM previews still need
validation on other setups.

## Shared storage and profiles

The game library is shared. Each native user's Steam client downloads its own
Steam client files into its private root. Existing measurements of client roots
exclude the shared library. Foxhole Multiboxer 2.0 reads a profile path from the SID-specific
ProfileList registry key. Before deletion it checks that the registered path is
inside the system Users directory, matches the generated username, and is not
the current profile. It uses the Windows profile API rather than recursively
deleting a folder.

## Window and preview boundary

`WindowDiscovery` queries a Foxhole process token and compares its SID to
configured native-user SIDs. If Windows denies the query, the account label
remains blank. DWM thumbnails, minimization/resizing, mixed DPI, and
20-client performance remain unverified with live clients.

## References

- [BitCraft Preview README: native setup and account controls](https://github.com/KaiEKum/bitcraft-preview/blob/main/README.md)
- [BitCraft Preview setup service](https://github.com/KaiEKum/bitcraft-preview/blob/main/bitcraft_preview/native/setup_service.py)
- [BitCraft Preview process launcher](https://github.com/KaiEKum/bitcraft-preview/blob/main/bitcraft_preview/native/process_launcher.py)
- [BitCraft Preview process controller](https://github.com/KaiEKum/bitcraft-preview/blob/main/bitcraft_preview/native/process_control.py)
- [Steam Multibox EasySetup](https://github.com/dreamware-media/steam-multibox-easysetup)
- [Dual Steam](https://github.com/w-rakeeb/dual-steam)
- [CreateProcessWithLogonW](https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-createprocesswithlogonw)
- [NetUserAdd](https://learn.microsoft.com/windows/win32/api/lmaccess/nf-lmaccess-netuseradd)
- [NetUserDel](https://learn.microsoft.com/windows/win32/api/lmaccess/nf-lmaccess-netuserdel)
- [DeleteProfileW](https://learn.microsoft.com/windows/win32/api/userenv/nf-userenv-deleteprofilew)
- [DwmRegisterThumbnail](https://learn.microsoft.com/windows/win32/api/dwmapi/nf-dwmapi-dwmregisterthumbnail)
