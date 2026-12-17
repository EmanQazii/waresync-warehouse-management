# Builds dist\: one exe that runs on any 64-bit Windows laptop without installing .NET.
Set-Location $PSScriptRoot
dotnet publish src -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:DebugType=none -o dist
if ($LASTEXITCODE -ne 0) { exit 1 }
Copy-Item cluster.json dist -Force
Write-Host "Copy the dist folder to every laptop."
