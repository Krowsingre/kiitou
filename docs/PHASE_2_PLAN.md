# Phase 2 plan: applied mapping integrity

**Status:** proposal for independent audit. No production code has been written for this phase.
**Builds on:** Phase 1, branch `phase-1-trustworthy-status` at `3caa587` (not yet merged). This plan
assumes Phase 1 is merged first. Where Phase 1 changes after its audit, this plan is updated to match.
**Version when delivered:** 0.9.7.

## 1. Goal

Phase 1 made Kiitou honest about what it *knows*. Phase 2 closes the gap the audit named between
three different facts:

| Fact | Today (after Phase 1) |
|---|---|
| The address responded when tested | Known (Inspector tests) |
| Kiitou's lines are in the hosts file | Known, but only when the screen refreshes |
| Windows actually uses the mapped address | **Not checked** |

Phase 2 adds:

1. **A Windows-resolution check:** asks Windows which addresses it returns for each applied
   hostname, and compares them with the mapping.
2. **Hosts-file watching:** changes to the hosts file are noticed within about a second while
   Kiitou is open, without waiting for a page change or a click.
3. **Clear notices** when applied mappings are removed, changed or overridden, plus non-destructive
   ways to deal with them.
4. **Browser advice** shown only when it applies, and worded accurately.

## 2. Out of scope

These stay in later phases:

- **Automatic connection tests of addresses:** Phase 3, opt-in monitoring.
- **Tray or Windows notifications:** Phase 3. Phase 2 notices are shown inside Kiitou only.
- **Website groups** (Phase 4), and **import, onboarding, accessibility and diagnostics export** (Phase 5).
- **Changing browser settings, secure-DNS settings, VPNs or proxies:** never.
- **Putting removed mappings back automatically:** never.
- **A background Windows service, or running with administrator rights permanently:** never.

## 3. Windows-resolution check

### 3.1 What it asks

For each hostname in **Kiitou's lines as they are in the hosts file now** (not the profile on screen,
not unsaved edits), Kiitou asks Windows for that name's addresses through the normal system resolver:
`System.Net.Dns.GetHostAddressesAsync(hostname, AddressFamily)`, once for IPv4 and once for IPv6. On
Windows this uses the DNS Client, which loads hosts-file entries into its cache. It is the same answer
most programs receive.

This is deliberately separate from Inspector's DNS discovery (`DnsResolver`), which bypasses the
hosts file and the cache to see what public DNS publishes. Neither replaces the other.

### 3.2 Results

A new record per hostname and address family, kept in memory only (never saved to settings):

```text
ResolutionCheck
  Hostname, Family
  Expected        the address in Kiitou's line
  Returned        the addresses Windows returned (may be empty)
  Outcome         Expected | Unexpected | NoAnswer | Unavailable | NotMapped
  CheckedUtc
  Error           message when Unavailable
```

| Outcome | Meaning |
|---|---|
| **Expected** | Windows returned the mapped address (first, or only). |
| **Unexpected** | Windows returned other addresses and not the mapped one. |
| **NoAnswer** | Windows returned nothing for this family. |
| **Unavailable** | The lookup failed: resolver error, timeout (2 s), or the DNS Client stopped. |
| **NotMapped** | Kiitou has no line for this family; nothing to compare. |

When Windows returns several addresses and the mapped one is among them but not first, the outcome
is **Unexpected**, with a reason saying Windows listed another address first. (Hosts entries normally
make the mapped address the only answer, so this is worth knowing.)

### 3.3 When it runs

- **Right after** a successful Apply, Reapply or Apply Changes (after the DNS cache is cleared).
- **When asked:** a new **Check Windows** button in Inspector, for the selected website, and in the
  Hosts File page for all applied mappings.
- **After a watched change to the hosts file** (section 4), for the hostnames whose lines changed.

It never runs on a timer, on startup, or when Home redraws. No checks run while nothing is applied.

### 3.4 Privacy and cost

- The lookup goes to the computer's own resolver. Hostnames covered by the hosts file are answered
  locally. A hostname whose line is missing or overridden may be passed on by Windows to the
  configured DNS server, exactly as any program's lookup would be.
- No third-party service, no reputation check, no location lookup, no connection to the address.
- At most 4 lookups at once; a profile of 50 websites takes at most 100 lookups, typically well under
  a second because they are answered from the hosts file.
- Nothing is written to settings or the test log.

### 3.5 Where it shows

- **After applying:** the footer message adds "Windows uses all N mappings." or "Windows uses 47 of 50
  mappings: see Hosts File." Anything other than all expected also shows one message box listing
  the mismatches, worded as below.
- **Header badge:** an applied profile with any **Unexpected** result shows the amber badge
  "Profile Active · Not in Use", tooltip: "Windows is resolving N of this profile's websites to other
  addresses." (This replaces "· Conflict" when both apply, as the more direct evidence.)
- **Inspector**, in "Why this status", for the selected website:
  "Windows check (2 minutes ago): example.com resolves to 93.184.216.34, as mapped." or
  "Windows check: example.com resolves to 203.0.113.50, not the mapped 93.184.216.34."
- **Hosts File page:** one line per mismatch.

Wording always says "Windows", never "your browser". The rule from the audit holds: a Windows-level
result does not prove what a browser does.

## 4. Hosts-file watching

### 4.1 Mechanism

A new `HostsWatcher` in `Kiitou.Core/Hosts/`, owned by the window while Kiitou is open:

- A `FileSystemWatcher` on the hosts file's folder, filter `hosts`, for Changed, Created, Deleted and
  Renamed. Watching the folder rather than the file catches replacement by rename, which is how
  Kiitou itself and many tools write the file.
- **Debounce:** events are collected for 500 ms after the last one, then one check runs.
- **Missed events:** a light poll every 60 seconds compares the file's size and last-write time, and
  reads it only when either changed. If the watcher raises an error (buffer overflow, folder
  unavailable), it is recreated, with retries at 1, 5 and 30 seconds; the 60-second poll continues
  meanwhile.
- **Kiitou's own writes:** while a hosts operation is in progress, events are ignored. Afterwards the
  file's hash is compared with `LastWrittenSha256`; a match means the change was Kiitou's.
- **No reads on the window's thread.** The check runs in the background and posts the result back.

### 4.2 What a check does

1. Read the file (same reader as today).
2. Compare **Kiitou's lines** with the record of what it applied (Phase 1's `LastAppliedMappings`),
   and recompute conflicts. A whole-file hash difference alone is not treated as a change to Kiitou's
   lines, so unrelated edits cause no notice.
3. Refresh the header, footer and current page with the new state (the same refresh as today).
4. Run the Windows-resolution check for hostnames whose Kiitou line or conflicting line changed.
5. Decide whether a notice is warranted (4.3).

### 4.3 Notices

Shown inside Kiitou only: a strip under the header with the message and up to two buttons, in the
warning colour, dismissable. If Kiitou is hidden in the tray, the notice waits until it is opened.
Only the latest notice is kept; nothing piles up.

| Condition | Notice | Buttons |
|---|---|---|
| Unrelated lines added or changed | none | |
| One or more of Kiitou's lines removed | "N of the applied mappings were removed from the hosts file outside Kiitou." | Reapply Profile · Details |
| All of Kiitou's lines removed | "The applied profile was removed from the hosts file outside Kiitou." | Reapply Profile · Details |
| One of Kiitou's addresses changed | "An applied address was changed outside Kiitou." | Review · Details |
| A new line overrides a mapping | "A new hosts entry maps example.com to a different address. Windows may use it instead." | Details |
| The file can't be read | "Kiitou can't read the hosts file right now." | Details |
| Deleted, then recreated | treated as the content it ends with | |

- **Never blame a program:** wording never names Defender or any other program. Kiitou has no
  reliable evidence of who changed the file.
- **Never reapplies on its own:** a security product removing the lines again would cause a loop,
  and a deliberate edit by the user or an administrator must win.
- **Details** opens the Hosts File page with the difference shown (the same difference text the
  Phase 1 choice window uses).

### 4.4 Resource limits

- No work happens unless the file changes, apart from one size and time check every 60 seconds.
- Reads are capped by the existing 5 MB limit.
- At most one check runs at a time; a change during a check queues one more, never several.

## 5. Browser advice

- After a successful apply where **every Windows check is Expected**, the footer reads:
  "Applied. If a website still opens the old address, restart your browser."
- When a check is **Unexpected** or **Unavailable**, the message is about Windows, not the browser.
- No guesses about Firefox or any browser's secure-DNS setting. A short help paragraph in
  Inspector's "Why this status" explains that a browser can use its own resolver or a proxy, so a
  correct Windows result is not a guarantee. It names no browser and gives no settings advice.

## 6. Non-destructive fixes

None of these act without a click, and each uses the existing Phase 1 paths (backups, expected-hash
check, single administrator prompt, read-back verification):

- **Reapply Profile:** rewrite the saved profile (Phase 1 behaviour).
- **Disable Profile:** remove Kiitou's lines.
- **Show Line:** in the Hosts File page, select the conflicting line in the file view.

Kiitou does not offer to delete or comment out lines it did not write. That remains for the user or
another tool.

## 7. Files and functions affected

| File | Change |
|---|---|
| `Kiitou.Core/Network/SystemResolver.cs` (new) | `ISystemResolver` and implementation over `Dns.GetHostAddressesAsync`, with timeout and family. Injectable for tests. |
| `Kiitou.Core/Verification/ResolutionCheck.cs` (new) | `ResolutionCheck` record, `ResolutionOutcome` enum, and the comparison rules in 3.2. |
| `Kiitou.Core/Hosts/HostsWatcher.cs` (new) | Folder watcher, debounce, poll, restart, own-write suppression. Clock and file-system events injectable for tests. |
| `Kiitou.Core/Session/KiitouSession.cs` | `CheckWindowsAsync(IEnumerable<HostsMapping>)`; latest checks kept in memory; `HostsStatus` gains `ResolutionMismatches`; new `CompareWithRecord()` used by the watcher to classify a change (removed, changed, overridden, unrelated). |
| `Kiitou/MainWindow.xaml` and `.xaml.cs` | Notice strip under the header; watcher start and stop with the window; badge text "Profile Active · Not in Use"; post-apply check and footer wording. |
| `Kiitou/MainWindow.Network.cs` | Inspector "Check Windows" button and result lines. |
| `Kiitou/MainWindow.Hosts.cs` | Mismatch lines, "Check Windows" for all, "Show Line", difference view for Details. |
| `Kiitou/MainWindow.LayoutCheck.cs` | Notice strip added to the layout and spacing rules. |
| `.github/scripts/ui-tour.ps1` | New steps in section 10. |
| `docs/AMENDMENTS.md` | Phase 2 entry. |

## 8. Settings and migration

- **No new saved data.** Windows checks and notices are kept in memory only, so the settings schema
  stays at 3 (Phase 1's) and nothing needs converting.
- **One new setting:** `Settings.WatchHostsFile` (default on), shown in Settings › System as
  "Watch the hosts file for changes while Kiitou is open". A missing value reads as on, so older
  settings need no conversion.

## 9. Compatibility and risks

| Risk | Handling |
|---|---|
| The DNS Client service is disabled | Lookups fail as Unavailable, clearly worded; nothing else changes. |
| A VPN or security product changes name resolution | Shown as Unexpected with the returned addresses. Kiitou does not try to work around it. |
| Watcher events flood during a large edit | Debounce plus one queued check. |
| The hosts folder is redirected or on an unusual path | Uses the existing `HostsFileService.SystemHostsPath`. |
| Antivirus locks the file briefly | The read retries 3 times over 1 second before reporting Unavailable. |
| The Windows cache keeps an old answer after an outside edit | After an outside change, the check runs without clearing the cache (clearing needs administrator rights). A stale answer shows as Unexpected, with a hint that applying again clears the cache. |

## 10. Tests

### 10.1 Automated (temporary files and fake resolvers only; the real hosts file is never touched)

- Comparison rules: every outcome in 3.2, including the mapped address present but not first, empty
  answers, timeouts, and a family with no Kiitou line.
- Only Kiitou's current lines are checked: unsaved edits and inactive profiles are not.
- Watcher, with a fake clock and events:
  - repeated events inside 500 ms give one check;
  - a change during a check queues exactly one more;
  - Kiitou's own write produces no notice;
  - rename-replace and delete-then-create are detected;
  - a watcher error leads to recreation, with the poll catching a change made meanwhile.
- Change classification, with a real temporary file:
  - unrelated edit gives no notice;
  - one line removed, all removed, an address changed and a conflicting line added each give the
    right notice;
  - an unreadable file gives the "can't read" notice.
- Nothing is reapplied automatically in any of those cases (the file is unchanged after each).
- `WatchHostsFile` off: no watcher is created; manual checks still work.
- Settings from 0.9.6 load unchanged.

### 10.2 On GitHub's Windows machine (UI tour, elevated runner, file restored at the end)

- **After applying:** the footer reports the Windows check, and `example.com`'s mapped address is
  confirmed through the system resolver (as the tour already does for one hostname).
- **Outside removal:** while Kiitou is open, the tour removes one of Kiitou's lines with no clicks,
  then checks that the notice appears within 5 seconds and the badge changes.
- **Outside conflict:** an overriding line added makes the notice appear and the badge read
  "Profile Active · Not in Use" or "· Conflict", whichever the runner's resolver produces. Both are
  accepted, and the result is printed.
- **Unrelated line:** adding one produces no notice.
- **No automatic reapply:** the file content after each step is exactly what the tour wrote.
- **Layout check** includes the notice strip.
- Screenshots of each state.

### 10.3 On your PC (manual)

- Apply a profile and see the Windows check in the footer.
- With Kiitou open, edit the hosts file in Notepad (as administrator) and remove one Kiitou line;
  the notice should appear within a few seconds.
- With Microsoft Defender's hosts-file protection, if it triggers, confirm Kiitou reports the
  removal and does not fight it.

## 11. Done when

- No applied mapping that Windows does not use can sit behind a green badge once a check has run.
- A removed or overridden Kiitou line is noticed within 5 seconds while Kiitou is open.
- Unrelated edits produce no notice, and nothing is ever reapplied without a click.
- No network traffic happens other than local resolver lookups at the moments in 3.3.
- All existing tests pass, the new tests pass, and the UI tour passes with screenshots.
- Settings from 0.9.6 load with nothing lost.

## 12. Questions for the user before coding

1. **Watching default:** on (recommended), or off until switched on?
2. **Badge priority:** when a line overrides a mapping, should "Profile Active · Not in Use"
   (Windows evidence) replace "· Conflict" (file evidence), as proposed?
3. **Notice strip:** acceptable as a new element under the header, or should notices use the
   existing footer message line only (smaller, easier to miss)?
