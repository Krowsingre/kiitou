# Phase 3 plan: optional automatic address checks

**Status:** proposed, for review. No code has been written.
**Builds on:** Phase 2, merged in Kiitou 0.9.7 (`3435c9e`).
**Version when delivered:** 0.9.8.

## 1. Goal

After Phase 2, Kiitou knows what is in the hosts file and what Windows returns for it, all the
time it is open. It still only knows whether an applied **address responds** when you test it by
hand in Inspector. An address that worked last week can stop working without Kiitou noticing.

Phase 3 adds an **opt-in** background check of the addresses that are actually applied. It is
deliberately much lighter than the manual test, and it only reports meaningful changes.

| Fact | After Phase 2 | After Phase 3 |
|---|---|---|
| Kiitou's lines are in the hosts file | Watched continuously | Unchanged |
| What Windows returns for them | Checked after operations and outside changes | Also rechecked after sleep and network changes, when automatic checks are on |
| The applied address still responds | Only when tested by hand | Checked every few hours, when switched on |

## 2. Out of scope

- **Website groups** (Phase 4); **import, onboarding, accessibility and diagnostics export** (Phase 5).
- **Replacing an address, or reapplying a profile, automatically:** never.
- **A background Windows service, scheduled task, or starting with Windows:** not in this phase.
  Checks run only while Kiitou is open, in a window or in the notification area.
- **Reputation lookups, public-location lookups and DNS discovery during automatic checks:** never
  by default (section 4.3).
- **Checking unsaved edits, inactive profiles or addresses that are not applied:** never.
- **Changing how manual verification works in Inspector:** unchanged.

## 3. What gets checked

### 3.1 Scope

Only the addresses in Kiitou's managed lines **as they are in the hosts file now**, taken from
Phase 2's single background snapshot (`HostsMonitor`). Not the working profile, not the saved
profile. If the snapshot shows Kiitou's lines were changed outside Kiitou, the lines actually there
are what get checked, because they are what Windows uses.

Nothing is checked when:
- automatic checks are off (the default);
- no profile is applied (no managed lines);
- the hosts file can't be read (no reliable list of what is applied);
- the computer reports no network (4.5).

### 3.2 Identity

Each check is keyed by **normalized hostname + IP address**, plus the network context Phase 2
already tracks. The same hostname and address in several lines is one check. A result is attached
to its key only; a key that is no longer in the hosts file when its result returns is discarded,
as Phase 2 does for Windows-resolution results.

### 3.3 The lightweight check

One check is one direct HTTPS request to the mapped address, using the existing
`HttpsAddressTester`: connect to that exact IP on port 443, TLS with the hostname, then one HTTP
request for `/`, at most 64 KB read, no redirects followed. Nothing else.

| Step of the manual test | Automatic check |
|---|---|
| Connect, TLS with the hostname, HTTP response | Yes |
| DNS lookup and comparison with published addresses | No |
| Reference connection to a published address | No |
| Reputation service (Quad9 or key-based) | No |
| Public-location lookup | No |
| Through the test proxy | **No: always direct** (3.4) |
| Updates the stored assessment (`LastDirectAssessment`) | **No** (3.6) |
| Writes the settings file | No |

The only machine contacted is the website's own server at the address you applied, which your
browser would contact anyway. No hostname or address is sent to any third party.

### 3.4 Always direct

The test proxy exists to see what an address looks like from somewhere else. Automatic checks
answer a different question: does the mapping work **from this PC**, which is the path the browser
uses. So they always connect directly, whatever the proxy setting, and their results are labelled
"direct". This removes the risk of background traffic going through a proxy without the user
expecting it.

### 3.5 Outcomes

| Outcome | Meaning | Counts as |
|---|---|---|
| `Responding` | Connected, certificate valid for the hostname, HTTP 2xx or 3xx | Healthy |
| `RespondingWithError` | Connected, certificate valid, HTTP 4xx or 5xx | Healthy connection; status code shown, no alert (4xx and 5xx are often normal for `/`) |
| `CertificateProblem` | Connected, but the certificate is expired, untrusted or for another name | Failure |
| `NoConnection` | Timeout, refused or reset before TLS finished | Failure |
| `NetworkProblem` | The whole pass failed to connect anywhere (4.5) | Neither: not a website failure |
| `NotChecked` | Pass cancelled, budget ran out, or skipped | Neither |

Every outcome keeps the structured reason codes from Phase 1 (`AssessmentIssue`), never wording
searched as text.

### 3.6 How results are shown, and what they do not change

Automatic results are kept **separately** from the manual assessment, as a small
`AutomaticCheckState` per key:

- last outcome and time;
- consecutive failures;
- confirmed failing since (when confirmed, 4.2).

Rules:
- A confirmed automatic failure **overrides** a green status on Home: the website shows
  "Failing (automatic check)" in red and is included in the "Failed or Unsafe" filter. The badge
  counts it under address health, as one issue per failing key.
- A successful automatic check **never upgrades** anything. It doesn't turn "Not Tested" into
  "Verified", and it doesn't refresh the 7-day freshness of a manual result, because it skipped
  the reputation and reference steps.
- Inspector shows a line per applied address: "Automatic check: responding, 2 hours ago" or
  "Automatic check: no connection since 14:05 (2 checks)".
- A manual test in Inspector doesn't change the automatic state, and the automatic state doesn't
  change the manual one. Each says what it saw.

## 4. When it runs

### 4.1 Schedule

| Setting | Default | Choices |
|---|---|---|
| Automatic checks | **Off** | On, Off |
| How often | 6 hours | 1, 3, 6, 12, 24 hours |
| Windows notifications | On (only matters when automatic checks are on) | On, Off |

- The first pass runs 2 minutes after automatic checks are switched on, or after Kiitou opens with
  them on, so it never competes with startup.
- After that, one pass every interval, timed from the end of the previous pass.
- Timer-based: no polling loop, nothing runs between passes.
- Passes never overlap. A pass that is due while one is running is skipped, not queued.

### 4.2 Confirming a failure

One failure is never reported. A key becomes **confirmed failing** only after two consecutive
failures, the second a separate retry 2 minutes after the first (a new connection, not a retry
inside the same request). One success clears it immediately.

| Sequence | Result |
|---|---|
| Fail, then success on retry | Healthy; nothing shown, nothing logged as a failure |
| Fail, fail | Confirmed failing; notice and notification (4.6) |
| Confirmed failing, then success | Recovered; one notice and notification |
| Confirmed failing, fail again | Still failing; nothing new shown |

### 4.3 Limits

- At most **2** checks at a time.
- Each check: the tester's existing 10-second timeout.
- Each pass: an overall budget of **2 minutes**. Keys not reached are `NotChecked` and get first
  place in the next pass.
- Deduplicated by key (3.2).
- Cancellable: the pass is cancelled when Kiitou closes, when automatic checks are switched off,
  when the applied lines change (4.4), and on sleep.

At 2 at a time and 10 seconds each, a pass where every address times out reaches 24 addresses
within the budget; a pass where they respond, usually well over 100. Larger profiles are covered
over several passes, oldest-checked first.

### 4.4 When the applied lines change

When Phase 2's snapshot shows different managed lines (after Apply, Disable, Restore, Adopt or an
outside change):
- a pass in flight is cancelled and its unfinished results discarded;
- state for keys no longer applied is dropped;
- keys still applied keep their state;
- new keys are checked in a pass 2 minutes later, rather than waiting for the interval.

### 4.5 No network, sleep and network changes

- **No network:** if Windows reports no network (`NetworkInterface.GetIsNetworkAvailable`), the
  pass is skipped and the schedule waits for the network to return.
- **Network-wide failure:** if a pass checks two or more addresses and **every one** fails to
  connect, the pass counts as `NetworkProblem`: no website is marked failing, failure counts are
  not increased, and one quiet notice says "Automatic checks couldn't reach any website. Your
  connection may be down." With a single applied address this can't be told apart, so the normal
  confirmation in 4.2 applies, and the wording says "couldn't connect" rather than "is down".
  No outside "is the internet up" service is contacted to decide this.
- **Sleep and resume:** the pass in flight is cancelled on sleep. After resume, Kiitou waits
  2 minutes, then runs a pass only if one became due while asleep. One pass, however long the sleep.
- **Network change:** results from before the change are labelled as from the previous network.
  A pass runs 2 minutes after the change if the last one is older than 30 minutes, to avoid a pass
  on every Wi-Fi hiccup.
- **Phase 2 follow-up:** with automatic checks on, the Windows-resolution check also reruns at those
  same moments (Phase 2 only discarded its results after resume or a network change).

### 4.6 Notices and notifications

Only these transitions are reported:

| Transition | In Kiitou (notice strip, Phase 2) | Windows notification |
|---|---|---|
| A key becomes confirmed failing | "media.example.com isn't responding at 151.101.65.70 (2 checks, 2 minutes apart)." | Yes |
| A failing key recovers | "media.example.com is responding again." | Yes |
| Network-wide failure | "Automatic checks couldn't reach any website. Your connection may be down." | No |

- **Grouped:** one pass produces at most one notification. Several failures become
  "3 websites aren't responding: a.com, b.com and 1 more".
- **No repeats:** a key that stays failing is not reported again.
- **Windows notifications** use the existing notification-area icon (`TrayIcon`). When
  "Minimize to system tray" is off there is no icon, so only the in-app notice is shown
  (decision 2 in section 11).
- Clicking the notification opens Kiitou on Home with the "Failed or Unsafe" filter.
- Dismissing the notice doesn't clear the issue: the badge and Home keep showing it until the
  address responds again or is no longer applied.

## 5. Test history and disk writes

- The test log (`TestLogStore`, 5,000-entry cap kept) records **only transitions**: confirmed
  failing, recovered, and network-wide failure. A healthy result that stays healthy is never
  written. Each entry is marked `Automatic`.
- So a profile that stays healthy causes **no disk writes at all** from automatic checks.
- The automatic state (3.6) is in memory. Confirmed failures are written to a small separate file,
  `automatic-checks.json`, at the end of a pass and only when something changed, so a failure is
  still shown after Kiitou restarts. The settings file is never written by a pass.
- The test log on the Network page shows automatic entries with an "Automatic" label and can
  filter them out.

## 6. Privacy and resources

| Item | Per pass, with N applied addresses |
|---|---|
| Network | N direct HTTPS connections to the mapped addresses only; no DNS, no reputation, no location, no proxy |
| Disk | None when nothing changes; one small write when something does |
| CPU | Idle between passes (a timer, no loop) |
| Memory | One small record per applied address |

The Settings row says plainly: "Connects to each applied address every 6 hours while Kiitou is
open. Nothing is sent anywhere else."

## 7. Settings page

One new row in Settings › System, under the hosts-file watching row: a toggle "Check applied
addresses automatically", a drop-down for the interval, and a toggle for Windows notifications.
The Settings page is already tight (Phase 2 had to reduce a margin to fit the About card), so
**before any interface code I'll send a mockup built on the real Settings screen** for your
approval, as with the notice strip. The layout check will cover the new row.

## 8. Files and functions affected

| File | Change |
|---|---|
| `Kiitou.Core/Verification/AutomaticCheck.cs` (new) | `AutomaticCheckKey`, `AutomaticOutcome`, `AutomaticCheckState`, outcome classification from an `AddressTestResult` (3.5), confirmation rules (4.2), network-wide rule (4.5). |
| `Kiitou.Core/Verification/AutomaticChecker.cs` (new) | Runs one pass: deduplication, 2 at a time, budget, cancellation, oldest-first order, obsolete-result rejection. Tester, clock and network-availability probe injectable. |
| `Kiitou.Core/Session/AutomaticCheckScheduler.cs` (new) | Timer, first-run delay, retry after a first failure, sleep and resume, network change, applied-lines change, no overlap. Clock injectable. |
| `Kiitou.Core/Session/AutomaticCheckStore.cs` (new) | `automatic-checks.json`: confirmed failures only, written on change. |
| `Kiitou.Core/Session/HostsNotices.cs` | Notices for the three transitions; confirmed failures counted as address-health issues. |
| `Kiitou.Core/Verification/WebsiteHealth.cs` | A confirmed automatic failure overrides a healthy summary (3.6); success never upgrades. |
| `Kiitou.Core/Network/TestLog.cs` | `TestLogEntry.Automatic` (missing reads as false). |
| `Kiitou.Core/Models/AppConfiguration.cs` | `AutoCheck` (false), `AutoCheckHours` (6), `AutoCheckNotify` (true). |
| `Kiitou/TrayIcon.cs` | `ShowNotification(title, text, onClick)` through the existing icon. |
| `Kiitou/MainWindow.Monitor.cs` | Starts the scheduler, feeds it the snapshot, forwards sleep and network events, reruns the Windows check at the same moments. |
| `Kiitou/MainWindow*.cs`, `MainWindow.xaml` | Settings row (after mockup approval), Home "Failing (automatic check)", Inspector automatic line, "Automatic" label and filter in the Network page's test log. |
| `Kiitou/MainWindow.LayoutCheck.cs` | The new Settings row, with its longest wording. |
| `.github/scripts/ui-tour.ps1` | Section 10.2 steps. |
| `docs/AMENDMENTS.md` | Phase 3 entry. |

## 9. Settings and migration

- Three new settings, all with defaults that mean "off / as before". A missing value reads as the
  default, as `WatchHostsFile` did in Phase 2, so the schema stays at version 3.
- `test-log.json` entries without `Automatic` read as manual. Older Kiitou versions ignore the new
  field.
- `automatic-checks.json` is new; a missing or damaged file means "no confirmed failures" and is
  rewritten at the next change.
- Uninstall removes `automatic-checks.json` with the rest of Kiitou's data folder, under the same
  per-uninstall choice you already get.
- 0.9.7 settings load with nothing lost.

## 10. Tests

### 10.1 Automated (fake tester, fake clock, fake network probe; never the real hosts file or network)

**Outcomes and confirmation:**
- Each outcome in 3.5 from a matching `AddressTestResult`, including 403 and 503 as
  `RespondingWithError`, never as a failure.
- Fail then success: never confirmed, nothing logged.
- Fail, fail 2 minutes apart: confirmed, one notice, one log entry.
- Confirmed then success: recovered, one notice, one log entry.
- Confirmed then fail again: nothing new.

**Scope and identity:**
- Only keys from the current managed lines are checked; unsaved edits and inactive profiles never.
- Outside-modified lines: the lines actually in the file are checked.
- The same hostname and address in several lines: one check.
- Lines change during a pass: the pass is cancelled, late results discarded, dropped keys forgotten.
- Unreadable hosts file or no profile applied: no pass.

**Never more than allowed:**
- The test proxy set: every check is direct.
- No reputation, DNS or location call is ever made (the fakes fail the test if called).
- At most 2 checks in flight, measured.
- 500 addresses with a tester that never answers: the pass stops at the budget, the rest are
  `NotChecked` and come first next time; the calling thread is never blocked.
- No overlapping passes, whatever the timing.
- A healthy pass writes nothing to disk (file timestamps and the log are compared before and after).
- `LastDirectAssessment`, `LastAssessment` and the settings file are unchanged by any pass.

**Network and power:**
- No network: no pass, and the schedule resumes when it returns.
- Every address fails in a pass of two or more: `NetworkProblem`, no key marked failing, failure
  counts unchanged.
- One address, failing twice: confirmed, worded "couldn't connect".
- Sleep cancels the pass; resume after a long sleep gives exactly one pass, 2 minutes later.
- Network change: a pass only if the last is older than 30 minutes.

**Display:**
- A confirmed failure turns a "Verified" website red, includes it in "Failed or Unsafe", and adds
  one issue to the badge.
- A success never turns "Not Tested" into "Verified" and never resets the 7-day freshness.
- Five failures in one pass: one grouped notification.
- `AutoCheck` off: no scheduler timer exists.

**Data:**
- 0.9.7 settings and test log load unchanged.
- A damaged `automatic-checks.json` reads as empty and is rewritten.

### 10.2 On GitHub's Windows machine (UI tour, elevated runner)

Inside the existing outer cleanup that always restores the runner's hosts file:
- Apply a profile with one public address that responds and one address that never answers
  (a reserved documentation address, `192.0.2.1`).
- Turn on automatic checks with a test-only short interval, set by a new command-line switch like
  the existing `--layout-check`. Without the switch, the interval can't be shorter than 1 hour.
- The silent address becomes confirmed failing after its retry: notice, red status on Home, badge
  count. The responding one stays green, and isn't upgraded if it was untested.
- Exactly one transition entry in the test log; no entries for the healthy address.
- Disable the profile: the next pass checks nothing.
- The hosts file after each step is exactly what the tour wrote.
- Layout check and screenshots for the new Settings row and the Home and Inspector states.

The runner can't show Windows notifications in a way the tour can read, so the notification itself
is covered by automated tests with a fake `TrayIcon` and by the manual check below.

### 10.3 On your PC (manual)

- Turn on automatic checks with "Minimize to system tray" on, apply a profile, and leave Kiitou in
  the notification area.
- Point one website at an address that doesn't answer; within about one interval plus 2 minutes
  you should get one Windows notification, and clicking it should open Kiitou on the failed list.
- Put the address back: one "responding again" notification.
- Unplug the network or turn Wi-Fi off during a pass: no per-website failures.

## 11. Decisions

Taken from the audit's recommendations, unless you say otherwise:

| Decision | Choice |
|---|---|
| Automatic checks | Off by default; switched on in Settings |
| Interval | 6 hours by default; 1, 3, 6, 12 or 24 |
| What is checked | Only the addresses in Kiitou's lines in the hosts file now |
| Kind of check | One direct HTTPS connection; no reputation, DNS, location or proxy |
| Failure | Reported only after 2 failures 2 minutes apart |
| Network down | Detected without any outside service; no per-website failures |
| Effect on manual results | None; a success never upgrades, a confirmed failure overrides green |
| History | Transitions only; nothing written while healthy |
| Automatic reapply or address replacement | Never |
| Runs when | Only while Kiitou is open (window or notification area) |

Two questions for you:

1. **Interval choices:** are 1, 3, 6, 12 and 24 hours right, with 6 as the default?
2. **Windows notifications when "Minimize to system tray" is off:** I propose in-app notices only,
   because Windows notifications need the notification-area icon. The alternative is to show the
   icon while automatic checks are on, even with "Minimize to system tray" off.

The Settings row also needs your approval of a mockup before it's built (section 7).
