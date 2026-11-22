# Claude Code CLI discovery and registration shared by the dev installer and tray setup.
function Find-WindowsClaude {
    $candidates = @(Join-Path $env:USERPROFILE '.local\bin\claude.exe')
    $candidates += @(Get-Command claude -CommandType Application -ErrorAction SilentlyContinue | ForEach-Object { $_.Source })
    $candidates += @(Join-Path $env:APPDATA 'npm\claude.cmd')
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Leaf)) { return $candidate }
    }
    $null
}

# The claude CLI of one side: @{ Name; Exe; Environment } on Windows, @{ Name; Distro; Prefix } in
# WSL (Prefix: the helper and its options); Dir is the side's path of its marketplace.
function Invoke-Claude($Side, [string[]] $Arguments) {
    $deadline = if ($Side.ContainsKey('Deadline')) { $Side.Deadline } else { [datetime]::MaxValue }
    $result = if ($Side.Contains('Distro')) {
        Invoke-Wsl $Side.Distro ($Side.Prefix + @('claude') + $Arguments) -Deadline $deadline
    }
    else {
        Invoke-Process -FilePath $Side.Exe -Arguments $Arguments -Environment $Side.Environment -WorkingDirectory $Side['WorkingDirectory'] -Deadline $deadline
    }
    if ($result.ExitCode -ne 0) {
        throw "$($Side.Name): 'claude $($Arguments -join ' ')' failed (exit $($result.ExitCode)): $(Format-ProcessOutput $result)"
    }
    $result
}

function Test-SameMarketplacePath($Side, [string] $Listed) {
    if (-not $Listed) { return $false }
    if ($Side.Contains('Distro')) { return $Listed.TrimEnd('/') -ceq $Side.Dir }
    [string]::Equals([System.IO.Path]::GetFullPath($Listed).TrimEnd('\'), $Side.Dir.TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase)
}

function Install-ClaudePlugin {
    param($Side, [string] $MarketplaceName, [string] $PluginId, [switch] $ReplaceOtherSource, [switch] $Refresh)
    $name = $Side.Name
    $dir = $Side.Dir
    $generation = Get-ClaudeGenerationName $Side.WindowsDir
    foreach ($path in @($dir, "$dir/$generation")) {
        Invoke-Claude $Side @('plugin', 'validate', $path) | Out-Null
    }

    $existing = Get-ClaudeMarketplace $Side $MarketplaceName
    $listedPath = if ($existing -and $existing.PSObject.Properties['path']) { [string] $existing.path } else { '' }
    if ($existing -and ($existing.source -ne 'directory' -or -not (Test-SameMarketplacePath $Side $listedPath))) {
        if (-not $ReplaceOtherSource) { throw "Marketplace $MarketplaceName already has another source." }
        Invoke-Claude $Side @('plugin', 'marketplace', 'remove', $MarketplaceName) | Out-Null
        $existing = $null
    }
    if (-not $existing) { Invoke-Claude $Side @('plugin', 'marketplace', 'add', $dir, '--scope', 'user') | Out-Null }

    $entry = Get-ClaudePlugin $Side $PluginId
    if (-not $entry) { Invoke-Claude $Side @('plugin', 'install', $PluginId, '--scope', 'user') | Out-Null }
    elseif ($Refresh) { Invoke-Claude $Side @('plugin', 'update', $PluginId, '--scope', 'user') | Out-Null }

    $entry = Get-ClaudePlugin $Side $PluginId
    if (-not $entry) { throw "${name}: $PluginId is not listed in user scope after its install." }
    $errors = @(if ($entry.PSObject.Properties['errors']) { $entry.errors })
    if ($errors.Count -gt 0) { throw "${name}: $PluginId does not load: $($errors -join '; ')" }
    if (-not $entry.enabled) { throw "$PluginId is installed but disabled. Run 'claude plugin enable $PluginId --scope user' to enable it." }
    "Installed $PluginId. Open a new Claude Code session."
}

function Get-ClaudeMarketplace($Side, [string] $MarketplaceName) {
    @(ConvertFrom-JsonOutput (Invoke-Claude $Side @('plugin', 'marketplace', 'list', '--json')).StdOut 'claude plugin marketplace list --json') |
        Where-Object { $_.name -ceq $MarketplaceName } | Select-Object -First 1
}

function Get-ClaudePlugin($Side, [string] $PluginId) {
    @(ConvertFrom-JsonOutput (Invoke-Claude $Side @('plugin', 'list', '--json')).StdOut 'claude plugin list --json') |
        Where-Object { $_.id -ceq $PluginId -and $_.scope -eq 'user' } | Select-Object -First 1
}
