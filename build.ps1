# Builds ServerManager.exe with the C# compiler that ships with Windows.
$ErrorActionPreference = 'Stop'
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$out = "$PSScriptRoot\ServerManager.exe"
& "$fw\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:$out" `
    "/resource:$PSScriptRoot\src\MainWindow.xaml,MainWindow.xaml" `
    "/reference:$fw\WPF\PresentationFramework.dll" "/reference:$fw\WPF\PresentationCore.dll" "/reference:$fw\WPF\WindowsBase.dll" `
    "/reference:$fw\WPF\UIAutomationTypes.dll" /reference:System.Xaml.dll /reference:System.Xml.dll /reference:System.Windows.Forms.dll `
    /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll `
    "$PSScriptRoot\src\Core.cs" "$PSScriptRoot\src\Map.cs" "$PSScriptRoot\src\MapTab.cs" "$PSScriptRoot\src\Worlds.cs" "$PSScriptRoot\src\WorldsTab.cs" "$PSScriptRoot\src\AdminsTab.cs" "$PSScriptRoot\src\App.cs"
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
"Built $out"
