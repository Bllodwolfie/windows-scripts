# Permanently empties the Recycle Bin. This is a real, irreversible delete —
# files emptied here cannot be recovered. In dry-run mode nothing is deleted;
# the script instead lists what is currently in the Recycle Bin and would be
# permanently lost, as structured objects for the app's preview UI.

param(
    [switch]$DryRun,
    [string]$ConfigPath = "$env:LOCALAPPDATA\ScriptSuite\Configs\EmptyRecycleBin.json",
    [string[]]$IncludeOnly = @()
)

# Invalid configuration must never silently become an unrestricted clear.
$minAgeDays = 0
if (Test-Path -LiteralPath $ConfigPath) {
    $config = Get-Content -LiteralPath $ConfigPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    if ($config -isnot [pscustomobject]) { throw "Invalid Recycle Bin configuration." }
    if ($null -ne $config.PSObject.Properties['MinAgeDays']) {
        if (-not [int]::TryParse([string]$config.MinAgeDays, [ref]$minAgeDays) -or $minAgeDays -lt 0) {
            throw "MinAgeDays must be a nonnegative integer."
        }
    }
}
$cutoff = [DateTime]::UtcNow.AddDays(-$minAgeDays)
$restricted = $PSBoundParameters.ContainsKey('IncludeOnly')
if ($restricted -and $IncludeOnly.Count -eq 0) { return }
if (!$DryRun -and !$restricted -and $minAgeDays -eq 0) {
    Clear-RecycleBin -Force -ErrorAction Stop
    return
}

# The shell exposes each recycled item's unique physical path. Its original
# display name alone cannot distinguish multiple deletions of the same file.
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$shell = New-Object -ComObject Shell.Application
$selected = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($id in $IncludeOnly) { [void]$selected.Add($id) }
foreach ($item in $shell.Namespace(10).Items()) {
    $dataPath = [string]$item.Path
    $from = [string]$item.ExtendedProperty('System.Recycle.DeletedFrom')
    $name = [IO.Path]::GetFileName($dataPath)
    $parent = [IO.Path]::GetDirectoryName($dataPath)
    $drive = [IO.Path]::GetPathRoot($dataPath)
    $valid = $drive -match '^[A-Za-z]:\\$' -and $name -like '$R?*' -and
        $parent -eq [IO.Path]::Combine($drive, '$Recycle.Bin', $sid)
    $stamp = $null
    if ($valid) {
        $metadata = Join-Path $parent ('$I' + $name.Substring(2))
        try {
            # Versions 1 and 2 both store the UTC deletion FILETIME at offset 16.
            # Shell display dates lose precision and may omit the time zone.
            $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($metadata))
            try {
                if ($reader.ReadInt64() -in 1, 2) {
                    $reader.BaseStream.Position = 16
                    $fileTime = $reader.ReadInt64()
                    if ($fileTime -gt 0) { $stamp = [DateTime]::FromFileTimeUtc($fileTime) }
                }
            } finally { $reader.Dispose() }
        } catch { $stamp = $null }
    }
    $key = "$dataPath|$($stamp.Ticks)"
    $eligible = $valid -and !$item.IsFolder -and $null -ne $stamp -and $stamp -le $cutoff
    if ($DryRun) {
        [pscustomobject]@{
            Action = if ($eligible) { 'Delete' } else { 'Skip' }
            Target = if ($from) { Join-Path $from $item.Name } else { $item.Name }
            SelectionId = $key
            Detail = if ($eligible) { "Permanently delete; recycled $($stamp.ToLocalTime())" } else { "Kept: young, unsupported, or unverifiable item" }
        }
        continue
    }
    if (!$eligible -or ($restricted -and !$selected.Remove($key))) { continue }
    try {
        if (![IO.File]::Exists($metadata) -or ![IO.File]::Exists($dataPath)) { continue }
        [IO.File]::Delete($dataPath)
        [IO.File]::Delete($metadata)
    } catch { Write-Warning "Could not remove selected Recycle Bin item: $_" }
}
if ($restricted -and $selected.Count -gt 0) {
    Write-Warning "$($selected.Count) selection(s) no longer match eligible Recycle Bin entries. Skipped."
}
