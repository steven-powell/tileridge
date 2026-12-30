<#
.SYNOPSIS
    Pack and publish every TileRidge package for the current version in one go.

.DESCRIPTION
    nuget.org takes a whole release in a single `dotnet nuget push`, so there is no reason to
    upload packages one at a time through the web page. This script does the three things that
    doing it by hand gets wrong:

      * It packs into a *fresh, empty* folder, so only the current version can be pushed.
        `artifacts/nuget` accumulates every version ever packed, and a wildcard over it would
        publish all of them. A version on nuget.org can be unlisted but never deleted.
      * It refuses to publish a tree that does not match what is committed and pushed, so the
        tag, the commit and the package contents cannot disagree.
      * It never takes the API key as an argument. `dotnet nuget push` reads NUGET_API_KEY from
        the environment on its own, so the key never reaches a command line, a log, or this file.

    It does nothing irreversible unless -Push is given. Without it the script packs, lists what
    it would publish, and stops.

.PARAMETER Push
    Actually publish to nuget.org. Without this the script is a dry run.

.PARAMETER Source
    Where to publish. Defaults to nuget.org. Point it at a folder to rehearse.

.PARAMETER IncludeRender
    Also publish TileRidge.Render and the eight packages it resolves to at install time (`any`
    plus one per runtime). Those package IDs have never been published, and publishing one
    claims the ID on nuget.org permanently.

.PARAMETER SkipPack
    Push what is already staged instead of packing again. For retrying a failed push.

.PARAMETER AllowDirty
    Publish even though the working tree, the branch or the tag does not agree with the commit.
    For emergencies; it is the check that keeps a published package traceable to a commit.

.EXAMPLE
    .\tools\scripts\publish-nuget.ps1
    Packs and lists what a release would contain. Publishes nothing.

.EXAMPLE
    $env:NUGET_API_KEY = (Read-Host -AsSecureString | ConvertFrom-SecureString -AsPlainText)
    .\tools\scripts\publish-nuget.ps1 -Push
    Publishes the six libraries for the current version.
#>
[CmdletBinding()]
param(
    [switch] $Push,
    [string] $Source = 'https://api.nuget.org/v3/index.json',
    [switch] $IncludeRender,
    [switch] $SkipPack,
    [switch] $AllowDirty
)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
# Push-Location rather than Set-Location, so a run does not leave the caller's shell elsewhere.
Push-Location $repo
try {

# The version lives once, in the root Directory.Build.props. Read it rather than taking it as an
# argument, so the packages and the tag cannot be told different things.
$propsPath = Join-Path $repo 'Directory.Build.props'
$version = ([xml](Get-Content $propsPath)).Project.PropertyGroup.Version |
    Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "No <Version> found in $propsPath" }

Write-Host "TileRidge $version" -ForegroundColor Cyan
Write-Host "  repo    $repo"
Write-Host "  source  $Source"

# --- the release has to be traceable to a commit -----------------------------------------------
$problems = @()
if (git status --porcelain) { $problems += 'the working tree has uncommitted changes' }
$ahead = (git rev-list --count '@{upstream}..HEAD' 2>$null)
if ($LASTEXITCODE -eq 0 -and [int]$ahead -gt 0) { $problems += "$ahead commit(s) are not pushed" }
$tag = "v$version"
if (-not (git tag --list $tag)) { $problems += "there is no $tag tag on this commit" }
elseif ((git rev-list -n 1 $tag) -ne (git rev-parse HEAD)) { $problems += "$tag points at another commit" }

if ($problems) {
    Write-Host ''
    foreach ($p in $problems) { Write-Host "  ! $p" -ForegroundColor Yellow }
    if (-not $AllowDirty) {
        Write-Host ''
        Write-Host "  Fix those, or pass -AllowDirty. To tag this commit:" -ForegroundColor Yellow
        Write-Host "    git tag $tag && git push origin $tag"
        exit 1
    }
    Write-Host "  -AllowDirty given; continuing anyway." -ForegroundColor Yellow
}

# --- pack into a folder that holds this version and nothing else --------------------------------
$stage = Join-Path $repo "artifacts\publish\$version"
if (-not $SkipPack) {
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Path $stage | Out-Null
    Write-Host ''
    Write-Host '  packing...' -ForegroundColor Cyan
    dotnet pack TileRidge.sln -c Release -o $stage --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw 'pack failed' }
}
if (-not (Test-Path $stage)) { throw "Nothing staged at $stage. Run without -SkipPack." }

# A stray version in the staging folder would be published silently, so check rather than trust.
$strays = Get-ChildItem $stage -Filter *.nupkg | Where-Object { $_.Name -notmatch "\.$([regex]::Escape($version))\.nupkg$" }
if ($strays) {
    Write-Host ''
    Write-Host "  ! $stage holds packages of another version:" -ForegroundColor Red
    foreach ($f in $strays) { Write-Host "      $($f.Name)" -ForegroundColor Red }
    Write-Host '  Re-run without -SkipPack to stage this version cleanly.' -ForegroundColor Red
    exit 1
}

# Symbol packages are not listed: `dotnet nuget push` sends the sibling .snupkg automatically
# unless --no-symbols is given, so naming them here would push each one twice.
$packages = Get-ChildItem $stage -Filter *.nupkg | Sort-Object Name
if (-not $IncludeRender) {
    $packages = $packages | Where-Object { $_.Name -notlike 'TileRidge.Render*' }
}
if (-not $packages) { throw 'No packages matched.' }

Write-Host ''
Write-Host "  $($packages.Count) package(s) to publish:" -ForegroundColor Cyan
foreach ($p in $packages) {
    $sym = if (Test-Path ([IO.Path]::ChangeExtension($p.FullName, '.snupkg'))) { ' + symbols' } else { '' }
    '    {0,10:N0} KB  {1}{2}' -f ($p.Length / 1KB), $p.Name, $sym | Write-Host
}
$held = Get-ChildItem $stage -Filter 'TileRidge.Render*.nupkg'
if (-not $IncludeRender -and $held) {
    Write-Host ''
    Write-Host "  $($held.Count) Render package(s) held back. Pass -IncludeRender to publish them;" -ForegroundColor Yellow
    Write-Host '  the first publish claims those IDs on nuget.org for good.' -ForegroundColor Yellow
}

if (-not $Push) {
    Write-Host ''
    Write-Host '  Dry run. Pass -Push to publish.' -ForegroundColor Green
    exit 0
}

if ($Source -like 'http*' -and -not $env:NUGET_API_KEY) {
    Write-Host ''
    Write-Host '  ! NUGET_API_KEY is not set in this shell.' -ForegroundColor Red
    Write-Host '  Create a key at https://www.nuget.org/account/apikeys with Push scope over' -ForegroundColor Red
    Write-Host '  the TileRidge.* glob, then set it here. Do not pass it as an argument, and do' -ForegroundColor Red
    Write-Host '  not put it in a NuGet.config: this repository is public.' -ForegroundColor Red
    Write-Host ''
    Write-Host '    $env:NUGET_API_KEY = Read-Host ''key'' -MaskInput'
    exit 1
}

Write-Host ''
Write-Host '  publishing...' -ForegroundColor Cyan
# --skip-duplicate so that a retry after a partial failure finishes the release instead of
# stopping at the first package that already landed.
dotnet nuget push $packages.FullName --source $Source --skip-duplicate
if ($LASTEXITCODE -ne 0) { throw 'push failed; re-run with -SkipPack to retry' }

Write-Host ''
Write-Host "  published TileRidge $version" -ForegroundColor Green
Write-Host '  nuget.org indexes new packages a few minutes after upload.'

} finally { Pop-Location }
