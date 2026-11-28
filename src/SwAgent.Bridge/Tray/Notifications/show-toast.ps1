# Windows PowerShell provides the operating system's WinRT projection for unpackaged toasts.
# Receives a single bridge-created JSON message on stdin. This helper never changes notification
# preferences or the user's default protocol handlers.
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = New-Object System.Text.UTF8Encoding($false)
$message = [Console]::In.ReadToEnd() | ConvertFrom-Json
$appId = [string] $message.AppId
$scheme = [string] $message.Scheme
if ($appId -cnotmatch '^SwAgent\.Bridge(?:\.[a-z0-9][a-z0-9-]{0,31})?$' -or
    $scheme -cnotmatch '^sw-agent-notice(?:-[a-z0-9][a-z0-9-]{0,31})?$') {
    throw 'Invalid SW-Agent notification registration.'
}
$bridgeExe = [IO.Path]::GetFullPath($message.BridgeExe)
if ([IO.Path]::GetFileName($bridgeExe) -ine 'SwAgent.Bridge.exe' -or -not [IO.File]::Exists($bridgeExe)) {
    throw 'The notification target is not an installed SW-Agent bridge.'
}

$classes = [Microsoft.Win32.Registry]::CurrentUser
$protocol = $classes.CreateSubKey("Software\Classes\$scheme")
try {
    $known = $protocol.GetValue('SwAgentNotificationProtocol')
    if (-not $known -and ($protocol.ValueCount -gt 0 -or $protocol.SubKeyCount -gt 0)) {
        throw "The $scheme protocol name is already owned by another application."
    }
    $protocol.SetValue('SwAgentNotificationProtocol', 1, [Microsoft.Win32.RegistryValueKind]::DWord)
    $protocol.SetValue('', 'URL:SW-Agent notification')
    $protocol.SetValue('URL Protocol', '')
    $command = $protocol.CreateSubKey('shell\open\command')
    try { $command.SetValue('', '"' + $bridgeExe + '" --activate-notification "%1"') }
    finally { $command.Dispose() }
}
finally { $protocol.Dispose() }

$identity = $classes.CreateSubKey("Software\Classes\AppUserModelId\$appId")
try {
    $identity.SetValue('DisplayName', [string] $message.AppName)
    # We handle only protocol activation. A stub activator marks the toast as retainable.
    $identity.SetValue('CustomActivator', '{E0D281B0-4723-4C81-AE27-26A687BC45B8}')
}
finally { $identity.Dispose() }

$url = $scheme + '://activate/' + $message.Token
$document = New-Object System.Xml.XmlDocument
$document.LoadXml('<toast activationType="protocol"><visual><binding template="ToastGeneric"><text/><text/></binding></visual></toast>')
$document.DocumentElement.SetAttribute('launch', $url)
$labels = $document.SelectNodes('/toast/visual/binding/text')
$labels[0].InnerText = $message.Title
$labels[1].InnerText = $message.Body
if ($message.Button -or ($message.PSObject.Properties['Buttons'] -and $message.Buttons.Count -gt 0)) {
    $actions = $document.CreateElement('actions')
    $choices = if ($message.Button) { @(@{ Label = $message.Button; Token = $message.Token }) }
        else { $message.Buttons }
    foreach ($choice in $choices) {
        if ($choice.Token -cnotmatch '^[0-9a-f]{32}$') { throw 'Invalid SW-Agent notification action.' }
        $button = $document.CreateElement('action')
        $button.SetAttribute('content', $choice.Label)
        $button.SetAttribute('activationType', 'protocol')
        $button.SetAttribute('arguments', $scheme + '://activate/' + $choice.Token)
        [void] $actions.AppendChild($button)
    }
    [void] $document.DocumentElement.AppendChild($actions)
}

$xml = [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType=WindowsRuntime]::new()
$xml.LoadXml($document.OuterXml)
$toast = [Windows.UI.Notifications.ToastNotification, Windows.UI.Notifications, ContentType=WindowsRuntime]::new($xml)
$toast.Tag = $message.Token.Substring(0, 16)
$toast.Group = 'SwAgent'
$manager = [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType=WindowsRuntime]
$manager::CreateToastNotifier($appId).Show($toast)
