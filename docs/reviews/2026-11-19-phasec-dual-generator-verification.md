# Phase C dual-client generator verification (2026-11-19)

Windows Debug build and all 95 Bridge Plugin tests passed. Golden files cover Windows and WSL
for both clients, with and without a test instance suffix. The tests also cover old configuration
files, independent client selection, malformed configuration, byte-identical package skills, and
a held Codex marketplace file preserving its current generation while the other side switches.

The Windows generator was then run through a scratch harness with the pinned schema-2 package
and a 2.1.0 fixture derived from it. All four marketplaces switched from sw-agent-1 to sw-agent-2
while a file in the first Windows Codex generation was held open. The installed Codex caches
continued to serve the old 2.0.0 skill until an explicit refresh. Native Windows and Ubuntu WSL
Codex 0.169.1 each followed the new marketplace source using only codex plugin add, then
discovered the cached 2.1.0 skill and hook through app-server. The generator left both Codex
configuration files byte-identical. Both Claude Code 2.1.329 clients showed sw-agent-2 as their
active source without any reinstall or refresh command.

Actual native Codex sw_status and db_search calls and both Claude Code MCP health checks passed
after the source switch. The bridge in this probe was a separate Debug instance pinned to a stand-in
process and serving the real v2.0.0 package. The scratch harness changed the generator's input to
exercise the marketplace switch before C3b integrates the updater and generation. No live client
profiles, Claude model calls, or SolidWorks documents were involved.

Local evidence is under the Windows temp directory swagent-codex-qa-3020549a. See
generator-generation-1.log, generator-generation-2.log, generator-refresh-result.log,
generator-native-1.log and generator-native-2.log.
