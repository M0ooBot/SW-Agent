# Gear Generator Session A native replay

The original driver is Gear Generator commit
`8a2558daf2c869eec87fa159926f3ada30a1d8c8`, with SHA-256
`bf38fb7d70ec8d11ddf92d24dd984d627ae7187507f924ecec8f3da462ea3ecd`.
Use the private Gear source mirror and development extension bundle from
[the baseline](10-session-a-baseline.md). The stage also records the hashes of
the Windows Python executable, Gear imports, candidate executables, libraries,
configuration files and the SW-Agent helper scripts. Use a Windows Debug mirror
built from the exact reviewed integrated commit. Obtain its independent build
manifest and SHA-256 from the reviewed build provenance. The manifest has
`commit` and `files` members, where `files` maps every slash-separated path
relative to the app root to its lowercase SHA-256. Staging and launch verify
this closed inventory, and launch checks the copied app again before starting it.

From the SW-Agent replay worktree in WSL, stage a new private archive.

```sh
python3 -B -Werror tools/stage-e3-session-a.py \
  --candidate /mnt/c/SwAgentBuild/REVIEWED-CANDIDATE \
  --archive /mnt/c/SwAgentBuild/NEW-SESSION-A-ARCHIVE \
  --commit FULL-REVIEWED-COMMIT \
  --build-manifest /mnt/c/SwAgentBuild/INDEPENDENT-BUILD-MANIFEST.json \
  --build-manifest-sha256 INDEPENDENT-BUILD-MANIFEST-SHA256 \
  --gear /mnt/c/SwAgentBuild/spec10-u1-evidence/m1-sp0-prep/source \
  --python /mnt/c/Users/M0obo/anaconda3/python.exe
```

Once the native U2.10 gates have cleared for the reviewed build, run the staged
launcher from Windows for each revision, serially, with the sole SolidWorks
slot available.

```powershell
& 'C:\SwAgentBuild\NEW-SESSION-A-ARCHIVE\launch-session-a.ps1' -Revision 32.5.0 -ExpectedBuildManifestSha256 'INDEPENDENT-BUILD-MANIFEST-SHA256' -GatesConfirmed
& 'C:\SwAgentBuild\NEW-SESSION-A-ARCHIVE\launch-session-a.ps1' -Revision 34.0.0 -ExpectedBuildManifestSha256 'INDEPENDENT-BUILD-MANIFEST-SHA256' -GatesConfirmed
```

The launcher reuses the archived Session A desktop isolation, generation pin and
exact review helper. The runner starts the pinned Python driver against that
bridge in the private cohort. The driver reads status before connecting, then
the owning MCP shim grants the already connected `gear-generator` service
`modifies-models`. The two exact tray reviews list `Layout.sldprt`, `P.sldprt`,
`W.sldprt` and then `Session-A.sldasm` separately, with overwrite disabled.
The controller uses the driver's supported 900-second polling window and a
45-minute private grant and cohort bound. Product deadlines remain in force.

Each cohort archives `driver-command.json`, the transcript, both review and
owner ledgers, the independent document readback and the launcher isolation
receipt. Under `stage-receipts`, each original write stage has its driver's
service transcript, public owner replay, and durable ledger. Read stages keep
their terminal driver receipt and request key. Check `baseline-report.json` for `passed: true` and `isolation.json`
for unchanged input desktop and owned processes gone. The report requires the
original driver to confirm placement, one 20:60 mate, the +30/-10-degree
restored turn, the whole-assembly `expectNoNetChange` interference check and
the native assembly-only first save. The driver independently verifies the
reopened assembly copy resolves all three exact native dependencies.

The style-spline control needs a disposable assembly with a saved, resolved
component that holds a named 2D style spline, built on each tested revision.
The positive Session A output only contains equation-driven splines. The
normal first-save path rejects a style-spline fixture before it reaches the
assembly. Use a separately prepared development fixture with a known component
and sketch name. Submit a protected edit with `expectNoNetChange` and check
the terminal refusal identifies both names before dispatching the edit body.
