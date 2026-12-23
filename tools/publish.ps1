# Builds self-contained releases of the SchemaDiff CLI and web interface. They run on a machine
# without the .NET runtime. Each one is a single executable, the web build keeps wwwroot next to it.
#
# usage: tools/publish.ps1 [-Archive] [-Runtimes win-x64,linux-x64,osx-arm64]
#
# Output: artifacts/publish/<rid>/cli and artifacts/publish/<rid>/web
param(
    [string[]] $Runtimes = @('win-x64', 'linux-x64', 'osx-arm64'),
    [switch] $Archive
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'artifacts/publish'
$version = '1.0.0'

foreach ($rid in $Runtimes) {
    foreach ($project in 'Cli', 'Web') {
        $target = Join-Path $out "$rid/$($project.ToLowerInvariant())"
        Write-Host "Publishing SchemaDiff.$project for $rid to $target"
        if (Test-Path $target) { Remove-Item $target -Recurse -Force }
        # Single file with the native SqlClient library inside. Trimming is off because SqlClient
        # and ASP.NET Core use reflection that trimming would break. Compression is off as well: a
        # compressed osx-arm64 build crashed in the socket layer on its first connection.
        dotnet publish (Join-Path $root "src/SchemaDiff.$project/SchemaDiff.$project.csproj") `
            --configuration Release --runtime $rid --self-contained true --output $target `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
            -p:DebugType=none -p:Version=$version `
            --nologo --verbosity quiet
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }

    if ($Archive) {
        $name = "schemadiff-$version-$rid"
        if ($rid.StartsWith('win')) {
            $file = Join-Path $root "artifacts/$name.zip"
            if (Test-Path $file) { Remove-Item $file }
            Compress-Archive -Path (Join-Path $out "$rid/cli"), (Join-Path $out "$rid/web") -DestinationPath $file
        }
        else {
            $file = Join-Path $root "artifacts/$name.tar.gz"
            tar -czf $file -C (Join-Path $out $rid) cli web
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        }
        Write-Host "Archive: $file"
    }
}

Write-Host 'Done. Run artifacts/publish/<rid>/cli/schemadiff help, or start artifacts/publish/<rid>/web/SchemaDiff.Web.'
