param([int]$ServerProcess, [string]$DataDirectory, [switch]$Service, [switch]$LeaveStopped)
# Swaps a staged Melon release in once the server has exited, then starts it again. Files are renamed, not copied:
# each old file moves into .\previous and the new one takes its place, so a failure puts everything back. Running
# controllers don't block this (Windows lets a running exe be renamed); they start the new version themselves.
# Steps go to update-status.json in the data folder, which local controllers read while the server is down.
$ErrorActionPreference = 'Stop'
$stage = Get-Item -LiteralPath $PSScriptRoot
$root = $stage.Parent.FullName
if ($stage.Name -notmatch '^\.melon-update-[0-9a-f]{32}$') { throw 'Unexpected staging directory' }
$payload = Join-Path $stage.FullName 'payload'
$backup = Join-Path $stage.FullName 'previous'
$exe = Join-Path $root 'Server\MelonWebApi.exe'
$statusFile = Join-Path $DataDirectory 'update-status.json'
$previous = [Collections.Generic.List[string]]::new()
$installed = [Collections.Generic.List[string]]::new()
$clean = $false
$ready = $false
$keep = $false

function Write-Step([string]$step, [string]$message, [string]$errorText) {
    try {
        $status = if (Test-Path -LiteralPath $statusFile) { Get-Content -LiteralPath $statusFile -Raw | ConvertFrom-Json } else { [pscustomobject]@{ fromVersion = ''; toVersion = '' } }
        $record = [ordered]@{
            step = $step; message = $message; percent = -1
            fromVersion = $status.fromVersion; toVersion = $status.toVersion
            updatedUtc = [DateTime]::UtcNow.ToString('o'); error = $errorText
        }
        $temp = $statusFile + '.tmp'
        [IO.File]::WriteAllText($temp, ($record | ConvertTo-Json -Compress))
        Move-Item -LiteralPath $temp -Destination $statusFile -Force
    } catch { }
}

try {
    $process = if ($ServerProcess -gt 0) { Get-Process -Id $ServerProcess -ErrorAction SilentlyContinue }
    if ($process -and !$process.WaitForExit(120000)) { throw 'Melon did not stop within 2 minutes.' }
    $ready = $true
    Write-Step 'installing' 'Replacing Melon''s files' $null
    foreach ($component in 'Server','Controller','CLI','Installer') {
        if (!(Test-Path -LiteralPath (Join-Path $payload $component))) { continue }
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $payload $component) -File -Recurse) {
            $relative = $file.FullName.Substring($payload.Length + 1)
            $destination = Join-Path $root $relative
            $old = Join-Path $backup $relative
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
            if ([IO.File]::Exists($destination)) {
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($old)) | Out-Null
                [IO.File]::Move($destination, $old)
                $previous.Add($relative)
            }
            [IO.File]::Move($file.FullName, $destination)
            $installed.Add($relative)
        }
    }
    $clean = $true
    New-Item -ItemType File -Path (Join-Path $stage.FullName 'swapped') -Force | Out-Null
} catch {
    $_ | Out-File -LiteralPath (Join-Path $stage.FullName 'error.log') -Encoding utf8
    $cause = $_.Exception
    while ($cause.InnerException) { $cause = $cause.InnerException }
    foreach ($file in $installed) { try { [IO.File]::Delete((Join-Path $root $file)) } catch { } }
    # A file that can't go back stays in .\previous, so keep the stage folder for whoever fixes it by hand.
    foreach ($file in $previous) { try { [IO.File]::Move((Join-Path $backup $file), (Join-Path $root $file)) } catch { $keep = $true } }
    Write-Step 'failed' 'The update could not be installed, so the previous version was put back.' $cause.Message
}
if ($ready -and !$LeaveStopped) {
    # The new server marks the update done (or failed, if this is still the old version) once it is up.
    if ($clean) { Write-Step 'restarting' 'Starting the new version' $null }
    if ($Service) { Start-Service -Name Melon }
    else { Start-Process -FilePath $exe -ArgumentList @('--dataPath',('"'+$DataDirectory.TrimEnd('\')+'"')) -WorkingDirectory (Split-Path $exe) -WindowStyle Hidden }
} elseif ($clean) { Write-Step 'done' 'Updated. Melon was left stopped.' $null }
if (!$keep) {
    # Old controllers still running from .\previous keep that folder busy; the next update clears it.
    # If part of it stays behind, the marker tells the next update it's safe to remove.
    try { Remove-Item -LiteralPath $stage.FullName -Recurse -Force } catch { New-Item -ItemType File -Path (Join-Path $stage.FullName 'swapped') -Force -ErrorAction SilentlyContinue | Out-Null }
}
