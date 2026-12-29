$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
Add-Type -Path (Get-ChildItem windows/CodexAccountSwitcher.Core/bin/Release -Filter CodexAccountSwitcher.Core.dll -Recurse|Select-Object -First 1).FullName
$check=[CodexAccountSwitcher.Core.WorkspaceConflict]
$d=(New-Item -Type Directory (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString()))).FullName
$from=[guid]::NewGuid()
$to=[guid]::NewGuid()
$saved=(New-Item -Type Directory "$d/accounts/$($to.ToString().ToUpperInvariant())").FullName
$email='fixture@example.invalid'
function Write-FixtureMetadata($folder,$origin,$selected,$mail){
 $claims=@{email=$mail;'https://api.openai.com/auth'=@{chatgpt_account_id=$origin}}|ConvertTo-Json
 $data=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($claims)).TrimEnd('=')
 @{tokens=@{id_token="fixture.$data.invalid";account_id=$selected}}|ConvertTo-Json|Set-Content "$folder/auth.json"
}
@{accounts=@(@{id=$from;email=$email;accountID='a'},@{id=$to;email=$email;accountID='b'})}|ConvertTo-Json|Set-Content "$d/accounts.json"
Write-FixtureMetadata $d a b $email
Write-FixtureMetadata $saved b b $email
$before=(Get-FileHash "$saved/auth.json").Hash
$hint=$check::Inspect($d,$d)
if($hint.Origin -ne $from -or $hint.Destination -ne $to -or (Get-FileHash "$saved/auth.json").Hash -ne $before){throw 'Independent login'}
Write-FixtureMetadata $saved a b $email
if($check::Inspect($d,$d)){throw 'Same login'}
Write-FixtureMetadata $saved b b 'other@example.invalid'
if($check::Inspect($d,$d)){throw 'Cross-user match'}
Write-FixtureMetadata $saved b b $email
Write-FixtureMetadata $d a a $email
if($check::Inspect($d,$d)){throw 'Recovery'}
Set-Content "$d/auth.json" '{'
if($check::Inspect($d,$d)){throw 'Incomplete write'}
if(!$check::Matches("Codex switched workspace inside another account's sign-in, but Switcher already has a separate sign-in saved for this workspace.") -or $check::Matches('network error')){throw 'Error selection'}
function Test-ConfirmedSnapshot($id,$confirmed,$busy,$reverted){
 $raw=@{accounts=@(@{profile=@{id=$from;displayName='a';provider='codex'};workspaceReverted=$reverted});activeAccountID=$id;activeIdentityConfirmed=$confirmed;isMutating=$busy}|ConvertTo-Json -Depth 6
 $snapshot=[Text.Json.JsonSerializer]::Deserialize($raw,[CodexAccountSwitcher.Core.AccountSnapshot],[CodexAccountSwitcher.Core.AccountSnapshot]::JsonOptions)
 return $check::Confirmed($snapshot)
}
if(!(Test-ConfirmedSnapshot $from $true $false $false)){throw 'Confirmed'}
if((Test-ConfirmedSnapshot $from $false $false $false) -or (Test-ConfirmedSnapshot $to $true $false $false) -or (Test-ConfirmedSnapshot $from $true $true $false) -or (Test-ConfirmedSnapshot $from $true $false $true)){throw 'Premature clear'}
'PASS conflict, read-only, same login, wrong user, recovery, malformed, error selection, confirmed, unconfirmed, missing, busy, reverted'
