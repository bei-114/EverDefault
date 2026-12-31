# Temporary integration check for a disposable, GitHub-hosted Windows machine only.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_REPOSITORY -ne 'bei-114/EverDefault' -or
    $env:GITHUB_REF -ne 'refs/heads/test/isolated-service-roundtrip') { throw 'Hosted test job only' }

if (Get-Service -Name EverDefault -ErrorAction SilentlyContinue) { throw 'Existing service' }
if (Test-Path -LiteralPath "$env:ProgramData\EverDefault") { throw 'Existing data' }
$tag = [Guid]::NewGuid().ToString('N')
$env:ED_HOSTED_SERVICE_CHECK = $tag
$work = Join-Path $env:PUBLIC "EDCheck-$tag"
$account = 'ed' + $tag.Substring(0,10)
$client = Join-Path $work 'EverDefault.HostedSmoke.exe'
$svc = Join-Path $env:GITHUB_WORKSPACE 'src\EverDefault.Service\bin\Release\net48\EverDefault.Service.exe'
$source = Join-Path $env:GITHUB_WORKSPACE 'src\EverDefault.Service\Hosting\WatchDispatch.cs'
$original = [IO.File]::ReadAllText($source)
$needle = 'const int ObservationMilliseconds = 80;'
if (!$original.Contains($needle)) { throw 'Missing timing switch' }
function Invoke-SmokeClient {
    & $client @args
    if ($LASTEXITCODE -ne 0) { throw "Fixture failed, exit $LASTEXITCODE" }
}
function Confirm-SecondaryClient {
    $script:peer.Refresh()
    if ($script:peer.HasExited) { throw "Secondary fixture exited early, exit $($script:peer.ExitCode)" }
}
$registered = $false
$user = $null
$peer = $null
$primary = $null
$first = $null
$runnerSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$runnerEligible = $runnerSid -match '^S-1-5-21-\d+-\d+-\d+-\d+$' -and $runnerSid -notmatch '-(500|501|503|504)$'
function Wait-PrimarySignal($name) {
    for ($i=0; $i -lt 500; $i++) {
        $script:primary.Refresh()
        if ($script:primary.HasExited) { throw "Primary exited early, exit $($script:primary.ExitCode)" }
        try { [IO.File]::Open((Join-Path $script:work $name),'Open','Read','None').Dispose() }
        catch [IO.IOException] { return }
        Start-Sleep -Milliseconds 100
    }
    throw 'Primary signal timed out'
}
try {
    New-Item -ItemType Directory -Path $work | Out-Null
    Copy-Item -Path 'tests\EverDefault.HostedSmoke\bin\Release\net48\*' -Destination $work
    foreach ($file in 'ready','fast.done','fixed.done','primary.ready','fixed.complete','fast.complete') {
        New-Item -ItemType File -Path (Join-Path $work $file) | Out-Null
    }
    Write-Host "SMOKE runner eligible by existing interactive account filter=$runnerEligible"
    $sourceIdentity = if ($runnerEligible) { 'runner' } else { 'temporary' }
    Invoke-SmokeClient seed $tag $sourceIdentity
    # Temporary standard user only. The password stays in memory.
    $password = [Security.SecureString]::new()
    foreach ($ch in ('Aa1!' + [Guid]::NewGuid().ToString('N')).ToCharArray()) { $password.AppendChar($ch) }
    $password.MakeReadOnly()
    $user = New-LocalUser -Name $account -Password $password -Description 'Disposable test profile'
    $creds = [Management.Automation.PSCredential]::new("$env:COMPUTERNAME\$account",$password)
    $peer = Start-Process -FilePath $client -ArgumentList @('peer',$tag) -Credential $creds -LoadUserProfile -WorkingDirectory $work -WindowStyle Hidden -PassThru
    $ready = $false
    for ($i=0; $i -lt 150; $i++) {
        Confirm-SecondaryClient
        try { [IO.File]::Open((Join-Path $work 'ready'),'Open','Read','None').Dispose() }
        catch [IO.IOException] { $ready=$true; break }
        Start-Sleep -Milliseconds 200
    }
    if (!$ready) { throw 'Second profile not ready' }
    $primarySid = $runnerSid
    if (!$runnerEligible) {
        # The built-in administrator is intentionally outside the application's user scope.
        $firstName='ep'+$tag.Substring(0,10)
        $firstPassword=[Security.SecureString]::new()
        foreach ($ch in ('Aa1!' + [Guid]::NewGuid().ToString('N')).ToCharArray()) { $firstPassword.AppendChar($ch) }
        $firstPassword.MakeReadOnly()
        $first=New-LocalUser -Name $firstName -Password $firstPassword -Description 'Disposable first test profile'
        $primarySid=$first.SID.Value
        $firstCredentials=[Management.Automation.PSCredential]::new("$env:COMPUTERNAME\$firstName",$firstPassword)
        $primary=Start-Process -FilePath $client -ArgumentList @('primary',$tag,$user.SID.Value) -Credential $firstCredentials -LoadUserProfile -WorkingDirectory $work -WindowStyle Hidden -PassThru -RedirectStandardOutput "$work\primary-output.txt" -RedirectStandardError "$work\primary-error.txt"
        Wait-PrimarySignal 'primary.ready'
    }
    foreach ($identity in @($primarySid,$user.SID.Value)) {
        $hiveExists=[Microsoft.Win32.Registry]::Users.GetSubKeyNames() -contains $identity
        $keyExists=Test-Path -LiteralPath "Registry::HKEY_USERS\$identity\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.edsmoke$($tag)x0"
        Write-Host "SMOKE interactive profile loaded=$hiveExists synthetic target present=$keyExists"
    }
    Write-Host 'SMOKE loaded two real profiles, service will run under LocalSystem'
    foreach ($label in 'fixed','fast') {
        # Both binaries include the read-only guard. Only the window differs.
        $text = if ($label -eq 'fixed') { $original.Replace($needle, 'const int ObservationMilliseconds = 500;') } else { $original }
        [IO.File]::WriteAllText($source, $text)
        dotnet build src/EverDefault.Service -c Release -v quiet --no-incremental
        if ($LASTEXITCODE) { throw 'Service build failed' }
        if (!$registered) {
            New-Service -Name EverDefault -BinaryPathName ('"' + $svc + '"') -StartupType Manual | Out-Null
            $registered = $true
        }
        Start-Service -Name EverDefault
        $process = Get-CimInstance Win32_Service -Filter "Name='EverDefault'"
        if ($process.State -ne 'Running' -or $process.StartName -ne 'LocalSystem') { throw 'Unexpected service context' }
        Confirm-SecondaryClient
        if ($runnerEligible) { Invoke-SmokeClient run $tag $label $user.SID.Value }
        else {
            New-Item -ItemType File -Path "$work\$label.start" | Out-Null
            Wait-PrimarySignal "$label.complete"
            New-Item -ItemType File -Path "$work\$label.next" | Out-Null
        }
        Stop-Service -Name EverDefault
        (Get-Service -Name EverDefault).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))
        Start-Sleep -Milliseconds 600
    }
    New-Item -ItemType File -Path (Join-Path $work 'exit') | Out-Null
    if (!$peer.WaitForExit(10000) -or $peer.ExitCode -ne 0) { throw 'Secondary client did not complete' }
    if ($primary -and (!$primary.WaitForExit(10000) -or $primary.ExitCode -ne 0)) { throw 'First client did not complete' }
    Write-Host 'SMOKE both service cycles and both clients passed'
}
finally {
    [IO.File]::WriteAllText($source, $original)
    if ($registered) {
        Stop-Service -Name EverDefault -ErrorAction SilentlyContinue
        Remove-Service -Name EverDefault
    }
    if ($peer -and !$peer.HasExited) { $peer.Kill(); $peer.WaitForExit(5000) | Out-Null }
    if ($user) { Remove-LocalUser -SID $user.SID }
    if ($primary -and !$primary.HasExited) { $primary.Kill(); $primary.WaitForExit(5000) | Out-Null }
    if ($first) { Remove-LocalUser -SID $first.SID }
    foreach ($log in 'primary-output.txt','primary-error.txt') {
        if (Test-Path -LiteralPath "$work\$log") { Get-Content -LiteralPath "$work\$log" | Where-Object { $_ -like 'SMOKE *' } }
    }
    if (Get-Service -Name EverDefault -ErrorAction SilentlyContinue) { throw 'Test service still present' }
    Write-Host 'SMOKE temporary service and account removed. Runner and synthetic profiles are disposable.'
}
