#Requires -Version 5.1
<#
.SYNOPSIS
Installs and looks after Harness on Windows 11.
.DESCRIPTION
Harness runs on Linux, which Windows can run beside itself (the Windows Subsystem for Linux, WSL). This script gives Harness a
Linux of its own there, runs the Linux installer (deploy/k3s/harness) in it and connects it with this computer's network.
Install-Harness.bat starts it with a double click. docs/install-windows.md is the user guide; docs/design/k3s-installer.md the design.

What it keeps on this computer, in C:\Program Files\Harness:
  bin\harness.cmd, harness.ps1   the command itself
  settings.json                  the choices made at install, and what to take back at uninstall
  private\                       Administrators only: the SSH key to Harness's Linux
  linux\                         Administrators and Harness's account only: Linux's disk, and what its last start said
  backups\                       Administrators only: backups copied out of Linux; they hold keys
Outside it: the Windows account HarnessLinux with its profile, the scheduled tasks "Harness" and "Harness name", the forwarding of
three ports, two firewall rules, a Start menu entry and, if agreed to, Harness's certificate among those Windows trusts.
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Position = 0)][string]$Command = 'help',
    [Parameter(Position = 1, ValueFromRemainingArguments = $true)][string[]]$Argument = @(),
    [string]$Name,
    [string]$Admin,
    [int]$MemoryGB,
    [string]$DiskFolder,
    [switch]$Yes,
    [switch]$Window # in a window of its own, which would otherwise close with the last line
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# What this was tested with. A newer WSL is used as it is; see docs/design/k3s-installer.md#windows.
$WslVersion = [version]'3.0.5'
$WslUrl = 'https://github.com/microsoft/WSL/releases/download/3.0.5/wsl.3.0.5.0.x64.msi'
$WslSha256 = '2313efc5873e3f8552f42e77f950fabd913c0289078fa89d2100f3421a525eaa'
$UbuntuUrl = 'https://releases.ubuntu.com/24.04.5/ubuntu-24.04.5-wsl-amd64.wsl'
$UbuntuSha256 = 'bb415d824822c4b878125729af451a5d18fb13d1cf5cbed9a7393ad64ac6039e'
$InstallerUrl = 'https://raw.githubusercontent.com/kklouzal/Harness/master/deploy/k3s/harness'

$Distribution = 'Harness'
$Account = 'HarnessLinux'       # not Harness: Windows allows no account that is called like the computer
$MadeByUs = 'Runs Harness in the background (harness.ps1)' # at most 48 characters
$LinuxTask = 'Harness'
$NameTask = 'Harness name'
$SetupTask = 'Harness setup'
$CleanTask = 'Harness cleanup'
$RuleGroup = 'Harness'
$Ports = 80, 443, 8443
$MinMemoryGB = 8        # the Linux installer's own minimum
$MinComputerGB = 13     # a "16 GB" computer whose built-in graphics take their part reports about 14
$WindowsGB = 5          # what Windows keeps
$MinFreeGB = 60
$KeepBackups = 7
$GuestBackups = '/var/lib/harness/backups'
$Elsewhere = 10         # exit status: the command goes on in another window (Install-Harness.bat closes its own then)

# This script as it is running. The file it came from may be another one by the time it is installed: other programs of the user
# can write in their folder for temporary files, and a second double click downloads it anew.
$Source = $MyInvocation.MyCommand.ScriptBlock.Ast.Extent.Text
# Another folder only for the tests, which dot-source this script: what is in it decides what an Administrator's ssh starts.
$Root = if ($env:HARNESS_ROOT -and $MyInvocation.InvocationName -eq '.') { $env:HARNESS_ROOT } else { Join-Path $env:ProgramFiles 'Harness' }
$Private = Join-Path $Root 'private'
$Backups = Join-Path $Root 'backups'
$SettingsFile = Join-Path $Root 'settings.json'
$SshKey = Join-Path $Private 'ssh_key'
$SshConfig = Join-Path $Private 'ssh_config'
$System32 = "$env:SystemRoot\System32"
$Ssh = "$System32\OpenSSH\ssh.exe"
$Scp = "$System32\OpenSSH\scp.exe"
$SshKeygen = "$System32\OpenSSH\ssh-keygen.exe"
$Curl = "$System32\curl.exe"
$Netsh = "$System32\netsh.exe"
$Msiexec = "$System32\msiexec.exe"
$WindowsPowerShell = "$System32\WindowsPowerShell\v1.0\powershell.exe"

$script:Setting = $null         # what settings.json holds
$script:Address = ''            # Linux's own, once Connect-Linux has found it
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

function Join-Argument([string[]]$With) {
    $line = foreach ($part in $With) {
        if ($part -match '"') { throw "a program argument may not contain a double quote: $part" }
        if ($part -eq '' -or $part -match '\s') { '"' + $part + '"' } else { $part }
    }
    $line -join ' '
}

# Runs a program: with -Show in this window, otherwise returning what it wrote. Not through PowerShell's pipeline, where
# Windows PowerShell makes an error of anything a program writes to its error output.
function Invoke-Program([string]$File, [string[]]$With, [switch]$Show) {
    $start = New-Object Diagnostics.ProcessStartInfo $File, (Join-Argument $With)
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

# Runs a command in Harness's Linux, as root.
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

# Nothing uses the file before its checksum is right; the name says so.
function Save-Download([string]$What, [string]$Url, [string]$Path, [string]$Sha256) {
    if (Test-Path $Path) { return }
    Show-Step "Downloading $What"
    $download = Invoke-Program $Curl @('--fail', '--location', '--retry', '5', '--ssl-revoke-best-effort', '--continue-at', '-', '--progress-bar', '--output', "$Path.part", $Url) -Show
    if ($download.ExitCode) { throw "The download did not work. Check the internet connection and run this again; it goes on where it stopped." }
    if ($Sha256 -and (Get-FileHash -Path "$Path.part" -Algorithm SHA256).Hash -ne $Sha256) {
        Remove-Item "$Path.part"
        throw 'The download was damaged, so it was deleted. Run this again.'
    }
    Move-Item -Path "$Path.part" -Destination $Path
}

# --- administrators -------------------------------------------------------------------------------------------------

function Test-Elevated {
    $me = New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())
    $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

# The same command again, with an administrator's rights: Windows asks once and opens another window.
function Invoke-Elevated([string]$Name, [string[]]$With, $Option) {
    $line = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, $Name)
    # That window starts in another folder.
    $full = { param([string]$Path) $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path).TrimEnd('\') }
    foreach ($part in $With) { $line += if (Test-Path -LiteralPath $part -PathType Leaf) { & $full $part } else { $part } }
    foreach ($key in $Option.Given) {
        if ($key -eq 'Yes') { $line += '-Yes' }
        elseif ($key -in 'Name', 'Admin', 'MemoryGB', 'DiskFolder') {
            $line += "-$key"
            $line += if ($key -eq 'DiskFolder') { & $full $Option[$key] } else { "$($Option[$key])" }
        }
    }
    Show-Info 'Windows now asks whether PowerShell may change this computer. Answer Yes; it goes on in a new window.'
    try { Start-Process -FilePath $WindowsPowerShell -ArgumentList (Join-Argument ($line + '-Window')) -Verb RunAs }
    catch { throw 'Harness can only be set up with an administrator''s permission. Run this again and answer Yes.' }
}

# --- checks before anything changes ---------------------------------------------------------------------------------

function Get-ComputerFact([string]$Folder) {
    $system = Get-CimInstance -ClassName Win32_OperatingSystem
    $computer = Get-CimInstance -ClassName Win32_ComputerSystem
    $processor = @(Get-CimInstance -ClassName Win32_Processor)[0]
    $drive = New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($Folder))
    [pscustomobject]@{
        Edition = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').EditionID
        Build = [int]$system.BuildNumber
        Architecture = $env:PROCESSOR_ARCHITECTURE
        MemoryGB = $computer.TotalPhysicalMemory / 1GB
        HypervisorRunning = [bool]$computer.HypervisorPresent
        VirtualizationOn = [bool]$processor.VirtualizationFirmwareEnabled
        SshClient = Test-Path $Ssh
        Forwarding = "$((Get-Service -Name iphlpsvc).StartType)" -ne 'Disabled'
        Drive = $drive.Name
        DriveFormat = $drive.DriveFormat
        FreeGB = $drive.AvailableFreeSpace / 1GB
        Busy = @(Get-BusyPort)
    }
}

# Programs that already serve other devices on Harness's ports.
function Get-BusyPort {
    foreach ($port in $Ports) {
        $taken = @(Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue | Where-Object { $_.LocalAddress -notin '127.0.0.1', '::1' })
        if (-not $taken) { continue }
        $owner = $taken[0].OwningProcess
        $by = if ($owner -eq 4) { 'the web server of Windows (IIS), or a program that uses it' } else { "the program $(Get-Process -Id $owner -ErrorAction SilentlyContinue | ForEach-Object { $_.ProcessName })" }
        "Port $port is already used by $by. Close or uninstall it: Harness needs this port."
    }
}

# Everything that is wrong at once, each with what to do about it.
function Get-ComputerProblem($Fact) {
    if ($Fact.Architecture -ne 'AMD64') { 'Harness needs a computer with an Intel or AMD processor and 64-bit Windows; Windows on Arm is not supported.' }
    if ($Fact.Edition -like 'Server*') { 'This is Windows Server. The Windows installer is for Windows 11.' }
    elseif ($Fact.Build -lt 19045) { 'This Windows is too old. Harness needs Windows 11: Settings > Windows Update.' }
    if (-not $Fact.HypervisorRunning -and -not $Fact.VirtualizationOn) {
        @('Virtualization is turned off in this computer. It is a switch in the settings that open before Windows starts (BIOS or UEFI):',
            '1. In Windows: Settings > System > Recovery > Advanced startup > Restart now.',
            '2. Then: Troubleshoot > Advanced options > UEFI Firmware Settings > Restart.',
            '3. Turn on "Intel Virtualization Technology" (VT-x) or, on AMD, "SVM Mode", often under Advanced or CPU. Save and exit.') -join "`n     "
    }
    if ($Fact.MemoryGB -lt $MinComputerGB) { 'Harness on Windows needs a computer with 16 GB of memory; this one has {0:0} GB.' -f $Fact.MemoryGB }
    if ($Fact.FreeGB -lt $MinFreeGB) { 'Drive {0} has {1:0} GB free and Harness needs {2} GB. Free some space, or choose another drive: docs/install-windows.md, "Choices".' -f $Fact.Drive, $Fact.FreeGB, $MinFreeGB }
    if ($Fact.DriveFormat -notin 'NTFS', 'ReFS') { 'Drive {0} is formatted as {1}. Choose a drive formatted as NTFS.' -f $Fact.Drive, $Fact.DriveFormat }
    if (-not $Fact.SshClient) { 'The OpenSSH client of Windows is missing. Add it in Settings > System > Optional features ("OpenSSH Client").' }
    if (-not $Fact.Forwarding) { 'The Windows service "IP Helper" is turned off, and without it no other device reaches Harness. Press Start, type "services", open IP Helper and set its startup type to Automatic.' }
    $Fact.Busy
}

# The folder is closed to everyone but Administrators and Harness's account, so it must not be a drive or hold anything else.
function Get-LinuxFolder([string]$Wanted) {
    $folder = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Wanted)
    # Brackets are wildcards to PowerShell: the uninstall could delete another folder.
    if ($folder -eq [IO.Path]::GetPathRoot($folder) -or $folder -match '[\[\]]' -or @(Get-ChildItem -LiteralPath $folder -Force -ErrorAction SilentlyContinue)) {
        throw 'Choose a new or empty folder without [ or ] in its name, for example: -DiskFolder D:\Harness'
    }
    $folder.TrimEnd('\', '/')
}

function Test-NameTaken([string]$HostName) {
    try { @([Net.Dns]::GetHostAddresses($HostName)).Count -gt 0 } catch { $false }
}

# --- what the install remembers -------------------------------------------------------------------------------------

function Read-Setting {
    $script:Setting = if (Test-Path $SettingsFile) { [IO.File]::ReadAllText($SettingsFile) | ConvertFrom-Json } else { $null }
}
function Save-Setting {
    New-Item -ItemType Directory -Path $Root -Force | Out-Null
    [IO.File]::WriteAllText("$SettingsFile.new", ($script:Setting | ConvertTo-Json))
    Move-Item -Path "$SettingsFile.new" -Destination $SettingsFile -Force
}

# Only Administrators, Windows itself (BA and SY, whatever the language of Windows) and, if named, one account. In one step, and
# with the owner: whoever made the folder before could otherwise give themselves access again, or already have it.
function Protect-Folder([string]$Path, [string]$Sid) {
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    $rules = 'O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)'
    if ($Sid) { $rules += "(A;OICI;FA;;;$Sid)" }
    $security = New-Object Security.AccessControl.DirectorySecurity
    $security.SetSecurityDescriptorSddlForm($rules)
    try { Set-Acl -LiteralPath $Path -AclObject $security }
    catch { throw "The folder $Path could not be closed to other users: $($_.Exception.Message)" }
}

# --- WSL ------------------------------------------------------------------------------------------------------------

# Where Microsoft's package records itself, however it was installed (Store, wsl --install or this script).
function Get-WslFact {
    $record = Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Lxss\MSI' -ErrorAction SilentlyContinue
    if ($record) { [pscustomobject]@{ Version = [version]$record.Version; Program = Join-Path $record.InstallLocation 'wsl.exe' } }
}

# Until Windows has really restarted: it calls the part that runs Linux "Enabled" at once, and with its fast startup a computer that
# was shut down goes on where it was. A volatile key lives exactly as long.
$RestartDue = 'SOFTWARE\Harness needs a restart'
function Test-RestartDue { Test-Path "HKLM:\$RestartDue" }
function Save-RestartDue { [Microsoft.Win32.Registry]::LocalMachine.CreateSubKey($RestartDue, 'Default', 'Volatile').Dispose() }

# True when WSL can be used now, false when Windows has to restart first.
function Install-Wsl {
    $restart = Test-RestartDue
    $found = Get-WslFact
    if (-not $found -or $found.Version -lt $WslVersion) {
        if ($found) {
            Show-Info "This computer has an older Windows Subsystem for Linux ($($found.Version)). Harness needs $WslVersion or newer."
            Show-Info 'Updating keeps your own Linux systems and their files, but closes them now.'
            if (-not (Read-Choice 'Update it?')) { throw 'Harness cannot go on without the update. Run this again when it suits you.' }
        }
        $package = Join-Path $Private "wsl-$WslVersion.msi"
        Save-Download -What 'the Windows Subsystem for Linux from Microsoft (350 MB)' -Url $WslUrl -Path $package -Sha256 $WslSha256
        Show-Step 'Installing the Windows Subsystem for Linux (a few minutes)'
        $log = Join-Path $Private 'wsl-install.log'
        $exit = (Invoke-Program $Msiexec @('/i', $package, '/qn', '/norestart', '/l*v', $log)).ExitCode
        if ($exit -notin 0, 1641, 3010) { throw "Windows could not install it (error $exit; details in $log). Run this again." }
        $restart = $exit -ne 0
        Remove-Item $package, $log -ErrorAction SilentlyContinue
        Show-Good "Windows Subsystem for Linux $WslVersion"
    }
    $feature = Get-WindowsOptionalFeature -Online -FeatureName VirtualMachinePlatform
    if ("$($feature.State)" -ne 'Enabled') {
        Show-Step 'Turning on the part of Windows that runs Linux (Virtual Machine Platform)'
        Enable-WindowsOptionalFeature -Online -FeatureName VirtualMachinePlatform -All -NoRestart -WarningAction SilentlyContinue | Out-Null
        $restart = $true
    }
    if ($restart) { Save-RestartDue }
    if (-not $restart -and -not (Get-CimInstance -ClassName Win32_ComputerSystem).HypervisorPresent) {
        throw ('Windows has not started the part that runs Linux. Restart Windows and run this again. If that does not help, open "Terminal (Admin)", ' +
            'run  bcdedit /set hypervisorlaunchtype auto  and restart once more.')
    }
    -not $restart
}

# Once, at the next sign-in of whoever sits at this computer, who may be another user than the administrator that said yes.
function Request-Restart {
    $who = (Get-CimInstance -ClassName Win32_ComputerSystem).UserName
    if (-not $who) { $who = [Security.Principal.WindowsIdentity]::GetCurrent().Name }
    $with = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $Root 'harness.ps1'), 'install', '-Window')
    if ($script:Unattended) { $with += '-Yes' }
    $task = @{
        TaskName = $SetupTask
        Action = New-ScheduledTaskAction -Execute $WindowsPowerShell -Argument (Join-Argument $with)
        Trigger = New-ScheduledTaskTrigger -AtLogOn -User $who
        Principal = New-ScheduledTaskPrincipal -UserId $who -LogonType Interactive -RunLevel Highest
        Settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    }
    Register-ScheduledTask @task -Force | Out-Null
    Show-Line
    Show-Step 'Windows has to restart now'
    Show-Info 'Sign in again as usual afterwards. The setup then goes on by itself, in a window like this one.'
    if (Read-Choice 'Restart now? Save your work first.' 'no') {
        try { Restart-Computer } catch { Show-Info 'Windows did not restart by itself. Restart it with the Start button.' }
    }
    else { Show-Info 'Restart Windows with the Start button when it suits you ("Restart", not "Shut down").' }
}

# --- the account, and Linux in it -----------------------------------------------------------------------------------

# Rights an account has by Windows' local policy, one by one: other accounts and other rights stay as they are.
function Edit-AccountRight([string]$Sid, [string[]]$Right, [switch]$Remove) {
    if (-not ('Harness.Rights' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
namespace Harness {
    public static class Rights {
        [StructLayout(LayoutKind.Sequential)]
        struct Text { public ushort Length, MaximumLength; [MarshalAs(UnmanagedType.LPWStr)] public string Value; }
        [StructLayout(LayoutKind.Sequential)]
        struct Attributes { public int Length; public IntPtr Root, Name; public uint Flags; public IntPtr Descriptor, Quality; }
        [DllImport("advapi32.dll")] static extern uint LsaOpenPolicy(IntPtr system, ref Attributes attributes, uint access, out IntPtr policy);
        [DllImport("advapi32.dll")] static extern uint LsaAddAccountRights(IntPtr policy, byte[] sid, Text[] rights, uint count);
        [DllImport("advapi32.dll")] static extern uint LsaRemoveAccountRights(IntPtr policy, byte[] sid, [MarshalAs(UnmanagedType.U1)] bool all, Text[] rights, uint count);
        [DllImport("advapi32.dll")] static extern int LsaNtStatusToWinError(uint status);
        [DllImport("advapi32.dll")] static extern uint LsaClose(IntPtr policy);
        static void Check(uint status) { if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status)); }
        public static void Edit(string account, string[] names, bool remove) {
            var identifier = new SecurityIdentifier(account);
            var sid = new byte[identifier.BinaryLength];
            identifier.GetBinaryForm(sid, 0);
            var rights = new Text[names.Length];
            for (var i = 0; i < names.Length; i++)
                rights[i] = new Text { Length = (ushort)(names[i].Length * 2), MaximumLength = (ushort)(names[i].Length * 2 + 2), Value = names[i] };
            var attributes = new Attributes { Length = Marshal.SizeOf(typeof(Attributes)) };
            IntPtr policy;
            Check(LsaOpenPolicy(IntPtr.Zero, ref attributes, 0x810, out policy)); // POLICY_LOOKUP_NAMES and POLICY_CREATE_ACCOUNT
            try { Check(remove ? LsaRemoveAccountRights(policy, sid, true, null, 0) : LsaAddAccountRights(policy, sid, rights, (uint)rights.Length)); }
            finally { LsaClose(policy); }
        }
    }
}
'@
    }
    [Harness.Rights]::Edit($Sid, $Right, [bool]$Remove)
}

# Windows lists the accounts to leave out of its sign-in screen here.
function Edit-SignInScreen([switch]$Remove) {
    $parent = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\SpecialAccounts'
    $list = Join-Path $parent 'UserList'
    if (-not $Remove) {
        if (-not (Test-Path $list)) { New-Item -Path $list -Force | Out-Null }
        New-ItemProperty -Path $list -Name $Account -Value 0 -PropertyType DWord -Force | Out-Null
        return
    }
    Remove-ItemProperty -Path $list -Name $Account -ErrorAction SilentlyContinue
    foreach ($key in $list, $parent) { # Windows has neither to begin with
        $item = Get-Item -Path $key -ErrorAction SilentlyContinue
        if ($item -and -not $item.ValueCount -and -not $item.SubKeyCount) { Remove-Item -Path $key }
    }
}

# Runs one of this script's background commands. Through the task service itself, which takes the password of another account
# once, for S4U (2): the task runs as that account from then on, signed in or not, and nobody keeps the password.
function Register-Background([string]$TaskName, [string]$Internal, [string]$User, [string]$Secret, [switch]$Once) {
    $service = New-Object -ComObject Schedule.Service
    $service.Connect()
    $task = $service.NewTask(0)
    $task.RegistrationInfo.Description = $MadeByUs
    $task.Settings.MultipleInstances = 2        # one at a time
    $task.Settings.ExecutionTimeLimit = 'PT0S'  # for ever
    $task.Settings.DisallowStartIfOnBatteries = $false
    $task.Settings.StopIfGoingOnBatteries = $false
    $action = $task.Actions.Create(0)
    $action.Path = $WindowsPowerShell
    $action.Arguments = Join-Argument @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $Root 'harness.ps1'), $Internal)
    if (-not $Once) {
        [void]$task.Triggers.Create(8) # when Windows starts
        $again = $task.Triggers.Create(1) # and every minute, in case it ended
        $again.StartBoundary = (Get-Date).ToString('s')
        $again.Repetition.Interval = 'PT1M'
    }
    if ($Secret) { [void]$service.GetFolder('\').RegisterTaskDefinition($TaskName, $task, 6, $User, $Secret, 2) }
    else { [void]$service.GetFolder('\').RegisterTaskDefinition($TaskName, $task, 6, $User, $null, 5) } # a service account
}

# Running, Ready, Disabled or, without such a task, nothing.
function Get-TaskState([string]$TaskName) {
    $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    if ($task) { "$($task.State)" } else { '' }
}

# Harness's own account: WSL keeps the Linux systems of one account together in one machine with one network, so another Linux
# of this computer's user would change the network under Harness, and closing it would stop Harness. Nobody can sign in to it.
function Get-AccountSid {
    $user = Get-LocalUser -Name $Account -ErrorAction SilentlyContinue
    if ($user -and $user.Description -ne $MadeByUs) { throw "This computer already has an account called $Account that this script did not make. Rename or delete it, then run this again." }
    if ($user) { "$($user.SID)" }
}

# Makes the account if there is none, and gives it a new password, which it returns: a task needs it once, and then nobody.
function Edit-Account {
    $random = New-Object byte[] 32
    $source = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $source.GetBytes($random) } finally { $source.Dispose() }
    $secret = 'Aa1!' + [Convert]::ToBase64String($random)
    $locked = New-Object Security.SecureString
    foreach ($letter in $secret.ToCharArray()) { $locked.AppendChar($letter) }
    if (Get-AccountSid) { Set-LocalUser -Name $Account -Password $locked }
    else { New-LocalUser -Name $Account -Password $locked -Description $MadeByUs -PasswordNeverExpires -AccountNeverExpires -UserMayNotChangePassword | Out-Null }
    Edit-AccountRight (Get-AccountSid) @('SeBatchLogonRight', 'SeDenyInteractiveLogonRight', 'SeDenyRemoteInteractiveLogonRight', 'SeDenyNetworkLogonRight')
    Edit-SignInScreen
    $secret
}

function Add-SshKey {
    if ($script:Setting.Key) { return }
    if (Test-Path $SshKey) { Remove-Item "$SshKey*" }
    Protect-Folder $Private
    $made = Invoke-Program $SshKeygen @('-q', '-t', 'ed25519', '-N', '', '-C', 'harness', '-f', $SshKey)
    if ($made.ExitCode) { throw "The SSH key could not be made: $($made.Errors)" }
    # ssh-keygen lets the user read it without an administrator's permission. A new file follows the rules of its folder.
    $text = [IO.File]::ReadAllText($SshKey)
    [IO.File]::Delete($SshKey)
    [IO.File]::WriteAllText($SshKey, $text)
    # ssh reads quoted paths, with forward slashes.
    $place = $Private.Replace('\', '/')
    [IO.File]::WriteAllText($SshConfig, (@('Host harness', '  User root', "  IdentityFile ""$place/ssh_key""", '  IdentitiesOnly yes', '  BatchMode yes',
        "  UserKnownHostsFile ""$place/known_hosts""", '  GlobalKnownHostsFile none', '  HostKeyAlias harness', '  StrictHostKeyChecking yes',
        '  ConnectTimeout 10', '  ServerAliveInterval 15', '  ServerAliveCountMax 8', '  LogLevel ERROR', '') -join "`n"))
    $script:Setting.Key = [IO.File]::ReadAllText("$SshKey.pub").Trim()
    Save-Setting
}

# What Linux does at each start, as root. Its last line is its address and its SSH identity. Exit status 75: start it again.
$Bootstrap = @'
set -e
# A name of its own (Kubernetes knows this machine by it, and the computer may be renamed), and nothing of Windows inside.
want=$(printf '[boot]\nsystemd=true\n[network]\nhostname=harness\n[automount]\nenabled=false\n[interop]\nenabled=false\nappendWindowsPath=false\n[user]\ndefault=root\n')
if [ "$(cat /etc/wsl.conf 2>/dev/null)" != "$want" ]; then printf '%s\n' "$want" >/etc/wsl.conf; exit 75; fi
install -d -m 700 /root/.ssh
printf '%s\n' "$KEY" >/root/.ssh/authorized_keys
ready=/etc/ssh/sshd_config.d/10-harness.conf
if [ ! -f $ready ]; then
  export DEBIAN_FRONTEND=noninteractive
  apt-get -q -o DPkg::Lock::Timeout=600 update </dev/null # this script is bash's own input
  apt-get -qy -o DPkg::Lock::Timeout=600 install openssh-server </dev/null
  printf 'PasswordAuthentication no\nPermitRootLogin prohibit-password\n' >$ready.new && mv $ready.new $ready
  systemctl enable ssh
  systemctl restart ssh
fi
for second in $(seq 60); do
  address=$(ip -4 -o addr show eth0 | awk '{ sub("/.*", "", $4); print $4; exit }')
  [ -z "$address" ] || break
  sleep 1
done
[ -n "$address" ] || { echo 'WSL gave Linux no network address'; exit 1; }
echo "$address $(cut -d ' ' -f 1,2 /etc/ssh/ssh_host_ed25519_key.pub)"
'@

# The background command "run-linux", as Harness's account: starts Linux and stays as long as it runs, because WSL stops a Linux
# that nobody uses. The file ubuntu.wsl is there only until the first start is complete.
function Invoke-RunLinux {
    Read-Setting
    $folder = $script:Setting.Folder
    $log = Join-Path $folder 'log.txt'
    $report = Join-Path $folder 'address'
    $image = Join-Path $folder 'ubuntu.wsl'
    $wsl = ''
    $env:WSL_UTF8 = '1'
    $note = { param([string]$Text) [IO.File]::AppendAllText($log, "$([DateTime]::Now.ToString('s')) $Text`r`n") }
    $call = {
        param([string[]]$With, [switch]$Loud)
        $answer = Invoke-Program $wsl $With
        & $note "wsl $($With[0]): $($answer.ExitCode)"
        if ($Loud -or $answer.ExitCode) { & $note "$($answer.Output)$($answer.Errors)".Trim() }
        $answer
    }
    [IO.File]::Delete($report)
    [IO.File]::WriteAllText($log, '')
    try {
        $found = Get-WslFact
        if (-not $found) { throw 'the Windows Subsystem for Linux is not installed any more' }
        $wsl = $found.Program
        # WSL reads its settings only when none of this account's Linux runs.
        [IO.File]::WriteAllText((Join-Path $env:USERPROFILE '.wslconfig'), "[wsl2]`r`nmemory=$($script:Setting.MemoryGB)GB`r`nnetworkingMode=nat`r`nguiApplications=false`r`n")
        [void](& $call @('--shutdown'))
        if (Test-Path $image) {
            if ((Invoke-Program $wsl @('--list', '--quiet')).Output -match "(?m)^$Distribution\s*$") { [void](& $call @('--unregister', $Distribution)) }
            $made = & $call @('--install', '--from-file', $image, '--name', $Distribution, '--location', (Join-Path $folder 'disk'), '--no-launch') -Loud
            if ($made.ExitCode) { throw 'Ubuntu could not be unpacked' }
        }
        $line = "KEY='$($script:Setting.Key)'`n" + $Bootstrap.Replace("`r", '')
        $line = 'echo ' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($line)) + ' | base64 -d | bash'
        $start = @('-d', $Distribution, '-u', 'root', '--exec', '/bin/bash', '-c', $line)
        $answer = & $call $start -Loud
        if ($answer.ExitCode -eq 75) {
            [void](& $call @('--terminate', $Distribution))
            $answer = & $call $start -Loud
        }
        if ($answer.ExitCode) { throw 'Linux could not be started' }
        [IO.File]::Delete($image) # before anything of value is in Linux: with this file there, the next start would make it anew
        [IO.File]::WriteAllText("$report.new", @($answer.Output.Trim() -split '\r?\n')[-1])
        [IO.File]::Move("$report.new", $report)
        [void](& $call @('-d', $Distribution, '-u', 'root', '--exec', '/usr/bin/sleep', 'infinity'))
        0
    }
    catch { & $note "failed: $($_.Exception.Message)"; 1 }
    finally { [IO.File]::Delete($report) }
}

# The background command "remove-linux": only the account itself can take its Linux out of WSL.
function Invoke-RemoveLinux {
    $wsl = (Get-WslFact).Program
    [void](Invoke-Program $wsl @('--shutdown'))
    (Invoke-Program $wsl @('--unregister', $Distribution)).ExitCode
}

function Add-Ubuntu {
    $folder = $script:Setting.Folder
    if (-not (Test-Path (Join-Path $folder 'disk\ext4.vhdx'))) { Save-Download -What 'Ubuntu 24.04 (370 MB)' -Url $UbuntuUrl -Path (Join-Path $folder 'ubuntu.wsl') -Sha256 $UbuntuSha256 }
}

function Invoke-LinuxStart {
    if ((Get-TaskState $LinuxTask) -eq 'Running') { return }
    Enable-ScheduledTask -TaskName $LinuxTask | Out-Null
    Start-ScheduledTask -TaskName $LinuxTask
}

# Shuts Linux down in order, and keeps it off until it is started again.
function Invoke-LinuxStop {
    $running = (Get-TaskState $LinuxTask) -eq 'Running'
    $answers = $false
    if ($running) { try { Connect-Linux 1; $answers = $true } catch { Show-Info 'Linux does not answer, so it is turned off.' } }
    Disable-ScheduledTask -TaskName $LinuxTask | Out-Null # before the shutdown: every minute the task starts a Linux that has ended
    if ($answers) {
        [void](Invoke-Guest 'systemctl poweroff')
        for ($second = 0; $second -lt 180 -and (Test-Path (Join-Path $script:Setting.Folder 'address')); $second += 2) { Start-Sleep -Seconds 2 }
    }
    if (-not $running) { return }
    Stop-ScheduledTask -TaskName $LinuxTask
    # That ends the task's own program only. Without this one, WSL turns Linux off by itself after a minute.
    Get-Process -Name wsl -IncludeUserName -ErrorAction SilentlyContinue | Where-Object { $_.UserName -eq "$env:COMPUTERNAME\$Account" } | Stop-Process -Force
}

# Waits until Linux has said where it is, and answers there.
function Connect-Linux([int]$Minutes = 5) {
    if ((Get-TaskState $LinuxTask) -eq 'Disabled') { throw 'Harness is stopped. Start it with: harness start' }
    $report = Join-Path $script:Setting.Folder 'address'
    $log = Join-Path $script:Setting.Folder 'log.txt'
    $started = Get-Date
    $told = 0
    do {
        # Written by an account with fewer rights, so only what it should be is taken from it.
        $said = if (Test-Path $report) { [IO.File]::ReadAllText($report) } else { '' }
        if ($said -match '^(\d{1,3}(?:\.\d{1,3}){3}) (ssh-ed25519 [A-Za-z0-9+/=]+)\s*$') {
            $script:Address = $Matches[1]
            [IO.File]::WriteAllText((Join-Path $Private 'known_hosts'), "harness $($Matches[2])`n")
            if ((Invoke-Guest 'true').ExitCode -eq 0) { return }
        }
        Start-Sleep -Seconds 3
        $waited = [int][Math]::Floor(((Get-Date) - $started).TotalMinutes)
        if ($waited -gt $told) { Show-Info "still waiting ($waited min)"; $told = $waited }
    } while ($waited -lt $Minutes)
    $reason = if (Test-Path $log) { ([IO.File]::ReadAllText($log)).Trim() } else { 'it did not start at all' }
    throw "Harness's Linux did not get ready within $Minutes minutes. Run the same command again. Its own notes ($log):$([Environment]::NewLine)$reason"
}

# After a start Harness needs a minute or two. Without waiting, doctor would find parts missing that are only still starting,
# and --fix would restart them. A Linux that has been up for five minutes is not still starting. True when Harness answers.
function Wait-Harness {
    (Invoke-Guest ('. /etc/harness/site.env && until curl -fsk -m 5 -o /dev/null --resolve $HOSTNAME:443:$ADDRESS https://$HOSTNAME/api/health/ready; ' +
        'do [ $(ps -o etimes= -p 1) -lt 300 ] || exit 1; sleep 3; done')).ExitCode -eq 0
}

# --- the network ----------------------------------------------------------------------------------------------------

# This computer's addresses on networks with a router, so not WSL's own. The one Windows prefers comes first.
function Get-LanAddress {
    $probe = New-Object Net.Sockets.Socket 'InterNetwork', 'Dgram', 'Udp'
    $first = try { $probe.Connect('1.1.1.1', 53); "$($probe.LocalEndPoint.Address)" } catch { '' } finally { $probe.Dispose() } # sends nothing
    $all = foreach ($card in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
        if ("$($card.OperationalStatus)" -ne 'Up' -or "$($card.NetworkInterfaceType)" -notin 'Ethernet', 'Wireless80211') { continue }
        $ip = $card.GetIPProperties()
        if (-not @($ip.GatewayAddresses | Where-Object { "$($_.Address)" -match '^\d+\.' -and "$($_.Address)" -ne '0.0.0.0' })) { continue }
        foreach ($own in $ip.UnicastAddresses) {
            if ("$($own.Address.AddressFamily)" -eq 'InterNetwork') {
                [pscustomobject]@{ Address = "$($own.Address)"; Prefix = $own.PrefixLength; Index = $ip.GetIPv4Properties().Index }
            }
        }
    }
    $all | Sort-Object { $_.Address -ne $first }
}

function Test-SameNetwork([string]$One, [string]$Other, [int]$Prefix) {
    $number = { param([string]$Address) $bytes = ([Net.IPAddress]$Address).GetAddressBytes(); [Array]::Reverse($bytes); [BitConverter]::ToUInt32($bytes, 0) }
    (((& $number $One) -bxor (& $number $Other)) -shr (32 - $Prefix)) -eq 0
}

# The names other devices look for. Only .local ones are looked for this way; any other is in the network's own DNS.
function Get-AnnouncedName { if ($script:Setting.Name -like '*.local') { $script:Setting.Name; "companion.$($script:Setting.Name)" } }

# The answers to the mDNS questions in a packet (RFC 6762) that ask for one of the names: this computer's IPv4 address, and that
# there is no other. Without the second, Apple devices wait seconds for an IPv6 address. $Short: for a simple client, as in
# Android, which wants its question back and the answer to itself.
function ConvertTo-NameAnswer([byte[]]$Question, [string[]]$HostName, [string]$Address, [switch]$Short) {
    if ($Question.Length -lt 17 -or $Question.Length -gt 9000 -or ($Question[2] -band 0xF8)) { return } # an answer, or not an ordinary question
    $at = 12
    $done = @() # one answer each, however often a packet asks
    for ($number = $Question[4] * 256 + $Question[5]; $number -gt 0; $number--) {
        $start = $at
        $label = @()
        while ($at -lt $Question.Length -and $Question[$at] -gt 0 -and $Question[$at] -lt 64) {
            if ($at + $Question[$at] -ge $Question.Length) { return }
            $label += [Text.Encoding]::UTF8.GetString($Question, $at + 1, $Question[$at])
            $at += $Question[$at] + 1
            if ($at - $start -gt 255) { return } # no name is longer
        }
        if ($at -ge $Question.Length) { return }
        # A name may end with a reference to an earlier one. Ours never does: it is asked for whole.
        $whole = $Question[$at] -eq 0
        $at += if ($whole) { 1 } else { 2 }
        if ($at + 4 -gt $Question.Length) { return }
        $type = $Question[$at] * 256 + $Question[$at + 1]
        $end = $at + 4
        $asked = $label -join '.'
        if ($whole -and $HostName -contains $asked -and $type -in 1, 28, 255 -and $done -notcontains "$asked $type") {
            $done += "$asked $type"
            $name = [byte[]]$Question[$start..($at - 1)]
            $class, $life = if ($Short) { 0, 10 } else { 0x80, 120 }
            $own = [byte[]](0, 1, $class, 1, 0, 0, 0, $life, 0, 4) + ([Net.IPAddress]$Address).GetAddressBytes()
            $only = [byte[]](0, 47, $class, 1, 0, 0, 0, $life, 0, 5, 0xC0, 12, 0, 1, 0x40) # NSEC: of this name there is type 1 alone
            $first, $second = if ($type -eq 28) { $only, $null } else { $own, $only }
            $packet = [byte[]](0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, [int][bool]$second)
            if ($Short) { $packet[0] = $Question[0]; $packet[1] = $Question[1]; $packet[5] = 1; $packet += $name + [byte[]](0, $type, 0, 1, 0xC0, 12) + $first }
            else { $packet += $name + $first }
            if ($second) { $packet += [byte[]](0xC0, 12) + $second }
            , [byte[]]$packet
        }
        $at = $end
    }
}

# The background command "answer-names", as LOCAL SERVICE: other devices find Harness by its name. Linux answers too, but only this
# computer hears it. The socket is made anew each minute, because the address and the network adapters may change.
function Invoke-AnswerName {
    Read-Setting
    $names = @(Get-AnnouncedName)
    $group = [Net.IPAddress]'224.0.0.251'
    $everyone = New-Object Net.IPEndPoint $group, 5353
    while ($true) {
        $lans = @(Get-LanAddress)
        if (-not $lans) { Start-Sleep -Seconds 10; continue }
        $client = New-Object Net.Sockets.UdpClient
        try {
            $client.Client.SetSocketOption('Socket', 'ReuseAddress', $true) # Windows listens there as well
            $client.Client.Bind((New-Object Net.IPEndPoint ([Net.IPAddress]::Any), 5353))
            $client.Client.SetSocketOption('IP', 'MulticastTimeToLive', 255)
            foreach ($lan in $lans) { $client.JoinMulticastGroup($group, [Net.IPAddress]$lan.Address) }
            $until = (Get-Date).AddMinutes(1)
            while (($left = [int]($until - (Get-Date)).TotalMilliseconds) -gt 0) {
                if (-not $client.Client.Poll([Math]::Min($left, 60000) * 1000, 'SelectRead')) { break }
                $from = New-Object Net.IPEndPoint ([Net.IPAddress]::Any), 0
                try { $question = $client.Receive([ref]$from) } catch [Net.Sockets.SocketException] { continue }
                $here = @($lans | Where-Object { Test-SameNetwork -One $_.Address -Other "$($from.Address)" -Prefix $_.Prefix })[0]
                if (-not $here) { continue }
                $alone = $from.Port -ne 5353
                foreach ($answer in @(ConvertTo-NameAnswer -Question $question -HostName $names -Address $here.Address -Short:$alone)) {
                    $client.Client.SetSocketOption('IP', 'MulticastInterface', ([Net.IPAddress]$here.Address).GetAddressBytes())
                    [void]$client.Send($answer, $answer.Length, $(if ($alone) { $from } else { $everyone }))
                }
            }
        }
        finally { $client.Dispose() }
    }
}

# What Windows forwards on its own ports, as "address/port".
function Get-Forward([int]$Port) {
    $key = Get-Item -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\PortProxy\v4tov4\tcp' -ErrorAction SilentlyContinue
    if ($key) { "$($key.GetValue("0.0.0.0/$Port"))" }
}

# This computer passes what arrives on Harness's ports on to Linux, on home and work networks, and answers for Harness's name.
function Sync-Network {
    if ($script:Setting.Forwarded -ne $script:Address) { $script:Setting.Forwarded = $script:Address; Save-Setting } # for the uninstall
    foreach ($port in $Ports) {
        if ((Get-Forward $port) -eq "$script:Address/$port") { continue }
        $added = Invoke-Program $Netsh @('interface', 'portproxy', 'add', 'v4tov4', 'listenaddress=0.0.0.0', "listenport=$port", "connectaddress=$script:Address", "connectport=$port")
        if ($added.ExitCode) { throw "Windows does not forward port $($port): $($added.Output)" }
    }
    Get-NetFirewallRule -Group $RuleGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    $rule = @{ Group = $RuleGroup; Direction = 'Inbound'; Action = 'Allow'; Profile = 'Private', 'Domain' }
    New-NetFirewallRule @rule -DisplayName 'Harness' -Protocol TCP -LocalPort $Ports | Out-Null
    if (Get-AnnouncedName) {
        New-NetFirewallRule @rule -DisplayName 'Harness name' -Protocol UDP -LocalPort 5353 -Program $WindowsPowerShell | Out-Null
        if ((Get-TaskState $NameTask) -eq 'Running') { Stop-ScheduledTask -TaskName $NameTask } # it may answer for an older name
        Register-Background -TaskName $NameTask -Internal 'answer-names' -User 'S-1-5-19'
        Start-ScheduledTask -TaskName $NameTask
    }
    elseif (Get-TaskState $NameTask) { Unregister-ScheduledTask -TaskName $NameTask -Confirm:$false }
}

# The network this computer is on, if Windows treats it as one with strangers, where nothing reaches this computer.
function Get-PublicNetwork {
    foreach ($lan in @(Get-LanAddress)) {
        Get-NetConnectionProfile -InterfaceIndex $lan.Index -ErrorAction SilentlyContinue | Where-Object { "$($_.NetworkCategory)" -eq 'Public' }
    }
}

# --- the command itself, and the certificate ------------------------------------------------------------------------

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
    if ($PSCommandPath -ne $script) { [IO.File]::WriteAllText($script, $Source) }
    [IO.File]::WriteAllText((Join-Path $bin 'harness.cmd'),
        # By its full path: a bare name would first be looked for in the folder the Administrator happens to be in.
        # The goto ends the file but not the line: an uninstall deletes this file, and Windows would look for the rest of it.
        "@(goto) 2>nul & ""%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"" -NoProfile -ExecutionPolicy Bypass -File ""%~dp0..\harness.ps1"" %*`r`n")
    Edit-MachinePath
}

# Two at once would spoil each other's downloads and tasks: the window that goes on after the restart, and another double click.
function Enter-Setup {
    $first = $false
    $lock = New-Object Threading.Mutex $true, 'Global\Harness setup', ([ref]$first) # until it is disposed of, or this program ends
    if ($first) { return $lock }
    $lock.Dispose()
    throw 'Harness is being set up or removed in another window already. Go on there.'
}

function Get-StartMenuEntry { Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'Harness.url' }

# The authority Harness made for its own HTTPS certificate. Nothing when it cannot be read.
function Get-HarnessCertificate {
    $secret = Invoke-Guest "k3s kubectl -n harness get secret harness-local-ca -o jsonpath='{.data.ca\.crt}'"
    if ($secret.ExitCode) { return }
    $text = [Text.Encoding]::ASCII.GetString([Convert]::FromBase64String($secret.Output.Trim()))
    if ($text -match '-----BEGIN CERTIFICATE-----([A-Za-z0-9+/=\s]+)-----END CERTIFICATE-----') {
        New-Object Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList @(, [Convert]::FromBase64String($Matches[1]))
    }
}
function Test-TrustedRoot([string]$Thumbprint) { Test-Path "Cert:\LocalMachine\Root\$Thumbprint" }
function Edit-TrustedRoot([Security.Cryptography.X509Certificates.X509Certificate2]$Certificate, [string]$Remove) {
    $store = New-Object Security.Cryptography.X509Certificates.X509Store 'Root', 'LocalMachine'
    $store.Open('ReadWrite')
    try {
        if ($Remove) { foreach ($old in $store.Certificates.Find('FindByThumbprint', $Remove, $false)) { $store.Remove($old) } }
        else { $store.Add($Certificate) }
    }
    finally { $store.Close() }
}

# Trusts Harness's present certificate on this computer if that was agreed to, and drops the one it trusted before: a backup
# from another computer brings its own. Remembers only what it added, for the uninstall.
function Sync-Certificate {
    if (-not $script:Setting.Trust) { return }
    $certificate = Get-HarnessCertificate
    if (-not $certificate) { Show-Warning 'Harness''s certificate could not be read, so browsers on this computer may warn. Repeat it with: harness install'; return }
    if ($script:Setting.Certificate -and $script:Setting.Certificate -ne $certificate.Thumbprint) {
        Edit-TrustedRoot -Remove $script:Setting.Certificate
        $script:Setting.Certificate = ''
    }
    if (-not (Test-TrustedRoot $certificate.Thumbprint)) {
        Edit-TrustedRoot $certificate
        $script:Setting.Certificate = $certificate.Thumbprint
        Show-Good 'this computer trusts Harness''s certificate'
    }
    Save-Setting
}

# --- commands -------------------------------------------------------------------------------------------------------

function Show-Help {
    Write-Host @'
harness: run Harness on this Windows computer.

  harness install       set up everything; also safe to run again, to repair or change something
                        -Name <name>          open Harness at https://<name>.local/ (harness)
                        -Admin <username>     your Administrator account (admin)
                        -MemoryGB <n>         the most memory it may use (half of this computer's, 8 to 16)
                        -DiskFolder <folder>  where its files go, for example D:\Harness
                        -Yes                  ask nothing
  harness status        what is running, and where to open it
  harness doctor        check everything; --fix repairs what is safe to repair
  harness upgrade       update to the newest release (backs up first); --to <release> for a specific one
  harness backup        back up the database and keys, and copy the backup out of Linux
  harness restore FILE  put a backup back; --as-is when nothing ran since it was taken
  harness logs [server|web|postgres|companion]
  harness stop          stop it and free its memory; it stays off until: harness start
  harness start         start it again
  harness admin NAME    create the first Administrator and print a sign-in link
  harness recover NAME  print a new sign-in link when the first one expired or a password is lost
  harness shell         a command line in Harness's Linux
  harness uninstall     back up, then remove Harness and its Linux
'@
}

# An install takes longer than Windows waits before it sleeps when nobody touches the computer. Ends with this script.
function Block-Sleep {
    $kernel = Add-Type -Name Power -Namespace Harness -PassThru -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint state);'
    [void]$kernel::SetThreadExecutionState([uint32]2147483649) # ES_CONTINUOUS and ES_SYSTEM_REQUIRED
}

# Windows lets nothing in from a network it calls public, and that is how it treats a new one until told otherwise.
function Confirm-Network {
    foreach ($network in @(Get-PublicNetwork)) {
        Show-Info "Windows treats your network '$($network.Name)' as a public one, as in a cafe. Other devices cannot open Harness there."
        if (-not $script:Unattended -and (Read-Choice 'Is it your own network, at home or at work? Then it will be set to private.')) {
            Set-NetConnectionProfile -InterfaceIndex $network.InterfaceIndex -NetworkCategory Private
        }
        else { Show-Info 'To change that later: Settings > Network & internet > your network > Private network.' }
    }
}

# The first time: checks, says what will happen, and asks everything there is to ask, so that the rest needs nobody.
function Initialize-Setting($Option) {
    Show-Step 'Checking this computer'
    $folder = if ($Option.DiskFolder) { Get-LinuxFolder $Option.DiskFolder } else { Join-Path $Root 'linux' }
    $fact = Get-ComputerFact $folder
    $problems = @(Get-ComputerProblem $fact)
    if ($problems) {
        $problems | ForEach-Object { Show-Problem $_ }
        throw 'Nothing was changed. After fixing this, run this again.'
    }
    [void](Get-AccountSid)
    $windows = if ($fact.Build -ge 22000) { 'Windows 11' } else { 'Windows 10' }
    Show-Good ('{0}, {1:0} GB of memory, {2:0} GB free on {3}' -f $windows, $fact.MemoryGB, $fact.FreeGB, $fact.Drive)
    if ($windows -eq 'Windows 10') { Show-Warning 'Harness was made for Windows 11. Nobody has tried it on Windows 10 yet.' }
    $name = if ($Option.Name) { $Option.Name } else { 'harness.local' }
    if ($name -like '*.local' -and (Test-NameTaken $name)) { throw "Another device on your network is already called $name. Choose another name: docs/install-windows.md, ""Choices""." }
    $memory = if ($Option.MemoryGB) { $Option.MemoryGB } else { [int][Math]::Min(16, [Math]::Max($MinMemoryGB, [Math]::Floor($fact.MemoryGB / 2))) }

    Show-Line
    Show-Step 'What will happen'
    Show-Info "Harness runs on Linux, so it gets a small Linux of its own on this computer. It starts with Windows and uses up to $memory GB of memory."
    Show-Info "Its files go to $folder, about 20 GB at first."
    Show-Info "Windows gets an account called $Account that only runs this Linux. Nobody can sign in with it."
    Show-Info "You open Harness at https://$name/ on this computer and on every device in your network, and sign in with a password."
    Show-Info 'It downloads about 5 GB and takes half an hour to an hour. Windows may have to restart once in between.'
    if (-not (Read-Choice 'Go on?')) { throw 'Nothing was changed.' }
    $admin = $Option.Admin
    while (-not $admin) {
        $admin = Read-Answer 'Your username in Harness' 'admin'
        if ($admin -notmatch '^[A-Za-z0-9._-]{3,64}$') { Show-Info 'A username has 3 to 64 letters, digits, dots, underscores or hyphens.'; $admin = '' }
    }
    Confirm-Network
    Show-Info 'Browsers warn about Harness until a device trusts its certificate, which Harness makes itself.'
    $trust = Read-Choice 'Shall this computer trust it? (harness uninstall takes it back.)'
    # Closed to others now, and still empty then: what lies in it later is used without another look.
    Protect-Folder $folder
    if ($Option.DiskFolder) { [void](Get-LinuxFolder $folder) }
    $script:Setting = [pscustomobject]@{ Name = $name; Admin = $admin; MemoryGB = $memory; Folder = $folder; Key = ''; Trust = $trust; Forwarded = ''; Certificate = ''; Done = $false }
    Save-Setting
}

function Invoke-Install($Option) {
    Unregister-ScheduledTask -TaskName $SetupTask -Confirm:$false -ErrorAction SilentlyContinue
    if ($Option.Name -and $Option.Name -cnotmatch '^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)*$') {
        throw 'A name has lower-case letters, digits and hyphens, for example: -Name harness'
    }
    if ($Option.Name -and $Option.Name -notlike '*.*') { $Option.Name += '.local' }
    if ($Option.Admin -and $Option.Admin -notmatch '^[A-Za-z0-9._-]{3,64}$') { throw 'A username has 3 to 64 letters, digits, dots, underscores or hyphens.' }
    if ($Option.MemoryGB) {
        if ($Option.MemoryGB -lt $MinMemoryGB) { throw "Harness needs at least -MemoryGB $MinMemoryGB." }
        $all = (Get-CimInstance -ClassName Win32_ComputerSystem).TotalPhysicalMemory / 1GB
        if ($Option.MemoryGB -gt $all - $WindowsGB) { throw ('-MemoryGB {0} leaves Windows too little: this computer has {1:0} GB.' -f $Option.MemoryGB, $all) }
    }

    if (-not $script:Setting) { Initialize-Setting $Option }
    else {
        if ($Option.DiskFolder) { Show-Warning "-DiskFolder has no effect: Harness's files are in $($script:Setting.Folder) already. To move them, uninstall and install again with a backup." }
        if ($script:Setting.Done) { Confirm-Network }
        if ($Option.Name) { $script:Setting.Name = $Option.Name }
        if ($Option.Admin) { $script:Setting.Admin = $Option.Admin }
        $memory = $script:Setting.MemoryGB
        if ($Option.MemoryGB) { $script:Setting.MemoryGB = $Option.MemoryGB }
        Save-Setting
        if ($memory -ne $script:Setting.MemoryGB -and (Get-TaskState $LinuxTask) -eq 'Running') {
            Show-Step 'Stopping Linux to change its memory'
            Invoke-LinuxStop
        }
    }

    Block-Sleep
    Install-Command
    Add-SshKey
    if (-not (Install-Wsl)) { Request-Restart; return }

    if ((Get-TaskState $LinuxTask) -ne 'Running') {
        $secret = Edit-Account
        Protect-Folder $script:Setting.Folder (Get-AccountSid)
        Add-Ubuntu
        Show-Step 'Starting Linux (the first time it takes a few minutes, and needs the internet)'
        Register-Background -TaskName $LinuxTask -Internal 'run-linux' -User "$env:COMPUTERNAME\$Account" -Secret $secret
        Invoke-LinuxStart
    }
    Connect-Linux 20
    Show-Good "Linux is running at $script:Address"
    Sync-Network
    Show-Good 'what your network asks of Harness is passed on to it'

    Invoke-LinuxInstaller
    $link = Get-SignInLink
    Sync-Certificate
    [IO.File]::WriteAllText((Get-StartMenuEntry), "[InternetShortcut]`r`nURL=https://$($script:Setting.Name)/`r`n")
    $script:Setting.Done = $true
    Save-Setting

    Show-Line
    Show-Step 'Harness is ready'
    Show-Info "On this computer: Start menu > Harness, or https://$($script:Setting.Name)/"
    Show-Info 'On phones and other computers: first trust the certificate (1. above), then open the same address.'
    Show-Info 'Harness sleeps when this computer does. To keep it awake: Settings > System > Power > Sleep > Never.'
    Show-Info 'To look after it, open a new terminal: harness status, harness doctor, harness help.'
    if ($link -and -not $script:Unattended -and (Read-Choice 'Open Harness now, to choose your password?')) { Open-Link $link }
}

# The Linux installer. With Harness there already, that machine's own copy, which keeps the running release.
$InstallerLog = '/run/harness-install'
function Invoke-LinuxInstaller {
    $command = 'harness'
    if ((Invoke-Guest 'test -x /usr/local/bin/harness').ExitCode) {
        $installer = Join-Path $Private 'linux-installer'
        Remove-Item "$installer*" # also a part of an older one, which would be completed with the present one
        Save-Download -What 'the installer for Linux' -Url $InstallerUrl -Path $installer
        if (-not (Copy-Guest $installer 'harness:harness-installer')) { throw 'The installer could not be copied into Linux. Run this again.' }
        Remove-Item $installer
        $command = 'bash harness-installer'
    }
    $lan = @(Get-LanAddress)[0]
    $outside = if ($lan) { "HARNESS_LAN=$($lan.Address)/$($lan.Prefix) " } else { '' }
    # "script" keeps what is shown, for the sign-in link in it.
    $installed = Invoke-Guest ("script -qefc '$outside$command install --yes --address $script:Address --hostname $($script:Setting.Name) " +
        "--admin $($script:Setting.Admin)' $InstallerLog") -Show
    if ($installed.ExitCode) { throw 'Harness was not installed completely (see above). Run this again; it goes on from there.' }
}
function Get-SignInLink {
    $found = (Invoke-Guest "grep -aoE 'https://[a-z0-9.-]+/#/activate/[A-Za-z0-9._-]+' $InstallerLog; rm -f $InstallerLog").Output.Trim()
    if ($found -match '^https://[a-z0-9.-]+/#/activate/[A-Za-z0-9._-]+$') { $found }
}
# Through the desktop, so that the browser does not get this window's administrator rights.
function Open-Link([string]$Url) {
    Clear-DnsClientCache
    Start-Process -FilePath "$env:SystemRoot\explorer.exe" -ArgumentList ('"' + $Url + '"')
}

function Invoke-Status {
    $state = Get-TaskState $LinuxTask
    $drive = New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($script:Setting.Folder))
    $disk = Get-Item -Path (Join-Path $script:Setting.Folder 'disk\ext4.vhdx') -ErrorAction SilentlyContinue
    $size = if ($disk) { $disk.Length / 1GB } else { 0 }
    Show-Line ('Linux:    {0}, up to {1} GB of memory; {2:0} GB in {3}, {4:0} GB free there' -f $(if ($state -eq 'Running') { 'running' } else { 'stopped' }),
        $script:Setting.MemoryGB, $size, $script:Setting.Folder, ($drive.AvailableFreeSpace / 1GB))
    if ($state -ne 'Running') { Show-Info 'Start it with: harness start'; return 1 }
    Connect-Linux
    (Invoke-Guest 'harness status' -Show).ExitCode
}

# Whether Harness answers at an address of this computer, as another device would reach it.
function Test-Forward([string]$Address) {
    $name = $script:Setting.Name
    (Invoke-Program $Curl @('-fsk', '-m', '15', '-o', 'NUL', '--resolve', ('{0}:443:{1}' -f $name, $Address), "https://$name/api/health/ready")).ExitCode -eq 0
}

function Invoke-Doctor([string[]]$With) {
    $fix = $With -contains '--fix'
    Show-Step 'Windows'
    $failed = 0
    if ((Get-TaskState $LinuxTask) -eq 'Running') { Show-Good 'Linux is running' }
    elseif ($fix) { Invoke-LinuxStart; Show-Good 'Linux was off and has been started' }
    else { Show-Problem 'Harness is stopped. Start it with: harness start'; return 1 }
    $drive = New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($script:Setting.Folder))
    $free = $drive.AvailableFreeSpace / 1GB
    if ($free -ge 10) { Show-Good ('{0:0} GB free on {1}' -f $free, $drive.Name) }
    else { Show-Problem ('Only {0:0} GB free on {1}. Harness stops working when it is full: free some space.' -f $free, $drive.Name); $failed = 1 }
    Connect-Linux
    Show-Good "Linux answers at $script:Address"
    if ($fix) { Sync-Network }
    $wrong = @($Ports | Where-Object { (Get-Forward $_) -ne "$script:Address/$_" })
    if ($wrong) { Show-Problem "This computer does not pass port $($wrong -join ', ') on to Harness. Repair it with: harness doctor --fix"; $failed = 1 }
    if (-not @(Get-NetFirewallRule -Group $RuleGroup -ErrorAction SilentlyContinue | Where-Object { "$($_.Enabled)" -eq 'True' })) {
        Show-Problem 'The Windows firewall does not let other devices in. Repair it with: harness doctor --fix'; $failed = 1
    }
    if ((Get-AnnouncedName) -and (Get-TaskState $NameTask) -ne 'Running') { Show-Problem "Other devices cannot find the name $($script:Setting.Name). Repair it with: harness doctor --fix"; $failed = 1 }
    foreach ($network in @(Get-PublicNetwork)) {
        Show-Problem "Windows treats your network '$($network.Name)' as a public one, so other devices cannot open Harness. If it is yours: Settings > Network & internet > your network > Private network."
        $failed = 1
    }
    if ((Invoke-Guest "grep -qx ADDRESS=$script:Address /etc/harness/site.env").ExitCode) { Show-Problem 'Linux has got another address. Set Harness to it with: harness install'; $failed = 1 }
    if (Wait-Harness) { Show-Good 'Harness answers over HTTPS' }
    else { Show-Problem 'Harness does not answer over HTTPS'; $failed = 1 }
    $lans = @(Get-LanAddress)
    if (-not $lans) { Show-Problem 'This computer is on no network with a router'; $failed = 1 }
    foreach ($lan in $lans) {
        if (Test-Forward $lan.Address) { Show-Good "and at this computer's address on your network, $($lan.Address)" }
        else { Show-Problem "Harness does not answer at this computer's address on your network, $($lan.Address)"; $failed = 1 }
    }
    [Math]::Max($failed, (Invoke-Guest "harness doctor $($With -join ' ')" -Show).ExitCode)
}

# Copies the newest backup out of Linux. Its name comes from there, so it is checked.
function Save-Backup {
    $names = @((Invoke-Guest "ls -1 $GuestBackups").Output -split '\r?\n' | Where-Object { $_ -match '^\d{8}T\d{6}Z(-[A-Za-z0-9-]+)?$' } | Sort-Object)
    if (-not $names) { throw 'There is no backup in Linux.' }
    $name = $names[-1]
    Protect-Folder $Backups
    $target = Join-Path $Backups "$name.tar"
    Show-Step "Copying the backup to $target"
    try {
        $packed = Invoke-Guest "umask 077; tar -C $GuestBackups -cf backup.tar $name"
        if ($packed.ExitCode) { throw "The backup could not be packed: $($packed.Errors)" }
        if (-not (Copy-Guest 'harness:backup.tar' "$target.partial")) { throw 'The backup could not be copied out of Linux.' }
    }
    finally { [void](Invoke-Guest 'rm -f backup.tar') }
    Move-Item -Path "$target.partial" -Destination $target -Force
    Get-ChildItem -Path $Backups -Filter '*.tar' | Sort-Object Name -Descending | Select-Object -Skip $KeepBackups | Remove-Item
    Show-Good 'copied. It holds the keys of your Harness: keep a copy elsewhere, where you would keep passwords.'
}

function Invoke-Backup {
    [void](Wait-Harness) # the database may still be starting; one that does not start makes the backup fail with its reason
    if ((Invoke-Guest 'harness backup' -Show).ExitCode) { throw 'The backup failed (see above).' }
    Save-Backup
}

function Invoke-Restore([string[]]$With) {
    $asIs = if ($With -contains '--as-is') { '--as-is ' } else { '' }
    $sources = @($With | Where-Object { $_ -ne '--as-is' })
    if ($sources.Count -ne 1) {
        Show-Info "Backups in $($Backups):"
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
    Connect-Linux
    if ($inside) { $exit = (Invoke-Guest "harness restore $asIs$source" -Show).ExitCode }
    else {
        $incoming = '/var/lib/harness/incoming'
        try {
            Show-Step 'Copying the backup into Linux'
            if (-not (Copy-Guest $source 'harness:restore.tar')) { throw 'The backup could not be copied into Linux.' }
            $unpacked = Invoke-Guest "rm -rf $incoming && install -d -m 0700 $incoming && tar -C $incoming -xf restore.tar"
            if ($unpacked.ExitCode) { throw "This is not a Harness backup: $($unpacked.Errors)" }
            $exit = (Invoke-Guest "harness restore $asIs$incoming/*" -Show).ExitCode
        }
        finally { [void](Invoke-Guest "rm -rf $incoming restore.tar") }
    }
    if ($exit -eq 0) { Sync-Certificate }
    $exit
}

function Invoke-Start {
    Show-Step 'Starting Linux and Harness (up to a few minutes)'
    Invoke-LinuxStart
    Connect-Linux
    Show-Good "Linux is running at $script:Address"
    if (Wait-Harness) { Show-Good 'Harness is running' }
    else { Show-Problem 'Harness does not answer yet. Find out why with: harness doctor'; return 1 }
}

function Invoke-Stop {
    Show-Step 'Stopping Harness and its Linux (up to three minutes)'
    Invoke-LinuxStop
    Show-Good 'stopped. It stays off, also after a restart, until: harness start'
}

# With the server stopped, so that nothing happens after the backup and it can be restored as it is.
function Save-LastBackup {
    if (-not (Test-Path (Join-Path $script:Setting.Folder 'disk\ext4.vhdx'))) { Show-Info 'There is no complete Harness here, so there is nothing to back up.'; return }
    Show-Step 'Making a last backup'
    Invoke-LinuxStart
    Connect-Linux
    if ((Invoke-Guest 'test -x /usr/local/bin/harness').ExitCode) { Show-Info 'There is no complete Harness here, so there is nothing to back up.'; return }
    [void](Wait-Harness) # as for any backup
    $script:ServerStopped = $true
    $server = 'app.kubernetes.io/name=harness,app.kubernetes.io/component=server'
    $stopped = Invoke-Guest ("k3s kubectl -n harness scale deploy/harness-server --replicas=0 && " +
        "k3s kubectl -n harness wait --for=delete pod -l $server --timeout=300s")
    if ($stopped.ExitCode) { throw "Harness could not be stopped: $($stopped.Errors)" }
    if ((Invoke-Guest 'harness backup' -Show).ExitCode) { throw 'The backup failed (see above).' }
    Save-Backup
}

function Resume-Server {
    if ((Invoke-Guest 'k3s kubectl -n harness scale deploy/harness-server --replicas=1').ExitCode) { Show-Warning 'Harness may still be stopped. Run: harness doctor --fix' }
}

# Takes the account's Linux out of WSL, then the account with its profile, and everything Linux kept.
function Clear-Linux {
    $folder = $script:Setting.Folder
    if (Get-TaskState $LinuxTask) { Invoke-LinuxStop }
    $sid = Get-AccountSid
    if ($sid) {
        Register-Background -TaskName $LinuxTask -Internal 'remove-linux' -User "$env:COMPUTERNAME\$Account" -Secret (Edit-Account) -Once
        Start-ScheduledTask -TaskName $LinuxTask
        for ($second = 0; $second -lt 120 -and (Test-Path (Join-Path $folder 'disk\ext4.vhdx')); $second += 2) { Start-Sleep -Seconds 2 }
    }
    if (Get-TaskState $LinuxTask) { Unregister-ScheduledTask -TaskName $LinuxTask -Confirm:$false }
    if ($sid) {
        $userProfile = Get-CimInstance -ClassName Win32_UserProfile | Where-Object { $_.SID -eq $sid }
        try { $userProfile | Remove-CimInstance }
        catch { # Windows keeps the profile of a background account open until it restarts
            $clean = "`$ErrorActionPreference = 'Stop'; Get-CimInstance -ClassName Win32_UserProfile | Where-Object { `$_.SID -eq '$sid' } | Remove-CimInstance; Unregister-ScheduledTask -TaskName '$CleanTask' -Confirm:`$false"
            $task = @{
                TaskName = $CleanTask
                Action = New-ScheduledTaskAction -Execute $WindowsPowerShell -Argument (Join-Argument @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-Command', $clean))
                Trigger = New-ScheduledTaskTrigger -AtStartup
                Principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount # Windows itself
                Settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
            }
            Register-ScheduledTask @task -Force | Out-Null
            Show-Info "Windows deletes the last folder, $($userProfile.LocalPath), at its next restart."
        }
        Edit-AccountRight $sid @() -Remove
        Remove-LocalUser -Name $Account
    }
    Edit-SignInScreen -Remove
    if (Test-Path $folder) { Remove-Item $folder -Recurse -Force } # it was new or empty when Harness got it
}

function Invoke-Uninstall {
    $confirmed = $false
    $off = (Get-TaskState $LinuxTask) -eq 'Disabled'
    try {
        try { Save-LastBackup }
        catch {
            Show-Warning "No backup was saved: $($_.Exception.Message)"
            Show-Info 'Without one, everything in Harness is lost for good.'
        }
        Show-Info "Removing Harness deletes its Linux in $($script:Setting.Folder), with everything in it."
        $confirmed = (Read-Host 'Type delete to go on') -ceq 'delete'
        if (-not $confirmed) { throw 'Nothing was removed.' }
    }
    finally { # also after Ctrl+C
        if (-not $confirmed) {
            if ($script:ServerStopped) { Resume-Server }
            if ($off) { Invoke-LinuxStop } # as it was
        }
    }
    Show-Step 'Removing Harness'
    foreach ($port in $Ports) {
        if ((Get-Forward $port) -eq "$($script:Setting.Forwarded)/$port") { [void](Invoke-Program $Netsh @('interface', 'portproxy', 'delete', 'v4tov4', 'listenaddress=0.0.0.0', "listenport=$port")) }
    }
    Get-NetFirewallRule -Group $RuleGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    foreach ($task in $NameTask, $SetupTask) { if (Get-TaskState $task) { Stop-ScheduledTask -TaskName $task; Unregister-ScheduledTask -TaskName $task -Confirm:$false } }
    if ($script:Setting.Certificate) { Edit-TrustedRoot -Remove $script:Setting.Certificate }
    Clear-Linux
    Edit-MachinePath -Remove
    foreach ($path in (Get-StartMenuEntry), $Private, (Join-Path $Root 'bin'), (Join-Path $Root 'harness.ps1'), $SettingsFile) { if (Test-Path $path) { Remove-Item $path -Recurse -Force } }
    if (-not (Get-ChildItem -Path $Root -Force)) { Remove-Item $Root }
    Show-Good 'Harness is removed. The Windows Subsystem for Linux stays; other Linux systems were not touched.'
    if (Test-Path $Backups) { Show-Info "Your backups are still in $Backups" }
}

function Invoke-Main([string]$Name, [string[]]$With, $Option) {
    switch ($Name) { # what the scheduled tasks run
        'run-linux' { return Invoke-RunLinux }
        'remove-linux' { return Invoke-RemoveLinux }
        'answer-names' { return Invoke-AnswerName }
    }
    if ($Name -in 'help', '-h', '--help', '/?') { Show-Help; return 0 }
    $commands = 'install', 'status', 'doctor', 'upgrade', 'backup', 'restore', 'logs', 'start', 'stop', 'admin', 'recover', 'shell', 'uninstall'
    if ($Name -notin $commands) { Show-Help; return 64 }
    # Only what the Linux command takes; nothing here can end one command in Linux and begin another.
    if ($Name -ne 'restore') {
        $strange = @($With | Where-Object { $_ -notmatch '^[A-Za-z0-9._-]+$' })
        if ($strange) { Show-Problem "not understood: $($strange -join ' ')"; return 64 }
    }
    $setup = $null
    try {
        if (-not (Test-Elevated)) { Invoke-Elevated -Name $Name -With $With -Option $Option; return $Elsewhere }
        if ($Name -in 'install', 'uninstall') { $setup = Enter-Setup }
        Read-Setting
        if ($Name -eq 'install') { if ($With) { throw "not understood: $($With -join ' ') (see: harness help)" } }
        elseif (-not $script:Setting) { throw 'Harness is not installed on this computer.' }
        elseif (-not $script:Setting.Done -and $Name -ne 'uninstall') { throw 'Harness is not installed completely. Double-click Install-Harness.bat again, or run: harness install' }
        if ($Name -notin 'install', 'uninstall', 'status', 'doctor', 'start', 'stop', 'restore') { Connect-Linux }
        $result = switch ($Name) {
            'install' { Invoke-Install $Option }
            'status' { Invoke-Status }
            'doctor' { Invoke-Doctor $With }
            'backup' { Invoke-Backup }
            'restore' { Invoke-Restore $With }
            'start' { Invoke-Start }
            'stop' { Invoke-Stop }
            'uninstall' { Invoke-Uninstall }
            'shell' { (Invoke-Guest '' -Show).ExitCode }
            default { (Invoke-Guest "harness $Name $($With -join ' ')" -Show).ExitCode }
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
    finally { if ($setup) { $setup.Dispose() } }
}

# In the older kind of window a click selects text, and that halts the setup until someone presses a key.
function Disable-ClickToSelect {
    Add-Type -Namespace Harness -Name Window -MemberDefinition @'
[DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);
[DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr handle, out uint mode);
[DllImport("kernel32.dll")] static extern bool SetConsoleMode(IntPtr handle, uint mode);
public static void DisableClickToSelect() {
    IntPtr input = GetStdHandle(-10);
    uint mode;
    if (GetConsoleMode(input, out mode)) SetConsoleMode(input, (mode | 0x80) & ~0x40u); // extended flags, without quick edit
}
'@
    [Harness.Window]::DisableClickToSelect()
}

# Dot-sourcing (tests) defines the functions without running a command.
if ($MyInvocation.InvocationName -ne '.') {
    if ($Window) { Disable-ClickToSelect }
    $code = Invoke-Main -Name $Command -With @($Argument) -Option @{
        Name = $Name; Admin = $Admin; MemoryGB = $MemoryGB; DiskFolder = $DiskFolder; Given = @($PSBoundParameters.Keys)
    }
    if ($Window -and $code -ne $Elsewhere) { [void](Read-Host 'Press Enter to close this window') }
    exit $code
}
