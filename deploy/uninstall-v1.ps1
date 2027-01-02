# Windows 1.x agent only. Preview by default; use -Apply in an elevated PowerShell.
[CmdletBinding(SupportsShouldProcess)]
param([switch]$Apply)
$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script in an elevated PowerShell (including preview).'
}

$name = 'SNM Agent'
$programs = [Environment]::GetFolderPath('ProgramFiles')
$dir = Join-Path $programs 'snm-agent'
$exe = Join-Path $dir 'snm-agent.exe'
$config = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'snm-agent\agent.env'
$task = @(Get-ScheduledTask -TaskPath '\' | Where-Object { $_.TaskName -eq $name })
foreach ($path in $programs, $dir, $exe) {
    if (Test-Path -LiteralPath $path) {
        $item = Get-Item -Force -LiteralPath $path
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            ($item.PSIsContainer -ne ($path -ne $exe))) { throw "Unexpected path: $path" }
    }
}
if ($task.Count -eq 0) {
    if (Test-Path -LiteralPath $exe) { throw "Task missing. Inspect manually: $exe" }
    Write-Output 'No standard 1.x agent found. Nothing changed.'
    return
}
if ($task.Count -ne 1 -or $task[0].Actions.Count -ne 1 -or
    $task[0].Actions[0].Execute -ne $exe -or $task[0].Actions[0].WorkingDirectory -ne $dir -or
    $task[0].Actions[0].Arguments -ne ('run --env-file "' + $config + '"')) {
    throw 'Task does not match the standard 1.x agent. Nothing changed.'
}
Write-Output "Remove task '\$name' and $exe. Keep $config. Revoke the old key on the 1.x master."
if (-not $Apply) { Write-Output 'Preview only. Use -Apply to uninstall.'; return }
if (-not $PSCmdlet.ShouldProcess("\$name", 'Uninstall Lightning Monitor 1.x agent')) { return }
Disable-ScheduledTask -InputObject $task[0] | Out-Null
Stop-ScheduledTask -InputObject $task[0]
# Never kill unrelated processes by name or recursively delete the program directory.
if (Test-Path -LiteralPath $exe -PathType Leaf) {
    for ($i = 0; ; $i++) {
        try { Remove-Item -LiteralPath $exe -ErrorAction Stop; break }
        catch { if ($i -ge 20) { throw }; Start-Sleep -Milliseconds 250 }
    }
}
Unregister-ScheduledTask -InputObject $task[0] -Confirm:$false
Write-Output 'Uninstalled the 1.x Windows agent.'
