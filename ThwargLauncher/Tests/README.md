# Launcher regression checks

Build `ThwargLauncher.sln` with Visual Studio MSBuild after restoring the packages listed in both projects. Run these commands from the solution directory in PowerShell.

```powershell
.\Tests\Run.ps1 -Configuration Debug
.\Tests\Run.ps1 -Configuration Release
```

Each run compiles a 32-bit test executable under `ThwargLauncher\obj`. It uses synthetic accounts, redirects the launcher's data directory to a fresh folder, and starts a copy of itself to inspect the arguments received by a Windows process. A second check models the retail client's handling of double quotes and spaces. The suite does not start Asheron's Call, inject Decal, contact a game server, or reserve a URL.

## Client recovery

`RecoveryTests.cs` exercises Auto Relaunch with isolated child processes and the normal profile launch queue. It creates an off-screen Windows dialog with the retail connection timeout text, checks a different error in another process, and simulates heartbeat timestamps and sustained window hangs. The suite verifies both current and legacy heartbeat formats.

- In Advanced View, enable **Auto Relaunch** and leave **Never Kill Clients** unchecked to recover a failed client. Only advanced launches started by that launcher instance qualify for automatic termination.
- A missing login response or a stalled heartbeat leaves the process reserved. Recovery requires a repeated connection timeout dialog, 30 seconds of observed window nonresponse with a missing or expired heartbeat, or two distinct offline heartbeats beyond the configured interaction timeout for an in-world character. The offline check requires an actual character name. Both filter generations may send the requested name before login finishes.
- When testing manually, leave one client healthy and interrupt the other client's connection. Verify that only the failed process exits, its selected account and server reappear once in the queue, and the healthy client keeps its process ID. Repeat with **Never Kill Clients** checked to verify both clients stay open.

## Log cleanup

The startup reminder combines inactive ThwargLauncher and ThwargFilter logs last updated more than 48 hours ago. Choose **No** to keep them and check **Don’t ask again at startup** to disable reminders. The **Log** window lets you re-enable reminders or review the same files with **Purge Logs**. Only **Yes** authorizes permanent deletion.

`LogCleanupTests.cs` checks the age boundary, combined sizes, opt-out, and preservation of active, unrelated, newly added, changed and locked files in isolated folders. It covers custom log names reported by live filters, a conflicting `PID` environment variable, and replacements with the original size and timestamps. An off-screen WPF test confirms a manual purge while the launcher's current log is locked and verifies that logging resumes once the lock clears.

Cleanup checks live process IDs and reported log names both before the prompt and after confirmation. It defers deletion if a live filter's log path cannot be verified. Windows must supply a file identity and allow deletion through the verified handle. Unsupported or changed files are skipped.

## Updates and installation

Run `..\Installer\Build-Release.ps1 -TestOnly` from this folder in PowerShell 7.2 or newer on Windows. See the [release guide](../Installer/README.md) for prerequisites and fixture details. This also checks the signing fingerprint, an unrelated signer, changed installer bytes, rejected and canceled saves, a profile locked for writing, the inherited installer lock, cache cleanup, client exit and the 7.4 settings migration. All credentials are synthetic. The upgrade test checks the original updater locally and uses isolated per-user MSI identities. It also loads a copy of the original ThwargFilter DLL to verify command delivery and acknowledgements in both directions. To run this check without installing anything, pass `-LegacyFilter` and the path of the original DLL to `Run.ps1`.

## Compatibility

- The account reader accepts existing Version 2 files and the legacy comma-delimited migration input. Profile serialization still uses `VER-3.0`. Account, profile, server and login command replacements keep the preceding file as a sibling `.bak`. A backup of a plaintext file still contains plaintext.
- If another launcher or editor changes Accounts.txt after loading, close the stale dialog and reload before retrying. A successful rename moves the active profile's selections to the new account name. A failed profile write keeps the edited rows open and blocks switching until saving succeeds.
- Downloaded server lists cannot supply client executable overrides. Locally saved overrides remain valid. Import preserves the profile's exact server spelling when there is a unique match.
- Starting in 7.5.2, launcher instances coordinate through Windows named objects for the full preferences path. Ordinary launches run in parallel. A custom launch waits for all ordinary launches to finish, then holds the mutex until it restores the original settings. If a launcher exits mid-swap, the next launch restores the original INI or its prior absence and preserves interrupted edits.
- The launcher leaves old preference lock files untouched. Close older launcher copies before running 7.5.2 concurrently because 7.5.0 and 7.5.1 use a different synchronization mechanism. Ordinary launches need no writes to Documents unless a recovery or migration is pending.
- On the first launch with a 7.4 UserPreferences_base.ini, the launcher restores that base and keeps the preceding INI as UserPreferences.ini.pre-upgrade. Keep that backup in place to prevent another migration.
- Add Users defaults to Windows protection for new passwords. Edit Users lets you choose protection per account. Older launchers and other Windows users cannot decrypt those passwords. Clear **Protect with Windows** before saving if an older launcher must read the password. That stores it in plaintext. Simple View's **Remember password** uses Windows protection.
- ACE and GDLE still require credentials on the client command line. Spaces are preserved, including leading and trailing spaces. Literal double quotes and line breaks cannot be represented by the supported client syntax.
- The filter retains the 1.x file names and version family. A second request keyed by process ID and start time supports custom server names. Use the reported server name with an older filter. Install both updated components for full timestamp precision and messages containing both kinds of quotes or line breaks.

- If an account file contains damaged rows, the launcher lists the line numbers and allows the other logins to launch. Repair the source and reload it to enable account edits and profile saves. A failed profile read blocks automatic and manual profile launches until the profile loads successfully.
- Reconnecting to the same process restores unacknowledged commands. The reader waits for a later sender snapshot before acknowledging a whole second of legacy commands. The updated command reader counts repeated commands within a 1.2 timestamp and saves the receive position under `Running` in a `.receipt` file. It records process start ticks, the last timestamp and a count. An updated sender warns before sending mixed quotes or line breaks to a peer that has yet to advertise format 1.3.

## Account, profile and reconnect regressions

| Findings | Test | What it verifies |
| --- | --- | --- |
| 1, 3, 4 | `TestCommittedEdits` | Apply a password change, deletion and rename together, hold the profile open, and verify the retry queue. Check that an independent Simple login survives switching views. |
| 2 | `TestConcurrentProfiles` | Save competing selections in two launcher instances. A conflict stops the action and saves local selections under a separate Recovered profile. The other file and its backup stay intact. |
| 5 | `TestLockedPreferenceRestore` | Keep the INI open after launch, retry while locked, then release it. Check both existing and absent defaults. Recovery saves the displaced file with an `.interrupted-` suffix. |
| 6 | `TestServerMigration` | Import one catalog server referenced by profiles with different capitalization. Verify the original keys and selections after saving. |
| 7 | `TestProtocolTransition`, `TestInstalledFilter` | Resume a 1.2 batch on 1.3, including identical messages. Verify that only unseen commands arrive and the original filter can parse the recovered file. |
| 8 | `TestIdleChannel` | Negotiate a current peer after two idle hours. Ignore expired commands, acknowledgements and snapshots from earlier processes. |

## Earlier nine regression checks

| Findings | Test | What it verifies |
| --- | --- | --- |
| 1, 6 | `TestServerMigration` | Read the same XML as a local list and a downloaded catalog. Check local overrides, exact profile spelling and ambiguous matches. |
| 2, 9 | `TestPreferenceIsolation`, `TestAbandonedPreferences`, `TestPreferenceLockLocation` | Restore the 7.4 base once, overlap readers, serialize swaps, cancel waits, and recover after reader and writer processes exit abruptly without relying on a lock file. |
| 3, 4 | `TestAccountConflictsAndRename` | Reject stale writes after a password change, addition or removal. Apply a fresh rename, reload and check the active profile. |
| 5 | `TestReloadAndChooser` | Hold a profile open for reading, try to reload, switch and close, then release it and retry the save. |
| 7, 8 | `TestChannelReconnect`, `TestInstalledFilter` | Recover pending commands before a reconnect announcement and delay acknowledgement until the legacy sender publishes the whole second. |

## Follow-up compatibility review

`CompatibilityTests.cs` runs alongside `RegressionTests.cs` in both configurations.

| Findings | Regression checks |
| --- | --- |
| 1, 2, 6, 7 | Lock a profile during save and reload. Replace credentials, damage a protected row, interrupt migration and dismiss the profile chooser after edits. Verify saved selections, queue contents and recovery. |
| 3, 4, 8, 12 | Build a queue before the timer runs, rediscover a renamed executable with each override, distinguish startup failures from confirmed exits and serialize case-only collisions on Windows. |
| 5 | Import a partial catalog, delete a server and retry with the missing entry. |
| 9, 10 | Exercise both directions with 1.2 snapshots, same-second messages, repeated text, receiver restarts, PID reuse, acknowledgements and unsupported messages. Check the 1.3 extension after negotiation. |
| 11 | Measure the Simple View content grid at two sizes. Check that Remember password and Browse Servers are separate and can receive keyboard and pointer input. |

## Original release checks by review finding

| Findings | Automated checks | Additional checks with an installed client |
| --- | --- | --- |
| 1, 2, 13, 14, 16, 32 | Broken cache, failed save, backups, staged password edits, deleted users, Simple View refresh, protected logins, command logging and wait times | Reopen both views after editing an account. Check that closing the editor without Apply discards edits. |
| 3, 4, 7, 18, 19, 21, 24, 25 | Delayed worker completion, cancellation, request and response identity, timeout, PID reuse, preference restoration, character changes and channel replacement | Launch two clients with different preference files. Check F5 during startup, a custom server label, character changes, crash recovery and intentional shutdown. |
| 5, 22, 23, 26, 27, 28 | Rapid concurrent messages, acknowledgments, locked file retry, quote handling, legacy input, malformed commands and global versus character queues | Broadcast in both directions through Decal. Try `/tf alcg` and `/tf alc` and verify their destinations after login. |
| 6, 29, 30, 31 | Invalid saved port, polling cancellation, packet length and type, inactive and shutdown server round trips | Close during a pending status probe. Check status against a known online realm. |
| 10, 11, 12, 15, 17, 20, 33 | Profile round trip and reset, hidden selections and client path precedence | Dismiss Profiles after changing a selection. Restart after importing a profile server. Try `-AutoLaunchOnStart true` and `-AutoLaunchOnStart false`. Check Open Logs. |
| 8, 9, 34 | Separate build checks | Build Release before Debug in a fresh source tree. Compare the filter DLL, config and Newtonsoft.Json in each project's output. Check the installer inputs. Build the standalone reservation utility separately. |
