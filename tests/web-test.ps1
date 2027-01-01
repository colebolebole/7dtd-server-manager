# Checks deleting mods in the window, then the Web tab and what the web server answers. Uses the files made by setup-fake.ps1.
param([Parameter(Mandatory)][string]$Work)
. "$PSScriptRoot\ui-common.ps1"

$app = Start-Process $exe "--server `"$srv`" --data `"$data`"" -PassThru
try {
    $win = Wait-For { $A::RootElement.FindFirst($T::Children, (New-Object Windows.Automation.PropertyCondition $A::ProcessIdProperty, $app.Id)) }
    Wait-For { (State) -eq 'Stopped' } | Out-Null
    Select-Tab 'Mods'
    $row = Wait-For { Get-ByName $win 'Server Command Extensions' }
    $w = [Windows.Automation.TreeWalker]::ControlViewWalker; while ($row.Current.ControlType -ne [Windows.Automation.ControlType]::DataItem) { $row = $w.GetParent($row) }
    $row.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Element (Get-ById 'DeleteModBtn')
    Test-That 'says a game mod comes with the game' ((Confirm-Dialog) -match 'comes with the game')
    Test-That 'deletes a mod' (Wait-For { !(Test-Path "$srv\Mods\TFP_CommandExtensions") })
    Test-That 'leaves the other mod' (Test-Path "$srv\Mods\0_TFP_Harmony\ModInfo.xml")

    Select-Tab 'Web'
    Set-Text (Get-ById 'WebPort') '18091'
    (Get-ById 'WebOn').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    $box = Get-ById 'WebMap'
    $box.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand(); Start-Sleep -Milliseconds 300
    (Get-ByName $box 'Anyone on this network').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $box.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
    $other = New-Object Net.Sockets.TcpListener ([Net.IPAddress]::Any), 18091
    $other.Start()
    try {
        Invoke-Element (Get-ById 'SaveWebBtn')
        Test-That 'says the port is in use' (Wait-For { (Get-ById 'WebStatus').Current.Name -match '^Off\. Port 18091 is in use\.' })
        Test-That 'remembers the choice anyway' ((Get-Content "$data\settings.txt") -contains 'webOn=true')
    }
    finally { $other.Stop() }
    Test-That 'web panel turns on when the port is free' (Wait-For { (Get-ById 'WebStatus').Current.Name -eq 'On' })

    $url = 'http://localhost:18091'
    $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    function Get-Web($p) { Invoke-RestMethod "$url$p" -WebSession $session }
    function Send-Web($p, $b) { Invoke-RestMethod "$url$p" -Method Post -Headers @{ 'X-Panel' = '1' } -Body ($b | ConvertTo-Json) -WebSession $session }
    function Get-Status([scriptblock]$f) { try { & $f | Out-Null; 200 } catch { [int]$_.Exception.Response.StatusCode } }
    Test-That 'panel is closed to visitors' ((Get-Status { Get-Web '/api/state' }) -eq 401 -and (Get-Status { Get-Web '/api/users' }) -eq 401)
    $seen = Wait-For { $i = Get-Web '/api/map/info'; if (!$i.loading) { $i } } 30
    Test-That 'visitors see the map, but cannot edit it' (@($seen.places).Count -eq 2 -and !$seen.edit -and !$seen.places[0].key -and (Get-Status { Send-Web '/api/map/edit' @{ action = 'deleteMarker'; world = 'Navezgane'; id = 'x' } }) -eq 401)
    Test-That 'visitors are not told where players are' (!$seen.people -and !(Get-Web '/api/map/live').players -and !(Get-Web '/api/map/live').claims)
    $code = (Get-ById 'WebCode').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    Test-That 'first account needs the code from the app' ((Get-Status { Send-Web '/api/setup' @{ code = 'AAAA-AAAA'; name = 'Boss'; password = 'test password' } }) -eq 400)
    Send-Web '/api/setup' @{ code = $code; name = 'Boss'; password = 'test password' } | Out-Null
    Test-That 'first account is an Admin' ((Get-Web '/api/me').role -eq 3)
    Test-That 'server passwords are never sent' (@((Get-Web '/api/config') | Where-Object { $_.secret -and $_.value }).Count -eq 0)
    Send-Web '/api/map/edit' @{ action = 'marker'; world = 'Navezgane'; name = 'Hidden base'; icon = 'home'; color = '#4CD07D'; secret = $true; u = 100; v = 100 } | Out-Null
    Send-Web '/api/map/edit' @{ action = 'marker'; world = 'Navezgane'; name = 'Meeting point'; icon = 'flag'; color = '#FFFFFF'; u = 200; v = 200 } | Out-Null
    $tower = (Get-Web '/api/map/info').places | Where-Object { $_.name -eq 'Big tower' }
    Send-Web '/api/map/edit' @{ action = 'place'; world = 'Navezgane'; key = $tower.key; hidden = $true } | Out-Null
    $mine = Get-Web '/api/map/info'; $theirs = Invoke-RestMethod "$url/api/map/info"
    Test-That 'private markers and hidden places are kept from visitors' (@($mine.markers).Count -eq 2 -and @($theirs.markers).Count -eq 1 -and $theirs.markers[0].name -eq 'Meeting point' -and @($mine.places).Count -eq 2 -and @($theirs.places).Count -eq 1)
    Send-Web '/api/users' @{ action = 'add'; name = 'Mod'; password = 'test password'; role = 1 } | Out-Null
    Send-Web '/api/users' @{ action = 'add'; name = 'Manny'; password = 'test password'; role = 2 } | Out-Null
    $boss = $session; $before = (Get-Web '/api/map/info').markers
    foreach ($name in 'Mod', 'Manny') {
        $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
        Send-Web '/api/login' @{ name = $name; password = 'test password' } | Out-Null
        $i = Get-Web '/api/map/info'
        Test-That "$name cannot add, change or delete markers" ($i.edit -and !$i.mark -and
            (Get-Status { Send-Web '/api/map/edit' @{ action = 'marker'; world = 'Navezgane'; name = 'Nope'; icon = 'pin'; u = 50; v = 50 } }) -eq 403 -and
            (Get-Status { Send-Web '/api/map/edit' @{ action = 'marker'; world = 'Navezgane'; id = $before[0].id; name = 'Nope'; icon = 'pin'; u = 50; v = 50 } }) -eq 403 -and
            (Get-Status { Send-Web '/api/map/edit' @{ action = 'deleteMarker'; world = 'Navezgane'; id = $before[0].id } }) -eq 403)
    }
    $session = $boss; $after = Get-Web '/api/map/info'
    Test-That 'Admins can, and the markers are untouched' ($after.mark -and ($after.markers | ConvertTo-Json) -eq ($before | ConvertTo-Json))
    Test-That 'setup code goes away in the app' (Wait-For { !(Get-ById 'WebCode') -or (Get-ById 'WebCode').Current.IsOffscreen })
    (Get-ById 'WebOn').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Invoke-Element (Get-ById 'SaveWebBtn')
    Test-That 'web panel turns off' (Wait-For { (Get-ById 'WebStatus').Current.Name -eq 'Off' -and !(Get-NetTCPConnection -LocalPort 18091 -State Listen -ErrorAction SilentlyContinue) })
}
finally { if (!$app.HasExited) { Stop-Process -Id $app.Id } }
"$script:fail failed"
exit $script:fail
