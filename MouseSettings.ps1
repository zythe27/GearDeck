# Starts the Axiontune app. The app itself is in the .cs file next to this one with the same name (Axiontune.cs; GearDeck.cs in older copies).
# It is built into an .exe of the same name in this folder (again only when the code changes), so Windows and Task Manager show
# Axiontune with its own name and icon. If the .exe can't be built or started, Axiontune runs inside this PowerShell.
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
# Started as admin from Program Files: build in a temp folder only admins can change (the user's temp folder can be
# changed by any program, which could swap the code being built).
try {
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if ($isAdmin -and $here.StartsWith($env:ProgramFiles, [StringComparison]::OrdinalIgnoreCase)) {
        $safeTemp = Join-Path $here 'temp'
        New-Item -ItemType Directory -Force $safeTemp | Out-Null
        $env:TEMP = $safeTemp; $env:TMP = $safeTemp
    }
} catch { }
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$appName = [IO.Path]::GetFileNameWithoutExtension($MyInvocation.MyCommand.Path)
$code = Join-Path $here ($appName + '.cs')
$appArgs = @("--appdir=$here") + @($args | ForEach-Object { "$_" })

# Returns the path of an up-to-date app .exe, or $null.
function Get-AppExe {
    try {
        $exe = Join-Path $here ($appName + '.exe')
        $stamp = "$exe.hash"
        # The icon in your Windows accent colour (made by Axiontune), else the standard one.
        $ico = Get-ChildItem $here -Filter 'icon-*.ico' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
        if (-not $ico) { $ico = Join-Path $here 'app.ico' }
        $hash = 'v1|' + (Get-FileHash $code -Algorithm SHA256).Hash
        if (Test-Path $ico) { $hash += '|' + (Get-FileHash $ico -Algorithm SHA256).Hash }
        if ((Test-Path $exe) -and (Test-Path $stamp) -and ([IO.File]::ReadAllText($stamp).Trim() -eq $hash)) { return $exe }

        $tmp = Join-Path $env:TEMP ($appName + '-' + [guid]::NewGuid().ToString('N') + '.exe')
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

        # The old .exe may still be closing (restart after an update): wait for it a little.
        for ($i = 0; $i -lt 40; $i++) {
            try { Move-Item $tmp $exe -Force -ErrorAction Stop; break } catch { Start-Sleep -Milliseconds 250 }
        }
        if (Test-Path $tmp) { Remove-Item $tmp -ErrorAction SilentlyContinue; return $null }
        [IO.File]::WriteAllText($stamp, $hash)
        return $exe
    } catch { return $null }
}

# Smart App Control on: Windows turns down an .exe built on this PC and says so in a notification every time,
# so don't build or try it at all: run inside PowerShell straight away.
$sacOn = $false
try { $sacOn = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy' -ErrorAction Stop).VerifiedAndReputablePolicyState -eq 1 } catch { }
$exe = if ($sacOn) { $null } else { Get-AppExe }
if ($exe) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo $exe
    $psi.Arguments = ($appArgs | ForEach-Object { '"' + ($_ -replace '"', '') + '"' }) -join ' '
    $psi.WorkingDirectory = $here
    $psi.UseShellExecute = $false
    # Smart App Control can turn a just-built .exe down for a few seconds while Windows checks it: try again.
    # When this same .exe was turned down before, try it just once, so Axiontune isn't slow to open.
    $blockedFile = "$exe.blocked"
    $stampNow = ''; try { $stampNow = [IO.File]::ReadAllText("$exe.hash").Trim() } catch { }
    $wasBlocked = (Test-Path $blockedFile) -and ([IO.File]::ReadAllText($blockedFile).Trim() -eq $stampNow)
    $tries = if ($wasBlocked) { 1 } else { 6 }
    for ($try = 0; $try -lt $tries; $try++) {
        try {
            [void][System.Diagnostics.Process]::Start($psi)
            Remove-Item $blockedFile -ErrorAction SilentlyContinue
            exit 0
        } catch { if ($try -lt $tries - 1) { Start-Sleep -Seconds 2 } }
    }
    # Still blocked: run it here instead (Task Manager then shows Windows PowerShell).
    try { [IO.File]::WriteAllText($blockedFile, $stampNow) } catch { }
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
        [System.Windows.Forms.MessageBox]::Show("Axiontune could not start:`n`n" + $first, 'Axiontune') | Out-Null
        exit 1
    }
}
[MouseSettingsApp.Program]::Main([string[]]$appArgs)
