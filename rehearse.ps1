# Opens three consoles on this computer, one per "laptop", to rehearse without a network.
# One search thread each, so that three nodes fit on one computer.
Set-Location $PSScriptRoot
dotnet build src -c Release -v q
if ($LASTEXITCODE -ne 0) { exit 1 }
1..3 | ForEach-Object {
    Start-Process cmd -WorkingDirectory $PSScriptRoot -ArgumentList "/k title Laptop $_ && src\bin\Release\net10.0\WareSync.exe $_ --config cluster.local.json --threads 1"
}
