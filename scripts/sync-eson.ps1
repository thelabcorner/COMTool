param(
    [switch]$Check,
    [string]$Source = ""
)
$ErrorActionPreference = "Stop"
function Get-Sha256Hex([string]$Path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash([IO.File]::ReadAllBytes($Path)))).Replace("-", "").ToLowerInvariant() }
    finally { $sha.Dispose() }
}
$projectRoot = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $projectRoot "src\ComTool.Hosts.Illustrator\Assets"
$destination = Join-Path $assets "eson-runtime.js"
$pin = Get-Content -Raw (Join-Path $assets "eson-runtime.provenance.json") | ConvertFrom-Json
$runtimeSource = Join-Path $projectRoot "src\ComTool.Hosts.Illustrator\IllustratorEsonRuntime.cs"
$sourceText = [IO.File]::ReadAllText($runtimeSource)
$pinRegex = [regex]::new('(ExpectedSha256\s*=\s*\r?\n\s*")[0-9a-f]{64}(")')
if (-not $pinRegex.IsMatch($sourceText)) { throw "Could not locate ExpectedSha256." }
if ($pin.sha256 -notmatch '^[0-9a-f]{64}$') { throw "Invalid ESON provenance digest." }
function Assert-PinnedAsset([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Missing ESON asset: $Path" }
    if ((Get-Item -LiteralPath $Path).Length -ne $pin.bytes -or (Get-Sha256Hex $Path) -ne $pin.sha256) {
        throw "ESON asset does not match pinned release $($pin.tag): $Path"
    }
}
if ($Check) {
    Assert-PinnedAsset $destination
    if ($Source) { Assert-PinnedAsset $Source }
    if (-not $sourceText.Contains('"' + $pin.sha256 + '"')) { throw "ExpectedSha256 drift from pinned release." }
} else {
    if (-not $Source) { $Source = Join-Path (Split-Path -Parent $projectRoot) "eson\dist\vendor-eson-runtime.js" }
    Assert-PinnedAsset $Source
    Copy-Item -LiteralPath $Source -Destination $destination -Force
    $updated = $pinRegex.Replace($sourceText, [System.Text.RegularExpressions.MatchEvaluator]{param($m) $m.Groups[1].Value + $pin.sha256 + $m.Groups[2].Value}, 1)
    [IO.File]::WriteAllText($runtimeSource, $updated, [Text.UTF8Encoding]::new($false))
}
[pscustomobject]@{ok=$true;tag=$pin.tag;embedded=$destination;sha256=$pin.sha256} | ConvertTo-Json -Compress
