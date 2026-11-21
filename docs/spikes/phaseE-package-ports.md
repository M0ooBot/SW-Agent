# Phase E Kit package ports

## Closed part version upgrade

The Debug worker built with `EnableClosedRecipePortCandidate=true`
accepts the exact Kit body from the isolated package's
`upgrade-file-version` script. The package declares `modifies-models`,
`irreversible: true` and `openTargets: false`. The candidate accepts
one closed independent part in its `Default` configuration. It reads
the last saved version and writer version before confirmation, refuses
unusable history, and skips a file already at the writer version.
The original released script digest retains its inspection-only route.

The older-file act uses the established closed-part backup transaction.
The worker creates an independent private save copy and reopens it with
the exact requested writer version, measured features, dimensions,
custom properties and solid-body mass properties. It publishes only the
checked staged bytes and revalidates closed ownership before publication.

On the pinned SOLIDWORKS 2026 SP0 generation (`101600`, start ticks
`639308359103622090`), package `2.2.0-e2.1` held the script hash
`3ee02cb54323ab04e9e950a4575743c0c55ce8553565fe6ec6fee090b96adc91`.
The Host copied an installed SOLIDWORKS 2025 library sample into a fresh
disposable folder and verified saved version `18000` and writer version
`19000`. The two-target negative refused before act. Dry run
`c_01M7YNEAC9EDBFF4EH4Q17TQYM` left the exact hash and identity intact.
The ordinary visible **Upgrade** approval ran as
`c_01M7YNEAKJEMKBD1TP01EH8PW4`. An independent Host read observed a
separate format-`19000` file, with SHA-256
`A7C4527B5861D9DED11CB1C47B9DA333CE5F5C3E6EF32E4836794030D9F82D21`.
The same call skipped that current file with no changes.

The ordinary visible backup **Restore** approval
`c_01M7YNEF1K4MRF83DTAYKJ4B2A` restored format `18000` and exact
original SHA-256
`460DADD74CCE4517D3ECA2F5ED223C4F50ECD379D7A997E9CE2955DC4471B418`
on a new physical file object. The exact Debug fixture approval
mechanism operated both windows. Independent Host reads reported zero
open documents. The trace is
`C:\SwAgentBuild\e2-public-first-save-candidate\upgrade-package.json`.

Assemblies, drawings, dependencies, multiple configurations,
and open targets have no upgrade write capability in this candidate.

### Open-target control against the released package

The installed 2.1.0 package refused both a dry run and a write request
while the exact older standalone test part was open in SOLIDWORKS 2026
SP0. The visible active part was clean in `Default`. Its measured solid
volume matched an independent reopen of the saved file at 53,061.32244
mm³. The worker read saved native version 18000 and writer version 19000.
After the refusal, the open inventory was unchanged. After closing only
the test part, a native version read, file identity, and SHA-256 matched
the baseline and the inventory was empty. The trace is
`C:\SwAgentBuild\e2-open-upgrade-red\open-version-released-native.json`.

In the opt-in 2.2.0-e2.2 package, the same script ID planned the
closed fixture at 18000 → 19000. After opening the exact fixture,
change `c_01M7YX9D13NJVKVFHSMQYDQWRS` reached the stricter open-part
profile and refused before confirmation because the native model
reported render materials or named geometry that the live comparison
does not cover. The clean part closed without a save. An independent
registered query found an empty inventory, and the subsequent closed
dry run `c_01M7YXAMFNE8A0R1M2X2Y0ENAQ` still reported 18000. The
open refusal is in
`C:\SwAgentBuild\e2-open-upgrade-candidate\native-open-upgrade-probe.json`.
The same standalone checks found no eligible fixture among the 18
bounded installed 2025 library samples. They refused on render materials
or named geometry, equations, or the native-version and configuration
requirements. The private-copy inspection left the CAD inventory empty.
The recorded reasons are in
`C:\SwAgentBuild\e2-open-upgrade-candidate\older-fixture-compatible.json`.

### Opt-in open standalone part version upgrade

The separate 2.2.0-e2.2 test package uses the same
`upgrade-file-version` ID for both modes. Its exact SHA-256 ZIP pin is
`CD8D085CE37656AAC7E85404362469051264AF5E63B163BCC876E3983C7E7475`.
The installed manifest SHA-256 is
`472036b689bcb699fc229cc57a73aca29aee5eb836c6494601640ce9ca013b64`.
The script declaration and source SHA-256 is
`d386cef882dce02f40aed3abca40de66e270d38b190be9200432555c558da3a6`.
The initial candidate worker required `-p:EnableOpenPartVersionUpgradeCandidate=true`.
The existing shipped package pin is separate from this candidate.

The open mode admits one independently owned, already active saved part
in its single `Default` configuration on SOLIDWORKS 2026 SP0. An older
target must be clean and fully rebuilt. Before the in-place Save3, the
worker compares an independent native reopen of the old saved file with
the captured live content and solid. It retains separate live and saved
archives and checks the exact current path and file identity before
writing. Native verification checks the saved writer version, an
independent reopened copy, unchanged live content and physical file
identity. A separate confirmed restore can replace the archived bytes
and reopen just the approved target. Already-current parts skip even
when they have unsaved changes.

The bounded native tutorial probe qualified a private exact copy of
`tutorial/lesson1/tutor1a.sldprt` from the installed 2025 sample set.
It measured native file version 18000 and an independently reopened
volume of 432,000 mm³. The original sample's bytes and identity
matched before and after copying. The first ordinary upgrade
`c_01M7YZ8QR3A4Z83NDTSQA59Q3M` verified in the worker, but duplicate
package fields prevented the Bridge from persisting its success.
Restart finalized the historical record as partial with both exact
archive paths. A subsequent independent native read found version
19000 on the original scratch file identity. The fix merges matching
provenance idempotently and finalizes malformed live receipts as
partial with their retained archive paths.

On a fresh copy, installed dry run `c_01M7YZQ70TD4FEEPC0FX7EAP1D`
planned 18000 → 19000 and preserved the exact older file identity,
hash, active window, clean flag and solid. A raw snippet using the
same Kit body refused at preflight
`c_01M7YZQ9VYFCVWQXNWDSZYE687`.
Ordinary **Upgrade part** `c_01M7YZQA97HZR47TYM4YY2032S` preserved
the same physical file and native viewport while producing verified
version 19000 and SHA-256
`B039A1EB18D20442AEDE32A3768B1773000D3E786183C343C54527079C40BC51`.
The saved copy reopened at 432,000 mm³. Ordinary **Restore part**
`c_01M7YZSF3RBXNV6J8GR0VC9CG3` restored version 18000, original
SHA-256 `3D67B0437AE549FE23390C958DF6EBE574FCAE306ED0F948AFA37EBF33F115AE`,
and the clean reopened model. The confirmed inverse
`c_01M7YZV2235CTGGNCC79WNR336` restored the exact 19000 bytes and
same clean volume.

An ordinary native plane rename changed the live metadata while the
update stamp stayed at 115. The same packaged write request
`c_01M7YZY077PPFWYF3WPH9BH20H` skipped version 19000 without an
approval or undo grant. It preserved the unsaved rename, dirty flag,
viewport, geometry and saved hash. A separate disposable part also
verified that both the dry and normal requests skip a current dirty
target without changing its file identity or saved hash. After closing
only the test part, a separate native read independently reopened the
saved solid at the same volume. The same-ID closed no-op
`c_01M7YZZMMGYVM4JDH3EXWNWR7R` skipped version 19000 and left the
session empty. The traces are
`C:\SwAgentBuild\e2-open-upgrade-candidate\native-open-upgrade-proof.json`,
`C:\SwAgentBuild\e2-open-upgrade-candidate\open-upgrade-restart-partial.json`,
`C:\SwAgentBuild\e2-open-upgrade-candidate\open-version-dirty-current.json`,
and `C:\SwAgentBuild\e2-open-upgrade-candidate\open-upgrade-final-closed.json`.

### Kit compatibility for the candidate package

The new Kit entry point requires Kit 0.6.0. The candidate app's compiled
Kit version and the candidate database's `kit.version` both declare 0.6.0.
A local schema-2 test archive `2.2.0-e2.floor1` used ZIP SHA-256
`1E8EB7D31AA0F66EF058A54F109DCB523F0358B04C4299A53B64B9B74466C072`.
The isolated installer on Kit 0.5.0 refused it with “needs SW-Agent with
Kit 0.6.0 or later” and did not create a current-package record. Kit
0.6.0 installed the same archive and recorded manifest SHA-256
`4426c1675aa0b9b6de9492bbf89acce1149cd6a405abbb79fce103ecc9696932`.
The trace is
`C:\SwAgentBuild\e2-unified-kit-floor\compatibility.json`.

An ordinary Release build still verifies and reads the pinned v2.1.0
archive. The exact packaged bodies compile against Kit 0.6.0 and
require the matching worker grant at execution. The new version floor
and the per-operation capabilities are checked independently.

## Configuration split staging

The first isolated split control generated a private master with two
saved configurations and reopened it hidden with zero open errors and
warnings. The `ConfigurationsToSave` attempt then returned
`RPC_E_SERVERFAULT` before a native output appeared. The private stage
was empty and an independent pinned session read found zero open
documents after the failure. That control did not capture an independent
start-of-stage master receipt, so it cannot establish a matching
before-and-after master fingerprint. The public dry run followed the
private stage in that driver and therefore did not run.

The revised control records source, private master and output directory
fingerprints before the public planning call. It uses one separately
owned writable copy per configuration, deletes the other top-level
configurations from that copy, rebuilds and saves it, then measures a
distinct read-only reopen. An existing per-master destination, ambiguous
filenames or an unverified closed master cause refusal. The public
profile is dry-run only while private staging and durable multi-output
publication are qualified.

The revised installed-package run planned `Default` and `Long` from
the exact closed test master. The public write request refused. Private
Kit staging then reopened two independent native files, each with one
matching configuration and measured depth, 20 mm for `Default` and
32 mm for `Long`. The source and generated master's NTFS identities
and SHA-256 values matched their pre-dry-run values throughout. The
exact intended output directory kept its identity and remained empty.
SOLIDWORKS ended with zero open documents. The trace is
`C:\SwAgentBuild\e2-public-first-save-candidate\split-package-retry.json`.

### Public split candidate

The candidate binds the installed script digest, the exact closed master and
the list of vacant native output names to one normal confirmation. It creates
a new per-master folder and moves only the approved files from the private
verified stage. A competing name wins. An ordinary withdrawal first backs up
every current file to its own change directory, then moves the exact files
into escrow. The folder stays in place so that unrelated entries survive and
the inverse can restore the archived bytes to the same paths.

The journal records the complete set before the first file move. Recovery
checks the directory and each file independently, preserving conflicts and
continuing on exact siblings. A stop after the directory is created can leave
an empty folder. If it occurs before the group journal is saved, the result
reports the file states as unobserved. If the act reaches verification and
the worker cannot complete its final receipt, a fresh confirmed restore can
re-establish the exact completed set from the journal. It refuses if the
approved current files and retained bytes can no longer be verified.

On SOLIDWORKS 2026 SP0 the first installed public split published both
files, but missing explicit null encoding in the Bridge's recovery
locator prevented receipt verification. Change
`c_01M7YQZC9Q4WCA14M1EY6W44Z9` ended `verify_incomplete` with the two
files, backups and a confirmed restore route retained. The null-encoding
regression covers both initial recovery and both inverse directions.

The corrected installed Debug candidate executed the exact
`split-configurations` script SHA-256
`a10d33674901e3a26f40bbc5c0de01fc1d9ddb9d0856cc58af27791c39bb69f1`.
Publication `c_01M7YR0XE5ETNMTQWYWC50G0W8` produced independently
reopened one-configuration parts at 20 mm (`Default`) and 32 mm (`Long`).
Confirmed withdrawal `c_01M7YR15F0B4GBQW79HKYKF49G` removed both files
and preserved a later unrelated text file in the same folder. Confirmed
replay `c_01M7YR182E0T93CR6KM433N888` restored both original SHA-256
values on independent file identities and re-opened at the original depths.
The master and source retained their exact bytes and identities across
each round. The scoped Debug command approved the ordinary confirmation
window with a matching change, action, destination and plan.

The separate fixture `c_01M7YR1SZ65TVNZW9Q9TD1GP7J` injected a worker
exception immediately after the real first native-file move. Automatic
recovery moved that exact file into private escrow. The journal recorded
the second item as unpublished, and independent observation found neither
final file, the empty folder, unchanged source and master, and zero open
documents. The successful and interrupted runs are
`C:\SwAgentBuild\e2-split-checkpoint\public-split-retry.json` and
`C:\SwAgentBuild\e2-split-checkpoint\public-split-interrupted.json`.
The interruption was a synchronous test exception. A hard worker stop has
a separate restart path and awaits native measurement.

After restarting the Bridge and worker in the original disposable profile,
the corrected candidate read the historical `verify_incomplete` receipt
unchanged and independently reopened both retained files. Confirmed
withdrawal `c_01M7YRSBA7R494AD0V88VD6NC3` archived precisely the two
published file identities and SHA-256 values. Independent public tool
reads then confirmed the two paths were absent and no models remained
open. The trace is
`C:\SwAgentBuild\e2-split-checkpoint\public-split-incomplete-withdrawal.json`.

## Open configuration master native capture

The private `--open-split-proof` witness exercised the exact disposable
two-configuration master on SOLIDWORKS 2026 SP0. Its saved depths were
20 mm in Default and 32 mm in Long. Both live depths were changed without
switching the visible active configuration, to 24 mm and 37 mm.
The read-only native reopen of the private capture verified both live
values. The privately staged split then independently reopened both reduced
outputs, each with exactly its intended configuration and depth.

The visible dirty master kept Default active, its measured content and
stamp, and the original saved physical identity and SHA-256
`51055C78BEEDB65438073DBAFA631008113CE61607C89C896454AF5F6A3BA4A5`
through staging. The guarded close of the test-owned fixture left zero
documents. The runner trace is
`C:\SwAgentBuild\e2-first-save-overwrite\open-split-live-capture.json`.
This proof used the private staging path and did not publish either
output. The subsequent public candidate refused this same family of
richer masters during the registered dry run. Its native feature tree
showed eight sketches, seven additional boss and cut features, and a
linear pattern. The narrow public candidate requires a single planar
sketch and extrusion, with Default and Long as independent
configurations. A separate exact-generation query confirmed an empty
session after the disposable negative-control master was closed. See
`public-open-split-first-dry.json`, `public-open-split-feature-types.json`
and `public-open-split-first-cleanup.json` under
`C:\SwAgentBuild\e2-open-upgrade-candidate`.

The unified candidate `2.2.0-e2.3` was built twice from clean detached
database revision `4630e15a95087e6ae90f5a314e73fe27ce385591`. Both ZIPs
had SHA-256 `EDE1C05BA4AB226DA2A728F1E3EDE9AB4AA9DCB353A8F4DB7934C02AE7EEB1E5`.
The package requires Kit 0.6. The reviewed `split-configurations`
digest is `9404e5a21f845fe33226c19bc3da94c943c512e1ab521921b8164d285aefcc78`.
The ordinary product knowledge pin remains at its existing release.

The first confirmed simple-master trial `c_01M7Z3EMWHCN4PRDKDX0FGGR6H`
stopped during backup. SOLIDWORKS independently reopened the private
archive with zero errors or warnings and matching live content, but the
native read broke its write-observation lock. Both master archives were
retained and no output was published. The successful rerun pinned the
same private archive against write and deletion through native reopen,
staging and publication. The original visible master stayed under its
own exact native and saved-file checks.

The registered Windows Codex client used the normal visible
confirmations. Publication `c_01M7Z3P6SVWC0204FSPBQE91GX` independently
reopened the Default and Long outputs at 24 mm and 37 mm. A repeat
`c_01M7Z3RKYZABBN58AC06HNERA4` refused the occupied directory without
changing the outputs. Confirmed withdrawal
`c_01M7Z3RR6STC1WB9ATQMNGE0H1` removed both files. Its confirmed inverse
`c_01M7Z3SAHRYBQHHCBTYB2Y41QQ` restored both exact output hashes and depths.
The dirty master preserved its active Default configuration, 24/37 mm
live pair, viewport 31794668 and update stamp 110 throughout. The saved
master kept its exact physical identity and SHA-256
`FFF8645CE38840D434A0346B56141D677CCB2AE4F3CDAE6029749B855C983773`.
The final native measurements confirmed both outputs and an empty
session after closing the archived disposable master without saving.
Evidence is in `public-open-split-native-03.json` and
`public-open-split-native-04.json` under
`C:\SwAgentBuild\e2-open-upgrade-candidate`. The first proof used the
opt-in worker for the measured simple master profile.

Confirmed interruption `c_01M7Z6DTJAFV4S36146D3J4XZ7` injected a failure
immediately after moving the first native output. Recovery verified both
output names absent and retained the first published file in escrow.
The visible dirty master kept the same viewport, active Default,
stamp, 24/37 mm live values, and exact original saved identity and
hash. An independent native reopen of both retained archives measured
20/32 mm in the saved archive and 24/37 mm in the live archive. The
session was independently empty after closing the exact disposable
part. See `public-open-split-interruption-01.json` in
`C:\SwAgentBuild\e2-open-upgrade-candidate`.

## Kit 0.6 closed upgrade regression

The installed `2.2.0-e2.floor1` candidate retained the public closed
`upgrade-file-version` route with Kit 0.6. The ordinary confirmed write
`c_01M7Z1DH43X33HAMSKP2DQ3Z3H` upgraded a private closed part from
version 18000 to 19000. An independent native open measured the same
432,000 mm³. Confirmed restore `c_01M7Z1EZ0Y5VXBAQ28Y6K7BQPV`
recovered version 18000 and the exact original SHA-256
`3D67B0437AE549FE23390C958DF6EBE574FCAE306ED0F948AFA37EBF33F115AE`.
The final registered query found zero documents. The trace is
`C:\SwAgentBuild\e2-open-upgrade-candidate\closed-same-id-final.json`.

## Ordinary Release qualification

The registered Windows Codex client drove the Release Host on SOLIDWORKS
2026 SP0 with a Debug bridge transport pinned to the exact disposable
instance. Each write and restore used the normal WPF confirmation. The
Release worker's test switches were unavailable.

With the immutable `2.2.0-e2.3` ZIP, open split
`c_01M7Z9WYPN8PJW2B7Z4ENHHXSY`, withdrawal
`c_01M7Z9ZWGXAKB9HKJPRZ34HXFT` and inverse
`c_01M7ZA0FTP9GAJ7DFWMV4KERZ5` preserved both 24/37 mm live dimensions,
the active configuration, viewport and stamp. The saved master retained
its exact identity and digest. Independent native reads verified one
configuration per output and volumes of 19,200 and 29,600 mm³, with
both output digests restored by the inverse. The verified saved and
live archives were retained. Closing the archived disposable master
without saving left zero documents.

With the same ZIP, closed split `c_01M7ZA3PS2VQH2Q84V6JJ8V5FP`
and its confirmed withdrawal and inverse verified 20/32 mm outputs
with the same output digests before withdrawal and after replay.
The historical reviewed closed-only Kit ZIP `2.2.0-e2.legacy2`
also verified publication `c_01M7ZA68NZ6Z6J7VJACSKEY22C`, withdrawal
and inverse with the same 20/32 mm measurements. The closed-only ZIP
refused the open dirty master before confirmation and preserved its
live measurements. The split traces are `ordinary-package-open-03.json`,
`ordinary-package-closed-01.json`, `ordinary-package-legacy-closed-01.json`
and `ordinary-package-legacy-open-red-03.json` under
`C:\SwAgentBuild\e2-open-upgrade-candidate`.

In the same Release Host, the legacy Kit upgrade
`c_01M7ZA96DPHE9PRBSAH80JB4FF` upgraded the closed 2025 tutorial copy
from native version 18000 to 19000 without changing its independently
measured 432,000 mm³ volume. A repeat skipped the current file. Confirmed
undo `c_01M7ZA9ZJ2WSFYHN2BFPBKWXX3` recovered native version 18000 and
the exact original saved SHA-256. An independent fixture read then
found zero documents. See `ordinary-package-legacy-upgrade-01.json`.

The separate installed shipped `2.1.0` ZIP matched the production pin.
Its raw upgrade script passed the closed-target ownership check and then
reported that no supported write executor was available for both dry and
write requests. Its raw split script failed the reviewed-body check.
Neither response started a change. Native read still returned
432,000 mm³ for the disposable older closed part, and the final public
inventory was empty. See `ordinary-package-shipped-v21-01.json`.

The open upgrade's script body SHA-256
`071815B52DD71D845DB2053AC1A96203BB7F0D8683FE9DA60C409BD080416050`
is identical to the body in the previous registered Release Host
upgrade, restore and inverse trial. A separate symbol-free Release
build transmitted real user-slot Ready with both open capabilities and
both closed capabilities. It was pinned to a non-CAD process and exited
normally after Ready. The guarded package installation, ownership,
content and confirmation checks are unchanged. The product knowledge
pin remains at the shipped `2.1.0` ZIP.
