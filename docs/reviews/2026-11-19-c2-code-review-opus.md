# Code review: C2, the knowledge package updater (opus, 2026-11-19)

Branch `phaseC-c2` at f86be99, against `origin/phaseC` 8bd71df (`git diff 8bd71df...phaseC-c2`, 42 files, +5120/-346).
Contract: SPEC/03 §2, §13, §17, §18.1-18.2 (C2's parts), §21's C2 row; DESIGN.md §14.1; AGENTS.md.

**Verdict: fix R1-R3 before merging.** R1 (no backoff) and R2 (I/O errors treated as bad content, which deletes a good package) were reproduced on Windows; so were both R3 cases.

**How it was checked.**
- Read the whole diff, the C1 code it calls (`KnowledgePackage`, `KnowledgeIndex`), and `FileBridgeLog`.
- Mirrored to `C:\SwAgentBuild\phaseC-c2` and ran `check.cmd`. Debug build: 0 warnings. Every suite passed: Core 477, Win32 28, Host 680, Bridge 779 + 1 skipped (the opt-in live tray test), Shim 286 + 2 skipped, EndToEnd 18.
- `dotnet build -c Release`: 0 warnings, 0 errors.
- Confirmed the pin digest against the v2.0.0 release asset: `sha256:dd44b831…57f2`, `state: uploaded`, 1,236,692 bytes.
- Wrote four throw-away tests in the mirror only (`ReviewScratchTests.cs`, deleted afterwards and the project rebuilt). Their results are quoted in R1-R3. Nothing in the worktree was edited apart from this file.

## Findings

### C2-R1: blocker. No backoff when a failure leaves no `retryAfter`: the bridge loops as fast as it can, against GitHub too

**Where:** `KnowledgeUpdater.cs`:
- `NextCheck` (:399-410)
- `Reschedule` (:775-793)
- `WriteCache` (:708-718)
- `RunAsync`'s catch (:498-503)
- `PinnedCoreAsync`'s catch (:594-605)
- `OnTimer` (:796-809)

**Evidence:**
- The next run time comes only from `cache\knowledge-update.json`. `WriteCache` swallows a failed write (it only logs `knowledge.cacheNotWritten`).
- `UpdateCache.Read` turns an unreadable file into `Empty`.
- `NextCheck` returns `now` whenever `retryAfter` is missing and either the pinned install is due (no package, or one below the pin) or `lastCheck` is missing or stale.
- So any failure whose `retryAfter` does not reach the disk re-runs at once, with no floor. Causes include: a full disk, a read-only or ACL-denied cache file, `cache\` not being a folder, and every failure that reaches `RunAsync`'s generic catch, which never sets `retryAfter`. Examples of the last kind: an `IOException` or `UnauthorizedAccessException` from the repair or the lock file, or a `SqliteException` or `KnowledgePackageException` from `Switch` inside `Install`.
- The loop is: check (or pinned download) → fail → `Reschedule` → timer(0) → again. Each turn writes three or more log lines to an unbounded daily log, and a full disk is one of the triggers.
- **Reproduced.** `KnowledgeRig.StartAsync(installPinned: false)`, with `cache\knowledge-update.json` created as a folder and `Feed.FailWith500 = true`, then `Updater.Start()`: **1162 requests to the feed in 3 s.** A product bridge does the same against `github.com` (the pinned download) or `api.github.com`.

**Fix:**
- Keep the retry time in memory as the authority (`_retryAt`) and treat the file as only its persisted copy.
- Set `_retryAt` = now + `RetryDelay` on **every** non-success outcome:
  - `Transient`
  - the pinned failure
  - `RunAsync`'s generic catch and its `TimeoutException` branch
  - the catch-alls of `Start` and `OnTimer`
- `NextCheck` takes the later of the memory and file values.
- Add a floor: never schedule a timer-driven attempt sooner than `RetryDelay` after a failed one, whatever the cache says.
- Add the repro above as a test, asserting at most 2 requests in 3 s.

### C2-R2: important. Transient file-system errors are classified as bad content: a good package is skipped and deleted, a good release is refused, a pending update is deleted

SPEC/03 §13.2 says "a disk or file-system error" is **transient**. Four paths make it permanent:

1. **Repair marks a good current unusable** (`KnowledgeStore.Usable`, :306).
   - The catch takes `IOException`, `UnauthorizedAccessException` and `SqliteException`. `KnowledgePackage.Load` also wraps read errors as `KnowledgePackageException` (`KnowledgePackage.cs:318`).
   - `Repair` then adds the version to `skipped`, rewrites `current.json` and **deletes the folder** (`DeleteUnnamedPackages(repaired)`, :120).
   - **Reproduced.** Install 2.1.0 (previous 2.0.0), start a new updater with a new service, and hold `index\2.1.0-*.db` with `FileShare.None` (as antivirus or a backup tool can) during its first operation. Result: `current 2.0.0, previous none, skipped [2.1.0]`, `skills` holds only 2.0.0, and the balloon says "The knowledge package 2.1.0 cannot be used (Access to the path is denied.)". 2.1.0 is never offered again until a newer release appears.
2. **An unreadable `current.json` that is only locked is wiped.**
   - `CurrentState.Read` (`KnowledgeState.cs:76-78`) turns `IOException` and `UnauthorizedAccessException` into `KnowledgePackageException`.
   - `Repair` treats that as "unreadable JSON" and writes it **empty** (:87-91).
   - The pinned install follows, and its `Install` deletes every newer installed package. Previous and skipped are lost.
3. **A release is refused for a disk error at step 6** (`PackageVerifier.LoadAndIndex`, :406-409).
   - A read error inside `KnowledgePackage.Load` arrives as `KnowledgePackageException` and is rethrown as `KnowledgeRefusedException`.
   - The refusal is recorded for this bridge version and the ETag is stored (see also R3).
   - The `SqliteException` branch beside it is handled correctly, as `IOException`.
4. **A pending package is deleted for a locked release file** (`KnowledgeStore.CheckPending`, :228-238). `PendingRelease.Read` wraps I/O errors as `KnowledgePackageException` (`KnowledgeState.cs:239-241`), and `CheckPending` deletes the pending update.

**Fix:**
- Separate "cannot read" from "wrong content". `KnowledgePackage.ReadBytes`, `CurrentState.Read` and `PendingRelease.Read` should let `IOException` and `UnauthorizedAccessException` propagate unchanged (or as `KnowledgeTransientException`).
- `Usable` should return "unusable" only for content (`KnowledgePackageException`, version mismatch, `minKit`, no `package.json`).
- A file-system error in `Repair`, `Verify` or `CheckPending` then ends the operation as a transient failure (with R1's `retryAfter`) and changes nothing.
- Test it with the locked-index repro, plus a `current.json` held with `FileShare.None` during `Repair`.

### C2-R3: important. The stored ETag hides releases whose decision has changed: a `minKit` refusal is never retried after the bridge updates, and a deleted pending update never comes back

**Where:** `KnowledgeUpdater.CheckCoreAsync` (:625, :631-632) and `End` (:689-694).

**Evidence:**
- The ETag is stored at every end state, including **refused** and **pending**. The next check sends `If-None-Match` and treats `304` as "no new release" **without re-running the order of decisions**.
- But those decisions depend on local state that can change while the release stays the same:
  - the bridge version, for a refusal (§13.2: "a `minKit` refusal is retried after the bridge updates");
  - whether the pending package still exists. It is deleted as broken by `CheckPending` (the builder's Q7), by the repair after a crash between `MakePending`'s two steps, or by the repair after a crash in an install-from-pending between the rename and the `current.json` write (the renamed folder is unnamed, so it is deleted, and the release file goes with it).
- **Reproduced (two scratch tests):**
  - The `minKit` refusal, then a new updater with Kit 0.2.0 and bridge version `… (Kit 0.2.0)`, **same release**: `UpToDate: no new release (knowledge 2.0.0 is current)`.
  - A pending 2.1.0 tampered on disk, then `InstallPendingAsync` (pending deleted), then a check: `UpToDate: no new release`, `pending none`.
- `A_too_new_minKit_is_offered_again_under_a_bridge_with_a_higher_kit` passes only because it changes the release notes to force a new ETag (`KnowledgeUpdaterTests.cs:236`). The §18.2 end-to-end case in C3b ("the minKit one is offered again under a bridge started with a higher test Kit version") will fail against a stable feed.
- On GitHub the ETag usually changes as `download_count` changes, which hides this problem but does not fix it.

**Fix (HTTP-cache semantics):**
- Store the last `releases/latest` body (or the parsed `ReleaseInfo`) in `knowledge-update.json` beside the ETag.
- On `304`, run the same order of decisions on the cached release. "Not offered" is then decided from the current state every time.
- A cheaper partial fix is to drop the ETag when `refused.bridgeVersion` differs from this bridge, and whenever a pending package is deleted other than by its install. It is weaker: it misses the crash cases.
- Remove the "another ETag" trick from the test, and add the deleted-pending case.

### C2-R4: minor. The "current unusable" balloon can fire before the tray listens, and is then lost for good

**Where:** `BridgeHost.cs:166` (`Knowledge.Start()` inside `host.Start()`), `Program.cs:106` (the `TrayIcon` is built afterwards), and `KnowledgeUpdater.Announce`.

**Evidence:**
- The first operation's repair runs on the thread pool right away. When the current folder is missing and there is no previous, the `CurrentUnusable` notice comes within milliseconds.
- The tray subscribes to `Knowledge.Notice` only at the end of its constructor, after the first WinForms use (`ContextMenuStrip`, `NotifyIcon`, `TrayShownCheck`).
- `Announce` records the (kind, version) pair as announced before invoking, so the balloon is never shown. The status line does not mention it either. §13.4 and §17 require "logged, one balloon".
- Installed and waiting-for-review come after network work, so in practice they are not affected.

**Fix:**
- Keep notices raised while `Notice` has no subscriber and deliver them when the tray subscribes (an `AttachNotices(Action<KnowledgeNotice>)` that replays them).
- Or subscribe the tray before `host.Start()`, the way `QuitReportAtStart` is handled.

### C2-R5: minor. An install's rename deletes `previous` when it is in the way (spec: only a target that is neither current, previous nor pending)

**Where:** `KnowledgeStore.Install` (:185) passes `keep = [current]`, and its comment says this is deliberate.

**Evidence:**
- When the version being installed equals `previous`, the folder `current.json` still names as previous is deleted before the move. This happens with a Debug `--install-knowledge-zip` of the previous version, or with a pinned install after a bridge update raised the pin to a version the user had rolled back from.
- If the move then keeps failing (10 tries), or the process dies before `current.json` is written, `current.json` names a previous that is gone or holds other content. `RollbackTarget` quietly stops offering it, or rolls back to the new bytes.
- §13.1 says such a target is "deleted first" only when it is "neither current, previous nor pending".

**Fix:**
- Pass `[current, previous]`. When the target is `previous`, write `current.json` with `previous = null` **before** the rename. Then the deletion never races the file that names the folder.
- Or follow the spec literally: refuse the install ("in use").

### C2-R6: minor. File names are compared ignoring case after extraction, so "exactly `files`" and "byte-identical" do not hold

**Where:** `PackageVerifier.CheckFiles`, :315 and :333 (`OrdinalIgnoreCase`), and `Extract`.

**Evidence:**
- A `package.json` that lists `Skills/x.md` passes against a zip entry `skills/x.md`.
- Two entries `Docs/a.md` and `docs/b.md` are different names, so the duplicate check passes. Windows merges them into one folder whose name is the case written first.
- The installed tree then differs from the release's paths, and the plugin copy (§15) and `lookup.py` see a case that `package.json` does not.
- The `build_package` path rule makes this unlikely today, but the verifier is the gate for untrusted input.

**Fix:**
- Compare listed paths with zip entry names **ordinally**.
- Refuse a zip whose folder prefixes are equal ignoring case but not ordinally: map each lowercased prefix to its first spelling.

### C2-R7: minor. A CLI install beside a running bridge is not picked up until the bridge's next queued operation (up to 24 h), and a second one can delete the folder the bridge still serves from

**Where:** `KnowledgeCli`, `KnowledgeUpdater.Prepare`.

**Evidence:**
- The bridge switches packages only inside its own queue operations. After `--install-pinned-knowledge` or `--install-knowledge-zip` beside a running bridge, these keep showing the old package until the next scheduled check: lookups, `sw_status`'s `versions.package`, `status.json` and the tray.
- Two CLI installs in a row make the bridge's loaded package neither current nor previous. The second one's `DeleteUnnamedPackages` deletes that folder, so `db_entry` file reads fail. The index file itself survives only because it is open.
- §13.1 says the CLI modes "work beside a running bridge".

**Fix:** have the bridge watch `skills\current.json` (a `FileSystemWatcher`, debounced) and enqueue a no-op operation. Its `Prepare` switches. Alternatively, never delete the folder of a package the running bridge reports as loaded. The bridge could hold a sharing-denied handle on its `package.json`, which makes the delete fail and be skipped.

### C2-R8: minor. The `releases/latest` body is read with no size limit

**Where:** `ReleaseClient.LatestAsync`, :161 (`ReadAsByteArrayAsync`).

**Evidence:** the 30 s timeout bounds the time, not the bytes. Downloads are capped; the API answer is not. The answer comes over HTTPS from a fixed host, but the redirect-following code accepts any HTTPS host.

**Fix:** read it through a bounded stream, for example 1 MiB, the same way `DownloadAsync` counts bytes. More than that is a transient failure.

### C2-R9: minor (spec-level). A current that is unusable only because of `minKit` goes to `skipped` for good

**Where:** `KnowledgeStore.Repair` (:109).

**Evidence:**
- After an older bridge build is installed, the current package fails the `minKit` check and is skipped. This follows §13.4.
- Re-installing the newer bridge does not bring it back until a newer release appears, which contradicts the spirit of §13.2's "a `minKit` refusal is retried after the bridge updates".

**Fix (spec, then code):** record a `minKit`-unusable current as `refused` for this bridge version instead of `skipped`. The next check under a newer bridge then offers it again, given R3's fix. Raise this with the coordinator as a SPEC/03 §13.4 amendment.

### C2-R10: minor. The tray's "Check for knowledge updates" sometimes reports the wrong result, or nothing

**Where:** `TrayIcon.CheckKnowledgeAsync` (:211-226).

**Evidence:**
- A release that is not offered (refused before, skipped, at or below pending) comes back as `UpToDate`. The balloon then reads "Knowledge 2.0.0: up to date." while 2.1.0 is out and was refused.
- With a pending update it reads "Knowledge 2.0.0, update 2.1.0 waiting for review: up to date.", and clicking it no longer opens the review, because the action is cleared.
- A check whose outcome is `Refused` or `Pending` for a version already announced shows no balloon at all, because `Announce` drops it.

**Fix:**
- For `UpToDate` with a "not offered" reason, show the reason ("2.1.0 was refused before: …", "2.1.0 is waiting for review", with the review action).
- When the user asked, show refused and pending outcomes even when their once-per-version balloon was already used.

### C2-R11: minor. Test gaps for the security-sensitive paths

None of these is tested:
- **Redirects** (§13.3 step 1): one followed to HTTPS, one to plain HTTP refused, one to the feed's own origin accepted with the feed, too many redirects. The fake feed cannot answer `3xx` today.
- **A connection cut off mid-body** (`Content-Length` larger than what is sent). `ServeBytes` sends a short but *complete* response, so the `HttpIOException` → transient path is never exercised.
- The **entry-count limit** and the **file-vs-folder clash** (both easy with `VerifierLimits` and a zip holding `a` and `a/b`).
- **The crash points of `Install`**: folder renamed but `current.json` not written, from staging and from pending. For example, use `KnowledgeStore.Move` to throw after a real move, then run a new updater's repair.
- R1, R2 and R3 above, as regression tests.

### C2-R12: nit. The required-skill check matches by prefix

`PackageVerifier.cs:341`: `StartsWith(skill + "/SKILL.md")` is satisfied by `…/SKILL.md.bak`. Use `listed.ContainsKey(skill + "/SKILL.md")`.

### C2-R13: nit. Tray item states

- `_knowledgeCheck.Enabled = status.Installing is null` (`TrayIcon.cs:204`) contradicts §13.4 ("a tray command while one runs waits its turn"), and Roll back stays enabled meanwhile. Pick one rule and apply it to both items.
- Before the first operation ends, the status line reads "Knowledge: none installed" while lookups say "loading". Show "Knowledge: loading…" until the first `RefreshStatus`.

### C2-R14: nit. The fake feed needs IPv6

`FakeKnowledgeFeed.ListenOnBothLoopbacks` (:80-97) throws after 20 tries when `::1` cannot be bound, for example with IPv6 disabled or `AddressFamilyNotSupported`. Fall back to v4 only when the v6 failure is not `AddressAlreadyInUse`. `FailWith500` is read from other threads: make it `volatile`.

### C2-R15: nit. Small items

- `--test-kit-version` puts its marker into the User-Agent ("SW-Agent/<v> (Kit x)"), because `BridgeVersion` serves both the UA and the refusal key. Debug and fake-feed only, so this is harmless. Splitting the two (`RefusalKey`) keeps the UA as specified.
- `Extract`'s entry-count check runs after `ZipArchive` has parsed the whole central directory. Downloads are bounded by the 64 MiB asset cap (about 1.4 M entries in the worst case); local Debug zips are not bounded.

## The builder's ten questions

1. **Asset-check failures (no asset, not uploaded, no digest, too large) are transient: agree.** §13.2 defines a refusal as §13.3's checks after a complete download. An asset still uploading, or a release published before its asset, really is transient. A permanently broken release costs one API request an hour, well inside the anonymous limit of 60 an hour.
2. **Refusals remembered per bridge version, and a `--test-kit-version` bridge counts as another version: agree.** But R3 defeats this today (304), and R15 notes the UA side effect.
3. **`--install-pinned-knowledge --instance` needs `--test-knowledge-feed`: agree.** This is §2's "never from GitHub" for test instances, enforced at parse time.
4. **Repair without `current.json` deletes nothing; an unreadable one is rewritten empty: agree for missing and for invalid JSON. Change for I/O errors** (R2.2): a file that cannot be *read* must be a transient failure, not rewritten.
5. **Local zip of the current version: the same package does nothing, a different one is refused: agree.** It never replaces the current folder or its open index in place (C1 R7's reasoning).
6. **Rollback adds the version rolled back from to `skipped` only when it is newer; rolling back again removes the target: agree.** Skipping an older version could never matter, because it is never offered.
7. **A pending update changed on disk gives "the pending update changed; open the review again" and the broken package is deleted: agree.** Two conditions:
   - delete only for content problems, not I/O (R2.4);
   - make the release offerable again (R3), or it is gone until the next release.
8. **`knowledge-check` answers `ok:true` with "<kind>: <text>" even for refused or failed checks: agree.** The command ran, and its outcome is the answer §17 asks for. Tests parse the kind.
9. **"Check for knowledge updates" is hidden on a bridge with no source: agree.** Only a Debug test instance has no source.
10. **After a pinned install mid-run, the next check runs at once; at start it waits 2 minutes: agree.** A pinned install writes no `lastCheck`, and a check straight after installing the floor is the right next step. R1's floor must not delay a check that follows a *success*.

## What is sound

- **Extraction:**
  - path rule (regex, trailing dot, device names with extensions, length and segment limits);
  - duplicate names ignoring case;
  - `S_IFLNK` from the external attributes;
  - file-vs-folder clash;
  - directory entries ignored;
  - bytes counted as actually written, with `CreateNew` so nothing is overwritten;
  - `InvalidDataException` → refused.
- **Step 5:** both directions of "exactly `files`"; size and SHA-256 for each file; scripts matched against the `scripts/` folders, their combined hash, and `effects`, `irreversible` and `status` deep-compared with `script.json`.
- **The release client:**
  - redirects are off in the handler and followed by hand, at most 5, each target checked by `Allows` (HTTPS, or the feed's exact scheme, host and port);
  - no cookies, credentials or decompression;
  - the User-Agent is only `SW-Agent/<version>`;
  - 30 s for the API; byte counting on downloads with "more than size" and "fewer than size" both transient;
  - the partial file is deleted on every failure, and a cancellation from shutdown is told apart from a timeout.
- **§13.2's order of decisions** is in the right order: tag → offered → asset checks → download.
- **The ETag is written only by `End`.** `Transient` keeps the old one. This is correct as far as it goes; R3 is about what a 304 means afterwards.
- **No HTTP at all without a source:**
  - `KnowledgeSource.For` returns null for `--instance` without a feed;
  - every HTTP path checks the source first;
  - `Reschedule` is a no-op;
  - a unit test asserts that the handler factory is never called.
- **The knowledge lock:**
  - a `FileShare.None` file, held across async work with `using`;
  - sharing and lock violations retried every 500 ms;
  - 5 minutes for the CLI, unlimited for the bridge;
  - every holder runs `Prepare` (the repair) first;
  - staging is emptied in `finally` under the lock;
  - the CLI modes run before the mutex.
  The two-process test (`The_cli_mode_in_another_process_waits_for_the_lock`) checks this for real.
- **`KnowledgeService`'s switch:**
  - the new index is opened outside the lock;
  - one reference swap;
  - each `Loaded` keeps its own user count, and `Enter` happens under the service lock, so nothing enters a retired package;
  - the old index is disposed (pool cleared) when its last user leaves;
  - lookups never touch the queue or the knowledge lock.
  The many-threads swap test covers it.
- **Crash ordering in `MakePending` and `Install`:**
  - the release file is written before the rename;
  - `current.json` is written with `AtomicFile` after the folder is in place;
  - the repair removes orphans of either half.
  Lost pending updates are R3's problem, not data corruption.
- **Repair:**
  - an unusable current falls back to a usable previous, else to none (then the pinned install);
  - the schema-1 `0.0.0+<sha>` folder can never become `previous` (Phases A-B wrote no `current.json`) and is deleted at the first install;
  - rollback is never offered below the pin;
  - index sweeping keeps current, previous and pending by hash.
- **The single queue:** one `SemaphoreSlim`, the status refreshed before the next operation starts, `StopAsync` cancelling and waiting 10 s, pipe commands that answer only once their action has ended.
- **Pending bound to (version, `package.json` SHA-256)**, with every file re-hashed before install.
- **Status:** `sw_status`'s `versions.package` is read live; the summary mentions a pending update; `full` adds `knowledge`; `status.json` has `knowledge: {version, pending}` and is refreshed on `Knowledge.Changed`.
- **Tray:** items and visibility as §17; a balloon click acts on the last balloon (every balloon sets or clears the action).
- **Release builds:** they refuse every C2 test switch at parse time, and the knowledge pipe commands are compiled only under `#if DEBUG`.
- **The pin:** `knowledge.pin` in the new format, checked by the csproj regex. The real-package fixture downloads it by direct URL and checks the digest, and CI runs it.
- **The `WorkerSupervisor.RecycleAsync` fix (5a1d152):**
  - `_stopRequested` is read under `_gate`;
  - `StopAsync` sets it before it writes `Command.Stop`, and the loop ends its waiters under `_gate`, so a waiter is either refused at once or ended by the loop;
  - the two tests now ask for the stop from `Changed` the moment the state turns `recycling`, which removes the polling race.
- **The fake feed:** it listens on both loopbacks on one port, which avoids the 2 s refused-`::1` delay. It has ETag and `304`, `500`, short bodies, and a request log.
