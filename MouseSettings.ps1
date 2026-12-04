# Starts the GearDeck app. The app itself is in GearDeck.cs next to this file (same name as this script, ending in .cs).
# It is built into GearDeck.exe in this folder (again only when the code changes), so Windows and Task Manager show
# GearDeck with its own name and icon. If the .exe can't be built or started, GearDeck runs inside this PowerShell.
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$code = Join-Path $here ([IO.Path]::GetFileNameWithoutExtension($MyInvocation.MyCommand.Path) + '.cs')
$appArgs = @("--appdir=$here") + @($args | ForEach-Object { "$_" })

# Returns the path of an up-to-date GearDeck.exe, or $null.
function Get-GearDeckExe {
    try {
        $exe = Join-Path $here 'GearDeck.exe'
        $stamp = "$exe.hash"
        # The icon in your Windows accent colour (made by GearDeck), else the standard one.
        $ico = Get-ChildItem $here -Filter 'icon-*.ico' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
        if (-not $ico) { $ico = Join-Path $here 'app.ico' }
        $hash = 'v1|' + (Get-FileHash $code -Algorithm SHA256).Hash
        if (Test-Path $ico) { $hash += '|' + (Get-FileHash $ico -Algorithm SHA256).Hash }
        if ((Test-Path $exe) -and (Test-Path $stamp) -and ([IO.File]::ReadAllText($stamp).Trim() -eq $hash)) { return $exe }

        $tmp = Join-Path $env:TEMP ('GearDeck-' + [guid]::NewGuid().ToString('N') + '.exe')
        $cp = New-Object System.CodeDom.Compiler.CompilerParameters
        $cp.GenerateExecutable = $true
        $cp.OutputAssembly = $tmp
        $cp.MainClass = 'MouseSettingsApp.Program'
        $cp.TreatWarningsAsErrors = $false
        $cp.CompilerOptions = '/target:winexe /optimize+'
        if (Test-Path $ico) { $cp.CompilerOptions += ' /win32icon:"' + $ico + '"' }
        foreach ($r in 'System.dll', 'System.Core.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll') { [void]$cp.ReferencedAssemblies.Add($r) }
        $res = (New-Object Microsoft.CSharp.CSharpCodeProvider).CompileAssemblyFromFile($cp, $code)
        if ($res.Errors.HasErrors -or -not (Test-Path $tmp)) { Remove-Item $tmp -ErrorAction SilentlyContinue; return $null }

        # The old GearDeck.exe may still be closing (restart after an update): wait for it a little.
        for ($i = 0; $i -lt 40; $i++) {
            try { Move-Item $tmp $exe -Force -ErrorAction Stop; break } catch { Start-Sleep -Milliseconds 250 }
        }
        if (Test-Path $tmp) { Remove-Item $tmp -ErrorAction SilentlyContinue; return $null }
        [IO.File]::WriteAllText($stamp, $hash)
        return $exe
    } catch { return $null }
}

$exe = Get-GearDeckExe
if ($exe) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo $exe
    $psi.Arguments = ($appArgs | ForEach-Object { '"' + ($_ -replace '"', '') + '"' }) -join ' '
    $psi.WorkingDirectory = $here
    $psi.UseShellExecute = $false
    # Smart App Control can turn a just-built .exe down for a few seconds while Windows checks it: try again.
    for ($try = 0; $try -lt 6; $try++) {
        try { [void][System.Diagnostics.Process]::Start($psi); exit 0 } catch { Start-Sleep -Seconds 2 }
    }
    # Still blocked: run it here instead (Task Manager then shows Windows PowerShell).
}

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
[MouseSettingsApp.Program]::Main([string[]]$appArgs)
