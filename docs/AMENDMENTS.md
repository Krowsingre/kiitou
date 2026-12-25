# Kiitou: Amendments Approved by the User

These changes were requested or approved by the user after the original specification and task
list were locked. Where they differ from `PRODUCT_SPECIFICATION.md`, `APPROVED_TASK_LIST.md` or
the pass audits, **this file wins**.

## 2026-11-15 and 2026-11-16

### Header and applying
- **One header button with three states.**
  - Nothing applied: **Apply Profile**. Saves any unsaved changes to the selected profile, writes
    it to the hosts file, and returns to Home.
  - Profile applied and unchanged: **Disable Profile**. Removes Kiitou's mappings from the hosts
    file.
  - Profile applied and edited since: **Apply Changes**. Saves the edits and replaces Kiitou's
    section of the hosts file in a single write; the profile is never switched off in between.
- **Save to Current Profile** only saves and stays on the current view.
- **The Profile drop-down is locked while a profile is applied.** It unlocks when the profile is
  disabled. The applied profile is shown as "Name (Active)".
- **One badge, "Profile Active".** Lit when the hosts file holds exactly what is on screen, grey
  otherwise. It is not clickable. The "Not Applied" and "Unsaved changes" badges are removed.
- **Apply asks a question only when there is a warning** (a conflicting line, an outside edit,
  altered markers, or an enabled website with no address). Success is reported in the status
  footer, not in a message box. The footer shows which profile is applied.
- Kiitou mappings that match no saved profile can only be cleared (the button reads Disable Profile).

### Window and layout
- **One fixed window size, 1040 x 622.** It cannot be resized or maximized. The size lies between
  the user's two references: 720 x 450 and Echo Light's 1093 x 622.
- **Every button row is a single row** laid out to fit; nothing wraps. On the Inspector page the
  website picker and its buttons share one row.
- **Spacing rules:** 12 between cards, around the page, and between the header button and the
  badge; 8 between "Profile:" and its drop-down; the drop-down's right edge aligns with the
  Appearance card's right edge; the badge's right edge aligns with the cards' right edge.
- **Design verification:** `Kiitou.exe --layout-check <file>` measures every view against these
  rules, plus "nothing cut off, nothing outside the window, no overlaps", and the build fails if
  any is broken.
- No vertical divider lines in the header. No icons on Settings card headings.

### Home
- **One address drop-down per address family a website has candidates for** (IPv4, IPv6, or
  both, stacked), replacing the single combined drop-down.

### Redundancy removed
- Verification is merged into Discovery & Test (renamed **Inspector** in 0.9.3) (six navigation items instead of seven). The
  reasons for a status are shown under the test table.
- Removed: the per-row "..." button on Home, "Test Selected" on Websites, "Apply Selected
  Profile" and "Remove Kiitou Mappings" on Hosts File, Import/Export on Profiles (they remain on
  Home), and **website-collection import/export** (a profile export already contains every
  website and address). This removes task-list item 11 "Collections import/export".

### Settings
- Laid out to the user's concept: Appearance (Theme Color and Mode drop-downs), System
  ("Minimize to system tray" switch), Reputation Checks, Storage, About.
- **Mode has Auto (Follow System), which is the default.** Dark and Light remain.
- **Reputation Checks:**
  - Quad9, on by default, with a switch. Only the website's hostname is sent.
  - Two rows for key-based services, each with a drop-down ("Key-based Services" when empty)
    offering AbuseIPDB and VirusTotal, a masked key box with a show/hide button, a "Get a free
    key" link, a Test Key button and a switch. At most two can be on at once.
  - A Custom DNS row (name, server address, Test button, switch) for any filtering DNS service.
  - **A row is locked to its service, key or server while it is switched on.**
  - Keys are encrypted for the signed-in Windows user and are never exported.
  - If any service flags an address the status is Failed or Unsafe. A service that cannot be
    reached is reported as not checked, never as clean.
  - No "Add Service" button; new services arrive with application updates.

### Verification
- **Private network addresses are judged on their connection**, with a warning that they only
  work on the user's own network. Only addresses that can never be a website (loopback,
  reserved, documentation, multicast) are Failed or Unsafe outright.

### License
- MIT License with the Commons Clause condition (`LICENSE`): free to use, copy, modify and
  share; may not be sold.

### Installed application and updates (approved 2026-11-16)
- **Kiitou is now an installed application**, replacing "portable executable, no installer" and
  "the user receives only a standalone exe". The download is `Kiitou-Setup-<version>.exe`.
- **Installed for the current user only**, in `%LOCALAPPDATA%\Programs\Kiitou`, so installing and
  updating never need administrator rights. A Start menu shortcut is created; a desktop shortcut
  is optional.
- **Nothing is written beside the program.** Settings, profiles and hosts-file backups live in
  `%LOCALAPPDATA%\Kiitou`.
- **Uninstalling asks each time** whether to also delete those settings. A quiet uninstall keeps
  them. If Kiitou's mappings are still in the hosts file, the uninstaller offers to remove them.
- **Updates work like The Bound Vigil's:** each version is a GitHub release with the setup program
  and `latest.json`; Kiitou checks it, and installs only a setup program signed with Kiitou's own
  update key. Settings: "Look for updates when Kiitou opens" (on by default) and "Install updates
  by themselves" (off by default), with a Check for Updates / Install and Restart button.
- **Real version numbers** (`version.txt`, starting at 0.9.0) replace the `pass-N` releases.
- On the Settings page the **Storage card is replaced by an Updates card**; the settings location
  is one line in About, with an Open Folder link.
- See `RELEASING.md` for how releases are made and how the signing key is set up.

### Network, menu, updating in place, data safety (approved 2026-11-18, Kiitou 0.9.2)
- **Network page** (new, between Profiles and Hosts File): where tests appear to come from (public
  address and country, found by asking Cloudflare, no account), an optional **SOCKS5 test proxy**
  used only by Kiitou's tests (for example Tor Browser on 127.0.0.1:9150; password encrypted;
  locked while switched on), and a **test log** recording every test with where it came from,
  filterable by website and location. This amends the exclusion "No VPN, proxy … is required":
  none is required, but tests may now use one.
- Kiitou does **not** act as a VPN or Tor. It cannot change which catalogue a streaming service
  shows; that depends on where the user appears to be, not on which server address is chosen.
- **Menu order:** Home, Websites, Inspector, Profiles, Network, Hosts File, Settings by
  default. Items can be dragged into any order, which is saved. It is not announced and there is
  no reset.
- **Updating in place:** a temporary copy of Kiitou opens an update window in the same size and
  place, showing a blurred picture of Kiitou with a progress card (downloading, installing,
  starting; Try Again / Open Kiitou on failure), installs the signed update and reopens Kiitou.
  The window position is remembered.
- **Uninstall Kiitou…** in Settings > About starts the normal uninstaller.
- **Settings format conversion:** settings carry a format number (now 2). Older formats are
  converted on load, after a safety copy of the original; a newer format is refused and left
  untouched.
- **Safety copy of the settings before every update**, in `%LOCALAPPDATA%\Kiitou\config-backups`,
  keeping the newest 10.
- **Update leftovers** are deleted on the next start and by the uninstaller.

### Renamed page (approved 2026-11-18, Kiitou 0.9.3)
- **"Discovery & Test" is now "Inspector".** Websites and Inspector stay separate pages.

### Only one copy at a time (approved 2026-12-24)
- Kiitou runs as a single copy per Windows account. Opening it again brings the running copy
  forward, including when it is minimized or hidden in the system tray, so two copies can never
  overwrite each other's settings. The update window and the uninstaller's clean-up run
  separately and are not blocked.

### Safety copies before changes, and Restore Settings (approved 2026-12-24)
- Instead of a daily copy: a described **safety copy of the settings is saved right before**
  deleting a website, an address or a profile, and before importing a profile. The newest 20 of
  these are kept, separately from the 10 kept from before updates and format conversions.
- **Settings > About > Restore Settings…** lists every saved copy with when and why it was made.
  Restoring checks the copy first, saves the current settings as a copy of their own (so a
  restore can be undone), and restarts Kiitou. The hosts file is not changed.

### Taskbar and shortcut icons follow the theme color (approved 2026-12-24)
- Windows draws the pinned taskbar button, the Start menu entry and the desktop shortcut from the
  shortcut, not from Kiitou's window. Kiitou now keeps the seven colored icons in
  `%LOCALAPPDATA%\Kiitou\icons` and points every shortcut whose target is its own Kiitou.exe at the
  chosen color, when the color changes and at every start (a reinstall or update resets them).
  Only the icon of those shortcuts is changed. Windows may take a moment, or a sign-out, to redraw.
- The program file's own icon, seen when browsing its folder, stays purple: it is built into the file.

### Updating a copy that is not installed (approved 2026-12-24)
- Each release also carries a signed standalone `Kiitou-<version>.exe`, listed in `latest.json` as
  `portable_url` and `portable_signature`.
- A Kiitou.exe with no uninstaller beside it is treated as not installed. Its update window downloads
  and verifies the standalone copy, waits for the old Kiitou to close, renames the old file aside,
  puts the new one in its place (restoring the old one if that fails), and reopens it. The renamed
  file is removed on the next start. If the folder cannot be written to, Kiitou says so and points
  to the releases page instead.

### Phase 1: trustworthy status (Kiitou 0.9.6)
- **A website's status counts every assigned address.** Home no longer shows only the IPv4 result.
  Health, freshness (7 days; an expired certificate seen in a test also asks for a retest) and
  connection (direct or test proxy) are kept apart and combined by fixed rules in
  `Kiitou.Core/Verification/WebsiteHealth.cs`: any failure shows ("Failed", "Partial Failure (IPv6)",
  "Failed (IPv4)", with "Retest" when the failing result is old); then "Partially Tested" /
  "Not Tested"; then "Verification Incomplete"; then "Retest Recommended", "Verified via Proxy" or
  "Verified". The Failed or Unsafe filter includes partial failures.
- **Direct and proxy results are stored separately** (`LastDirectAssessment`, `LastProxyAssessment`);
  `LastAssessment` stays as the latest result. Each result records the proxy the test actually
  connected through, and a location found for a different connection is not attached to it.
- **Results carry structured issue codes** (`Issues`, `FlaggedBy`). Warnings are worded from the codes,
  never by searching the stored text. Results from before 0.9.6 have no codes and are worded generally.
- **Before applying, Kiitou warns** about assigned addresses that failed (worst first: reputation flag,
  certificate, connection), were never tested, are out of date, or were only tested through the proxy.
  Disabled websites are not mentioned. Conflicts and doubtful addresses are reported even when the
  profile is already applied and nothing needs writing. Kiitou never substitutes another address.
- **Kiitou records exactly what it applied** (`Hosts.LastAppliedMappings`, `Hosts.LastOperation`),
  updated only by Apply, Disable and Restore. Comparing it with the file and the screen gives the new
  states: **Profile Modified** with **Reapply Profile** (Kiitou's lines changed outside Kiitou),
  **Review Changes** (changed outside Kiitou and edited by you), **Review Mappings** (lines that match
  no profile, or several equal profiles that cannot be told apart), and **Hosts File Unavailable**
  (the file cannot be read; nothing is offered). An applied profile with a conflicting line shows an
  amber **Profile Active · Conflict** badge, worded "Windows may use the other address".
- **The profile stays locked in every state where Kiitou's mappings are present or unknown.**
- **The header button re-reads the hosts file when pressed** and asks again if it changed since the
  screen was drawn.
- **At startup, Kiitou reconciles its record with the hosts file.** A profile is associated only when
  exactly one fits (the selected one, the one recorded as applied, or a single match); otherwise the
  ambiguity is shown and nothing is switched. The same rule now applies after restoring a backup.
- **Outcomes are reported honestly.** A write that could not be read back is reported as written but
  unchecked; a helper that stopped unexpectedly as "couldn't confirm whether the hosts file changed";
  a settings save that failed after the hosts file changed as exactly that. This covers Apply, Disable
  and Restore.
- **Settings schema 3.** Settings from 0.9.5 are converted: each stored result is copied into the
  direct or proxy slot it came from. No issue codes or applied-mapping record are invented; the record
  is filled in from the hosts file only when the file is byte for byte what Kiitou last wrote.

### Phase 1 remediation (after the independent audit of 3caa587; Kiitou 0.9.6)
- **Renaming a website** clears every stored result for it (direct, proxy and legacy); a change of
  capitalisation only keeps them. A test whose website was renamed, removed or changed while it ran
  is discarded and reported.
- **Actions bound to what was reviewed.** Apply, Disable, Reapply, Restore and "Use this profile"
  carry the hash of the hosts file the user was shown. If the file changes before the action runs,
  nothing is written and the user is asked to look again.
- **Honest write outcomes.** The elevated helper separates a failed write from a failed read-back.
  After a write error it reads the file to find out: unchanged (nothing written), the new text
  (carry on), something else (reported as differing), or unreadable ("couldn't find out"). Kiitou
  says nothing changed only when it has checked.
- **A note before every write.** Kiitou saves a note of the change it is about to make (the hash
  the file will have) before writing; if the note can't be saved, nothing is written. A write that
  can't be read back stays an unconfirmed note, never the record of what is applied, until the file
  can be read: then exactly the expected hash confirms it, and anything else discards it. This also
  makes a crash or a failed settings save after Apply, Disable or Restore recover correctly.
- **No silent adoption.** At startup Kiitou only uses evidence: its own noted change, or a file that
  is byte for byte what it last wrote. Lines that merely match a saved profile are shown ("They match
  the saved profile ...") and the user may choose "Use ..."; several equal matches are never chosen
  between.
- **Every warning shown.** The 12-warning limit is gone. Warnings are counted by kind and listed
  worst first in one scrollable window ("N issues need your attention"), with Apply Anyway or Cancel;
  an already-applied profile shows the same list.
- **Proxy context everywhere.** Failures seen only through the test proxy say so ("Failed via
  Proxy"). A result from a different proxy, or from a proxy when none is in use now, counts as out of
  date.
- **Reading the hosts file.** No more File.Exists: only a file that is genuinely missing reads as
  empty; other errors are reported. The 5 MB limit is checked before reading.
- **One comparison rule.** Mappings are compared ignoring order but counting repeats, for both the
  state and the difference shown.
- **Unknown test dates** show "Test Date Unknown" and ask for a retest.
- **Build checks.** The UI tour answers the new windows, checks that a change made while the choice
  window is open stops the write, and restores the runner's hosts file even if a check fails. The
  installer test gained a memory watchdog.

### Phase 2: applied mapping integrity (approved 2026-12-24, Kiitou 0.9.7)
Built to `docs/PHASE_2_PLAN.md`.
- **What Windows returns.** After applying, reapplying, restoring or adopting, Kiitou asks Windows'
  own resolver about each line it wrote, for that line's address family only. Results: Matches,
  Multiple addresses (the mapped address and others; the order is never treated as evidence),
  Resolution mismatch, No address returned, Check unavailable, Not checked, Check outdated (after
  10 minutes). A result belongs to its hostname, family, expected address, the hosts lines for
  that name, and the network; any change discards it, and late answers for an older state are
  dropped. Lookups are deduplicated, 4 at a time, 2 seconds each, 20 seconds a pass, cancellable,
  and shown as they arrive. "Recheck Windows" is on Inspector and the Hosts File page.
- **Watching the hosts file** is on by default (Settings > System). Events are debounced (0.5 s),
  checked every 2 s during a continuous storm, and the contents are compared in full every 60 s as
  a fallback. Watcher errors, overflows and resume from sleep recreate the watcher and read again
  at once. Events during Kiitou's own write are noted, never dropped, and a full read follows
  every operation whatever its outcome. Nothing is ever rewritten automatically.
- **One reading for every screen.** The file is read once in the background; Home, the header,
  Inspector, the Hosts File page and the footer draw from that reading.
- **Notice strip** (owner's choice A): under the header, above the page. Kiitou's lines removed or
  changed outside Kiitou (Review, Details), a conflicting line, a Windows mismatch, or an
  unreadable file. Lines for other names produce nothing. Dismissing hides that notice only.
- **Badge:** "Profile Active · N issues" counts file integrity, address health and Windows
  resolution separately; amber, red if an applied address failed.

Deviations from the plan:
- The badge stays non-clickable (the owner's earlier decision). The categories are in its tooltip
  and on the Hosts File page instead.
- The strip is hidden on Settings, whose cards fill the page and can't shrink.
- The note about Windows possibly asking the DNS server is in the setting's tooltip, for the same
  reason.
- Safety re-checks inside profile switching, deleting and saving still read the file at the
  moment of the click, as in Phase 1. Screen refreshes never read it on the window's thread.
- After resume or a network change, Windows results are discarded but not rechecked
  automatically; the next operation or "Recheck Windows" checks again.

### Not verified
- How the real watcher behaves when Microsoft Defender or another program rewrites the hosts file
  on your PC. The build tests a script editing the file while Kiitou is open.
- AbuseIPDB and VirusTotal were tested only against simulated replies; no account was available.
- Auto mode following a live change of the Windows setting was not exercised on the build runner.
- An update downloaded from a real release and installed end to end. The build tests the whole
  update window with a signed setup program on disk, and the download separately; together they
  cover it, but the first real update from 0.9.1 to 0.9.2 is the first full run.
- Through a real Tor or VPN proxy. The SOCKS5 client is tested against a stand-in proxy.
- The uninstaller's two questions (delete settings; remove hosts mappings) are interactive and
  were not driven; the quiet uninstall path was tested.
