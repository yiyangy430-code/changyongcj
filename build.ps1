$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $root "src\WifiTransfer.cs"
$web = Join-Path $root "web"
$release = Join-Path $root "release"
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$exeName = (-join ([char[]](23616,22495,32593,24555,20256))) + ".exe"
$guideName = (-join ([char[]](20351,29992,35828,26126))) + ".txt"

if (-not (Test-Path $csc)) {
    $csc = "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe"
}
if (-not (Test-Path $csc)) {
    throw "Windows C# compiler was not found."
}

New-Item -ItemType Directory -Force $release | Out-Null
$compilerArgs = @(
    "/nologo",
    "/target:exe",
    "/platform:anycpu",
    "/optimize+",
    "/reference:System.Windows.Forms.dll",
    "/out:$release\$exeName",
    "/resource:$web\index.html,index.html",
    "/resource:$web\app.js,app.js",
    "/resource:$web\styles.css,styles.css",
    $src
)
& $csc $compilerArgs

if ($LASTEXITCODE -ne 0) { throw "Build failed." }
Copy-Item (Get-ChildItem $root -Filter "*.txt" | Select-Object -First 1).FullName (Join-Path $release $guideName) -Force
Write-Host "Build complete: $release" -ForegroundColor Green
