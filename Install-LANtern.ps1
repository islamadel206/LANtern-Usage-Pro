[CmdletBinding()]
param(
    [switch]$SkipNpcapCheck
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$repository = 'islamadel206/LANtern-Usage-Pro'
$apiHeaders = @{
    'User-Agent' = 'LANtern-Usage-Pro-Installer'
    'Accept' = 'application/vnd.github+json'
    'X-GitHub-Api-Version' = '2022-11-28'
}
$maximumDownloadBytes = 512MB

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not (Test-IsAdministrator)) {
    Write-Host 'Requesting administrator permission for the LANtern installer...' -ForegroundColor Yellow
    $arguments = '-NoProfile -ExecutionPolicy Bypass -File "' + $PSCommandPath + '"'
    if ($SkipNpcapCheck) { $arguments += ' -SkipNpcapCheck' }
    Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList $arguments -Wait
    exit $LASTEXITCODE
}

if (-not $SkipNpcapCheck) {
    $npcapService = Get-Service -Name 'npcap' -ErrorAction SilentlyContinue
    $npcapFolder = Join-Path $env:WINDIR 'System32\Npcap'
    $npcapRegistry = Test-Path 'HKLM:\SOFTWARE\Npcap'
    if ($null -eq $npcapService -and -not (Test-Path -LiteralPath $npcapFolder) -and -not $npcapRegistry) {
        Write-Warning 'Npcap is not installed. LANtern needs Npcap for packet capture; it is not bundled with this application.'
        Start-Process 'https://npcap.com/#download'
        throw 'Install Npcap from its official website, then run Install-LANtern.ps1 again.'
    }
}

$tempDirectory = Join-Path $env:TEMP ('LANtern-Setup-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDirectory -Force | Out-Null

function Get-ValidatedReleaseAssetUri {
    param([Parameter(Mandatory)][string]$Value)

    $uri = [Uri]::new($Value, [UriKind]::Absolute)
    $expectedPrefix = "/$repository/releases/download/"
    if ($uri.Scheme -ne 'https' -or
        $uri.Host -ne 'github.com' -or
        -not $uri.AbsolutePath.StartsWith($expectedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing a release asset URL outside the official GitHub repository: $Value"
    }

    return $uri
}

function Save-VerifiedDownload {
    param(
        [Parameter(Mandatory)][Uri]$Uri,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$ExpectedSha256
    )

    $expected = $ExpectedSha256.Trim().ToLowerInvariant()
    if ($expected -notmatch '^[0-9a-f]{64}$') {
        throw 'The release manifest does not contain a valid SHA256 checksum.'
    }

    Write-Host "Downloading $($Uri.Segments[-1]) ..." -ForegroundColor Cyan
    Invoke-WebRequest -Uri $Uri -Headers $apiHeaders -OutFile $Destination -UseBasicParsing

    $file = Get-Item -LiteralPath $Destination
    if ($file.Length -le 0 -or $file.Length -gt $maximumDownloadBytes) {
        throw "Downloaded file size is outside the allowed range: $($file.Length) bytes."
    }

    $actual = (Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash.ToLowerInvariant()
    if (-not [string]::Equals($actual, $expected, [StringComparison]::Ordinal)) {
        Remove-Item -LiteralPath $Destination -Force
        throw 'SHA256 verification failed. The downloaded file was deleted and will not be installed.'
    }

    Write-Host "SHA256 verified: $actual" -ForegroundColor Green
}

try {
    Write-Host "Checking the latest release in $repository ..." -ForegroundColor Cyan
    $release = Invoke-RestMethod -Method Get -Uri "https://api.github.com/repos/$repository/releases/latest" -Headers $apiHeaders
    if ($release.draft -or $release.prerelease -or $release.tag_name -notmatch '^v?\d+\.\d+\.\d+$') {
        throw 'GitHub did not return a published stable semantic-version release.'
    }

    $manifestAsset = @($release.assets | Where-Object { $_.name -ceq 'lantern-update-manifest.json' }) | Select-Object -First 1
    if ($null -eq $manifestAsset) {
        throw 'The latest release does not contain lantern-update-manifest.json.'
    }

    $manifestUri = Get-ValidatedReleaseAssetUri -Value $manifestAsset.browser_download_url
    $manifestPath = Join-Path $tempDirectory 'lantern-update-manifest.json'
    Invoke-WebRequest -Uri $manifestUri -Headers $apiHeaders -OutFile $manifestPath -UseBasicParsing
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json

    if ($manifest.schemaVersion -ne 1 -or $null -eq $manifest.platforms.'windows-x64') {
        throw 'The latest release manifest is invalid or has no Windows x64 entry.'
    }

    $windows = $manifest.platforms.'windows-x64'
    $releaseVersion = $release.tag_name.TrimStart('v')
    if ($windows.version -ne $releaseVersion) {
        throw "Release tag and Windows package version disagree: $releaseVersion / $($windows.version)."
    }

    $installerAsset = @($release.assets | Where-Object { $_.name -ceq $windows.asset }) | Select-Object -First 1
    if ($null -eq $installerAsset -or
        [IO.Path]::GetExtension($installerAsset.name) -ne '.msi') {
        throw 'The release manifest does not point to an official Windows MSI asset.'
    }

    $installerUri = Get-ValidatedReleaseAssetUri -Value $installerAsset.browser_download_url
    if ($installerAsset.digest -and
        $installerAsset.digest -match '^sha256:(.+)$' -and
        $Matches[1].ToLowerInvariant() -ne $windows.sha256.ToLowerInvariant()) {
        throw 'GitHub asset digest and update manifest checksum disagree.'
    }

    $installerPath = Join-Path $tempDirectory $installerAsset.name
    Save-VerifiedDownload -Uri $installerUri -Destination $installerPath -ExpectedSha256 $windows.sha256

    Write-Host "Installing LANtern Usage Pro v$releaseVersion ..." -ForegroundColor Cyan
    $msiArguments = '/i "' + $installerPath + '" /passive /norestart'
    $process = Start-Process -FilePath 'msiexec.exe' -ArgumentList $msiArguments -Wait -PassThru
    if ($process.ExitCode -notin @(0, 3010)) {
        throw "Windows Installer failed with exit code $($process.ExitCode)."
    }

    Write-Host "LANtern Usage Pro v$releaseVersion installed successfully." -ForegroundColor Green
    Write-Host 'Npcap is a separate prerequisite and was not bundled or silently installed.'
}
catch {
    Write-Warning $_
    Write-Host "Installer diagnostics retained at: $tempDirectory" -ForegroundColor Yellow
    exit 1
}

Remove-Item -LiteralPath $tempDirectory -Recurse -Force -ErrorAction SilentlyContinue
