[CmdletBinding()]
param([switch]$Register)
$ErrorActionPreference = "Stop"
Push-Location $PSScriptRoot
try {
    dotnet publish .\FlowGet.csproj -r win-x64 -c Release --self-contained false -p:PublishSingleFile=true -p:DebugType=None -o .\release
    if ($LASTEXITCODE) { throw "Publish failed" }
    Copy-Item -LiteralPath ".\使用说明.txt" -Destination ".\release\轻舟下载使用说明.txt" -Force
    if ($Register) {
        $p = Start-Process -FilePath (Resolve-Path ".\release\FlowGet.exe") -ArgumentList "--register" -WindowStyle Hidden -PassThru -Wait
        if ($p.ExitCode) { throw "Chrome host registration failed" }
    }
    Get-FileHash -LiteralPath .\release\FlowGet.exe
} finally { Pop-Location }
