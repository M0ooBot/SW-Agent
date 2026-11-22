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

function Invoke-Codex($Side, [string[]] $Arguments) {
    $deadline = if ($Side.ContainsKey('Deadline')) { $Side.Deadline } else { [datetime]::MaxValue }
    $result = if ($Side['Distro']) {
        Invoke-Wsl $Side.Distro ($Side.Prefix + @('codex') + $Arguments) -Deadline $deadline
    }
    else {
        Invoke-Process -FilePath $Side.Exe -Arguments ($Side.Arguments + $Arguments) -Environment $Side.Environment -WorkingDirectory $Side['WorkingDirectory'] -Deadline $deadline
    }
    if ($result.ExitCode -ne 0) {
        throw "'codex $($Arguments -join ' ')' failed (exit $($result.ExitCode)): $(Format-ProcessOutput $result)"
    }
    $result
}

function Get-CodexMarketplace($Side, [string] $MarketplaceName) {
    $list = ConvertFrom-JsonOutput (Invoke-Codex $Side @('plugin', 'marketplace', 'list', '--json')).StdOut 'codex plugin marketplace list --json'
    $list.marketplaces | Where-Object { $_.name -ceq $MarketplaceName } | Select-Object -First 1
}

function Install-CodexPlugin($Side, [string] $PluginId, [bool] $AddMarketplace = $true) {
    if ($AddMarketplace) { Invoke-Codex $Side @('plugin', 'marketplace', 'add', $Side.Dir) | Out-Null }
    # Re-add also copies the current generation into the installed cache.
    Invoke-Codex $Side @('plugin', 'add', $PluginId, '--json') | Out-Null
}

function Register-CodexPlugin($Side, [string] $PluginId) {
    try {
        Install-CodexPlugin $Side $PluginId
        $script:summary.Add("$($Side.Name) Codex: installed $PluginId. Open a new session and review the SW-Agent guard under /hooks.")
    }
    catch {
        Add-InstallWarning "$($Side.Name): $($_.Exception.Message)"
    }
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
