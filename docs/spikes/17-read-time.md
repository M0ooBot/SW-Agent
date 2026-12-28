# Spike 17: where the time of a read goes

Investigation, 2026-12-28, on write-speed at 254f770d. No product change. Marks: **[M]** measured here or read from the installed
instance's logs, **[D]** derived from those and the code, **[E]** an estimate.

## Answer

1. **A read is slow because each of our calls is slow, not because we make too many.** SolidWorks updates its interface around every
   call from another process while `CommandInProgress` is false. Write jobs hold the flag over their own reads; read jobs do not.
   With the flag held and 16 documents open, the same reads took about a tenth of the time or less on 2026 and 2024, and returned the
   same values [M].
2. **On the owner's real mix reads are a small part of the waiting: 2 %.** 474 s of 24,628 s of worker time, 2026-12-07 to 12-23 [M].
   Reads are worth fixing for how the tool feels. It will not cure "every request is slow": 98 % is writes.
3. **The verified read that takes 7 s or more is almost never used by the owner's agents.** 4 of their finished reads were verified (all
   extension jobs, 3.5 to 4.0 s), 65 were observed [M]. It would matter if agents followed the default more often.
4. **Do this first:** hold the flag over SW-Agent's own part of observed and verified reads. It drops no check. The candidates that read
   less save little after that, and one of them weakens a promise.

## 1. Where the time goes

SolidWorks 2026 (34.0.0, also the 2026 of the owner's records) and 2024 (32.5.0), own disposable sessions, Debug build,
`tools/spike17-read-time.py`, one hold of the measuring lock each, five counted rounds (2024: four). A CFD run shared the PC,
so the two ways took turns within each round. "Held" is the flag set from outside SW-Agent for the whole read, script included.
Evidence: `C:\SwAgentSpikes\read-time\`, `20261228-003053-2026` and `20261228-005307-2024`.
"Light" is a one-feature part, "heavy" a 60-feature part. The script is trivial (`ctx.SetResult(1)`) unless it says walk.

2026, median seconds [least, most]:

| Open | Read | Today | Flag held |
|---|---|---|---|
| 2 | verified, light part | 1.29 [1.24, 1.33] | 0.34 [0.32, 0.37] |
| 2 | verified, heavy part | 4.38 [4.37, 6.27] | 0.47 [0.42, 1.16] |
| 2 | observed, light part | 0.19 [0.18, 0.20] | 0.05 [0.05, 0.05] |
| 2 | observed, walk of the heavy part's tree and dimensions | 1.73 [1.63, 2.58] | 0.16 [0.14, 0.50] |
| 16 | verified, light part | 11.28 [11.21, 12.11] | 1.12 [1.11, 1.17] |
| 16 | verified, heavy part | 26.24 [21.56, 27.36] | 1.36 [1.17, 2.62] |
| 16 | observed, light part | 2.27 [2.21, 2.31] | 0.22 [0.21, 0.27] |
| 16 | observed, assembly | 2.45 [2.37, 2.49] | 0.23 [0.21, 0.39] |
| 16 | observed, walk of the heavy part | 8.20 [8.15, 9.69] | 0.41 [0.33, 0.99] |
| 16 | `sw_query` of `1` | 0.05 [0.04, 0.06] | 0.01 [0.01, 0.02] |
| 16, 3 unsaved | verified, light part | 34.68 [33.63, 36.25] | 3.27 [3.24, 3.44] |
| 16, 3 unsaved | observed, light part | 2.65 [2.63, 2.78] | 0.24 [0.23, 0.26] |

2024, the same:

| Open | Read | Today | Flag held |
|---|---|---|---|
| 2 | verified, light part | 2.98 [2.97, 3.01] | 0.59 [0.58, 0.60] |
| 2 | verified, heavy part | 10.43 [10.34, 11.79] | 0.56 [0.55, 0.58] |
| 2 | observed, light part | 0.48 [0.45, 0.50] | 0.08 [0.07, 0.09] |
| 2 | observed, walk of the heavy part | 4.20 [3.91, 6.59] | 0.18 [0.17, 0.18] |
| 16 | verified, light part | 19.36 [18.38, 21.37] | 1.77 [1.70, 1.84] |
| 16 | verified, heavy part | 43.83 [42.40, 44.56] | 1.89 [1.70, 3.01] |
| 16 | observed, light part | 3.74 [3.65, 4.00] | 0.39 [0.38, 0.39] |
| 16 | observed, assembly | 3.96 [3.95, 4.47] | 0.38 [0.37, 0.39] |
| 16 | observed, walk of the heavy part | 13.58 [13.52, 14.37] | 0.56 [0.45, 1.69] |
| 16, 3 unsaved | verified, light part (3 and 2 runs: time limit) | 49.28 [49.14, 49.35] | 5.04 [5.01, 5.07] |
| 16, 3 unsaved | observed, light part (3 and 2 runs) | 3.77 [3.72, 3.78] | 0.38 [0.38, 0.38] |

Every read succeeded. Each returned the same value both ways (not compared for 3 unsaved on 2024, which the time limit cut short; that
script returns a constant).

The steps of a verified read with 16 documents open on 2026, median seconds [M] (2024 divides the same way):

| Step (`VerifiedReadExecutor`) | Light, today | Light, held | Heavy, today | 3 unsaved, today | 3 unsaved, held |
|---|---|---|---|---|---|
| First look at each document (`ReadModelState.Capture`) | 3.42 | 0.38 | 10.42 | 14.81 | 1.44 |
| Second look at each document (the comparison pass) | 3.46 | 0.39 | 10.82 | 15.07 | 1.51 |
| Windows and selection, before and after | 2.27 | 0.20 | 2.27 | 2.51 | 0.22 |
| Dependencies, worked out four times | 1.28 | 0.09 | 1.27 | 1.57 | 0.09 |
| Subscribing to change notices | 0.43 | 0.03 | 0.42 | 0.48 | 0.02 |
| List of open documents, twice | 0.32 | 0.02 | 0.34 | 0.37 | 0.02 |
| Bridge, shim and everything outside the worker's read | 0.21 | 0.01 | 0.25 | 0.25 | 0.01 |
| Watching the files on disk | 0.03 | 0.01 | 0.02 | 0.03 | 0.01 |

- **There were no retries.** Every verified read made one comparison pass, so "changed during job" added nothing here.
- **A clean document that is not an input is already read cheaply.** Its content is not read: update stamp, save flag and configuration
  only (`ReadModelState.Capture`, `full: false`). It still costs 0.2 s per look today, for about ten calls [D].
- **An unsaved document is read in full, twice, even when it is not an input.** Three of them (one heavy) added 23 s.
- **A verified read copies nothing.** The file watch reads metadata and holds handles; it does not hash or copy files.
- **The bridge is not the cost.** In the owner's queries the time outside SolidWorks, queue and compile was 8 ms at the median, 39 ms at
  p90. Compiling was 21 and 126 ms [M].

**Does the fixture make it worse than real use? Yes, about 2.5 times per open document.** An observed read's own work took 142 ms per open
document here and 57 ms at the median in the owner's records (37 reads with 8 or more documents) [M]. Here every document has its own window and a CFD
run loads the PC. By the same ratio, a verified read of a light part in the owner's sessions would take about 4 to 5 s at 16 documents [E].
The bystander-units runs measured 7.0 to 8.1 s for it on 2026 and 10.4 to 10.9 s on 2024 on the same evening.

## 2. How often it matters for the owner

The installed instance's timing and worker logs, 2026-12-07 to 2026-12-23, read only. The number of open documents is the one in the
nearest unrestricted write's plan within 10 minutes, so it is approximate; verified and observed reads do not record it.

| Worker time | Jobs | Median s | p90 s | Total s | Share |
|---|---|---|---|---|---|
| Writes and cleanups, preflight and act | 900 | | | 24,153 | 98.1 % |
| `sw_query` | 160 | 0.51 | 4.4 | 259 | 1.1 % |
| Read-only scripts, observed | 65 | 1.8 | 5.0 | 156 | 0.6 % |
| `sw_feature_tree` | 30 | 0.50 | 3.6 | 34 | 0.1 % |
| Extension reads, verified | 4 | 3.7 | 4.0 | 15 | 0.1 % |
| `sw_references`, `sw_describe_document` | 684 | 0.01 | 0.03 | 11 | 0.0 % |

Finished jobs only. Seen by the agent, 50 of 1,061 read calls took over 3 s and 7 over 10 s.

| Open documents | `sw_query`: n, median, p90 | Observed scripts: n, median, p90 | Of an observed read, SW-Agent's own work: median, p90 |
|---|---|---|---|
| 1 to 3 | 34, 0.07, 1.9 | 6, 4.4, 9.2 | 0.04, 0.19 |
| 4 to 7 | 15, 0.14, 0.34 | 9, 0.37, 1.9 | 0.21, 0.51 |
| 8 to 15 | 21, 0.39, 4.9 | 4, 0.96, 1.0 | 0.68, 0.77 |
| 16 to 29 | 31, 0.75, 1.1 | 16, 1.9, 3.3 | 1.3, 2.1 |
| 30 or more | 18, 1.3, 6.4 | 15, 4.2, 5.9 | 2.6, 5.1 |
| not known | 41, 0.55, 4.5 | 15, 1.6, 3.3 | 1.3, 2.1 |

- **55 % of the time of observed reads was SW-Agent's own look at the session** (94 of 171 s, 77 reads including failed ones), and it grows
  with the open documents. The script itself took 0.25 s at the median.
- `sw_query` has no such look: its time is the agent's code. A tenth of the queries took 58 % of the time.
- Agents asked for `observed` by name in 76 of the 78 read scripts whose route the logs name. The default (`auto`) decided twice: once
  observed, once verified, and that one did not finish.
- Reads also wait for writes: 18 read scripts were refused at once because a write was running, and 5 reads gave up as busy (16 s in all).
- About one open document in seven was unsaved in the unrestricted writes' plans (median 0, p90 7).
- A read-only script sent through the unrestricted route counts as a write here.

## 3. What can be cut

Savings are of the 474 s of reads [E]. "After 1" is what an idea still saves once the flag is held.

| Rank | Change | Saving on the owner's mix | On a verified read, 16 open (3 unsaved) | Weakens "verified"? |
|---|---|---|---|---|
| 1 | Hold `CommandInProgress` over SW-Agent's own part of observed and verified reads | 70 to 85 s (15 to 18 %); an observed read at 16 or more documents 1.3 to 2.6 s shorter at most | 11.3 → about 1.1 s (34.7 → 3.3 s) | No: same reads, same comparisons |
| 2 | Hold it over Kit's own walks (`Kit.Read.FeatureTree`, `sw_feature_tree`) | about 60 s (13 %) | none | No |
| 3 | Hold it over the agent's read script and query as well | 5 to 270 s: unknown | none for a trivial script | No, but it is the agent's code under the flag |
| 4 | Skip the second look at a clean bystander when its notices are silent (the clean-documents rule) | about 0 | 3.5 s today, at most 0.4 s after 1 | No, if the rule is right; needs its live proof repeated for reads |
| 5 | Work out the dependencies less often, one list of open documents | about 0 | 0.8 s today, under 0.1 s after 1 | Slightly: each repeat closes a gap in which the set of files could change |
| 6 | Read unsaved bystanders by stamp only | about 0 | 23 s today, 2.2 s after 1 | **Yes.** Not advised |

**1. The flag over our own reads.** `JobRunner.CommandScope` starts the flag's scope only for write tools, and `JobCommandScope.Reads()` does
nothing without one. So `ReadModelState.Capture` already asks for the flag, and in a read job gets none. I found no recorded reason against
it: the work was specified for writes (SPEC/12, b480d610). To build: begin the scope for read-only scripts and extension reads, one read
section before the script and one after it, none around the script or a hidden open. A section costs about 4 ms.
`ReadScope.Resolve` may put the working directory back, which is a setting, not a read; decide whether that call stays outside.
- *Risk:* low. The flag is journaled and given back as in writes. A read job would now leave a debt if the worker is killed, which the
  replay already pays.
- *Proof:* alternating runs as here with the build's own scope; the verified-read cases of docs/spikes/phaseD-negative-acceptance.md (an edit, a save, a close, an open, a
  window switch and a pick by a second process during the read) in both arms, on 2026 and 2024. SPEC/12's live check already
  showed a second process's change, selection, save and close notices with the flag held. It did not show the notices that tell a
  user's own window switch or pick apart, so those need the check.

**2. Kit's own walks.** They are our code and only read. 34 s of `sw_feature_tree` and 34 s of `FeatureTree` inside queries are known; the
estimate takes the factor of the walk measured here (0.05 to 0.09 for the whole read, 0.02 to 0.07 for its script). A document that `Kit.Read` opens hidden must be
opened and closed outside the hold, as writes do.

**3. The agent's script.** A tree walk went from 5.8 to 0.11 s, but five kinds of real write scripts gained only 2 to 10 % under the same flag
(docs/spikes/write-real-gap.md), as their time is work inside SolidWorks. The logs do not keep a query's code, so the owner's share is
unknown. Test it on typical read scripts before promising anything. The open checks for `reads+snippet` in SPEC/12 apply.

**4 to 6. Reading less.**
- "Read the others once, or only their stamps": clean ones are already read by stamp only, and the second look is what finds the
  change.
- For an unsaved document the stamp, the save flag and the notices miss a rename or a dimension set without a rebuild (spike 12), so
  leaving out its content would silently drop entries from `changedDuringJob`. SPEC/04 promises them "including when the document was already
  dirty". That is a decision for the owner, and after change 1 it is worth 2 s.
- **Inputs read twice** is the check itself: before and after the script. Neither can go.

## Not shown

- The flag was set from outside, also over the script and the subscriptions. The build described under 1 was not made or timed.
- No change was made during a read with the flag held, so this run says nothing about detection. That is the proof named under 1.
- The stage marks write a line to a file each, 65 per verified read on average; their cost is in both ways of reading.
- Real files with many bodies, large assemblies as verified targets, and hidden opens were not timed.
- Only small files were made for this, so the size of a part's geometry is not covered.
