# Makes a throwaway server folder with the fake server and copies of real config files.
param([Parameter(Mandatory)][string]$Work, [Parameter(Mandatory)][string]$ConfigFrom, [int]$Port = 18081)
$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$srv = "$Work\server"
New-Item -ItemType Directory -Force "$srv\Mods\0_TFP_Harmony", "$srv\Mods\TFP_CommandExtensions", "$srv\userdata\Saves\Navezgane\MyGame" | Out-Null
& $csc /nologo "/out:$srv\7DaysToDieServer.exe" /reference:System.Xml.dll "$PSScriptRoot\FakeServer.cs"; if ($LASTEXITCODE) { throw 'fake server build failed' }
& $csc /nologo "/out:$Work\CoreTests.exe" /reference:System.Xml.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "$PSScriptRoot\CoreTests.cs" "$PSScriptRoot\..\src\Core.cs"
if ($LASTEXITCODE) { throw 'test build failed' }
$wpf = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\WPF"
& $csc /nologo /platform:x64 "/out:$Work\MapTests.exe" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\WindowsBase.dll" /reference:System.Xaml.dll /reference:System.Xml.dll `
    /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "$PSScriptRoot\MapTests.cs" "$PSScriptRoot\..\src\Core.cs" "$PSScriptRoot\..\src\Map.cs" "$PSScriptRoot\..\src\MapEdits.cs"
if ($LASTEXITCODE) { throw 'map test build failed' }
& $csc /nologo /platform:x64 "/out:$Work\WorldTests.exe" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\WindowsBase.dll" /reference:System.Xaml.dll /reference:System.Xml.dll `
    /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "$PSScriptRoot\WorldTests.cs" "$PSScriptRoot\..\src\Core.cs" "$PSScriptRoot\..\src\Map.cs" "$PSScriptRoot\..\src\MapEdits.cs" "$PSScriptRoot\..\src\Worlds.cs"
if ($LASTEXITCODE) { throw 'world test build failed' }
& $csc /nologo /platform:x64 "/out:$Work\WebTests.exe" /reference:System.Xml.dll /reference:System.Web.Extensions.dll `
    /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "$PSScriptRoot\WebTests.cs" "$PSScriptRoot\..\src\Core.cs" "$PSScriptRoot\..\src\MapEdits.cs" "$PSScriptRoot\..\src\WebServer.cs"
if ($LASTEXITCODE) { throw 'web test build failed' }
& "$Work\MapTests.exe" make $srv
if ($LASTEXITCODE) { throw 'could not make the test world' }
Copy-Item "$ConfigFrom\serverconfig.xml" $srv
foreach ($m in '0_TFP_Harmony', 'TFP_CommandExtensions') { Copy-Item "$ConfigFrom\Mods\$m\ModInfo.xml" "$srv\Mods\$m" }
$c = [IO.File]::ReadAllText("$srv\serverconfig.xml")
$c = $c -replace '(name="TelnetPort"\s+value=")\d+', "`${1}$Port" -replace '(name="ServerPassword"\s+value=")[^"]*', '${1}'
# Same starting point whatever the real server is set to.
foreach ($k in @{ ServerName = 'My Game Host'; ServerVisibility = '2'; ServerPort = '26900'; GameWorld = 'Navezgane'; GameName = 'MyGame'; EACEnabled = 'false'; TelnetPassword = ''; TelnetEnabled = 'true' }.GetEnumerator()) {
    $c = $c -replace "(name=`"$($k.Key)`"\s+value=`")[^`"]*", "`${1}$($k.Value)"
}
[IO.File]::WriteAllText("$srv\platform.cfg", "platform=Steam`r`ncrossplatform=NONE`r`nbackendplatform=Kraken`r`nserverplatforms=Steam,LAN`r`n")
[IO.File]::WriteAllText("$srv\serverconfig.xml", $c, (New-Object Text.UTF8Encoding $false))
[IO.File]::WriteAllText("$srv\fakeport.txt", "$Port")
[IO.File]::WriteAllText("$srv\userdata\Saves\Navezgane\MyGame\region.7rg", 'original save')
[IO.File]::WriteAllText("$srv\userdata\Saves\serveradmin.xml", '<adminTools><users><user platform="Steam" userid="76561190000000001" name="Mara" permission_level="0" /></users><blacklist><blacklisted platform="Steam" userid="76561190000000009" name="Griefer" unbandate="2027-01-07 12:00:00" reason="Griefing" /></blacklist></adminTools>')
