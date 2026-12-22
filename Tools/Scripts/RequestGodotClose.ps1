<#
.SYNOPSIS
    Politely asks a running Godot editor to save and close, via the addons/external_close plugin.

.DESCRIPTION
    Writes <project>/.godot/external_close_request. The plugin shows a 10 second countdown dialog that the user
    can cancel. This script waits for the outcome and reports it.

    Output / exit codes:
        closed     (0) - editor was not running, or it has exited
        cancelled  (1) - the user pressed Cancel
        timeout    (2) - editor agreed to close but is still running (probably a save prompt is up)
        no-plugin  (3) - editor is running but never picked up the request (plugin missing/disabled)

.EXAMPLE
    ./Tools/Scripts/RequestGodotClose.ps1 -Project Prototypes
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$Project,
    [int]$PickupTimeoutSeconds = 5,
    [int]$CloseTimeoutSeconds = 40
)

$ErrorActionPreference = 'Stop'

$projectDir = (Resolve-Path $Project).Path.TrimEnd('\', '/')
$projectFile = Join-Path $projectDir 'project.godot'
if (-not (Test-Path $projectFile)) {
    throw "No project.godot in $projectDir"
}

$projectName = (Select-String -Path $projectFile -Pattern '^config/name="(.*)"$').Matches[0].Groups[1].Value

function Get-EditorProcesses {
    $normalizedDir = $projectDir.Replace('/', '\').ToLowerInvariant()
    Get-CimInstance Win32_Process -Filter "Name like 'Godot%'" | Where-Object {
        $cmd = ([string]$_.CommandLine).Replace('/', '\').ToLowerInvariant()
        $title = (Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue).MainWindowTitle
        $cmd.Contains($normalizedDir) -or ($title -and $title -like "* - $projectName - Godot Engine*")
    }
}

function Finish([string]$result, [int]$code) {
    Write-Output $result
    exit $code
}

$editors = @(Get-EditorProcesses)
if ($editors.Count -eq 0) {
    Finish 'closed' 0
}

$godotDir = Join-Path $projectDir '.godot'
$requestPath = Join-Path $godotDir 'external_close_request'
$responsePath = Join-Path $godotDir 'external_close_response'

Remove-Item $responsePath -ErrorAction SilentlyContinue
Set-Content -Path $requestPath -Value 'close' -NoNewline

# Wait for the plugin to consume the request
$deadline = (Get-Date).AddSeconds($PickupTimeoutSeconds)
while ((Test-Path $requestPath) -and (Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 200
}

if (Test-Path $requestPath) {
    Remove-Item $requestPath -ErrorAction SilentlyContinue
    Finish 'no-plugin' 3
}

# Wait for the user's decision, then for the process to exit
$deadline = (Get-Date).AddSeconds($CloseTimeoutSeconds)
while ((Get-Date) -lt $deadline) {
    $response = if (Test-Path $responsePath) { (Get-Content $responsePath -Raw).Trim() } else { $null }

    if ($response -eq 'cancelled') {
        Remove-Item $responsePath -ErrorAction SilentlyContinue
        Finish 'cancelled' 1
    }

    if (@(Get-EditorProcesses).Count -eq 0) {
        Remove-Item $responsePath -ErrorAction SilentlyContinue
        Finish 'closed' 0
    }

    Start-Sleep -Milliseconds 250
}

Finish 'timeout' 2
