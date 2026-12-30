param([string]$Dotnet = 'dotnet.exe', [switch]$Offline)
$ErrorActionPreference = 'Stop'
$Dotnet = (Get-Command $Dotnet -CommandType Application | Select-Object -First 1).Source
Push-Location $PSScriptRoot
$oldRoot = $env:DOTNET_ROOT
try {
    $env:DOTNET_ROOT = Split-Path -Parent $Dotnet
    $logs = New-Item -ItemType Directory -Force '.local/Logs'
    $log = Join-Path $logs.FullName ("publish-{0:yyyyMMdd-HHmmss}-{1}.log" -f (Get-Date),$PID)
    $extra = @()
    if ($Offline) {
        $empty = New-Item -ItemType Directory -Force '.local/empty'
        $extra = @('--source',$empty.FullName,'-p:NuGetAudit=false')
    }
    & $Dotnet publish Guanchao.Arena.csproj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:UseSharedCompilation=false `
        -o artifacts/win-x64 @extra 2>&1 | Tee-Object -FilePath $log
    if ($LASTEXITCODE) { throw 'Publish failed' }
    $exe = (Resolve-Path 'artifacts/win-x64/Guanchao.Arena.exe').Path
    $check = Start-Process -FilePath $exe -ArgumentList '--self-test' -PassThru -WindowStyle Hidden
    if (!$check.WaitForExit(60000)) { $check.Kill(); throw 'Self-test timed out' }
    if ($check.ExitCode -ne 0) { throw "Self-test failed ($($check.ExitCode))" }
    "PASS R02, full match, ledger, replay and WPF startup" | Tee-Object -FilePath $log -Append
    Get-FileHash -Algorithm SHA256 -LiteralPath $exe
} finally {
    $env:DOTNET_ROOT = $oldRoot
    Pop-Location
}
