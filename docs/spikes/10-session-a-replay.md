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

## Final-build SOLIDWORKS 2024 SP5 attempt

Cohort `u2a-47d1a701` ran the original pinned Gear Generator driver on
`32.5.0` and sealed SW-Agent Debug build
`4a1d9ea13f6ae33fa5102624a5a955e522981f3d`. Independently checked source
binding, driver SHA-256 and the build manifest agreed with the staged
inputs. The build manifest SHA-256 is
`c9431e73baa0534bdd85ffeb39c73fd4b2f7ea1cc958743c097f8cc68a1ec658`.
The archive is `C:\SwAgentBuild\spec10-session-a-qual-4a1d9ea\u2a-47d1a701`.

The driver verified all three owned part builds. One plan-bound tray
approval authorized change `c_01M94B98J487YG8Q7DA1EH1EB3` for Layout,
P and W. The driver, full owner-linked result and durable progress
agree that all three were saved and verified with the same live
references and native file identities.

All three native identities reported volume `5963405525017535193`
and high file ID `0`.

| File | Live document reference | Low file ID | Bytes | Native SHA-256 |
| --- | --- | ---: | ---: | --- |
| `Layout.sldprt` | `document:bfe13ed0990e4014ae4b50628c222a2e` | 1407374888642084 | 55077 | `2a9515b31b15b9bfa1cecadd362c286ad04b6283f4455711b4eb39107b398bd2` |
| `P.sldprt` | `document:5ae526b902a84ac68077f2d00ee94294` | 2533274795487346 | 321448 | `e6a78f3c2711715e164fea388cc9e602dd1c7fcc8f505372b6e20ddd17ba5dd6` |
| `W.sldprt` | `document:3bcb981afda4492fb4c2fefc5a6c8d90` | 4503599632461992 | 726003 | `54dc5412aa4403c0b186e8404e7084bdb25fdac4547388d20542d8ce4a2fca8d` |

The first placement stopped at `place P`, change
`c_01M94BGF0RN6W2G7PXHKRF24XN`. The original driver emitted an
`AddGlobal` operation in the `assembly.build` plan. Gear extension
`gear-generator-m2-dev` version `0.4.0` refused that operation as
a part-build step. The driver, owner readback and terminal ledger
agree on `extension_failed` with a `partial` terminal receipt. The
driver exited 1 before the later placement, mesh, drive and second
save review. The launcher also exited 1 and verified scoped
retirement, the empty CAD slot and input on `Default`.

| Record | SHA-256 |
| --- | --- |
| `approval.json` | `8f937a331402ce6db403007f57a42e1709ab467a24370e7b41fcfb96cad3561b` |
| `stage-receipts/first-save-parts/terminal-ledger.json` | `1575b39570c91ddebdb438f52e0bff558dd7742ac0e192a6f136cc77f9e26041` |
| Private full result linked by the first save ledger | `e6d7d82e60d2cab30f5240debe0f14735e8f46a05999d99df0750256c3232e98` |
| Private durable first-save progress | `f05103e23f09d6d9a5707f19849d6eb66e8e6c39a783505dfc8338ee3d71a703` |
| `stage-receipts/place-P/driver-stage.json` | `0aa94bfa9c2c0ccf10e4ed72319d8e0fdcdb25914c55d0361875186f1c942f8b` |
| `stage-receipts/place-P/owner-sw-change.json` | `5a47f246ea440cfcfb7a240da7807a785cecf0b337978b15f7ad8aefc06ac011` |
| `stage-receipts/place-P/terminal-ledger.json` | `0e04d97c8469a55cd044f911ebd738004d1decaa6a74ad7bd3fab86f8277aa3b` |
| `baseline-report.json` | `6817e6d393554eec69a38009fc048fb95720caaf66ffa4c82073f8a39eaefc77` |
| `isolation.json` | `9bca8f10be4f4a338f69a63b8e9759ca25bd1d7b0f10edc5840e273d5efbd87f` |

## Final-build SOLIDWORKS 2026 SP0 desktop preflight attempt

Cohort `u2a-ba4d6ba2` used the same sealed build and staged Gear inputs.
The archive is `C:\SwAgentBuild\spec10-session-a-qual-4a1d9ea\u2a-ba4d6ba2`.
The public status reported the pinned PID 6756 attached at `34.0.0`.
The independent desktop verifier rejected the process image. Its
original allowlist used the SP5 image path while this cohort was
pinned to the SP0 installation. The controller stopped before invoking
the Gear driver and recorded zero tray reviews. The launcher exited 1
and verified that all owned processes retired, the CAD slot was
empty and the Windows input desktop stayed on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `manifest.json` | `cb26b40d2ddf1a14851d3e461eed9614bf859ec14ceac0809592c25ca919e4ef` |
| `status.json` | `c2344bddacd95a94f09f5d1d17c8e8bf2dcab2cfedb8bcc68098a6348b6f956b` |
| `baseline-report.json` | `49fa6bb7b6af198206f256c9187511a5891ee16f0d0086349ee9027feaaff811` |
| `isolation.json` | `6ea486d1941b9cb6cb15d562a8febd1a6256cec6e4125fabd1308cfcb3a9b2a3` |

## Final-build SOLIDWORKS 2026 SP0 retry with revision-bound desktop proof

Cohort `u2a-dfa4b8c1` passed the independent desktop check after the
staging verifier correction in `bfa28cf5d0947c028e004a3af6740cf4564099a1`.
The original inputs remained pinned to SW-Agent build `4a1d9ea` with
manifest SHA-256
`c9431e73baa0534bdd85ffeb39c73fd4b2f7ea1cc958743c097f8cc68a1ec658`
and Gear Generator driver and worker commit `8a2558d`. The archive is
`C:\SwAgentBuild\spec10-session-a-qual-4a1d9ea-desktop-revision\u2a-dfa4b8c1`.

The original driver verified all three owned part builds. One tray
review authorized `c_01M94BXCXW63EGZPN6VDX2H6CQ` for Layout, P and W.
The approved plan, original driver receipt, full owner-linked result
and durable progress agreed on the three saved and verified files,
including exact references and native identities. All three identities
reported volume `5963405525017535193` and high file ID `0`.

| File | Live document reference | Low file ID | Bytes | Native SHA-256 |
| --- | --- | ---: | ---: | --- |
| `Layout.sldprt` | `document:e2a92bf71f064be6bf3bcca5ed95d283` | 844424935226504 | 58735 | `5a2a0349591b1ab89f8ba4ffd4d2a6d5e485a7874fd4e26aa7716c3b139b2559` |
| `P.sldprt` | `document:c13a0ac2321b43dbaeb463123d23b46b` | 8162774329703499 | 349744 | `861ebf8c6f8ae0feae62f894e399c22baa742e47c9373e3702bfec6ef8bd29ee` |
| `W.sldprt` | `document:c3d4fe8fc8f24b51b13a6e3b7f292650` | 1688849865358480 | 823022 | `3549ee48be210aa15671f4ba2e1dbd8d0d19012ab09d9657266fb6568d76a58f` |

The driver stopped at `place P`, change
`c_01M94C13Q3TPPMWH033M5YMVE4`. The same owning Gear service session
and durable ledger agreed on `partial` and `extension_failed`.
The pinned Gear worker refused the `AddGlobal` operation in the
`assembly.build` plan, reproducing the SP5 stop before the later
placement, mesh, drive or assembly-save review. The driver and
launcher exited 1. Scoped retirement was clean, with the CAD slot
empty and input on `Default`. Session A remains unqualified on both
revisions at the original Gear pin.

| Record | SHA-256 |
| --- | --- |
| `desktop-processes.json` | `746ec1191b2ba9f3abf949674a9a414df1e185e60f2265984efa4bdf4b44023d` |
| `approval.json` | `d52454732873b09fcb6a5045278fc63ea6555b16c87308a7d284c428bbd5e30f` |
| `stage-receipts/first-save-parts/terminal-ledger.json` | `d3a5167258fe20b3bd16374e6d06aa09bc25195d101ed5e2ecf4a01546306c3e` |
| Private full result linked by the first save ledger | `e8e009c5af2cd6610daf4413931ed37bcb808ef996ba117b9b22aa44dbb0ffff` |
| Private durable first-save progress | `bdbc4a6ffc76b69f6a4bd1248079b8da84dade006bdac16567875a2b1b4f1988` |
| `stage-receipts/place-P/driver-stage.json` | `73e62a6bd2835fb704bbe9fb42fdd39b646f00a0bd0cde20d3d95cbf51d681fd` |
| `stage-receipts/place-P/owner-sw-change.json` | `3b8f711818ec0c1bbf92008cf2616591038d38f497a02721ad3f4c6d7f68282b` |
| `stage-receipts/place-P/terminal-ledger.json` | `76dc8cd7f71ffbe2ecd251d086eb33a414a9dc71534e4e8f27b332f45ec0306d` |
| `baseline-report.json` | `ca0318ba6972186aa4fdaf41a2d7b44882bea2bd34e78b42ec79b8c0e2a3bba4` |
| `isolation.json` | `7fb6fbea1f8ec7da468e9bcf9be063afcedfbb52f3f5f380cf27b8a753a6b591` |

## Gear worker 84892be on SOLIDWORKS 2024 SP5

Cohort `u2a-32858310` ran the original driver and planner at
`8a2558daf2c869eec87fa159926f3ada30a1d8c8` with Gear worker
`84892bed1ccbde13713d29f1fd1aee1d4e13ac5a`. The staging verifier
at `964843ad22646a54550c037f60e90f2ad0b32851` sealed the driver
and worker separately. The seven-file extension bundle manifest
matched its files and the references from SW-Agent build
`4a1d9ea13f6ae33fa5102624a5a955e522981f3d` with the original build
manifest SHA-256 `c9431e73baa0534bdd85ffeb39c73fd4b2f7ea1cc958743c097f8cc68a1ec658`.
The run archive is
`C:\SwAgentBuild\spec10-session-a-qual-4a1d9ea-gear84892be-sealed\u2a-32858310`.

The original driver verified all three owned part builds and the
approved parts save `c_01M94FQQC13FRJEB20KWM9TJBZ`. The direct result,
full owner-linked result and durable progress agree on all three
saved and verified identities. All report volume
`5963405525017535193` and high file ID `0`.

| File | Live document reference | Low file ID | Bytes | Native SHA-256 |
| --- | --- | ---: | ---: | --- |
| `Layout.sldprt` | `document:9faf1ba27b654dbc9a8a9e302bdaf886` | 10977524091774716 | 55138 | `359c9473d6ea109560db926cd9b743d7203e8c6f877e06ab391c53be2ef6f456` |
| `P.sldprt` | `document:a53680e185194844980af0269b1481b9` | 8725724278146916 | 320729 | `74906b0151a5b81d0de3a5a7b7989940ad0f0763f5958c3dd7e5bbd299532861` |
| `W.sldprt` | `document:5ec0333154eb4b3e8a693a8d3ca840f4` | 8725724278034470 | 725311 | `d98d271ea8e92f87bd110d27eaa1f7a68ba15b79c01de212ddfeb07981407602` |

The driver verified P placement through `assembly.build`, change
`c_01M94FZ3PWY29JRPR846SPQGF6`, past the original worker's refusal.
The same owner then submitted W placement
`c_01M94FZRT5VA1NMZ51570Q6QZ3` through `assembly.edit`. Its plan
requests `AddGlobal` for `W Face Z` and `LinkDimension` on
`D1@W along S2`. The driver, owner and durable receipts agree on
`partial` at `verifying` with `verify_failed`. The recorded
assembly difference includes W-1 and the expected two W mates,
with `equationsChanged: true` and no removed, changed or moved
protected components or mates. The result retained a checked
assembly checkpoint and the occurrence artifact for inspection.

The driver stopped before mesh, turn or assembly-save review.
Driver and launcher exited 1. Scoped retirement recorded an empty
CAD slot and input on `Default`.

| Record | SHA-256 |
| --- | --- |
| `gear-bundle-manifest.json` | `4d4d3438f5c1a9b3c86c8414ac80c6a4c7f7608a35bb9ebae05151c78cf8d5e5` |
| `approval.json` | `9d43469cd92a17e824e2057a63d59a78d0a33ded69b122aca446f0b543cc4bf1` |
| Private durable first-save progress | `7b327a06b9c4208cdfe1a50b6e2483bf77c1e9ad40a01f16ccaf7ff698b8f876` |
| `stage-receipts/first-save-parts/terminal-ledger.json` | `5cfe08bac85b9256e483ea14e4b592769b3d017c02da8b090701bd17212ac686` |
| `stage-receipts/place-P/terminal-ledger.json` | `e7e41d4f23eb180818ea92cbb9f35094385e8c7f7f6dfc3562f32d2c04a689a0` |
| `stage-receipts/place-W/driver-stage.json` | `085d883cca99a3937e6e94976581d1ea04da0377782a39ec9522c8554c4a5e04` |
| `stage-receipts/place-W/owner-sw-change.json` | `2e948c93c766c913eced73ff800279f1351e7b5979fd55eb94ce0bf7a27c3ef5` |
| `stage-receipts/place-W/terminal-ledger.json` | `ef753296d599263a1095286c0db2280689421f9fea589c7a0489689b00ad92c7` |
| `baseline-report.json` | `eebd35593e1d3e1ea2e2c6d3cd60aa864ea2cdd35d6958c09779aabdbb502d5a` |
| `isolation.json` | `9df35aabb3643e4883919c203ffc0bcc77a8f5e787a6b803a3e8466cb765a44e` |

## Gear worker 84892be on SOLIDWORKS 2026 SP0

Cohort `u2a-44d74207` ran with the same original driver and planner,
sealed Gear worker `84892bed` and sealed SW-Agent build `4a1d9ea`.
The independent desktop check matched the pinned SP0 process ID, start
ticks and image. The archive is
`C:\SwAgentBuild\spec10-session-a-qual-4a1d9ea-gear84892be-sealed\u2a-44d74207`.

The original driver verified all three owned part builds and one
approved first save, `c_01M94G61F82QB5J0KTF0M4SZBQ`. The driver,
owner-linked full result and durable progress agree on all three
saved and verified native identities. All report volume
`5963405525017535193` and high file ID `0`.

| File | Live document reference | Low file ID | Bytes | Native SHA-256 |
| --- | --- | ---: | ---: | --- |
| `Layout.sldprt` | `document:51d5561b59844c95943156404196077b` | 2251799813804267 | 57803 | `c780430c72118fbf4fc2d19354384a27c5c1a5aaf683dfc660c25740432ae980` |
| `P.sldprt` | `document:6aedf98d92814349bc1aa72b50d8562f` | 3659174697359714 | 349808 | `2b8f8e2c8885e63fa0207fa56e28d53f6ccc5269bd1c5fad4cc8a0bf5465a5ce` |
| `W.sldprt` | `document:c35c655ffc8a448eac53b3655f62e712` | 2814749767228230 | 822847 | `0596cc9597fd54e23efa8f2b9f3b36cabddcfc8d4752bb28a15b12e64eedfede` |

The same owning Gear service session verified P placement in
`c_01M94GA22HZGM8RBPT34P92PNB` and reached W placement in
`c_01M94GAH9HRQE6TMB3TJD6XT44`. Driver, owner and durable receipts
agree that W placement ended `partial` at `verifying` with
`verify_failed`, reproducing the SP5 result. The structured difference
records newly created W-1, W along S2 and W on S2 Axis. It reports
`equationsChanged: true` with no removed, changed or moved protected
components or mates. The assembly checkpoint and occurrence artifact
were retained for inspection. The driver and launcher exited 1 before
the mesh, turn or assembly-save review. Scoped retirement verified
an empty CAD slot and input on `Default`.

| Record | SHA-256 |
| --- | --- |
| `desktop-processes.json` | `b10c54839c665c8d795c7b9db5e63e35f2ff78dd6d697165b28e802805166086` |
| `approval.json` | `946d8130ccedd84567dd57ffc03fbc718aa3474e6f8335fc68ec077a77f385ab` |
| Private durable first-save progress | `9d8fd3b8891719b0be4c8bac7c77914d69dcc676632444ddaa20fbe9acb67f8f` |
| `stage-receipts/first-save-parts/terminal-ledger.json` | `51dae1d59ac9adb40cb8f5e3f1817ce9620657ca7ed59a36592a931557b94b7e` |
| `stage-receipts/place-P/terminal-ledger.json` | `7e0ce25541f91026ed016d23473495cbbceb47f35c0104ff3ba20b728414ef84` |
| `stage-receipts/place-W/driver-stage.json` | `d15d5c29e01c735f264602b970460e2f923141c0da9dfdd3659a376936d3c9de` |
| `stage-receipts/place-W/owner-sw-change.json` | `47c0790489ef51581c81c6ca4e318942a358e3b8358d431dee5291b3b2c0d6db` |
| `stage-receipts/place-W/terminal-ledger.json` | `a511329f879725a0563f64d3202c461a6c25168a058e73ce48a2d9803b49f303` |
| `baseline-report.json` | `3465ed3a9348b24dda9dac530f7e47618c125c93c3768aee60f7a3909a4138aa` |
| `isolation.json` | `f5f59687a4bfa7c3b42ea0ca2d227ca0136d99eb940539573cc25b9f33576a3b` |

## SOLIDWORKS 2024 SP5 trial after the additive equation fix

Cohort `u2a-07fe0a82` used the original Gear driver and planner
`8a2558daf2c869eec87fa159926f3ada30a1d8c8` and Gear worker
`84892bed1ccbde13713d29f1fd1aee1d4e13ac5a`, recompiled against
SW-Agent build `af6c6c61f34658e28504346ce73743b242676757`. The
host manifest SHA-256 is
`886114e12284d0ad06c5ab2eb52f3343a57adeca39303ca0f17b1bea823484e5`
and the Gear bundle manifest SHA-256 is
`f884735c28f651900dbdcb836c6907b61096d949b10217e59c6576e0798661ce`.
The archive is
`C:\SwAgentBuild\spec10-session-a-qual-af6c6c6-gear84892be\u2a-07fe0a82`.

The driver verified three owned builds, first-save change
`c_01M94HAPTB6HFWDJD4KMX2TKPX` and pinion placement
`c_01M94HJ53QSESNPGJN4D1NCN6Y`. The plan-bound review, direct result,
owner-linked full receipt and durable progress agreed on the three
saved and verified native identities. All report volume
`5963405525017535193` and high file ID `0`.

| File | Live document reference | Low file ID | Bytes | Native SHA-256 |
| --- | --- | ---: | ---: | --- |
| `Layout.sldprt` | `document:82ae2535034f49a78ef45bbb4b15ad8a` | 5348024557643346 | 55574 | `10e033cd35a6ce9713537d0d2cf0df8c13cb05664eebb557310533e3a494dda4` |
| `P.sldprt` | `document:612c7abbd47d459ab093b1916e227fee` | 9007199254879114 | 320858 | `b7d96acc85266176051848be334ab21fae909fd954c79f6de7e29c6f3135aa04` |
| `W.sldprt` | `document:3f591c36b19b455bbbb20e62ead6ce32` | 3659174697379423 | 725341 | `24bf0edec8368bb54420d5e09d14d08e09a1bbccdcff515e9b1972744a419547` |

Wheel placement `c_01M94HJR85S5260CZZN2Z5B5AP` still ended
`partial` at `verifying` with `verify_failed`. The driver, owner
and terminal ledger agree. The recorded difference includes W-1
and both expected W mates, with `equationsChanged: true` and no
removed, changed or moved protected components or mates. The
receipt retained the checked assembly checkpoint and occurrence
artifact for inspection. It supplies the aggregate equation-change
flag. The cause within additive equation verification remains
unresolved by this receipt.

The driver stopped before mesh, turn or a second save review.
The driver and launcher exited 1. Scoped retirement verified
an empty CAD slot and input on `Default`.

| Record | SHA-256 |
| --- | --- |
| `approval.json` | `8127eb44713783f19e0b41192832c41402e7b554f948945c988176695707297c` |
| Private durable first-save progress | `f36f0930a91dd9332786c06c8011eec83fac9ecf8a95c8070721840c1322813c` |
| `stage-receipts/first-save-parts/terminal-ledger.json` | `fc6f19f7d07bfbd55677c18a8ff35c15b8be088f990fd743faf05885b58641f1` |
| `stage-receipts/place-P/terminal-ledger.json` | `aa23e9103f2e9792f1f4496f8049c854746072f6b023328b15b059722c4756ad` |
| `stage-receipts/place-W/driver-stage.json` | `9a48b0799b64598831f6b4f9abf4ebb8cfc210a8b9f119caf9b335f9110e0b56` |
| `stage-receipts/place-W/owner-sw-change.json` | `44f904cd55518ac55099b31edac03c2494bee0c2641d98225fecb717af70e9dd` |
| `stage-receipts/place-W/terminal-ledger.json` | `156517c759b39083bc644924fb1e0fa21692e494db27e33de837d617f38994e7` |
| `baseline-report.json` | `a596177fd67ff295907770c7761d096ab1c7c0b07c40edfae0291f995ad596af` |
| `isolation.json` | `7639a776281bbeebc1cf3e6b10a1ac9dfc669b7c051615038e78e985f9e5492b` |

## SOLIDWORKS 2024 SP5 equation guard diagnostic

Diagnostic cohort `u2a-017c0829` followed `u2a-07fe0a82` on the same
SOLIDWORKS revision, `32.5.0`. It used diagnostic host
`c8b071b3f91faf982f01f87205f045b61318551b`, the original Gear driver
`8a2558d`, and Gear worker `84892bed` recompiled for that host.
The archive is
`C:\SwAgentBuild\spec10-session-a-diagnostic-c8b071b-gear84892be\u2a-017c0829`.

The approved first save `c_01M94J3H4Z2H3XVPKCXDQGRYYC` and pinion
placement `c_01M94JB1KC09SFXRY4QHMK8FJT` verified. Wheel placement
`c_01M94JBMR5VZVS10Z54YEEYC7A` reproduced the original
`verify_failed` at `verifying`. The diagnostic showed that Equation
Manager settings and both original P rows matched exactly before
and after W placement. The disabled-equation inventory count was
zero in both snapshots. The raw indexed disabled flag was false
for `P Face Z` and true for `D1@P along S1` in both snapshots.
After W placement, the raw flag was also true for both new rows,
`W Face Z` and `D1@W along S2`. All four rows returned finite
evaluated values of `5`.

The native distance mate exposed the dimension name
`D1@W along S2@Assem1.Assembly`, which matched the local equation
target `D1@W along S2`. The recorded mate distance was `0.005` m.
The guard reported rejecting the `W Face Z` global on its raw
disabled flag. The driver stopped before mesh, turn and a second
save review. The launcher exited 1 and verified scoped retirement,
an empty CAD slot and input on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `build-manifest.json` | `fa48fa99906baea8f302ebd88033f1b0368878d83342099b99d893db51cdd3e5` |
| `gear-bundle-manifest.json` | `152fbb5b5f1d25065ac7f0793e3caf7d03ce3a3a94c92fc39363f15afc319ea4` |
| `stage-receipts/place-W/owner-sw-change.json` | `22fa0b51907695f6ed58fd2358529569bc29849343ab11cf636f846b6b1f0649` |
| `stage-receipts/place-W/terminal-ledger.json` | `1d6f170b62170cb5fe5ef9f42be3fc69fedb7f237a1f63b4189c3a2d44bd3813` |
| `baseline-report.json` | `074fa7b980272bcb7d19aad4724b9f418005bd4db0e162e999f521df1aa8e38f` |
| `isolation.json` | `6e7f2c7b3cdedf7f38e0d0125966373648225b312acb81959be3798e670b59bc` |

## SOLIDWORKS 2024 SP5 trial after the active-equation fix

Cohort `u2a-99752335` used the original Gear driver and planner
`8a2558daf2c869eec87fa159926f3ada30a1d8c8`, Gear worker
`84892bed1ccbde13713d29f1fd1aee1d4e13ac5a` and SW-Agent build
`eab78fdbd4e197f1129b7fb1512fdfb73d151361`. The host manifest
SHA-256 is `98036e57fbe05ab5e1f106ded91087625c635e329a7888cc4b3fbf6655e43114`
and the recompiled Gear bundle manifest SHA-256 is
`fe8c66002d856b3aace0a91f5f6270901c831ebf7b17ed64b7b2c41ae03b4583`.
The archive is
`C:\SwAgentBuild\spec10-session-a-qual-eab78fd-gear84892be\u2a-99752335`.

The driver verified all three owned part builds, the approved first
save `c_01M94KGQ5VAXA0Y30SD91SR5DC` and pinion placement
`c_01M94KR1J1MYX12ZFHYRG11QD6`. The direct, owner and durable
first-save records matched the three saved and verified references
and native identities. All report volume `5963405525017535193` and
high file ID `0`.

| File | Live document reference | Low file ID | Bytes | Native SHA-256 |
| --- | --- | ---: | ---: | --- |
| `Layout.sldprt` | `document:9b41fcc6b9534dc78257b73daa11aca1` | 5629499534460300 | 55568 | `f85f87b08241287f691b54b9c565e953f3d94a54380b0eb039d7efcb6329c09f` |
| `P.sldprt` | `document:46a48f6d74bc41af85e81cc623dd6f2e` | 5066549581039026 | 321917 | `ece6ccc74081edd8b26768b44879537e00e2ccafd8570b9b2fc3195f8dccd2c3` |
| `W.sldprt` | `document:a4f1205e5aee46babb5edf4ef03f15f3` | 6473924464592316 | 725235 | `ade3669cbf616cb42699bad3dfdf1a26e9e47338b69b7c650a1697ccee174a89` |

The same owning Gear session then submitted W placement
`c_01M94KRMPJ46NVQ1EWP7ADGRVJ`. The host's direct, owner and
durable receipts agreed on `success` at `verified`, with W-1
and the two expected mates created, no protected component or
mate changes and `changed.equations: true`. The original driver
rejected that field in its own post-job check for preserved
assembly state. The driver exited 1 before the mesh, turn or
assembly-save review. The launcher exited 1 with clean scoped
retirement, the CAD slot empty and input on `Default`.

| Record | SHA-256 |
| --- | --- |
| `approval.json` | `3d4e966678b156dab8461aba9616d49d380cf7be8ecd8d7397be04dc283a326c` |
| Private durable first-save progress | `ddd16bae2c6c7af960db08f8db7b88250ba36dcea4267373acd58f451358372b` |
| `stage-receipts/first-save-parts/terminal-ledger.json` | `83a58b19087fb72900dec69d840186cd502cb406934591a1569d475eefc31724` |
| `stage-receipts/place-P/terminal-ledger.json` | `f29babf808210ce60432622577ea1dbffc3f4a16b46ad53606060acbd5d4a2d4` |
| `stage-receipts/place-W/driver-stage.json` | `e129bb7f2cf6a15ca0edb9bd7106200bdc03d37141815614d777ead13811dc9d` |
| `stage-receipts/place-W/owner-sw-change.json` | `799091634f5544461e5d807e95dbd7434ba571a75ebcc58a4f23e76681545be7` |
| `stage-receipts/place-W/terminal-ledger.json` | `b59bc2750cead13a82488c013902e05952a194fafdb33e0784ffa6d7fff3582b` |
| `baseline-report.json` | `359e840e0a8e66a551211c73aa309da457d21dacadce509e37f54ac34727acd8` |
| `isolation.json` | `774c52af80245484b626a92a448434f0d701bec0dd533448601ae21a02c41605` |

## SOLIDWORKS 2024 SP5 driver pass with a controller readback error

Cohort `u2a-f0c42450` used SW-Agent `58c9db899d5e9df807f93ff848488fb861f4f090`,
Gear worker `84892bed1ccbde13713d29f1fd1aee1d4e13ac5a`, Gear receipt
client `a2d9951a90a7574755722cc4f6c54a961f13a59e` and the original
driver `8a2558daf2c869eec87fa159926f3ada30a1d8c8`. Independent replay
matched the staged host, worker and client seals and the exact original
driver SHA-256. The archive is
`C:\SwAgentBuild\spec10-session-a-qual-58c9db8-clienta2d9951\u2a-f0c42450`.

The original driver verified every milestone and exited 0. Direct,
owner and durable receipts bound all six write stages to the same
owning service session. The initial tray review approved the three
parts in `c_01M94N9XXVDFS4BPSPEYNQ39BB`. Pinion placement
`c_01M94NH6B6K0RB7890717E82XZ` and wheel placement
`c_01M94NHSFPNW1GZTK3ATQXVJSF` verified. The wheel receipt proved the
two planned additions, `W Face Z = 5` and the local `D1@W along S2`
link to that global.

Mesh change `c_01M94NMAJ33PBBMQRP6MK85CWS` measured the pinion at
+30.000000000000263° and the wheel at −10.000000000000103°. All
restoration checks passed, including the Equation Manager and mate
readbacks. The final native read found exactly three restored
placements and one new unsuppressed, error-free mate, `P meshes W`.
Whole-assembly interference change `c_01M94NQBJYNPJA94TC19DKC17F`
verified no net change. A separate tray review approved assembly-only
save `c_01M94NSXCYGST4YCEJV3YWPEHQ`. The driver's reference query on
the reopened verification copy resolved Layout, P and W at the
exact approved paths. Its final health query reported no problems.

The direct, owner-linked and durable worker results agreed on all
four saved and verified identities. All report volume
`5963405525017535193` and high file ID `0`.

| File | Live document reference | Low file ID | Bytes | Native SHA-256 |
| --- | --- | ---: | ---: | --- |
| `Layout.sldprt` | `document:0be00002b69247dcb243d5334c96bac4` | 2814749767496744 | 55976 | `ff74cc54704d2d9c52ce1c6379b380b98c2ed83a05a211b3d4c8c0d2f70018f1` |
| `P.sldprt` | `document:904621452cc54c2cba0aea5db570cc0a` | 5348024557892713 | 321262 | `12d94bfb159c55dce79233106244be246f11e706e43c0eff2f32b00186c3eecb` |
| `W.sldprt` | `document:431973d8fe1641dbb675a59c30512ce3` | 5066549581182196 | 726147 | `7a55ca3fee68755dae00d157eec1584281d5b6132b9507a633bd58643259acb2` |
| `Session-A.sldasm` | `document:1e10f4ff41c1467484b8d8376ce9a0c1` | 3659174697628307 | 312285 | `a65c65c1ec9b5bf4cc2d660913c868ccdb194ed98cfe152b79a7c411cd759be4` |

The controller's post-driver verifier failed with `KeyError: 'result'`
when it read the successful read-only extension envelope. The native
payload was under `value`. Offline audit read the archived envelope
and matched the logged mesh and final readbacks, including scoped
identities and paths. The controller and launcher exited 1. Scoped
retirement verified the empty CAD slot and input on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `session-a.jsonl` | `29df384760566bbb9257338629cffe2ac7b806e3aeb357b3642c3e4f5bd8b286` |
| `approval.json` | `c576ecb923184a6ff077858f2b8a80204de0e831b18835c83a9fd469550a77af` |
| `assembly-review/approval.json` | `c0e7c940c9c4907b5dc4c2f28a4de36a3c233f52a3f52d82edff7696d864169c` |
| `stage-receipts/first-save-parts/terminal-ledger.json` | `22b8e6985a28d964d7f916e03e89a40d30e0a091515c52a3eb279beb2b8cd529` |
| `stage-receipts/first-save-assembly/terminal-ledger.json` | `66934626b5fb964814a7a814a895659877c5535c9499d504f9f9f3e6dcf83c80` |
| `stage-receipts/mesh-P-and-W/terminal-ledger.json` | `a9d39ea80a4a08e620960db9a43029bb35edb2440b4145ea7e087f43eb693af2` |
| `baseline-report.json` | `bc4e4adc432aa51f4c35e9cd5ffa794c41c1d98130bf6d21fc3a78bc47d98206` |
| `isolation.json` | `b3bdc33b3aabb9bcba44e7d142d7a59f6a325d2695b79d157c3d7ff17831b54d` |

## Qualified replay with the corrected read-envelope verifier

The final replay used SW-Agent `58c9db899d5e9df807f93ff848488fb861f4f090`,
original Gear driver `8a2558daf2c869eec87fa159926f3ada30a1d8c8`,
Gear worker `84892bed1ccbde13713d29f1fd1aee1d4e13ac5a` and Gear
client `a2d9951a90a7574755722cc4f6c54a961f13a59e`. The corrected
read-envelope verifier `21b93e1cdd4132f72c53890fa73eb3b1b17ca502`
reviewed the native `value` envelope. Its sealed SHA-256 is
`5aae955fb19ab83b506dd805116ab21b579bf45af0f7966f4e58d79284d03fbc`.
Archives are under
`C:\SwAgentBuild\spec10-session-a-qual-58c9db8-clienta2d9951-read-schema`.

| Pinned manifest | SHA-256 |
| --- | --- |
| SW-Agent build | `e4f8f4d6933e343e905cd272d3b5b3dc1f65490f2e727a9a4ea4ffaad3370604` |
| Gear worker | `92a468b137bcb63ca7fbbe34428156b6bda0f01622fd3f2a38a69a9bfb050dbf` |
| Gear client | `a6062c9b60769328a13c827626b5ab84d8dcc68bff00bbc8afc55f337ea082c1` |

### SOLIDWORKS 2024 SP5

Cohort `u2a-7eb1d7f1` passed all nine original driver milestones,
including steps 4–8, and the corrected controller verified the run.
Both driver and launcher exited 0. The first exact tray approval
bound the three-part save `c_01M94P58XYN8M8AE0BNDAZ7GHB`. Pinion
placement `c_01M94PCDDGR1KXM94A8ANPHFMM` and wheel placement
`c_01M94PD0HVK5SFQREFPQSBNCN3` verified. The latter proved exactly
the planned `W Face Z` global and `D1@W along S2` link.

Mesh `c_01M94PFBRNJ40XGWB41R8VNFN9` verified the 20:60 mate and
measured +30.000000000000263° at P and −10.000000000000103° at W,
with all restoration checks passing. The final assembly read
matched the pre-mesh frames and original mates, plus exactly one
unsuppressed, error-free `P meshes W` mate. Interference check
`c_01M94PJATCQZQRZFS6YDMYZJAH` verified no net change. The second
exact tray approval bound only `Session-A.sldasm` in
`c_01M94PMWM075QE5N01STNH40X0`. Its reopened verification copy
resolved all three exact saved part paths.

The same Gear service owner and pinned worker generation matched
all six write stages. Direct, owner and durable worker results
agreed on each saved file. The independent live descriptions found
all four documents visible and clean at their approved paths, and
the retained health read reported no problems. Both input flags
matched and the controller verified worker-generation continuity.
Scoped retirement recorded an empty CAD slot and input on
`Default`. The four native file identities have volume
`5963405525017535193` and high file ID `0`.

| File | Live document reference | Low file ID | Bytes | Native SHA-256 |
| --- | --- | ---: | ---: | --- |
| `Layout.sldprt` | `document:3d62a3c4fb7a4713ab013ced781980f0` | 2533274790792079 | 56047 | `3b4971e171e83427a26e09c87a198c03f697c177f4f83dbe7ed5d2795bb6f02d` |
| `P.sldprt` | `document:e8a4f8cf583a41ed9ffe89c9c05ac689` | 2251799814081354 | 321037 | `b135eea5f1bfa7cb3f067e6d96d7048d8022e0db78b4ff21ac49310b1507d83d` |
| `W.sldprt` | `document:2814d12a77e84e91a41fdfbfb8ef2106` | 3377699720924081 | 726495 | `320fbec630ddfbd480a8ad16bfbeda05984dee6d5fea325e7efc1442f0afa21e` |
| `Session-A.sldasm` | `document:38be271eda134f42a2b40b8be9dc0a4a` | 2251799814082404 | 312684 | `7de460182fe025011ec9bf02116cf8aaf331d2cbc5c0fc6ee5f7ace8cbd0c479` |

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `baseline-report.json` | `26f5d504122f53224c6f53645dc922752c85006f3765d65f6452763dcec91074` |
| `session-a.jsonl` | `14692ac62482bb0e53ac4207de9be8c4ea87677c65478c663c850204b59e8a2a` |
| `approval.json` | `6db87849074dda14c218bb2094efe1a47123a360aefb4f99244c4893b9d6e2ac` |
| `assembly-review/approval.json` | `566b1709eb5aab1a00cb92435b881e3c34b81824434a9453edf105c507226d72` |
| `durable-worker-save-progress.json` | `1fad089f574b274cb2d1e59361a2b369b5a4fab640f244e57b7f964fe989d511` |
| `assembly-review/durable-worker-save-progress.json` | `70ee3b16cdf7d6656cd3a4adfa55972bc812eace5ff938446d93433d6531fecc` |
| `stage-receipts/mesh-P-and-W/terminal-ledger.json` | `0209d07572d62958a9de4a165296d4a6e7618fbb48d8d3995339575fca0964cc` |
| `retained-document-readback.json` | `38dfced39cb938ed743a5e6a9608ee9b7c3aa3610266a35dde6b6c09118b3cd8` |
| `assembly-review/retained-document-readback.json` | `4b3f0945eb8908e59245a864a0697e9f39ac03921236accc6d5541e224a40e45` |
| `retained-health.json` | `22e409fb38ae7d249e89617df6b26232d781d291147af9aae5097597c5d701f1` |
| `final-flags.json` | `e85429c2a171a7b01743fee57ca4ce8a45512b5d55c837a263970403bd2577d4` |
| `isolation.json` | `19821ba371f2bc175e887cfdcf58e0b4d69fe21ee180686e0a65c78f2ba23f1d` |

### SOLIDWORKS 2026 SP0

Cohort `u2a-6976e196` passed all nine original driver milestones
with the same pinned build and corrected controller. Driver and
launcher both exited 0. The first exact tray approval bound the
three-part save `c_01M94PT16R3A3FGA1G1AEZDY2Z`. Pinion placement
`c_01M94PXR06AMCFQNAXDH9HK8Z8` and wheel placement
`c_01M94PY58NY0MCTC7RXYCBSNK4` verified. The wheel receipt again
proved exactly `W Face Z` and its local `D1@W along S2` link.

Mesh `c_01M94PZD6X6XHYXSPKQSTXCE8K` verified the native gear mate
on P-1 and W-1. The native mate reported ratio values `[60, 20]`
in the same ordering as SP5. The observed pinion and wheel turns
were +30.000000000000263° and −10.000000000000103°, respectively.
All restoration checks passed. The final read confirmed the
three original frames and one additional unsuppressed, error-free
mate, `P meshes W`. The whole-assembly interference check
`c_01M94Q0V9JKR8K27Y3ZR0JJTSS` verified no net change. The second
exact tray approval bound assembly-only save
`c_01M94Q23Z58RK1WA49ATKWGN4E`. The reopened verification copy
resolved all three exact approved part paths.

The direct, owner and durable records matched across all six write
stages, with the same owning Gear service session and pinned worker.
Independent retained-document reads verified that all four were
visible and clean at the approved paths. Health was clear and the
input flags and worker generation matched the initial readings.
Scoped retirement left the CAD slot empty and input on `Default`.
All four native identities have volume `5963405525017535193` and
high file ID `0`.

| File | Live document reference | Low file ID | Bytes | Native SHA-256 |
| --- | --- | ---: | ---: | --- |
| `Layout.sldprt` | `document:770dd9864371486bb0f6b67f4dacc073` | 1970324837377972 | 58101 | `22f0e310598b442b31c3badab24cc616be968e28d6015518a04f6d32cebc5273` |
| `P.sldprt` | `document:bb4fa25ebd4442928341f4788edb27ae` | 9288674231854955 | 349936 | `70456c0c865f9a8897646095337fcbc14c2a4b5470561dc00ee14e6800d299d3` |
| `W.sldprt` | `document:95f98440d2ad452f860bb4577a577817` | 3940649674352622 | 823047 | `83f3f599a0f3d17eea32eb819b55962cc8f137946cdf49a8888fb7bc53231c57` |
| `Session-A.sldasm` | `document:0664aaf6c06442179934f6a45c71808e` | 1970324837386322 | 336584 | `80ba5fc37e9ef76140a17841a211622df91e55825f7015f6e5b266c913145fe0` |

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `baseline-report.json` | `6f3189f5810e1170f142a2397594d3212028c4c0c95fb71b384289e39346cd46` |
| `session-a.jsonl` | `ff50c42b881778bfa4d6cc146f78d048a680e7cf0a3f9245e603984643802620` |
| `approval.json` | `c688556262dd140a295bee68d33c82ba0f675ebf20f342abed1a623dfe3b33cb` |
| `assembly-review/approval.json` | `6c499925ac7999c26e8c2b48ce1b3255243c543bad296a18b91c164226017a6d` |
| `durable-worker-save-progress.json` | `e60e672f605e341f61ab12597e146c27bb35a58d21c0ff7f1da48a94ae92e8eb` |
| `assembly-review/durable-worker-save-progress.json` | `05436e8c9c1274d39e45af479b17fb2111ae13ce9fbd984de5bf465b1485f62f` |
| `stage-receipts/mesh-P-and-W/terminal-ledger.json` | `64b8b8a5f616ab0849100aceeefd9875661522a353822f1f981dc3b3d2ee0532` |
| `retained-document-readback.json` | `0519adc4665866fe6909f9dda98e2d7945a1c48aac26442693556ef61d22fc1d` |
| `assembly-review/retained-document-readback.json` | `84f7701691ca00a07195ee9a8499943736ab6c70352dfb339e2904360afb2e27` |
| `retained-health.json` | `904fb05565a77669e29782c608a2e089cc8635ca51b8112df01cda1756d84701` |
| `final-flags.json` | `33776110e7c4b61918483bec9ac7774a06445de231c6550add66687222b3ee1a` |
| `isolation.json` | `e449c153612ecb8722122cac1e4d31c8253d92046efced75d3aec38e21ac758f` |
