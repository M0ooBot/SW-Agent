# C2 updater verification

The independent Sol reviewer approved `6ba8347` for integration into `phaseC`.
The Windows Debug suites passed 2,374 tests with three skips. The Release build
completed with zero warnings and zero errors.

- A separate CLI process installed the pinned v2.0.0 release into an isolated
  running bridge. The bridge reported the change and answered `sw_status` and
  `db_search` through the shim without restarting.
- On Windows, versions that differ only by letter case can name the same package
  directory. The final implementation protects serving and retained directories
  using Windows path identity. Version ordering still follows SemVer.
- The reviewer reproduced loss of the sole installed package after damaging a
  scratch instance's `current.json`. The state watcher previously ran cleanup
  following the empty-state repair. Repeating the same real-process scenario
  with the fix preserved the installed package. The builder also verified that
  the SQLite index survived.
- The updater covers retry scheduling after cache-write failures, re-evaluation
  of cached release metadata after HTTP 304, and transient filesystem failures.
  A pending replacement commits before the old pending package can be retired.

The preceding [C2 code review](2026-11-19-c2-code-review-opus.md) contains the
original reproduction details and findings. Live client installation and
SolidWorks acceptance are scheduled for C4.
