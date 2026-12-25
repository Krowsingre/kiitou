# Phase 2 plan: applied mapping integrity

**Status:** revised proposal for independent audit (revision 2). No production code has been
written for this phase.
**Builds on:** Phase 1, branch `phase-1-trustworthy-status`, including its remediation pass
(commit `e0fe5a5` and later). This plan assumes Phase 1 is merged first.
**Version when delivered:** 0.9.7.

**What changed since revision 1** (after the audit of `00b1b57`):

| Audit point | Revision 1 | Revision 2 |
|---|---|---|
| 1. DNS result order | Mapped address not first = "Unexpected" | Order is never evidence. Expected among others = **Multiple addresses** (3.2) |
| 2. Independent categories | One badge mixing them ("· Not in Use") | Four independent categories, one summary badge "Profile Active · N issues" (3.5) |
| 3. Result identity and expiry | Not defined | Identity key, expiry, invalidation and obsolete-result rejection (3.3) |
| 4. Own writes | Events ignored during Kiitou's writes | Events deferred, never dropped; a full reconcile after every operation, whatever its outcome (4.2) |
| 5. Watcher failures | Overflow only partly covered | Overflow, deletion and recreation, sleep and resume, lost events, event storms (4.3) |
| 6. Detection time | "Within 5 seconds" unconditionally | Separate normal and fallback targets (4.5) |
| 7. Check cost | 4 at a time, no budget | Bounded, deduplicated, cancellable, incremental, with an overall budget (3.4) |
| 8. Consistent screens | Each page reads the file itself | One background hosts snapshot feeds every affected screen (5) |
| 9. Test cleanup | Restored at the end | Restored in an outer cleanup that runs even when a check fails (10.2) |

## 1. Goal

Phase 1 made Kiitou honest about what it *knows*. Phase 2 closes the gap between three facts that
Phase 1 keeps apart but cannot yet observe continuously:

| Fact | After Phase 1 |
|---|---|
| The address responded when tested | Known (Inspector tests), with freshness and proxy context |
| Kiitou's lines are in the hosts file as applied | Known, but only when the screen refreshes or a button is clicked |
| Which addresses Windows returns for the hostname | **Not checked** |

Phase 2 adds a Windows-resolution check, continuous hosts-file watching, clear in-app notices, and
browser advice worded only as far as the evidence goes.

## 2. Out of scope

- **Automatic connection tests of addresses:** Phase 3, opt-in.
- **Tray or Windows notifications:** Phase 3. Phase 2 notices are inside Kiitou only.
- **Website groups** (Phase 4); **import, onboarding, accessibility and diagnostics export** (Phase 5).
- **Changing browser, secure-DNS, VPN or proxy settings:** never.
- **Putting removed or changed mappings back automatically:** never.
- **Replacing an address automatically:** never.
- **A background Windows service, or permanent administrator rights:** never.

## 3. Windows-resolution check

### 3.1 What it asks

For each hostname in **Kiitou's lines as they are in the hosts file now** (never the profile on
screen, never unsaved edits, never an inactive profile), Kiitou asks the normal system resolver
`System.Net.Dns.GetHostAddressesAsync(hostname, family, token)`, once per address family **that
Kiitou maps for that hostname**. A family Kiitou does not map is not asked about, so an unmanaged
IPv6 answer can never produce a false mismatch for an IPv4-only mapping.

This stays separate from Inspector's DNS discovery, which bypasses the hosts file and cache on
purpose to see what public DNS publishes.

**What the result means, and does not mean.** The API returns the addresses Windows resolves the
name to. It does not show which address any program then connects to. Kiitou therefore reports what
Windows *returned*, never what a program *used*, and never infers use from the order of the answer.

### 3.2 Outcomes

| Outcome | Shown as | Meaning |
|---|---|---|
| `Matches` | Matches | Windows returned exactly the mapped address and nothing else for that family. |
| `MultipleAddresses` | Multiple addresses | The mapped address is among the answers, with others. Order is shown for information only. |
| `Mismatch` | Resolution mismatch | Windows returned addresses, none of them the mapped one. |
| `NoAddress` | No address returned | The lookup succeeded with no address for that family. |
| `Unavailable` | Check unavailable | The lookup failed: resolver error, the DNS Client stopped, or the per-lookup timeout. |
| `NotChecked` | Not checked | No check has been made for the current mapping. |
| `Outdated` | Check outdated | A check exists for this mapping but has expired (3.3). |

Only `Mismatch` counts as an issue that a mapping is overridden. `MultipleAddresses`, `NoAddress`
and `Unavailable` are shown as findings worth attention, with their own wording, not as failures.
An unfinished check is `NotChecked`, never `Unavailable`.

### 3.3 Identity, expiry, invalidation and obsolete results

Each result is stored in memory (never in settings) under an identity key:

```text
ResolutionKey
  Hostname          normalised
  Family            IPv4 | IPv6
  ExpectedAddress   the address in Kiitou's line
  MappingRevision   the hash of Kiitou's lines in the snapshot the check was started from
  NetworkContext    an identifier of the active network connection(s) when the check started
ResolutionResult
  Key, Outcome, Returned addresses (in the order Windows gave them), CheckedUtc, Error
```

- **Expiry:** a result older than **10 minutes** shows as `Outdated`. Resolution changes quickly
  (DNS cache, VPN reconnects), so this is much shorter than the 7 days used for address tests.
- **Invalidation:** every result whose key no longer matches is dropped at once when:
  a profile is applied, disabled, reapplied, restored or adopted; an address or hostname changes;
  the hosts file changes in any way that alters Kiitou's lines or a conflicting line; the network
  context changes (connected, disconnected, VPN up or down: `NetworkChange` events); the computer
  resumes from sleep.
- **Obsolete-result rejection:** every check carries the key it was started with. When it
  finishes, its result is kept only if that key is still current (same mapping revision, same
  expected address, same network context). Otherwise it is discarded. A late result from Profile A
  can therefore never be shown against Profile B.

### 3.4 When it runs, and what it costs

**Runs:**
- automatically right after Kiitou completes an Apply, Reapply, Apply Changes, Restore or Adopt
  (after the DNS cache is cleared);
- automatically after a watched change that alters Kiitou's lines or a conflicting line, for the
  affected hostnames only;
- when asked: **Recheck Windows** in Inspector (selected website) and on the Hosts File page (all).

It never runs on a timer, at startup, or when a page redraws, and nothing runs while nothing is
applied.

**Bounded:**
- **Deduplicated:** one lookup per (hostname, family) per pass, however many profiles or lines
  mention it.
- **Concurrency:** at most 4 lookups at once. **Per-lookup timeout:** 2 seconds.
- **Overall budget:** a pass stops starting new lookups after 20 seconds; what is left is
  `NotChecked`, with "Check stopped after 20 seconds: N not checked" and a Recheck button.
- **Cancellable:** a Cancel button while a pass runs, and a newer pass cancels an older one.
- **Incremental:** results appear one by one as they arrive; the summary updates as it goes.
- **Never on the window's thread.**

For scale (timeout-bound worst case, every lookup timing out): 100 lookups at 4 at a time would
need 50 seconds, so the 20-second budget stops it at about 40 checked and 60 not checked. In normal
use, hosts-file names are answered locally in milliseconds.

**Privacy:** lookups go to the computer's own resolver. Names covered by the hosts file are answered
locally, but Windows may forward a lookup to the configured DNS server when it can't answer it
locally (for example, when Kiitou's line has been removed). Settings › System says so next to the
setting. No third-party service, reputation check, location lookup or connection to the address is
involved, and nothing is written to settings or the test log.

### 3.5 Four independent categories

Kiitou keeps four separate answers. None overwrites another:

| Category | Question | Source |
|---|---|---|
| **Profile** | Are Kiitou's intended lines in the hosts file? | Phase 1 state (Active, Changes Pending, Modified, …) |
| **Address health** | Did the assigned addresses pass their tests? | Phase 1 website status |
| **Windows resolution** | Which addresses did Windows return? | This section |
| **File integrity** | Have Kiitou's lines or markers changed unexpectedly, or does another line conflict? | Phase 1 status, plus the watcher |

**Header badge** (one summary, colour from the worst category):

| Situation | Badge |
|---|---|
| Applied, no issue in any category | Profile Active (green) |
| Applied, N issues across categories | Profile Active · N issues (amber; red if any is a failure) |
| Kiitou's lines changed outside Kiitou | Profile Modified (amber), as in Phase 1 |
| The file can't be read | Hosts File Unavailable (red), as in Phase 1 |

Clicking the badge's info link opens a short list grouped by category, for example
"Windows resolution: 1 resolution mismatch · Address health: 2 untested". This replaces the
Phase 1 "· Conflict" and "· Altered" suffixes with a count, so a new category never needs another
badge.

**Where details show:** Inspector (selected website), the Hosts File page (all), and the post-apply
footer: "Windows returned the mapped address for all 12 names." or "Windows: 11 match, 1 resolution
mismatch. See Hosts File."

## 4. Hosts-file watching

### 4.1 Mechanism

A new `HostsWatcher` in `Kiitou.Core/Hosts/`, started with the window and stopped with it:

- A `FileSystemWatcher` on the hosts file's folder, filter `hosts`, for Changed, Created, Deleted
  and Renamed (catches replace-by-rename, which Kiitou and many tools use).
- **Debounce:** events are collected until 500 ms pass with no new event, then one reconcile runs.
- **Bounded during storms:** if events keep arriving, a reconcile is forced every 2 seconds anyway,
  so continuous writes can't postpone detection indefinitely.
- **One at a time:** a change during a reconcile marks one more as needed; never more than one queued.

### 4.2 Kiitou's own operations

Events during Kiitou's own write are **deferred, never dropped**:

1. While an operation runs, events only set a "changed during operation" flag.
2. When the operation ends, **whatever its outcome** (succeeded, failed, refused, cancelled at the
   administrator prompt, unverified or unknown), Kiitou runs a full reconcile from a fresh read.
3. The reconcile compares Kiitou's lines with Phase 1's confirmed record and pending-write note,
   not the whole-file hash alone. A change that exactly matches Kiitou's own pending write is
   settled by Phase 1's rules. Anything else, including another program's edit made during
   Kiitou's write, is reported like any outside change.

### 4.3 Failures and lost events

| Situation | Handling |
|---|---|
| Watcher buffer overflow (`Error` event) | Full reconcile at once; the watcher is recreated. |
| Watcher stops or its folder is unavailable | Recreated with retries at 1, 5 and 30 seconds, then every 60 seconds; the fallback poll continues. |
| Hosts file deleted | Reconcile reports it (Phase 1 reads a missing file as empty, so this shows as mappings removed); watching continues on the folder, so recreation is seen. |
| Hosts file recreated or replaced | Treated as the content it ends with. |
| Computer resumes from sleep (`PowerModeChanged`) | Watcher recreated, then a full reconcile, and Windows results invalidated. |
| Events lost silently | The fallback poll (4.4) catches the change. |

### 4.4 Fallback poll

Every **60 seconds** while Kiitou is open, the file is **read and hashed in full** (capped by the
existing 5 MB limit) and compared with the last snapshot. Size and modification time are not used to
decide, so a same-size edit with a preserved timestamp is still caught. This is one small read per
minute.

### 4.5 Detection targets (measured separately)

| Path | Target |
|---|---|
| **Normal:** the watcher delivers the event | Detected and shown within **5 seconds** (debounce 0.5 s plus read and reconcile) |
| **Storm:** continuous writes | Detected within **2.5 seconds** of the first event, then at least every 2 seconds |
| **Fallback:** an event was lost | Detected at the next poll: within **65 seconds** |
| **Watcher failure or resume from sleep** | Immediate full reconcile, then normal |

### 4.6 Notices

A strip under the header, in the warning colour (the user chose this over a footer-only line after
seeing both mocked up on a real screenshot).

**Layout:** the strip sits at the top of the page area, aligned with the page's left and right edges
(the sidebar does not move), with the same 12 px gap above and below as the rest of the page; the page
content moves down to make room, and the list becomes that much shorter. Height 28 px, rounded
corners, amber outline on a faint amber fill. Left: the warning icon, the message in semibold, then the
detail in muted text (for example "media.example.com now maps to 151.101.65.70"). Right: **Review**
(accent button) where the table below offers it, **Details** (normal button), and a dismiss **×**.
The layout check covers the strip at the fixed window size with the longest message.

 **Dismissing hides the strip only: the issue stays
visible in the badge count and on the Hosts File page until it is resolved.** Only the latest notice
is shown; nothing piles up. If Kiitou is in the tray, the notice waits until it is opened.

| Condition | Notice | Buttons |
|---|---|---|
| Unrelated lines added or changed | none | |
| Some of Kiitou's lines removed | "N applied mappings were removed from the hosts file outside Kiitou." | Review · Details |
| All of Kiitou's lines removed | "The applied profile was removed from the hosts file outside Kiitou." | Review · Details |
| One of Kiitou's addresses changed | "An applied address was changed outside Kiitou." | Review · Details |
| A new line maps an applied hostname elsewhere | "A new hosts entry maps example.com to a different address. Windows may use the other address." | Details |
| Windows check found a mismatch | "Windows returned a different address for 1 applied website." | Details |
| The file can't be read | "Kiitou can't read the hosts file right now." | Details |

- **Review** opens the Phase 1 choice window (Reapply Profile, Disable Profile, or Use a matching
  profile), bound to the snapshot the user reviewed.
- **Never names a program** as the cause, and **never reapplies by itself**.

## 5. One hosts snapshot for every screen

Today `RefreshAll()` reads the hosts file on the window's thread, and pages read it separately. In
Phase 2:

- A single `HostsMonitor` (in the session) owns the **current snapshot**: the bytes and hash read
  once, the Phase 1 `HostsStatus` computed from it, and the Windows results for its mapping
  revision.
- It is produced **in the background**: by the watcher, the fallback poll, the end of each
  operation, or an explicit refresh. Each new snapshot is posted to the window once.
- **Every screen draws from that one snapshot:** header, badge, Home, Profiles, Hosts File page,
  Inspector. No page reads the file itself, so two parts of the window can't disagree.
- Buttons that write still bind to the hash of the snapshot the user saw (Phase 1), and still
  re-read immediately before acting.

## 6. Browser advice

- After applying, when every Windows result is `Matches`: "Applied. If a website still opens the
  old address, restart your browser."
- When a result is anything else, the message is about Windows, not the browser.
- A short paragraph in Inspector explains that a browser may use its own resolver or a proxy, so a
  correct Windows result is not a guarantee of what the browser does. It names no browser and gives
  no settings advice.

## 7. Files and functions affected

| File | Change |
|---|---|
| `Kiitou.Core/Network/SystemResolver.cs` (new) | `ISystemResolver` over `Dns.GetHostAddressesAsync` per family, with timeout and cancellation. Injectable. |
| `Kiitou.Core/Verification/ResolutionCheck.cs` (new) | `ResolutionKey`, `ResolutionResult`, `ResolutionOutcome`, comparison rules (3.2), expiry (3.3). |
| `Kiitou.Core/Verification/ResolutionChecker.cs` (new) | Deduplication, concurrency limit, budget, cancellation, incremental reporting, obsolete-result rejection. |
| `Kiitou.Core/Hosts/HostsWatcher.cs` (new) | Folder watcher, debounce, storm bound, deferral during operations, recreation, fallback poll. Clock, events and file reads injectable. |
| `Kiitou.Core/Session/HostsMonitor.cs` (new) | The single background snapshot (5), change classification for notices (4.6), invalidation triggers (3.3). |
| `Kiitou.Core/Session/KiitouSession.cs` | Operations report start and end to the monitor; `HostsStatus` gains the category summary. |
| `Kiitou/MainWindow*.cs`, `MainWindow.xaml` | Draw from the snapshot only; notice strip; badge count and its category list; Recheck and Cancel; network and power events; footer wording. |
| `Kiitou/MainWindow.LayoutCheck.cs` | Notice strip and badge list added to the layout and spacing rules. |
| `.github/scripts/ui-tour.ps1` | Section 10.2 steps; outer cleanup. |
| `docs/AMENDMENTS.md` | Phase 2 entry. |

## 8. Settings and migration

- No new saved data: Windows results, snapshots and notices are in memory only. The schema stays
  at Phase 1's version.
- One new setting, `Settings.WatchHostsFile`, **on by default**, in Settings › System: "Watch the
  hosts file for changes while Kiitou is open". A missing value reads as on. With it off, no watcher
  or poll runs; manual refresh and Recheck still work.
- Phase 1 settings load unchanged.

## 9. Risks

| Risk | Handling |
|---|---|
| DNS Client service disabled | Every lookup is `Unavailable`, clearly worded; nothing else changes. |
| VPN or security product changes resolution | Shown as `Mismatch` or `MultipleAddresses` with the returned addresses; network change invalidates older results. |
| Windows cache keeps an old answer after an outside edit | Kiitou can't clear the cache without administrator rights outside an operation, so a stale answer may show as `Mismatch`, with a hint that reapplying clears the cache. |
| Antivirus locks the file briefly | The monitor retries the read 3 times over 1 second before showing "can't read". |
| Large profile | Section 3.4 bounds; the UI stays responsive (10.1 measures it). |

## 10. Tests

### 10.1 Automated (temporary files, fake resolver, fake clock; never the real hosts file)

**Resolution:**
- Each outcome in 3.2. In particular: expected address returned second gives `MultipleAddresses`,
  not a mismatch; expected address returned alone gives `Matches`; none of the answers expected gives
  `Mismatch`; a timeout gives `Unavailable`; an unfinished pass gives `NotChecked`.
- IPv4 mapped and IPv6 unmanaged: the IPv6 answer is never asked about and never reported.
- Only the current hosts lines are checked; unsaved edits and inactive profiles are not.
- Expiry after 10 minutes gives `Outdated`.
- **Obsolete result:** the profile changes while a lookup is in flight; its result is discarded.
- Network change and resume invalidate results.
- Deduplication: the same hostname in many lines gives one lookup per family.
- Budget and cancellation: 500 mapped addresses with a resolver that never answers. The pass stops at
  the budget, the rest are `NotChecked`, cancellation is honoured, and the caller thread is never
  blocked (measured: the calling thread returns within 50 ms).

**Watcher:**
- Events within 500 ms give one reconcile; a storm gives one every 2 seconds at most and at least.
- An outside edit made **during** Kiitou's own write is detected after the operation.
- A full reconcile follows every operation outcome: success, failure, refusal, cancellation,
  unverified, unknown.
- Buffer-overflow error leads to an immediate reconcile and recreation.
- Delete then recreate is detected, and watching continues.
- Resume from sleep leads to recreation and reconcile.
- **Lost event:** with events suppressed, a **same-size edit with the timestamp restored** is still
  caught by the fallback poll.
- Nothing is ever written to the hosts file by the watcher (byte comparison after each case).

**Screens:**
- One snapshot drives every page: after a change, header, Home and Hosts File page show the same
  state from the same hash.
- `WatchHostsFile` off: no watcher or poll is created.

### 10.2 On GitHub's Windows machine (UI tour, elevated runner)

The whole end-to-end section runs inside an outer `try/finally` that restores the runner's original
hosts file byte for byte and stops Kiitou, **even when a check fails part way**. (Phase 1's
remediation already added this; Phase 2 keeps it for every new step.)

- After applying: the footer reports the Windows check, and one hostname is confirmed through the
  system resolver.
- Outside removal with Kiitou open and no clicks: the notice appears within the normal target, and
  the badge changes.
- Outside conflict: the notice appears; the badge reads "Profile Active · N issues". The Windows
  outcome the runner produces is printed rather than assumed.
- Unrelated line: no notice.
- No automatic reapply: the file after each step is exactly what the tour wrote.
- Layout check includes the notice strip; screenshots of each state.

### 10.3 On your PC (manual)

- Apply a profile and see the Windows check in the footer.
- With Kiitou open, remove one Kiitou line in Notepad (run as administrator); the notice should
  appear within a few seconds.
- If Microsoft Defender's hosts-file protection removes lines, Kiitou reports it and does not fight
  it.

## 11. Done when

- Each of the four categories is shown separately, and the badge count covers all of them.
- No result from an older mapping, profile or network is ever shown as current.
- Changes are noticed within the targets in 4.5, measured separately per path.
- Unrelated edits produce no notice, and nothing is reapplied or replaced without a click.
- No network traffic other than local resolver lookups at the moments in 3.4.
- No hosts-file read on the window's thread; every page draws from one snapshot.
- All existing and new tests pass; the UI tour passes and always restores the runner's hosts file.
- Phase 1 settings load with nothing lost.

## 12. Decisions

Taken from the audit's recommendations, unless you say otherwise:

| Decision | Choice |
|---|---|
| Hosts-file watching | On by default |
| Windows checks | Automatic after Kiitou's operations and after relevant outside changes, plus manual Recheck |
| Outside changes | Notify; never overwrite |
| A conflicting line | Profile stays Active, counted as an issue |
| A resolution mismatch | Shown as "Resolution mismatch" |
| Notices | Dismissible; the issue stays visible until resolved |
| Automatic reapply or address replacement | Never |

| Where notices appear | A strip under the header (chosen by the user on 2026-12-25, over a footer-only line) |

There are no open questions.
