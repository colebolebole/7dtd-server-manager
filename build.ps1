# Builds ServerManager.exe with the C# compiler that ships with Windows.
$ErrorActionPreference = 'Stop'
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$out = "$PSScriptRoot\ServerManager.exe"
$web = Get-ChildItem "$PSScriptRoot\src\web" -File | ForEach-Object { "/resource:$($_.FullName),web.$($_.Name)" }
$src = Get-ChildItem "$PSScriptRoot\src\*.cs" | ForEach-Object FullName
& "$fw\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:$out" `
    "/resource:$PSScriptRoot\src\MainWindow.xaml,MainWindow.xaml" $web `
    "/reference:$fw\WPF\PresentationFramework.dll" "/reference:$fw\WPF\PresentationCore.dll" "/reference:$fw\WPF\WindowsBase.dll" `
    "/reference:$fw\WPF\UIAutomationTypes.dll" /reference:System.Xaml.dll /reference:System.Xml.dll /reference:System.Windows.Forms.dll `
    /reference:System.Web.Extensions.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll $src
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
"Built $out"
