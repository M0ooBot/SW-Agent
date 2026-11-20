# Codex CLI discovery and registration for tools/dev-install.ps1.
# Node's Windows npm shim is a .cmd file; launch its JavaScript entry point directly
# so ProcessStartInfo retains exact arguments without a command-shell round trip.
function Find-WindowsCodex {
    foreach ($command in @(Get-Command codex -CommandType Application -ErrorAction SilentlyContinue)) {
        if ($command.Source.EndsWith('.exe', [StringComparison]::OrdinalIgnoreCase)) {
            return @{ Exe = $command.Source; Arguments = @() }
        }
        if ($command.Source.EndsWith('.cmd', [StringComparison]::OrdinalIgnoreCase)) {
            $entry = Join-Path (Split-Path -Parent $command.Source) 'node_modules\@openai\codex\bin\codex.js'
            $node = Get-Command node.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($node -and (Test-Path -LiteralPath $entry -PathType Leaf)) {
                return @{ Exe = $node.Source; Arguments = @($entry) }
            }
        }
    }
}

function Register-CodexPlugin($Side, [string] $PluginId) {
    $commands = @(
        ,@('plugin', 'marketplace', 'add', $Side.Dir)
        ,@('plugin', 'add', $PluginId, '--json')
    )
    foreach ($arguments in $commands) {
        try {
            $result = if ($Side['Distro']) {
                Invoke-Wsl $Side.Distro ($Side.Prefix + @('codex') + $arguments)
            }
            else {
                Invoke-Process -FilePath $Side.Exe -Arguments ($Side.Arguments + $arguments) -Environment $Side.Environment
            }
        }
        catch {
            Add-InstallWarning "$($Side.Name): could not run 'codex $($arguments -join ' ')': $($_.Exception.Message)"
            return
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
