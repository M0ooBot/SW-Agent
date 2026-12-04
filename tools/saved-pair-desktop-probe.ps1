# A harmless Windows Forms startup and argv probe for the private acceptance desktop.
param([string]$Token,[string]$Receipt)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
$form = [Windows.Forms.Form]::new()
$form.Text = $Token
$timer = [Windows.Forms.Timer]::new()
$timer.Interval = 6000
$timer.Add_Tick({ $timer.Stop(); $form.Close() })
$form.Add_Shown({
    @{pid=$PID; token=$Token; workingDirectory=[Environment]::CurrentDirectory} |
        ConvertTo-Json | Set-Content -LiteralPath $Receipt -Encoding UTF8
    $timer.Start()
})
[Windows.Forms.Application]::Run($form)
$timer.Dispose()
$form.Dispose()
