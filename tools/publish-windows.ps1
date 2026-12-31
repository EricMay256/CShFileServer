$ErrorActionPreference = 'Stop'

$projectRoot = Split-Path -Parent $PSScriptRoot
$publishRoot = Join-Path $projectRoot 'bin/publish'
$package = Join-Path $publishRoot 'win-x64'
$archive = Join-Path $publishRoot 'TestProject-win-x64.zip'
if ((Test-Path -LiteralPath $package) -or (Test-Path -LiteralPath $archive)) {
    throw "The package or archive already exists in $publishRoot. Move the previous output before republishing."
}

dotnet publish (Join-Path $projectRoot 'TestProject.csproj') -c Release -r win-x64 --self-contained false -p:UseAppHost=true -o $package
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

$sampleArchive = Join-Path $publishRoot 'sample-content.zip'
git -C $projectRoot archive --format=zip --output="$sampleArchive" HEAD SampleContent
if ($LASTEXITCODE -ne 0) { throw 'Could not archive SampleContent.' }
Expand-Archive -LiteralPath $sampleArchive -DestinationPath $package
Remove-Item -LiteralPath $sampleArchive

# Let Kestrel choose the port, and read it from the startup log.
$stdout = Join-Path $publishRoot 'smoke-stdout.log'
$stderr = Join-Path $publishRoot 'smoke-stderr.log'
$process = Start-Process -FilePath (Join-Path $package 'TestProject.exe') -WorkingDirectory $package -ArgumentList @(
    '--urls=http://127.0.0.1:0',
    '--FolderStats:Enabled=false',
    '--Logging:LogLevel:Microsoft.Hosting.Lifetime=Information'
) -RedirectStandardOutput $stdout -RedirectStandardError $stderr -WindowStyle Hidden -PassThru
try {
    $baseUrl = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while (!$baseUrl -and !$process.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        $log = Get-Content -LiteralPath $stdout -Raw
        if ($log -match 'Now listening on: (http://127\.0\.0\.1:\d+)') {
            $baseUrl = $Matches[1]
        } else {
            Start-Sleep -Milliseconds 200
        }
    }
    if (!$baseUrl) { throw 'The published EXE did not bind a local port.' }

    $page = Invoke-WebRequest -UseBasicParsing "$baseUrl/" -TimeoutSec 10
    $script = Invoke-WebRequest -UseBasicParsing "$baseUrl/js/app.js" -TimeoutSec 10
    $listing = Invoke-RestMethod "$baseUrl/api/files?path=" -TimeoutSec 10
    if ($page.Content -notmatch 'Browse files' -or !$script.Content -or $listing.entries.name -notcontains 'readme.txt') {
        throw 'The published EXE did not serve its UI, JavaScript, and default sample listing.'
    }
} catch {
    Get-Content -LiteralPath $stdout, $stderr
    throw
} finally {
    if (!$process.HasExited) { Stop-Process -Id $process.Id }
    $process.WaitForExit()
    $process.Dispose()
}

Compress-Archive -LiteralPath $package -DestinationPath $archive
Write-Output "Created $archive"
