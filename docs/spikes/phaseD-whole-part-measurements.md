# Phase D whole-part measurements

On 2026-11-20, a Windows stdio shim sent ordinary `sw_query` and `kit_help`
calls through an isolated Debug bridge and its normal STA worker. The bridge's
allow list bound it to the tested SolidWorks 2026 process and creation time.
SolidWorks reported revision 34.0.0. The preflight inventory was empty.

A temporary Debug setup job on the same worker made two unmerged 10 mm blind
extrusions from rectangles on the Front Plane. It set document units to IPS
and assigned stock Plain Carbon Steel from SOLIDWORKS Materials to the
`Default` configuration. Before saving into a new scratch directory, the job
verified the material read-back and checked each body independently. Both had
density 7,800 kg/m³. The body volumes were 0.000008 and 0.000001 m³.
Their model-space boxes matched the specified opposite corners in
[SPEC/04 §8](../../SPEC/04-phaseD-shared-state.md#8-acceptance-and-build-order).

| Quantity | Expected | Tolerance | Observed in all four runs |
|---|---|---|---|
| Mass, kg | 0.0702 | 0.1% | 0.07020000000000001 |
| Volume, m³ | 0.000009 | 0.1% | 0.000009 |
| Center of mass, m | (0.023888889, 0.009444444, 0.005) | 0.000001 per axis | (0.023888888888888887, 0.009444444444444445, 0.005) |
| Approximate box minimum, m | (0, 0, 0) | 0.00075 per axis | (0, 0, 0) |
| Approximate box maximum, m | (0.060, 0.020, 0.010) | 0.00075 per axis | (0.060, 0.020, 0.010) |
| Approximate flag | true | exact | true |

The open runs used no selection, the smaller body alone, and the smaller body
alone with the larger body hidden by an unsaved display change. The setup job
sampled state on both sides of each query. The selection and visible-body count
matched in each pair. The model remained visible in `Default` with the same
save flag and update stamp (112 for both clean controls, 113 for the dirty
hidden-body case). Each result named `Default` and the requested path. The
fourth run started after the setup job closed the fixture and ended with no
active document and an empty open inventory.

The query returned both records and read `CenterOfMassMetres.X` and `Approximate`
directly. The installed XML-backed help exposed both methods, both result
records, the three axes and their units. Both reads reported no solid bodies
for a separate empty part and refused the assembly and drawing path types.
The setup job closed the empty fixture and a final query returned zero open
documents.

An early trial with `IMassProperty2.SelectedItems` added a body to the model's
selection. The passing implementation uses
[`GetMassProperties2` with `UseSelected=false`](https://help.solidworks.com/2024/english/api/sldworksapi/solidworks.interop.sldworks~solidworks.interop.sldworks.imodeldocextension~getmassproperties2.html)
and unions the approximate
[`GetBodyBox` bounds](https://help.solidworks.com/2022/english/api/sldworksapi/SOLIDWORKS.Interop.sldworks~SOLIDWORKS.Interop.sldworks.IBody2~GetBodyBox.html)
of all solid bodies. An initial check of the entire mass-property array
rejected a successful calculation. The reader validates the required volume,
mass and center coordinates.

The coordinator repeated the four numeric cases on integration commit `a6f0053`.
One worker prepared a fresh disposable two-body part and sampled its state. A
separate shim, bridge, and worker built from that commit ran the public queries.
All four returned 0.07020000000000001 kg and 0.000009 m³, and met the center and
box tolerances. The before and after samples matched for each open case,
including selection, body visibility, configuration, dirty flag and update stamp.
After the closed case, a fresh worker found zero open documents and all three
visibility defaults enabled. The local run and final inventory are in
`C:/SwAgentBuild/d5-integrated-verification/verify.log` and `after.json`.
