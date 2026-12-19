<#
.SYNOPSIS
Flashes epsilon_rp2040.uf2 onto a running RP2040 board (BTT SKR Pico) over USB, without the BOOT jumper.

.DESCRIPTION
Opens the board's serial port at 1200 baud, which makes the Epsilon firmware reboot into the RP2040's USB
bootloader; waits for the RPI-RP2 drive to appear; copies the .uf2 onto it. The RP2040 then restarts into the new
firmware on its own. The board can stay powered and plugged in throughout.

Close EpsilonDesktop first (or anything else holding the port): the port must be free to open.
If the board isn't running Epsilon firmware (or it has crashed), use the BOOT jumper once; later flashes work again.

.PARAMETER Port
The board's serial port, such as COM5.

.PARAMETER Uf2
The firmware to flash. Defaults to the rp2040 preset's build output.

.PARAMETER Build
Build the rp2040 preset first (cmake --build --preset rp2040, from src_mcu).

.EXAMPLE
powershell -ExecutionPolicy Bypass -File src_mcu\tools\flash_rp2040.ps1 -Port COM5 -Build
#>
param(
    [Parameter(Mandatory = $true)][string]$Port,
    [string]$Uf2 = '',
    [switch]$Build,
    [int]$TimeoutSeconds = 15
)

$ErrorActionPreference = 'Stop'
# $PSScriptRoot isn't set yet in parameter defaults on Windows PowerShell 5.1.
if (-not $Uf2) { $Uf2 = Join-Path $PSScriptRoot '..\build\rp2040\ports\rp2040\epsilon_rp2040.uf2' }

# Finds the bootloader's drive, or $null.
function Find-BootDrive {
    $volume = Get-Volume -ErrorAction SilentlyContinue |
        Where-Object { $_.FileSystemLabel -eq 'RPI-RP2' -and $_.DriveLetter } |
        Select-Object -First 1
    if ($null -eq $volume) { return $null }
    return "$($volume.DriveLetter):\"
}

if ($Build) {
    Push-Location (Join-Path $PSScriptRoot '..')
    try {
        cmake --build --preset rp2040
        if ($LASTEXITCODE -ne 0) { throw "The rp2040 build failed." }
    }
    finally { Pop-Location }
}

$Uf2 = (Resolve-Path $Uf2).Path
Write-Host "Firmware: $Uf2 ($((Get-Item $Uf2).LastWriteTime))"

$drive = Find-BootDrive
if ($null -eq $drive) {
    Write-Host "Rebooting the board on $Port into its bootloader..."
    $serial = New-Object System.IO.Ports.SerialPort $Port, 1200
    $opened = $false
    $openError = ''
    try {
        $serial.Open()
        $opened = $true
    }
    catch {
        $openError = $_.Exception.Message
        # A board already in its bootloader (jumper, or still mounting) has no serial port: give its drive a moment.
        $deadline = (Get-Date).AddSeconds(5)
        while ($null -eq ($drive = Find-BootDrive) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 250 }
    }
    if (-not $opened -and $null -eq $drive) {
        throw "Couldn't open $Port ($openError). Close EpsilonDesktop or anything else using the port, and check the port name."
    }
    # The firmware reboots as soon as it sees 1200 baud; the port vanishes under us, so closing may fail.
    try { $serial.Close() } catch { }
    $serial.Dispose()

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ($null -eq ($drive = Find-BootDrive)) {
        if ((Get-Date) -gt $deadline) {
            throw "The RPI-RP2 drive didn't appear within $TimeoutSeconds s. Is the board running Epsilon firmware? If not, use the BOOT jumper once."
        }
        Start-Sleep -Milliseconds 250
    }
}

Write-Host "Copying to $drive..."
try {
    Copy-Item $Uf2 -Destination $drive
}
catch {
    # The board restarts the moment the last block lands, which can cut the copy's tail off from Windows' view.
    if ($null -ne (Find-BootDrive)) { throw }
}
Write-Host "Done: the board restarts into the new firmware (the drive disappears; Windows may say the copy was interrupted)."
