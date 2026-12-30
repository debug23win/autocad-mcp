param(
    [Parameter(Mandatory=$true)][string]$IsccPath,
    [string]$AutoCADDir = 'C:\Program Files\Autodesk\AutoCAD 2025',
    [string]$StageRoot,
    [string]$InstallerOutput,
    [string]$PublishPackageCache,
    [Parameter(Mandatory=$true)][string]$DotNet2027
)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    $env:DOTNET_CLI_HOME = Join-Path $repoRoot '.runtime/dotnet'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $stage = if ($StageRoot) { $StageRoot } else { Join-Path $repoRoot 'artifacts' }
    $payload = Join-Path $stage "installer-$stamp/payload"
    New-Item -ItemType Directory -Force -Path "$payload/Contents/Win64","$payload/Contents/Host","$payload/Contents/Net10","$payload/Contents/Net10R250","$payload/Contents/Net10R251","$payload/Contents/Client" | Out-Null
    dotnet build CadMcp.sln -c Release -m:1 /nodeReuse:false "-p:AutoCADDir=$AutoCADDir" --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
    $publishPackages=if($PublishPackageCache){[IO.Path]::GetFullPath($PublishPackageCache)}else{Join-Path $env:LOCALAPPDATA 'CadMcp/build-packages'}
    foreach($project in @('src/CadMcp.Host/CadMcp.Host.csproj','src/CadMcp.Client/CadMcp.Client.csproj')) {
        dotnet restore $project -r win-x64 --force-evaluate --packages $publishPackages -p:RollForward=Major -m:1 /nodeReuse:false
        if($LASTEXITCODE -ne 0){throw 'Framework-dependent restore failed'}
    }
    dotnet publish src/CadMcp.Host/CadMcp.Host.csproj -c Release -r win-x64 --self-contained false -p:RollForward=Major -p:PublishSingleFile=false -p:PublishTrimmed=false --no-restore -o "$payload/Contents/Host" -m:1 /nodeReuse:false
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
    dotnet publish src/CadMcp.Client/CadMcp.Client.csproj -c Release -r win-x64 --self-contained false -p:RollForward=Major -p:PublishSingleFile=false -p:PublishTrimmed=false --no-restore -o "$payload/Contents/Client" -m:1 /nodeReuse:false
    if ($LASTEXITCODE -ne 0) { throw 'Client publish failed' }
    & $DotNet2027 build src/CadMcp.AutoCAD2027/CadMcp.AutoCAD2027.csproj -c Release --no-restore -p:BuildProjectReferences=false -m:1 /nodeReuse:false
    if ($LASTEXITCODE -ne 0) { throw 'Official SDK 2027 build failed' }
    foreach ($edition in @(@('2025Net10','Net10R250'), @('2026Net10','Net10R251'))) {
        $project = "src/CadMcp.AutoCAD$($edition[0])/CadMcp.AutoCAD$($edition[0]).csproj"
        # Core is also restored for win-x64 by Host/Client; refresh its RID-specific lock entry.
        & $DotNet2027 restore $project --force-evaluate --packages (Join-Path $repoRoot '.runtime/packages') -m:1 /nodeReuse:false
        if ($LASTEXITCODE -ne 0) { throw "Official SDK $($edition[0]) restore failed" }
        & $DotNet2027 build $project -c Release --no-restore -p:BuildProjectReferences=false -m:1 /nodeReuse:false
        if ($LASTEXITCODE -ne 0) { throw "Official SDK $($edition[0]) build failed" }
        $nativeEdition = Join-Path $repoRoot "src/CadMcp.AutoCAD$($edition[0])/bin/Release/net10.0-windows"
        foreach ($name in @("CadMcp.AutoCAD$($edition[0]).dll",'CadMcp.Core.dll',"CadMcp.AutoCAD$($edition[0]).deps.json")) {
            Copy-Item -LiteralPath (Join-Path $nativeEdition $name) -Destination "$payload/Contents/$($edition[1])"
        }
    }
    foreach ($edition in @(@('2025Net10','Net10R250'),@('2026Net10','Net10R251'),@('2027','Net10'))) {
        $nativeDependencies=Join-Path $repoRoot "src/CadMcp.AutoCAD$($edition[0])/bin/Release/net10.0-windows"
        Get-ChildItem -LiteralPath $nativeDependencies -File -Filter '*.dll' | Where-Object { $_.Name -notmatch '^(AcMgd|AcCoreMgd|AcDbMgd|AcDbMgdBrep|AcWindows|AdWindows)\.dll$' } | Copy-Item -Destination "$payload/Contents/$($edition[1])"
    }
    $native2027 = Join-Path $repoRoot 'src/CadMcp.AutoCAD2027/bin/Release/net10.0-windows'
    foreach ($name in @('CadMcp.AutoCAD2027.dll','CadMcp.Core.dll','CadMcp.AutoCAD2027.deps.json')) {
        Copy-Item -LiteralPath (Join-Path $native2027 $name) -Destination "$payload/Contents/Net10"
    }
    $native = Join-Path $repoRoot 'src/CadMcp.AutoCAD/bin/Release/net8.0-windows'
    Get-ChildItem -LiteralPath $native -File -Filter '*.dll' |
        Where-Object { $_.Name -notmatch '^(AcMgd|AcCoreMgd|AcDbMgd|AcDbMgdBrep|AcWindows|AdWindows)\.dll$' } |
        Copy-Item -Destination "$payload/Contents/Win64"
    Copy-Item -LiteralPath (Join-Path $native 'CadMcp.AutoCAD.deps.json') -Destination "$payload/Contents/Win64"
    Copy-Item -LiteralPath (Join-Path $native 'Resources') -Destination "$payload/Contents/Win64" -Recurse
    Copy-Item -LiteralPath (Join-Path $native 'runtimes') -Destination "$payload/Contents/Win64" -Recurse
    Copy-Item -LiteralPath installer/PackageContents.xml -Destination $payload
    Copy-Item -LiteralPath installer/INSTALL.txt -Destination $payload
    foreach ($name in @('README.md','README.ru.md','CHANGELOG.md','LICENSE','NOTICE','licenses','docs')) {
        Copy-Item -LiteralPath $name -Destination $payload -Recurse
    }
    Get-ChildItem -LiteralPath $payload -File -Recurse -Filter '*.pdb' | Remove-Item -Force
    if (Get-ChildItem -LiteralPath $payload -File -Recurse | Where-Object { $_.Name -in @('codex.exe','coreclr.dll','hostfxr.dll') }) { throw 'Unexpected embedded runtime' }
    foreach ($file in @('e_sqlite3.dll','CadMcp.Host.exe','libSkiaSharp.dll')) {
        if (!(Test-Path -LiteralPath "$payload/Contents/Host/$file")) { throw "Missing Host dependency $file" }
    }
    & "$payload/Contents/Host/CadMcp.Host.exe" --version
    if ($LASTEXITCODE -ne 0) { throw 'Cannot start framework-dependent host' }
    if (Get-ChildItem -LiteralPath $payload -Recurse -File | Where-Object { $_.Name -match '^(Ac(Mgd|CoreMgd|DbMgd|Windows)|AdWindows)\.dll$' }) { throw 'Autodesk SDK assemblies must not be redistributed' }
    Get-ChildItem -LiteralPath $payload -File -Recurse | ForEach-Object {
        [pscustomobject]@{path=[System.IO.Path]::GetRelativePath($payload,$_.FullName).Replace('\','/');sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash}
    } | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath "$payload/payload-manifest.json" -Encoding utf8
    $output = if ($InstallerOutput) { $InstallerOutput } else { Split-Path -Parent $repoRoot }
    New-Item -ItemType Directory -Force -Path $output | Out-Null
    & $IsccPath /Qp "/DPayloadDir=$payload" "/DOutputDir=$output" installer/setup.iss
    if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed' }
    $releaseVersion=([xml](Get-Content -LiteralPath 'Directory.Build.props' -Raw)).Project.PropertyGroup.Version
    $bundle = Join-Path (Split-Path -Parent $payload) 'CadMcp.AutoCAD2025.bundle'
    Copy-Item -LiteralPath $payload -Destination $bundle -Recurse
    [System.IO.Compression.ZipFile]::CreateFromDirectory($bundle, (Join-Path $output "CAD-MCP-$releaseVersion-plugin.zip"), [System.IO.Compression.CompressionLevel]::Optimal, $true)
    Get-FileHash -LiteralPath (Join-Path $output "CAD-MCP-2025-2027-$releaseVersion-Setup.exe") -Algorithm SHA256
} finally { Pop-Location }
