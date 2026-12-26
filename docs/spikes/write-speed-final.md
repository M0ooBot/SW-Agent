# Write speed: 722f08ed against fff1c8fb on the "real" set

Measured 2026-12-25 on SolidWorks 2026 SP0, Debug test instances in Auto mode, SolidWorks window visible (2066 x 922). Old is
722f08ed, new is fff1c8fb. Target (owner): writes 3 s typical, 10 s slow.

## Limits, first

- **The set failed its acceptance test.** With the weights and limits frozen beforehand, the old build does not reproduce the real
  figures (table below). Nothing was tuned to make it pass. Read every number as indicative, not as "what real work takes".
- The three writes on the large parts (44 % of the weight) have **one round each, taken beside a long CFD run on 8 cores**. There is
  no quiet old/new pair for them, and no loaded rounds of the other writes, so the effect of the load on each build is not known.
- Builds or tests of other work also ran during 5 of those 6 large-part samples, so their load was not the CFD run alone.
- The other writes have 3 alternating rounds on a quiet PC (Windows CPU about 17 %).
- SolidWorks 2024 was not measured, although about half of the real writes were on 2024.
- `reads+snippet` is not part of either build's default and was not measured here.
- The fixtures are generated. One was corrected once (the part used for first save and export, see below).

## Full mix, as far as measured

Weighted by the counts of real writes. Two ways of splitting a call:

- **Acting to Verifying** (both builds, from the change records): the stretch in which the snippet runs. It also holds SW-Agent's own
  checks and copies made inside it, so it overstates the script's time. "Rest of call" is the total less this.
- **Logged script** (new build only, from its phase log): the snippet with its saves and rebuilds. "SW-Agent" is the total less this.
  The old build writes no phase log, so **its rows cannot be corrected** and must not be read against the logged rows.

### Quiet writes only (167 of 301 weight, 55 %; 3 rounds)

| | Median | p90 | Within 3 s | Within 10 s |
|---|---|---|---|---|
| Total, old | 9.2 | 39.1 | 15 % | 57 % |
| Total, new | 7.0 | 11.9 | 23 % | 85 % |
| Acting to Verifying, old | 5.9 | 9.8 | 36 % | 93 % |
| Acting to Verifying, new | 1.8 | 6.7 | 53 % | 100 % |
| Rest of call, old | 3.1 | 34.7 | 50 % | 66 % |
| Rest of call, new | 1.8 | 10.1 | 62 % | 87 % |
| **Logged script, new** | 1.0 | 6.6 | 63 % | 100 % |
| **SW-Agent, new** | 2.1 | 11.0 | 62 % | 85 % |

### All writes (301 of 301; quiet rounds plus the one mostly loaded round of the large-part writes)

| | Median | p90 | Within 3 s | Within 10 s |
|---|---|---|---|---|
| Total, old | 11.7 | 215.9 | 8 % | 32 % |
| Total, new | 11.3 | 282.7 | 13 % | 47 % |
| Acting to Verifying, old | 9.8 | 211.6 | 20 % | 51 % |
| Acting to Verifying, new | 6.7 | 280.2 | 29 % | 55 % |
| Rest of call, old | 2.8 | 26.9 | 52 % | 81 % |
| Rest of call, new | 2.0 | 6.1 | 79 % | 93 % |
| **Logged script, new** | 6.6 | 280.0 | 35 % | 55 % |
| **SW-Agent, new** | 2.3 | 6.5 | 79 % | 92 % |

Do not compare the two p90 totals in this table. Both are one write (dump and suppress on the large part): the old sample was quiet
for all but its last 45 s, the new one ran wholly under load.

## Per write

Median seconds, old → new.

The last two columns are the new build's logged split; the two before them are the old-against-new split from the change records.

| Write | Documents | Total | Acting to Verifying | Rest of call | Rounds | New: logged script | New: SW-Agent |
|---|---|---|---|---|---|---|---|
| Suppress a component (checked) | 10 | 600.0 → 94.0 | 2.4 → 0.6 | 597.6 → 93.3 | 3 | 0.6 | 93.4 |
| New part (checked) | 1 | 5.1 → 3.4 | 3.3 → 2.8 | 1.8 → 0.6 | 3 | 1.1 | 2.3 |
| Drawing edit and PDF | 1 | 6.9 → 7.0 | 6.6 → 6.6 | 0.3 → 0.3 | 3 | 6.6 | 0.4 |
| Drawing edit and PDF, assembly open | 41 | 13.2 → 7.6 | 5.9 → 6.1 | 7.3 → 1.5 | 3 | 5.5 | 2.1 |
| STEP export (checked) | 1 | 27.5 → 8.4 | 10.2 → 3.8 | 17.3 → 4.6 | 3 | 2.3 | 6.1 |
| First save (checked) | 1 | 31.6 → 6.6 | 4.4 → 1.2 | 27.6 → 5.4 | 3 | 0.8 | 5.8 |
| First save (checked) | 8 | 59.4 → 11.8 | 6.1 → 1.8 | 53.3 → 10.0 | 3 | 0.9 | 10.9 |
| Dimension of a loaded part (checked) | 10 | 10.4 → 6.6 | 0.6 → 0.6 | 9.8 → 6.1 | 3 | 0.6 | 6.1 |
| Dimension of a loaded part (checked) | 33 | 28.3 → 17.1 | 0.7 → 0.6 | 27.6 → 16.5 | 3 | 0.6 | 16.5 |
| Read with unsaved parts open | 6 | 3.0 → 1.9 | 0.2 → 0.1 | 2.8 → 1.8 | 3 | 0.0 | 1.9 |
| Dump, suppress, rebuild on the large part | 9 | 215.9 → 282.7 | 211.6 → 280.2 | 4.3 → 2.5 | 1, loaded | 280.0 | 2.7 |
| Open the large part, read errors | 1 | 11.7 → 11.3 | 11.4 → 11.0 | 0.3 → 0.3 | 1, loaded | 11.0 | 0.3 |
| The same with another large part unsaved | 2 | 14.3 → 13.6 | 11.7 → 11.3 | 2.6 → 2.3 | 1, loaded | 11.2 | 2.4 |

No write failed and no write left `CommandInProgress` set in the timed rounds. The new build kept the same recovery level as the old
one on every write.

Both builds refused the first try of the component suppression in every round ("The live assembly update stamp changed during
checkpoint capture", 155 to 156); the retry passed, and both tries are in the time (old about 202 s refused out of 600, new about 33 s
out of 94). The fixture assemblies open with the load warning "needs rebuild", which may be why this assembly does it every time.

## Acceptance (old build, frozen limits)

| Write | Old build | Should take | Within a factor of 1.5 |
|---|---|---|---|
| Drawing | 11.5 | 13 | yes |
| Dump and suppress, large part | 215.9 | 28 | **no**, far slower |
| Open and read errors | 11.7 | 10 | yes |
| The same, unsaved | 14.3 | 10 | yes |
| Read with unsaved parts | 2.9 | 6 | **no**, faster |
| First save | 50.6 | 67 | yes |
| STEP export | 29.5 | 57 | **no**, faster |
| Loaded dimension | 18.8 | 20 | yes |
| Over all, median / p90 | 11.7 / 215.9 | 16.8 / 65.9 within a quarter | **no** |

This verdict was put together from two runs, merged: the writes without the large part and, later, those with it. 2 quiet rounds for the writes without the large part; 1 for those with it, mostly beside the CFD run. The large-part generator makes 90 cuts of 60 holes each, which
rebuilds far more slowly than the real part did (about 100 features; the real script took 28 s typically).

## What can and cannot reach the target

1. **3 s typical, whole mix: not reachable with the scripts as written.** Drawings and the large-part writes carry 65 % of the weight,
   and each takes over 3 s in the script alone (logged, new build: drawings 5.5 to 6.6 s, opening a large part about 11 s, dump and
   suppress 280 s). With SW-Agent's time at zero, 65 % of the whole mix would still take over 3 s. This rests on one loaded round of
   the large-part writes and on the real records (docs/spikes/write-real-gap.md).
2. **3 s typical, small and medium models: not excluded.** Their own logged script median is 1.0 s, although 37 % of their weight
   (the drawings) takes over 3 s in the script. A drawing script spends it mostly in save, open and PDF export. In one sample 1.7 of
   6.6 s went into 41 calls to `INote.GetNext`; the other drawing samples spent under 0.1 s there.
3. **10 s slow, small and medium models: within reach but not met** (new build: p90 11.9 s, 85 % within 10 s).
4. **10 s slow, large parts:** not reachable for writes that rebuild a large part. Opening one and reading its errors is undecided:
   its one round included a save, and without it took about 9.3 s, under load. The dump fixture is about eight times slower than the
   real write (216 s against 28 s), so its figure says little about the real one.

## What would still help most

Seconds per write on the new build, quiet unless said. These are where the time is, not measured savings.

1. **Component suppression: 93 s of SW-Agent's time** (total 94 s). About 33 s is the refused first try (the stamp change), and in
   the retry about 21 s is `protectedParts` and 21 s `restoreSession`.
2. **Dimension of a loaded part with 33 documents open: 16.5 s** (total 17.1 s): `snapshotDiff` 9.1 s, `snapshot` 4.5 s.
3. **First save with 8 windows: 10.9 s** (total 11.8 s): `reopenedCopy` 2.6 s, `snapshotDiff` 2.0 s, unattributed 1.2 s,
   `backup` 1.1 s.
4. **Scripts.**
   - One bulk read instead of a dump before and after, and fast mode over the snippet: write-real-gap.md estimates about 17 s per write
     it touches. An estimate from the real records, not measured here.
   - No forced rebuilds: each took about 49 s on the large fixture, and the dump-and-suppress script forces two.
   - The drawing scripts' note loop: up to 1.7 s, seen once; usually under 0.1 s.

## The large part

The frozen fixture asks for 350 MB with 90 cut features. It reaches that size through **151 configurations** of display data (150 in
the file the runs used). The generator was changed to add configurations in batches without rebuilding and saving after each one; the
fixture's definition did not change. SolidWorks clamps the tessellation deviation at about 0.27 mm for this model, so finer
tessellation was not an option.

What is known about the real files: parts of 300 to 430 MB, about 100 features, about 7 s to open and 17 s to copy. Their number of
configurations is not known from the records. On the trial file a forced rebuild took 48.5 s with 1 configuration and 49.3 s with
151, so the rebuild time, which dominates the dump-and-suppress write, does not depend on the number of configurations. Opening took
9.7 s on the trial and 7.2 to 16.7 s on the fixtures, close to the real figure. No write was seen to depend on the number of
configurations, but none was timed at two configuration counts apart from that rebuild.

## Changes to the set made while running it

- The part for first save and export was 100 sketches of point splines. The real parts' scripts build curve features through points
  and loft them (42 curve-file and 39 composite-curve call sites against 3 sketch splines), and the splines changed the checked path
  (first save kept only an unverified copy, export was refused). It is now 96 curves (30 profiles of two curves each joined into
  composites, and 36 guides) and a loft. This was the one allowed correction. The loft stands in for the real boundary surface.
- Generator only: the small-scale large part is smaller, the generator's time and configuration limits are higher, export writes to
  its own folder.
- A write refused for the stamp is tried once more, as an agent does, with both tries in the time.

## Where the raw results are

`C:\SwAgentBench` on the measuring PC: `20261225-174146` (acceptance, old), `20261225-181601` (3 alternating rounds, quiet),
`20261225-200328` (large-part round). Each has `result-*.json` and `log.jsonl`.
