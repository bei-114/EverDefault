$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true' -or $env:EVERDEFAULT_RUNNER -ne 'github-hosted') { throw "Hosted runner required" }
$profileName = 'EdLab' + [guid]::NewGuid().ToString('N').Substring(0,8)
$credential = [pscredential]::new("$env:COMPUTERNAME\$profileName", (ConvertTo-SecureString ('A1!'+[guid]::NewGuid().ToString('N')) -AsPlainText -Force))
$lab=Join-Path $env:PUBLIC $profileName
New-Item -Path $lab -ItemType Directory | Out-Null
Copy-Item -Recurse -LiteralPath 'Smoke/bin/Release/net10.0-windows' -Destination "$lab/probe"
Copy-Item -Recurse -LiteralPath 'upstream/src/EverDefault.Service/bin/Release/net48' -Destination "$lab/old"
Copy-Item -Recurse -LiteralPath 'integration/LegacySandbox/bin/Release/net48' -Destination "$lab/fixture"
Copy-Item -Recurse -LiteralPath 'artifacts/pair' -Destination "$lab/next"
$task=@'
$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
$me = [Security.Principal.WindowsIdentity]::GetCurrent()
$own = (Get-ItemProperty -LiteralPath ("HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + $me.User.Value) -Name ProfileImagePath).ProfileImagePath
if (!(Split-Path $own -Leaf).StartsWith("EdLab")) { throw 'Expected a fresh local test profile' }
$env:USERPROFILE=$own
$env:LOCALAPPDATA=Join-Path $own 'AppData\Local'
$env:APPDATA=Join-Path $own 'AppData\Roaming'
$env:TEMP=Join-Path $env:LOCALAPPDATA 'Temp'
$env:TMP=$env:TEMP
New-Item -ItemType Directory -Path $env:TEMP -Force | Out-Null
$admin = [Security.Principal.WindowsPrincipal]::new($me).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
Write-Output "Admin=$admin Interactive=$([Environment]::UserInteractive) Hosted=$env:EVERDEFAULT_RUNNER"
if ($admin -or $me.IsSystem -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Test profile mismatch' }
& .\probe\Next.Smoke.exe --verify-coexistence .\next\EverDefault.Next.exe .\old\EverDefault.Service.exe .\fixture\EverDefault.Service.exe
exit $LASTEXITCODE
'@
Set-Content -LiteralPath "$lab/verify.ps1" -Value $task -Encoding utf8
$account=New-LocalUser -Name $profileName -Password $credential.Password -AccountExpires (Get-Date).AddHours(1)
try {
    $proc=Start-Process -FilePath (Get-Command pwsh.exe).Source -Credential $credential -LoadUserProfile -WorkingDirectory $lab -WindowStyle Hidden -ArgumentList '-NoProfile','-NonInteractive','-File',"$lab\verify.ps1" -PassThru -Wait -RedirectStandardOutput "$lab/results.txt" -RedirectStandardError "$lab/errors.txt"
    Get-Content -LiteralPath "$lab/results.txt","$lab/errors.txt" -Encoding utf8
    if ($proc.ExitCode) { throw "Probe failed $($proc.ExitCode)" }
} finally {
    Remove-LocalUser -SID $account.SID
}
