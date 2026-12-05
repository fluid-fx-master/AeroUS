[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# Support Windows PowerShell 5.1, whose default TLS selection can be too old for GitHub.
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$coreDirectory = Join-Path $repositoryRoot 'core'
$rulesDirectory = Join-Path $repositoryRoot 'rules'
$licensesDirectory = Join-Path $repositoryRoot 'licenses'
New-Item -ItemType Directory -Force -Path $coreDirectory, $rulesDirectory, $licensesDirectory | Out-Null

$temporaryRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('AeroUS-fetch-deps-' + [guid]::NewGuid().ToString('N'))
$downloadDirectory = Join-Path $temporaryRoot 'downloads'
$extractDirectory = Join-Path $temporaryRoot 'extract'
New-Item -ItemType Directory -Force -Path $downloadDirectory, $extractDirectory | Out-Null

$apiHeaders = @{
    Accept = 'application/vnd.github+json'
    'User-Agent' = 'AeroUS-fetch-deps'
    'X-GitHub-Api-Version' = '2022-11-28'
}
$downloadHeaders = @{
    'User-Agent' = 'AeroUS-fetch-deps'
}

function Test-TransientHttpFailure {
    param([Parameter(Mandatory = $true)]$ErrorRecord)

    $statusCode = 0
    try {
        $statusCode = [int]$ErrorRecord.Exception.Response.StatusCode
    }
    catch {
        # Network/DNS failures can have no HTTP response and are retryable.
        return $true
    }

    return ($statusCode -in @(408, 429, 500, 502, 503, 504))
}

function Invoke-GitHubApiWithRetry {
    param([Parameter(Mandatory = $true)][string]$Uri)

    $maxAttempts = 4
    for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
        try {
            return Invoke-RestMethod -Method Get -Uri $Uri -Headers $apiHeaders -ErrorAction Stop
        }
        catch {
            if ($attempt -ge $maxAttempts -or -not (Test-TransientHttpFailure -ErrorRecord $_)) {
                throw
            }
            $delaySeconds = [Math]::Min(2 * $attempt, 8)
            Write-Host "Transient GitHub API error on attempt $attempt/$maxAttempts; retrying in $delaySeconds seconds..."
            Start-Sleep -Seconds $delaySeconds
        }
    }
}

function Invoke-DownloadWithRetry {
    param(
        [Parameter(Mandatory = $true)][string]$Uri,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    $maxAttempts = 4
    for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
        try {
            Invoke-WebRequest -Method Get -Uri $Uri -Headers $downloadHeaders `
                -OutFile $Destination -UseBasicParsing -ErrorAction Stop | Out-Null
            return
        }
        catch {
            if ($attempt -ge $maxAttempts -or -not (Test-TransientHttpFailure -ErrorRecord $_)) {
                throw
            }
            if (Test-Path -LiteralPath $Destination) {
                Remove-Item -LiteralPath $Destination -Force -ErrorAction SilentlyContinue
            }
            $delaySeconds = [Math]::Min(2 * $attempt, 8)
            Write-Host "Transient download error on attempt $attempt/$maxAttempts; retrying in $delaySeconds seconds..."
            Start-Sleep -Seconds $delaySeconds
        }
    }
}

function Get-GitHubFileMetadata {
    param(
        [Parameter(Mandatory = $true)][string]$Repository,
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Ref
    )

    $encodedPath = (($Path -split '/') | ForEach-Object { [System.Uri]::EscapeDataString($_) }) -join '/'
    $encodedRef = [System.Uri]::EscapeDataString($Ref)
    $apiUrl = "https://api.github.com/repos/$Repository/contents/$encodedPath`?ref=$encodedRef"

    try {
        $metadata = Invoke-GitHubApiWithRetry -Uri $apiUrl
    }
    catch {
        throw "GitHub API could not find '$Path' in $Repository ($Ref): $($_.Exception.Message)"
    }

    if ($metadata.type -ne 'file' -or [string]::IsNullOrWhiteSpace([string]$metadata.download_url)) {
        throw "GitHub API did not return a downloadable file for '$Path' in $Repository ($Ref)."
    }

    $downloadUri = [System.Uri]$metadata.download_url
    if ($downloadUri.Scheme -ne 'https' -or $downloadUri.Host -ne 'raw.githubusercontent.com') {
        throw "Refusing unexpected download host for '$Path': $($downloadUri.Host)"
    }

    return $metadata
}

function Get-GitBlobSha1 {
    param([Parameter(Mandatory = $true)][byte[]]$Bytes)

    $header = [System.Text.Encoding]::ASCII.GetBytes(('blob ' + $Bytes.Length + [char]0))
    $blob = New-Object byte[] ($header.Length + $Bytes.Length)
    [System.Buffer]::BlockCopy($header, 0, $blob, 0, $header.Length)
    [System.Buffer]::BlockCopy($Bytes, 0, $blob, $header.Length, $Bytes.Length)

    $sha1 = [System.Security.Cryptography.SHA1]::Create()
    try {
        return ([System.BitConverter]::ToString($sha1.ComputeHash($blob))).Replace('-', '').ToLowerInvariant()
    }
    finally {
        $sha1.Dispose()
    }
}

function Download-AndVerifyGitHubFile {
    param(
        [Parameter(Mandatory = $true)]$Metadata,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    Invoke-DownloadWithRetry -Uri $Metadata.download_url -Destination $Destination

    if (-not (Test-Path -LiteralPath $Destination -PathType Leaf)) {
        throw "Download did not create the expected file: $Destination"
    }

    $bytes = [System.IO.File]::ReadAllBytes($Destination)
    if ($bytes.Length -ne [long]$Metadata.size) {
        throw "Size mismatch for '$($Metadata.name)': expected $($Metadata.size), got $($bytes.Length)."
    }

    $actualGitSha = Get-GitBlobSha1 -Bytes $bytes
    if ($actualGitSha -ne ([string]$Metadata.sha).ToLowerInvariant()) {
        throw "Git blob SHA mismatch for '$($Metadata.name)'; refusing unverified content."
    }
}

function Download-AndVerifyRuleSet {
    param(
        [Parameter(Mandatory = $true)]$Metadata,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    Download-AndVerifyGitHubFile -Metadata $Metadata -Destination $Destination
    $bytes = [System.IO.File]::ReadAllBytes($Destination)

    # sing-box binary rule sets begin with the SRS v1 signature.
    if ($bytes.Length -lt 4 -or $bytes[0] -ne 0x53 -or $bytes[1] -ne 0x52 -or
        $bytes[2] -ne 0x53 -or $bytes[3] -ne 0x01) {
        throw "'$($Metadata.name)' does not have the expected SRS binary signature."
    }
}

function Assert-Sha256 {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Expected,
        [Parameter(Mandatory = $true)][string]$Description
    )

    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $Expected.ToLowerInvariant()) {
        throw "SHA-256 mismatch for $Description. Expected $Expected, got $actual."
    }
}

try {
    # GitHub's releases endpoint is reverse chronological. Stop on the first
    # page with an eligible stable 1.12.x release; choose the highest patch on
    # that page rather than retaining every release and asset from the history.
    $singBoxChoice = $null
    $page = 1
    $maxReleasePages = 20

    while ($page -le $maxReleasePages -and $null -eq $singBoxChoice) {
        Write-Host "Checking SagerNet/sing-box release page $page..."
        $releasesUri = "https://api.github.com/repos/SagerNet/sing-box/releases?per_page=100&page=$page"
        $releaseResponse = Invoke-GitHubApiWithRetry -Uri $releasesUri

        if ($null -eq $releaseResponse) {
            $pageReleases = @()
        }
        elseif ($releaseResponse -is [System.Array]) {
            $pageReleases = $releaseResponse
        }
        else {
            $pageReleases = @($releaseResponse)
        }

        if ($pageReleases.Count -eq 0) {
            break
        }

        $pageIsFull = $pageReleases.Count -ge 100
        $pageCandidates = @()
        foreach ($release in $pageReleases) {
            if ($release.draft -or $release.prerelease) {
                continue
            }

            $tagMatch = [System.Text.RegularExpressions.Regex]::Match(
                [string]$release.tag_name,
                '^v?1\.12\.(?<patch>\d+)$'
            )
            if ($tagMatch.Success) {
                $pageCandidates += [pscustomobject]@{
                    Patch = [int]$tagMatch.Groups['patch'].Value
                    Release = $release
                }
            }
        }

        foreach ($candidate in ($pageCandidates | Sort-Object -Property Patch -Descending)) {
            $matchingAssets = @($candidate.Release.assets | Where-Object {
                $_.name -match '^sing-box-1\.12\.\d+-windows-amd64\.zip$'
            })
            if ($matchingAssets.Count -ne 1) {
                continue
            }

            $digestMatch = [System.Text.RegularExpressions.Regex]::Match(
                [string]$matchingAssets[0].digest,
                '^sha256:(?<sha>[a-fA-F0-9]{64})$'
            )
            if (-not $digestMatch.Success) {
                continue
            }

            $singBoxChoice = [pscustomobject]@{
                Release = $candidate.Release
                Asset = $matchingAssets[0]
                Sha256 = $digestMatch.Groups['sha'].Value
            }
            break
        }

        $releaseResponse = $null
        $pageReleases = $null
        $pageCandidates = $null
        $release = $null
        $candidate = $null

        if ($null -ne $singBoxChoice -or -not $pageIsFull) {
            break
        }
        $page++
    }

    if ($null -eq $singBoxChoice) {
        throw "GitHub API returned no stable 1.12.x release with a SHA-256-verified windows-amd64 ZIP in the first $maxReleasePages pages."
    }

    $singBoxAssetUri = [System.Uri]$singBoxChoice.Asset.browser_download_url
    if ($singBoxAssetUri.Scheme -ne 'https' -or $singBoxAssetUri.Host -ne 'github.com') {
        throw "Refusing unexpected sing-box asset URL: $($singBoxChoice.Asset.browser_download_url)"
    }

    # The SagerNet/sing-geosite project does not publish geosite-ir.srs. The
    # approved replacement is the rule-set branch of Chocolate4U/Iran-sing-box-rules.
    $geositeMetadata = Get-GitHubFileMetadata -Repository 'Chocolate4U/Iran-sing-box-rules' `
        -Path 'geosite-ir.srs' -Ref 'rule-set'
    $geoipMetadata = Get-GitHubFileMetadata -Repository 'SagerNet/sing-geoip' `
        -Path 'geoip-ir.srs' -Ref 'rule-set'
    $singBoxLicenseMetadata = Get-GitHubFileMetadata -Repository 'SagerNet/sing-box' `
        -Path 'LICENSE' -Ref ([string]$singBoxChoice.Release.tag_name)
    $geositeLicenseMetadata = Get-GitHubFileMetadata -Repository 'Chocolate4U/Iran-sing-box-rules' `
        -Path 'LICENSE' -Ref 'main'
    $geoipLicenseMetadata = Get-GitHubFileMetadata -Repository 'SagerNet/sing-geoip' `
        -Path 'LICENSE' -Ref 'main'

    Write-Host "Downloading sing-box $($singBoxChoice.Release.tag_name) (windows-amd64)..."
    $singBoxZip = Join-Path $downloadDirectory $singBoxChoice.Asset.name
    Invoke-DownloadWithRetry -Uri $singBoxChoice.Asset.browser_download_url -Destination $singBoxZip
    Assert-Sha256 -Path $singBoxZip -Expected $singBoxChoice.Sha256 -Description 'sing-box release archive'

    Write-Host 'Downloading Wintun 0.14.1 (amd64)...'
    $wintunZip = Join-Path $downloadDirectory 'wintun-0.14.1.zip'
    Invoke-DownloadWithRetry -Uri 'https://www.wintun.net/builds/wintun-0.14.1.zip' -Destination $wintunZip
    Assert-Sha256 -Path $wintunZip `
        -Expected '07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51' `
        -Description 'official Wintun 0.14.1 archive'

    Write-Host 'Downloading and verifying Iranian rule sets...'
    $stagedGeosite = Join-Path $downloadDirectory 'geosite-ir.srs'
    $stagedGeoip = Join-Path $downloadDirectory 'geoip-ir.srs'
    Download-AndVerifyRuleSet -Metadata $geositeMetadata -Destination $stagedGeosite
    Download-AndVerifyRuleSet -Metadata $geoipMetadata -Destination $stagedGeoip

    $stagedSingBoxLicense = Join-Path $downloadDirectory 'sing-box-LICENSE'
    $stagedGeositeLicense = Join-Path $downloadDirectory 'geosite-LICENSE'
    $stagedGeoipLicense = Join-Path $downloadDirectory 'geoip-LICENSE'
    Download-AndVerifyGitHubFile -Metadata $singBoxLicenseMetadata -Destination $stagedSingBoxLicense
    Download-AndVerifyGitHubFile -Metadata $geositeLicenseMetadata -Destination $stagedGeositeLicense
    Download-AndVerifyGitHubFile -Metadata $geoipLicenseMetadata -Destination $stagedGeoipLicense

    $singBoxExtract = Join-Path $extractDirectory 'sing-box'
    $wintunExtract = Join-Path $extractDirectory 'wintun'
    New-Item -ItemType Directory -Force -Path $singBoxExtract, $wintunExtract | Out-Null
    Expand-Archive -LiteralPath $singBoxZip -DestinationPath $singBoxExtract -Force
    Expand-Archive -LiteralPath $wintunZip -DestinationPath $wintunExtract -Force

    $singBoxExecutables = @(Get-ChildItem -LiteralPath $singBoxExtract -Filter 'sing-box.exe' -File -Recurse)
    if ($singBoxExecutables.Count -ne 1 -or $singBoxExecutables[0].Length -le 0) {
        throw "Expected exactly one non-empty sing-box.exe in $($singBoxChoice.Asset.name)."
    }

    $wintunDll = Join-Path $wintunExtract 'wintun/bin/amd64/wintun.dll'
    if (-not (Test-Path -LiteralPath $wintunDll -PathType Leaf)) {
        throw 'The Wintun 0.14.1 archive is missing wintun/bin/amd64/wintun.dll.'
    }
    Assert-Sha256 -Path $wintunDll `
        -Expected 'e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce' `
        -Description 'Wintun 0.14.1 amd64 DLL'

    $wintunLicense = Join-Path $wintunExtract 'wintun/LICENSE.txt'
    if (-not (Test-Path -LiteralPath $wintunLicense -PathType Leaf)) {
        throw 'The Wintun 0.14.1 archive is missing wintun/LICENSE.txt.'
    }
    $stagedWintunLicense = Join-Path $downloadDirectory 'wintun-LICENSE.txt'
    Copy-Item -LiteralPath $wintunLicense -Destination $stagedWintunLicense -Force

    # Stage all four outputs first; only publish them after every download and check succeeds.
    $stagedSingBox = Join-Path $downloadDirectory 'sing-box.exe'
    $stagedWintun = Join-Path $downloadDirectory 'wintun.dll'
    Copy-Item -LiteralPath $singBoxExecutables[0].FullName -Destination $stagedSingBox -Force
    Copy-Item -LiteralPath $wintunDll -Destination $stagedWintun -Force

    Copy-Item -LiteralPath $stagedSingBox -Destination (Join-Path $coreDirectory 'sing-box.exe') -Force
    Copy-Item -LiteralPath $stagedWintun -Destination (Join-Path $coreDirectory 'wintun.dll') -Force
    Copy-Item -LiteralPath $stagedGeosite -Destination (Join-Path $rulesDirectory 'geosite-ir.srs') -Force
    Copy-Item -LiteralPath $stagedGeoip -Destination (Join-Path $rulesDirectory 'geoip-ir.srs') -Force

    $licenseTargets = @(
        @{ Source = $stagedSingBoxLicense; RelativePath = 'sing-box/LICENSE' },
        @{ Source = $stagedWintunLicense; RelativePath = 'wintun/LICENSE.txt' },
        @{ Source = $stagedGeositeLicense; RelativePath = 'geosite-ir/LICENSE' },
        @{ Source = $stagedGeoipLicense; RelativePath = 'geoip-ir/LICENSE' }
    )
    foreach ($licenseTarget in $licenseTargets) {
        $destination = Join-Path $licensesDirectory $licenseTarget.RelativePath
        $destinationDirectory = Split-Path -Parent $destination
        New-Item -ItemType Directory -Force -Path $destinationDirectory | Out-Null
        Copy-Item -LiteralPath $licenseTarget.Source -Destination $destination -Force
    }

    Write-Host 'Dependencies installed:'
    Write-Host "  core/sing-box.exe ($($singBoxChoice.Release.tag_name))"
    Write-Host '  core/wintun.dll (0.14.1 amd64)'
    Write-Host '  rules/geosite-ir.srs (Chocolate4U/Iran-sing-box-rules, rule-set)'
    Write-Host '  rules/geoip-ir.srs (SagerNet/sing-geoip, rule-set)'
    Write-Host '  licenses/ (upstream license texts for the downloaded dependencies)'
}
finally {
    if (Test-Path -LiteralPath $temporaryRoot) {
        Remove-Item -LiteralPath $temporaryRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
