# Starts the GearDeck app. The app itself is in GearDeck.cs next to this file (same name as this script, ending in .cs).
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$code = Join-Path $here ([IO.Path]::GetFileNameWithoutExtension($MyInvocation.MyCommand.Path) + '.cs')
try {
    Add-Type -Path $code -ReferencedAssemblies System.Windows.Forms, System.Drawing -WarningAction SilentlyContinue -ErrorAction Stop
} catch {
    $first = $_.Exception.Message
    # An update that doesn't start: go back to the previous version kept as .bak.
    $backup = "$code.bak"
    $ok = $false
    if (Test-Path $backup) {
        try {
            Copy-Item $backup $code -Force
            Add-Type -Path $code -ReferencedAssemblies System.Windows.Forms, System.Drawing -WarningAction SilentlyContinue -ErrorAction Stop
            $ok = $true
        } catch { }
    }
    if (-not $ok) {
        [System.Windows.Forms.MessageBox]::Show("GearDeck could not start:`n`n" + $first, 'GearDeck') | Out-Null
        exit 1
    }
}
$appArgs = @("--appdir=$here") + @($args | ForEach-Object { "$_" })
[MouseSettingsApp.Program]::Main([string[]]$appArgs)
