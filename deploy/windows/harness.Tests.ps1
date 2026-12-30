# Tests of harness.ps1, run by scripts/test-harness-windows in Microsoft's PowerShell container. Hyper-V and Windows are
# replaced by the functions below, which take the parameters Microsoft documents for the real commands: a misspelt one fails.

BeforeAll {
    $env:HARNESS_ROOT = Join-Path $TestDrive 'Harness'
    . (Join-Path $PSScriptRoot 'harness.ps1')

    # The computer: what the replaced commands act on, and the calls that changed something, in order.
    function Reset-Computer {
        if (Test-Path $Root) { Remove-Item $Root -Recurse -Force }
        $script:Address = ''; $script:ServerStopped = $false; $script:Unattended = $true
        $script:Pc = @{ Vm = $null; Switches = @(); Calls = @(); Guest = @(); Refuse = ''; BackupNames = @('20260101T000000Z-manual'); FirstStartDone = $true; OtherVmOnSwitch = $false
            Typed = ''; Routed = @(3); Adapters = @((Get-Adapter 'Ethernet' 3 14)) }
    }
    function Add-Call([string]$Text) { $Pc.Calls += $Text }
    function Get-CallIndex([string]$Like) {
        for ($i = 0; $i -lt $Pc.Calls.Count; $i++) { if ($Pc.Calls[$i] -like $Like) { return $i } }
        throw "no call like $Like in: $($Pc.Calls -join ' | ')"
    }

    function Get-VM { [CmdletBinding()] param([string[]]$Name) if ($Pc.Vm) { [pscustomobject]$Pc.Vm } }
    function New-VM {
        param([string]$Name, [int16]$Generation, [long]$MemoryStartupBytes, [string]$VHDPath, [string]$SwitchName)
        Add-Call "New-VM gen$Generation $SwitchName"
        $Pc.Vm = @{ Name = $Name; State = 'Off'; MemoryStartup = $MemoryStartupBytes; ProcessorCount = 1; Notes = ''; Disk = $VHDPath; Switch = $SwitchName; Dvd = $null; Mac = '' }
    }
    function Set-VM {
        param([string[]]$Name, [switch]$StaticMemory, [long]$MemoryStartupBytes, [long]$ProcessorCount, [string]$Notes, [string]$AutomaticStartAction,
            [int]$AutomaticStartDelay, [string]$AutomaticStopAction, [bool]$AutomaticCheckpointsEnabled)
        Add-Call "Set-VM static=$StaticMemory start=$AutomaticStartAction stop=$AutomaticStopAction checkpoints=$AutomaticCheckpointsEnabled"
        $Pc.Vm.MemoryStartup = $MemoryStartupBytes; $Pc.Vm.ProcessorCount = $ProcessorCount; $Pc.Vm.Notes = $Notes
    }
    function Set-VMFirmware { param([string[]]$VMName, [string]$EnableSecureBoot, [string]$SecureBootTemplate) Add-Call "firmware $EnableSecureBoot $SecureBootTemplate" }
    function Set-VMNetworkAdapter { param([string]$VMName, [string]$StaticMacAddress) $Pc.Vm.Mac = $StaticMacAddress }
    function Get-VMHardDiskDrive { param([string[]]$VMName) [pscustomobject]@{ Path = $Pc.Vm.Disk } }
    function Get-VMDvdDrive { param([string[]]$VMName) if ($null -ne $Pc.Vm.Dvd) { [pscustomobject]@{ Path = $Pc.Vm.Dvd } } }
    function Add-VMDvdDrive { param([string[]]$VMName, [string]$Path) $Pc.Vm.Dvd = $Path }
    function Set-VMDvdDrive {
        param([string]$VMName, [string]$Path, [Parameter(ValueFromPipeline)]$VMDvdDrive)
        process { Add-Call "disc '$Path'"; $Pc.Vm.Dvd = $Path }
    }
    function Get-VMNetworkAdapter {
        param([string[]]$VMName)
        if ($Pc.Vm) { [pscustomobject]@{ SwitchName = $Pc.Vm.Switch; IPAddresses = @('fe80::1', '169.254.1.1', '192.168.1.50') } }
        if ($VMName -contains '*' -and $Pc.OtherVmOnSwitch) { [pscustomobject]@{ SwitchName = 'Harness'; IPAddresses = @() } }
    }
    function Start-VM { param([string[]]$Name) Add-Call 'Start-VM'; if ($Pc.Refuse -eq 'start') { throw 'Not enough memory.' }; $Pc.Vm.State = 'Running' }
    function Resume-VM { param([string[]]$Name) Add-Call 'Resume-VM'; $Pc.Vm.State = 'Running' }
    function Stop-VM { param([string[]]$Name, [switch]$Force, [switch]$TurnOff) Add-Call "Stop-VM off=$TurnOff"; $Pc.Vm.State = 'Off' }
    function Remove-VM { param([string[]]$Name, [switch]$Force) Add-Call 'Remove-VM'; $Pc.Vm = $null }
    function Get-VMSwitch { [CmdletBinding()] param([string]$Name, [string[]]$SwitchType) $Pc.Switches | Where-Object { -not $Name -or $_.Name -eq $Name } }
    function New-VMSwitch {
        param([string]$Name, [string[]]$NetAdapterName, [bool]$AllowManagementOS, [string]$Notes)
        Add-Call "New-VMSwitch $NetAdapterName shared=$AllowManagementOS"
        $Pc.Switches += [pscustomobject]@{ Name = $Name; NetAdapterInterfaceDescription = "NIC $NetAdapterName"; Notes = $Notes }
    }
    function Remove-VMSwitch { param([string[]]$Name, [switch]$Force) Add-Call 'Remove-VMSwitch'; $Pc.Switches = @() }
    function Convert-VHD { param([string]$Path, [string]$DestinationPath, [string]$VHDType) Add-Call "Convert-VHD $VHDType"; Set-Content $DestinationPath 'disk' }
    function Resize-VHD { param([string[]]$Path, [uint64]$SizeBytes) Add-Call "Resize-VHD $($SizeBytes / 1GB)" }
    function Get-NetAdapter { [CmdletBinding()] param([switch]$Physical) $Pc.Adapters }
    function Get-NetRoute { [CmdletBinding()] param([uint32[]]$InterfaceIndex, [string[]]$DestinationPrefix) if ($InterfaceIndex[0] -in $Pc.Routed) { [pscustomobject]@{ NextHop = '192.168.1.1' } } }
    function Enable-WindowsOptionalFeature { param([switch]$Online, [string[]]$FeatureName, [switch]$All, [switch]$NoRestart) Add-Call "enable $FeatureName restart=$(-not $NoRestart)" }
    function Restart-Computer { Add-Call 'restart Windows' }

    # A whole Windows 11 Pro computer on a cable, for the flows.
    function Get-GoodComputer([hashtable]$But = @{}) {
        $fact = @{ Edition = 'Professional'; Build = 26200; Architecture = 'AMD64'; MemoryGB = 31.8; Processors = 12; HypervisorRunning = $true
            VirtualizationOn = $false; NestedPages = $false; HyperV = 'Enabled'; SshClient = $true; Drive = 'C:\'; DriveFormat = 'NTFS'; FreeGB = 300 }
        foreach ($key in $But.Keys) { $fact[$key] = $But[$key] }
        [pscustomobject]$fact
    }
    function Get-Adapter([string]$Name, [int]$Index, [int]$Medium) { [pscustomobject]@{ Name = $Name; Status = 'Up'; ifIndex = $Index; InterfaceDescription = "NIC $Name"; NdisPhysicalMedium = $Medium } }
    function Get-Option([hashtable]$But = @{}) {
        $option = @{ Name = ''; Admin = ''; MemoryGB = 0; DiskGB = 100; DiskFolder = ''; NetworkAdapter = ''; Given = @($But.Keys) }
        foreach ($key in $But.Keys) { $option[$key] = $But[$key] }
        $option
    }
}

Describe 'the checks before anything changes' {
    BeforeEach { Reset-Computer }

    It 'accepts Windows 11 Pro with Hyper-V running' { Get-ComputerProblem (Get-GoodComputer) | Should -BeNullOrEmpty }

    It 'accepts a computer where Hyper-V is still to be turned on' {
        Get-ComputerProblem (Get-GoodComputer @{ HypervisorRunning = $false; VirtualizationOn = $true; NestedPages = $true; HyperV = 'Disabled' }) | Should -BeNullOrEmpty
    }

    It 'says what to do about <Case>' -ForEach @(
        @{ Case = 'Windows Home'; But = @{ Edition = 'Core' }; Says = '*Upgrade to Windows 11 Pro*' }
        @{ Case = 'Windows Home in one language'; But = @{ Edition = 'CoreSingleLanguage' }; Says = '*Upgrade to Windows 11 Pro*' }
        @{ Case = 'Windows Server'; But = @{ Edition = 'ServerStandard' }; Says = '*Windows Server*' }
        @{ Case = 'Windows 10'; But = @{ Build = 19045 }; Says = '*needs Windows 11*' }
        @{ Case = 'Windows on Arm'; But = @{ Architecture = 'ARM64' }; Says = '*Arm is not supported*' }
        @{ Case = 'virtualization turned off'; But = @{ HypervisorRunning = $false }; Says = '*BIOS or UEFI*' }
        @{ Case = 'an old processor'; But = @{ HypervisorRunning = $false; VirtualizationOn = $true }; Says = '*too old*' }
        @{ Case = 'Hyper-V installed but not running'; But = @{ HypervisorRunning = $false; VirtualizationOn = $true; NestedPages = $true }; Says = '*Restart Windows*' }
        @{ Case = 'a restart still to come'; But = @{ HyperV = 'EnablePending' }; Says = '*Restart Windows*' }
        @{ Case = 'too little memory'; But = @{ MemoryGB = 7.8 }; Says = '*16 GB*' }
        @{ Case = 'a full drive'; But = @{ FreeGB = 20 }; Says = '*-DiskFolder*' }
        @{ Case = 'a drive that is not NTFS'; But = @{ DriveFormat = 'exFAT' }; Says = '*NTFS*' }
        @{ Case = 'no SSH client'; But = @{ SshClient = $false }; Says = '*Optional features*' }
    ) { @(Get-ComputerProblem (Get-GoodComputer $But)) | Should -BeLike $Says }

    It 'reports every problem at once' { @(Get-ComputerProblem (Get-GoodComputer @{ Edition = 'Core'; MemoryGB = 4; FreeGB = 1 })).Count | Should -Be 3 }

    It 'refuses a drive or a folder that holds something else, because it closes the folder' {
        $mine = Join-Path $TestDrive 'mine'; New-Item -ItemType Directory $mine -Force | Out-Null; Set-Content (Join-Path $mine 'letter.txt') 'x'
        { Get-DiskFolder $mine } | Should -Throw '*new or empty folder*'
        { Get-DiskFolder '/' } | Should -Throw '*new or empty folder*'
        $left = Join-Path $TestDrive 'left'; New-Item -ItemType Directory $left -Force | Out-Null; Set-Content (Join-Path $left 'ubuntu.img') 'x'
        Get-DiskFolder $left | Should -Be $left
        Get-DiskFolder (Join-Path $TestDrive 'absent') | Should -Be (Join-Path $TestDrive 'absent')
    }
}

Describe 'the network adapter' {
    BeforeEach { Reset-Computer; $Pc.Routed = @(2, 3); $Pc.Adapters = @((Get-Adapter 'Wi-Fi' 2 9), (Get-Adapter 'Ethernet' 3 14)) }

    It 'is the wired one that has a router' {
        $lan = Get-LanAdapter ''
        $lan.Name | Should -Be 'Ethernet'; $lan.Switch | Should -Be ''; $lan.Wireless | Should -BeFalse
    }
    It 'keeps the switch the adapter already has' {
        $Pc.Switches = @([pscustomobject]@{ Name = 'My switch'; NetAdapterInterfaceDescription = 'NIC Ethernet'; Notes = '' }); $Pc.Routed = @()
        (Get-LanAdapter '').Switch | Should -Be 'My switch'
    }
    It 'is not a wireless one unless it was asked for' {
        $Pc.Adapters = @((Get-Adapter 'Wi-Fi' 2 9))
        { Get-LanAdapter '' } | Should -Throw '*connect one*'
        (Get-LanAdapter 'Wi-Fi').Wireless | Should -BeTrue
    }
    It 'names the connected ones when the name is wrong' { { Get-LanAdapter 'Etherent' } | Should -Throw '*Wi-Fi, Ethernet*' }
    It 'says so when there is no network' { $Pc.Adapters = @(); { Get-LanAdapter '' } | Should -Throw '*network cable*' }
}

Describe 'the disk' {
    BeforeAll {
        # 512 MiB and 128 KiB with a plain, two compressed and a zero cluster, one of them past the first table; made by qemu-img 10.2.1.
        $script:Small = Join-Path $TestDrive 'small.qcow2'
        $packed = New-Object IO.MemoryStream (, [Convert]::FromBase64String('H4sIAAAAAAACA+3QzWoTURQA4DuT/oArV67vM/gEdSMUBHHlekxucSSdDDNTNK7ig7hw6RPo1gfqXpBCZ9DElEKSonTRfN9wz50L5x7uOa+en/4KIYzCTY+HEPPV+fffMitbi9sd9KteHt6Ofr7ury5CmJRNN49vym63Ktl41jQXdbfrjTx96FJTFdM4KboinpXTtDF/NJ6d101q23JWxW5ep21dDfWrSZrEF09jqrqmTO2m54dp8XEem3Q2nl1UXbv1+aHv87yo2x2HnGdN8T7e6DkAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADcWW4EAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAey9b+/J+AQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAsJcWQzj4sx+bBwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAwL5aDOHw7/lkCEe30jKTAgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAeNieAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQO/yx6fQW8RvV1+efH0U/s27VbnvV5//Q7kAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADAPTkZwlF4aRIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAD77Rp0yPq2AAAIAA=='))
        $unpack = New-Object IO.Compression.GZipStream $packed, ([IO.Compression.CompressionMode]::Decompress)
        $file = [IO.File]::Create($Small); $unpack.CopyTo($file); $file.Dispose()
    }

    It 'is read from qcow2 exactly as qemu-img reads it' {
        $raw = Join-Path $TestDrive 'small.raw'
        Expand-Qcow $Small $raw
        (Get-FileHash $raw -Algorithm SHA256).Hash | Should -Be '035daf1200e285b1f5fe99180825789a63dab104347f149f1a46908791f9bd08'
    }
    It 'is refused with <Case>' -ForEach @(
        @{ Case = 'a backing file'; At = 15 }, @{ Case = 'encryption'; At = 35 }, @{ Case = 'an unknown feature'; At = 79 }, @{ Case = 'an older version'; At = 7 }
    ) {
        $bytes = [IO.File]::ReadAllBytes($Small); $bytes[$At] = $bytes[$At] -bxor 1
        $odd = Join-Path $TestDrive 'odd.qcow2'; [IO.File]::WriteAllBytes($odd, $bytes)
        { Expand-Qcow $odd (Join-Path $TestDrive 'odd.raw') } | Should -Throw '*does not know*'
    }
    It 'is refused when it ends too early' {
        $short = Join-Path $TestDrive 'short.qcow2'; [IO.File]::WriteAllBytes($short, [IO.File]::ReadAllBytes($Small)[0..70000])
        { Expand-Qcow $short (Join-Path $TestDrive 'short.raw') } | Should -Throw '*too early*'
    }
    It 'gets a footer that describes a fixed VHD' {
        $vhd = Join-Path $TestDrive 'a.vhd'; [IO.File]::WriteAllBytes($vhd, (New-Object byte[] 4194304))
        Add-VhdFooter $vhd
        $footer = [IO.File]::ReadAllBytes($vhd)[4194304..4194815]
        $footer.Count | Should -Be 512
        [Text.Encoding]::ASCII.GetString($footer, 0, 8) | Should -Be 'conectix'
        $footer[63] | Should -Be 2
        $footer[52..55] | Should -Be 0, 64, 0, 0
        $said = ([long]$footer[64] -shl 24) + ([long]$footer[65] -shl 16) + ([long]$footer[66] -shl 8) + $footer[67]
        $sum = 0; for ($i = 0; $i -lt 512; $i++) { if ($i -lt 64 -or $i -gt 67) { $sum += $footer[$i] } }
        $said | Should -Be ([uint32]::MaxValue - $sum)
    }
    It 'is not made from a damaged download, which is deleted' {
        $image = Join-Path $TestDrive 'ubuntu.img'
        Mock Invoke-Program { Set-Content $image 'damaged'; [pscustomobject]@{ ExitCode = 0; Output = ''; Errors = '' } }
        { Save-Image $image } | Should -Throw '*damaged*'
        Test-Path $image | Should -BeFalse
    }
    It 'keeps what was downloaded when the connection breaks' {
        $image = Join-Path $TestDrive 'ubuntu.img'
        Mock Invoke-Program { Set-Content $image 'half'; [pscustomobject]@{ ExitCode = 56; Output = ''; Errors = '' } }
        { Save-Image $image } | Should -Throw '*goes on where it stopped*'
        Test-Path $image | Should -BeTrue
        Should -Invoke Invoke-Program -ParameterFilter { $With -contains '--continue-at' }
    }
}

Describe 'the setup disc' {
    It 'holds each file where its directory says, under the name cloud-init looks for' {
        $iso = Join-Path $TestDrive 'a.iso'
        $long = 'x' * 5000
        Write-Disc $iso @{ 'user-data' = $long; 'meta-data' = 'instance-id: a' }
        $disc = [IO.File]::ReadAllBytes($iso)
        [Text.Encoding]::ASCII.GetString($disc, 32769, 5) | Should -Be 'CD001'
        [Text.Encoding]::ASCII.GetString($disc, 32808, 32).Trim() | Should -Be 'CIDATA'
        $files = @{}
        for ($at = 40960; $disc[$at]; $at += $disc[$at]) {
            $name = [Text.Encoding]::ASCII.GetString($disc, $at + 33, $disc[$at + 32])
            $files[$name] = [Text.Encoding]::ASCII.GetString($disc, [BitConverter]::ToInt32($disc, $at + 2) * 2048, [BitConverter]::ToInt32($disc, $at + 10))
        }
        $files['USER-DATA;1'] | Should -Be $long
        $files['META-DATA;1'] | Should -Be 'instance-id: a'
    }
    It 'lets in only the key made here, with no password' {
        $text = Get-UserData 'box.local' 'bob' 'Europe/Paris' "ssh-ed25519 MINE harness`n" "-----BEGIN-----`r`nSECRET`r`n-----END-----`r`n" 'ssh-ed25519 HOST harness'
        $text | Should -Match '^#cloud-config\n'
        $text | Should -Not -Match '\r'
        $text | Should -Not -Match '\{[a-z]+\}'
        $text | Should -Match 'hostname: box\n'
        $text | Should -Match 'timezone: Europe/Paris\n'
        $text | Should -Match '--hostname box\.local --admin bob\n'
        $text | Should -Match '      - ssh-ed25519 MINE harness\n'
        $text | Should -Match 'ssh_pwauth: false'
        $text | Should -Match 'lock_passwd: true'
        $text | Should -Match '    -----BEGIN-----\n    SECRET\n    -----END-----\n'
    }
}

Describe 'the search path' {
    It 'gains the folder once and keeps the rest as it is' {
        $before = '%SystemRoot%\system32;C:\Tools\'
        $after = Edit-PathList $before 'C:\Program Files\Harness\bin'
        $after | Should -Be '%SystemRoot%\system32;C:\Tools\;C:\Program Files\Harness\bin'
        Edit-PathList $after 'C:\Program Files\Harness\bin' | Should -Be $after
        Edit-PathList $after 'C:\Program Files\Harness\bin' -Remove | Should -Be $before
    }
}

Describe 'running programs' {
    It 'passes spaces and empty arguments on, and returns the exit status' {
        (Invoke-Program '/usr/bin/printf' '[%s]', 'a b', '', 'c').Output | Should -Be '[a b][][c]'
        (Invoke-Program '/bin/sh' '-c', 'echo no >&2; exit 3').ExitCode | Should -Be 3
        (Invoke-Program '/bin/sh' '-c', 'echo no >&2; exit 3').Errors | Should -Be 'no'
    }
    It 'refuses a double quote, which Windows PowerShell would lose' { { Invoke-Program '/bin/true' 'a"b' } | Should -Throw '*double quote*' }
}

Describe 'the commands' {
    BeforeEach {
        Reset-Computer
        Mock Test-Elevated { $true }
        Mock Get-ComputerFact { Get-GoodComputer }
        Mock Test-NameTaken { $false }
        Mock Edit-MachinePath { Add-Call "path remove=$Remove" }
        Mock Get-GuestTimeZone { 'Europe/Paris' }
        Mock Get-MacAddress { '00155D010203' }
        Mock Save-Image { Set-Content $Path 'image' }
        Mock Expand-Qcow { Set-Content $Destination 'disk' }
        Mock Get-FileHash { [pscustomobject]@{ Hash = $DiskSha256 } }
        Mock Start-Sleep { }
        Mock Block-Sleep { }
        Mock Protect-Folder { New-Item -ItemType Directory $Path -Force | Out-Null }
        Mock Read-Host { $Pc.Typed }
        Mock Write-Host { $script:Said += "$Object`n" }
        $script:Said = ''
        Mock Copy-Guest {
            Add-Call "copy $From"
            if ($Pc.Refuse -eq 'copy') { return $false }
            if ($From -eq 'harness:backup.tar') { Set-Content $To 'backup' }
            $true
        }
        Mock Invoke-Program { foreach ($file in $With[-1], "$($With[-1]).pub") { Set-Content $file "KEY OF $(Split-Path -Leaf $file)" }; [pscustomobject]@{ ExitCode = 0; Output = ''; Errors = '' } } -ParameterFilter { $File -eq $SshKeygen }
        Mock Invoke-Guest {
            $Pc.Guest += $Line; Add-Call "guest $Line"
            $failed = switch -Wildcard ($Line) {
                "test -e $FirstStartDone" { -not $Pc.FirstStartDone }
                '*installer install*' { $Pc.Refuse -eq 'install' }
                'sudo harness backup' { $Pc.Refuse -eq 'backup' }
                '*until curl *' { $Pc.Refuse -eq 'answer' }
                default { $false }
            }
            [pscustomobject]@{ ExitCode = [int][bool]$failed; Output = if ($Line -like 'sudo ls*') { ($Pc.BackupNames -join "`n") + "`n" } else { '' }; Errors = '' }
        }
        function Invoke-Test([string]$Name, [string[]]$With = @(), [hashtable]$Option = @{}) { Invoke-Main $Name $With (Get-Option $Option) }
    }

    Context 'install' {
        It 'makes a machine that starts and stops with Windows, and runs the Linux installer in it' {
            Invoke-Test 'install' | Should -Be 0
            $Pc.Calls | Should -Contain 'New-VM gen2 Harness'
            $Pc.Calls | Should -Contain 'Set-VM static=True start=Start stop=ShutDown checkpoints=False'
            $Pc.Calls | Should -Contain 'firmware On MicrosoftUEFICertificateAuthority'
            $Pc.Calls | Should -Contain 'New-VMSwitch Ethernet shared=True'
            $Pc.Vm.MemoryStartup | Should -Be 15GB
            $Pc.Vm.ProcessorCount | Should -Be 8
            $Pc.Vm.Mac | Should -Be '00155D010203'
            $Pc.Guest[-1] | Should -Match 'install --yes --address 192\.168\.1\.50 .* --hostname harness\.local --admin admin'
            $Said | Should -Match 'reserve the address 192\.168\.1\.50 for the device 00-15-5D-01-02-03'
        }
        It 'takes the setup disc away after the first start, with the private key on it' {
            Invoke-Test 'install' | Should -Be 0
            Get-CallIndex "disc ''" | Should -BeGreaterThan (Get-CallIndex 'Start-VM')
            Get-ChildItem $Vm | ForEach-Object Name | Sort-Object | Should -Be 'disk_folder', 'harness.vhdx', 'known_hosts', 'ssh_config', 'ssh_key', 'ssh_key.pub'
        }
        It 'goes on where it was interrupted during the first start, without making anything twice' {
            $Pc.FirstStartDone = $false
            Mock Get-Date { $script:Clock = $Clock.AddMinutes(10); $Clock }
            $script:Clock = [datetime]'2026-01-01'
            Invoke-Test 'install' @() @{ Admin = 'bob' } | Should -Be 1
            Test-Path $SetupDisc | Should -BeTrue
            $Pc.FirstStartDone = $true; $Pc.Calls = @()
            Invoke-Test 'install' | Should -Be 0
            $Pc.Calls | Should -Not -Contain 'New-VM gen2 Harness'
            $Pc.Calls | Should -Not -Contain 'Convert-VHD Dynamic'
            Test-Path $SetupDisc | Should -BeFalse
            $Pc.Guest[-1] | Should -Match "cat $Answers"
        }
        It 'finishes the settings of a machine that was only just made' {
            Invoke-Test 'install' | Should -Be 0
            $Pc.Vm.State = 'Off'; $Pc.Vm.Notes = ''; $Pc.Vm.ProcessorCount = 1; $Pc.Vm.Mac = ''
            Invoke-Test 'install' | Should -Be 0
            $Pc.Vm.ProcessorCount | Should -Be ([Math]::Min(8, [Environment]::ProcessorCount))
            $Pc.Vm.Mac | Should -Be '00155D010203'
        }
        It 'keeps the settings of an installed machine, but takes a new memory size while it is off' {
            Invoke-Test 'install' | Should -Be 0
            Invoke-Test 'install' @() @{ MemoryGB = 12 } | Should -Be 1
            $Said | Should -Match 'harness stop'
            $Pc.Vm.State = 'Off'; $Pc.Vm.ProcessorCount = 3
            Invoke-Test 'install' @() @{ MemoryGB = 12 } | Should -Be 0
            $Pc.Vm.MemoryStartup | Should -Be 12GB
            $Pc.Vm.ProcessorCount | Should -Be 3
        }
        It 'says which choices come too late once the machine exists' {
            Invoke-Test 'install' | Should -Be 0
            $Said | Should -Not -Match 'no effect'
            Invoke-Test 'install' @() @{ DiskGB = 200; NetworkAdapter = 'Wi-Fi'; Name = 'study' } | Should -Be 0
            $Said | Should -Match 'warning: (-DiskGB, -NetworkAdapter|-NetworkAdapter, -DiskGB): no effect'
        }
        It 'says so and can run again when the Linux installer fails' {
            $Pc.Refuse = 'install'
            Invoke-Test 'install' | Should -Be 1
            $Said | Should -Match 'Run the same command again'
        }
        It 'changes nothing on a computer that does not fit' {
            Mock Get-ComputerFact { Get-GoodComputer @{ Edition = 'Core' } }
            Invoke-Test 'install' | Should -Be 1
            $Pc.Calls | Should -BeNullOrEmpty; Test-Path $Root | Should -BeFalse
        }
        It 'turns Hyper-V on, and restarts only when told to' {
            Mock Get-ComputerFact { Get-GoodComputer @{ HyperV = 'Disabled' } }
            Invoke-Test 'install' | Should -Be 0
            $Pc.Calls | Should -Be 'enable Microsoft-Hyper-V-All restart=False'
            $script:Unattended = $false; $Pc.Typed = 'yes'; $Pc.Calls = @()
            Invoke-Test 'install' | Should -Be 0
            $Pc.Calls | Should -Contain 'restart Windows'
        }
        It 'changes nothing when the answer is no' {
            $script:Unattended = $false; $Pc.Typed = 'no'
            Invoke-Test 'install' @() @{ Admin = 'bob' } | Should -Be 1
            $Pc.Calls | Should -BeNullOrEmpty
        }
        It 'does not take a name another device has' {
            Mock Test-NameTaken { $true }
            Invoke-Test 'install' | Should -Be 1
            $Said | Should -Match 'harness\.local'; $Pc.Calls | Should -BeNullOrEmpty
        }
        It 'refuses <Case>' -ForEach @(
            @{ Case = 'a name that is not one'; Option = @{ Name = 'My PC' } }, @{ Case = 'a name with a command in it'; Option = @{ Name = 'a;reboot' } }
            @{ Case = 'a username with a command in it'; Option = @{ Admin = 'bob;reboot' } }, @{ Case = 'too little memory'; Option = @{ MemoryGB = 4 } }
            @{ Case = 'memory Windows needs itself'; Option = @{ MemoryGB = 30 } }, @{ Case = 'too small a disk'; Option = @{ DiskGB = 10 } }
        ) { Invoke-Test 'install' @() $Option | Should -Be 1; $Pc.Calls | Should -BeNullOrEmpty }
        It 'leaves another virtual machine of that name alone' {
            $Pc.Typed = 'delete'
            foreach ($disk in 'D:\work\other.vhdx', 'D:\work\Harness.vhdx') { # the second is the name Hyper-V gives it by itself
                $Pc.Vm = @{ Name = 'Harness'; State = 'Off'; Disk = $disk; Notes = '' }
                foreach ($command in 'install', 'uninstall', 'stop') { $script:Said = ''; Invoke-Test $command | Should -Be 1; $Said | Should -Match 'did not make' }
            }
            $Pc.Calls | Should -BeNullOrEmpty
        }
        It 'does not take over a disk whose key is gone' {
            $old = Join-Path $TestDrive 'old'; New-Item -ItemType Directory $old | Out-Null; Set-Content (Join-Path $old 'harness.vhdx') 'disk'
            Invoke-Test 'install' @() @{ DiskFolder = $old } | Should -Be 1
            $Said | Should -Match 'not the key'; $Pc.Calls | Should -BeNullOrEmpty; Test-Path $Root | Should -BeFalse
        }
    }

    Context 'an installed Harness' {
        BeforeEach { Invoke-Test 'install' | Out-Null; $Pc.Calls = @(); $Pc.Guest = @(); $script:Said = '' }

        It 'needs administrator rights and says how to get them' {
            Mock Test-Elevated { $false }
            Invoke-Test 'status' | Should -Be 1
            $Said | Should -Match 'Terminal \(Admin\)'
        }
        It 'passes <Command> on' -ForEach @(
            @{ Command = 'logs'; With = @('web'); Line = 'sudo harness logs web' }, @{ Command = 'upgrade'; With = @('--to', 'aaaaaaaaaaaa'); Line = 'sudo harness upgrade --to aaaaaaaaaaaa' }
            @{ Command = 'recover'; With = @('b6402749-92dc'); Line = 'sudo harness recover b6402749-92dc' }, @{ Command = 'doctor'; With = @('--fix'); Line = 'sudo harness doctor --fix' }
        ) { Invoke-Test $Command $With | Should -Be 0; $Pc.Guest[-1].Trim() | Should -Be $Line }
        It 'passes nothing on that could be a second command' {
            foreach ($bad in 'web;reboot', '$(reboot)', 'a b', "a'b") { Invoke-Test 'logs' @($bad) | Should -Be 64 }
            $Pc.Guest | Should -BeNullOrEmpty
        }
        It 'does not start a stopped machine by asking for its status' {
            $Pc.Vm.State = 'Off'
            Invoke-Test 'status' | Should -Be 1; Invoke-Test 'doctor' | Should -Be 1
            $Pc.Calls | Should -BeNullOrEmpty
            Invoke-Test 'doctor' @('--fix') | Should -Be 0; $Pc.Vm.State | Should -Be 'Running'
        }
        It 'says at once that the machine is off, for a command that needs it' {
            $Pc.Vm.State = 'Off'
            foreach ($command in 'upgrade', 'logs', 'backup', 'shell') {
                $script:Said = ''
                Invoke-Test $command | Should -Be 1
                $Said | Should -Match 'not running \(it is off\)\. Start it with: harness start'
            }
            Should -Invoke Start-Sleep -Times 0 -Exactly
            $Pc.Calls | Should -BeNullOrEmpty
        }
        It 'waits after a start until Harness answers, and says so when it does not' {
            $Pc.Vm.State = 'Off'
            Invoke-Test 'start' | Should -Be 0; $Said | Should -Match 'Harness is running'; $Pc.Guest[-1] | Should -Match 'until curl .* /proc/uptime'
            $Pc.Refuse = 'answer'
            Invoke-Test 'start' | Should -Be 1; $Said | Should -Match 'harness doctor'
        }
        It 'resumes a machine that Hyper-V paused because its drive was full' {
            $Pc.Vm.State = 'Paused'
            Invoke-Test 'start' | Should -Be 0
            $Pc.Calls | Should -Contain 'Resume-VM'; $Pc.Calls | Should -Not -Contain 'Start-VM'
        }
        It 'shuts the machine down rather than turning it off' { Invoke-Test 'stop' | Should -Be 0; $Pc.Calls | Should -Be 'Stop-VM off=False' }

        It 'copies a new backup to this computer and keeps the newest seven' {
            New-Item -ItemType Directory $Backups | Out-Null
            1..7 | ForEach-Object { Set-Content (Join-Path $Backups "2025010${_}T000000Z-manual.tar") 'old' }
            Invoke-Test 'backup' | Should -Be 0
            $names = @(Get-ChildItem $Backups | ForEach-Object Name | Sort-Object)
            $names.Count | Should -Be 7; $names[0] | Should -Be '20250102T000000Z-manual.tar'; $names[-1] | Should -Be '20260101T000000Z-manual.tar'
            $Pc.Guest[-1] | Should -Be 'rm -f backup.tar'
        }
        It 'does not write where the virtual machine says' {
            $Pc.BackupNames = @('..\..\evil', '20260101T000000Z-a/../../b', '20260101T000000Z-x.partial')
            Invoke-Test 'backup' | Should -Be 1
            $Pc.Calls | Should -Not -Contain 'copy harness:backup.tar'
        }
        It 'leaves no half backup that looks like a whole one' {
            $Pc.Refuse = 'copy'
            Invoke-Test 'backup' | Should -Be 1
            Get-ChildItem $Backups -Filter '*.tar' | Should -BeNullOrEmpty
            $Pc.Guest[-1] | Should -Be 'rm -f backup.tar'
        }
        It 'restores a file from this computer, or a backup named in the virtual machine' {
            Invoke-Test 'backup' | Out-Null
            Invoke-Test 'restore' @('--as-is', '20260101T000000Z-manual.tar') | Should -Be 0
            $Pc.Calls | Should -Contain "copy $(Join-Path $Backups '20260101T000000Z-manual.tar')"
            $Pc.Calls | Should -Contain "guest sudo sh -c 'harness restore --as-is /var/lib/harness/incoming/*'"
            $Pc.Guest[-1] | Should -Be 'sudo rm -rf /var/lib/harness/incoming restore.tar'
            Invoke-Test 'restore' @('/var/lib/harness/backups/20260101T000000Z-before-aaaaaaaaaaaa') | Should -Be 0
            $Pc.Guest[-1] | Should -Be 'sudo harness restore /var/lib/harness/backups/20260101T000000Z-before-aaaaaaaaaaaa'
            Invoke-Test 'restore' @('/var/lib/harness/backups/$(reboot)') | Should -Be 1
            Invoke-Test 'restore' | Should -Be 1
        }
    }

    Context 'uninstall' {
        BeforeEach { Invoke-Test 'install' | Out-Null; $Pc.Calls = @(); $Pc.Guest = @(); $script:Said = '' }

        It 'copies a backup made with the server stopped, then asks, then removes' {
            $Pc.Typed = 'delete'
            Invoke-Test 'uninstall' | Should -Be 0
            $order = 'guest sudo k3s kubectl -n harness scale deploy/harness-server --replicas=0*', 'guest sudo harness backup', 'copy harness:backup.tar', 'Remove-VM', 'Remove-VMSwitch', 'path remove=True' | ForEach-Object { Get-CallIndex $_ }
            $order | Should -Be ($order | Sort-Object)
            Get-ChildItem $Root | ForEach-Object Name | Should -Be 'backups'
            Test-Path (Join-Path $Backups '20260101T000000Z-manual.tar') | Should -BeTrue
        }
        It 'removes nothing without the word, not even with -Yes, and starts the server again' {
            foreach ($typed in 'yes', '', 'Delete') {
                $Pc.Typed = $typed; $script:Unattended = $true
                Invoke-Test 'uninstall' | Should -Be 1
            }
            $Pc.Vm | Should -Not -BeNullOrEmpty; Test-Path (Join-Path $Vm 'harness.vhdx') | Should -BeTrue
            $Pc.Guest[-1] | Should -BeLike '*--replicas=1'
        }
        It 'says what is lost when the backup fails, and still asks' {
            $Pc.Refuse = 'backup'; $Pc.Typed = 'no'
            Invoke-Test 'uninstall' | Should -Be 1
            $Said | Should -Match 'No backup was saved'; $Pc.Vm | Should -Not -BeNullOrEmpty
        }
        It 'keeps a switch that another virtual machine uses, or that it did not make' {
            $Pc.Typed = 'delete'; $Pc.OtherVmOnSwitch = $true
            Invoke-Test 'uninstall' | Should -Be 0
            $Pc.Calls | Should -Not -Contain 'Remove-VMSwitch'
            Reset-Computer
            $Pc.Typed = 'delete'
            $Pc.Switches = @([pscustomobject]@{ Name = 'Harness'; NetAdapterInterfaceDescription = 'NIC Ethernet'; Notes = 'mine' })
            Invoke-Test 'install' | Out-Null; Invoke-Test 'uninstall' | Should -Be 0
            $Pc.Calls | Should -Not -Contain 'Remove-VMSwitch'
        }
        It 'also deletes a disk in a folder of its own, and nothing beside it' {
            $Pc.Typed = 'delete'; Invoke-Test 'uninstall' | Out-Null
            $big = Join-Path $TestDrive 'big'
            Invoke-Test 'install' @() @{ DiskFolder = $big } | Should -Be 0
            Set-Content (Join-Path $big 'mine.txt') 'x'
            Invoke-Test 'uninstall' | Should -Be 0
            Get-ChildItem $big | ForEach-Object Name | Should -Be 'mine.txt'
        }
        It 'finds the disk in a folder of its own when the virtual machine is gone, and asks' {
            $Pc.Typed = 'delete'; Invoke-Test 'uninstall' | Out-Null
            $far = Join-Path $TestDrive 'far'
            Invoke-Test 'install' @() @{ DiskFolder = $far } | Should -Be 0
            $Pc.Vm = $null; $Pc.Typed = 'no'
            Invoke-Test 'uninstall' | Should -Be 1
            Test-Path $SshConfig | Should -BeTrue; Test-Path (Join-Path $far 'harness.vhdx') | Should -BeTrue
            $Pc.Typed = 'delete'
            Invoke-Test 'uninstall' | Should -Be 0
            Test-Path $far | Should -BeFalse; Test-Path $Vm | Should -BeFalse
        }
    }
}
