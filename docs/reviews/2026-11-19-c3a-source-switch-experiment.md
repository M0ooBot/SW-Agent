# C3a source-switch experiment (2026-11-19)

Question (C3a review R2/R4): Claude Code loads a plugin from a local marketplace "in place" (SPEC/01 §10).
If the marketplace's `source` for the plugin is changed to another folder, **without** running
`claude plugin update` (or any other command), does Claude Code then read the plugin from the new folder?
If it does, the generator can write each regeneration into a new folder and switch to it by rewriting
`marketplace.json`, with no directory rename of a folder a running session may hold.

**Answer: yes, on both Claude Code builds tried.** After the source changed from `./sw-agent-a` to
`./sw-agent-b`, `claude plugin list --json` reports `readFromFolder` = `…/sw-agent-b` and
`folderVersion` = `2.0.0` (folder b's `plugin.json`), and `claude plugin details` lists folder b's two
skills, with no update, reinstall or marketplace command run in between. Deleting folder a afterwards
changes nothing. So the C3a generator uses generation folders (design (a)).

What this does not show: a *running* session's behaviour (it read its plugin at its start; skills are read
on use, and the WSL deny hook runs `${CLAUDE_PLUGIN_ROOT}/hooks/deny-check.sh` on every file tool call, so
an old generation must outlive the sessions started on it), and what `claude -p` loads in a new session
(it cannot log in in a scratch configuration). C3b's live-session check covers both.

## Setup

Everything ran in scratch configurations (`CLAUDE_CONFIG_DIR` pointing at a new empty folder), never the
user's. One local marketplace, `swa-exp`, with one plugin `exp` and two candidate folders:

- `sw-agent-a/`: `plugin.json` version 1.0.0, one skill `exp` ("Folder a").
- `sw-agent-b/`: `plugin.json` version 2.0.0, skill `exp` ("Folder b") and a second skill `exp-b` (added
  just before the switch).
- `.claude-plugin/marketplace.json`: `{"name":"swa-exp","owner":{"name":"exp"},"plugins":[{"name":"exp","source":"./sw-agent-a","description":"exp"}]}`

## WSL (Ubuntu, Claude Code 2.1.329)

`$EX` = a fresh folder in the session's scratchpad; every command ran with `CLAUDE_CONFIG_DIR=$EX/config`.

```
$ bash $EX-setup.sh && find $EX/mkt -type f | sort
[exit 0]
$EX/mkt/.claude-plugin/marketplace.json
$EX/mkt/sw-agent-a/.claude-plugin/plugin.json
$EX/mkt/sw-agent-a/skills/exp/SKILL.md
$EX/mkt/sw-agent-b/.claude-plugin/plugin.json
$EX/mkt/sw-agent-b/skills/exp/SKILL.md

$ claude plugin marketplace add $EX/mkt --scope user
[exit 0]
Adding marketplace…✔ Successfully added marketplace: swa-exp (declared in user settings)

$ claude plugin install exp@swa-exp --scope user
[exit 0]
Installing plugin "exp@swa-exp"...✔ Successfully installed plugin: exp@swa-exp (scope: user)

$ claude plugin list --json
[exit 0]
[
  {
    "id": "exp@swa-exp",
    "version": "1.0.0",
    "scope": "user",
    "enabled": true,
    "installPath": "$EX/config/plugins/cache/swa-exp/exp/1.0.0",
    "readFromFolder": "$EX/mkt/sw-agent-a",
    "folderVersion": "1.0.0",
    "installedAt": "2026-11-19T20:33:08.128Z",
    "lastUpdated": "2026-11-19T20:33:08.128Z",
    "projectEnabled": false
  }
]

$ claude plugin details exp@swa-exp
[exit 0]
exp 1.0.0
  Description: exp
  Source: exp@swa-exp

Component inventory
  Skills (1)  exp
  Agents (0)
  Hooks (0)
  MCP servers (0)
  LSP servers (0)

Projected token cost
  Always-on:   ~10 tok   added to every session

Per-component (rounded)
  component  always-on  on-invoke
  exp             < 20       < 20

  On-invoke cost is paid each time a skill or agent fires.
  Token counts are estimates and may differ from actual usage.

$ mkdir -p $EX/mkt/sw-agent-b/skills/exp-b && printf -- '---\nname: exp-b\ndescription: Only in folder b.\n---\n\n# Folder b extra\n' > $EX/mkt/sw-agent-b/skills/exp-b/SKILL.md && sed -i 's#"./sw-agent-a"#"./sw-agent-b"#' $EX/mkt/.claude-plugin/marketplace.json && cat $EX/mkt/.claude-plugin/marketplace.json
[exit 0]
{"name":"swa-exp","owner":{"name":"exp"},"plugins":[{"name":"exp","source":"./sw-agent-b","description":"exp"}]}

$ claude plugin list --json
[exit 0]
[
  {
    "id": "exp@swa-exp",
    "version": "1.0.0",
    "scope": "user",
    "enabled": true,
    "installPath": "$EX/config/plugins/cache/swa-exp/exp/1.0.0",
    "readFromFolder": "$EX/mkt/sw-agent-b",
    "folderVersion": "2.0.0",
    "installedAt": "2026-11-19T20:33:08.128Z",
    "lastUpdated": "2026-11-19T20:33:08.128Z",
    "projectEnabled": false
  }
]

$ claude plugin details exp@swa-exp
[exit 0]
exp 2.0.0
  Description: exp
  Source: exp@swa-exp

Component inventory
  Skills (2)  exp, exp-b
  Agents (0)
  Hooks (0)
  MCP servers (0)
  LSP servers (0)

Projected token cost
  Always-on:   ~17 tok   added to every session

Per-component (rounded)
  component  always-on  on-invoke
  exp-b           < 20       < 20
  exp             < 20       < 20

  On-invoke cost is paid each time a skill or agent fires.
  Token counts are estimates and may differ from actual usage.

$ ls -R $EX/config/plugins | head -40; cat $EX/config/plugins/installed_plugins.json 2>/dev/null
[exit 0]
$EX/config/plugins:
cache
installed_plugins.json
known_marketplaces.json
marketplaces

$EX/config/plugins/cache:
swa-exp

$EX/config/plugins/cache/swa-exp:
exp

$EX/config/plugins/cache/swa-exp/exp:
1.0.0

$EX/config/plugins/cache/swa-exp/exp/1.0.0:
skills

$EX/config/plugins/cache/swa-exp/exp/1.0.0/skills:
exp

$EX/config/plugins/cache/swa-exp/exp/1.0.0/skills/exp:
SKILL.md

$EX/config/plugins/marketplaces:
{
  "version": 2,
  "plugins": {
    "exp@swa-exp": [
      {
        "scope": "user",
        "installPath": "$EX/config/plugins/cache/swa-exp/exp/1.0.0",
        "version": "1.0.0",
        "installedAt": "2026-11-19T20:33:08.128Z",
        "lastUpdated": "2026-11-19T20:33:08.128Z"
      }
    ]
  }
}

$ rm -rf $EX/mkt/sw-agent-a && claude plugin list --json && claude plugin details exp@swa-exp | head -8
[exit 0]
[
  {
    "id": "exp@swa-exp",
    "version": "1.0.0",
    "scope": "user",
    "enabled": true,
    "installPath": "$EX/config/plugins/cache/swa-exp/exp/1.0.0",
    "readFromFolder": "$EX/mkt/sw-agent-b",
    "folderVersion": "2.0.0",
    "installedAt": "2026-11-19T20:33:08.128Z",
    "lastUpdated": "2026-11-19T20:33:08.128Z",
    "projectEnabled": false
  }
]
exp 2.0.0
  Description: exp
  Source: exp@swa-exp

Component inventory
  Skills (2)  exp, exp-b
  Agents (0)
  Hooks (0)

$ claude plugin validate $EX/mkt; claude plugin validate $EX/mkt/sw-agent-b
[exit 0]
Validating marketplace manifest: $EX/mkt/.claude-plugin/marketplace.json

⚠ Found 2 warnings:

  ❯ description: No marketplace description provided. Adding a description helps users understand what this marketplace offers
  ❯ plugins[0] plugin.json → author: No author information provided. Consider adding author details for plugin attribution

✔ Validation passed with warnings
Validating plugin manifest: $EX/mkt/sw-agent-b/.claude-plugin/plugin.json

⚠ Found 1 warning:

  ❯ author: No author information provided. Consider adding author details for plugin attribution

Provides:

  ❯ skills: exp:exp
  ❯ skills: exp:exp-b

Hosts not read for: skills (2)

Plugin directory checks for $EX/mkt/sw-agent-b. The plugin directory is the catalog that plugins are submitted to; this is a subset of what it runs.

✘ Found 2 problems the plugin directory refuses a submission for:

  ❯ README.md: README missing (README_MISSING). This plugin has no README.md. People who install it and the directory's automated review read the README to learn what it does; the first line of a README in the plugin folder also stands in as the listing summary when plugin.json has no description.
    Fix: Add a README.md to the plugin folder describing what the plugin does, how to use it, and any setup it needs, in at least 40 words. A README at the repository root also counts for a plugin in a sub-folder.
  ❯ LICENSE: License missing (LICENSE_MISSING). This plugin has no LICENSE file and plugin.json has no `license`. The directory requires one of them.
    Fix: Add a LICENSE file to the plugin folder, or set `license` (an SPDX id) in plugin.json. A LICENSE at the repository root also counts for a plugin in a sub-folder.

⚠ Found 1 plugin directory warning:

  ❯ .claude-plugin/plugin.json icon: No icon (ICON_MISSING). No icon found in the plugin. The validator looked for `icon` in plugin.json and for a file at .claude-plugin/icon.png or .svg, assets/icon.png or .svg, or a similar path.
    Fix: Add a square PNG to the plugin folder at .claude-plugin/icon.png, or set `icon` in plugin.json to the path of a square PNG or JPEG in the plugin: 512 to 2048 px on each side, under 2 MB. SVG and WebP are not accepted. That file may become the listing icon only once: the first time the plugin is saved or submitted in the developer portal. Adding or changing it later does not change the icon.

These plugin directory checks do not change the result below. To fail on problems the directory refuses a submission for, run this command with --profile directory.

The directory also runs a safety scan and a policy review that this command does not.

✔ Validation passed with warnings
```

## Windows (Claude Code 2.1.293, `%USERPROFILE%\.local\bin\claude.exe`)

The same steps from a PowerShell script in `C:\SwAgentBuild\c3a-exp`, with
`$env:CLAUDE_CONFIG_DIR = "C:\SwAgentBuild\c3a-exp\config"`; the source was switched by rewriting
`marketplace.json` with `[IO.File]::WriteAllText`.

```
2.1.293 (Claude Code)
$ claude plugin marketplace add mkt --scope user
Adding marketplace…✔ Successfully added marketplace: swa-exp (declared in user settings)
$ claude plugin install exp@swa-exp --scope user
Installing plugin "exp@swa-exp"...✔ Successfully installed plugin: exp@swa-exp (scope: user)
$ claude plugin list --json
[
  {
    "id": "exp@swa-exp",
    "version": "1.0.0",
    "scope": "user",
    "enabled": true,
    "installPath": "C:\\SwAgentBuild\\c3a-exp\\config\\plugins\\cache\\swa-exp\\exp\\1.0.0",
    "readFromFolder": "C:\\SwAgentBuild\\c3a-exp\\mkt\\sw-agent-a",
    "folderVersion": "1.0.0",
    "installedAt": "2026-11-19T20:33:33.604Z",
    "lastUpdated": "2026-11-19T20:33:33.604Z",
    "projectEnabled": false
  }
]
--- marketplace.json source changed to ./sw-agent-b (no update command)
$ claude plugin list --json
[
  {
    "id": "exp@swa-exp",
    "version": "1.0.0",
    "scope": "user",
    "enabled": true,
    "installPath": "C:\\SwAgentBuild\\c3a-exp\\config\\plugins\\cache\\swa-exp\\exp\\1.0.0",
    "readFromFolder": "C:\\SwAgentBuild\\c3a-exp\\mkt\\sw-agent-b",
    "folderVersion": "2.0.0",
    "installedAt": "2026-11-19T20:33:33.604Z",
    "lastUpdated": "2026-11-19T20:33:33.604Z",
    "projectEnabled": false
  }
]
$ claude plugin details exp@swa-exp
exp 2.0.0
  Description: exp
  Source: exp@swa-exp

Component inventory
  Skills (2)  exp, exp-b
  Agents (0)
  Hooks (0)
```

## Notes

- `installPath` (a copy under `<config>/plugins/cache/…/1.0.0`, taken at install) does not change, and
  neither does `version` in `claude plugin list`: they record the install. What is read is
  `readFromFolder`, which follows `marketplace.json`; `folderVersion` and `claude plugin details` show
  the new folder's content.
- `claude plugin validate` passes on the marketplace with a non-default source folder name.
- The scratch folders were deleted afterwards.
