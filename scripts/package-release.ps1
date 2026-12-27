[CmdletBinding()] param([switch]$SkipTorch)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    [xml]$v = Get-Content "Version.Build.props"
    $ver = $v.Project.PropertyGroup.Version.Trim()
    $dist = Join-Path $root "dist"
    New-Item -ItemType Directory -Force -Path $dist | Out-Null

    dotnet build "ClientPlugin\RevEngineCore.csproj" -c Release --no-incremental -v minimal
    if ($LASTEXITCODE -ne 0) { throw "Pulsar build failed ($LASTEXITCODE)" }
    $stage = Join-Path $dist "_stage_pulsar"
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Copy-Item "ClientPlugin\bin\client\net48\RevEngineCore.dll" $stage -Force
    Copy-Item "PluginHub\RevEngineCore.xml" $stage -Force
    Copy-Item "README.md" $stage -Force
    $pZip = Join-Path $dist "RevEngineCore-Pulsar-v$ver.zip"
    if (Test-Path $pZip) { Remove-Item $pZip -Force }
    Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $pZip -CompressionLevel Optimal
    Remove-Item $stage -Recurse -Force
    Write-Host "Created: $pZip" -ForegroundColor Green

    if (-not $SkipTorch) {
        dotnet build "TorchPlugin\RevEngineCoreTorch.csproj" -c Release --no-incremental -v minimal
        if ($LASTEXITCODE -ne 0) { throw "Torch build failed ($LASTEXITCODE)" }
        $tStage = Join-Path $dist "_stage_torch"
        if (Test-Path $tStage) { Remove-Item $tStage -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $tStage | Out-Null
        Copy-Item "TorchPlugin\bin\Release\net48\RevEngineCoreTorch.dll" $tStage -Force
        Copy-Item "TorchPlugin\manifest.xml" $tStage -Force
        $tZip = Join-Path $dist "RevEngineCore-Torch-v$ver.zip"
        if (Test-Path $tZip) { Remove-Item $tZip -Force }
        Compress-Archive -Path (Join-Path $tStage "*") -DestinationPath $tZip -CompressionLevel Optimal
        Remove-Item $tStage -Recurse -Force
        Write-Host "Created: $tZip" -ForegroundColor Green
    }
}
finally { Pop-Location }
