# Builds consider-it-done into ~/.consider-it-done/bin, as 'consider-it-done' and 'cid'.
param([switch]$AddToPath)

$ErrorActionPreference = 'Stop'
$bin = Join-Path $HOME '.consider-it-done\bin'

# A run that is at work keeps the files open, and must not be cut off.
if (Get-Process -Name 'consider-it-done' -ErrorAction SilentlyContinue) {
    throw 'cid is at work in another terminal. Let it finish, then run this script again.'
}

dotnet publish (Join-Path $PSScriptRoot 'src\ConsiderItDone.Cli') -c Release -o $bin --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }

Set-Content -Path (Join-Path $bin 'cid.cmd') -Encoding ascii -Value '@"%~dp0consider-it-done.exe" %*'

$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
$onPath = ($userPath -split ';') -contains $bin
if ($AddToPath -and -not $onPath) {
    [Environment]::SetEnvironmentVariable('Path', ($userPath.TrimEnd(';') + ';' + $bin), 'User')
    Write-Host "Installed. $bin was added to your PATH; open a new terminal and run: cid"
} elseif ($onPath) {
    Write-Host 'Installed. Run: cid'
} else {
    Write-Host "Installed to $bin"
    Write-Host 'Add that folder to your PATH, or run this script again with -AddToPath.'
}
