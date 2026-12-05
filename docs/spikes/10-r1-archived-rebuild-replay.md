# SPEC/10 R1 archived rebuild replay

The four archived drive and no-drive journals contain serialized Exact content,
separate SHA-256 digests, and raw curve range bits. The `Tooth Space Sketch`
has the identity model-to-sketch transform on both gears before and after the
full-depth rebuild in all four journals.

| SolidWorks | Diagnostic | Journal cohort | Wheel content before R1 | Range replay | Moved trim |
| --- | --- | --- | --- | --- | --- |
| 34.0.0 | Turn and restore, then full-depth rebuild | `e3seededturnefbed6feb00e4c` | Different | Equal | Different |
| 34.0.0 | Full-depth rebuild only | `e3seededturn8acc32db054640` | Different | Equal | Different |
| 32.5.0 | Full-depth rebuild only | `e3seededturn70c71b05368542` | Different | Equal | Different |
| 32.5.0 | Turn and restore, then full-depth rebuild | `e3seededturn4b7a9672385640` | Different | Equal | Different |

Run `python3 tools/e3-replay-canonical-ranges.py /mnt/c/SwAgentSpikes` from
WSL. The replay verifies each journal's SHA-256 against
[the original evidence](10-saved-assembly-qualification.md) and verifies each
replayed content digest. The layout and pinion contents already match. The
wheel's two flanks report `[0, 0.8573268235284711]` before the rebuild and
`[0.05694049684344653, 0.9142673203719176]` afterward. The former interval is
exactly the span of the latter in the raw bits. Substituting the absolute
endpoints in the wheel's 12 affected rows leaves its complete serialized
structure equal, including the equation text, sketch endpoints, and hashes
of the native control points and knots. Moving one flank's trim leaves the
edited rows unequal.

The journals provide knot hashes and range endpoints. The replay takes the
reported absolute range as the candidate knot support. The product tests
exercise the clamped knot and evaluated endpoint checks with a native
curve stand-in. Native qualification separately checks those conditions on
actual geometry.

