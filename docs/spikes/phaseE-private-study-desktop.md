# Private study desktop

The bridge gives SolidWorks and its dedicated worker the same private desktop
through STARTUPINFO.lpDesktop. The bridge and user worker stay on their
existing desktop. The bridge enumerates private windows using the desktop
handle and never activates that desktop.
[Windows thread connection to a desktop](https://learn.microsoft.com/en-us/windows/win32/winstation/thread-connection-to-a-desktop)
[EnumDesktopWindows](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-enumdesktopwindows)

The product finds machine-installed SolidWorks 2026 through its 64-bit HKLM
setup key under Program Files. It checks executable file version 34.1.1.0011
and API revision 34.1.1. When an authorized variant is admitted, the bridge
creates the CAD process suspended in a dedicated kill-on-close job, records
its PID and start time, and waits for interactive workers to acknowledge
their exclusions before resuming it. The study worker admits only the exact
owned generation and has its own scheduler, STA, journal and watchdog. The
45-second startup budget includes the first empty inventory check. The
10-minute idle-close budget is serialized with new admission.

Interactive write preflight includes the private CAD peer through a
generation-bound file scope. The bridge pins the approved manifest and
three native inputs while the variant is in flight. The variant worker
independently verifies the graph before opening and after resolving the
assembly. The user worker checks the physical identities and refuses writes
touching those files, including hard-link aliases. It also refuses to
assume ownership is clear if another peer is inaccessible. After a
successful variant the study worker reads back zero documents and the
bridge atomically publishes an empty scope before releasing the file pins.

## Windows measurements

Debug run e3slots7144570453a2 used the dedicated test worker on the same
private desktop as CAD. The earlier ordinary-desktop worker could not find
the private CAD PID in its Running Object Table. The same-desktop worker
bound PID 25608 at UTC start tick 639309105058489915, reproduced the 30 mm
capture, rebuilt it to 34 mm and published STEP. Open, rebuild and export
took 2,439 ms, 1,589 ms and 142 ms. The user worker read back 35 mm at UTC
tick 639309105188610562, inside the study's CAD interval
639309105152926770 to 639309105204220459. The edit preserved the original
saved bytes and the captured native bytes. After controlled study process
loss the user worker still served the original inventory. Independent
Open CASCADE import measured 40 x 20 x 34 mm and 27,200 mm3. The STEP SHA-256
was 2A647BA8DE7B4AA628398A7D92B31B6AD3305B2DE4C0991B4A812083A7CF1FF7.
The Windows run workspace has the raw private-study-03.log and
private-study-03.step under work/e3-next-hidden. The trial's combined JSON
writer failed while serializing a private window handle.

The native lifecycle smoke run e3study-native-02 attached an exact private
worker, queried zero documents and refused a user pin to its CAD generation.
A newly admitted job kept the same generation past its previous idle
deadline. The accelerated two-second idle policy closed that generation
and the next request got a fresh one. A deliberate CAD deadline returned
timeout. Manual study process loss returned sw_lost. The input desktop
samples identified Screen-saver. The raw trace is lifecycle-02.log under
the same Windows run workspace.

The restart run stopped the exact disposable bridge process after
attachment to study PID 53008 at UTC start tick 639309113910629554.
Windows released the CAD process and the durable ownership marker remained.
A restarted bridge reconciled the prior generation, attached to PID 59268
at UTC tick 639309114026805498, queried zero documents and released the
fresh instance on shutdown. Startup took 9.001 s before restart and
11.379 s after. The raw traces are the lifecycle-restart files in the same
run workspace.

The stock SolidWorks message-box test auto-returned in background mode.
Run e3study-native-modal-04 used a disposable native message box owned by
the SolidWorks frame in the private desktop. It held the study worker until
the bridge returned sw_modal_dialog with title SW-Agent Private Frame Modal
and class #32770. The bridge released the private group without answering the
dialog. The same run verified an empty generation-bound scope and zero live
documents after a private read. Input desktop samples identified Screen-saver.
A startup-only untitled #32770 shell also appeared in an earlier trial.
The watchdog requires owned-frame evidence or a titled native dialog before
treating that class as a hold. The raw passing trace is
work/e3-next-hidden/lifecycle-held-modal-04.log. None of these runs required
license or enrollment interaction.
