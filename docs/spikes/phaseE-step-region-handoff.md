# E3 planar face and geometry companion experiment

On November 21, 2026, a Debug SW-Agent 0.1.0 candidate with Kit 0.6.0 and the scoped live STEP
qualification (`EnableHoldOffProbe=true` and `EnableOpenStepSp11Probe=true`) exported the open, dirty `dimension.SLDPRT` fixture through the service pipe on
SOLIDWORKS 2026 SP1.1 (34.1.1). The normal confirmation and write gate remained in use. The Host
STA sampled 17 planar faces before and after export and recorded each face's SolidWorks
persistent reference and owning feature. The source preserved its 22 mm live depth, dirty flag,
update stamp 158, and saved file fingerprint. The saved part reopened clean at 25 mm.
Open CASCADE 8.0.1.1 independently read the confirmed STEP as one valid solid with a volume of
124,859.42 mm³, matching the live fixture.

| Experimental region ID | SolidWorks feature | Model location | STEP area in mm² | OCP face |
|---|---|---|---:|---:|
| `base-cap-near` | `Boss-Extrude1` | Z = 0 mm | 5467.655 | 12 |
| `base-cap-far` | `Boss-Extrude1` | Z = 22 mm | 5012.124 | 11 |
| `base-side-left` | `Boss-Extrude1` | X = −50 mm | 1320 | 9 |
| `base-side-right` | `Boss-Extrude1` | X = 50 mm | 1320 | 7 |

For these four regions the planar locator combines the unoriented supporting normal, its signed
offset from the fixed model origin, and the trimmed face area. Both directions of the match
were unique. Face numbers are OCP observations for this import. The companion binds the named
regions to their SolidWorks face and feature references, rather than to those import ordinals.

Omitting the datum made the symmetric X sides ambiguous. Bisecting the actual imported left
side at Y = 0 produced two coplanar 660 mm² faces and made the original 1320 mm² face unsupported
as a single match. A derived STEP built by cutting and rejoining the solid retained its volume
and its two 660 mm² coplanar faces. The consumer refused the full locator for a single required
region that could resolve to either face. Sampling the same native path against its clean
25 mm state changed the native content fingerprint, even with the same disk bytes. That sample
was refused as stale for the 22 mm snapshot.

The experimental companion and separate run record use the declared fixture frame. Its fixed
datum is the model origin. The STEP-to-fixture transform is a proper identity rotation with
zero translation in millimetres. The run record attributes both artifact hashes to study
`study-d057f62db657`, job `j_01M80BXQNZ4SXB8WTM1BTNK7BG`, and change
`c_01M80BXQNZ4SXB8WTM1BTNK7BG`.

| Fingerprint | SHA-256 |
|---|---|
| STEP, equal to the verified staged output | `25b5cb369deeb7693d301dcc5506e1c75952818633225e5a10c6ecdd1889dca8` |
| Experimental companion | `bccc99b5878d3c32e32476bcfe6466995eaf5ffd7e60bac419942693cd8c202d` |
| Dirty native content | `2b3a4c945df93d757c7e18002572016ab5993306b99db984df0e2af39cad2b75` |
| Clean native stale control | `eb0c8a76e72869febf897908a1aaa071fc21e6d742e0720f2eee915dfd4f6eca` |

The separate verifier imported the actual STEP and resolved all four required regions. It
independently rejected a missing STEP, missing manifest, changed STEP bytes, changed companion
bytes, missing region, duplicate assignment to one STEP face, reflected frame, stale native
fingerprint, and the split fixture's ambiguous full locator.

Reproduce with the retained evidence JSON and STEP from
[the live service proof](../../tools/e3-live-service-proof.py) using `--sample-faces`.
Run the following with Python and OCP available.

```sh
python tools/e3-planar-step-mapping.py read-export.json read-export.step \
  --manifest geometry.json --run-record geometry-run.json
python tools/e3-verify-step-handoff.py read-export.step geometry.json geometry-run.json \
  --exercise-negative-cases
```

## Captured child variant

A second trial the same day used the same SolidWorks revision and two exact Debug slot
generations. The dedicated worker opened the verified two-component capture, rebuilt the
captured child from 30 mm to 34 mm and exported its STEP. Opening, rebuilding with face
sampling, and exporting took 3497, 1671 and 201 ms respectively. Independent import measured
a 40 × 20 × 34 mm solid of 27,200 mm³. While that job ran, the user slot edited the original
child to 35 mm. Its readback fell inside the study CAD interval and both the original disk
bytes and captured bytes stayed unchanged.

The study probe's STA sampled the rebuilt child's own `Boss-Extrude1` faces before export.
The companion retains the captured child model's fixed origin and XYZ axes as its datum and
uses the same explicit identity rotation and zero translation. Its required regions are
`captured-child-base-cap-near` at Z = 0 mm, `captured-child-base-cap-far` at Z = 34 mm,
`captured-child-base-side-left` at X = 0 mm, and `captured-child-base-side-right` at X = 40 mm.
The consumer resolved those IDs to OCP faces 6, 5, 1 and 3 and repeated the nine rejection
controls against this exact exported solid.

The external run record links the verified capture to Debug job
`j_01M80DNNYMH27BNMZ6Z47DBBYP` and experimental orchestration run
`study-spike-8cf040bcb9b04bab97841d8a47a05a5b`. This experiment identifies capture by its
artifact digest. Durable capture change IDs and Sim API admission remain open.

| Fingerprint | SHA-256 |
|---|---|
| Verified native capture manifest | `ac5d1fd10802e7ac6d4e81db6025d9e89d7cd6d9890980bfe5be5d0312638300` |
| Study variant STEP | `54302614074b732ea58702b0c49ab29a1b67a715d978ebeb1bc273763cb61ee5` |
| Study variant companion | `8ac0d5c5366062ebab622d6eef04125ad1fe28b2d67878d66774e761fffaf9b1` |
| Rebuilt child native content | `5f5c4c59a4fab4dd06296be42475802726b7237aa1842af138b313cf18a4b6c4` |

Use the retained evidence JSON and STEP from
[the dedicated slot proof](../../tools/e3-study-slot-proof.py) and its source capture manifest.

```sh
python tools/e3-planar-step-mapping.py study-slot.json study-slot.step \
  --study-capture capture.json --manifest study-geometry.json --run-record study-run.json
python tools/e3-verify-step-handoff.py study-slot.step study-geometry.json study-run.json \
  --exercise-negative-cases
```

The opt-in capture writer stages the bounded receipt under a private sibling directory, then
rechecks capture ownership and moves the exact pinned file into its run without replacement.
A restarting reader recognizes only the final receipt under the recorded run directory identity.
The study worker also requires the expected receipt hash and rechecks the pinned native files
and resolved assembly before use. A staged but unpublished receipt stays inert. A competing
later file is preserved and the capture does not adopt it.

A subsequent Debug capture on SOLIDWORKS 34.1.1 took 16,324 ms through captured-geometry
verification and preserved the source files and their dirty geometry. The producer independently hashed the final receipt and
matched the pinned writer's SHA-256,
`8e9be04e40092e2e0d2104f8c0c76c1c38e2498e7936cd8379fca42606796826`.
One fresh bridge and worker refused a mismatched expected receipt hash. A second fresh bridge
and worker consumed the exact hash with `--release-sha256`, closed the original retained
fixture and measured an empty document inventory. Filesystem regression tests also exercised
an interrupted staging step, malformed or altered final bytes, an occupied final leaf, and a
reused run path with a different directory identity. No restart path promotes a staging file
or removes the later claimant.

The study process still showed a SolidWorks-owned startup notification during CAD. The
strict invisible startup criterion remains open. These trials qualify the planar locator
for the measured fixture families. Persistent references across arbitrary edits, aircraft
registration, bridge admission and atomic publication of the companion, and solver patch
mapping remain open. The scripts stop after geometry verification.
