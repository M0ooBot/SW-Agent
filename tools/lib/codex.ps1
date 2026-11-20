# Codex's local marketplace packages the shared skill, the platform's MCP launcher and a guard.
# Its own CLI registers the marketplace and caches the plugin in the chosen CODEX_HOME.
function New-CodexMarketplace {
    param(
        [string] $Target,
        [string] $MarketplaceName,
        [string] $Version,
        [string] $SharedSkill,
        [string] $Command,
        [string[]] $CommandArgs,
        [string] $HookCommand
    )
    $staged = "$Target.staging"
    New-OwnedFolder $staged
    foreach ($path in @('.agents\plugins', 'sw-agent\.codex-plugin', 'sw-agent\hooks', 'sw-agent\skills\sw-agent')) {
        New-Item -ItemType Directory -Path (Join-Path $staged $path) -Force | Out-Null
    }

    Write-JsonFile (Join-Path $staged '.agents\plugins\marketplace.json') ([ordered] @{
        name = $MarketplaceName
        interface = @{ displayName = 'SW-Agent (local)' }
        plugins = @([ordered] @{
            name = 'sw-agent'
            source = @{ source = 'local'; path = './sw-agent' }
            policy = @{ installation = 'AVAILABLE'; authentication = 'ON_INSTALL' }
            category = 'Developer Tools'
        })
    })
    Write-JsonFile (Join-Path $staged 'sw-agent\.codex-plugin\plugin.json') ([ordered] @{
        name = 'sw-agent'
        version = $Version
        description = 'Work with SolidWorks through the local SW-Agent bridge.'
        skills = './skills/'
        mcpServers = './.mcp.json'
        requires_local_executor = $true
        interface = [ordered] @{
            displayName = 'SW-Agent'
            shortDescription = 'SolidWorks tools'
            longDescription = 'Use SW-Agent to inspect SolidWorks and look up SolidWorks API guidance.'
            developerName = 'SW-Agent'
            category = 'Developer Tools'
            capabilities = @()
        }
    })
    Write-JsonFile (Join-Path $staged 'sw-agent\.mcp.json') @{
        mcpServers = @{
            swagent = [ordered] @{
                command = $Command
                args = $CommandArgs
                tool_timeout_sec = 120
            }
        }
    }
    Write-JsonFile (Join-Path $staged 'sw-agent\hooks\hooks.json') @{
        hooks = @{
            PreToolUse = @(@{
                matcher = '^(Bash|apply_patch)$'
                hooks = @(@{ type = 'command'; command = $HookCommand; timeout = 5 })
            })
        }
    }
    Copy-Item -LiteralPath $SharedSkill -Destination (Join-Path $staged 'sw-agent\skills\sw-agent\SKILL.md')
    Install-Folder $staged $Target
    Write-Note "Generated $Target."
}

function Register-CodexPlugin($Side, [string] $PluginId) {
    $commands = @(
        ,@('plugin', 'marketplace', 'add', $Side.Dir)
        ,@('plugin', 'add', $PluginId, '--json')
    )
    foreach ($arguments in $commands) {
        $result = if ($Side['Distro']) {
            Invoke-Wsl $Side.Distro ($Side.Prefix + @('codex') + $arguments)
        }
        else {
            Invoke-Process -FilePath $Side.Exe -Arguments $arguments -Environment $Side.Environment
        }
        if ($result.ExitCode -ne 0) {
            Add-InstallWarning "$($Side.Name): 'codex $($arguments -join ' ')' failed (exit $($result.ExitCode)): $(Format-ProcessOutput $result)"
            return
        }
    }
    $script:summary.Add("$($Side.Name) Codex: installed $PluginId. Open a new session and review the SW-Agent guard under /hooks.")
}

# A test run may use an empty directory or its own previous scratch home.
# Never add a test plugin to an existing working Codex configuration.
function Initialize-CodexTestHome([string] $Path) {
    $marker = Join-Path $Path '.sw-agent-codex-test'
    if (Test-Path -LiteralPath $marker -PathType Leaf) { return }
    if ((Test-Path -LiteralPath $Path) -and @(Get-ChildItem -LiteralPath $Path -Force).Count -gt 0) {
        throw "Codex test home '$Path' must be empty or an existing SW-Agent Codex test home."
    }
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    [void] (New-Item -ItemType File -Path $marker -ErrorAction Stop)
}
