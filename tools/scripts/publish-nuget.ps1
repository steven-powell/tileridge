<#
.SYNOPSIS
    Pack and publish every TileRidge package for the current version in one `dotnet nuget push`.

.DESCRIPTION
    nuget.org takes a whole release in a single push, and sends each .snupkg alongside its own
    .nupkg, so there is no need to upload packages one at a time through the web page. What this
    script adds over the bare command is the checks for the things that cannot be undone:

      * A version on nuget.org can be unlisted but never deleted, and never replaced. So the
        script asks nuget.org which packages already exist at this version, and will not push a
        version that is already live - that is the way to publish bits that differ from what
        people have already restored.
      * `artifacts/nuget` accumulates every version ever packed, and a wildcard over it would
        publish all of them. The script packs into `artifacts/publish/<version>`, which holds one
        version by construction, and refuses to push if anything else is in there.
      * A published package should be traceable to a commit, so a release off a tree that is not
        committed, pushed and tagged needs -AllowDirty. The commit is recorded beside the
        packages at pack time, so -SkipPack can tell whether the staged files are still current.
      * The API key is read from NUGET_API_KEY. It is never an argument, so it cannot reach a
        command line or a log, and never a NuGet.config, because this repository is public.

    Nothing irreversible happens unless -Push is given. Without it the script packs, says what it
    would publish and what is already published, and stops.

.PARAMETER Push
    Actually publish. Without this the script is a dry run.

.PARAMETER Source
    Where to publish. Defaults to nuget.org. Point it at a folder to rehearse.

.PARAMETER IncludeRender
    Also publish TileRidge.Render and the eight packages it resolves to at install time (`any`
    plus one per runtime). They carry native Skia and FFmpeg-facing binaries, so they are about
    160 MB a release against about 1 MB for the six libraries; most releases do not need them.

.PARAMETER SkipPack
    Push what is already staged instead of packing again, for retrying a failed push.

.PARAMETER AllowDirty
    Publish although the tree, branch or tag does not agree with the commit. For emergencies.

.PARAMETER Force
    Push even though nuget.org already has some of these packages at this version. The ones that
    already exist are skipped by the server either way; this only silences the refusal.

.EXAMPLE
    .\tools\scripts\publish-nuget.ps1
    Packs and lists what a release would contain. Publishes nothing.

.EXAMPLE
    $env:NUGET_API_KEY = Read-Host 'key' -MaskInput
    .\tools\scripts\publish-nuget.ps1 -Push
    Publishes the six libraries for the current version.
#>
[CmdletBinding()]
param(
    [switch] $Push,
    [string] $Source = 'https://api.nuget.org/v3/index.json',
    [switch] $IncludeRender,
    [switch] $SkipPack,
    [switch] $AllowDirty,
    [switch] $Force
)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
# Push-Location rather than Set-Location, so a run does not leave the caller's shell elsewhere.
Push-Location $repo
try {

# The version lives once, in the root Directory.Build.props. Read it rather than taking it as an
# argument, so the packages, the tag and the message cannot be told different things.
$propsPath = Join-Path $repo 'Directory.Build.props'
$version = ([xml](Get-Content $propsPath)).Project.PropertyGroup.Version |
    Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "No <Version> found in $propsPath" }

$tag = "v$version"
Write-Host "TileRidge $version" -ForegroundColor Cyan
Write-Host "  repo    $repo"
Write-Host "  source  $Source"

# --- the release has to be traceable to a commit -----------------------------------------------
$problems = @()
if (git status --porcelain) { $problems += 'the working tree has uncommitted changes' }
$ahead = (git rev-list --count '@{upstream}..HEAD' 2>$null)
if ($LASTEXITCODE -eq 0 -and [int]$ahead -gt 0) { $problems += "$ahead commit(s) are not pushed" }
if (-not (git tag --list $tag)) { $problems += "there is no $tag tag on this commit" }
elseif ((git rev-list -n 1 $tag) -ne (git rev-parse HEAD)) { $problems += "$tag points at another commit" }

if ($problems) {
    Write-Host ''
    foreach ($p in $problems) { Write-Host "  ! $p" -ForegroundColor Yellow }
    if (-not $AllowDirty) {
        Write-Host ''
        Write-Host '  Commit and push, then tag the commit you mean to publish:' -ForegroundColor Yellow
        Write-Host "    git tag $tag ; git push origin $tag"
        Write-Host '  Or pass -AllowDirty. Note that nuget.org keeps whatever is published for' -ForegroundColor Yellow
        Write-Host "  good, so $tag should mean exactly the bits that go out." -ForegroundColor Yellow
        exit 1
    }
    Write-Host '  -AllowDirty given; continuing anyway.' -ForegroundColor Yellow
}

# --- pack into a folder that holds this version and nothing else --------------------------------
$stage = Join-Path $repo "artifacts\publish\$version"
$stamp = Join-Path $stage 'packed-from.txt'
$head = (git rev-parse HEAD)
if (-not $SkipPack) {
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Path $stage | Out-Null
    Write-Host ''
    Write-Host '  packing...' -ForegroundColor Cyan
    dotnet pack TileRidge.sln -c Release -o $stage --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw 'pack failed' }
    "$head" | Set-Content $stamp
}
if (-not (Test-Path $stage)) {
    Write-Host ''
    Write-Host "  ! nothing staged at $stage" -ForegroundColor Red
    Write-Host '  Run without -SkipPack.' -ForegroundColor Red
    exit 1
}

# A stray version in the staging folder would be published silently, so check rather than trust.
$strays = Get-ChildItem $stage -Filter *.nupkg |
    Where-Object { $_.Name -notmatch "\.$([regex]::Escape($version))\.nupkg$" }
if ($strays) {
    Write-Host ''
    Write-Host "  ! $stage holds packages of another version:" -ForegroundColor Red
    foreach ($f in $strays) { Write-Host "      $($f.Name)" -ForegroundColor Red }
    Write-Host '  Re-run without -SkipPack to stage this version cleanly.' -ForegroundColor Red
    exit 1
}

# -SkipPack is for retrying a push, not for shipping yesterday's build from today's tree.
$packedFrom = if (Test-Path $stamp) { (Get-Content $stamp -Raw).Trim() } else { $null }
if ($SkipPack -and $packedFrom -ne $head) {
    $from = if ($packedFrom) { $packedFrom.Substring(0, 7) } else { 'an unrecorded commit' }
    Write-Host ''
    Write-Host "  ! staged packages were built from $from, HEAD is $($head.Substring(0,7))" -ForegroundColor Yellow
    if (-not $AllowDirty) {
        Write-Host '  Re-run without -SkipPack, or pass -AllowDirty to publish them anyway.' -ForegroundColor Yellow
        exit 1
    }
}

# Symbol packages are not listed. `dotnet nuget push` sends the sibling .snupkg to the symbol
# server on its own unless --no-symbols is given, which is why that flag exists at all; naming
# them here as well would mean a second upload for each. That comes from the flag's own
# documentation - a folder source has no symbol server, so it cannot be rehearsed locally.
$packages = Get-ChildItem $stage -Filter *.nupkg | Sort-Object Name
if (-not $IncludeRender) {
    $packages = $packages | Where-Object { $_.Name -notlike 'TileRidge.Render*' }
}
if (-not $packages) {
    Write-Host ''
    Write-Host '  ! no packages matched.' -ForegroundColor Red
    exit 1
}

# --- what is already on nuget.org at this version -----------------------------------------------
# The flat container answers 404 for a version that does not exist, which is the cheapest honest
# way to ask. Without this, --skip-duplicate quietly skips everything and the run still looks
# like a release: the first sign of trouble is a consumer restoring bits nobody published.
function Test-Published([string] $id, [string] $ver) {
    if ($Source -notlike '*nuget.org*') { return $false }
    $url = "https://api.nuget.org/v3-flatcontainer/$($id.ToLowerInvariant())/$ver/$($id.ToLowerInvariant()).$ver.nupkg"
    try {
        $r = Invoke-WebRequest -Uri $url -Method Head -SkipHttpErrorCheck -TimeoutSec 20
        return $r.StatusCode -eq 200
    } catch { return $false }   # a network failure must not read as "already published"
}

Write-Host ''
Write-Host "  $($packages.Count) package(s) for $version :" -ForegroundColor Cyan
$already = @()
foreach ($p in $packages) {
    $id = $p.Name -replace "\.$([regex]::Escape($version))\.nupkg$", ''
    $live = Test-Published $id $version
    if ($live) { $already += $p.Name }
    $sym = if (Test-Path ([IO.Path]::ChangeExtension($p.FullName, '.snupkg'))) { ' + symbols' } else { '' }
    $note = if ($live) { '  <- already on nuget.org' } else { '' }
    $line = '    {0,10:N0} KB  {1}{2}{3}' -f ($p.Length / 1KB), $p.Name, $sym, $note
    if ($live) { Write-Host $line -ForegroundColor DarkGray } else { Write-Host $line }
}

$held = Get-ChildItem $stage -Filter 'TileRidge.Render*.nupkg'
if (-not $IncludeRender -and $held) {
    Write-Host ''
    Write-Host "  $($held.Count) Render package(s) held back (about 160 MB). Pass -IncludeRender to publish them." -ForegroundColor Yellow
}

if ($already.Count -eq $packages.Count) {
    Write-Host ''
    Write-Host "  ! every one of these is already published at $version." -ForegroundColor Red
    Write-Host '  nuget.org never replaces a version, so a push would upload nothing. Raise' -ForegroundColor Red
    Write-Host "  <Version> in Directory.Build.props and release that instead." -ForegroundColor Red
    if (-not $Force) { exit 1 }
    Write-Host '  -Force given; continuing, though the server will skip them.' -ForegroundColor Red
} elseif ($already) {
    Write-Host ''
    Write-Host "  ! $($already.Count) of $($packages.Count) are already published at $version and will be skipped." -ForegroundColor Yellow
    Write-Host '  A part-published version means consumers see different packages at the same' -ForegroundColor Yellow
    Write-Host '  version number. Raising <Version> is usually the right answer.' -ForegroundColor Yellow
    if (-not $Force) { Write-Host '  Pass -Force to push the rest anyway.' -ForegroundColor Yellow; exit 1 }
}

if (-not $Push) {
    Write-Host ''
    Write-Host '  Dry run. Pass -Push to publish.' -ForegroundColor Green
    exit 0
}

if ($Source -like 'http*' -and -not $env:NUGET_API_KEY) {
    Write-Host ''
    Write-Host '  ! NUGET_API_KEY is not set in this shell.' -ForegroundColor Red
    Write-Host '  Create a key at https://www.nuget.org/account/apikeys with Push scope over the' -ForegroundColor Red
    Write-Host '  TileRidge.* glob, then set it here. Do not pass it as an argument, and do not' -ForegroundColor Red
    Write-Host '  put it in a NuGet.config: this repository is public.' -ForegroundColor Red
    Write-Host ''
    Write-Host "    `$env:NUGET_API_KEY = Read-Host 'key' -MaskInput"
    exit 1
}

$toPush = $packages | Where-Object { $already -notcontains $_.Name }
Write-Host ''
Write-Host "  publishing $($toPush.Count) package(s)..." -ForegroundColor Cyan
# --skip-duplicate so a retry after a partial failure finishes the release instead of stopping at
# the first package that already landed.
dotnet nuget push $toPush.FullName --source $Source --skip-duplicate
if ($LASTEXITCODE -ne 0) {
    Write-Host ''
    Write-Host '  ! push failed. Re-run with -SkipPack to retry; what already landed is skipped.' -ForegroundColor Red
    exit 1
}

Write-Host ''
Write-Host "  pushed $($toPush.Count) package(s) of TileRidge $version" -ForegroundColor Green
if ($Source -like '*nuget.org*') {
    Write-Host '  nuget.org indexes new packages a few minutes after upload; until then they do'
    Write-Host '  not appear in search or restore. Check the listing before telling anyone.'
}

} finally { Pop-Location }
