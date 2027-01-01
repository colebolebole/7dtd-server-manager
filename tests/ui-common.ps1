# Shared by ui-test.ps1 and web-test.ps1. Expects $Work.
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

