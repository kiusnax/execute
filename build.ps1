param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist\windows-native'),
    [switch]$SmokeTest
)

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    throw '64-bit Windows with .NET Framework 4.8 is required.'
}

function Write-PngIcon([byte[]]$Png, [string]$Destination) {
    # An ICO can contain a PNG image as its icon data.
    $widthBytes = [byte[]]$Png[16..19]
    $heightBytes = [byte[]]$Png[20..23]
    [Array]::Reverse($widthBytes)
    [Array]::Reverse($heightBytes)
    $width = [BitConverter]::ToUInt32($widthBytes, 0)
    $height = [BitConverter]::ToUInt32($heightBytes, 0)
    if ($width -lt 1 -or $height -lt 1 -or $width -gt 256 -or $height -gt 256) {
        throw 'A PNG used as the icon must be at most 256 x 256 pixels.'
    }
    $writer = [IO.BinaryWriter]::new([IO.File]::Open($Destination, [IO.FileMode]::CreateNew))
    try {
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]1)
        $writer.Write([byte]($width % 256))
        $writer.Write([byte]($height % 256))
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$Png.Length)
        $writer.Write([uint32]22)
        $writer.Write($Png)
    }
    finally { $writer.Dispose() }
}

$source = Join-Path $PSScriptRoot 'native'
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$output = Join-Path $OutputDirectory 'CmdMultiTask.exe'
$iconSource = Join-Path $PSScriptRoot 'assets\app-icon.png'
$iconBytes = [IO.File]::ReadAllBytes($iconSource)
if ($iconBytes.Length -lt 24 -or [BitConverter]::ToString($iconBytes, 0, 8) -ne '89-50-4E-47-0D-0A-1A-0A') {
    throw 'assets/app-icon.png must be a valid PNG.'
}
$icon = Join-Path ([IO.Path]::GetTempPath()) ('CmdMultiTask-icon-' + [guid]::NewGuid() + '.ico')
try {
    Write-PngIcon -Png $iconBytes -Destination $icon
    $arguments = @('/nologo', '/codepage:65001', '/platform:anycpu', '/optimize+', '/warnaserror+',
        "/win32manifest:$source\app.manifest", "/win32icon:$icon", "/resource:$icon,App.ico",
        "/resource:$source\MainWindow.xaml,MainWindow.xaml",
        "/resource:$source\TaskDialog.xaml,TaskDialog.xaml",
        "/resource:$source\UiStyles.xaml,UiStyles.xaml",
        "/resource:$source\AppPrompt.xaml,AppPrompt.xaml")
    foreach ($name in 'WindowsBase', 'PresentationCore', 'PresentationFramework', 'System.Xaml') {
        $reference = Join-Path $framework "WPF\$name.dll"
        if (-not (Test-Path -LiteralPath $reference)) { $reference = Join-Path $framework "$name.dll" }
        $arguments += "/reference:$reference"
    }
    foreach ($name in 'System.Runtime.Serialization', 'System.Windows.Forms', 'System.Drawing', 'System.Xml') {
        $arguments += "/reference:$framework\$name.dll"
    }
    $files = @(Get-ChildItem -LiteralPath $source -Filter '*.cs' | ForEach-Object FullName)
    & $compiler '/target:winexe' "/out:$output" @arguments @files
    if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)." }
    Get-Item -LiteralPath $output

    if ($SmokeTest) {
        $temporary = Join-Path ([IO.Path]::GetTempPath()) ('CmdMultiTask-tests-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $temporary | Out-Null
        $test = Join-Path $temporary 'Smoke.exe'
        try {
            & $compiler '/target:exe' '/main:CmdMultiTask.Smoke' "/out:$test" @arguments @files "$PSScriptRoot\tests\Smoke.cs"
            if ($LASTEXITCODE -ne 0) { throw 'Test compiler failed.' }
            & $test $output $temporary
            if ($LASTEXITCODE -ne 0) { throw 'Smoke tests failed.' }
        }
        finally {
            foreach ($file in 'Smoke.exe', 'config.json') {
                $path = Join-Path $temporary $file
                if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
            }
            Remove-Item -LiteralPath $temporary
        }
    }
}
finally {
    if (Test-Path -LiteralPath $icon) { Remove-Item -LiteralPath $icon }
}
