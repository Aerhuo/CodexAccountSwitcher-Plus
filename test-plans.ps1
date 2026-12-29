$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
Add-Type -Path (Get-ChildItem windows/CodexAccountSwitcher.Core/bin/Release -Filter CodexAccountSwitcher.Core.dll -Recurse|Select-Object -First 1).FullName
@(
@("pro","plus","Pro"),
@("prolite","pro","Pro Lite"),
@("pro_max","plus","Pro Max"),
@("pro","promax","Pro Max"),
@("self_serve_business_prolite","team","Business 高级席位"),
@("team","self_serve_business_prolite","Business 高级席位"),
@("self_serve_business_usage_based","team","Business 按量计费"),
@("team","pro","Business"),
@("team","team","Business"),
@("free","pro","Free"),
@("","plus","Plus"),
@("unknown","",""),
@("edu_pro","team","Edu Pro")
)|ForEach-Object {
 $r=[CodexAccountSwitcher.Core.PlanLabel]::Resolve([string[]]@($_[0],$_[1]))
 if($r -cne $_[2] -or [CodexAccountSwitcher.Core.PlanLabel]::Resolve([string[]]@($r)) -cne $r){throw "Unexpected plan $_ -> $r"}
}
'PASS 13 plan cases'
