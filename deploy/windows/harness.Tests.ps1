# Tests of harness.ps1, run by scripts/test-harness-windows in Microsoft's PowerShell container. Windows, WSL and Linux are
# replaced by the functions below, which take the parameters Microsoft documents for the real commands: a misspelt one fails.

BeforeAll {
    $env:HARNESS_ROOT = Join-Path $TestDrive 'Harness'
    $env:COMPUTERNAME = 'PC'
    $env:USERPROFILE = Join-Path $TestDrive 'profile'
    New-Item -ItemType Directory $env:USERPROFILE | Out-Null
    . (Join-Path $PSScriptRoot 'harness.ps1')
    $script:Linux = Join-Path $Root 'linux'

    # The computer: what the replaced commands act on, and the calls that changed something, in order.
    function Reset-Computer {
        if (Test-Path $Root) { Remove-Item $Root -Recurse -Force }
        $script:Setting = $null; $script:Address = ''; $script:ServerStopped = $false; $script:Unattended = $true
        $script:Pc = @{ Calls = @(); Guest = @(); Tasks = @{}; Internal = @{}; Account = $null; Rules = @(); Forward = @{}; Trusted = @(); Wsl = '3.0.5.0'; Feature = 'Enabled'
            RestartDue = $false; Hypervisor = $true; Public = $false; Asked = @(); Typed = ''; Refuse = ''; BackupNames = @('20260101T000000Z-manual'); Installed = $false; Link = 'https://harness.local/#/activate/abc' }
    }
    function Add-Call([string]$Text) { $Pc.Calls += $Text }
    function Get-CallIndex([string]$Like) {
        for ($i = 0; $i -lt $Pc.Calls.Count; $i++) { if ($Pc.Calls[$i] -like $Like) { return $i } }
        throw "no call like $Like in: $($Pc.Calls -join ' | ')"
    }

    function Get-ScheduledTask { [CmdletBinding()] param([string[]]$TaskName) if ($Pc.Tasks.ContainsKey($TaskName[0])) { [pscustomobject]@{ State = $Pc.Tasks[$TaskName[0]] } } }
    function Start-ScheduledTask {
        param([string]$TaskName)
        Add-Call "start $TaskName"
        $Pc.Tasks[$TaskName] = 'Running'
        if ($TaskName -ne $LinuxTask) { return }
        $folder = $script:Setting.Folder
        if ($Pc.Internal[$TaskName] -eq 'remove-linux') { Remove-Item (Join-Path $folder 'disk') -Recurse; $Pc.Tasks[$TaskName] = 'Ready'; return }
        if ($Pc.Refuse -eq 'linux') { Set-Content (Join-Path $folder 'log.txt') 'failed: no memory'; return }
        New-Item -ItemType Directory (Join-Path $folder 'disk') -Force | Out-Null
        Set-Content (Join-Path $folder 'disk/ext4.vhdx') 'disk'
        Remove-Item (Join-Path $folder 'ubuntu.wsl') -ErrorAction SilentlyContinue
        Set-Content (Join-Path $folder 'address') '172.20.0.5 ssh-ed25519 AAAAhost'
    }
    function Enable-ScheduledTask { param([string]$TaskName) $Pc.Tasks[$TaskName] = 'Ready' }
    function Disable-ScheduledTask { param([string]$TaskName) Add-Call "disable $TaskName"; $Pc.Tasks[$TaskName] = 'Disabled' }
    function Stop-ScheduledTask { param([string]$TaskName) }
    function Get-Process { [CmdletBinding()] param([string]$Name, [switch]$IncludeUserName) 'PC\friend', 'PC\HarnessLinux' | ForEach-Object { [pscustomobject]@{ Name = $Name; UserName = if ($IncludeUserName) { $_ } } } }
    function Stop-Process { param([Parameter(ValueFromPipeline)]$InputObject, [switch]$Force) process { Add-Call "end $($InputObject.Name) of $($InputObject.UserName) force=$Force" } }
    function Unregister-ScheduledTask { [CmdletBinding(SupportsShouldProcess)] param([string[]]$TaskName) if ($Pc.Tasks.ContainsKey($TaskName[0])) { Add-Call "unregister $TaskName"; $Pc.Tasks.Remove($TaskName[0]) } }
    function New-ScheduledTaskAction { param([string]$Execute, [string]$Argument) "$Execute $Argument" }
    function New-ScheduledTaskTrigger { param([switch]$AtLogOn, [switch]$AtStartup, [string]$User) if ($AtStartup) { 'startup' } else { "$User" } }
    function New-ScheduledTaskPrincipal { param([string]$UserId, [string]$LogonType, [string]$RunLevel) "$UserId $LogonType $RunLevel" }
    function New-ScheduledTaskSettingsSet { param([switch]$AllowStartIfOnBatteries, [switch]$DontStopIfGoingOnBatteries) }
    function Register-ScheduledTask { param([string]$TaskName, $Action, $Trigger, $Principal, $Settings, [switch]$Force) Add-Call "sign-in task for $Trigger, $Principal"; $Pc.Tasks[$TaskName] = 'Ready' }

    function Get-LocalUser { [CmdletBinding()] param([string[]]$Name) $Pc.Account }
    function New-LocalUser {
        param([string]$Name, [securestring]$Password, [string]$Description, [switch]$PasswordNeverExpires, [switch]$AccountNeverExpires, [switch]$UserMayNotChangePassword)
        if ($Description.Length -gt 48) { throw 'The description is too long.' }
        Add-Call "account $Name"; $Pc.Account = [pscustomobject]@{ Name = $Name; SID = 'S-1-5-21-1-2-3-1005'; Description = $Description }
    }
    function Set-LocalUser { param([string]$Name, [securestring]$Password) Add-Call "new password for $Name" }
    function Remove-LocalUser { param([string[]]$Name) Add-Call 'remove account'; $Pc.Account = $null }

    function Get-NetFirewallRule { [CmdletBinding()] param([string[]]$Group) $Pc.Rules }
    function New-NetFirewallRule { param([string]$DisplayName, [string]$Group, [string]$Direction, [string]$Action, [string[]]$Profile, [string]$Protocol, [string[]]$LocalPort, [string]$Program) $Pc.Rules += [pscustomobject]@{ Name = $DisplayName; Profile = $Profile; Port = $LocalPort; Enabled = 'True' } }
    function Remove-NetFirewallRule { param([Parameter(ValueFromPipeline)]$InputObject) process { $Pc.Rules = @() } }
    function Get-NetConnectionProfile { [CmdletBinding()] param([uint32[]]$InterfaceIndex) [pscustomobject]@{ Name = 'Home'; InterfaceIndex = $InterfaceIndex[0]; NetworkCategory = if ($Pc.Public) { 'Public' } else { 'Private' } } }
    function Set-NetConnectionProfile { param([uint32[]]$InterfaceIndex, [string]$NetworkCategory) Add-Call "network $InterfaceIndex $NetworkCategory"; $Pc.Public = $false }
    function Get-WindowsOptionalFeature { param([switch]$Online, [string]$FeatureName) [pscustomobject]@{ State = $Pc.Feature } }
    function Enable-WindowsOptionalFeature { [CmdletBinding()] param([switch]$Online, [string[]]$FeatureName, [switch]$All, [switch]$NoRestart) Add-Call "enable $FeatureName restart=$(-not $NoRestart)"; $Pc.Feature = 'Enabled' } # says so before the restart, too
    function Get-CimInstance {
        param([string]$ClassName)
        if ($ClassName -eq 'Win32_UserProfile') { if ($Pc.Account) { [pscustomobject]@{ SID = $Pc.Account.SID; LocalPath = 'C:\Users\HarnessLinux' } } }
        else { [pscustomobject]@{ UserName = 'PC\friend'; HypervisorPresent = $Pc.Hypervisor; TotalPhysicalMemory = 31.8GB } }
    }
    function Remove-CimInstance { param([Parameter(ValueFromPipeline)]$InputObject) process { Add-Call 'remove profile'; if ($Pc.Refuse -eq 'profile') { throw 'in use' } } }
    function Restart-Computer { Add-Call 'restart Windows' }

    # A whole Windows 11 computer, for the flows.
    function Get-GoodComputer([hashtable]$But = @{}) {
        $fact = @{ Edition = 'Core'; Build = 26200; Architecture = 'AMD64'; MemoryGB = 31.8; HypervisorRunning = $true; VirtualizationOn = $false
            SshClient = $true; Forwarding = $true; Drive = 'C:\'; DriveFormat = 'NTFS'; FreeGB = 300; Busy = @() }
        foreach ($key in $But.Keys) { $fact[$key] = $But[$key] }
        [pscustomobject]$fact
    }
    function Get-Option([hashtable]$But = @{}) {
        $option = @{ Name = ''; Admin = ''; MemoryGB = 0; DiskFolder = ''; Given = @($But.Keys) }
        foreach ($key in $But.Keys) { $option[$key] = $But[$key] }
        $option
    }
}

Describe 'the checks before anything changes' {
    It 'accepts Windows 11 Home' { Get-ComputerProblem (Get-GoodComputer) | Should -BeNullOrEmpty }
    It 'accepts a computer where virtualization is on but not yet used' {
        Get-ComputerProblem (Get-GoodComputer @{ HypervisorRunning = $false; VirtualizationOn = $true }) | Should -BeNullOrEmpty
    }
    It 'accepts a 16 GB computer whose graphics take a part' { Get-ComputerProblem (Get-GoodComputer @{ MemoryGB = 13.4 }) | Should -BeNullOrEmpty }
    It 'says what to do about <Case>' -ForEach @(
        @{ Case = 'Windows Server'; But = @{ Edition = 'ServerStandard' }; Says = '*Windows Server*' }
        @{ Case = 'an old Windows 10'; But = @{ Build = 19044 }; Says = '*Windows Update*' }
        @{ Case = 'Windows on Arm'; But = @{ Architecture = 'ARM64' }; Says = '*Arm is not supported*' }
        @{ Case = 'virtualization turned off'; But = @{ HypervisorRunning = $false }; Says = '*UEFI Firmware Settings*SVM Mode*' }
        @{ Case = 'too little memory'; But = @{ MemoryGB = 11.9 }; Says = '*a computer with 16 GB of memory*' }
        @{ Case = 'a full drive'; But = @{ FreeGB = 20 }; Says = '*another drive*' }
        @{ Case = 'a drive that is not NTFS'; But = @{ DriveFormat = 'exFAT' }; Says = '*NTFS*' }
        @{ Case = 'no SSH client'; But = @{ SshClient = $false }; Says = '*Optional features*' }
        @{ Case = 'a service of Windows that is turned off'; But = @{ Forwarding = $false }; Says = '*IP Helper*Automatic*' }
        @{ Case = 'a port in use'; But = @{ Busy = @('Port 80 is already used by IIS.') }; Says = '*Port 80*' }
    ) { @(Get-ComputerProblem (Get-GoodComputer $But)) | Should -BeLike $Says }
    It 'reports every problem at once' { @(Get-ComputerProblem (Get-GoodComputer @{ Build = 17763; MemoryGB = 4; FreeGB = 1 })).Count | Should -Be 3 }

    It 'refuses a drive or a folder that holds something, because it closes the folder and deletes it at the end' {
        $mine = Join-Path $TestDrive 'mine'; New-Item -ItemType Directory $mine | Out-Null; Set-Content (Join-Path $mine 'letter.txt') 'x'
        { Get-LinuxFolder $mine } | Should -Throw '*new or empty folder*'
        { Get-LinuxFolder '/' } | Should -Throw '*new or empty folder*'
        { Get-LinuxFolder (Join-Path $TestDrive 'mine[1]') } | Should -Throw '*new or empty folder*'
        Get-LinuxFolder (Join-Path $TestDrive 'absent') | Should -Be (Join-Path $TestDrive 'absent')
    }
}

Describe 'the answers to devices that look for the name' {
    BeforeAll {
        $script:Names = 'harness.local', 'companion.harness.local'
        function Get-Question([string]$HostName, [int]$Type, [byte[]]$Id = (0, 0)) {
            $bytes = [byte[]]($Id + (0, 0, 0, 1, 0, 0, 0, 0, 0, 0))
            foreach ($label in $HostName.Split('.')) { $bytes += [byte]$label.Length; $bytes += [Text.Encoding]::ASCII.GetBytes($label) }
            [byte[]]($bytes + (0, 0, $Type, 0, 1))
        }
        function Get-Answer([byte[]]$Question, [switch]$Short) { , @(ConvertTo-NameAnswer -Question $Question -HostName $Names -Address '192.168.1.20' -Short:$Short) }
        function Get-Text([byte[]]$Bytes) { ($Bytes | ForEach-Object { '{0:x2}' -f $_ }) -join '' }
        $script:EncodedName = '076861726e657373056c6f63616c00'
    }
    It 'gives everyone the address, and says that there is no IPv6 one' {
        $answers = Get-Answer (Get-Question 'Harness.local' 1)
        $answers.Count | Should -Be 1
        Get-Text $answers[0] | Should -Be ("000084000000000100000001$EncodedName" + '00018001000000780004c0a80114' + 'c00c002f8001000000780005c00c000140').Replace($EncodedName, '074861726e657373056c6f63616c00')
        Get-Text (Get-Answer (Get-Question 'harness.local' 28))[0] | Should -Be ("000084000000000100000000$EncodedName" + '002f8001000000780005c00c000140')
    }
    It 'gives a simple client its question back' {
        Get-Text (Get-Answer (Get-Question 'harness.local' 1 (0x12, 0x34)) -Short)[0] |
            Should -Be ("123484000001000100000001$EncodedName" + '00010001' + 'c00c000100010000000a0004c0a80114' + 'c00c002f00010000000a0005c00c000140')
    }
    It 'answers for the companion name too' { (Get-Answer (Get-Question 'companion.harness.local' 255)).Count | Should -Be 1 }
    It 'keeps quiet about <Case>' -ForEach @(
        @{ Case = 'another name'; Make = { Get-Question 'printer.local' 1 } }, @{ Case = 'another kind of question'; Make = { Get-Question 'harness.local' 16 } }
        @{ Case = 'an answer'; Make = { $q = Get-Question 'harness.local' 1; $q[2] = 0x84; $q } }, @{ Case = 'a question cut short'; Make = { (Get-Question 'harness.local' 1)[0..20] } }
        @{ Case = 'a label longer than the packet'; Make = { $q = Get-Question 'harness.local' 1; $q[12] = 60; $q } }, @{ Case = 'nothing'; Make = { , [byte[]]@() } }
    ) { (Get-Answer (& $Make)).Count | Should -Be 0 }
    It 'answers a packet that asks the same a hundred times once, and looks at no packet or name longer than they may be' {
        $one = Get-Question 'harness.local' 1
        $many = [byte[]]($one[0..11] + (1..100 | ForEach-Object { $one[12..($one.Length - 1)] })); $many[5] = 100
        (Get-Answer $many).Count | Should -Be 1
        (Get-Answer ([byte[]]($one + (New-Object byte[] 9000)))).Count | Should -Be 0
        $long = Get-Question ((@('a' * 60) * 5 + 'local') -join '.') 1
        (Get-Answer ([byte[]]($long[0..4] + 2 + $long[6..($long.Length - 1)] + $one[12..($one.Length - 1)]))).Count | Should -Be 0
    }
    It 'knows which of its addresses is on the network of the one who asks' {
        Test-SameNetwork -One '192.168.1.20' -Other '192.168.1.200' -Prefix 24 | Should -BeTrue
        Test-SameNetwork -One '192.168.1.20' -Other '192.168.2.20' -Prefix 24 | Should -BeFalse
        Test-SameNetwork -One '10.0.4.1' -Other '10.0.7.255' -Prefix 22 | Should -BeTrue
    }
}

Describe 'the task that runs Linux' {
    BeforeEach {
        Reset-Computer
        New-Item -ItemType Directory $Linux -Force | Out-Null
        $script:Setting = [pscustomobject]@{ Name = 'harness.local'; Admin = 'admin'; MemoryGB = 12; Folder = $Linux; Key = 'ssh-ed25519 AAAA harness'; Trust = $true; Certificate = ''; Done = $false }
        Save-Setting
        $script:Wsl = @(); $script:Listed = ''; $script:Statuses = [Collections.Queue]@(0); $script:Address = $null
        Mock Get-WslFact { [pscustomobject]@{ Version = [version]'3.0.5'; Program = 'wsl.exe' } }
        Mock Invoke-Program {
            $script:Wsl += "$($With[0]) $($With[1])" + $(if ($With -contains '/usr/bin/sleep') { ' sleep' })
            $answer = [pscustomobject]@{ ExitCode = 0; Output = ''; Errors = '' }
            if ($With[0] -eq '--list') { $answer.Output = $script:Listed }
            elseif ($With -contains '/bin/bash') {
                $answer.ExitCode = $script:Statuses.Dequeue()
                $answer.Output = "Setting up ssh`n172.20.0.5 ssh-ed25519 AAAAhost`n"
                $script:Started = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(($With[-1] -split ' ')[1]))
            }
            elseif ($With -contains '/usr/bin/sleep') { $script:ImageLeft = Test-Path (Join-Path $Linux 'ubuntu.wsl'); $script:Reported = [IO.File]::ReadAllText((Join-Path $Linux 'address')) }
            $answer
        }
    }
    It 'makes Linux from the image the first time, starts it twice, and then says where it is' {
        Set-Content (Join-Path $Linux 'ubuntu.wsl') 'image'; $script:Statuses = [Collections.Queue]@(75, 0)
        Invoke-RunLinux | Should -Be 0
        $Wsl | Should -Be '--shutdown ', '--list --quiet', '--install --from-file', '-d Harness', '--terminate Harness', '-d Harness', '-d Harness sleep'
        $ImageLeft | Should -BeFalse; $Reported | Should -Be '172.20.0.5 ssh-ed25519 AAAAhost'
        $Started | Should -BeLike "KEY='ssh-ed25519 AAAA harness'*"
        [IO.File]::ReadAllText((Join-Path $env:USERPROFILE '.wslconfig')) | Should -BeLike '*memory=12GB*networkingMode=nat*'
        Test-Path (Join-Path $Linux 'address') | Should -BeFalse
    }
    It 'never takes a complete Linux out of WSL' {
        $script:Listed = "Harness`r`n"
        Invoke-RunLinux | Should -Be 0
        $Wsl | Should -Be '--shutdown ', '-d Harness', '-d Harness sleep'
    }
    It 'makes one anew that was interrupted' {
        Set-Content (Join-Path $Linux 'ubuntu.wsl') 'image'; $script:Listed = "Ubuntu`r`nHarness`r`n"
        Invoke-RunLinux | Should -Be 0
        $Wsl[2..3] | Should -Be '--unregister Harness', '--install --from-file'
    }
    It 'keeps the image and the reason when Linux does not start' {
        Set-Content (Join-Path $Linux 'ubuntu.wsl') 'image'; $script:Statuses = [Collections.Queue]@(1)
        Invoke-RunLinux | Should -Be 1
        Test-Path (Join-Path $Linux 'ubuntu.wsl') | Should -BeTrue
        [IO.File]::ReadAllText((Join-Path $Linux 'log.txt')) | Should -BeLike '*Setting up ssh*failed: Linux could not be started*'
    }
}

Describe 'the commands' {
    BeforeAll {
        function Get-TestCertificate([string]$Subject) {
            $key = [Security.Cryptography.RSA]::Create(2048)
            $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new("CN=$Subject", $key, 'SHA256', [Security.Cryptography.RSASignaturePadding]::Pkcs1)
            $request.CreateSelfSigned([DateTimeOffset]::Now, [DateTimeOffset]::Now.AddDays(1))
        }
        $script:First = Get-TestCertificate 'first'; $script:Second = Get-TestCertificate 'second'
        function Invoke-Test([string]$Command, [string[]]$With = @(), [hashtable]$Option = @{}) {
            $script:Setting = $null; $script:Address = ''; $script:ServerStopped = $false
            Invoke-Main -Name $Command -With $With -Option (Get-Option $Option)
        }
    }
    BeforeEach {
        Reset-Computer
        $script:Said = ''; $Pc.Certificate = $First
        Mock Write-Host { $script:Said += "$Object`n" }
        Mock Read-Host { $Pc.Asked += @("$Prompt"); $Pc.Typed }
        Mock Start-Sleep { }
        Mock Test-Elevated { $true }
        Mock Get-ComputerFact { Get-GoodComputer }
        Mock Test-NameTaken { $false }
        Mock Block-Sleep { }
        Mock Protect-Folder { New-Item -ItemType Directory -Path $Path -Force | Out-Null }
        Mock Edit-AccountRight { Add-Call "rights remove=$Remove $($Right -join ',')" }
        Mock Edit-SignInScreen { Add-Call "sign-in screen remove=$Remove" }
        Mock Edit-MachinePath { Add-Call "path remove=$Remove" }
        Mock Get-StartMenuEntry { Join-Path $TestDrive 'Harness.url' }
        Mock Open-Link { Add-Call "open $Url" }
        Mock Get-WslFact { if ($Pc.Wsl) { [pscustomobject]@{ Version = [version]$Pc.Wsl; Program = 'wsl.exe' } } }
        Mock Test-RestartDue { $Pc.RestartDue }
        Mock Save-RestartDue { $Pc.RestartDue = $true }
        Mock Get-LanAddress { [pscustomobject]@{ Address = '192.168.1.20'; Prefix = 24; Index = 7 } }
        Mock Get-Forward { "$($Pc.Forward["$Port"])" }
        Mock Register-Background { Add-Call "task $TaskName $Internal as $User"; $Pc.Tasks[$TaskName] = 'Ready'; $Pc.Internal[$TaskName] = $Internal }
        Mock Save-Download { Add-Call "download $Url"; Set-Content $Path 'file' }
        Mock Test-TrustedRoot { $Pc.Trusted -contains $Thumbprint }
        Mock Edit-TrustedRoot { if ($Remove) { $Pc.Trusted = @($Pc.Trusted | Where-Object { $_ -ne $Remove }) } else { $Pc.Trusted += $Certificate.Thumbprint } }
        Mock Copy-Guest { Add-Call "copy $From"; if ($Pc.Refuse -eq 'copy') { return $false }; if ($From -like 'harness:*') { Set-Content $To 'tar' }; $true }
        Mock Invoke-Program {
            $answer = [pscustomobject]@{ ExitCode = 0; Output = ''; Errors = '' }
            if ($File -eq $Netsh) {
                $port = ($With -match '^listenport=')[0].Substring(11)
                if ($With -contains 'delete') { $Pc.Forward.Remove($port) } else { $Pc.Forward[$port] = ($With -match '^connectaddress=')[0].Substring(15) + "/$port" }
            }
            elseif ($File -eq $Msiexec) { Add-Call 'install WSL'; $answer.ExitCode = 3010; $Pc.Wsl = '3.0.5.0' }
            elseif ($File -eq $SshKeygen) { Set-Content $SshKey 'private'; Set-Content "$SshKey.pub" 'ssh-ed25519 AAAAkey harness' }
            $answer
        }
        Mock Invoke-Guest {
            $Pc.Guest += $Line; Add-Call "guest $Line"
            $answer = [pscustomobject]@{ ExitCode = 0; Output = ''; Errors = '' }
            switch -Wildcard ($Line) {
                'test -x *' { $answer.ExitCode = [int](-not $Pc.Installed) }
                'script *' { if ($Pc.Refuse -eq 'install') { $answer.ExitCode = 1 } else { $Pc.Installed = $true } }
                'grep -aoE *' { $answer.Output = "$($Pc.Link)`n" }
                '*harness-local-ca*' { $answer.Output = [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes($Pc.Certificate.ExportCertificatePem())) }
                'ls -1 *' { $answer.Output = $Pc.BackupNames -join "`n" }
                'systemctl poweroff' { Remove-Item (Join-Path $script:Setting.Folder 'address') }
                '*api/health/ready*' { $answer.ExitCode = [int]($Pc.Refuse -eq 'answer') }
                'harness backup' { $answer.ExitCode = [int]($Pc.Refuse -eq 'backup') }
            }
            $answer
        }
    }

    Context 'install' {
        It 'sets everything up and asks nothing with -Yes' {
            Invoke-Test 'install' | Should -Be 0
            $order = 'account HarnessLinux', 'rights remove=False SeBatchLogonRight,SeDeny*', "download $UbuntuUrl", 'task Harness run-linux as PC\HarnessLinux', 'start Harness',
                'task Harness name answer-names as S-1-5-19', 'guest script *' | ForEach-Object { Get-CallIndex $_ }
            $order | Should -Be ($order | Sort-Object)
            $Pc.Forward.Keys | Sort-Object | Should -Be '443', '80', '8443'; $Pc.Forward['443'] | Should -Be '172.20.0.5/443'
            $Pc.Rules | ForEach-Object { $_.Profile | Should -Be 'Private', 'Domain' }
            $Pc.Guest -like 'script *' | Should -BeLike "script -qefc 'HARNESS_LAN=192.168.1.20/24 bash harness-installer install --yes --address 172.20.0.5 --hostname harness.local --admin admin' *"
            $Pc.Trusted | Should -Be $First.Thumbprint
            [IO.File]::ReadAllText((Join-Path $Private 'known_hosts')) | Should -Be "harness ssh-ed25519 AAAAhost`n"
            $Pc.Asked | Should -BeNullOrEmpty; $Pc.Calls | Should -Not -Contain "open $($Pc.Link)"
            [IO.File]::ReadAllText((Join-Path $Root 'harness.ps1')) | Should -BeExactly ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'harness.ps1')))
        }
        It 'uses no folder that someone put a file in before it was closed' {
            Mock Protect-Folder { New-Item -ItemType Directory -Path $Path -Force | Out-Null; Set-Content (Join-Path $Path 'ubuntu.wsl') 'not checked' }
            Invoke-Test 'install' @() @{ DiskFolder = (Join-Path $TestDrive 'other') } | Should -Be 1
            $Said | Should -Match 'new or empty folder'; $Pc.Calls | Should -BeNullOrEmpty; Test-Path $SettingsFile | Should -BeFalse
        }
        It 'opens Harness at the sign-in link when that is wanted' {
            $script:Unattended = $false; $Pc.Typed = 'yes'
            Invoke-Test 'install' @() @{ Admin = 'bob' } | Should -Be 0
            $Pc.Calls | Should -Contain "open $($Pc.Link)"
        }
        It 'installs WSL, restarts only when told to, and goes on by itself after the sign-in without asking again' {
            $Pc.Wsl = ''; $Pc.Feature = 'Disabled'
            Invoke-Test 'install' @() @{ Name = 'study'; Admin = 'bob' } | Should -Be 0
            $Pc.Calls | Should -Contain 'install WSL'; $Pc.Calls | Should -Contain 'enable VirtualMachinePlatform restart=False'
            $Pc.Calls | Should -Contain 'sign-in task for PC\friend, PC\friend Interactive Highest'
            $Pc.Calls | Should -Not -Contain 'restart Windows'; $Pc.Account | Should -BeNullOrEmpty
            Mock Get-ComputerFact { throw 'checked again' }
            Invoke-Test 'install' | Should -Be 0 # again, without a restart
            $Pc.Account | Should -BeNullOrEmpty; $Pc.Tasks.Keys | Should -Contain $SetupTask
            $Pc.RestartDue = $false; $script:Unattended = $false; $Pc.Typed = 'no'
            Invoke-Test 'install' | Should -Be 0
            $Pc.Tasks.Keys | Should -Not -Contain $SetupTask
            $Pc.Guest -like 'script *' | Should -BeLike '*--hostname study.local --admin bob*'
            $Pc.Asked | Should -BeLike 'Open Harness now*'
        }
        It 'restarts Windows when told to' {
            $Pc.Feature = 'Disabled'; $script:Unattended = $false; $Pc.Typed = 'yes'
            Invoke-Test 'install' @() @{ Admin = 'bob' } | Should -Be 0
            $Pc.Calls[-1] | Should -Be 'restart Windows'
        }
        It 'asks before it updates WSL, and leaves a newer one alone' {
            $Pc.Wsl = '2.5.9.0'; $script:Unattended = $false; $Pc.Typed = 'no'
            $script:Setting = [pscustomobject]@{ Name = 'harness.local'; Admin = 'admin'; MemoryGB = 8; Folder = $Linux; Key = ''; Trust = $false; Forwarded = ''; Certificate = ''; Done = $false }; Save-Setting
            Invoke-Test 'install' | Should -Be 1; $Pc.Calls | Should -Not -Contain 'install WSL'
            $Pc.Wsl = '3.1.0.0'
            Invoke-Test 'install' | Should -Be 0; $Pc.Calls | Should -Not -Contain 'install WSL'
        }
        It 'says so when Windows does not run the part it needs' {
            $Pc.Hypervisor = $false
            Invoke-Test 'install' | Should -Be 1; $Said | Should -Match 'hypervisorlaunchtype'
        }
        It 'goes on where it stopped when the Linux installer fails' {
            $Pc.Refuse = 'install'
            Invoke-Test 'install' | Should -Be 1; $Said | Should -Match 'Run this again'
            Invoke-Test 'status' | Should -Be 1; $Said | Should -Match 'not installed completely'
            $Pc.Refuse = ''; $Pc.Calls = @()
            Invoke-Test 'install' | Should -Be 0
            $Pc.Calls | Should -Not -Contain 'account HarnessLinux'; $Pc.Calls | Should -Not -Contain "download $UbuntuUrl"
        }
        It 'shows why Linux does not start' {
            Mock Get-Date { $script:Clock = $Clock.AddMinutes(5); $Clock }; $script:Clock = [datetime]'2026-01-01'
            $Pc.Refuse = 'linux'
            Invoke-Test 'install' | Should -Be 1; $Said | Should -Match 'failed: no memory'
        }
        It 'uses the installed command the second time, and changes what is asked for' {
            Invoke-Test 'install' | Should -Be 0
            $Pc.Calls = @(); $Pc.Guest = @()
            Invoke-Test 'install' @() @{ Name = 'study'; MemoryGB = 16; DiskFolder = 'D:\x' } | Should -Be 0
            $Pc.Guest -like 'script *' | Should -BeLike "*'HARNESS_LAN=* harness install --yes *--hostname study.local --admin admin'*"
            Get-CallIndex 'guest systemctl poweroff' | Should -BeLessThan (Get-CallIndex 'start Harness')
            ([IO.File]::ReadAllText($SettingsFile) | ConvertFrom-Json).MemoryGB | Should -Be 16
            $Said | Should -Match '-DiskFolder has no effect'
            Invoke-Test 'install' @() @{ MemoryGB = 27 } | Should -Be 1; $Said | Should -Match 'leaves Windows too little'
        }
        It 'does not run twice at once' {
            $other = Enter-Setup
            try { Invoke-Test 'install' | Should -Be 1 } finally { $other.Dispose() }
            $Said | Should -Match 'another window'; $Pc.Calls | Should -BeNullOrEmpty
            Invoke-Test 'install' | Should -Be 0
        }
        It 'offers to open a network that Windows calls public, and does not without a person' {
            $Pc.Public = $true
            Invoke-Test 'install' | Should -Be 0; $Pc.Public | Should -BeTrue; $Said | Should -Match 'Private network'
            $script:Unattended = $false; $Pc.Typed = 'yes'
            Invoke-Test 'install' | Should -Be 0; $Pc.Public | Should -BeFalse
        }
        It 'leaves the certificate that was there already to its owner' {
            $Pc.Trusted = @($First.Thumbprint)
            Invoke-Test 'install' | Should -Be 0
            ([IO.File]::ReadAllText($SettingsFile) | ConvertFrom-Json).Certificate | Should -Be ''
        }
        It 'changes nothing on a computer that does not fit, when the answer is no, or for a name another device has' {
            Mock Get-ComputerFact { Get-GoodComputer @{ MemoryGB = 8 } }
            Invoke-Test 'install' | Should -Be 1
            Mock Get-ComputerFact { Get-GoodComputer }
            $script:Unattended = $false; $Pc.Typed = 'no'
            Invoke-Test 'install' | Should -Be 1
            $script:Unattended = $true; Mock Test-NameTaken { $true }
            Invoke-Test 'install' | Should -Be 1; $Said | Should -Match 'already called harness\.local'
            $Pc.Calls | Should -BeNullOrEmpty; Test-Path $Root | Should -BeFalse
        }
        It 'does not take over an account it did not make' {
            $Pc.Account = [pscustomobject]@{ Name = $Account; SID = 'S-1-5-21-9'; Description = 'mine' }
            Invoke-Test 'install' | Should -Be 1; $Said | Should -Match 'did not make'; $Pc.Calls | Should -BeNullOrEmpty
        }
        It 'refuses <Case>' -ForEach @(
            @{ Case = 'a name that is not one'; Option = @{ Name = 'My PC' } }, @{ Case = 'a name with a command in it'; Option = @{ Name = 'a;reboot' } }
            @{ Case = 'a username with a command in it'; Option = @{ Admin = 'bob;reboot' } }, @{ Case = 'too little memory'; Option = @{ MemoryGB = 4 } }
            @{ Case = 'memory Windows needs itself'; Option = @{ MemoryGB = 30 } }
        ) { Invoke-Test 'install' @() $Option | Should -Be 1; $Pc.Calls | Should -BeNullOrEmpty }
    }

    Context 'an installed Harness' {
        BeforeEach { Invoke-Test 'install' | Out-Null; $Pc.Calls = @(); $Pc.Guest = @(); $script:Said = '' }

        It 'asks Windows for administrator rights, with the same command' {
            Mock Test-Elevated { $false }
            Mock Start-Process { Add-Call $ArgumentList[0] }
            Invoke-Test 'upgrade' @('--to', 'aaaaaaaaaaaa') @{ Name = 'x y'; Yes = $true } | Should -Be 10
            $Pc.Calls | Should -BeLike '*harness.ps1* upgrade --to aaaaaaaaaaaa *-Window'
            $Pc.Calls | Should -BeLike '* -Name "x y"*'; $Pc.Calls | Should -BeLike '* -Yes*'; $Pc.Guest | Should -BeNullOrEmpty
        }
        It 'passes <Command> on' -ForEach @(
            @{ Command = 'logs'; With = @('web'); Line = 'harness logs web' }, @{ Command = 'upgrade'; With = @('--to', 'aaaaaaaaaaaa'); Line = 'harness upgrade --to aaaaaaaaaaaa' }
            @{ Command = 'recover'; With = @('b6402749-92dc'); Line = 'harness recover b6402749-92dc' }, @{ Command = 'doctor'; With = @('--fix'); Line = 'harness doctor --fix' }
        ) { Invoke-Test $Command $With | Should -Be 0; $Pc.Guest[-1].Trim() | Should -Be $Line }
        It 'passes nothing on that could be a second command' {
            foreach ($bad in 'web;reboot', '$(reboot)', 'a b', "a'b") { Invoke-Test 'logs' @($bad) | Should -Be 64 }
            $Pc.Guest | Should -BeNullOrEmpty
        }
        It 'stops for good, says so, and starts again' {
            Invoke-Test 'stop' | Should -Be 0
            $Pc.Tasks[$LinuxTask] | Should -Be 'Disabled'
            Get-CallIndex 'disable Harness' | Should -BeLessThan (Get-CallIndex 'guest systemctl poweroff')
            foreach ($command in 'status', 'doctor', 'upgrade', 'logs', 'backup', 'shell') {
                $script:Said = ''
                Invoke-Test $command | Should -Be 1; $Said | Should -Match 'harness start'
            }
            Invoke-Test 'start' | Should -Be 0; $Pc.Tasks[$LinuxTask] | Should -Be 'Running'; $Said | Should -Match 'Harness is running'
            $Pc.Refuse = 'answer'
            Invoke-Test 'start' | Should -Be 1; $Said | Should -Match 'harness doctor'
        }
        It 'turns off a Linux that does not answer, and nobody else''s' {
            Mock Get-Date { $script:Clock = $Clock.AddMinutes(5); $Clock }; $script:Clock = [datetime]'2026-01-01'
            Remove-Item (Join-Path $Linux 'address')
            Invoke-Test 'stop' | Should -Be 0
            $Pc.Guest | Should -Not -Contain 'systemctl poweroff'; $Pc.Tasks[$LinuxTask] | Should -Be 'Disabled'
            $Pc.Calls -like 'end *' | Should -Be 'end wsl of PC\HarnessLinux force=True'
        }
        It 'finds what is wrong on the side of Windows, and repairs it with --fix' {
            Invoke-Test 'doctor' | Should -Be 0
            $Pc.Forward['443'] = '172.20.0.9/443'; $Pc.Rules = @(); $Pc.Tasks[$NameTask] = 'Ready'; $Pc.Public = $true
            Invoke-Test 'doctor' | Should -Be 1
            foreach ($text in 'port 443 ', 'firewall', 'cannot find the name', 'public') { $Said | Should -Match $text }
            $Pc.Public = $false
            Invoke-Test 'doctor' @('--fix') | Should -Be 0
            Invoke-Test 'doctor' | Should -Be 0
        }

        It 'copies a new backup out and keeps the newest seven' {
            New-Item -ItemType Directory $Backups | Out-Null
            1..7 | ForEach-Object { Set-Content (Join-Path $Backups "2025010$($_)T000000Z-manual.tar") 'old' }
            Invoke-Test 'backup' | Should -Be 0
            $names = @(Get-ChildItem $Backups | ForEach-Object Name | Sort-Object)
            $names.Count | Should -Be 7; $names[0] | Should -Be '20250102T000000Z-manual.tar'; $names[-1] | Should -Be '20260101T000000Z-manual.tar'
            $Pc.Guest[-1] | Should -Be 'rm -f backup.tar'
        }
        It 'does not write where Linux says' {
            $Pc.BackupNames = @('..\..\evil', '20260101T000000Z-a/../../b', '20260101T000000Z-x.partial')
            Invoke-Test 'backup' | Should -Be 1
            $Pc.Calls | Should -Not -Contain 'copy harness:backup.tar'
        }
        It 'leaves no half backup that looks like a whole one' {
            $Pc.Refuse = 'copy'
            Invoke-Test 'backup' | Should -Be 1
            Get-ChildItem $Backups -Filter '*.tar' | Should -BeNullOrEmpty
        }
        It 'restores a file from this computer, or a backup named in Linux, and trusts the certificate that comes with it' {
            Invoke-Test 'backup' | Out-Null
            $Pc.Certificate = $Second
            Invoke-Test 'restore' @('--as-is', '20260101T000000Z-manual.tar') | Should -Be 0
            $Pc.Calls | Should -Contain "copy $(Join-Path $Backups '20260101T000000Z-manual.tar')"
            $Pc.Guest | Should -Contain 'harness restore --as-is /var/lib/harness/incoming/*'
            $Pc.Guest | Should -Contain 'rm -rf /var/lib/harness/incoming restore.tar'
            $Pc.Trusted | Should -Be $Second.Thumbprint
            Invoke-Test 'restore' @('/var/lib/harness/backups/20260101T000000Z-before-aaaaaaaaaaaa') | Should -Be 0
            $Pc.Guest | Should -Contain 'harness restore /var/lib/harness/backups/20260101T000000Z-before-aaaaaaaaaaaa'
            Invoke-Test 'restore' @('/var/lib/harness/backups/$(reboot)') | Should -Be 1
            Invoke-Test 'restore' | Should -Be 1
        }
    }

    Context 'uninstall' {
        BeforeEach { Invoke-Test 'install' | Out-Null; $Pc.Calls = @(); $Pc.Guest = @(); $script:Said = '' }

        It 'copies a backup made with the server stopped, then asks, then removes everything but the backups' {
            $Pc.Typed = 'delete'
            Invoke-Test 'uninstall' | Should -Be 0
            $order = 'guest *api/health/ready*', 'guest k3s kubectl -n harness scale deploy/harness-server --replicas=0*', 'guest harness backup', 'copy harness:backup.tar', 'guest systemctl poweroff',
                'task Harness remove-linux as *', 'unregister Harness', 'remove profile', 'rights remove=True *', 'remove account', 'path remove=True' | ForEach-Object { Get-CallIndex $_ }
            $order | Should -Be ($order | Sort-Object)
            $Pc.Tasks.Count | Should -Be 0; $Pc.Forward.Count | Should -Be 0; $Pc.Rules | Should -BeNullOrEmpty; $Pc.Trusted | Should -BeNullOrEmpty; $Pc.Account | Should -BeNullOrEmpty
            Get-ChildItem $Root | ForEach-Object Name | Should -Be 'backups'
            Test-Path (Get-StartMenuEntry) | Should -BeFalse
        }
        It 'removes nothing without the word, not even with -Yes, and starts the server again' {
            foreach ($typed in 'yes', '', 'Delete') {
                $Pc.Typed = $typed
                Invoke-Test 'uninstall' | Should -Be 1
            }
            $Pc.Account | Should -Not -BeNullOrEmpty; Test-Path (Join-Path $Linux 'disk/ext4.vhdx') | Should -BeTrue
            $Pc.Guest[-1] | Should -BeLike '*--replicas=1'
        }
        It 'says what is lost when the backup fails, and still asks' {
            $Pc.Refuse = 'backup'; $Pc.Typed = 'no'
            Invoke-Test 'uninstall' | Should -Be 1
            $Said | Should -Match 'No backup was saved'; $Pc.Account | Should -Not -BeNullOrEmpty
        }
        It 'has Windows delete the profile folder at its next start when that is still in use' {
            $Pc.Refuse = 'profile'; $Pc.Typed = 'delete'
            Invoke-Test 'uninstall' | Should -Be 0
            @($Pc.Tasks.Keys) | Should -Be $CleanTask; $Pc.Calls | Should -Contain 'sign-in task for startup, S-1-5-18 ServiceAccount '
            $Said | Should -Match 'at its next restart'; $Pc.Account | Should -BeNullOrEmpty
        }
        It 'turns a stopped Harness off again when nothing is removed' {
            Invoke-Test 'stop' | Should -Be 0
            $Pc.Typed = 'no'
            Invoke-Test 'uninstall' | Should -Be 1
            $Pc.Tasks[$LinuxTask] | Should -Be 'Disabled'
        }
        It 'leaves alone what others set up: a forwarding that goes elsewhere, a certificate that was there' {
            $Pc.Typed = 'delete'; $Pc.Forward['80'] = '10.0.0.9/80'; $Pc.Trusted += $Second.Thumbprint
            Invoke-Test 'uninstall' | Should -Be 0
            $Pc.Forward.Keys | Should -Be '80'; $Pc.Trusted | Should -Be $Second.Thumbprint
        }
        It 'takes the forwarding back when Linux does not start any more' {
            Mock Get-Date { $script:Clock = $Clock.AddMinutes(5); $Clock }; $script:Clock = [datetime]'2026-01-01'
            $Pc.Tasks[$LinuxTask] = 'Ready'; Remove-Item (Join-Path $Linux 'address'); $Pc.Refuse = 'linux'; $Pc.Typed = 'delete'
            Invoke-Test 'uninstall' | Should -Be 0
            $Said | Should -Match 'No backup was saved'; $Pc.Forward.Count | Should -Be 0; $Pc.Account | Should -BeNullOrEmpty
        }
        It 'cleans up an install that got no further than the restart' {
            Reset-Computer; $Pc.Typed = 'delete'; $Pc.Certificate = $First; $Pc.Feature = 'Disabled'
            Invoke-Test 'install' | Should -Be 0
            Invoke-Test 'uninstall' | Should -Be 0
            $Pc.Tasks.Count | Should -Be 0; Test-Path $Root | Should -BeFalse
        }
    }
}

Describe 'the file to double-click' {
    It 'has the line ends Windows needs' {
        $text = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Install-Harness.bat'))
        $text | Should -Not -Match '(?<!\r)\n'
    }
}
