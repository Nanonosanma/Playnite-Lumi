param([string]$HostDir,[string]$BuildDir,[string]$Compiler)
$ErrorActionPreference='Stop'
$fx="${env:ProgramFiles(x86)}\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.6.2"
$refs=@('mscorlib','System','System.Core','WindowsBase','System.Drawing','PresentationCore','System.Xml','System.Xml.Linq','System.Xaml','PresentationFramework')|ForEach-Object { '/r:'+ $fx+'\'+$_+'.dll' }
$refs+=@('Lumi','Playnite.SDK','Playnite','LiteDB')|ForEach-Object { '/r:'+ $HostDir+'\'+$_+'.dll' }
Copy-Item -LiteralPath "$BuildDir\Lumi.dll","$BuildDir\icon.png" -Destination $HostDir -Force
Copy-Item -LiteralPath "$BuildDir\Engines" -Destination $HostDir -Recurse -Force
Copy-Item -LiteralPath "$HostDir\Playnite.DesktopApp.exe.config" -Destination "$HostDir\Lumi.Tests.exe.config" -Force
& $Compiler "/out:$HostDir\Lumi.Tests.exe" /nologo /nostdlib /noconfig /platform:x86 /target:exe /codepage:65001 @refs "$PSScriptRoot\Check.cs"
if ($LASTEXITCODE) {throw 'Test compile failed'}
# All fixtures and the test database are generated under the test host, never under AppData.
$sample=Join-Path $HostDir 'sample'
[IO.Directory]::CreateDirectory($sample) | Out-Null
Add-Type -AssemblyName System.Drawing
foreach($name in 'c2.jpg','cover.jpg','art.jpg','bg2.jpg','t2.png'){
    $w=600; $h=900
    if ($name -in 'art.jpg','bg2.jpg'){ $w=1920; $h=1080 }
    if ($name -eq 't2.png'){ $w=150; $h=225 }
    $img=[Drawing.Bitmap]::new($w,$h,[Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g=[Drawing.Graphics]::FromImage($img)
    try {
        if ($name -eq 't2.png'){$g.Clear([Drawing.Color]::Transparent)}else{$g.Clear([Drawing.Color]::DarkSlateBlue)}
        $g.FillEllipse([Drawing.Brushes]::Aquamarine,10,10,$w-20,$h-20)
        $g.DrawLine([Drawing.Pens]::DarkCyan,0,0,$w,$h)
        if ($name -eq 't2.png') { $img.Save("$sample\$name",[Drawing.Imaging.ImageFormat]::Png) }
        else { $img.Save("$sample\$name",[Drawing.Imaging.ImageFormat]::Jpeg) }
    } finally { $g.Dispose(); $img.Dispose() }
}
& "$HostDir\Lumi.Tests.exe" $sample full
if($LASTEXITCODE -ne 0){ throw 'Integration tests failed' }
