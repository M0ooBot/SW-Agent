# Write speed: 722f08ed against fff1c8fb on the "real" set

Measured 2026-12-25 on SolidWorks 2026 SP0, Debug test instances in Auto mode, SolidWorks window visible (2066 x 922). Old is
722f08ed, new is fff1c8fb. Target (owner): writes 3 s typical, 10 s slow.

## Limits, first

- **The set failed its acceptance test.** With the weights and limits frozen beforehand, the old build does not reproduce the real
  figures (table below). Nothing was tuned to make it pass. Read every number as indicative, not as "what real work takes".
- The three writes on the large parts (44 % of the weight) have **one round each, taken beside a long CFD run on 8 cores**. There is
  no quiet old/new pair for them, and no loaded rounds of the other writes, so the effect of the load on each build is not known.
- The other writes have 3 alternating rounds on a quiet PC (Windows CPU about 17 %).
- SolidWorks 2024 was not measured, although about half of the real writes were on 2024.
- `reads+snippet` is not part of either build's default and was not measured here.
- The fixtures are generated. One was corrected once (the part used for first save and export, see below).

## Full mix, as far as measured

Weighted by the counts of real writes. "Script" is the time the agent's snippet ran; "SW-Agent" is the rest of the call.

### Quiet writes only (167 of 301 weight, 55 %; 3 rounds)

| | Median | p90 | Within 3 s | Within 10 s |
|---|---|---|---|---|
| Total, old | 9.2 | 39.1 | 15 % | 57 % |
| Total, new | 7.0 | 11.9 | 23 % | 85 % |
| Script, old | 5.9 | 9.8 | 36 % | 93 % |
| Script, new | 1.8 | 6.7 | 53 % | 100 % |
| SW-Agent, old | 3.1 | 34.7 | 50 % | 66 % |
| SW-Agent, new | 1.8 | 10.1 | 62 % | 87 % |

### All writes (301 of 301; quiet rounds plus the one mostly loaded round of the large-part writes)

| | Median | p90 | Within 3 s | Within 10 s |
|---|---|---|---|---|
| Total, old | 11.7 | 215.9 | 8 % | 32 % |
| Total, new | 11.3 | 282.7 | 13 % | 47 % |
| Script, old | 9.8 | 211.6 | 20 % | 51 % |
| Script, new | 6.7 | 280.2 | 29 % | 55 % |
| SW-Agent, old | 2.8 | 26.9 | 52 % | 81 % |
| SW-Agent, new | 2.0 | 6.1 | 79 % | 93 % |

Do not compare the two p90 totals in this table. Both are one write (dump and suppress on the large part): the old sample was quiet
for all but its last 45 s, the new one ran wholly under load.

## Per write

Median seconds, old → new.

| Write | Documents | Total | Script | SW-Agent | Rounds |
|---|---|---|---|---|---|
| Suppress a component (checked) | 10 | 600.0 → 94.0 | 2.4 → 0.6 | 597.6 → 93.3 | 3 |
| New part (checked) | 1 | 5.1 → 3.4 | 3.3 → 2.8 | 1.8 → 0.6 | 3 |
| Drawing edit and PDF | 1 | 6.9 → 7.0 | 6.6 → 6.6 | 0.3 → 0.3 | 3 |
| Drawing edit and PDF, assembly open | 41 | 13.2 → 7.6 | 5.9 → 6.1 | 7.3 → 1.5 | 3 |
| STEP export (checked) | 1 | 27.5 → 8.4 | 10.2 → 3.8 | 17.3 → 4.6 | 3 |
| First save (checked) | 1 | 31.6 → 6.6 | 4.4 → 1.2 | 27.6 → 5.4 | 3 |
| First save (checked) | 8 | 59.4 → 11.8 | 6.1 → 1.8 | 53.3 → 10.0 | 3 |
| Dimension of a loaded part (checked) | 10 | 10.4 → 6.6 | 0.6 → 0.6 | 9.8 → 6.1 | 3 |
| Dimension of a loaded part (checked) | 33 | 28.3 → 17.1 | 0.7 → 0.6 | 27.6 → 16.5 | 3 |
| Read with unsaved parts open | 6 | 3.0 → 1.9 | 0.2 → 0.1 | 2.8 → 1.8 | 3 |
| Dump, suppress, rebuild on the large part | 9 | 215.9 → 282.7 | 211.6 → 280.2 | 4.3 → 2.5 | 1, loaded |
| Open the large part, read errors | 1 | 11.7 → 11.3 | 11.4 → 11.0 | 0.3 → 0.3 | 1, loaded |
| The same with another large part unsaved | 2 | 14.3 → 13.6 | 11.7 → 11.3 | 2.6 → 2.3 | 1, loaded |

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

2 quiet rounds for the writes without the large part; 1 for those with it, mostly beside the CFD run. The large-part generator makes 90 cuts of 60 holes each, which
rebuilds far more slowly than the real part did (about 100 features; the real script took 28 s typically).

## What cannot reach the target, and why

1. **Work inside the script.** With SW-Agent's time at zero, on the new build 47 % of the quiet writes (by weight) still take over
   3 s, and on the whole mix 71 % do: opening a large part (7 to 17 s), rebuilding it (about 49 s per forced rebuild on the fixture),
   drawing save and PDF (6 to 7 s), a new part (3 s). 3 s typical is not reachable for this mix. docs/spikes/write-real-gap.md found
   the same from the real records (33 % within 3 s with no added time).
2. **10 s slow** is within reach only for the writes on small and medium models: their script p90 is 6.7 s. It is not reachable for
   writes on parts of hundreds of MB.
3. **SW-Agent's own time still to remove** (new build): component suppression 93 s (of which the refused first try about 33 s),
   loaded-part dimension 16.5 s with 33 documents open and 6 s with 10, first save 10 s with 8 windows, export 4.6 s, first save
   5.4 s with 1 window. Without these, the quiet writes would be near their script times.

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
