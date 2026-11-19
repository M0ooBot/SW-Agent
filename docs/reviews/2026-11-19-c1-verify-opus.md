# Verification: C1 review fixes (opus, 2026-11-19)

Branch `phaseC-c1` at 7749c14 (the fix commit, on 3d49802, the merge of `origin/phaseC` with the SPEC/03 rulings of 01e3010).
I checked it against `docs/reviews/2026-11-19-c1-code-review-opus.md` (R1–R11, and its answers to the
builder's questions) and against SPEC/03 as amended: §8.3 encoding, §12.3 and the `on` column, §12.4, and §13.1 index naming.
I read `git diff 7d152dd..7749c14` (src, tests, SPEC, DESIGN) and SW-Macro-Database-v2's `lookup.py`. I edited no source.

How I checked it:
- **Full check** (`check.cmd` on an rsync mirror): build 0 warnings. Core 473, Win32 28, Host 680, Shim 288, EndToEnd 18 all pass.
  Bridge: 621 total, 9 skipped (the real-package tests, with no zip set), and **1 failure**:
  `Watchdog.HeldCallTests.Progress_goes_to_a_call_with_a_progress_token_and_never_to_one_without`
  (progress order [2, 1], expected [1, 2]). The diff does not touch that test, and it passed 5 times out of 5 when run alone.
  It is a load-dependent flake that was already there; see V6.
- **Real package:** I built a v2.0.0 zip from SW-Macro-Database-v2 at 26ebfc4 (`git archive` into a scratch folder,
  then `tools/build_package.py`) and ran the `SwAgent.Bridge.Tests.Knowledge` namespace with `SWAGENT_KNOWLEDGE_ZIP`:
  **270 passed, 0 failed, 0 skipped**. That includes `Every_entry_gotcha_ledger_row_and_script_loads` (R1) and
  the ranking-parity test against `lookup.py`.
- **A scratch console app** (net10.0, Microsoft.Data.Sqlite 10.0.15, outside the repo) to test two library claims the fix relies on (V1, V3).
- **R3/R4 on the real ledger:** I ran the new carry rule over the real `api-ledger.json` (456 rows), as a JS copy of the C# rule with the same regex:
  - `IFace2.GetSurface`, `IEdge.GetCurveParams2` and `ICurve.Evaluate2` each return only the Geometry interrogation row, with no note.
  - `IView.GetNext` returns every match, with the note.
  - `INote.GetNext` returns only the IView section's row.
  - The `on` names found across the ledger are 15 real interfaces (IBody2 … IVertex), with no false positives.

**Verdict: fix first. The fix is small (V1); the rest can ride along or go on C2's list.** All 11 findings are fixed.
One fix rests on a false claim: the comment that "the JSON reader refuses invalid UTF-8 itself" (V1).

## Part 1: the C1-R findings

| R | Verdict | Why |
|---|---|---|
| R1 | FIXED | The `NotEmpty(r.Members)` assertion is gone. The real-package run passes (270/270). |
| R2 | FIXED | `full` always adds `recipePath`. The recipe is left out whenever the whole entry plus the recipe would pass the cap, and the summary points at `db_entry(section: "recipe")`. Only then is the markdown fitted. A test with a recipe over 25,000 characters checks the cap, the missing `recipe`, the uncut markdown and the summary. The spec has no matching text (V4). |
| R3 | FIXED | `Match` uses the effective interface: a qualified member answers only to its own qualifier, and an unqualified one to the row's interfaces. Tests cover `IView.GetNext` (note), `INote.GetNext` and `IView.GetNextView`. The real ledger behaves the same (see above). |
| R4 | FIXED | This is the reader alternative, which 01e3010 wrote into §12.3. `LedgerRow.Interfaces` is the section interface plus `InterfaceNames(on)` (`I[A-Z]…` names before any `(`, and none followed by `.`). Unit tests cover the `on` shapes; fixture rows cover two `on` interfaces and "IRefPlane feature (from …)". |
| R5 | PARTLY | The text files (`.md`, `.csx`, `search.sql`) decode with strict UTF-8, and a BOM is refused for every file, JSON included. That matches amended §8.3 and C0's new `tools/textfile.py`. **But invalid UTF-8 inside a JSON string is not refused** (V1). |
| R6 | FIXED | (a) Only blank lines may come before the first block, as in `lookup.py`'s `read_blocks`, and the comment test was changed. (b) `HasCode` refuses a block with code after its first `;` outside literals and comments, which is Python's `lstrip_sql` rule. It is tested on quotes, doubled quotes, `[]`, backticks, `;;` and trailing comments. I confirmed that Microsoft.Data.Sqlite does run `SELECT 1; SELECT 2` without complaint, so the check is needed. |
| R7 | FIXED | The index is `index\<version>-<sha8>.db` (§13.1 as amended), with the full hash still checked in `swagent_package`. A test builds a second same-version index while the first is held open by a pooled connection. Old files are never swept (V5). |
| R8 | FIXED | `OpenOrBuild` runs both search blocks after opening or building, on the reuse path too, and turns failures into `KnowledgePackageException` naming the block. Create blocks are wrapped the same way. Tests cover a missing column, a bad ORDER BY, a bad create, and the service answering `not_found` at load. The comment's "selects the wrong type" is not caught (V3). |
| R9 | FIXED | `params` must be an array and `openTargets` a boolean. The lenient test was replaced by three refusal cases. |
| R10 | FIXED | Only JSON `null` means "no query". `""` is now a miss, as `lookup.py`'s `got != v["text"]` makes it. The builder writes `null`, and a test asserts the `'?!'` → `''` miss. |
| R11 | FIXED | The note is "no csharp gotcha names IFeature; csharp gotchas for …", and plain "gotcha" for `any`. Both are tested. |

Spec questions: Q1 (§12.4 always-list) is in the spec (b8bb034), and the code and tests ignore `language` for `always`.
Q2 is R4, Q6 is R10, and Q7 is R6, R9 and the BOM rule. The other answers needed no change.

## Part 2: new problems

### V1 (minor, should go in before merge): invalid UTF-8 inside a JSON string escapes as `InvalidOperationException`
- **Where:** `KnowledgePackage.ParseObject` (`KnowledgePackage.cs`, the comment "The JSON reader refuses invalid UTF-8 itself").
- **Evidence:** in the scratch app:
  - `JsonNode.Parse` on `{"t":"a\xE9b"}` **succeeds**.
  - The `TryGetValue<string>` that `NullableText`/`TextList` call then throws
    `InvalidOperationException: Cannot transcode invalid UTF-8 JSON text to UTF-16 string`.
  - With the bad byte in a **key**, `JsonNode.Parse` itself throws `InvalidOperationException`, not `JsonException`.
- **Effect:**
  - Neither exception is a `KnowledgePackageException`, so it passes `KnowledgeService.LoadLocked`'s filter. Every tool call then
    fails at the protocol level and retries the load each time: R8's failure mode, for a different cause.
  - C2's verifier, which loads with this reader, would crash rather than refuse.
  - `lookup.py` refuses the same file (`UnicodeDecodeError` → `PackageError`), so §8.3's "both readers decode strictly" does not hold for JSON.
- **Fix:** in `ReadJson`, check the bytes first (`StrictUtf8.GetString(bytes)`, or `System.Text.Unicode.Utf8.IsValid(bytes)`) and refuse with
  "<file>: not valid UTF-8". Or catch `InvalidOperationException` around the whole load. Add a test with `0xE9` inside a
  `manifest.json` title, and correct the comment.

### V2 (nit): `DataRoot.IndexPath(version)` still names the old `<version>.db`
- `src/SwAgent.Core/DataRoot.cs:156` and `DataRootTests.cs:19` are no longer used by `src/`, and they contradict §13.1.
  C2 or C3 code could pick them up. Remove them, or make them take the hash and have `KnowledgeIndex.PathFor` call them.
  There would then be one version check (`DataRoot.CheckVersion`) instead of `PathFor`'s own.

### V3 (nit): the load probe does not catch "selects the wrong type"
- **Evidence:** in the scratch app:
  - Microsoft.Data.Sqlite's `GetInt32` on a TEXT value `'abc'` returns **0** without an exception.
  - `GetString` on an INTEGER returns its text.
- **Effect:** a `gotchas.search` that selects `title` (or an `entries.search` that selects `rowid`) passes `Probe` and returns wrong ids at every lookup.
- **Fix:** the probe already reads one row. Assert that the value read is a known entry id or gotcha number (`Entry(id)` / `Gotchas` contain it),
  and that the row is there at all: the probe uses the first title's words, so a row should come back. Alternatively, drop the claim from the comment.

### V4 (spec nit): §12.2 does not describe `recipePath` or the left-out recipe
- §12.2 still reads "`full`: the whole entry, plus `recipe` (the sidecar's code) when there is one". The code adds `recipePath` always and
  sometimes leaves out `recipe`; `mcp-tools.json` was updated, the spec was not. A one-line amendment by the coordinator.
- Also: when the markdown alone is over the cap, a short recipe is left out too, and the summary still says the recipe is "too long to show
  beside the entry". This follows the review's rule, but the wording is wrong in that case. Say "does not fit beside the entry".

### V5 (spec gap, C2): nothing sweeps old index files
- Each same-version package with new content (dev zips, test instances, repair) now adds an `index\<version>-<sha8>.db` that is never deleted.
  DESIGN.md's data-root table says "unused ones swept", but neither §13.1 nor any batch assigns the sweep.
- Put it in C2: under the knowledge lock, after a switch, once the old `KnowledgeTools` is released, delete `index\*.db` other than
  the current and `previous` packages' files. A sweep that cannot delete a file still open skips it.
- Leftover note: on an 8-hex prefix collision at the same version (odds about 2^-32), the code falls back to R7's rebuild over an open file.
  The full-hash check keeps that safe, and it is acceptable.

### V6 (outside the diff): `HeldCallTests` progress-order flake
- It failed once under full-suite load ([2, 1] for [1, 2]) and passed 5 times alone. AGENTS.md asks for flakes to be fixed. It does not
  block this merge, but it should be logged for whoever owns the watchdog.

### Checked and sound
- **Index naming and opening across threads:**
  - Each package has its own path, so a load never moves a file over another package's open index.
  - Two loaders of the same package fall back to the existing "move failed but what is there is current" path.
  - `Probe` failures dispose the index before rethrowing, and `LoadLocked` assigns `_index` only after a successful `OpenOrBuild`.
  - `PackageJsonSha256` is lower-case hex (`ToHexStringLower`), so the name is stable.
- **`HasCode`:**
  - It handles `--` and `/* */` comments, an unterminated block comment (treated as running to the end, like Python's `lstrip_sql`), the
    four quote styles with doubled closing quotes, and `;;`.
  - A trigger body with internal `;` would be refused, but no block of §8.3 can need one.
  - `char.IsWhiteSpace` is a little wider than SQLite's ASCII whitespace. That is harmless.
- **The `full` cap logic:** it measures with the same `ToJsonString().Length` as `ResultText.Fit`. `recipePath` is the package-relative
  sidecar path, like `recipe`-section `path`.
- **`ReadText`** refuses a BOM before decoding, so no U+FEFF can reach the index.
