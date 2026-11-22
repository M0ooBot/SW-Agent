# E3 study startup and worker isolation experiment

Measured on SOLIDWORKS Design Premium for Students 2026 SP1.1
(`RevisionNumber() = 34.1.1`). The development bridge used an isolated
instance name, two separate workers, explicit user and `test-1` PID choices,
and an allow list containing only the two observed PID and UTC start pairs.
These Debug fixture experiments predated the private desktop launch.
[Private desktop implementation and newer trials](phaseE-private-study-desktop.md).

The [runner](../../tools/e3-study-slot-proof.py) starts an owned second process
with `/b` and the Windows `SW_HIDE` startup hint. SOLIDWORKS documents `/b`
as a background option and provides an API property for background control.
[Run Custom Task, SOLIDWORKS 2026](https://help.solidworks.com/2026/english/SolidWorks/sldworks/HIDD_TASK_MACRO.htm?id=3.27.3.10),
[UserControlBackground API](https://help.solidworks.com/2023/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.ISldWorks~UserControlBackground.html).

| Startup trial | Observed result |
|---|---|
| Retained-source 01 | Study PID 47596 reached an empty-slot read at 12.196 s. A positive-size `swBalloonTip` was still visible at readiness, so the probe refused CAD dispatch. The worker released the exact original fixture, and both disposable processes ended. |
| Startup-only 02 | Study PID 10980 had a visible 300 × 200 frame from 1.197 to 13.329 s and a 316 × 125 `swBalloonTip` at (155, 178) from 6.321 s. Empty-slot read completed at 13.629 s. The tooltip remained throughout the additional 25 s observation. |
| Startup-only 03 | Study PID 58436 reached an empty-slot read at 12.606 s. In the exact empty test worker, `Visible=false` and `UserControlBackground=true` were already set. Reapplying the documented API setting left both values unchanged. A visible frame and the same class of tooltip appeared, and the tooltip remained throughout the additional 25 s observation. |

Neither background launch nor the exact empty-worker API call qualified
invisible startup on this machine. No tooltip or dialog was dismissed. All
startup-only processes ended. The raw traces are the
`study-slot-01.json`, `study-startup-02.json`, and `study-startup-03.json`
files under `work/e3-live-evidence` in the Windows run workspace.

## CAD-only mechanism trial

The separate mechanism trial allowed only the exact known startup notification
window to persist. It continued recording that window and kept the visibility
qualification failed. It refused any additional visible study window and the
worker still required an empty, hidden SolidWorks API session before the act.

Run `e3slots6d4bca51daad` opened the earlier verified retained assembly capture
on study PID 38796, separate from visible source PID 49520. The input manifest
SHA-256 was `1898F2E096637FB3F71600A4E53DE6C9BC39775D5BD568F0A43FA456083DEAF0`.
It reproduced the 30 mm child from the capture, rebuilt the copied child to
34 mm and published its STEP inside the same run. Worker open, rebuild and export
took 3,502 ms, 779 ms and 258 ms respectively. The STEP hash was
`2749CBC66DCD4A9335A3BCA08FD0CA778DBCBBF0C87DAB241368AB8BE59F999B`.
Open CASCADE independently measured 40 × 20 × 34 mm and 27,200 mm³.

The installed service pipe read the original assembly's live inventory while the
study worker ran. Its worker time was 167 ms. The separate visible Debug edit
changed the original child to 35 mm and both original saved bytes and captured
bytes remained unchanged. This initial run started the edit during the 5.551 s
study worker job, but the edit receipt completed 114 ms later. The run therefore
does not establish the stronger simultaneous edit-readback assertion. The
pin-bound cleanup preserved the exact original fixture and released all open
documents. The raw trace is `work/e3-live-evidence/study-slot-04.json`.


### Overlap and study-only process loss

Run `e3slots014eb4ab2bb8` repeated the CAD-only mechanism with retained
capture `AC5D1FD10802E7AC6D4E81DB6025D9E89D7CD6D9890980BFE5BE5D0312638300`,
visible source PID 49520 and study PID 55500. It recorded experimental study
ID `study-spike-8cf040bcb9b04bab97841d8a47a05a5b` and Debug bridge job
`j_01M80DNNYMH27BNMZ6Z47DBBYP`. The study worker again reproduced the 30 mm
capture and rebuilt it to 34 mm. Startup to the study read took 12.156 s.
Worker open, rebuild and export took 3,497 ms, 1,671 ms and 201 ms. The archived
STEP SHA-256 was
`54302614074B732EA58702B0C49AB29A1B67A715D978EBEB1BC273763CB61EE5`.
Independent Open CASCADE import measured 40 × 20 × 34 mm and 27,200 mm³.

On the same Windows clock, study CAD ran from UTC tick `639309074718353464`
to `639309074781111890`. The user worker read back the visible original's
new 35 mm dimension at tick `639309074760537887`, inside that interval.
It verified the original saved bytes and the captured bytes. Eight public
user-slot reads also completed during the study. Most measured 132–285 ms
client round-trip, and one took 4.569 s while waiting behind the original's
own edit on the user worker.

After the variant completed, controlled loss of the exact study process made
`test-1` report `sw_not_running`. The same user process still served its
three-document inventory with the original assembly visible and active.
Guarded cleanup closed the original documents, then the owner closed the
now-empty process. Both disposable instances were gone. The window trace
still contains the persistent startup balloon and fails the hidden acceptance
criteria. The step, structured proof, and capture trace are
`study-slot-07.step`, `study-slot-07.json` and `study-capture-08.json` under
`work/e3-live-evidence` in the Windows run workspace.
