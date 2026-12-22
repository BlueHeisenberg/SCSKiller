<#
.SYNOPSIS
Fails when a versioned build's native files could still be switched by a test hook, which only 0.0.0-internal builds
compile in (SCSK_TEST_HOOKS, proxy/CMakeLists.txt). Every .dll and .exe under native\ is scanned, and three must be there:
native\d3d12.dll, native\scskiller_warm.exe and native\segheap\scskiller_warm.exe. Each upper-case SCSKILLER_ name in them
(UTF-16 at either byte parity, or ASCII) must be one a release reads (build/test-hooks.txt). A SCSKILLER_TEST_ name or a known hook
in any case, or an upper-case name not on the list fails: a new release switch is added to test-hooks.txt, a new hook stays
inside SCSK_TEST_HOOKS. A 0.0.0-internal -Version's native files may keep them, and the ones test-hooks.txt lists as
windows must, where present (publish.ps1's layout check requires each).
-Managed also reads every .dll and .exe of the output, native\ included. In a release none may hold a SCSKILLER_TEST_ name, a
listed hook, SCSKILLER_FAKE_FRAMES, SCSKILLER_NATIVE_DIR or SCSKILLER_API (any case, ASCII or UTF-16 at either parity), and
every upper-case SCSKILLER_ name (a prefix ending in _ aside) must be on test-hooks.txt's release or app list. A SCSKILLER_TEST_ name on its allow list
passes. SCSKiller.Core.dll and cli\SCSKiller.Core.dll must be there, and a 0.0.0-internal version's must hold one of the
list's managed names in UTF-16LE. Each native file, both Core.dll copies and any other file with a flagged name read HOOKS or
NO-HOOKS, a native file with no SCSKILLER_ name at all NO-CODE (no hook code, left out of the verdict), then a verdict.
  powershell -NoProfile -ExecutionPolicy Bypass -File <path to this script> -Dir <folder> -Version <version> [-Managed]
#>
param([Parameter(Mandatory = $true)][string]$Dir, [Parameter(Mandatory = $true)][string]$Version, [switch]$Managed)
$ErrorActionPreference = "Stop"
# the same version family as proxy/CMakeLists.txt's SCSK_TEST_HOOKS
$internal = $Version -cmatch '^0[.]0[.]0-internal([.][0-9]+)?$'
$list = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot "test-hooks.txt") | Where-Object { $_ -cmatch '^(release|hook|managed) SCSKILLER_[A-Z0-9_]+$' })
$release = @($list | Where-Object { $_.StartsWith("release ") } | ForEach-Object { $_.Substring(8) })
$hooks = @($list | Where-Object { $_.StartsWith("hook ") } | ForEach-Object { $_.Substring(5) })
$managedNames = @($list | Where-Object { $_.StartsWith("managed ") } | ForEach-Object { $_.Substring(8) })
$carriers = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot "test-hooks.txt") | Where-Object { $_ -cmatch '^windows native\\\S+$' } | ForEach-Object { $_.Substring(8) })
if (-not $release -or -not $hooks -or -not $managedNames -or -not $carriers) { throw "check-test-hooks: test-hooks.txt has no release, hook, managed or windows names" }
# allow: a SCSKILLER_TEST_ name a release may keep. app: an upper-case name the app or CLI reads in a release. Each with its
# reason after '#'.
# test-hook builds only, never on a list: the design data's frames, the native folder override, the API host override
$managedOnly = "SCSKILLER_FAKE_FRAMES", "SCSKILLER_NATIVE_DIR", "SCSKILLER_API"
$lines = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot "test-hooks.txt"))
foreach ($l in $lines) {
    if ($l -cmatch '^\S+ (SCSKILLER_[A-Z0-9_]+)' -and $managedOnly -contains $Matches[1]) { throw "check-test-hooks: '$l': $($Matches[1]) is test-hook only" }
}
$allowed = @(foreach ($l in @($lines | Where-Object { $_ -cmatch '^allow\s' })) {
        if ($l -cnotmatch '^allow (SCSKILLER_TEST_[A-Z0-9_]+)\s+#\s*\S') { throw "check-test-hooks: '$l': an allow line names one SCSKILLER_TEST_ name and its reason after #" }
        $Matches[1] })
$app = @(foreach ($l in @($lines | Where-Object { $_ -cmatch '^app\s' })) {
        if ($l -cnotmatch '^app (SCSKILLER_[A-Z0-9_]+)\s+#\s*\S' -or $Matches[1].StartsWith("SCSKILLER_TEST_")) { throw "check-test-hooks: '$l': an app line names one SCSKILLER_ name that isn't a test hook, and its reason after #" }
        $Matches[1] })
# Windows reads environment names in any case, so test-hook names match in any case. Exports and file names are mixed or
# lower case (SCSKiller_WarmHost, scskiller_carry), so only an all-upper-case name has to be on the release list. A name
# the binary builds at run time can't be seen here: SCSK_TEST_HOOKS, off in every versioned build, keeps hooks out, this
# is its backstop.
$bad = @()
$kinds = @{}
$noCode = 0
function Report([string]$path, [bool]$hooked) {
    $kind = if ($hooked) { "HOOKS" } else { "NO-HOOKS" }
    $script:kinds[$kind] = $true
    Write-Host ("  {0,-8} {1}" -f $kind, $path)
}
foreach ($rel in "native\d3d12.dll", "native\scskiller_warm.exe", "native\segheap\scskiller_warm.exe") {
    if (-not (Test-Path -LiteralPath (Join-Path $Dir $rel) -PathType Leaf)) { $bad += "$(Join-Path $Dir $rel): missing" }
}
$files = @(if (Test-Path -LiteralPath (Join-Path $Dir "native") -PathType Container) {
        Get-ChildItem -LiteralPath (Join-Path $Dir "native") -Recurse -File | Where-Object { $_.Extension -in ".dll", ".exe" } | Sort-Object FullName })
$full = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Dir)).TrimEnd('\') + '\'
foreach ($f in $files) {
    $path = $f.FullName
    $b = [IO.File]::ReadAllBytes($path)
    $names = New-Object 'System.Collections.Generic.SortedSet[string]' ([StringComparer]::Ordinal)
    foreach ($text in [Text.Encoding]::Unicode.GetString($b), [Text.Encoding]::Unicode.GetString($b, 1, $b.Length - 1), [Text.Encoding]::GetEncoding(28591).GetString($b)) {
        # letter classes, not (?i): case-insensitive matching follows the culture, and tr-TR doesn't pair I with i
        foreach ($m in [regex]::Matches($text, '[Ss][Cc][Ss][Kk][Ii][Ll][Ll][Ee][Rr]_[A-Za-z0-9_]+')) { [void]$names.Add($m.Value) }
    }
    $hooked = $false
    foreach ($n in $names) {
        $u = $n.ToUpperInvariant()
        if ($allowed -contains $u) { continue }
        if ($u.StartsWith("SCSKILLER_TEST_", [StringComparison]::Ordinal) -or $hooks -contains $u) {
            $hooked = $true
            if (-not $internal) { $bad += "${path}: $n (a test hook)" }
        }
        elseif ($n -ceq $u -and $release -notcontains $u -and -not $internal) { $bad += "${path}: $n (not a known release switch: add it to build/test-hooks.txt if it is one)" }
    }
    if ($internal -and -not $hooked -and $carriers -contains $path.Substring($full.Length)) { $bad += "${path}: lacks the test hooks (built without SCSK_TEST_HOOKS)" }
    if ($names.Count -eq 0) { $noCode++; Write-Host ("  {0,-8} {1}" -f "NO-CODE", $path) } else { Report $path $hooked }
}
$managedCount = 0
if ($Managed) {
    $latin1 = [Text.Encoding]::GetEncoding(28591)
    # Latin-1 maps each byte to one char, so an ordinal search finds ASCII and UTF-16LE (as A\0B\0) at any offset, culture-free
    $u16 = $latin1.GetString([Text.Encoding]::Unicode.GetBytes("SCSKILLER_"))
    # the flagged names: test hooks in any case, and upper-case names on neither the release nor the app list
    function HookNames([string]$text) {
        $found = New-Object 'System.Collections.Generic.SortedSet[string]' ([StringComparer]::Ordinal)
        foreach ($needle in "SCSKILLER_", $u16) {
            $step = $needle.Length / 10
            for ($i = $text.IndexOf($needle, [StringComparison]::OrdinalIgnoreCase); $i -ge 0; $i = $text.IndexOf($needle, $i + 1, [StringComparison]::OrdinalIgnoreCase)) {
                $sb = New-Object Text.StringBuilder
                $upper = $true
                for ($j = $i; $j + $step - 1 -lt $text.Length; $j += $step) {
                    $c = [int]$text[$j]
                    if (-not (($c -ge 65 -and $c -le 90) -or ($c -ge 97 -and $c -le 122) -or ($c -ge 48 -and $c -le 57) -or $c -eq 95) -or ($step -eq 2 -and [int]$text[$j + 1] -ne 0)) { break }
                    if ($c -ge 97) { $upper = $false; $c -= 32 }
                    [void]$sb.Append([char]$c)
                }
                $n = $sb.ToString()
                if ($n.Length -le 10 -or $allowed -contains $n) { continue }
                if ($n.StartsWith("SCSKILLER_TEST_", [StringComparison]::Ordinal) -or $hooks -contains $n -or $managedOnly -contains $n) { [void]$found.Add($n) }
                elseif ($upper -and -not $n.EndsWith("_") -and $release -notcontains $n -and $app -notcontains $n) { [void]$found.Add("$n (not on the release or app list)") }
            }
        }
        return , $found
    }
    $cores = "SCSKiller.Core.dll", "cli\SCSKiller.Core.dll"
    foreach ($rel in $cores) { if (-not (Test-Path -LiteralPath (Join-Path $Dir $rel) -PathType Leaf)) { $bad += "$(Join-Path $Dir $rel): missing" } }
    $nativeDir = $full + "native\"
    foreach ($f in @(Get-ChildItem -LiteralPath $Dir -Recurse -File | Where-Object { $_.Extension -in ".dll", ".exe" } | Sort-Object FullName)) {
        $managedCount++
        $path = $f.FullName
        $rel = $path.Substring($full.Length)
        $text = $latin1.GetString([IO.File]::ReadAllBytes($path))
        $found = HookNames $text
        if (-not $internal) { foreach ($n in $found) { $bad += "${path}: " + $(if ($n.EndsWith(")")) { $n } else { "$n (a test hook)" }) } }
        $isCore = $cores -contains $rel
        if ($isCore -and $internal -and @($managedNames | Where-Object { $text.IndexOf($latin1.GetString([Text.Encoding]::Unicode.GetBytes($_)), [StringComparison]::Ordinal) -ge 0 }).Count -eq 0) {
            $bad += "${path}: lacks the managed test hooks"
        }
        $hits = @($found | Where-Object { -not $_.EndsWith(")") }).Count
        if (-not $path.StartsWith($nativeDir, [StringComparison]::OrdinalIgnoreCase) -and ($isCore -or $hits)) { Report $path ($hits -gt 0) }
    }
}
if ($bad.Count -gt 0) { throw "check-test-hooks: version $Version keeps test hooks, lacks them or has unknown switches:`n$($bad -join "`n")" }
$verdict = if ($kinds.Count -gt 1) { "MIXED" } elseif ($kinds["HOOKS"]) { "ALL HOOKS" } else { "ALL NO-HOOKS" }
Write-Host "check-test-hooks: $($files.Count) native files$(if ($noCode) { " ($noCode without hook code)" })$(if ($Managed) { ", $managedCount .dll and .exe files in all" }) of $Version, verdict $verdict"
