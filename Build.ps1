[CmdletBinding()]
param(
    [string]$PlayniteDir = "$env:USERPROFILE\Pictures\Playnite",
    [string]$MsBuild = 'C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe',
    [string]$Package = "$PSScriptRoot\..\Lumi-1.1.0.pext",
    [switch]$FetchEngines,
    [switch]$Test
)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$PlayniteDir=(Resolve-Path -LiteralPath $PlayniteDir).Path
$Package=[IO.Path]::GetFullPath($Package)
$build=Join-Path $PSScriptRoot 'bin\Release'
$cache=Join-Path $PSScriptRoot 'obj\tools'
$hostDir=Join-Path $PSScriptRoot 'obj\host'
$dist=Join-Path $PSScriptRoot 'dist'
$compiler=Join-Path (Split-Path $MsBuild -Parent) 'Roslyn\csc.exe'
function Unpack-Verified($File,$Digest,$Engine) {
    if ((Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash -notin @($Digest)) { throw "SHA-256 mismatch: $File" }
    $archive=[IO.Compression.ZipFile]::OpenRead($File)
    try {
        foreach($entry in $archive.Entries){
            $key=$entry.FullName.Replace('/','\')
            if ($Engine -eq 'Waifu') { $key='Engines\Waifu\'+($key -replace '^waifu2x-ncnn-vulkan-20250915-windows\\','') }
            if ($Engine -eq 'Real') { $key='Engines\Real\'+$key }
            if ($key -notmatch '^Engines\\(Waifu|Real)\\((waifu2x|realesrgan)-ncnn-vulkan\.exe|vcomp140\.dll|models[\w-]*\\[\w.-]+\.(param|bin))$') {continue}
            $path=Join-Path $build $key
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$path,$true)
        }
    } finally { $archive.Dispose() }
}
function Get-Engine($Id,$Url,$Sha){
    $f=Join-Path $cache "$Id.zip"
    if (!(Test-Path -LiteralPath $f)) {
        & curl.exe -fLsS --retry 2 -o $f $Url
        if ($LASTEXITCODE -ne 0) { throw "Download failed: $Id" }
    }
    Unpack-Verified $f $Sha $Id
}
Push-Location -LiteralPath $PSScriptRoot
try {
    foreach($d in @($cache,$hostDir,$dist)) { [IO.Directory]::CreateDirectory($d)|Out-Null }
    & $MsBuild .\Lumi.csproj /nologo /v:minimal "/p:PlayniteDir=$PlayniteDir" /p:Configuration=Release
    if($LASTEXITCODE -ne 0){ throw 'Build failed' }
    if($FetchEngines){
        Get-Engine Waifu 'https://github.com/nihui/waifu2x-ncnn-vulkan/releases/download/20250915/waifu2x-ncnn-vulkan-20250915-windows.zip' '7425be94b94e4c8f37a1e433ac0e0100c43790e2c37418f4b65d8235adfbdc87'
        Get-Engine Real 'https://github.com/xinntao/Real-ESRGAN/releases/download/v0.2.5.0/realesrgan-ncnn-vulkan-20220424-windows.zip' 'abc02804e17982a3be33675e4d471e91ea374e65b70167abc09e31acb412802d'
    } else {
        Unpack-Verified $Package @('4428e5997d35affe1b22767cf08b240bec2aae2dd6a5a1f044ed2cc3500b5546','a4491a53121f529e1fb3a7daf58a7f116cec14998facf8bac60ca25d2bb46418') 'Package'
    }
    if (@(Get-ChildItem -LiteralPath "$build\Engines" -File -Recurse).Count -ne 52){throw 'Engine files incomplete'}
    Get-ChildItem -LiteralPath $PlayniteDir -File | Where-Object {
        ($_.Extension -eq '.dll' -and $_.Length -lt 8MB) -or ($_.Name -in 'Toolbox.exe','Toolbox.exe.config','Playnite.dll.config','Playnite.DesktopApp.exe.config')
    } | Copy-Item -Destination $hostDir -Force
    [IO.Directory]::CreateDirectory("$hostDir\Templates\Extensions") | Out-Null
    Copy-Item -Path "$PlayniteDir\Templates\Extensions\*.txt" -Destination "$hostDir\Templates\Extensions" -Force
    Push-Location -LiteralPath $hostDir
    try {
        & .\Toolbox.exe pack $build $dist
        if ($LASTEXITCODE -ne 0) { throw 'Playnite Toolbox failed' }
    } finally { Pop-Location }
    if ($Test) { & "$PSScriptRoot\Tests\Run.ps1" -HostDir $hostDir -BuildDir $build -Compiler $compiler }
} finally { Pop-Location }