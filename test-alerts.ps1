$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
Add-Type -Path (Get-ChildItem windows/CodexAccountSwitcher.Core/bin/Release -Filter CodexAccountSwitcher.Core.dll -Recurse|Select-Object -First 1).FullName
$w=[CodexAccountSwitcher.Core.QuotaWarnings]::new()
$a=[guid]::NewGuid()
$b=[guid]::NewGuid()
$n=[DateTimeOffset]::UtcNow
$r=$n.AddHours(1)
function Assert-Stage($value,$expected,$name){if($value -ne $expected){throw "$name expected $expected got $value"}; "PASS $name"}
Assert-Stage ($w.Check($a,300,3,$r,$n)) 0 disabled
$w.Configure(5)
Assert-Stage ($w.Check($a,300,11,$r,$n)) 0 normal
Assert-Stage ($w.Check($a,300,10,$r,$n)) 1 early
Assert-Stage ($w.Check($a,300,7,$r,$n)) 0 duplicate
Assert-Stage ($w.Check($a,300,5,$r,$n)) 2 threshold
Assert-Stage ($w.Check($a,300,0,$r,$n)) 0 exhausted
Assert-Stage ($w.Check($a,10080,4,$r,$n)) 2 weekly
Assert-Stage ($w.Check($b,300,5,$r,$n)) 2 separate
Assert-Stage ($w.Check($a,300,3,$r,$r)) 0 stale
Assert-Stage ($w.Check($a,300,8,$r.AddHours(5),$r)) 1 reset
Assert-Stage ($w.Check($a,43200,9,$null,$n)) 1 single
Assert-Stage ([CodexAccountSwitcher.Core.QuotaWarnings]::Seconds($true,12,5,0)) 8 fast
Assert-Stage ([CodexAccountSwitcher.Core.QuotaWarnings]::Seconds($true,90,5,0)) 20 active
Assert-Stage ([CodexAccountSwitcher.Core.QuotaWarnings]::Seconds($false,90,5,0)) 90 idle
Assert-Stage ([CodexAccountSwitcher.Core.QuotaWarnings]::Seconds($true,12,5,4)) 120 backoff
