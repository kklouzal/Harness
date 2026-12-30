#Requires -Version 5.1
<#
.SYNOPSIS
Installs and looks after Harness on Windows 11 Pro or Enterprise.
.DESCRIPTION
Harness runs in an Ubuntu virtual machine (Hyper-V) that this script makes and manages. Inside it, the Linux installer
(deploy/k3s/harness) does the rest. docs/install-windows.md is the user guide; docs/design/k3s-installer.md the design.

What it keeps on this computer, in C:\Program Files\Harness:
  bin\harness.cmd, harness.ps1   the command itself
  vm\                            Administrators only: the disk (harness.vhdx), the SSH key, the virtual machine's SSH identity and,
                                 until the first start is done, setup.iso (which also holds that identity's private half)
  backups\                       Administrators only: backups copied out of the virtual machine; they hold keys
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Position = 0)][string]$Command = 'help',
    [Parameter(Position = 1, ValueFromRemainingArguments = $true)][string[]]$Argument = @(),
    [string]$Name,
    [string]$Admin,
    [int]$MemoryGB,
    [int]$DiskGB = 100,
    [string]$DiskFolder,
    [string]$NetworkAdapter,
    [switch]$Yes
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# Ubuntu's own release image. DiskSha256 is the hash of the raw disk inside it, so what the virtual machine starts from is
# exactly what was tested. To move to a newer one, see docs/design/k3s-installer.md#windows.
$ImageUrl = 'https://cloud-images.ubuntu.com/releases/noble/release-20261213/ubuntu-24.04-server-cloudimg-amd64.img'
$ImageBytes = 607870464
$ImageSha256 = 'ce8aacfc51dca2628edf87901336f21d0443bb9961d8523e727f33d76c2c77e2'
$DiskSha256 = 'a48899c6ffc1eda0e4c988f69fc6a21084a9c16b4ca592038370c06159fd90ae'
$InstallerUrl = 'https://raw.githubusercontent.com/kklouzal/Harness/master/deploy/k3s/harness'

$MachineName = 'Harness'
$SwitchName = 'Harness'
$MadeByUs = 'Made by the Harness installer (harness.ps1)'
$MinMemoryGB = 8        # the Linux installer's own minimum
$MinComputerGB = 15     # a "16 GB" computer reports a little less
$MinFreeGB = 60
$KeepBackups = 7
$DiskFiles = '^(harness(_[^\\/]*)?\.a?vhdx|new\.vhdx|ubuntu\.(img|vhd))$' # the disk, and what it is made from
$FirstStartDone = '/etc/cloud/cloud-init.disabled'
$Answers = '/etc/harness-answers'
$GuestBackups = '/var/lib/harness/backups'

# Another folder only for the tests, which dot-source this script: what is in it decides what an Administrator's ssh starts.
$Root = if ($env:HARNESS_ROOT -and $MyInvocation.InvocationName -eq '.') { $env:HARNESS_ROOT } else { Join-Path $env:ProgramFiles 'Harness' }
$Vm = Join-Path $Root 'vm'
$Backups = Join-Path $Root 'backups'
$SetupDisc = Join-Path $Vm 'setup.iso'
$SshKey = Join-Path $Vm 'ssh_key'
$HostKey = Join-Path $Vm 'host_key'
$SshConfig = Join-Path $Vm 'ssh_config'
$DiskPlace = Join-Path $Vm 'disk_folder' # names the folder of the disk
$System32 = "$env:SystemRoot\System32"
$Ssh = "$System32\OpenSSH\ssh.exe"
$Scp = "$System32\OpenSSH\scp.exe"
$SshKeygen = "$System32\OpenSSH\ssh-keygen.exe"
$Curl = "$System32\curl.exe"
$WindowsPowerShell = "$System32\WindowsPowerShell\v1.0\powershell.exe"

$script:Address = ''            # the virtual machine's, once Connect-Machine has found it
$script:ServerStopped = $false  # by uninstall, for its backup
$script:Unattended = [bool]$Yes

# --- output and questions -------------------------------------------------------------------------------------------

function Show-Step([string]$Text) { Write-Host "==> $Text" -ForegroundColor Cyan }
function Show-Info([string]$Text) { Write-Host "    $Text" }
function Show-Good([string]$Text) { Write-Host '  ok ' -ForegroundColor Green -NoNewline; Write-Host $Text }
function Show-Problem([string]$Text) { Write-Host '  !! ' -ForegroundColor Red -NoNewline; Write-Host $Text }
function Show-Warning([string]$Text) { Write-Host "warning: $Text" -ForegroundColor Yellow }
function Show-Failure([string]$Text) { Write-Host 'error: ' -ForegroundColor Red -NoNewline; Write-Host $Text }
function Show-Line([string]$Text = '') { Write-Host $Text }

function Read-Answer([string]$Question, [string]$Default) {
    if ($script:Unattended) { return $Default }
    $answer = Read-Host "$Question [$Default]"
    if ($answer) { $answer.Trim() } else { $Default }
}
function Read-Choice([string]$Question, [string]$Default = 'yes') { (Read-Answer "$Question yes or no" $Default) -match '^y(es)?$' }

# --- programs -------------------------------------------------------------------------------------------------------

# Runs a program: with -Show in this window, otherwise returning what it wrote. Not through PowerShell's pipeline, where
# Windows PowerShell makes an error of anything a program writes to its error output.
function Invoke-Program([string]$File, [string[]]$With, [switch]$Show) {
    $line = foreach ($part in $With) {
        if ($part -match '"') { throw "a program argument may not contain a double quote: $part" }
        if ($part -eq '' -or $part -match '\s') { '"' + $part + '"' } else { $part }
    }
    $start = New-Object Diagnostics.ProcessStartInfo $File, ($line -join ' ')
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = -not $Show
    $start.RedirectStandardError = -not $Show
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = ''; $errors = ''
        if (-not $Show) {
            $pending = $process.StandardError.ReadToEndAsync()
            $output = $process.StandardOutput.ReadToEnd()
            $errors = $pending.Result
        }
        $process.WaitForExit()
        [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $output; Errors = $errors.Trim() }
    }
    finally { $process.Dispose() }
}

# Runs a command in the virtual machine as the user harness, who may use sudo without a password.
function Invoke-Guest([string]$Line, [switch]$Show) {
    $with = @('-F', $SshConfig, '-o', "HostName=$script:Address")
    if (-not $Show) { $with += '-n' }
    elseif (-not ([Console]::IsInputRedirected -or [Console]::IsOutputRedirected)) { $with += '-t' }
    $with += 'harness'
    if ($Line) { $with += $Line } # without one, ssh opens a command line there
    Invoke-Program $Ssh $with -Show:$Show
}

function Copy-Guest([string]$From, [string]$To) {
    (Invoke-Program $Scp @('-F', $SshConfig, '-o', "HostName=$script:Address", $From, $To) -Show).ExitCode -eq 0
}

# --- checks before anything changes ---------------------------------------------------------------------------------

function Test-Elevated {
    $me = New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())
    $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-ComputerFact([string]$Folder) {
    $system = Get-CimInstance -ClassName Win32_OperatingSystem
    $computer = Get-CimInstance -ClassName Win32_ComputerSystem
    $processor = @(Get-CimInstance -ClassName Win32_Processor)[0]
    $feature = Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All
    $drive = New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($Folder))
    [pscustomobject]@{
        Edition = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').EditionID
        Build = [int]$system.BuildNumber
        Architecture = $env:PROCESSOR_ARCHITECTURE
        MemoryGB = $computer.TotalPhysicalMemory / 1GB
        Processors = [int]$computer.NumberOfLogicalProcessors
        HypervisorRunning = [bool]$computer.HypervisorPresent
        VirtualizationOn = [bool]$processor.VirtualizationFirmwareEnabled
        NestedPages = [bool]$processor.SecondLevelAddressTranslationExtensions
        HyperV = if ($feature) { "$($feature.State)" } else { 'Absent' }
        SshClient = Test-Path $Ssh
        Drive = $drive.Name
        DriveFormat = $drive.DriveFormat
        FreeGB = $drive.AvailableFreeSpace / 1GB
    }
}

# Everything that is wrong at once, each with what to do about it.
function Get-ComputerProblem($Fact) {
    if ($Fact.Architecture -ne 'AMD64') { 'Harness needs a 64-bit Intel or AMD processor and 64-bit PowerShell; Windows on Arm is not supported.' }
    if ($Fact.Edition -like 'Server*') { 'This is Windows Server. The Windows installer supports Windows 11 Pro and Enterprise.' }
    elseif ($Fact.Edition -like 'Core*') { 'This is Windows Home, which has no Hyper-V. Upgrade to Windows 11 Pro (Settings > System > Activation), or install Harness on a Linux computer.' }
    elseif ($Fact.Build -lt 22000) { 'Harness needs Windows 11. Upgrade first (Settings > Windows Update).' }
    if (-not $Fact.HypervisorRunning) {
        # Once a hypervisor runs, Windows no longer reports these two.
        if (-not $Fact.VirtualizationOn) { 'Virtualization is turned off in this computer''s firmware. Restart into the BIOS or UEFI settings and turn on "Intel VT-x" or "AMD-V" (also called "SVM Mode").' }
        elseif (-not $Fact.NestedPages) { 'This processor is too old for Hyper-V (it lacks second-level address translation).' }
        elseif ($Fact.HyperV -eq 'Enabled') { 'Hyper-V is installed but not running. Restart Windows. If that does not help, run: bcdedit /set hypervisorlaunchtype auto  and restart again.' }
    }
    if ($Fact.HyperV -eq 'EnablePending') { 'Hyper-V is waiting for a restart. Restart Windows.' }
    if ($Fact.MemoryGB -lt $MinComputerGB) { 'Harness on Windows needs a computer with 16 GB of memory or more; this one has {0:0} GB.' -f $Fact.MemoryGB }
    if ($Fact.FreeGB -lt $MinFreeGB) { 'Drive {0} has {1:0} GB free and Harness needs {2} GB. Free some space, or choose another drive, for example: -DiskFolder D:\Harness' -f $Fact.Drive, $Fact.FreeGB, $MinFreeGB }
    if ($Fact.DriveFormat -notin 'NTFS', 'ReFS') { 'Drive {0} is formatted as {1}. Choose a drive formatted as NTFS, for example: -DiskFolder D:\Harness' -f $Fact.Drive, $Fact.DriveFormat }
    if (-not $Fact.SshClient) { 'The Windows OpenSSH client is missing. Add it in Settings > System > Optional features ("OpenSSH Client").' }
}

# The network adapter the virtual machine shares, and the switch on it if it already has one: an adapter can carry only one.
function Get-LanAdapter([string]$Wanted) {
    $switches = @(Get-VMSwitch -SwitchType External)
    $adapters = @(foreach ($adapter in Get-NetAdapter -Physical | Where-Object { $_.Status -eq 'Up' }) {
        $bound = @($switches | Where-Object { $_.NetAdapterInterfaceDescription -eq $adapter.InterfaceDescription } | ForEach-Object { $_.Name })
        $route = @(Get-NetRoute -InterfaceIndex $adapter.ifIndex -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue)
        if ($bound -or $route -or $adapter.Name -eq $Wanted) {
            # NDIS physical media: 1 and 9 are Wi-Fi, 8 is mobile broadband, 10 is Bluetooth.
            [pscustomobject]@{ Name = $adapter.Name; Switch = "$bound"; Wireless = $adapter.NdisPhysicalMedium -in 1, 8, 9, 10 }
        }
    })
    if ($Wanted) {
        $chosen = @($adapters | Where-Object { $_.Name -eq $Wanted })
        if (-not $chosen) { throw "There is no connected network adapter called '$Wanted'. Connected: $(($adapters | ForEach-Object { $_.Name }) -join ', ')" }
        return $chosen[0]
    }
    $wired = @($adapters | Where-Object { -not $_.Wireless })
    if ($wired) { return $wired[0] }
    if ($adapters) {
        throw ("This computer is on the network only through '$($adapters[0].Name)' (wireless). Harness gets its own address on your network, " +
            "which works reliably only on a cable: connect one and run this again. To try it without: -NetworkAdapter '$($adapters[0].Name)'")
    }
    throw 'This computer has no network connection with a router. Connect it with a network cable and run this again.'
}

# The folder is closed to everyone but Administrators, so it must not be a drive or hold anything else.
function Get-DiskFolder([string]$Wanted) {
    $folder = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Wanted)
    $others = @(Get-ChildItem -LiteralPath $folder -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -notmatch $DiskFiles })
    if ($folder -eq [IO.Path]::GetPathRoot($folder) -or $others) { throw 'Choose a new or empty folder for the disk, for example: -DiskFolder D:\Harness' }
    $folder.TrimEnd('\', '/')
}

function Test-NameTaken([string]$HostName) {
    try { @([Net.Dns]::GetHostAddresses($HostName)).Count -gt 0 } catch { $false }
}

function Enable-HyperV {
    Show-Info 'Harness runs in a virtual machine. That needs Hyper-V, a part of Windows that is turned off on this computer.'
    Show-Info 'VirtualBox and VMware may run slower, or not at all, while it is on.'
    if (-not (Read-Choice 'Turn on Hyper-V? Windows must restart afterwards.')) { throw 'Nothing was changed.' }
    Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart | Out-Null
    Show-Good 'Hyper-V is turned on. After the restart, run the same command again.'
    if (Read-Choice 'Restart Windows now? Save your work first.' 'no') { Restart-Computer }
}

# --- the disk -------------------------------------------------------------------------------------------------------

# Ubuntu publishes qcow2, which Hyper-V does not read and Windows has no program for. This reads what a published image
# contains (version 3, one file, zlib) and refuses anything else; Add-MachineDisk checks the result against a known hash.
function Expand-Qcow([string]$Source, [string]$Destination) {
    $in = [IO.File]::OpenRead($Source)
    $out = [IO.File]::Create($Destination)
    try {
        # The file is big-endian. Reversed as a whole, a block gives its 64-bit words back in the opposite order.
        $read = {
            param([uint64]$At, [int]$Count)
            $block = New-Object byte[] $Count
            $in.Position = $At
            for ($done = 0; $done -lt $Count; $done += $got) {
                $got = $in.Read($block, $done, $Count - $done)
                if ($got -eq 0) { throw 'The Ubuntu image ends too early.' }
            }
            [Array]::Reverse($block)
            , $block
        }
        $header = & $read 0 104
        $word = { param([int]$At) [BitConverter]::ToUInt32($header, 100 - $At) }
        $long = { param([int]$At) [BitConverter]::ToUInt64($header, 96 - $At) }
        $bits = & $word 20
        # Magic, version, no backing file, no encryption, no incompatible feature (another compression, external data).
        if ((& $word 0) -ne 0x514649FB -or (& $word 4) -ne 3 -or (& $long 8) -ne 0 -or (& $word 32) -ne 0 -or
            (& $long 72) -ne 0 -or $bits -ne 16) { throw 'The Ubuntu image has a form this script does not know.' }
        $size = & $long 24
        $cluster = 65536
        $offsets = [uint64]0x00FFFFFFFFFFFE00
        $compressed = [uint64]0x4000000000000000
        $plain = New-Object byte[] $cluster
        $out.SetLength($size)
        $tables = & $word 36
        $level1 = & $read (& $long 40) ($tables * 8)
        for ($table = 0; $table -lt $tables; $table++) {
            $at = [BitConverter]::ToUInt64($level1, ($tables - 1 - $table) * 8) -band $offsets
            if ($at -eq 0) { continue }
            $level2 = & $read $at $cluster
            for ($index = 0; $index -lt 8192; $index++) {
                $entry = [BitConverter]::ToUInt64($level2, (8191 - $index) * 8)
                if ($entry -eq 0 -or $entry -eq 1) { continue } # nothing stored: zeros, as the new file already has
                if ($entry -band $compressed) {
                    # 54 bits of position, then how many more 512-byte sectors the data touches.
                    $in.Position = $entry -band [uint64]0x003FFFFFFFFFFFFF
                    $inflate = New-Object IO.Compression.DeflateStream $in, ([IO.Compression.CompressionMode]::Decompress), $true
                    try {
                        for ($done = 0; $done -lt $cluster; $done += $got) {
                            $got = $inflate.Read($plain, $done, $cluster - $done)
                            if ($got -eq 0) { throw 'The Ubuntu image has a damaged part.' }
                        }
                    }
                    finally { $inflate.Dispose() }
                }
                else {
                    if ($entry -band 1) { continue }
                    $in.Position = $entry -band $offsets
                    for ($done = 0; $done -lt $cluster; $done += $got) {
                        $got = $in.Read($plain, $done, $cluster - $done)
                        if ($got -eq 0) { throw 'The Ubuntu image ends too early.' }
                    }
                }
                $out.Position = ([uint64]$table * 8192 + $index) * $cluster
                $out.Write($plain, 0, $cluster)
            }
        }
    }
    finally { $out.Dispose(); $in.Dispose() }
}

# A raw disk with this 512-byte description at its end is a fixed-size VHD, which Hyper-V reads.
function Add-VhdFooter([string]$Path) {
    $size = (Get-Item -LiteralPath $Path).Length
    $footer = New-Object byte[] 512
    $put = {
        param([int]$At, [uint64]$Value, [int]$Bytes)
        for ($byte = $Bytes - 1; $byte -ge 0; $byte--) { $footer[$At + $byte] = [byte]($Value -band 255); $Value = $Value -shr 8 }
    }
    [Text.Encoding]::ASCII.GetBytes('conectix').CopyTo($footer, 0)
    & $put 8 2 4; & $put 12 0x00010000 4; & $put 16 ([uint64]::MaxValue) 8
    [Text.Encoding]::ASCII.GetBytes('win ').CopyTo($footer, 28)
    & $put 32 0x000A0000 4; [Text.Encoding]::ASCII.GetBytes('Wi2k').CopyTo($footer, 36)
    & $put 40 $size 8; & $put 48 $size 8
    # Cylinders, heads and sectors as the VHD specification derives them; only very old software reads them.
    $sectors = [Math]::Min([long]($size / 512), 65535 * 16 * 255)
    if ($sectors -ge 65535 * 16 * 63) { $track = 255; $heads = 16 }
    else {
        $track = 17; $heads = [Math]::Max(4, [Math]::Ceiling([Math]::Floor($sectors / 17) / 1024))
        if ([Math]::Floor($sectors / 17) -ge $heads * 1024 -or $heads -gt 16) { $track = 31; $heads = 16 }
        if ($track -eq 31 -and [Math]::Floor($sectors / 31) -ge $heads * 1024) { $track = 63; $heads = 16 }
    }
    & $put 56 ([Math]::Floor([Math]::Floor($sectors / $track) / $heads)) 2; & $put 58 $heads 1; & $put 59 $track 1
    & $put 60 2 4
    [Guid]::NewGuid().ToByteArray().CopyTo($footer, 68)
    $sum = 0; foreach ($byte in $footer) { $sum += $byte }
    & $put 64 ([uint32]::MaxValue - $sum) 4
    $out = [IO.File]::Open($Path, 'Append')
    try { $out.Write($footer, 0, 512) } finally { $out.Dispose() }
}

function Save-Image([string]$Path) {
    if (-not (Test-Path $Path) -or (Get-Item $Path).Length -lt $ImageBytes) {
        Show-Step 'Downloading Ubuntu 24.04 (580 MB)'
        $download = Invoke-Program $Curl @('--fail', '--location', '--retry', '5', '--continue-at', '-', '--output', $Path, $ImageUrl) -Show
        if ($download.ExitCode) { throw 'Ubuntu could not be downloaded. Check the internet connection and run the same command again; it goes on where it stopped.' }
    }
    if ((Get-FileHash -Path $Path -Algorithm SHA256).Hash -ne $ImageSha256) {
        Remove-Item $Path
        throw 'The downloaded Ubuntu was damaged, so it was deleted. Run the same command again.'
    }
}

# The disk gets its final name last: one that has it is complete, and was made after the setup disc that goes with it.
function Add-MachineDisk([string]$Folder, [int]$SizeGB) {
    $image = Join-Path $Folder 'ubuntu.img'
    $vhd = Join-Path $Folder 'ubuntu.vhd'
    $new = Join-Path $Folder 'new.vhdx'
    Save-Image $image
    Show-Step 'Preparing the disk (a few minutes)'
    foreach ($file in $vhd, $new) { if (Test-Path $file) { Remove-Item $file } }
    Expand-Qcow $image $vhd
    if ((Get-FileHash -Path $vhd -Algorithm SHA256).Hash -ne $DiskSha256) { throw 'The disk was not prepared correctly. Run the same command again.' }
    Add-VhdFooter $vhd
    Convert-VHD -Path $vhd -DestinationPath $new -VHDType Dynamic
    Resize-VHD -Path $new -SizeBytes ($SizeGB * 1GB)
    Move-Item -Path $new -Destination (Join-Path $Folder 'harness.vhdx')
    Remove-Item $image, $vhd
    Show-Good "a disk that grows to at most $SizeGB GB"
}

# --- the setup disc -------------------------------------------------------------------------------------------------

function Get-GuestTimeZone {
    # Windows' own name for the zone means nothing to Linux; this Windows interface gives the common one (Europe/Paris).
    $answer = Invoke-Program $WindowsPowerShell @('-NoProfile', '-Command',
        '[void][Windows.Globalization.Calendar,Windows.Globalization,ContentType=WindowsRuntime]; (New-Object Windows.Globalization.Calendar).GetTimeZone()')
    $zone = $answer.Output.Trim()
    if ($zone -match '^[A-Za-z0-9_+/-]+$') { return $zone }
    Show-Warning 'This computer''s time zone could not be read; Harness will use UTC. docs/install-windows.md says how to change it.'
    'Etc/UTC'
}

# cloud-init, which every Ubuntu cloud image runs at its first start, reads this.
function Get-UserData([string]$HostName, [string]$Admin, [string]$TimeZone, [string]$PublicKey, [string]$HostPrivate, [string]$HostPublic) {
    $text = @'
#cloud-config
hostname: {name}
timezone: {zone}
users:
  - name: harness
    gecos: Harness
    shell: /bin/bash
    lock_passwd: true
    sudo: ALL=(ALL) NOPASSWD:ALL
    ssh_authorized_keys:
      - {key}
disable_root: true
ssh_pwauth: false
ssh_keys:
  ed25519_private: |
{hostprivate}
  ed25519_public: {hostpublic}
write_files:
  # What was answered on Windows, for an install that was interrupted before the Linux installer had it.
  - path: {answers}
    content: |
      --hostname {hostname} --admin {admin}
  - path: /etc/apt/apt.conf.d/90harness
    content: |
      DPkg::Lock::Timeout "600";
  # Updates Ubuntu and adds the service that tells Windows this machine's address. It must match the running kernel, so a
  # new kernel is started first. A separate service, because cloud-init would not run it again if the power went off.
  - path: /usr/local/sbin/harness-first-start
    permissions: '0755'
    content: |
      #!/bin/bash
      set -e
      export DEBIAN_FRONTEND=noninteractive NEEDRESTART_SUSPEND=1
      apt-get update
      apt-get -y dist-upgrade
      apt-get -y install linux-cloud-tools-virtual
      if [ -e /run/reboot-required ]; then systemctl reboot; exit 0; fi
      # The setup disc is taken away after this, so cloud-init must not look for it again.
      touch {done}
  - path: /etc/systemd/system/harness-first-start.service
    content: |
      [Unit]
      Description=Prepare this machine for Harness
      Wants=network-online.target
      After=network-online.target
      ConditionPathExists=!{done}

      [Service]
      Type=oneshot
      ExecStart=/usr/local/sbin/harness-first-start
      Restart=on-failure
      RestartSec=15

      [Install]
      WantedBy=multi-user.target
runcmd:
  - systemctl daemon-reload
  - systemctl enable --now --no-block harness-first-start.service
'@
    $indented = (($HostPrivate.Trim() -split '\r?\n') | ForEach-Object { "    $_" }) -join "`n"
    $values = @{ name = ($HostName -split '\.')[0]; hostname = $HostName; admin = $Admin; answers = $Answers; zone = $TimeZone; key = $PublicKey.Trim(); hostprivate = $indented; hostpublic = $HostPublic.Trim(); done = $FirstStartDone }
    foreach ($entry in $values.GetEnumerator()) { $text = $text.Replace("{$($entry.Key)}", $entry.Value) }
    $text.Replace("`r`n", "`n") + "`n"
}

# Routers recognise a device by its MAC address; without dhcp-identifier Ubuntu names itself by something a reinstall changes.
function Get-NetworkConfig {
    @("version: 2", "ethernets:", "  lan:", "    match: {name: 'e*'}", "    dhcp4: true", "    dhcp-identifier: mac", "") -join "`n"
}

# A minimal ISO 9660 disc named CIDATA, where cloud-init looks for its files. Windows has no command that writes one.
function Write-Disc([string]$Path, [Collections.IDictionary]$File) {
    $sector = 2048
    $names = @($File.Keys | Sort-Object)
    $contents = @(foreach ($name in $names) { , [Text.Encoding]::ASCII.GetBytes($File[$name]) })
    $starts = @(); $next = 21
    foreach ($content in $contents) { $starts += $next; $next += [Math]::Ceiling($content.Length / $sector) }
    $disc = New-Object byte[] ($next * $sector)
    $number = {
        param([int]$At, [uint32]$Value, [int]$Bytes, [string]$Order = 'both')
        $little = [BitConverter]::GetBytes($Value)
        for ($byte = 0; $byte -lt $Bytes; $byte++) {
            if ($Order -ne 'big') { $disc[$At + $byte] = $little[$byte] }
            if ($Order -ne 'little') { $disc[$At + $byte + $(if ($Order -eq 'both') { $Bytes } else { 0 })] = $little[$Bytes - 1 - $byte] }
        }
    }
    $text = { param([int]$At, [string]$Value, [int]$Length) [Text.Encoding]::ASCII.GetBytes($Value.PadRight($Length)).CopyTo($disc, $At) }
    # One directory record: where a file or directory starts, its size, a date (1 January 2026) and its name.
    $record = {
        param([int]$At, [byte[]]$Id, [int]$Start, [int]$Size, [int]$Flags)
        $length = 33 + $Id.Length + (1 - $Id.Length % 2)
        $disc[$At] = $length; & $number ($At + 2) $Start 4; & $number ($At + 10) $Size 4
        $disc[$At + 18] = 126; $disc[$At + 19] = 1; $disc[$At + 20] = 1
        $disc[$At + 25] = $Flags; & $number ($At + 28) 1 2; $disc[$At + 32] = $Id.Length; $Id.CopyTo($disc, $At + 33)
        $length
    }
    # The volume description, its end mark, two (empty but for the root) path tables, and the root directory.
    $volume = 16 * $sector
    $disc[$volume] = 1; & $text ($volume + 1) 'CD001' 5; $disc[$volume + 6] = 1
    & $text ($volume + 8) 'LINUX' 32; & $text ($volume + 40) 'CIDATA' 32
    & $number ($volume + 80) $next 4
    & $number ($volume + 120) 1 2; & $number ($volume + 124) 1 2; & $number ($volume + 128) $sector 2; & $number ($volume + 132) 10 4
    & $number ($volume + 140) 18 4 'little'; & $number ($volume + 148) 19 4 'big'
    [void](& $record ($volume + 156) @(0) 20 $sector 2)
    & $text ($volume + 190) '' 623
    foreach ($date in 813, 830, 847, 864) { & $text ($volume + $date) $(if ($date -lt 847) { '2026010100000000' } else { '0000000000000000' }) 16 }
    $disc[$volume + 881] = 1
    $disc[17 * $sector] = 255; & $text (17 * $sector + 1) 'CD001' 5; $disc[17 * $sector + 6] = 1
    foreach ($table in 18, 19) {
        $disc[$table * $sector] = 1
        $order = if ($table -eq 18) { 'little' } else { 'big' }
        & $number ($table * $sector + 2) 20 4 $order; & $number ($table * $sector + 6) 1 2 $order
    }
    $at = 20 * $sector
    $at += & $record $at @(0) 20 $sector 2
    $at += & $record $at @(1) 20 $sector 2
    for ($index = 0; $index -lt $names.Count; $index++) {
        $at += & $record $at ([Text.Encoding]::ASCII.GetBytes($names[$index].ToUpperInvariant() + ';1')) $starts[$index] $contents[$index].Length 0
        $contents[$index].CopyTo($disc, $starts[$index] * $sector)
    }
    [IO.File]::WriteAllBytes($Path, $disc)
}

# The key this computer signs in with, the machine's own identity (so the first connection already knows whom it talks to),
# and the disc that carries both to it.
function Add-SetupDisc([string]$HostName, [string]$Admin) {
    foreach ($key in $SshKey, $HostKey) {
        foreach ($file in $key, "$key.pub") { if (Test-Path $file) { Remove-Item $file } }
        $made = Invoke-Program $SshKeygen @('-q', '-t', 'ed25519', '-N', '', '-C', 'harness', '-f', $key)
        if ($made.ExitCode) { throw "The SSH key could not be made: $($made.Errors)" }
    }
    $hostPublic = [IO.File]::ReadAllText("$HostKey.pub")
    [IO.File]::WriteAllText((Join-Path $Vm 'known_hosts'), "harness $hostPublic")
    # ssh reads quoted paths, with forward slashes.
    $place = $Vm.Replace('\', '/')
    [IO.File]::WriteAllText($SshConfig, (@('Host harness', '  User harness', "  IdentityFile ""$place/ssh_key""", '  IdentitiesOnly yes', '  BatchMode yes',
        "  UserKnownHostsFile ""$place/known_hosts""", '  GlobalKnownHostsFile none', '  HostKeyAlias harness', '  StrictHostKeyChecking yes',
        '  ConnectTimeout 10', '  ServerAliveInterval 15', '  ServerAliveCountMax 8', '  LogLevel ERROR', '') -join "`n"))
    Write-Disc $SetupDisc @{
        'user-data' = Get-UserData -HostName $HostName -Admin $Admin -TimeZone (Get-GuestTimeZone) -PublicKey ([IO.File]::ReadAllText("$SshKey.pub")) `
            -HostPrivate ([IO.File]::ReadAllText($HostKey)) -HostPublic $hostPublic
        'meta-data' = "instance-id: harness-$([Guid]::NewGuid())`n"
        'network-config' = Get-NetworkConfig
    }
}

# --- the virtual machine --------------------------------------------------------------------------------------------

# Only Administrators and Windows itself (BA and SY, whatever the language of Windows). In one step, and with the owner: whoever
# made the folder before could otherwise give themselves access again, or already have it.
function Protect-Folder([string]$Path) {
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    $security = New-Object Security.AccessControl.DirectorySecurity
    $security.SetSecurityDescriptorSddlForm('O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)')
    try { Set-Acl -LiteralPath $Path -AclObject $security }
    catch { throw "The folder $Path could not be closed to other users: $($_.Exception.Message)" }
}

function Get-MachineDisk { @(Get-VMHardDiskDrive -VMName $MachineName | ForEach-Object { $_.Path })[0] }

# Nothing when there is none. A checkpoint renames the disk to harness_<id>.avhdx. The name of the disk proves little: Hyper-V
# itself calls the first one of a machine named Harness that. Ours has our note, or, until it gets it, the key made for it here.
function Get-Machine {
    if (-not (Get-Command Get-VM -ErrorAction SilentlyContinue)) { return }
    $machine = Get-VM -Name $MachineName -ErrorAction SilentlyContinue
    if ($machine -and ("$(Get-MachineDisk)" -notmatch '[\\/]harness(_[^\\/]*)?\.a?vhdx$' -or ($machine.Notes -ne $MadeByUs -and -not (Test-Path $SshConfig)))) {
        throw "There is already a virtual machine called $MachineName that this script did not make. Rename it in Hyper-V Manager, then run this again."
    }
    $machine
}

function Get-InstalledMachine {
    $machine = Get-Machine
    if (-not $machine) { throw 'Harness is not installed on this computer. Install it with: harness.ps1 install' }
    $machine
}

# The same on every install on this computer, so that the address reserved in the router stays right.
function Get-MacAddress {
    $id = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Cryptography').MachineGuid
    $hasher = [Security.Cryptography.SHA256]::Create()
    try { $hash = $hasher.ComputeHash([Text.Encoding]::ASCII.GetBytes("harness $id")) } finally { $hasher.Dispose() }
    '00155D{0:X2}{1:X2}{2:X2}' -f $hash[0], $hash[1], $hash[2] # 00-15-5D is Microsoft's range for Hyper-V
}

# Only while it is off. Safe to repeat: an install that was interrupted half-way sets everything again.
function Initialize-Machine([long]$Memory, [int]$Processors) {
    Set-VM -Name $MachineName -StaticMemory -MemoryStartupBytes $Memory -ProcessorCount $Processors -Notes $MadeByUs `
        -AutomaticStartAction Start -AutomaticStartDelay 0 -AutomaticStopAction ShutDown -AutomaticCheckpointsEnabled $false
    Set-VMFirmware -VMName $MachineName -EnableSecureBoot On -SecureBootTemplate MicrosoftUEFICertificateAuthority
    Set-VMNetworkAdapter -VMName $MachineName -StaticMacAddress (Get-MacAddress)
    if (Test-Path $SetupDisc) {
        if (Get-VMDvdDrive -VMName $MachineName) { Set-VMDvdDrive -VMName $MachineName -Path $SetupDisc }
        else { Add-VMDvdDrive -VMName $MachineName -Path $SetupDisc }
    }
}

function Invoke-MachineStart {
    $state = "$((Get-VM -Name $MachineName).State)"
    if ($state -eq 'Running') { return }
    # Hyper-V pauses a machine whose drive is full. That one is resumed, not started.
    try { if ($state -like 'Paused*') { Resume-VM -Name $MachineName } else { Start-VM -Name $MachineName } }
    catch { throw "The virtual machine did not start: $($_.Exception.Message) If memory is short, close some programs and run this again." }
}

function Get-MachineAddress {
    @(Get-VMNetworkAdapter -VMName $MachineName | ForEach-Object { $_.IPAddresses } |
        Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+$' -and $_ -notlike '169.254.*' })[0]
}

# Finds the address the virtual machine reports and waits until the given command succeeds there.
function Connect-Machine([int]$Minutes = 5, [string]$Until = 'true') {
    # Without this the wait would run its whole time and then blame the network.
    $state = "$((Get-VM -Name $MachineName).State)".ToLowerInvariant()
    if ($state -ne 'running') { throw "The virtual machine is not running (it is $state). Start it with: harness start" }
    $started = Get-Date
    $told = 0
    $answer = $null
    do {
        $script:Address = Get-MachineAddress
        if ($script:Address) {
            $answer = Invoke-Guest $Until
            if ($answer.ExitCode -eq 0) { return }
        }
        Start-Sleep -Seconds 5
        $waited = [int][Math]::Floor(((Get-Date) - $started).TotalMinutes)
        if ($waited -gt $told) { Show-Info "still waiting ($waited min)"; $told = $waited }
    } while ($waited -lt $Minutes)
    if (-not $answer) {
        throw ("The virtual machine runs but reported no network address within $Minutes minutes. It gets one from your router and needs the internet at its first start. " +
            'Check the cable, then run the same command again. Its screen: open Hyper-V Manager and double-click Harness.')
    }
    throw "The virtual machine at $script:Address did not get ready within $Minutes minutes. Run the same command again. $($answer.Errors)"
}

# After a start Harness needs a minute or two. Without waiting, doctor would find parts missing that are only still starting,
# and --fix would restart them. A machine that has been up for five minutes is not still starting. True when Harness answers.
function Wait-Harness {
    (Invoke-Guest ('. /etc/harness/site.env && until curl -fsk -m 5 -o /dev/null --resolve $HOSTNAME:443:$ADDRESS https://$HOSTNAME/api/health/ready; ' +
        'do [ $(cut -d. -f1 /proc/uptime) -lt 300 ] || exit 1; sleep 3; done')).ExitCode -eq 0
}

# --- the command itself ---------------------------------------------------------------------------------------------

function Edit-PathList([string]$List, [string]$Folder, [switch]$Remove) {
    $kept = @($List -split ';' | Where-Object { $_ -and $_.TrimEnd('\') -ne $Folder })
    if (-not $Remove) { $kept += $Folder }
    $kept -join ';'
}

# In the registry directly: the usual interface would replace entries such as %SystemRoot% by today's value.
function Edit-MachinePath([switch]$Remove) {
    $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager\Environment', $true)
    try {
        $before = [string]$key.GetValue('Path', '', 'DoNotExpandEnvironmentNames')
        $after = Edit-PathList $before (Join-Path $Root 'bin') -Remove:$Remove
        if ($after -eq $before) { return }
        $key.SetValue('Path', $after, $key.GetValueKind('Path'))
    }
    finally { $key.Dispose() }
    # Setting any variable this way tells running programs, so that a new terminal finds the command.
    [Environment]::SetEnvironmentVariable('HARNESS_INSTALLER', $null, 'Machine')
}

# In a folder of its own: PowerShell would otherwise prefer harness.ps1 over harness.cmd, and Windows refuses scripts by default.
function Install-Command {
    $bin = Join-Path $Root 'bin'
    New-Item -ItemType Directory -Path $bin -Force | Out-Null
    $script = Join-Path $Root 'harness.ps1'
    if ($PSCommandPath -ne $script) { Copy-Item -LiteralPath $PSCommandPath -Destination $script -Force }
    [IO.File]::WriteAllText((Join-Path $bin 'harness.cmd'),
        # By its full path: a bare name would first be looked for in the folder the Administrator happens to be in.
        "@""%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"" -NoProfile -ExecutionPolicy Bypass -File ""%~dp0..\harness.ps1"" %* & exit /b`r`n")
    Edit-MachinePath
}

# --- commands -------------------------------------------------------------------------------------------------------

function Show-Help {
    Write-Host @'
harness: run Harness on this Windows computer, in a virtual machine.
Use a terminal opened as administrator (right-click Start > Terminal (Admin)).

  harness install       set up everything; also safe to run again after an interruption
                        -Name <name>             open Harness at https://<name>.local/ (harness)
                        -Admin <username>        your Administrator account (admin)
                        -MemoryGB <n>            memory for the virtual machine (half of this computer's, 8 to 16)
                        -DiskGB <n>              the most its disk may grow to (100)
                        -DiskFolder <folder>     where its disk goes, for example D:\Harness
                        -NetworkAdapter <name>   the network adapter to share
                        -Yes                     ask nothing
  harness status        what is running, and where to open it
  harness doctor        check everything; --fix repairs what is safe to repair
  harness upgrade       update to the newest release (backs up first); --to <release> for a specific one
  harness backup        back up the database and keys, and copy the backup to this computer
  harness restore FILE  put a backup back; --as-is when nothing ran since it was taken
  harness logs [server|web|postgres|companion]
  harness start         start the virtual machine (it also starts with Windows)
  harness stop          shut the virtual machine down
  harness admin NAME    create the first Administrator and print a sign-in link
  harness recover NAME  print a new sign-in link when the first one expired or a password is lost
  harness shell         a command line inside the virtual machine
  harness uninstall     back up to this computer, then remove Harness and its virtual machine
'@
}

# An install takes longer than Windows waits before it sleeps when nobody touches the computer. Ends with this script.
function Block-Sleep {
    $kernel = Add-Type -Name Power -Namespace Harness -PassThru -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint state);'
    [void]$kernel::SetThreadExecutionState([uint32]2147483649) # ES_CONTINUOUS and ES_SYSTEM_REQUIRED
}

function Invoke-Install($Option) {
    if ($Option.Name -and $Option.Name -cnotmatch '^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)*$') {
        throw 'A name has lower-case letters, digits and hyphens, for example: -Name harness'
    }
    if ($Option.Admin -and $Option.Admin -notmatch '^[A-Za-z0-9._-]{3,64}$') { throw 'A username has 3 to 64 letters, digits, dots, underscores or hyphens.' }
    if ($Option.MemoryGB -and $Option.MemoryGB -lt $MinMemoryGB) { throw "Harness needs at least -MemoryGB $MinMemoryGB." }
    if ($Option.DiskGB -lt $MinFreeGB) { throw "Harness needs at least -DiskGB $MinFreeGB." }

    $machine = Get-Machine
    $admin = $Option.Admin
    $name = $Option.Name
    if (-not $machine) {
        Show-Step 'Checking this computer'
        $folder = if ($Option.DiskFolder) { Get-DiskFolder $Option.DiskFolder } else { $Vm }
        $fact = Get-ComputerFact $folder
        $problems = @(Get-ComputerProblem $fact)
        if ($problems) {
            $problems | ForEach-Object { Show-Problem $_ }
            throw 'Nothing was changed. After fixing this, run the same command again.'
        }
        Show-Good ('Windows 11, {0:0} GB of memory, {1:0} GB free on {2}' -f $fact.MemoryGB, $fact.FreeGB, $fact.Drive)
        $disk = Join-Path $folder 'harness.vhdx'
        if ((Test-Path $disk) -and -not (Test-Path $SshConfig)) {
            throw "$disk is there already, but not the key that opens what is on it. Move it away, or delete it if you do not need it, then run the same command again."
        }
        if ($fact.HyperV -ne 'Enabled') { Enable-HyperV; return }
        $lan = Get-LanAdapter $Option.NetworkAdapter
        if (-not $name) { $name = 'harness' }
        if ($name -notlike '*.*') { $name = "$name.local" }
        if ($name -like '*.local' -and (Test-NameTaken $name)) { throw "Another device on your network is already called $name. Choose another name, for example: -Name harness-pc" }
        $memory = if ($Option.MemoryGB) { $Option.MemoryGB } else { [Math]::Min(16, [Math]::Max($MinMemoryGB, [Math]::Floor($fact.MemoryGB / 2))) }
        if ($memory -gt $fact.MemoryGB - 4) { throw ('-MemoryGB {0} leaves Windows too little: this computer has {1:0} GB.' -f $memory, $fact.MemoryGB) }
        if (-not $admin) {
            $admin = Read-Answer 'Username for your Harness Administrator account' 'admin'
            if ($admin -notmatch '^[A-Za-z0-9._-]{3,64}$') { throw 'A username has 3 to 64 letters, digits, dots, underscores or hyphens.' }
        }

        Show-Step 'What will be made'
        Show-Info "A virtual machine with Ubuntu that starts with Windows and uses $memory GB of this computer's memory."
        Show-Info "Its disk in $folder; it grows as needed, to at most $($Option.DiskGB) GB."
        Show-Info "It joins your network through '$($lan.Name)' with an address of its own. You will open Harness at https://$name/"
        if ($lan.Wireless) { Show-Warning "'$($lan.Name)' is wireless. That is not tested, and some routers refuse it." }
        if (-not $lan.Switch) { Show-Info 'The network of this computer drops for a few seconds when it is set up, and with it a Remote Desktop session.' }
        if ($Option.DiskGB -gt $fact.FreeGB) { Show-Warning ('Drive {0} has {1:0} GB free, less than the disk may grow to. Keep an eye on it.' -f $fact.Drive, $fact.FreeGB) }
        if (-not (Read-Choice 'Go on?')) { throw 'Nothing was changed.' }

        Block-Sleep
        Install-Command
        Protect-Folder $Vm
        Protect-Folder $folder
        [IO.File]::WriteAllText($DiskPlace, $folder)
        if (-not (Test-Path $disk)) {
            Add-SetupDisc $name $admin
            Add-MachineDisk $folder $Option.DiskGB
        }
        if (-not $lan.Switch) {
            Show-Step "Sharing '$($lan.Name)' with the virtual machine"
            New-VMSwitch -Name $SwitchName -NetAdapterName $lan.Name -AllowManagementOS $true -Notes $MadeByUs | Out-Null
            $lan.Switch = $SwitchName
        }
        Show-Step 'Making the virtual machine'
        New-VM -Name $MachineName -Generation 2 -MemoryStartupBytes ($memory * 1GB) -VHDPath $disk -SwitchName $lan.Switch | Out-Null
        Initialize-Machine ($memory * 1GB) ([Math]::Min(8, $fact.Processors))
    }
    else {
        $fixed = @($Option.Given | Where-Object { $_ -in 'DiskGB', 'DiskFolder', 'NetworkAdapter' } | ForEach-Object { "-$_" })
        if ($fixed) { Show-Warning "$($fixed -join ', '): no effect, because the virtual machine exists already and keeps the disk and network adapter it was made with." }
        Block-Sleep
        Install-Command
        if ($machine.State -eq 'Off') {
            # Without our note, the install was interrupted before the machine got its settings.
            $memory = if ($Option.MemoryGB) { $Option.MemoryGB * 1GB } else { $machine.MemoryStartup }
            $processors = if ($machine.Notes -eq $MadeByUs) { $machine.ProcessorCount } else { [Math]::Min(8, [Environment]::ProcessorCount) }
            Initialize-Machine $memory $processors
        }
        elseif ($Option.MemoryGB) { throw "Stop Harness first to change its memory: harness stop, then harness install -MemoryGB $($Option.MemoryGB)" }
        if ($name -and $name -notlike '*.*') { $name = "$name.local" }
    }

    Invoke-MachineStart
    if (Test-Path $SetupDisc) {
        Show-Step 'Starting Ubuntu for the first time. It updates itself first, which takes 3 to 15 minutes'
        Connect-Machine 40 "test -e $FirstStartDone"
        # The disc has done its work, and holds the machine's private key.
        Get-VMDvdDrive -VMName $MachineName | Set-VMDvdDrive -Path $null
        Remove-Item $SetupDisc, $HostKey, "$HostKey.pub"
    }
    else { Connect-Machine }
    Show-Good "Ubuntu is running at $script:Address"

    # The Linux installer. With Harness there already, that machine's copy, which keeps the running release and what is not given.
    $given = ''
    if ($name) { $given += " --hostname $name" }
    if ($admin) { $given += " --admin $admin" }
    $installed = Invoke-Guest ("if [ -x /usr/local/bin/harness ]; then sudo harness install --yes --address $script:Address$given; " +
        "else curl -fsSL --retry 5 -o harness-installer $InstallerUrl && " +
        "sudo bash harness-installer install --yes --address $script:Address `$(cat $Answers)$given; fi") -Show
    if ($installed.ExitCode) { throw 'Harness was not installed completely (see above). Run the same command again; it goes on from there.' }

    $mac = (Get-MacAddress) -replace '(..)(?!$)', '$1-'
    Show-Line
    Show-Step 'Two more things'
    Show-Info "1. In your router, reserve the address $script:Address for the device $mac, so that it never changes."
    Show-Info '2. Harness sleeps when this computer does: Settings > System > Power > Screen, sleep & hibernate timeouts > Sleep: Never.'
    Show-Info 'From now on, in a new terminal opened as administrator: harness status, harness doctor, harness help.'
}

function Invoke-Status {
    $machine = Get-InstalledMachine
    Show-Line ('Virtual machine: {0}, {1:0} GB of memory, disk {2}' -f "$($machine.State)".ToLowerInvariant(), ($machine.MemoryStartup / 1GB), (Get-MachineDisk))
    if ($machine.State -ne 'Running') { Show-Info 'Start it with: harness start'; return 1 }
    Connect-Machine
    (Invoke-Guest 'sudo harness status' -Show).ExitCode
}

function Invoke-Doctor([string[]]$With) {
    $machine = Get-InstalledMachine
    Show-Step 'Windows'
    $failed = 0
    if ($machine.State -eq 'Running') { Show-Good 'the virtual machine is running' }
    elseif ($With -contains '--fix') { Invoke-MachineStart; Show-Good 'the virtual machine was off and has been started' }
    else { Show-Problem 'The virtual machine is not running. Start it with: harness start'; return 1 }
    $drive = New-Object IO.DriveInfo ([IO.Path]::GetPathRoot((Get-MachineDisk)))
    $free = $drive.AvailableFreeSpace / 1GB
    if ($free -ge 10) { Show-Good ('{0:0} GB free on {1}' -f $free, $drive.Name) }
    else { Show-Problem ('Only {0:0} GB free on {1}. Hyper-V pauses the virtual machine when it is full.' -f $free, $drive.Name); $failed = 1 }
    if (Test-Path $SetupDisc) { Show-Problem 'The first start was not finished. Run: harness install'; $failed = 1 }
    Connect-Machine
    Show-Good "the virtual machine answers at $script:Address"
    if (Wait-Harness) { Show-Good 'Harness answers over HTTPS' }
    else { Show-Problem 'Harness does not answer over HTTPS'; $failed = 1 }
    [Math]::Max($failed, (Invoke-Guest "sudo harness doctor $($With -join ' ')" -Show).ExitCode)
}

# Copies the newest backup in the virtual machine to this computer. Its name comes from the virtual machine, so it is checked.
function Save-Backup {
    $names = @((Invoke-Guest "sudo ls -1 $GuestBackups").Output -split '\r?\n' | Where-Object { $_ -match '^\d{8}T\d{6}Z(-[A-Za-z0-9-]+)?$' } | Sort-Object)
    if (-not $names) { throw 'There is no backup in the virtual machine.' }
    $name = $names[-1]
    Protect-Folder $Backups
    $target = Join-Path $Backups "$name.tar"
    Show-Step "Copying the backup to $target"
    try {
        $packed = Invoke-Guest "umask 077; sudo tar -C $GuestBackups -cf - $name > backup.tar"
        if ($packed.ExitCode) { throw "The backup could not be packed: $($packed.Errors)" }
        if (-not (Copy-Guest 'harness:backup.tar' "$target.partial")) { throw 'The backup could not be copied to this computer.' }
    }
    finally { [void](Invoke-Guest 'rm -f backup.tar') }
    Move-Item -Path "$target.partial" -Destination $target -Force
    Get-ChildItem -Path $Backups -Filter '*.tar' | Sort-Object Name -Descending | Select-Object -Skip $KeepBackups | Remove-Item
    Show-Good 'copied. It holds the keys of your Harness: keep a copy elsewhere, where you would keep passwords.'
}

function Invoke-Backup {
    [void](Get-InstalledMachine)
    Connect-Machine
    if ((Invoke-Guest 'sudo harness backup' -Show).ExitCode) { throw 'The backup failed (see above).' }
    Save-Backup
}

function Invoke-Restore([string[]]$With) {
    $asIs = if ($With -contains '--as-is') { '--as-is ' } else { '' }
    $sources = @($With | Where-Object { $_ -ne '--as-is' })
    if ($sources.Count -ne 1) {
        Show-Info "Backups in ${Backups}:"
        if (Test-Path $Backups) { Get-ChildItem -Path $Backups -Filter '*.tar' | Sort-Object Name | ForEach-Object { Show-Info "  $($_.Name)" } }
        throw 'usage: harness restore [--as-is] <backup file>'
    }
    $source = $sources[0]
    $inside = $source -match "^$GuestBackups/[A-Za-z0-9-]+$" # as upgrade and restore print it
    if (-not $inside) {
        if (-not (Test-Path -LiteralPath $source)) { $source = Join-Path $Backups $source }
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "There is no backup file $source" }
        $source = (Get-Item -LiteralPath $source).FullName
    }
    [void](Get-InstalledMachine)
    Connect-Machine
    if ($inside) { return (Invoke-Guest "sudo harness restore $asIs$source" -Show).ExitCode }
    $incoming = '/var/lib/harness/incoming'
    try {
        Show-Step 'Copying the backup into the virtual machine'
        if (-not (Copy-Guest $source 'harness:restore.tar')) { throw 'The backup could not be copied into the virtual machine.' }
        $unpacked = Invoke-Guest "sudo sh -c 'rm -rf $incoming && install -d -m 0700 $incoming && tar -C $incoming -xf restore.tar'"
        if ($unpacked.ExitCode) { throw "This is not a Harness backup: $($unpacked.Errors)" }
        (Invoke-Guest "sudo sh -c 'harness restore $asIs$incoming/*'" -Show).ExitCode
    }
    finally { [void](Invoke-Guest "sudo rm -rf $incoming restore.tar") }
}

function Invoke-Start {
    [void](Get-InstalledMachine)
    Invoke-MachineStart
    Connect-Machine
    Show-Good "the virtual machine is running at $script:Address"
    if (Wait-Harness) { Show-Good 'Harness is running' }
    else { Show-Problem 'Harness does not answer yet. Find out why with: harness doctor'; return 1 }
}

function Invoke-Stop {
    if ((Get-InstalledMachine).State -ne 'Off') {
        Show-Step 'Shutting the virtual machine down'
        Stop-VM -Name $MachineName -Force
    }
    Show-Good 'stopped. It starts again with Windows, or with: harness start'
}

# With the server stopped, so that nothing happens after the backup and it can be restored as it is.
function Save-LastBackup {
    Invoke-MachineStart
    Connect-Machine
    if ((Invoke-Guest 'test -x /usr/local/bin/harness').ExitCode) { Show-Info 'Harness was never installed in it, so there is nothing to back up.'; return }
    $script:ServerStopped = $true
    $server = 'app.kubernetes.io/name=harness,app.kubernetes.io/component=server'
    $stopped = Invoke-Guest ("sudo k3s kubectl -n harness scale deploy/harness-server --replicas=0 && " +
        "sudo k3s kubectl -n harness wait --for=delete pod -l $server --timeout=300s")
    if ($stopped.ExitCode) { throw "Harness could not be stopped: $($stopped.Errors)" }
    if ((Invoke-Guest 'sudo harness backup' -Show).ExitCode) { throw 'The backup failed (see above).' }
    Save-Backup
}

function Resume-Server {
    if ((Invoke-Guest 'sudo k3s kubectl -n harness scale deploy/harness-server --replicas=1').ExitCode) { Show-Warning 'Harness may still be stopped. Run: harness doctor --fix' }
}

function Invoke-Uninstall {
    $machine = Get-Machine
    $folder = if ($machine) { Split-Path -Parent (Get-MachineDisk) } elseif (Test-Path $DiskPlace) { [IO.File]::ReadAllText($DiskPlace) } else { $Vm }
    if ($machine) {
        $confirmed = $false
        try {
            try { Save-LastBackup }
            catch {
                Show-Warning "No backup was saved: $($_.Exception.Message)"
                Show-Info 'Without one, everything in Harness is lost for good.'
            }
            Show-Info "Removing Harness deletes the virtual machine and its disk in $folder, with everything in them."
            $confirmed = (Read-Host 'Type delete to go on') -ceq 'delete'
            if (-not $confirmed) { throw 'Nothing was removed.' }
        }
        finally { if ($script:ServerStopped -and -not $confirmed) { Resume-Server } } # also after Ctrl+C
        Show-Step 'Removing the virtual machine'
        if ((Get-VM -Name $MachineName).State -ne 'Off') { Stop-VM -Name $MachineName -TurnOff -Force }
        Remove-VM -Name $MachineName -Force
    }
    elseif (-not (Test-Path $Root)) { throw 'Harness is not installed on this computer.' }
    elseif ((Test-Path (Join-Path $folder 'harness.vhdx')) -and (Read-Host "The virtual machine is gone but its disk is still in $folder. Type delete to delete it") -cne 'delete') {
        throw 'Nothing was removed.'
    }
    Get-ChildItem -Path $folder -ErrorAction SilentlyContinue | Where-Object { $_.Name -match $DiskFiles } | Remove-Item -Force
    if (Test-Path $Vm) { Remove-Item $Vm -Recurse -Force }
    if ($folder -ne $Vm -and -not (Get-ChildItem -Path $folder -Force -ErrorAction SilentlyContinue)) { Remove-Item $folder -ErrorAction SilentlyContinue }

    # The switch only if it is ours and no other virtual machine has come to use it.
    if (Get-Command Get-VMSwitch -ErrorAction SilentlyContinue) {
        $ours = @(Get-VMSwitch -Name $SwitchName -ErrorAction SilentlyContinue | Where-Object { $_.Notes -eq $MadeByUs })
        if ($ours -and -not @(Get-VMNetworkAdapter -VMName * | Where-Object { $_.SwitchName -eq $SwitchName })) { Remove-VMSwitch -Name $SwitchName -Force }
    }
    Edit-MachinePath -Remove
    foreach ($item in 'bin', 'harness.ps1') { $path = Join-Path $Root $item; if (Test-Path $path) { Remove-Item $path -Recurse -Force } }
    if (-not (Get-ChildItem -Path $Root -Force)) { Remove-Item $Root }
    Show-Good 'Harness is removed. Hyper-V is still turned on.'
    if (Test-Path $Backups) { Show-Info "Your backups are still in $Backups" }
}

function Invoke-Main([string]$Name, [string[]]$With, $Option) {
    if ($Name -in 'help', '-h', '--help', '/?') { Show-Help; return 0 }
    $commands = 'install', 'status', 'doctor', 'upgrade', 'backup', 'restore', 'logs', 'start', 'stop', 'admin', 'recover', 'shell', 'uninstall'
    if ($Name -notin $commands) { Show-Help; return 64 }
    # Only what the Linux command takes; nothing here can end one command inside the virtual machine and begin another.
    if ($Name -ne 'restore') {
        $strange = @($With | Where-Object { $_ -notmatch '^[A-Za-z0-9._-]+$' })
        if ($strange) { Show-Problem "not understood: $($strange -join ' ')"; return 64 }
    }
    try {
        if (-not (Test-Elevated)) {
            throw 'This needs administrator rights. Right-click the Start button, choose "Terminal (Admin)", and run the same command there.'
        }
        $result = switch ($Name) {
            'install' { if ($With) { throw "not understood: $($With -join ' ') (see: harness help)" }; Invoke-Install $Option }
            'status' { Invoke-Status }
            'doctor' { Invoke-Doctor $With }
            'backup' { Invoke-Backup }
            'restore' { Invoke-Restore $With }
            'start' { Invoke-Start }
            'stop' { Invoke-Stop }
            'uninstall' { Invoke-Uninstall }
            'shell' { [void](Get-InstalledMachine); Connect-Machine; (Invoke-Guest '' -Show).ExitCode }
            default { [void](Get-InstalledMachine); Connect-Machine; (Invoke-Guest "sudo harness $Name $($With -join ' ')" -Show).ExitCode }
        }
        $last = @($result)[-1]
        if ($last -is [int]) { $last } else { 0 }
    }
    catch {
        Show-Failure $_.Exception.Message
        Write-Verbose ($_ | Out-String)
        Write-Verbose $_.ScriptStackTrace
        1
    }
}

# Dot-sourcing (tests) defines the functions without running a command.
if ($MyInvocation.InvocationName -ne '.') {
    exit (Invoke-Main -Name $Command -With @($Argument) -Option @{
            Name = $Name; Admin = $Admin; MemoryGB = $MemoryGB; DiskGB = $DiskGB; DiskFolder = $DiskFolder; NetworkAdapter = $NetworkAdapter
            Given = @($PSBoundParameters.Keys)
        })
}
