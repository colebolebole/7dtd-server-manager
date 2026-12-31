# Drives the real window against the fake server made by setup-fake.ps1.
param([Parameter(Mandatory)][string]$Work)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type 'using System;using System.Runtime.InteropServices;public class Win{[DllImport("user32.dll")]public static extern bool PostMessage(IntPtr h,int m,IntPtr w,IntPtr l);}'
$A = [Windows.Automation.AutomationElement]; $T = [Windows.Automation.TreeScope]
$exe = "$PSScriptRoot\..\ServerManager.exe"; $srv = "$Work\server"; $data = "$Work\uidata"
New-Item -ItemType Directory -Force $data | Out-Null
[IO.File]::WriteAllLines("$data\settings.txt", [string[]]("backupRoot=$Work\uibackups", 'autoRestart=true'))
$script:fail = 0
function Test-That($n, $ok) { if ($ok) { "PASS  $n" } else { "FAIL  $n"; $script:fail++ } }
function Wait-For([scriptblock]$f, $s = 12) { $e = (Get-Date).AddSeconds($s); while ((Get-Date) -lt $e) { $r = & $f; if ($r) { return $r }; Start-Sleep -Milliseconds 250 } }
function Get-ById($id) { $win.FindFirst($T::Descendants, (New-Object Windows.Automation.PropertyCondition $A::AutomationIdProperty, $id)) }
function Get-ByName($root, $n) { $root.FindFirst($T::Descendants, (New-Object Windows.Automation.PropertyCondition $A::NameProperty, $n)) }
function Invoke-Element($e) { $e.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Select-Tab($n) { (Get-ByName $win $n).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 600 }
function Set-Text($e, $v) { $e.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($v) }
function Confirm-Dialog {
    $c = New-Object Windows.Automation.PropertyCondition $A::ClassNameProperty, '#32770'
    $d = Wait-For { $win.FindFirst($T::Descendants, $c) } 8
    if (!$d) { throw 'expected a dialog' }
    $text = ($d.FindAll($T::Descendants, [Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }) -join ' '
    $ok = $d.FindAll($T::Descendants, [Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.ClassName -eq 'Button' -and $_.Current.Name -eq 'OK' } | Select-Object -First 1
    [void][Win]::PostMessage([IntPtr]$ok.Current.NativeWindowHandle, 0xF5, [IntPtr]::Zero, [IntPtr]::Zero); $text
}
function State { (Get-ById 'StateText').Current.Name }
function Fake { Get-Process 7DaysToDieServer -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq "$srv\7DaysToDieServer.exe" } }

$app = Start-Process $exe "--server `"$srv`" --data `"$data`" --map-file `"$Work\from-window.png`"" -PassThru
try {
    $win = Wait-For { $A::RootElement.FindFirst($T::Children, (New-Object Windows.Automation.PropertyCondition $A::ProcessIdProperty, $app.Id)) }
    Test-That 'shows Stopped' (Wait-For { (State) -eq 'Stopped' })
    Invoke-Element (Get-ById 'StartBtn')
    Test-That 'warns about no password before starting' ((Confirm-Dialog) -match 'no password')
    Test-That 'reaches Running' (Wait-For { (State) -eq 'Running' })
    Test-That 'connects for commands' (Wait-For { (Get-ById 'SendBtn') -or (Get-ById 'SaveWorldBtn').Current.IsEnabled })

    Select-Tab 'Console'
    Set-Text (Get-ById 'CommandBox') 'version'
    Test-That 'send button on' (Wait-For { (Get-ById 'SendBtn').Current.IsEnabled })
    Invoke-Element (Get-ById 'SendBtn')
    Test-That 'console shows the reply' (Wait-For { (Get-ById 'ConsoleBox').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -match 'ok: version' })

    Select-Tab 'Players'
    Test-That 'lists players' (Wait-For { Get-ByName $win 'Mara, the Builder' })
    Test-That 'lists bans' (Wait-For { Get-ByName $win 'Griefer' })

    Select-Tab 'Admins'
    Test-That 'lists admins' (Wait-For { Get-ByName $win 'Steam_76561190000000001' })
    Set-Text (Get-ById 'AdminId') 'https://steamcommunity.com/profiles/76561198000000005'
    Set-Text (Get-ById 'AdminName') 'Nova'
    Invoke-Element (Get-ById 'AddAdminBtn')
    Test-That 'adds an admin while running' (Wait-For { (Get-ById 'AdminStatus').Current.Name -eq 'Nova is now an admin with level 0.' })
    Test-That 'uses the server command for it' ((Get-Content "$srv\commands.txt") -contains 'admin add Steam_76561198000000005 0 "Nova"')

    Select-Tab 'Map'
    Test-That 'map loads' (Wait-For { (Get-ById 'MapSave').Current.IsEnabled } 30)
    Test-That 'picks the world the server uses' ((Get-ById 'MapWorld').GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()[0].Current.Name -eq 'Navezgane')
    Invoke-Element (Get-ById 'MapIn')
    Test-That 'shows the image size' ((Get-ById 'MapSaveNote').Current.Name -match '^8192 x 8192 pixels')
    Invoke-Element (Get-ById 'MapSave')
    Test-That 'saves a map image' (Wait-For { (Get-ById 'MapSaveNote').Current.Name -match '^Saved from-window.png' } 40)

    $live = Get-ById 'MapLive'
    $live.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Test-That 'live map shows the game time' (Wait-For { (Get-ById 'MapClock').Current.Name -eq 'Day 7, 14:32' })
    $n = @(Get-Content "$srv\commands.txt" | Where-Object { $_ -eq 'le' }).Count
    Start-Sleep 7
    $n = @(Get-Content "$srv\commands.txt" | Where-Object { $_ -eq 'le' }).Count - $n
    Test-That "live map keeps updating ($n times in 7 seconds)" ($n -ge 2 -and $n -le 5)
    Select-Tab 'Overview'
    Start-Sleep 2
    $n = (Get-Content "$srv\commands.txt").Count
    Start-Sleep 5
    Test-That 'live updates stop on other tabs' ((Get-Content "$srv\commands.txt").Count -eq $n)

    Select-Tab 'Worlds'
    Test-That 'lists worlds' (Wait-For { Get-ByName $win '512 x 512' })
    Set-Text (Get-ById 'NewSeed') 'ui seed'
    Set-Text (Get-ById 'NewName') 'Made Here'
    (Get-ById 'NewUse').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Invoke-Element (Get-ById 'MakeWorldBtn')
    Test-That 'button becomes Cancel' (Wait-For { (Get-ById 'MakeWorldBtn').Current.Name -eq 'Cancel' } 5)
    Test-That 'creates a world and puts it in use' (Wait-For { (Get-ById 'MakeStatus').Current.Name -match '^Made Made Here\. The server will use it' } 30)
    Test-That 'config points at the new world' ([IO.File]::ReadAllText("$srv\serverconfig.xml") -match 'name="GameWorld"\s+value="Made Here"')
    Test-That 'server kept running meanwhile' ((State) -eq 'Running')

    Select-Tab 'Settings'
    Set-Text (Get-ByName $win 'ServerPassword') 'test pass'
    Invoke-Element (Get-ById 'SaveCfgBtn')
    Test-That 'saves a setting' (Wait-For { [IO.File]::ReadAllText("$srv\serverconfig.xml") -match 'name="ServerPassword"\s+value="test pass"' })

    Select-Tab 'Backups'
    Invoke-Element (Get-ById 'BackupBtn')
    Test-That 'makes a backup' (Wait-For { Get-ChildItem "$Work\uibackups\manual_*.zip" -ErrorAction SilentlyContinue } 20)

    $old = (Fake).Id
    Select-Tab 'Console'
    Wait-For { (Get-ById 'SendBtn').Current.IsEnabled } | Out-Null
    Set-Text (Get-ById 'CommandBox') 'crash'
    Invoke-Element (Get-ById 'SendBtn')
    Test-That 'restarts after a crash' (Wait-For { $p = Fake; $p -and $p.Id -ne $old } 15)
    Test-That 'running again' (Wait-For { (State) -eq 'Running' })

    Select-Tab 'Overview'
    Wait-For { (Get-ById 'SaveWorldBtn').Current.IsEnabled } | Out-Null
    Invoke-Element (Get-ById 'StopBtn')
    Confirm-Dialog | Out-Null
    Test-That 'stops cleanly and stays stopped' ((Wait-For { !(Fake) } 20) -and (Wait-For { (State) -eq 'Stopped' }) -and !(Start-Sleep 3) -and !(Fake))
    Select-Tab 'Admins'
    $row = Wait-For { Get-ByName $win 'Steam_76561198000000005' }
    $w = [Windows.Automation.TreeWalker]::ControlViewWalker; while ($row.Current.ControlType -ne [Windows.Automation.ControlType]::DataItem) { $row = $w.GetParent($row) }
    $row.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Element (Get-ById 'RemoveAdminBtn')
    Confirm-Dialog | Out-Null
    Test-That 'removes an admin while stopped' (Wait-For { (Get-ById 'AdminStatus').Current.Name -eq 'Nova is no longer an admin.' })
    $x = [IO.File]::ReadAllText("$srv\userdata\Saves\serveradmin.xml")
    Test-That 'leaves the other admins and bans alone' ($x -notmatch 'Nova' -and $x -match 'Mara' -and $x -match 'Griefer')
    Test-That 'saved the world first' ((Get-Content "$srv\commands.txt" -Tail 6) -contains 'saveworld')
}
finally {
    if (!$app.HasExited) { Stop-Process -Id $app.Id }
    Fake | ForEach-Object { Stop-Process -Id $_.Id }
}
"$script:fail failed"
exit $script:fail
