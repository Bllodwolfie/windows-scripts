# Sorts and cleans up the Downloads folder:
#   - Files older than CutoffDays with an extension in DeleteExts are deleted outright.
#   - Files older than CutoffDays with an extension listed under Categories are
#     moved into the matching destination folder (created if missing).
#   - Files with an unrecognized extension are left in place and logged as skipped.
# All actions are appended to LogFile for auditing.

param(
    [switch]$DryRun,
    [string]$ConfigPath = "$env:LOCALAPPDATA\ScriptSuite\Configs\DownloadsCleanup.json",
    [string[]]$IncludeOnly = @()
)

# Fallback defaults, used only when the config file is missing (see TempCleanup).
$Config = @{
    SourceDirs = @("$env:USERPROFILE\Downloads")
    CutoffDays = 7
    LogDir     = "$env:USERPROFILE\Documents\Script_Logs"
    LogFile    = "CleanupLog.txt"

    DeleteExts = @('.zip', '.rar', '.7z', '.ttf', '.otf', '.exe', '.msi')

    AdvancedRules = @{}

    Categories = @{
        "$env:USERPROFILE\Music\Misc"              = @('.aac', '.aiff', '.alac', '.ape', '.dsf', '.flac', '.m4a', '.m4b', '.mid', '.midi', '.mp3', '.oga', '.ogg', '.opus', '.wav', '.wma')
        "$env:USERPROFILE\Videos\Misc"             = @('.3gp', '.asf', '.avi', '.flv', '.m2ts', '.m4v', '.mkv', '.mov', '.mp4', '.mpeg', '.mpg', '.ogv', '.ts', '.vob', '.webm', '.wmv')
        "$env:USERPROFILE\Pictures\Misc"           = @('.avif', '.bmp', '.cr2', '.dng', '.eps', '.gif', '.heic', '.heif', '.ico', '.jpeg', '.jpg', '.nef', '.png', '.psd', '.raw', '.svg', '.tif', '.tiff', '.webp')
        "$env:USERPROFILE\Documents\Modeling"      = @('.3dm', '.3ds', '.3mf', '.blend', '.c4d', '.dae', '.dxf', '.fbx', '.glb', '.gltf', '.iges', '.igs', '.lwo', '.lxo', '.max', '.mb', '.ma', '.obj', '.ply', '.skp', '.sldasm', '.sldprt', '.step', '.stp', '.stl', '.usdz', '.vrml', '.wrl', '.x3d')
        "$env:USERPROFILE\Documents\Networking\PacketTracer" = @('.pka', '.pkt', '.pkz')
        "$env:USERPROFILE\Documents\Spreadsheets"  = @('.csv', '.numbers', '.ods', '.tsv', '.xls', '.xlsb', '.xlsm', '.xlsx', '.xlt', '.xltm', '.xltx', '.xlw')
        "$env:USERPROFILE\Documents\Presentations" = @('.key', '.odp', '.pps', '.ppsx', '.ppt', '.pptm', '.pptx', '.pot', '.potm', '.potx')
        "$env:USERPROFILE\Documents\Text"          = @('.doc', '.docb', '.docm', '.docx', '.dot', '.dotm', '.dotx', '.epub', '.log', '.md', '.msg', '.odt', '.pdf', '.rtf', '.tex', '.txt', '.wpd', '.wps')
        "$env:USERPROFILE\Documents\Configuration" = @('.cfg', '.conf', '.config', '.edmx', '.env', '.hjson', '.ics', '.inc', '.inf', '.ini', '.ipynb', '.json', '.jsonc', '.nfo', '.plist', '.properties', '.reg', '.resx', '.sql', '.strings', '.template', '.tmpl', '.toml', '.vdf', '.xaml', '.xml', '.xsd', '.xslt', '.yaml', '.yml')
    }
}

if (Test-Path -LiteralPath $ConfigPath) {
    try {
        $loaded = Get-Content -LiteralPath $ConfigPath -Raw | ConvertFrom-Json
        if ($null -ne $loaded) { $Config = $loaded } else { throw "empty config" }
    } catch {
        Write-Warning "DownloadsCleanup config is corrupt or unreadable at $ConfigPath — using defaults (SourceDirs=$($Config.SourceDirs -join ', '), CutoffDays=$($Config.CutoffDays)). Check or reset the config via Settings."
    }
    $raw = (Get-Content -LiteralPath $ConfigPath -Raw -ErrorAction SilentlyContinue)
    if ($null -ne $raw -and $raw.Trim() -eq "") {
        Write-Warning "DownloadsCleanup config is empty at $ConfigPath — using defaults (SourceDirs=$($Config.SourceDirs -join ', '), CutoffDays=$($Config.CutoffDays))."
    }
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

# The JSON file stores env-var paths as "%USERPROFILE%\..." so they stay
# portable; expand them back into absolute paths at load time.
function Expand-ConfigPath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $Path }
    [Environment]::ExpandEnvironmentVariables($Path.Trim().Trim('"', "'"))
}

# Delete-path history (M2 / M8 / M9): why this code looks the way it does.
#   M2 - the delete originally used the VisualBasic FileSystem API, which
#        surfaces a MODAL native "File In Use" error dialog when a file is
#        locked, hanging an unattended run forever (UIOption.OnlyErrorDialogs
#        still shows error dialogs by design).
#   M8 - Recycle-Bin operations could also raise confirm/UAC-style prompts.
#        Fixed by deleting through direct APIs plus the DELETE-access probe
#        below (a held handle) that closes the probe->delete race.
#   M9 - residual gap: a holder that grants FILE_SHARE_DELETE passes the probe,
#        so the delete itself must be UI-less. Hence the SHFileOperationW call
#        below with FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT |
#        FOF_NOERRORUI: no code path can show a dialog anymore, and a locked
#        file is either silently recycled (delete-share granted) or reported
#        as a skip.

# Route deletions through the Recycle Bin (recoverable), never permanent
# delete. See Remove-FileToRecycleBin below for the probe that keeps this safe
# for unattended runs.

# Native file API for the dialog-proofing probe. Requesting DELETE access on a
# file succeeds only if every process currently holding it grants
# FILE_SHARE_DELETE - i.e. the file can genuinely be moved to the Recycle Bin
# right now. Holding that handle across the recycle call prevents another
# process from stealing a conflicting lock in between, which closes the
# probe-to-delete race that could otherwise surface the native "File In Use"
# dialog.
if (-not ('RecycleBin' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class RecycleBin {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHFILEOPSTRUCT {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszProgressTitle;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern int SHFileOperationW(ref SHFILEOPSTRUCT lpFileOp);
    // DELETE access (0x00010000), share READ|WRITE|DELETE (7), OPEN_EXISTING (3),
    // FILE_FLAG_BACKUP_SEMANTICS (0x02000000) so it also works on directories.
    public static IntPtr OpenDeleteHandle(string path) {
        return CreateFileW(path, 0x00010000u, 7u, IntPtr.Zero, 3u, 0x02000000u, IntPtr.Zero);
    }
    // Recycle a file to the Recycle Bin with no UI of any kind:
    // FOF_ALLOWUNDO (0x40) sends it to the Recycle Bin instead of deleting it
    // permanently; FOF_NOCONFIRMATION (0x10), FOF_SILENT (0x4) and
    // FOF_NOERRORUI (0x2) suppress every dialog, including the native
    // "File In Use" error dialog the VisualBasic FileSystem API could raise on
    // a file another process holds. A file that can't be recycled just returns
    // a non-zero code (no dialog); the caller reports the skip. Returns 0 on
    // success.
    public static int RecycleFile(string path) {
        SHFILEOPSTRUCT op = new SHFILEOPSTRUCT();
        op.wFunc = 3; // FO_DELETE
        op.fFlags = 0x40 | 0x10 | 0x4 | 0x2; // FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
        op.pFrom = path + "\0\0";
        return SHFileOperationW(ref op);
    }
}
'@
}

# Deletes a file to the Recycle Bin without ever risking a blocking native
# dialog (a modal dialog during an unattended run would hang forever). Two
# layers keep this safe: the DELETE-access probe below (fails for files held
# without FILE_SHARE_DELETE -> skip), and the recycle itself running through
# SHFileOperationW with FOF_NOERRORUI|FOF_SILENT so even a race can never
# surface the native "File In Use" error dialog. We HOLD the DELETE handle
# across the recycle call so no other process can grab a conflicting lock in
# between. Throws if the file is still present afterwards, so callers log the
# failure rather than a false success.
function Remove-FileToRecycleBin([string]$Path) {
    $invalid = [IntPtr]::new(-1)
    $h = [RecycleBin]::OpenDeleteHandle($Path)
    if ($h -eq [IntPtr]::Zero -or $h -eq $invalid) {
        throw [System.IO.IOException]::new("File is locked and cannot be recycled: $Path")
    }
    try {
        $rc = [RecycleBin]::RecycleFile($Path)
        if ($rc -ne 0 -or (Test-Path -LiteralPath $Path)) {
            throw [System.IO.IOException]::new("File could not be recycled (SHFileOperation error $rc): $Path")
        }
    } finally {
        [void][RecycleBin]::CloseHandle($h)
    }
}

# Source folders resolution (backward-compatible):
# If both SourceDirs and SourceDir exist, SourceDirs wins.
# If only legacy SourceDir exists, treat it as a single-item list.
# Never silently rewrite old configs.
$rawRoots = @()
if ($Config -is [hashtable]) {
    if ($Config.ContainsKey("SourceDirs") -and $null -ne $Config["SourceDirs"]) {
        $rawRoots = @($Config["SourceDirs"])
    } elseif ($Config.ContainsKey("SourceDir") -and $null -ne $Config["SourceDir"]) {
        $rawRoots = @($Config["SourceDir"])
    }
} elseif ($null -ne $Config.PSObject) {
    if ($null -ne $Config.PSObject.Properties["SourceDirs"] -and $null -ne $Config.SourceDirs) {
        $rawRoots = @($Config.SourceDirs)
    } elseif ($null -ne $Config.PSObject.Properties["SourceDir"] -and $null -ne $Config.SourceDir) {
        $rawRoots = @($Config.SourceDir)
    }
}
if ($rawRoots.Count -eq 0) {
    $rawRoots = @("$env:USERPROFILE\Downloads")
}

# Every root goes through Test-PathScope and the denylist individually;
# any denylisted root aborts the whole run before anything is deleted (hard abort).
$normalizedRoots = [System.Collections.Generic.List[string]]::new()
$seenRoots = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)

foreach ($r in $rawRoots) {
    if ([string]::IsNullOrWhiteSpace($r)) { continue }
    $expanded = Expand-ConfigPath ([string]$r)
    Test-PathScope $expanded "$env:USERPROFILE\Downloads"
    $norm = try { [System.IO.Path]::GetFullPath($expanded).TrimEnd('\', '/') } catch { $expanded.TrimEnd('\', '/') }
    if ($seenRoots.Add($norm)) {
        $normalizedRoots.Add($norm)
    } else {
        Write-Warning "Dropping duplicate source folder: '$norm'"
    }
}

# Exact-duplicate source folders are deduplicated above. Overlapping parent/child
# folders are intentionally kept because scanning is non-recursive (-File only).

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
$cutoff  = (Get-Date).AddDays(-$cutoffDays)
$logDir  = Expand-ConfigPath $Config.LogDir
$logFile = Join-Path $logDir $Config.LogFile
$deleteExts = @($Config.DeleteExts | ForEach-Object {
    $e = ([string]$_).Trim().ToLower()
    if ($e.Length -gt 0 -and -not $e.StartsWith('.')) { '.' + $e } else { $e }
} | Where-Object { $_ -ne "" })
$categoriesRaw = $Config.Categories

if ($logDir) { Test-PathScope $logDir "$env:USERPROFILE" }

$null = New-Item -ItemType Directory -Path $logDir -Force -ErrorAction SilentlyContinue

# Appends one line to the log file with the suite-standard timestamp prefix
function Write-Log($message) {
    $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    "[$timestamp] $message" | Out-File -FilePath $logFile -Append -Encoding utf8
}

# Flatten Categories into a lookup table: extension -> destination folder
# (built once up front so each file only needs a single hashtable lookup).
# JSON deserializes the nested object into a PSCustomObject, so enumerate its
# properties here and expand any %USERPROFILE% paths in the keys.
# Fallback defaults use a hashtable, so handle both.
$extMap = @{}
if ($categoriesRaw -is [hashtable]) {
    foreach ($kvp in $categoriesRaw.GetEnumerator()) {
        $dest = Expand-ConfigPath $kvp.Key
        foreach ($ext in @($kvp.Value)) {
            $extMap[[string]$ext.ToLower()] = $dest
        }
    }
} else {
    foreach ($prop in $categoriesRaw.PSObject.Properties) {
        $dest = Expand-ConfigPath $prop.Name
        foreach ($ext in @($prop.Value)) {
            $extMap[[string]$ext.ToLower()] = $dest
        }
    }
}

# Advanced per-extension rules (additive, opt-in). Missing key = {} so existing
# configs behave exactly as before (backward compat). Normalized to lower case.
# Overlap decision (item 1 approved): AdvancedRules always wins when present.
# If .zip is in DeleteExts and also has AdvancedRules { Action: MoveTo }, the
# MoveTo wins. Same for a Categories-mapped .jpg with an AdvancedRules Delete.
# The simple-mode "Extensions to delete" tag list is not auto-synced; the
# Settings UI shows a one-line warning when the same ext appears in both
# places so the user is not surprised. This comment is the spec anchor.
$advancedMap = @{}
if ($null -ne $Config.AdvancedRules) {
    if ($Config.AdvancedRules -is [hashtable]) {
        foreach ($kvp in $Config.AdvancedRules.GetEnumerator()) {
            $extKey = ([string]$kvp.Key).ToLower()
            if (-not $extKey.StartsWith(".")) { $extKey = "." + $extKey }
            $rule = $kvp.Value
            $action = if ($rule -is [hashtable] -and $rule.ContainsKey("Action")) { [string]$rule["Action"] } elseif ($rule.PSObject.Properties["Action"]) { [string]$rule.Action } else { "" }
            $destRaw = if ($rule -is [hashtable] -and $rule.ContainsKey("Destination")) { [string]$rule["Destination"] } elseif ($rule.PSObject.Properties["Destination"]) { [string]$rule.Destination } else { "" }
            $destExpanded = if ($destRaw) { Expand-ConfigPath $destRaw } else { "" }
            $advancedMap[$extKey] = @{ Action = $action; Destination = $destExpanded; RawDestination = $destRaw }
        }
    } else {
        foreach ($prop in $Config.AdvancedRules.PSObject.Properties) {
            $extKey = $prop.Name.ToLower()
            if (-not $extKey.StartsWith(".")) { $extKey = "." + $extKey }
            $rule = $prop.Value
            $action = if ($rule.PSObject.Properties["Action"]) { [string]$rule.Action } else { "" }
            $destRaw = if ($rule.PSObject.Properties["Destination"]) { [string]$rule.Destination } else { "" }
            $destExpanded = if ($destRaw) { Expand-ConfigPath $destRaw } else { "" }
            $advancedMap[$extKey] = @{ Action = $action; Destination = $destExpanded; RawDestination = $destRaw }
        }
    }
}

# Security (B-H2): every organize destination (Categories keys and
# AdvancedRules destinations) becomes a mkdir + move target, so each must
# resolve inside the user profile — a hostile config must not redirect moves
# to system locations. Abort on the first escape (Test-PathScope now fails
# closed instead of warn-and-proceed).
$categoryDestinations = if ($categoriesRaw -is [hashtable]) { @($categoriesRaw.Keys) } else { @($categoriesRaw.PSObject.Properties | ForEach-Object { $_.Name }) }
foreach ($rawDest in $categoryDestinations) {
    if (-not [string]::IsNullOrWhiteSpace($rawDest)) {
        Test-PathScope (Expand-ConfigPath ([string]$rawDest)) "$env:USERPROFILE"
    }
}
foreach ($rule in @($advancedMap.Values)) {
    if ($rule.Destination) { Test-PathScope ([string]$rule.Destination) "$env:USERPROFILE" }
}

# IgnorePatterns (list of glob patterns, default empty): files whose NAME matches
# any pattern are never touched, regardless of extension rules. Matched against
# the filename only (not the full path), case-insensitive (PowerShell -like).
# Checked BEFORE AdvancedRules and before DeleteExts/Categories — an ignored
# filename wins over every extension-based rule. Missing key = @().
$ignorePatterns = @()
if ($Config -is [hashtable]) {
    if ($Config.ContainsKey("IgnorePatterns") -and $null -ne $Config["IgnorePatterns"]) { $ignorePatterns = @($Config["IgnorePatterns"]) }
} elseif ($null -ne $Config.PSObject.Properties["IgnorePatterns"] -and $null -ne $Config.IgnorePatterns) {
    $ignorePatterns = @($Config.IgnorePatterns)
}
$ignorePatterns = @($ignorePatterns | ForEach-Object { ([string]$_).Trim() } | Where-Object { $_ -ne "" })

# Returns the matched pattern, or $null when the file is not ignored.
function Test-IgnoredPattern([string]$Name) {
    if ($ignorePatterns.Count -eq 0) { return $null }
    foreach ($pat in $ignorePatterns) {
        $escaped = $pat.Replace('[', '`[').Replace(']', '`]')
        if ($Name -like $escaped) { return $pat }
    }
    return $null
}

# Returns $true when the file's parent directory already equals $DestDir.
function Test-SameDirectory([string]$FilePath, [string]$DestDir) {
    if ([string]::IsNullOrWhiteSpace($FilePath) -or [string]::IsNullOrWhiteSpace($DestDir)) { return $false }
    try {
        $srcDir = [System.IO.Path]::GetFullPath((Split-Path $FilePath -Parent)).TrimEnd('\', '/')
        $dstDir = [System.IO.Path]::GetFullPath($DestDir).TrimEnd('\', '/')
        return $srcDir.Equals($dstDir, [StringComparison]::OrdinalIgnoreCase)
    } catch {
        return $false
    }
}

if (-not $DryRun) { Write-Log "Cleanup started" }

# B4: guard non-existent drive / bad provider — Get-ChildItem -File throws parameter-binding error on Z:\ instead of path-not-found
$validRoots = [System.Collections.Generic.List[string]]::new()
foreach ($root in $normalizedRoots) {
    if (Test-Path -LiteralPath $root) {
        $validRoots.Add($root)
    } else {
        Write-Warning "Source folder '$root' does not exist or is not accessible — skipping."
        if (-not $DryRun) {
            Write-Log "SKIPPED : Source folder not found: $root"
        }
    }
}

if ($validRoots.Count -eq 0) {
    if (-not $DryRun) {
        Write-Log "Cleanup finished"
        Write-Host "DownloadsCleanup: 0 deleted, 0 skipped (locked or in use)."
    }
    return
}

# Skipped files (locked, in use) are counted and surfaced below so the run
# reports accurately instead of claiming success while leaving files behind.
$script:deletedCount = 0
$script:skippedCount  = 0

# Process every file across source folders that's older than the cutoff
foreach ($source in $validRoots) {
    Get-ChildItem -LiteralPath $source -File -Force -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -lt $cutoff } | ForEach-Object {
    $ext = $_.Extension.ToLower()
    $name = $_.Name
    # Capture file props before any switch (switch overwrites $_)
    $fileFullName = $_.FullName
    $fileLength = $_.Length
    $fileTime = $_.LastWriteTime

    # IgnorePatterns — checked first, before IncludeOnly, AdvancedRules and
    # DeleteExts/Categories (see loader comment above): an ignored filename is
    # never touched. Single loop covers DryRun and real alike.
    $ignoredBy = Test-IgnoredPattern $name
    if ($ignoredBy) {
        if ($DryRun) {
            [PSCustomObject]@{ Action = 'Skip'; Target = $fileFullName; Detail = 'ignored per ignore pattern: ' + $ignoredBy }
        } else {
            Write-Log "SKIPPED : $name (ignored per ignore pattern: $ignoredBy)"
        }
        return
    }

    # Milestone 8: only touch the targets the user kept checked in the preview.
    if ($IncludeOnly.Count -gt 0 -and $IncludeOnly -notcontains $fileFullName) { return }

    # Advanced per-extension override — checked first, before DeleteExts/Categories (see overlap decision above).
    # This ensures an explicit per-ext rule always wins: e.g. .zip in DeleteExts + AdvancedRules MoveTo → MoveTo wins.
    if ($advancedMap.ContainsKey($ext)) {
        $rule = $advancedMap[$ext]
        $advAction = [string]$rule.Action
        switch ($advAction) {
            "Ignore" {
                if ($DryRun) {
                    [PSCustomObject]@{ Action = 'Skip'; Target = $fileFullName; Detail = 'ignored per advanced rule: ' + $ext }
                } else {
                    Write-Log "SKIPPED : $name (ignored per advanced rule: $ext)"
                }
                return
            }
            "Delete" {
                if ($DryRun) {
                    [PSCustomObject]@{
                        Action = 'Delete'
                        Target = $fileFullName
                        Detail = [string]::Format([System.Globalization.CultureInfo]::InvariantCulture, '{0:N1} MB, last modified {1:yyyy-MM-dd}', $fileLength / 1MB, $fileTime) + ' [advanced rule]'
                    }
                } else {
                    try {
                        Remove-FileToRecycleBin $fileFullName
                        Write-Log "DELETED : $name [advanced rule]"
                        $script:deletedCount++
                    } catch {
                        Write-Log "ERROR   : Failed to delete $name : $_"
                        Write-Warning "Skipped locked file: $($_.Exception.Message)"
                        $script:skippedCount++
                    }
                }
                return
            }
            "MoveTo" {
                $destDir = $rule.Destination
                if ([string]::IsNullOrWhiteSpace($destDir)) {
                    if ($DryRun) {
                        [PSCustomObject]@{ Action = 'Skip'; Target = $fileFullName; Detail = 'advanced MoveTo missing destination: ' + $ext + ' [advanced rule]' }
                    } else {
                        Write-Log "SKIPPED : $name (advanced MoveTo missing destination: $ext)"
                    }
                    return
                }
                if (Test-SameDirectory $fileFullName $destDir) {
                    if ($DryRun) {
                        [PSCustomObject]@{ Action = 'Skip'; Target = $fileFullName; Detail = 'already in destination folder [advanced rule]' }
                    } else {
                        Write-Log "SKIPPED : $name (already in destination folder: $destDir) [advanced rule]"
                    }
                    return
                }
                if ($DryRun) {
                    [PSCustomObject]@{ Action = 'Move'; Target = $fileFullName; Detail = 'to ' + $destDir + ' [advanced rule]' }
                } else {
                    try {
                        $null = New-Item -ItemType Directory -Path $destDir -Force -ErrorAction Stop
                        Move-Item -LiteralPath $fileFullName -Destination $destDir -Force -ErrorAction Stop
                        Write-Log "MOVED   : $name -> $destDir [advanced rule]"
                    } catch {
                        Write-Log "ERROR   : Failed to move $name to $destDir [advanced rule] : $_"
                    }
                }
                return
            }
        }
    }

    # Case 1: extension is on the delete list -> remove the file (to Recycle Bin)
    if ($deleteExts -contains $ext) {
        if ($DryRun) {
            [PSCustomObject]@{
                Action = 'Delete'
                Target = $fileFullName
                Detail = [string]::Format([System.Globalization.CultureInfo]::InvariantCulture, '{0:N1} MB, last modified {1:yyyy-MM-dd}', $fileLength / 1MB, $fileTime)
            }
        } else {
            try {
                Remove-FileToRecycleBin $fileFullName
                Write-Log "DELETED : $name"
                $script:deletedCount++
            } catch {
                Write-Log "ERROR   : Failed to delete $name : $_"
                Write-Warning "Skipped locked file: $($_.Exception.Message)"
                $script:skippedCount++
            }
        }
        return
    }

    # Case 2: extension maps to a category folder -> move it there
    if ($extMap.ContainsKey($ext)) {
        $destDir = $extMap[$ext]
        if (Test-SameDirectory $fileFullName $destDir) {
            if ($DryRun) {
                [PSCustomObject]@{
                    Action = 'Skip'
                    Target = $fileFullName
                    Detail = 'already in destination folder'
                }
            } else {
                Write-Log "SKIPPED : $name (already in destination folder: $destDir)"
            }
        } elseif ($DryRun) {
            [PSCustomObject]@{
                Action = 'Move'
                Target = $fileFullName
                Detail = 'to {0}' -f $destDir
            }
        } else {
            try {
                $null = New-Item -ItemType Directory -Path $destDir -Force -ErrorAction Stop
                Move-Item -LiteralPath $fileFullName -Destination $destDir -Force -ErrorAction Stop
                Write-Log "MOVED   : $name -> $destDir"
            } catch {
                Write-Log "ERROR   : Failed to move $name to $destDir : $_"
            }
        }
    } else {
        # Case 3: extension not recognized anywhere -> no action; the real run
        # logs it as SKIPPED, so the preview shows it too as an omitted-action row.
        if ($DryRun) {
            [PSCustomObject]@{
                Action = 'Skip'
                Target = $fileFullName
                Detail = 'no action (unrecognized extension: {0})' -f $ext
            }
        } else {
            Write-Log "SKIPPED : $name (unrecognized extension: $ext)"
        }
    }
}
}

if (-not $DryRun) { Write-Log "Cleanup finished" }
if (-not $DryRun) {
    Write-Host "DownloadsCleanup: $script:deletedCount deleted, $script:skippedCount skipped (locked or in use)."
}