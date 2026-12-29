# Sketch relations that link to model geometry

Harness: `spikes/Spike15.SketchLinks`. SolidWorks 2026 (34.0.0) and 2024 (32.5.0), generated documents, 2026-12-27.
The checked writes are `tools/s12-incontext-write-live-check.py`.

## Findings

- Converting a face, or offsetting a face or an edge, makes one relation per segment and one more with no entities
  (`GetEntitiesCount` 0, `GetEntities` null). The part content read refused that one. Converting an edge or an
  intersection curve does not make it.
- A part with such a sketch is now read. The read is the same after a re-read, a rebuild and opening the part alone, and
  differs after the source moves, a segment or a segment's relation is deleted, or the offset distance changes.
- The API would not delete the relation with no entities.
- With the referenced part unloaded or suppressed, SolidWorks reports no component path for the external reference and no
  definition entities.
- `GetDefinitionEntities2` on an intersection curve relation answered with `RPC_E_SERVERFAULT` on 2026.
- Of the calls tried, only `IModelDoc2.SketchOffsetEntities2` offset model geometry.
- The live assembly edit refuses an assembly that holds an `InContextFeature` before it reads any part. The checked
  writes were proven on a part that converted its own face, and on an in-context part reused in another assembly.
- Reading a part with 54 converted edges took 2.2 s before and after the change.

## Not tried

- Virtual (embedded) parts: their disclosure is covered by unit tests only.
- 3D sketches.
- Several converted faces in one sketch.
- A missing or renamed source.
- A dangling reference.
- A lightweight source: the case asked for it, and the source stayed resolved.
