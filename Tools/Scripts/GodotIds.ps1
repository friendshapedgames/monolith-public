<#
.SYNOPSIS
    Generates or repairs .tscn/.tres resource IDs using Godot's own generator (Resource.generate_scene_unique_id).

.DESCRIPTION
    Runs GodotIds.gd in a headless Godot, outside of any project, so nothing gets imported.
    The Godot version is read from the project's config/features (or the repo's Prototypes project if no
    file is involved), and the editor is expected at E:\Godot\<version>\.

    Close the Godot editor before using 'fix' on a project's files (see RequestGodotClose.ps1).

.EXAMPLE
    ./Tools/Scripts/GodotIds.ps1 new -Ext 3            # 3_k2jd8      (ext_resource id)
    ./Tools/Scripts/GodotIds.ps1 new -Sub StyleBoxFlat  # StyleBoxFlat_x81kq (sub_resource id)
    ./Tools/Scripts/GodotIds.ps1 new -Count 4           # four bare 5 character suffixes

.EXAMPLE
    ./Tools/Scripts/GodotIds.ps1 fix Prototypes/Scenes/Foo.tscn
    Rewrites any IDs not in Godot's format, plus their ExtResource/SubResource references.

.EXAMPLE
    ./Tools/Scripts/GodotIds.ps1 fix Prototypes/Scenes/Foo.tscn -Id 1_cmdui, 3_actbtn
    Also rewrites the named IDs even though they look valid.
#>
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet('new', 'fix')]
    [string]$Command,

    [Parameter(Position = 1, ValueFromRemainingArguments = $true)]
    [string[]]$Files = @(),

    [int]$Ext = -1,
    [string]$Sub,
    [int]$Count = 1,
    [string[]]$Id = @(),
    [string]$GodotVersion
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path

function Find-ProjectFile([string]$startPath) {
    $dir = Split-Path -Parent (Resolve-Path $startPath).Path
    while ($dir) {
        $candidate = Join-Path $dir 'project.godot'
        if (Test-Path $candidate) { return $candidate }
        $dir = Split-Path -Parent $dir
    }
    return $null
}

if (-not $GodotVersion) {
    $projectFile = if ($Files.Count -gt 0) { Find-ProjectFile $Files[0] } else { Join-Path $repoRoot 'Prototypes/project.godot' }
    if (-not $projectFile) { throw "Couldn't find a project.godot above $($Files[0]); pass -GodotVersion" }
    $features = (Select-String -Path $projectFile -Pattern '^config/features=PackedStringArray\("([0-9.]+)"').Matches
    if (-not $features) { throw "No version in config/features of $projectFile; pass -GodotVersion" }
    $minor = $features[0].Groups[1].Value
    # Pick the newest installed patch release of that minor version, eg: 4.6 -> E:\Godot\4.6.2
    $GodotVersion = Get-ChildItem 'E:\Godot' -Directory |
        Where-Object { $_.Name -eq $minor -or $_.Name.StartsWith("$minor.") } |
        Sort-Object { [version]$_.Name } | Select-Object -Last 1 -ExpandProperty Name
    if (-not $GodotVersion) { throw "No Godot $minor install under E:\Godot" }
}

$godot = Get-ChildItem (Join-Path 'E:\Godot' $GodotVersion) -Filter 'Godot_*_console.exe' | Select-Object -First 1
if (-not $godot) { throw "No Godot console exe in E:\Godot\$GodotVersion" }

$userArgs = @($Command)
if ($Command -eq 'new') {
    if ($Ext -ge 0) { $userArgs += @('--ext', $Ext) }
    if ($Sub) { $userArgs += @('--sub', $Sub) }
    $userArgs += @('--count', $Count)
} else {
    if ($Files.Count -eq 0) { throw 'fix needs at least one file' }
    $userArgs += $Files | ForEach-Object { (Resolve-Path $_).Path }
    # Split on commas too, since 'pwsh -File' passes "-Id a,b" as a single string.
    foreach ($i in ($Id -split ',' | Where-Object { $_ })) { $userArgs += @('--id', $i.Trim()) }
}

# Run from an empty directory so Godot doesn't pick up (and import) a project.
$workDir = Join-Path ([IO.Path]::GetTempPath()) 'GodotIds'
New-Item -ItemType Directory -Force $workDir | Out-Null
$script = Join-Path $PSScriptRoot 'GodotIds.gd'

Push-Location $workDir
try {
    $output = & $godot.FullName --headless --no-header --script $script -- @userArgs 2>&1
    $code = $LASTEXITCODE
} finally {
    Pop-Location
}

$output | ForEach-Object { "$_" } | Where-Object { $_ -ne '' }
exit $code
