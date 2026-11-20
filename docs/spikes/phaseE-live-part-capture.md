# Phase E live part capture

On 2026-11-20, SolidWorks 2026 SP0, revision 34.0.0, started with no documents open. A pinned Phase D debug worker prepared a disposable copy of the Spike 02 part and opened it as `dimension.SLDPRT` in `C:\SwAgentSpikes\fixtures\phaseD-undo-69a3dcfe2b7b4acaa6ab6d60f816bdca`. All programmatic model reads ran through a SolidWorks Host worker. The user performed the edit, save, undo and Save As in SolidWorks.

| Original part, Default configuration | `D1@Boss-Extrude1` | Update stamp | Save flag |
| --- | ---: | ---: | --- |
| Fresh disposable copy | 20 mm | 138 | Clear |
| User changed the depth and saved | 25 mm | 148 | Clear |
| User pressed Ctrl+Z once | 20 mm | 148 | Clear |
| User used Save as copy and continue | 20 mm | 158 | Set |

The original remained at its path. Its length (113,295 bytes) and last write time (2026-11-20 10:11:20.0601451 UTC) matched the 25 mm save at both later samples. The change in stamp and save flag occurred between the post-undo sample and the post-copy sample. This UI route did not preserve the original's clear save flag.

The user opened `live-20.SLDPRT` in SolidWorks after saving the copy. A verified read snippet measured 20 mm in both open parts by path. Solid body measurements after copying returned the same volume (0.00011483517687777564 m³) and center of mass (−0.0027019486317721654, −0.00040278196994042085, 0.0107937006765996312 m) in both models. The approximate model box also matched, spanning 35 mm along Z. The run did not measure solid geometry between the undo and the Save As action, so these measurements cannot establish when the body geometry first reflected the undone dimension.

After the user closed the copy, the worker confirmed the disposable original was the only open document, closed it without saving and reopened it read-only. The original disk file measured 25 mm, Default configuration, stamp 148 and a clear save flag, with the same file metadata as at the save. A separate scoped read of the closed file measured a volume of 0.00013989579662823846 m³ and center of mass (−0.00241450645072853, −0.00037432332821828586, 0.0128907459922965267 m). Its approximate bounds matched the 20 mm models. The direct depth and solid measurements distinguish the copy's saved model from the original disk model. The final SolidWorks inventory contained zero open documents.

## Silent worker capture

Later on 2026-11-20, the user repeated the 25 mm Modify, Save and hand Undo sequence on a new
disposable `dimension.SLDPRT` in
`C:\SwAgentSpikes\fixtures\phaseD-undo-673c0d1c38724579877e17d942a352c8`. The
[opt-in worker probe](06-input-holdoff.md#reproduce-the-probe) made the
`IModelDocExtension.SaveAs3` call with **Copy** and **Silent**. Capture was the first Host
action after Undo, before any volume read or explicit rebuild.

| Measurement | Source before capture | Source after capture | Saved original reopened read-only |
|---|---:|---:|---:|
| `D1@Boss-Extrude1` | 20 mm | 20 mm | 25 mm |
| Update stamp | 148 | 158 | 148 |
| Save flag | Clear | Set | Clear |

The copy was written to
`live-copy-7da6f044eea34b2cabbecf12e10f048a\live-20.SLDPRT`. After capture, separate
whole-part reads returned the same volume for the copy and live original,
`0.00011483517687777562` m³. The saved original measured `0.0001398957966282384` m³.
Its length (112,508 bytes) and last-write time (2026-11-20 10:26:32.0112661 UTC) matched
the pre-capture samples. The worker reported `sameSourceState: false` because the source
stamp and save flag changed. The final inventory was empty.

Both copy routes captured the divergent live geometry and left the original disk model
at 25 mm. Both also dirtied the live original in the measured clean Undo state. The
[floating PropertyManager trial](06-input-holdoff.md#2026-11-20-host-owned-hold-off)
confirmed 20 mm geometry after hand Undo before any explicit rebuild or copy. The
22 mm restore round trip and loaded-dependency cases remain to be measured.
