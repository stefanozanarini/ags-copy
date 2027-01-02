# End-to-end test on a real Windows machine (the GitHub workflow runs it on windows-latest,
# as administrator). Installs the MSI, drives the service over its pipe the way the GUI does,
# checks the results on disk, then uninstalls.
#   build\e2e.ps1 -Msi publish\AGS-Copy-1.2.3.msi
param([Parameter(Mandatory)][string]$Msi)
$ErrorActionPreference = 'Stop'

$work = 'C:\agscopy-e2e'
$src = "$work\src"
$dst = "$work\dst"
$failures = [System.Collections.Generic.List[string]]::new()

function Step($text) { Write-Host "`n=== $text" -ForegroundColor Cyan }
function Check($ok, $text) {
    if ($ok) { Write-Host "  ok   $text" -ForegroundColor Green }
    else { Write-Host "  FAIL $text" -ForegroundColor Red; $failures.Add($text) }
}

# One JSON line in, one JSON line out, like PipeClient.
function Call([string]$Command, $Payload = $null, [switch]$AllowError) {
    $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', 'AgsCopy.Service.v1', [System.IO.Pipes.PipeDirection]::InOut)
    $pipe.Connect(15000)
    try {
        $writer = [System.IO.StreamWriter]::new($pipe, [System.Text.UTF8Encoding]::new($false))
        $reader = [System.IO.StreamReader]::new($pipe)
        $writer.WriteLine((@{ command = $Command; lang = 'en'; payload = $Payload } | ConvertTo-Json -Depth 20 -Compress))
        $writer.Flush()
        $response = $reader.ReadLine() | ConvertFrom-Json
    }
    finally { $pipe.Dispose() }
    if (-not $response.ok -and -not $AllowError) { throw "$Command failed: $($response.error)" }
    if ($AllowError) { return $response }
    return $response.payload
}

function WaitFor([scriptblock]$Condition, [int]$Seconds, [string]$What) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        try { if (& $Condition) { return $true } } catch { }
        Start-Sleep -Seconds 2
    }
    throw "Timed out after $Seconds s waiting for: $What"
}

function JobStatus($id) { (Call 'status').jobs | Where-Object { $_.id -eq $id } }

function RunJob($id) {
    Call 'jobs.run' @{ id = $id } | Out-Null
    WaitFor { -not (JobStatus $id).running } 600 'the job to finish' | Out-Null
    return (JobStatus $id).lastRun
}

function Text($path) { [System.IO.File]::ReadAllText($path) }

Step 'Install the MSI'
$p = Start-Process msiexec.exe -ArgumentList "/i `"$((Resolve-Path $Msi).Path)`" /qn /l*v `"$env:TEMP\agscopy-install.log`"" -Wait -PassThru
Check ($p.ExitCode -eq 0) "msiexec exit code $($p.ExitCode)"
WaitFor { (Get-Service 'AGS-Copy').Status -eq 'Running' } 120 'the AGS-Copy service' | Out-Null
WaitFor { (Get-Service 'AGS-Copy-Watchdog').Status -eq 'Running' } 60 'the watchdog service' | Out-Null
WaitFor { Call 'status' } 60 'the service pipe' | Out-Null
$status = Call 'status'
Check ($status.version.Length -gt 0) "service answers on its pipe (version $($status.version))"
Check (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run') 'Run key present'
Check ((Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run').'AGS-Copy' -like '*--tray*') 'tray started at logon'

Step 'Prepare the source'
Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force "$src\sub" | Out-Null
$text = ('AGS-Copy end-to-end test line. ' * 40 + "`r`n") * 300
[System.IO.File]::WriteAllText("$src\a.txt", "version 1`r`n$text")
[System.IO.File]::WriteAllText("$src\sub\b.txt", 'b version 1')
[System.IO.File]::WriteAllBytes("$src\photo.jpg", [byte[]](1..200000 | ForEach-Object { $_ % 251 }))
[System.IO.File]::WriteAllText("$src\locked.txt", 'open while copied')

Step 'Save a mirror job with versions and compression'
$job = Call 'jobs.save' @{
    name = 'e2e'
    source = @{ path = $src }
    destination = @{ path = $dst }
    mode = 'Mirror'
    deletionConfirmed = $true
    options = @{ keepVersions = $true; versionRetentionDays = 30; compress = $true; useShadowCopy = $true; autoTune = $true }
}
Check ($job.id) "job saved ($($job.id))"

Step 'First run, with a file held open (shadow copy)'
$lock = [System.IO.File]::Open("$src\locked.txt", 'Open', 'ReadWrite', 'None')
try { $run = RunJob $job.id } finally { $lock.Dispose() }
Check ($run.outcome -eq 'Success') "outcome $($run.outcome): $($run.message)"
Check ((Text "$dst\a.txt").StartsWith('version 1')) 'a.txt copied'
Check ((Text "$dst\sub\b.txt") -eq 'b version 1') 'sub\b.txt copied'
Check ((Test-Path "$dst\locked.txt") -and (Text "$dst\locked.txt") -eq 'open while copied') 'open file copied through the shadow copy'
Check (((Get-Item "$dst\a.txt").Attributes -band [IO.FileAttributes]::Compressed) -ne 0) 'a.txt NTFS-compressed'
Check (((Get-Item "$dst\photo.jpg").Attributes -band [IO.FileAttributes]::Compressed) -eq 0) 'photo.jpg left uncompressed'
Check ($run.message -like '*NTFS*') 'report notes the NTFS compression'
$reports = Get-ChildItem -Recurse "$env:ProgramData\AGS-Copy\reports" -Filter '*.html' -ErrorAction SilentlyContinue
Check ($reports.Count -ge 2) "HTML reports written ($($reports.Count))"
Check ((Get-ChildItem "$env:ProgramData\AGS-Copy\vss" -ErrorAction SilentlyContinue).Count -eq 0) 'shadow copy link removed'

Step 'Second run: changed and deleted files go to the versions'
Start-Sleep -Seconds 2
[System.IO.File]::WriteAllText("$src\a.txt", "version 2`r`n$text")
Remove-Item "$src\sub\b.txt"
$run = RunJob $job.id
Check ($run.outcome -eq 'Success') "outcome $($run.outcome): $($run.message)"
Check ((Text "$dst\a.txt").StartsWith('version 2')) 'a.txt updated'
Check (-not (Test-Path "$dst\sub\b.txt")) 'sub\b.txt removed from the copy'
$versions = Get-ChildItem "$dst\_AGS-Copy-Versions" -Directory
Check ($versions.Count -eq 1) "one versions folder ($($versions.Count))"
Check ((Text "$($versions[0].FullName)\a.txt").StartsWith('version 1')) 'old a.txt kept in the versions'
Check ((Text "$($versions[0].FullName)\sub\b.txt") -eq 'b version 1') 'deleted b.txt kept in the versions'
Check ($run.versionsArchived -eq 2) "versionsArchived = $($run.versionsArchived)"

Step 'Restore the files as they were before the second run'
$points = Call 'restore.points' @{ id = $job.id }
Check ($points.Count -eq 2) "restore points: $($points.Count)"
$stamp = $points[1].stamp
$op = Call 'restore.start' @{ jobId = $job.id; stamp = $stamp; items = @('a.txt', 'sub'); target = "$work\restore"; overwrite = $false }
WaitFor { -not (Call 'restore.status' @{ id = $op.id }).running } 300 'the restore' | Out-Null
$r = Call 'restore.status' @{ id = $op.id }
Check ($r.errorCount -eq 0 -and -not $r.error) "restore finished: $($r.files) files, $($r.errorCount) errors $($r.error)"
Check ((Text "$work\restore\a.txt").StartsWith('version 1')) 'a.txt restored as it was'
Check ((Text "$work\restore\sub\b.txt") -eq 'b version 1') 'deleted b.txt restored'
$refused = Call 'restore.start' @{ jobId = $job.id; items = @('a.txt'); target = "$src\restore" } -AllowError
Check (-not $refused.ok -and $refused.error -like '*read-only*') 'restore into the source refused'

Step 'A backup copy of the job: after it, checked on the way, its versions kept'
$copyDst = "$work\copy"
$bad = Call 'jobs.save' @{ name = 'e2e-copy-bad'; destination = @{ path = $copyDst }; copyOf = @{ jobId = [guid]::NewGuid().ToString() } } -AllowError
Check (-not $bad.ok -and $bad.error -like '*gone*') "a copy of a job that is not there is refused: $($bad.error)"
$cjobCopy = Call 'jobs.save' @{
    name = 'e2e-copy'
    destination = @{ path = $copyDst }
    copyOf = @{ jobId = $job.id; afterJob = $true; retentionDays = 60 }
}
Check ($cjobCopy.source.path -eq $dst) "the copy reads the job's destination ($($cjobCopy.source.path))"
$bad = Call 'jobs.save' @{ name = 'e2e-copy-of-copy'; destination = @{ path = "$work\copy2" }; copyOf = @{ jobId = $cjobCopy.id } } -AllowError
Check (-not $bad.ok -and $bad.error -like '*not another copy*') "a copy of a copy is refused: $($bad.error)"
Start-Sleep -Seconds 2
[System.IO.File]::WriteAllText("$src\a.txt", "version 3`r`n$text")
$run = RunJob $job.id
Check ($run.outcome -eq 'Success') "job outcome $($run.outcome): $($run.message)"
WaitFor { $s = JobStatus $cjobCopy.id; $s.lastRun -and -not $s.running -and -not $s.waitingForJob } 300 'the backup copy after the job' | Out-Null
$crun = (JobStatus $cjobCopy.id).lastRun
Check ($crun.outcome -eq 'Success') "copy outcome $($crun.outcome): $($crun.message)"
Check ($crun.trigger -eq 'AfterJob') "the copy started after the job ($($crun.trigger))"
Check ((Text "$copyDst\a.txt").StartsWith('version 3')) 'a.txt in the copy'
$copyVersions = Get-ChildItem "$copyDst\_AGS-Copy-Versions" -Directory
Check ($copyVersions.Count -eq (Get-ChildItem "$dst\_AGS-Copy-Versions" -Directory).Count) "the job's versions folders copied ($($copyVersions.Count))"
Check (-not (Test-Path "$copyDst\locked.txt.agscopy-tmp")) 'no temporary files left'
# The job's versions go; the copy keeps them for its own retention.
Remove-Item -Recurse -Force "$dst\_AGS-Copy-Versions"
$crun = RunJob $cjobCopy.id
Check ($crun.outcome -eq 'Success') "manual copy outcome $($crun.outcome): $($crun.message)"
Check ((Get-ChildItem "$copyDst\_AGS-Copy-Versions" -Directory).Count -eq $copyVersions.Count) 'versions the job removed stay in the copy'
$refused = Call 'restore.start' @{ jobId = $cjobCopy.id; items = @('a.txt'); target = "$dst\restore" } -AllowError
Check (-not $refused.ok) 'restore from the copy into the job it copies refused'
Call 'jobs.delete' @{ id = $cjobCopy.id } | Out-Null

Step 'A job with two sources, each in its own folder'
$src2 = "$work\src2"
$multi = "$work\multi"
New-Item -ItemType Directory -Force "$src2\deep" | Out-Null
[System.IO.File]::WriteAllText("$src2\deep\c.txt", 'second source')
$bad = Call 'jobs.save' @{
    name = 'e2e-overlap'
    source = @{ path = $src; folder = 'One' }
    extraSources = @(@{ path = "$src\sub"; folder = 'Two' })
    destination = @{ path = $multi }
} -AllowError
Check (-not $bad.ok -and $bad.error -like '*overlap*') 'overlapping sources refused'
$bad = Call 'jobs.save' @{
    name = 'e2e-samefolder'
    source = @{ path = $src; folder = 'One' }
    extraSources = @(@{ path = $src2; folder = 'one' })
    destination = @{ path = $multi }
} -AllowError
Check (-not $bad.ok -and $bad.error -like '*same folder*') 'two sources in one folder refused'
$mjob = Call 'jobs.save' @{
    name = 'e2e-multi'
    source = @{ path = $src; folder = 'One' }
    extraSources = @(@{ path = $src2; folder = 'Two' })
    destination = @{ path = $multi }
    mode = 'Mirror'
    deletionConfirmed = $true
    options = @{ keepVersions = $true; versionRetentionDays = 30; useShadowCopy = $true; autoTune = $true }
}
$run = RunJob $mjob.id
Check ($run.outcome -eq 'Success') "outcome $($run.outcome): $($run.message)"
Check ((Text "$multi\One\a.txt").StartsWith('version 2')) 'first source in One'
Check ((Text "$multi\Two\deep\c.txt") -eq 'second source') 'second source in Two'
Check (-not (Test-Path "$multi\a.txt")) 'nothing copied into the destination root'
Start-Sleep -Seconds 2
[System.IO.File]::WriteAllText("$src2\deep\c.txt", 'second source, changed')
$run = RunJob $mjob.id
Check ($run.outcome -eq 'Success') "second run: $($run.outcome): $($run.message)"
Check ((Get-ChildItem "$multi\Two\_AGS-Copy-Versions" -Directory).Count -eq 1) 'versions kept in the source folder'
$points = Call 'restore.points' @{ id = $mjob.id }
Check ($points.Count -eq 2) "restore points of both sources: $($points.Count)"
$op = Call 'restore.start' @{ jobId = $mjob.id; stamp = $points[1].stamp; items = @('One/a.txt', 'Two'); target = "$work\restore-multi"; overwrite = $false }
WaitFor { -not (Call 'restore.status' @{ id = $op.id }).running } 300 'the restore' | Out-Null
Check ((Text "$work\restore-multi\Two\deep\c.txt") -eq 'second source') 'second source restored as it was'
Check ((Text "$work\restore-multi\One\a.txt").StartsWith('version 2')) 'first source restored'
$refused = Call 'restore.start' @{ jobId = $mjob.id; items = @('Two'); target = "$src2\restore" } -AllowError
Check (-not $refused.ok -and $refused.error -like '*read-only*') 'restore into the second source refused'

Step 'Two destinations; extras deleted before the copy'
$destA = "$work\destA"
$destB = "$work\destB"
$djob = Call 'jobs.save' @{
    name = 'e2e-destinations'
    source = @{ path = $src2 }
    destination = @{ path = $destA }
    extraDestinations = @(@{ path = $destB })
    mode = 'Mirror'
    deletionConfirmed = $true
    options = @{ deleteExtrasFirst = $true; autoTune = $true }
}
$run = RunJob $djob.id
Check ($run.outcome -eq 'Success') "outcome $($run.outcome): $($run.message)"
Check ((Text "$destA\deep\c.txt") -like 'second source*') 'copied into the first destination'
Check ((Text "$destB\deep\c.txt") -like 'second source*') 'copied into the second destination'
[System.IO.File]::WriteAllText("$destB\stale.txt", 'only in the destination')
New-Item -ItemType Directory -Force "$destB\stale-dir" | Out-Null
[System.IO.File]::WriteAllText("$destB\stale-dir\x.txt", 'x')
$run = RunJob $djob.id
Check ($run.outcome -eq 'Success') "second run: $($run.outcome): $($run.message)"
Check (-not (Test-Path "$destB\stale.txt") -and -not (Test-Path "$destB\stale-dir")) 'extras of the second destination deleted'
Check ($run.filesExtra -ge 2) "extras counted: $($run.filesExtra) files, $($run.dirsExtra) folders"
Check ((Text "$destB\deep\c.txt") -like 'second source*') 'second destination still complete'
$bad = Call 'jobs.save' @{
    name = 'e2e-nested-destinations'
    source = @{ path = $src2 }
    destination = @{ path = $destA }
    extraDestinations = @(@{ path = "$destA\inner" })
} -AllowError
Check (-not $bad.ok -and $bad.error -like '*overlap*') 'nested destinations refused'
$points = Call 'restore.points' @{ id = $djob.id; destination = 1 }
Check ($points.Count -ge 1) "restore points of the second destination: $($points.Count)"
$op = Call 'restore.start' @{ jobId = $djob.id; destination = 1; items = @('deep'); target = "$work\restore-destB"; overwrite = $false }
WaitFor { -not (Call 'restore.status' @{ id = $op.id }).running } 300 'the restore' | Out-Null
Check ((Text "$work\restore-destB\deep\c.txt") -like 'second source*') 'restored from the second destination'

Step 'Junctions on a share are followed, a loop is not'
$shareDir = "$work\share"
$outside = "$work\outside"
New-Item -ItemType Directory -Force $shareDir, "$outside\inner" | Out-Null
[System.IO.File]::WriteAllText("$shareDir\top.txt", 'on the share')
[System.IO.File]::WriteAllText("$outside\inner\o.txt", 'behind the junction')
cmd /c mklink /J "$shareDir\linked" "$outside" | Out-Null
cmd /c mklink /J "$shareDir\loop" "$shareDir" | Out-Null
New-SmbShare -Name 'agse2e' -Path $shareDir -ReadAccess 'Everyone' | Out-Null
try {
    $sjob = Call 'jobs.save' @{
        name = 'e2e-share'
        source = @{ path = '\\localhost\agse2e' }
        destination = @{ path = "$work\sharecopy" }
        mode = 'Mirror'
        deletionConfirmed = $true
        options = @{ skipJunctions = $true; followShareJunctions = $true; autoTune = $true }
    }
    # A copy made earlier (by another tool): the first run copies before its walk has found the junction,
    # and must not purge that copy as an extra meanwhile.
    New-Item -ItemType Directory -Force "$work\sharecopy\linked\inner" | Out-Null
    Copy-Item "$outside\inner\o.txt" "$work\sharecopy\linked\inner\o.txt"
    $late = { param($r) $r.message -like '*found during the copy*' -or $r.message -like '*trovati durante la copia*' }
    foreach ($n in 1, 2) {
        $run = RunJob $sjob.id
        Check ($run.outcome -eq 'Success') "run $($n): $($run.outcome): $($run.message)"
        Check ((Text "$work\sharecopy\linked\inner\o.txt") -eq 'behind the junction') "run $($n): junction followed into another folder"
        if ($n -eq 1) {
            Check (& $late $run) 'run 1: the junction, found by the walk during the copy, copied at the end'
            Check ($run.dirsExtra -eq 0 -and $run.filesExtra -eq 0) "run 1: the earlier copy behind the junction not purged meanwhile ($($run.dirsExtra) folders, $($run.filesExtra) files)"
            Check (Test-Path "$env:ProgramData\AGS-Copy\links\$($sjob.id -replace '-', '').json") 'links of the walk saved for the next run'
        }
        else {
            Check (-not (& $late $run)) 'run 2: the junction known from run 1, copied with the rest'
        }
    }
    Check ((Text "$work\sharecopy\top.txt") -eq 'on the share') 'share content copied'
    Check (-not (Test-Path "$work\sharecopy\loop")) 'junction back to the share not followed'
    Check ($run.message -like '*loop*' -or $run.message -like '*ciclo*') 'report names the loop'

    $outside2 = "$work\outside2"
    New-Item -ItemType Directory -Force $outside2 | Out-Null
    [System.IO.File]::WriteAllText("$outside2\n.txt", 'new junction')
    cmd /c mklink /J "$shareDir\later" "$outside2" | Out-Null
    $run = RunJob $sjob.id
    Check ($run.outcome -eq 'Success' -and (& $late $run)) "run 3: a new junction found during the copy: $($run.message)"
    Check ((Text "$work\sharecopy\later\n.txt") -eq 'new junction') 'run 3: new junction copied'
    Check ((Text "$work\sharecopy\linked\inner\o.txt") -eq 'behind the junction') 'run 3: known junction still copied'
}
finally {
    Remove-SmbShare -Name 'agse2e' -Force -ErrorAction SilentlyContinue
}

Step 'Share passwords become network accounts, changed once for every job'
$acctDir = "$work\acctshare"
New-Item -ItemType Directory -Force $acctDir | Out-Null
[System.IO.File]::WriteAllText("$acctDir\s.txt", 'with an account')
function NewPassword { 'E2e-' + [guid]::NewGuid().ToString('N').Substring(0, 16) + '!a' }
$pw1 = NewPassword
New-LocalUser -Name 'agse2eacct' -Password (ConvertTo-SecureString $pw1 -AsPlainText -Force) -PasswordNeverExpires | Out-Null
icacls $acctDir /grant 'agse2eacct:(OI)(CI)M' | Out-Null
# 127.0.0.1, not localhost: Windows keeps one identity per server name, and localhost was reached without one.
New-SmbShare -Name 'agsacct' -Path $acctDir -FullAccess 'agse2eacct' | Out-Null
try {
    # Saved as before network accounts: user and password in the source itself.
    $ajob = Call 'jobs.save' @{
        name = 'e2e-account'
        source = @{ path = '\\127.0.0.1\agsacct'; credential = @{ userName = "$env:COMPUTERNAME\agse2eacct"; password = $pw1 } }
        destination = @{ path = "$work\acctcopy" }
        options = @{ autoTune = $true }
    }
    Restart-Service 'AGS-Copy' -Force
    WaitFor { (Call 'status') -ne $null } 120 'the service after its restart' | Out-Null
    $acct = @(Call 'net.accounts') | Where-Object { $_.userName -like '*agse2eacct' }
    Check ($null -ne $acct -and $acct.folders -eq 1) 'at start the job''s user and password became a network account'
    $saved = Call 'jobs.get' @{ id = $ajob.id }
    Check ($saved.source.account -eq $acct.id -and $null -eq $saved.source.credential) 'the job points to the account, with no password of its own'
    Check (Test-Path "$env:ProgramData\AGS-Copy\jobs.json.pre-network-accounts") 'jobs file kept as it was before'
    $run = RunJob $ajob.id
    Check ($run.outcome -eq 'Success' -and (Text "$work\acctcopy\s.txt") -eq 'with an account') "run with the network account: $($run.outcome): $($run.message)"

    # The password changes on the server: once in the account, and the job goes on.
    $pw2 = NewPassword
    Set-LocalUser -Name 'agse2eacct' -Password (ConvertTo-SecureString $pw2 -AsPlainText -Force)
    Call 'net.save' @{ account = @{ id = $acct.id; name = 'e2e'; userName = $acct.userName }; password = $pw2 } | Out-Null
    [System.IO.File]::WriteAllText("$acctDir\t.txt", 'after the new password')
    $run = RunJob $ajob.id
    Check ($run.outcome -eq 'Success' -and (Text "$work\acctcopy\t.txt") -eq 'after the new password') "run after the password changed in the account: $($run.outcome): $($run.message)"
    $test = Call 'net.test' @{ id = $acct.id }
    Check (@($test.lines).Count -eq 1 -and $test.lines[0].ok) "the account's check connects its share: $($test.lines | ConvertTo-Json -Compress)"
    Check (-not (Call 'net.delete' @{ id = $acct.id } -AllowError).ok) 'an account in use cannot be deleted'
}
finally {
    Remove-SmbShare -Name 'agsacct' -Force -ErrorAction SilentlyContinue
    Remove-LocalUser -Name 'agse2eacct' -ErrorAction SilentlyContinue
}

Step 'Scripts before and after, and an encrypted backup restored'
$encDst = "$work\encrypted"
$marks = "$work\marks"
New-Item -ItemType Directory -Force $marks | Out-Null
$ejob = Call 'jobs.save' @{
    name = 'e2e-encrypted'
    source = @{ path = $src }
    destination = @{ path = $encDst }
    mode = 'Mirror'
    deletionConfirmed = $true
    options = @{ compress = $true; encrypt = $true; useShadowCopy = $false; autoTune = $true }
    encryption = @{ password = 'e2e encryption password' }
    scripts = @{ before = ">`"$marks\before.txt`" echo %AGSCOPY_JOB_NAME% %AGSCOPY_PHASE%"; after = ">`"$marks\after.txt`" echo %AGSCOPY_OUTCOME% %AGSCOPY_FILES_COPIED%"; timeoutMinutes = 5 }
}
$saved = Call 'jobs.get' @{ id = $ejob.id }
Check ($saved.encryption.hasPassword -and -not $saved.encryption.protectedPassword -and -not $saved.encryption.password) 'encryption password stored, never sent back'
$run = RunJob $ejob.id
Check ($run.outcome -eq 'Success') "encrypted run: $($run.outcome): $($run.message)"
Check ((Text "$marks\before.txt").Trim() -eq 'e2e-encrypted before') "script before ran with the job's variables: $(Text "$marks\before.txt")"
Check ((Text "$marks\after.txt").Trim() -like 'Success *') "script after got the outcome: $(Text "$marks\after.txt")"
$plain = @(Get-ChildItem -Recurse -File $encDst | Where-Object { $_.Name -notlike '*.agsenc' })
Check ($plain.Count -eq 0) "nothing readable in the encrypted destination ($($plain.Name -join ', '))"
Check (Test-Path "$encDst\a.txt.gz.agsenc") 'a.txt stored compressed and encrypted'
Check (-not ([System.IO.File]::ReadAllText("$encDst\a.txt.gz.agsenc") -like '*end-to-end*')) 'its content unreadable'
$op = Call 'restore.start' @{ jobId = $ejob.id; items = @('a.txt', 'photo.jpg'); target = "$work\encrestore"; overwrite = $false }
WaitFor { -not (Call 'restore.status' @{ id = $op.id }).running } 300 'the restore' | Out-Null
$r = Call 'restore.status' @{ id = $op.id }
Check ($r.errorCount -eq 0 -and -not $r.error) "encrypted restore: $($r.files) files, $($r.errorCount) errors $($r.error)"
Check ((Text "$work\encrestore\a.txt") -eq (Text "$src\a.txt")) 'a.txt restored decrypted'
Check (([System.IO.File]::ReadAllBytes("$work\encrestore\photo.jpg")).Length -eq 200000) 'photo.jpg restored decrypted'
$failing = $saved | ConvertTo-Json -Depth 20 | ConvertFrom-Json -AsHashtable
$failing.scripts = @{ before = 'exit /b 7'; stopIfBeforeFails = $true; timeoutMinutes = 5 }
Call 'jobs.save' $failing | Out-Null
$run = RunJob $ejob.id
Check ($run.outcome -eq 'Failed' -and $run.message -like '*7*') "a failing script before stops the run: $($run.outcome): $($run.message)"

Step 'Export and import the jobs'
$export = Call 'jobs.export' @{ ids = @($ejob.id); includePasswords = $true; filePassword = 'file password 123' }
Check ($export.jobs -eq 1 -and $export.content -notlike '*e2e encryption password*') 'export holds the job, its password sealed'
$preview = Call 'jobs.import' @{ content = $export.content; preview = $true }
Check ($preview.hasPasswords -and @($preview.jobs).Count -eq 1 -and $preview.jobs[0].scriptBefore -eq 'exit /b 7') 'preview lists the job and its script'
Check (-not (Call 'jobs.import' @{ content = $export.content; filePassword = 'wrong password' } -AllowError).ok) 'a wrong file password is refused'
$imported = Call 'jobs.import' @{ content = $export.content; filePassword = 'file password 123' }
$copy = Call 'jobs.get' @{ id = $imported.jobs[0].id }
Check ($copy.name -eq 'e2e-encrypted (2)' -and -not $copy.enabled -and $copy.encryption.hasPassword) "imported as a new job, off, with its password ($($copy.name))"
$op = Call 'restore.start' @{ jobId = $copy.id; items = @('sub'); target = "$work\imprestore"; overwrite = $false }
WaitFor { -not (Call 'restore.status' @{ id = $op.id }).running } 300 'the restore' | Out-Null
Check ((Call 'restore.status' @{ id = $op.id }).errorCount -eq 0 -and (Test-Path "$work\imprestore\sub")) 'the imported job restores the encrypted backup'

Step 'The API for other programs'
# The backup-console agent (SYSTEM) switches the API on by itself and makes itself a key.
$prov = Call 'api.provision' @{ name = 'backup-console' }
Check ($prov.secret -like 'agsc_*' -and $prov.url -like 'http://127.0.0.1:47800/*' -and -not $prov.error) "provisioned for backup-console at $($prov.url) $($prov.error)"
$st = try { Invoke-RestMethod -Uri ($prov.url + 'status') -Headers @{ Authorization = "Bearer $($prov.secret)" } -TimeoutSec 30 } catch { $null }
Check ($st.version) 'the provisioned key reads the status'
$prov2 = Call 'api.provision' @{ name = 'backup-console' }
$old = try { (Invoke-WebRequest -Uri ($prov.url + 'status') -Headers @{ Authorization = "Bearer $($prov.secret)" } -TimeoutSec 30 -UseBasicParsing).StatusCode } catch { [int]$_.Exception.Response.StatusCode }
Check ($old -eq 401 -and $prov2.secret -ne $prov.secret) "provisioning again replaces the key ($old)"
Check (@((Call 'api.settings').keys | Where-Object { $_.name -eq 'backup-console' }).Count -eq 1) 'one backup-console key'
$apiState = Call 'api.save' @{ enabled = $true; port = 47800 }
Check ($apiState.enabled -and -not $apiState.error) "API on at $($apiState.url) $($apiState.error)"
$readKey = (Call 'api.key.create' @{ name = 'e2e read'; scope = 'Read' }).secret
$runKey = (Call 'api.key.create' @{ name = 'e2e run'; scope = 'Run' }).secret
$base = $apiState.url
function Api($method, $path, $key) {
    try { Invoke-RestMethod -Method $method -Uri ($base + $path) -Headers @{ Authorization = "Bearer $key" } -TimeoutSec 30 }
    catch { [int]$_.Exception.Response.StatusCode }
}
Check ((Api GET 'jobs' 'agsc_wrong') -eq 401) 'a wrong key is refused'
$jobs = Api GET 'jobs' $readKey
Check (@($jobs | Where-Object { $_.id -eq $job.id }).Count -eq 1) 'jobs listed'
$runs = Api GET "jobs/$($job.id)/runs?limit=5" $readKey
Check (@($runs).Count -ge 2 -and $runs[0].outcome) "runs of a job: $(@($runs).Count)"
Check ((Api GET "jobs/$($job.id)/runs/$($runs[0].id)/report" $readKey) -like '*<html*') 'a run report as HTML'
$since = Api GET "runs?since=$([Uri]::EscapeDataString((Get-Date).AddHours(-3).ToUniversalTime().ToString('o')))" $readKey
Check (@($since).Count -ge 3 -and $since[0].outcome) "runs of every job since a time: $(@($since).Count)"
Check ((Api POST "jobs/$($job.id)/run" $readKey) -eq 403) 'a read key cannot start a job'
$started = Api POST "jobs/$($job.id)/run" $runKey
Check ($started.started) 'a run key starts a job'
WaitFor { -not (JobStatus $job.id).running } 600 'the job started through the API' | Out-Null
Check ((JobStatus $job.id).lastRun.trigger -eq 'Api') 'the run is marked as started through the API'
# From an address of the network card, naming 127.0.0.1: refused all the same.
$lan = (Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -ne '127.0.0.1' -and $_.PrefixOrigin -ne 'WellKnown' } | Select-Object -First 1).IPAddress
if ($lan) {
    $code = try { (Invoke-WebRequest -Uri "http://$($lan):47800/api/v1/jobs" -Headers @{ Host = '127.0.0.1:47800'; Authorization = "Bearer $readKey" } -TimeoutSec 15 -UseBasicParsing).StatusCode }
            catch { if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 0 } }
    Check ($code -ne 200) "a request through $lan is not served ($code)"
}
Call 'api.save' @{ enabled = $false; port = 47800 } | Out-Null
Check (-not (Call 'api.provision' @{ name = 'backup-console' } -AllowError).ok -and -not (Call 'api.settings').enabled) 'switched off by hand, the API stays off for the console'

Step 'agscopy.exe: run jobs, copy at once, export and apply'
$agscopy = "$env:ProgramFiles\AGS-Copy\agscopy.exe"
function AgsCli { $out = & $agscopy @args 2>&1 | Out-String; [pscustomobject]@{ code = $LASTEXITCODE; out = $out } }
Check ((AgsCli version).code -eq 0) "agscopy version: $((AgsCli version).out.Trim())"
Check ([Environment]::GetEnvironmentVariable('PATH', 'Machine') -like "*$env:ProgramFiles\AGS-Copy*") 'the install folder is on the PATH'
$list = (AgsCli jobs --json).out | ConvertFrom-Json
Check (@($list | Where-Object { $_.name -eq 'e2e' }).Count -eq 1) 'agscopy jobs lists the jobs'
$r = AgsCli run e2e --wait
Check ($r.code -eq 0) "agscopy run e2e --wait: exit $($r.code) $($r.out.Trim())"
Check ((JobStatus $job.id).lastRun.trigger -eq 'Command') 'the run is marked as started from the command line'
Check ((AgsCli run 'no such job').code -eq 4) 'an unknown job is refused (exit 4)'
Check ((AgsCli frobnicate).code -eq 64) 'a wrong command line (exit 64)'
$cliDst = "$work\cli-copy"
$r = AgsCli copy --source $src --dest $cliDst --name 'e2e-cli' --exclude '*.jpg'
Check ($r.code -eq 0 -and (Text "$cliDst\a.txt") -eq (Text "$src\a.txt") -and -not (Test-Path "$cliDst\photo.jpg")) "agscopy copy: exit $($r.code), a.txt copied, photo.jpg excluded"
$r = AgsCli copy --source $src --dest $cliDst --name 'e2e-cli'
Check ($r.code -eq 0 -and (Test-Path "$cliDst\photo.jpg")) 'the same copy again updates its job'
Check (@((Call 'jobs.list') | Where-Object { $_.name -like 'e2e-cli*' }).Count -eq 1) 'one e2e-cli job'
$exportFile = "$work\export.agscopy"
$r = AgsCli export e2e-cli e2e-encrypted -o $exportFile --password 'file password 123'
Check ($r.code -eq 0 -and (Test-Path $exportFile)) "agscopy export: exit $($r.code)"
$before = @(Call 'jobs.list').Count
$r = AgsCli import $exportFile --password 'file password 123'
Check ($r.code -eq 0 -and $r.out -like '*updated*e2e-cli*' -and @(Call 'jobs.list').Count -eq $before) "agscopy import applies in place: $($r.out.Trim())"
$enc = @(Call 'jobs.list') | Where-Object { $_.name -eq 'e2e-encrypted' }
Check ($enc.encryption.hasPassword) 'the applied job keeps its encryption password'

Step 'A configuration dropped in the import folder is applied'
$dropped = (Get-Content $exportFile -Raw | ConvertFrom-Json)
$dropped.jobs = @($dropped.jobs | Where-Object { $_.name -eq 'e2e-cli' })
$dropped.jobs[0].name = 'e2e-dropped'
$dropped.jobs[0].enabled = $true
$dropped.secrets = $null
$importDir = "$env:ProgramData\AGS-Copy\import"
Check (Test-Path $importDir) 'import folder created'
$acl = (Get-Acl $importDir).Access | Where-Object { $_.FileSystemRights -match 'Write|Modify|FullControl' } | ForEach-Object { $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value }
Check (@($acl | Where-Object { $_ -notin 'S-1-5-18', 'S-1-5-32-544' }).Count -eq 0) "only SYSTEM and Administrators may write there ($($acl -join ', '))"
[IO.File]::WriteAllText("$importDir\e2e.agscopy", ($dropped | ConvertTo-Json -Depth 30))
WaitFor { @((Call 'jobs.list') | Where-Object { $_.name -eq 'e2e-dropped' }).Count -eq 1 } 120 'the dropped configuration' | Out-Null
$d = (Call 'jobs.list') | Where-Object { $_.name -eq 'e2e-dropped' }
Check ($d.enabled) 'the dropped job is enabled as in the file'
WaitFor { -not (Test-Path "$importDir\e2e.agscopy") } 30 'the file moved away' | Out-Null
$result = Get-ChildItem "$importDir\done" -Filter '*e2e.agscopy.result.json' | Select-Object -First 1
Check ($result -and ((Get-Content $result.FullName -Raw | ConvertFrom-Json).ok)) 'the outcome is written next to it in import\done'
[IO.File]::WriteAllText("$importDir\e2e.agscopy", ($dropped | ConvertTo-Json -Depth 30))
WaitFor { -not (Test-Path "$importDir\e2e.agscopy") } 120 'the same file again' | Out-Null
Check (@((Call 'jobs.list') | Where-Object { $_.name -like 'e2e-dropped*' }).Count -eq 1) 'the same configuration again changes nothing'

Step 'The configuration window shows every page and window'
$selftestLog = "$work\selftest.log"
$gui = Start-Process "$env:ProgramFiles\AGS-Copy\AGS-Copy.exe" -ArgumentList "--selftest `"$selftestLog`"" -PassThru
if (-not $gui.WaitForExit(300000)) { $gui.Kill(); Check $false 'GUI self-test finished in time' }
$guiLog = if (Test-Path $selftestLog) { (Get-Content $selftestLog) -join "`n    " } else { '(no log)' }
Check ($gui.ExitCode -eq 0) "GUI self-test exit code $($gui.ExitCode):`n    $guiLog"

Step 'The source was never written'
Check (-not (Test-Path "$src2\restore")) 'nothing created in the second source'
Check ((Get-Item "$shareDir\loop").LinkType -eq 'Junction' -and (Get-Item "$shareDir\linked").LinkType -eq 'Junction' -and (Get-Item "$shareDir\later").LinkType -eq 'Junction') 'junctions in the share untouched'
Check (-not (Test-Path "$src\restore")) 'nothing created in the source'
Check (((Get-Item "$src\a.txt").Attributes -band [IO.FileAttributes]::Compressed) -eq 0) 'source not compressed'

Step 'Watchdog restarts a stopped service'
# Checks every 5 s instead of every minute for this step and the next, so they do not wait minutes.
$watchdogKey = 'HKLM:\SOFTWARE\AGS-Copy\Watchdog'
New-Item -Force $watchdogKey | Out-Null
New-ItemProperty -Force -Path $watchdogKey -Name IntervalSeconds -PropertyType DWord -Value 5 | Out-Null
Restart-Service 'AGS-Copy-Watchdog'
WaitFor { Call 'status' } 60 'the service pipe' | Out-Null
$stopped = Get-Date
Stop-Service 'AGS-Copy' -Force
WaitFor { (Get-Service 'AGS-Copy').Status -eq 'Running' } 240 'the watchdog to restart AGS-Copy' | Out-Null
Write-Host ("     restarted after {0:N0} s" -f ((Get-Date) - $stopped).TotalSeconds)
Check ((Get-Service 'AGS-Copy').Status -eq 'Running') 'AGS-Copy running again'

Step 'A job cut short by a crash of the service runs again'
$slow = "$work\slow"
$slowCopy = "$work\slowcopy"
New-Item -ItemType Directory -Force $slow | Out-Null
foreach ($d in 1..60) {
    New-Item -ItemType Directory -Force "$slow\d$d" | Out-Null
    foreach ($f in 1..500) { [System.IO.File]::WriteAllText("$slow\d$d\f$f.txt", "file $d/$f") }
}
WaitFor { Call 'status' } 120 'the service pipe' | Out-Null
$cjob = Call 'jobs.save' @{
    name = 'e2e-crash'
    source = @{ path = $slow }
    destination = @{ path = $slowCopy }
    options = @{ useShadowCopy = $true; autoTune = $false; threads = 2; processes = 1 }
}
Call 'jobs.run' @{ id = $cjob.id } | Out-Null
WaitFor { (JobStatus $cjob.id).running } 60 'the job to start' | Out-Null
# The activity window's view of the run: the process copying, the file it is on, robocopy's lines.
WaitFor { $a = Call 'jobs.activity' @{ id = $cjob.id }; @($a.processes | Where-Object { $_.state -eq 'Copying' -and $_.current }).Count -gt 0 } 30 'a copying process in the activity' | Out-Null
$activity = Call 'jobs.activity' @{ id = $cjob.id }
$copying = @($activity.processes | Where-Object { $_.state -eq 'Copying' })
Check ($activity.running -and $copying.Count -eq 1 -and $copying[0].current -like '*\d*\f*.txt' -and $activity.lines.Count -gt 0) "activity shows the copy: $($copying[0].current), $($activity.files) files, $($activity.lines.Count) lines"
$svcPid = (Get-CimInstance Win32_Service -Filter "Name='AGS-Copy'").ProcessId
Stop-Process -Id $svcPid -Force
Start-Sleep -Seconds 3
$orphans = @(Get-CimInstance Win32_Process -Filter "Name='robocopy.exe'" | Where-Object { $_.CommandLine -like '*slowcopy*' })
Check ($orphans.Count -eq 0) "robocopy ended with the service ($($orphans.Count) left)"
WaitFor { @(Call 'history.list' @{ id = $cjob.id } | Where-Object { $_.trigger -eq 'Resumed' }).Count -gt 0 } 420 'the watchdog to resume the job' | Out-Null
WaitFor { -not (JobStatus $cjob.id).running } 600 'the resumed run to finish' | Out-Null
$runs = @(Call 'history.list' @{ id = $cjob.id })
$resumed = $runs | Where-Object { $_.trigger -eq 'Resumed' } | Select-Object -First 1
$cut = $runs | Where-Object { $_.trigger -eq 'Manual' } | Select-Object -First 1
Check ($resumed.outcome -eq 'Success') "resumed run: $($resumed.outcome): $($resumed.message)"
Check ($cut.outcome -eq 'Failed' -and $cut.message -like '*watchdog*') "interrupted run recorded: $($cut.message)"
Check ((Get-ChildItem $slowCopy -Recurse -File).Count -eq 30000) 'every file copied by the resumed run'
Remove-Item -Recurse -Force $watchdogKey
Restart-Service 'AGS-Copy-Watchdog'

Step 'Installer properties: configuration file, its password, no tray'
$configFile = "$work\msi-config.agscopy"
$msiConfig = (Get-Content $exportFile -Raw | ConvertFrom-Json)
$msiConfig.jobs = @($msiConfig.jobs | Where-Object { $_.name -eq 'e2e-encrypted' })
$msiConfig.jobs[0].name = 'e2e-msi'
[IO.File]::WriteAllText($configFile, ($msiConfig | ConvertTo-Json -Depth 30))
$p = Start-Process msiexec.exe -ArgumentList "/i `"$((Resolve-Path $Msi).Path)`" /qn REINSTALL=ALL REINSTALLMODE=omus CONFIG=`"$configFile`" CONFIGPASSWORD=`"file password 123`" TRAY=0 /l*v `"$env:TEMP\agscopy-reinstall.log`"" -Wait -PassThru
Check ($p.ExitCode -eq 0) "msiexec with CONFIG, CONFIGPASSWORD and TRAY=0: exit code $($p.ExitCode)"
$leaks = @(Select-String -Path "$env:TEMP\agscopy-reinstall.log" -Pattern 'file password 123' -SimpleMatch)
foreach ($l in $leaks) { Write-Host ("     log line {0}: {1}" -f $l.LineNumber, ($l.Line -replace 'file password 123', '*****')) }
Check ($leaks.Count -eq 0) 'the password is not in the installer log'
Check (-not (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'AGS-Copy' -ErrorAction SilentlyContinue)) 'no tray at logon with TRAY=0'
Restart-Service 'AGS-Copy'
WaitFor { Call 'status' } 60 'the service pipe' | Out-Null
WaitFor { @((Call 'jobs.list') | Where-Object { $_.name -eq 'e2e-msi' }).Count -eq 1 } 120 'the job of the installer configuration' | Out-Null
$m = (Call 'jobs.list') | Where-Object { $_.name -eq 'e2e-msi' }
Check ($m.encryption.hasPassword) 'applied with the passwords the file password opened'
$setup = Get-ItemProperty 'HKLM:\SOFTWARE\AGS-Copy\Setup'
Check ($setup.ConfigFile -eq $configFile -and -not $setup.ConfigPassword -and $setup.Tray -eq '0') 'the password left the registry; file and tray choice kept'
# Read as SIDs: names such as ALL APPLICATION PACKAGES cannot be translated back.
$keyAcl = (Get-Acl 'HKLM:\SOFTWARE\AGS-Copy\Setup').GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) | ForEach-Object { $_.IdentityReference.Value } | Sort-Object -Unique
Check (@($keyAcl | Where-Object { $_ -notin 'S-1-5-18', 'S-1-5-32-544' }).Count -eq 0) "the Setup key is for SYSTEM and Administrators only ($($keyAcl -join ', '))"

Step 'Security: links users made, and a program posing as the service'
$lnkSrc = "$work\lnk-src"; $lnkDst = "$work\lnk-dst"; $outside = "$work\lnk-outside"
New-Item -ItemType Directory -Force "$lnkSrc\pwn", "$lnkSrc\fine", $lnkDst, $outside | Out-Null
[IO.File]::WriteAllText("$lnkSrc\pwn\evil.txt", 'must not land outside')
[IO.File]::WriteAllText("$lnkSrc\fine\ok.txt", 'fine')
[IO.File]::WriteAllText("$outside\precious.txt", 'stays')
# A junction owned by the Users group, as one a user who is not an administrator makes (mklink /J needs no privilege).
function UserJunction($path, $target) {
    New-Item -ItemType Junction -Path $path -Target $target | Out-Null
    & icacls.exe $path /setowner '*S-1-5-32-545' /L | Out-Null
    $LASTEXITCODE -eq 0
}
Check (UserJunction "$lnkDst\pwn" $outside) 'junction in the destination handed to the Users group'
$ljob = Call 'jobs.save' @{
    name = 'e2e-links'
    source = @{ path = $lnkSrc }
    destination = @{ path = $lnkDst }
    mode = 'Mirror'
    deletionConfirmed = $true
    options = @{ useShadowCopy = $false; keepVersions = $true }
}
foreach ($n in 1, 2) {
    $run = RunJob $ljob.id
    Check (-not (Test-Path "$outside\evil.txt")) "run $($n): robocopy wrote nothing through the junction a user made"
    Check ((Text "$outside\precious.txt") -eq 'stays') "run $($n): the mirror deleted nothing behind it"
    Check ((Text "$lnkDst\fine\ok.txt") -eq 'fine') "run $($n): the rest copied"
    Check ($run.outcome -eq 'Warning' -and $run.message -like '*junction*') "run $($n): the report names the link: $($run.outcome): $($run.message)"
}
Check (Test-Path "$lnkDst\pwn") 'the junction itself left in place'

$users = "$work\lnk-users-dst"
Check (UserJunction $users $outside) 'a destination that is itself a user''s junction'
$ujob = Call 'jobs.save' @{ name = 'e2e-link-dest'; source = @{ path = $lnkSrc }; destination = @{ path = $users }; mode = 'Copy'; options = @{ useShadowCopy = $false } }
$run = RunJob $ujob.id
Check ($run.outcome -eq 'Failed' -and -not (Test-Path "$outside\fine")) "a destination that is a user's junction is not written: $($run.outcome): $($run.message)"

$rt = "$work\lnk-restore"
New-Item -ItemType Directory -Force $rt | Out-Null
Check (UserJunction "$rt\fine" $outside) 'junction in the restore folder handed to the Users group'
$op = Call 'restore.start' @{ jobId = $ljob.id; items = @('fine'); target = $rt; overwrite = $true }
WaitFor { -not (Call 'restore.status' @{ id = $op.id }).running } 120 'the restore' | Out-Null
$r = Call 'restore.status' @{ id = $op.id }
Check (-not (Test-Path "$outside\ok.txt")) "a restore writes nothing through a user's junction ($($r.files) files, $($r.errorCount) errors $($r.error))"

# While the service is stopped any program may create its pipe: agscopy must send it nothing.
Stop-Service 'AGS-Copy-Watchdog'
Stop-Service 'AGS-Copy'
$fake = [System.IO.Pipes.NamedPipeServerStream]::new('AgsCopy.Service.v1', [System.IO.Pipes.PipeDirection]::InOut, 1, [System.IO.Pipes.PipeTransmissionMode]::Byte, [System.IO.Pipes.PipeOptions]::Asynchronous)
$connected = $fake.WaitForConnectionAsync()
$r = AgsCli status
$sent = 0
try {
    if ($connected.Wait(3000)) { $buf = [byte[]]::new(64); $read = $fake.ReadAsync($buf, 0, 64); if ($read.Wait(3000)) { $sent = $read.Result } }
}
catch { } # the client hung up: nothing to read
Check ($r.code -ne 0 -and $r.out -match 'not the service|il servizio') "agscopy refuses a pipe the service does not own: exit $($r.code) $($r.out.Trim())"
Check ($sent -eq 0) "nothing was sent to it ($sent bytes)"
# The service started while the name is taken gets its pipe once the program lets go.
Start-Service 'AGS-Copy'
Start-Sleep -Seconds 6
$fake.Dispose()
# agscopy connects at Identification level, like the GUI: its first request after the start must pass the admin check.
WaitFor { (AgsCli status).code -eq 0 } 60 'agscopy to reach the service after the impostor closed' | Out-Null
$r = AgsCli run e2e-links --wait
Check ($r.code -in 0, 1) "after a restart the first change from agscopy is allowed: exit $($r.code) $($r.out.Trim())"
Start-Service 'AGS-Copy-Watchdog'

# A junction an elevated administrator made (owned by Administrators) is still gone through.
$adminSrc = "$work\lnk-admin-src"; $adminDst = "$work\lnk-admin-dst"; $adminTarget = "$work\lnk-admin-target"
New-Item -ItemType Directory -Force "$adminSrc\mine", $adminDst, $adminTarget | Out-Null
[IO.File]::WriteAllText("$adminSrc\mine\m.txt", 'through the administrator''s junction')
New-Item -ItemType Junction -Path "$adminDst\mine" -Target $adminTarget | Out-Null
$ajob = Call 'jobs.save' @{ name = 'e2e-admin-link'; source = @{ path = $adminSrc }; destination = @{ path = $adminDst }; mode = 'Copy'; options = @{ useShadowCopy = $false } }
$run = RunJob $ajob.id
Check ($run.outcome -eq 'Success' -and (Text "$adminTarget\m.txt") -like 'through*') "an administrator's junction is followed as before: $($run.outcome): $($run.message)"

# Versions in a destination right below a drive root (C:\folder), the usual layout of a backup disk.
$shallowSrc = "$work\shallow-src"; $shallow = 'C:\agscopy-e2e-shallow'
New-Item -ItemType Directory -Force $shallowSrc | Out-Null
[IO.File]::WriteAllText("$shallowSrc\v.txt", 'first')
[IO.File]::WriteAllText("$shallowSrc\gone.txt", 'deleted later')
$vjob = Call 'jobs.save' @{ name = 'e2e-shallow'; source = @{ path = $shallowSrc }; destination = @{ path = $shallow }; mode = 'Mirror'; deletionConfirmed = $true; options = @{ useShadowCopy = $false; keepVersions = $true } }
$run = RunJob $vjob.id
Start-Sleep -Seconds 2
[IO.File]::WriteAllText("$shallowSrc\v.txt", 'second')
Remove-Item "$shallowSrc\gone.txt"
$run = RunJob $vjob.id
$kept = @(Get-ChildItem "$shallow\_AGS-Copy-Versions" -Directory -ErrorAction SilentlyContinue)
Check ($run.outcome -eq 'Success' -and $kept.Count -eq 1 -and (Text "$($kept[0].FullName)\v.txt") -eq 'first' -and (Text "$($kept[0].FullName)\gone.txt") -eq 'deleted later') "versions kept right below a drive root: $($run.outcome): $($run.message)"
Remove-Item -Recurse -Force $shallow -ErrorAction SilentlyContinue
$viewer = @((Call 'jobs.list') | Where-Object { $_.name -eq 'e2e-encrypted' })
# Its script is the failing one the import step gave it; what matters is that it is not the hidden text viewers get.
Check ($viewer.Count -eq 1 -and $viewer[0].scripts.before -and $viewer[0].scripts.before -notlike 'rem (hidden*') "administrators still see the scripts ($($viewer.Count) jobs named e2e-encrypted, script before: $($viewer[0].scripts.before))"

Step 'The Azure VM add-on installs only from the package of this version'
$addons = "$env:ProgramFiles\AGS-Copy\addons"
$vmAddon = ((AgsCli addon list --json).out | ConvertFrom-Json) | Where-Object { $_.name -eq 'vm' }
Check (-not $vmAddon.installed -and $vmAddon.available) 'not installed by the MSI, installable by this build'
Check (-not (Test-Path "$addons\vm")) 'no add-on folder after the installation'
$addonZip = (Get-Item (Join-Path (Split-Path (Resolve-Path $Msi).Path) 'AGS-Copy-Addon-vm-*.zip')).FullName
$forged = "$work\forged-addon.zip"
Copy-Item $addonZip $forged
[System.IO.File]::AppendAllText($forged, ' ')
$r = AgsCli addon install vm --file $forged
Check ($r.code -eq 4 -and -not (Test-Path "$addons\vm")) "a changed package is refused (exit $($r.code)): $($r.out.Trim())"
$r = AgsCli addon install vm --file $addonZip
Check ($r.code -eq 0) "installed from its zip: $($r.out.Trim())"
$vmAddon = ((AgsCli addon list --json).out | ConvertFrom-Json) | Where-Object { $_.name -eq 'vm' }
Check ($vmAddon.installed -and $vmAddon.wanted) "listed as installed ($($vmAddon.version)) and remembered for upgrades"
# Only the bits that write: Modify and FullControl include reading, which Users and app packages have everywhere
# in Program Files. Generic write and all (0x40000000, 0x10000000) come in rules that only folders below inherit.
$writeBits = [long]([Security.AccessControl.FileSystemRights]'WriteData, AppendData, WriteExtendedAttributes, WriteAttributes, DeleteSubdirectoriesAndFiles, Delete, ChangePermissions, TakeOwnership') -bor 0x40000000 -bor 0x10000000
$writers = (Get-Acl "$addons\vm").GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) |
    Where-Object { $_.AccessControlType -eq 'Allow' -and ([long]$_.FileSystemRights -band $writeBits) } |
    ForEach-Object { $_.IdentityReference.Value } | Sort-Object -Unique
Check (@($writers | Where-Object { $_ -notin 'S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464', 'S-1-3-0' }).Count -eq 0) "only SYSTEM, Administrators and TrustedInstaller write the add-on ($($writers -join ', '))"

Step 'An earlier point of a VM backup mounts through a differencing disk'
# A real NTFS disk in a fixed VHD; the file is changed in the VHD itself, and the differencing disk
# AGS-Copy writes holds the blocks as they were: Windows must mount it and read the old file.
$vhdDir = "$work\vhd"
New-Item -ItemType Directory -Force $vhdDir | Out-Null
$parent = "$vhdDir\disk.vhd"
# Not named DiskPart: PowerShell names ignore case, so the function would call itself instead of diskpart.exe.
function Invoke-DiskPart($lines) {
    Set-Content "$vhdDir\dp.txt" $lines -Encoding ascii
    diskpart.exe /s "$vhdDir\dp.txt" | Out-Null
    if ($LASTEXITCODE) { throw "diskpart failed: $lines" }
}
Invoke-DiskPart @("create vdisk file=`"$parent`" maximum=64 type=fixed", "select vdisk file=`"$parent`"", 'attach vdisk',
    'create partition primary', 'format fs=ntfs quick label=E2EVM', 'assign letter=Q')
$old = 'monday-' * 3000
[System.IO.File]::WriteAllText('Q:\a.txt', $old)
Invoke-DiskPart @("select vdisk file=`"$parent`"", 'detach vdisk')
$raw = [System.IO.File]::ReadAllBytes($parent)
$at = [System.Text.Encoding]::ASCII.GetString($raw).IndexOf($old)
Check ($at -gt 0) "file data found in the VHD at $at"
$start = [long]([math]::Floor($at / 4096) * 4096)
$length = [int]([math]::Ceiling(($at + $old.Length) / 4096) * 4096 - $start)
$before = [byte[]]::new($length)
[Array]::Copy($raw, $start, $before, 0, $length)
$new = [System.Text.Encoding]::ASCII.GetBytes('friday-' * 3000)
$f = [System.IO.File]::OpenWrite($parent); $f.Seek($at, 'Begin') | Out-Null; $f.Write($new, 0, $new.Length); $f.Dispose()

# Loaded from copies: a DLL of Program Files loaded here would keep this script running, and the uninstall
# below would close it (Restart Manager) to free the file.
$lib = "$work\lib"
New-Item -ItemType Directory -Force $lib | Out-Null
Copy-Item "$env:ProgramFiles\AGS-Copy\AgsCopy.Core.dll", "$addons\vm\AgsCopy.Vm.dll" $lib
Add-Type -Path "$lib\AgsCopy.Core.dll"
Add-Type -Path "$lib\AgsCopy.Vm.dll"
$child = "$vhdDir\point.vhd"
$blocks = [System.Collections.Generic.List[System.ValueTuple[long, byte[]]]]::new()
$blocks.Add([System.ValueTuple[long, byte[]]]::new($start, $before))
[AgsCopy.Vm.Vhd]::WriteDifferencing($child, $parent, $blocks)
function ReadOnlyMount($image) {
    $disk = Mount-DiskImage -ImagePath $image -Access ReadOnly -PassThru | Get-Disk
    if ($disk.IsOffline) { Set-Disk -Number $disk.Number -IsOffline $false }
    $part = Get-Partition -DiskNumber $disk.Number | Where-Object { $_.Size -gt 1MB } | Select-Object -First 1
    if (-not $part.DriveLetter) { $part | Add-PartitionAccessPath -AssignDriveLetter; $part = Get-Partition -DiskNumber $disk.Number -PartitionNumber $part.PartitionNumber }
    "$($part.DriveLetter):\"
}
$drive = ReadOnlyMount $parent
Check ((Get-Content "$drive\a.txt" -Raw) -eq ('friday-' * 3000)) 'the latest point reads the new file'
Dismount-DiskImage -ImagePath $parent | Out-Null
$drive = ReadOnlyMount $child
Check ((Get-Content "$drive\a.txt" -Raw) -eq $old) "the earlier point reads the file as it was ($drive)"
Dismount-DiskImage -ImagePath $child | Out-Null

Step 'Uninstall'
$p = Start-Process msiexec.exe -ArgumentList "/x `"$((Resolve-Path $Msi).Path)`" /qn" -Wait -PassThru
Check ($p.ExitCode -eq 0) "msiexec /x exit code $($p.ExitCode)"
Check (-not (Get-Service 'AGS-Copy' -ErrorAction SilentlyContinue)) 'AGS-Copy service removed'
Check (-not (Get-Service 'AGS-Copy-Watchdog' -ErrorAction SilentlyContinue)) 'watchdog service removed'
Check (Test-Path "$env:ProgramData\AGS-Copy\jobs.json") 'jobs kept in ProgramData'
Check (-not (Test-Path $addons)) 'the add-ons removed with AGS-Copy'

if ($failures.Count -gt 0) {
    Write-Host "`n$($failures.Count) check(s) failed:" -ForegroundColor Red
    $failures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    exit 1
}
Write-Host "`nAll end-to-end checks passed." -ForegroundColor Green
# Said outright: otherwise the step ends with the exit code of the last program run (agscopy's 1 for a warning).
exit 0
