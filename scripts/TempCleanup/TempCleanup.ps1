# Deletes files in the user's %TEMP% folder that are older than CutoffDays.
# Runs recursively; files/folders that fail to delete (locked, in-use) are silently skipped.

param(
    [switch]$DryRun,
    [string]$ConfigPath = "$env:LOCALAPPDATA\ScriptSuite\Configs\TempCleanup.json",
    [string[]]$IncludeOnly = @()
)

# Fallback defaults, used only when the config file is missing (e.g. run
# standalone before the app has ever written a config). The app normally
# copies its shipped default config to the path above on first run.
$Config = @{
    TargetFolders = @("$env:TEMP")
    CutoffDays    = 7
}

if (Test-Path -LiteralPath $ConfigPath) {
    try {
        $loaded = Get-Content -LiteralPath $ConfigPath -Raw | ConvertFrom-Json
        if ($null -ne $loaded) { $Config = $loaded } else { throw "empty config" }
    } catch {
        Write-Warning "TempCleanup config is corrupt or unreadable at $ConfigPath — using defaults (TargetFolders=$env:TEMP, CutoffDays=7). Check or reset the config via Settings."
    }
    $raw = (Get-Content -LiteralPath $ConfigPath -Raw -ErrorAction SilentlyContinue)
    if ($null -ne $raw -and $raw.Trim() -eq "") {
        Write-Warning "TempCleanup config is empty at $ConfigPath — using defaults (TargetFolders=$env:TEMP, CutoffDays=7)."
    }
}

# JSON stores env-var paths as "%TEMP%"/"%USERPROFILE%\..."; expand them at load time.
function Expand-ConfigPath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $Path }
    [Environment]::ExpandEnvironmentVariables($Path.Trim().Trim('"', "'"))
}

# IgnoreFolders (list of paths, default empty): files under an ignored folder
# are never deleted, regardless of age. Same matching as EmptyFolderCleanup:
# env-expanded, trailing-slash normalized, case-insensitive, \\?\ agnostic.
# A file is exempt when its own path equals an entry or lives under one, so
# this composes with the age filter (ignore wins over age) and with IncludeOnly
# (ignore wins over explicit selection). Missing key = @() so existing configs
# behave exactly as before. Note TempCleanup deletes FILES only — folders
# themselves (ignored or not) are never removed by this script.
$ignoreRaw = @()
if ($Config -is [hashtable]) {
    if ($Config.ContainsKey("IgnoreFolders") -and $null -ne $Config["IgnoreFolders"]) { $ignoreRaw = @($Config["IgnoreFolders"]) }
} elseif ($null -ne $Config.PSObject.Properties["IgnoreFolders"] -and $null -ne $Config.IgnoreFolders) {
    $ignoreRaw = @($Config.IgnoreFolders)
}

function Normalize-IgnorePath([string]$P) {
    if ([string]::IsNullOrWhiteSpace($P)) { return $null }
    $clean = $P.Trim().Trim('"', "'")
    $e = [Environment]::ExpandEnvironmentVariables($clean).TrimEnd('\', '/')
    if ($e.StartsWith("\\?\")) { $e = $e.Substring(4) }
    try { return [System.IO.Path]::GetFullPath($e).TrimEnd('\', '/') } catch { return $e }
}

$ignoreList = @()
foreach ($raw in $ignoreRaw) {
    $n = Normalize-IgnorePath ([string]$raw)
    if ($n) { $ignoreList += $n }
}

function Test-Ignored([string]$FullName) {
    if ($ignoreList.Count -eq 0) { return $false }
    $n = Normalize-IgnorePath $FullName
    if (-not $n) { return $false }
    foreach ($ig in $ignoreList) {
        if ($n.Equals($ig, [StringComparison]::OrdinalIgnoreCase) -or
            $n.StartsWith($ig + '\', [StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}

function Test-PathScope([string]$Path, [string]$ExpectedRoot) {
    if ([string]::IsNullOrWhiteSpace($Path)) { Write-Error "Path must be absolute: $Path (empty)"; exit 1 }
    $clean = $Path.Trim().Trim('"', "'")
    $expanded = [Environment]::ExpandEnvironmentVariables($clean)
    if (-not [System.IO.Path]::IsPathRooted($expanded)) { Write-Error "Path must be absolute: $Path"; exit 1 }

    try { $full = [System.IO.Path]::GetFullPath($expanded) } catch { $full = $expanded }
    $norm = $full.TrimEnd('\')

    # Denylist check: hard-abort with exit 1 regardless of elevation if path EQUALS or is an ancestor of:
    # drive root, %SystemRoot%, %ProgramFiles%, %ProgramFiles(x86)%, %ProgramData%, %USERPROFILE%, %APPDATA%, %LOCALAPPDATA%, %LOCALAPPDATA%\ScriptSuite, install dir
    $driveRoot = [System.IO.Path]::GetPathRoot($full)
    if (-not [string]::IsNullOrEmpty($driveRoot) -and $norm.Equals($driveRoot.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) {
        Write-Error "Path '$clean' is a drive root — aborting."
        exit 1
    }

    $deniedTargets = [System.Collections.Generic.List[string]]::new()
    $envVars = @(
        $env:SystemRoot,
        $env:ProgramFiles,
        ${env:ProgramFiles(x86)},
        $env:ProgramData,
        $env:USERPROFILE,
        $env:APPDATA,
        $env:LOCALAPPDATA
    )
    foreach ($ev in $envVars) {
        if (-not [string]::IsNullOrWhiteSpace($ev)) {
            try { $deniedTargets.Add([System.IO.Path]::GetFullPath($ev).TrimEnd('\')) } catch {}
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        try { $deniedTargets.Add([System.IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA "ScriptSuite")).TrimEnd('\')) } catch {}
    }
    try {
        $parentInstall = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\..")).TrimEnd('\')
        if (-not $deniedTargets.Contains($parentInstall)) { $deniedTargets.Add($parentInstall) }
    } catch {}
    if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        try {
            $pfInstall = [System.IO.Path]::GetFullPath((Join-Path $env:ProgramFiles "ScriptSuite")).TrimEnd('\')
            if (-not $deniedTargets.Contains($pfInstall)) { $deniedTargets.Add($pfInstall) }
        } catch {}
    }

    foreach ($d in $deniedTargets) {
        if ($norm.Equals($d, [StringComparison]::OrdinalIgnoreCase) -or
            $d.StartsWith($norm + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            Write-Error "Path '$clean' is denylisted or an ancestor of protected path '$d' — aborting."
            exit 1
        }
    }

    if ($ExpectedRoot) {
        $exp = [Environment]::ExpandEnvironmentVariables($ExpectedRoot.Trim().Trim('"', "'"))
        try { $root = [System.IO.Path]::GetFullPath($exp).TrimEnd('\') } catch { $root = $exp.TrimEnd('\') }
        $isInside = $norm.Equals($root, [StringComparison]::OrdinalIgnoreCase) -or
                    $norm.StartsWith($root + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)
        if (-not $isInside) {
            $isElevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
            if ($isElevated) {
                Write-Error "Path '$clean' is outside expected scope (expected under '$ExpectedRoot') — aborting (elevated execution)"
                exit 1
            } else {
                Write-Warning "Path '$clean' is outside expected scope (expected under '$ExpectedRoot') — proceeding anyway"
            }
        }
    }
    if ($clean -match '[\. ]$') { Write-Warning "Trailing space/dot will be stripped by Windows: '$clean'" }
}

# Ask the Shell transfer source for a recycle operation specifically. A
# general delete operation with ALLOWUNDO can still choose permanent deletion.
if (-not $DryRun -and -not ('TempFileRecycler' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
public static class TempFileRecycler {
    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem {
        void BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out ITransferSource source);
    }
    [ComImport, Guid("00ADB003-BDE9-45C6-8E29-D09F9353E108"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITransferSource {
        // Unused vtable slots preceding RecycleItem in shobjidl_core.h.
        void Advise(); void Unadvise(); void SetProperties(); void OpenItem(); void MoveItem();
        void RecycleItem(IShellItem item, IShellItem recycleBin, uint flags, out IShellItem recycled);
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IShellItem item);

    public static void Recycle(string path) {
        Guid iid = typeof(IShellItem).GUID, sourceId = typeof(ITransferSource).GUID;
        Guid transfer = new Guid("D5E346A1-F753-4932-B403-4574800E2498");
        IShellItem parent = null, item = null, bin = null, recycled = null;
        ITransferSource source = null;
        try {
            SHCreateItemFromParsingName(Path.GetDirectoryName(path), IntPtr.Zero, ref iid, out parent);
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out item);
            SHCreateItemFromParsingName("shell:RecycleBinFolder", IntPtr.Zero, ref iid, out bin);
            parent.BindToHandler(IntPtr.Zero, ref transfer, ref sourceId, out source);
            source.RecycleItem(item, bin, 0, out recycled);
            if (recycled == null) throw new IOException("Windows did not confirm recycling: " + path);
        } finally {
            foreach (object obj in new object[] { recycled, source, bin, item, parent })
                if (obj != null) Marshal.ReleaseComObject(obj);
        }
    }
}
'@
}

function Remove-FileToRecycleBin([string]$Path) {
    [TempFileRecycler]::Recycle($Path)
}

# Target folders resolution (backward-compatible):
# If both TargetFolders and TargetFolder exist, TargetFolders wins.
# If only legacy TargetFolder exists, treat it as a single-item list.
# Never silently rewrite old configs.
$rawRoots = @()
if ($Config -is [hashtable]) {
    if ($Config.ContainsKey("TargetFolders") -and $null -ne $Config["TargetFolders"]) {
        $rawRoots = @($Config["TargetFolders"])
    } elseif ($Config.ContainsKey("TargetFolder") -and $null -ne $Config["TargetFolder"]) {
        $rawRoots = @($Config["TargetFolder"])
    }
} elseif ($null -ne $Config.PSObject) {
    if ($null -ne $Config.PSObject.Properties["TargetFolders"] -and $null -ne $Config.TargetFolders) {
        $rawRoots = @($Config.TargetFolders)
    } elseif ($null -ne $Config.PSObject.Properties["TargetFolder"] -and $null -ne $Config.TargetFolder) {
        $rawRoots = @($Config.TargetFolder)
    }
}
if ($rawRoots.Count -eq 0) {
    $rawRoots = @("$env:TEMP")
}

# Every root goes through Test-PathScope and the denylist individually;
# any denylisted root aborts the whole run before anything is deleted (hard abort).
$normalizedRoots = [System.Collections.Generic.List[string]]::new()
$seenRoots = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)

foreach ($r in $rawRoots) {
    if ([string]::IsNullOrWhiteSpace($r)) { continue }
    $expanded = Expand-ConfigPath ([string]$r)
    Test-PathScope $expanded $env:TEMP
    $norm = try { [System.IO.Path]::GetFullPath($expanded).TrimEnd('\', '/') } catch { $expanded.TrimEnd('\', '/') }
    if ($seenRoots.Add($norm)) {
        $normalizedRoots.Add($norm)
    } else {
        Write-Warning "Dropping duplicate target folder: '$norm'"
    }
}

# De-duplicate roots: drop a root that lies inside another listed root
$sortedRoots = @($normalizedRoots | Sort-Object { $_.Length })
$filteredRoots = [System.Collections.Generic.List[string]]::new()

foreach ($candidate in $sortedRoots) {
    $isNested = $false
    foreach ($existing in $filteredRoots) {
        if ($candidate.StartsWith($existing + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
            $candidate.StartsWith($existing + [System.IO.Path]::AltDirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            $isNested = $true
            Write-Warning "Dropping nested target folder '$candidate' because it is inside '$existing'"
            break
        }
    }
    if (-not $isNested) {
        $filteredRoots.Add($candidate)
    }
}

# Cat3c low-priority guard: Z:\ (nonexistent drive) and similar bad provider
# paths make Get-ChildItem -File throw a parameter-binding error instead of a
# graceful path-not-found. Test-Path first so missing folders surface as a plain
# warning, not a Failed error.
$validRoots = [System.Collections.Generic.List[string]]::new()
foreach ($root in $filteredRoots) {
    if (Test-Path -LiteralPath $root) {
        $validRoots.Add($root)
    } else {
        Write-Warning "Target folder '$root' does not exist or is not accessible — skipping."
    }
}

if ($validRoots.Count -eq 0) {
    if (-not $DryRun) { Write-Host "Temp cleanup: 0 deleted, 0 skipped (locked or in use)." }
    return
}

# R4: explicit warning on wrong-type CutoffDays
$cutoffDays = 7
$rawCut = $null
if ($Config -is [hashtable] -and $Config.ContainsKey("CutoffDays")) { $rawCut = $Config["CutoffDays"] }
elseif ($null -ne $Config.PSObject.Properties["CutoffDays"]) { $rawCut = $Config.CutoffDays }
if ($null -ne $rawCut) {
    try { $cutoffDays = [int]$rawCut } catch { Write-Warning "CutoffDays value '$rawCut' is invalid — using default 7"; $cutoffDays = 7 }
}
if ($cutoffDays -lt 0) {
    Write-Warning "CutoffDays is negative ($cutoffDays) — treating as 0."
    $cutoffDays = 0
}
$cutoff = (Get-Date).AddDays(-$cutoffDays)

# Recurse through target folders and either preview (DryRun) or delete files
# older than the cutoff. Each delete goes to the Recycle Bin; files/folders that
# fail (locked, in-use) are skipped and REPORTED (WARN line + summary), never
# silently swallowed, so a run can't claim success while leaving files behind.
# In dry-run the affected files are emitted as structured objects
# (Action/Target/Detail) for the app's preview UI.
$script:deletedCount = 0
$script:skippedCount  = 0
foreach ($target in $validRoots) {
    Get-ChildItem -LiteralPath $target -File -Force -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -lt $cutoff } |
        ForEach-Object {
            # IgnoreFolders: files under an ignored folder are never touched,
            # regardless of age. Single pipeline covers DryRun and real alike.
            if (Test-Ignored $_.FullName) { return }
            # Milestone 8: when the app confirms a preview with items deselected,
            # it passes -IncludeOnly (the Target full paths the user kept checked).
            # Only those targets are touched; everything else is left alone.
            if ($IncludeOnly.Count -gt 0 -and $IncludeOnly -notcontains $_.FullName) { return }
            if ($DryRun) {
                [PSCustomObject]@{
                    Action = 'Delete'
                    Target = $_.FullName
                    Detail = [string]::Format([System.Globalization.CultureInfo]::InvariantCulture, '{0:N1} MB, last modified {1:yyyy-MM-dd}', $_.Length / 1MB, $_.LastWriteTime)
                }
            } else {
                try {
                    Remove-FileToRecycleBin $_.FullName
                    $script:deletedCount++
                } catch {
                    Write-Warning "Skipped file: $($_.Exception.Message)"
                    $script:skippedCount++
                }
            }
        }
}
if (-not $DryRun) {
    Write-Host "Temp cleanup: $script:deletedCount deleted, $script:skippedCount skipped (locked or in use)."
}
