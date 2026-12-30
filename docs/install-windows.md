# Installing Harness on Windows

On Windows 11 Pro or Enterprise, one script installs Harness and one command looks after it. Harness itself runs on Linux, so the script makes a small Ubuntu computer inside yours (a *virtual machine*, with Hyper-V, which is part of Windows) and installs Harness in it exactly as [on Linux](install.md). It has its own address on your network, so phones and other computers open it like any other device.

> **How far this is tested.** The Ubuntu side was run from start to finish on a Linux host (QEMU/KVM) with the same disk and the same setup: install, restart, checks, backup, restore and uninstall. The script's own decisions have automated tests in Microsoft's PowerShell container. **It has not yet been run on a real Windows computer**, so Hyper-V, the shared network adapter and the start with Windows are untested. If something goes wrong there, please [report it](https://github.com/kklouzal/Harness/issues).

## What you need

- **Windows 11 Pro, Enterprise or Education**, on an Intel or AMD computer that stays on. Windows Home has no Hyper-V, and Windows on Arm is not supported.
- **16 GB of memory** or more. Harness uses half of it: 8 GB at least, 16 GB at most.
- **60 GB of free space**. The virtual machine's disk grows as needed, to at most 100 GB.
- **A network cable** to your router. Over Wi-Fi the virtual machine may not get an address of its own; you can try it with `-NetworkAdapter "Wi-Fi"`, but that is not tested.

## Install

1. Right-click the Start button and choose **Terminal (Admin)**.
2. Paste these two lines:

   ```powershell
   irm https://raw.githubusercontent.com/kklouzal/Harness/master/deploy/windows/harness.ps1 -OutFile $HOME\harness.ps1
   powershell -ExecutionPolicy Bypass -File $HOME\harness.ps1 install
   ```

The script first checks your computer and changes nothing if something is missing; it tells you what to do instead. If Hyper-V is turned off, it offers to turn it on. Windows then has to restart, and you run the second line again.

It asks for a username for your Administrator account, shows what it will make, and starts when you agree. Your network drops for a few seconds once. The whole install takes about 20 to 45 minutes, most of it downloading, and needs no attention. If it is interrupted (a lost connection, a closed window, a restart), run the second line again: it goes on where it stopped.

At the end it prints the address to open, `https://harness.local/`, and a one-time sign-in link. Three things are left to do:

1. **Trust the certificate** on each device that opens Harness, this computer included: [how](install.md#trust).
2. **Reserve the address.** Your router gives the virtual machine its address and may change it one day. In your router's settings, find *DHCP reservation* (also *static lease* or *always use the same address*), and reserve the address the script printed for the device it named (`00-15-5D-...`). A later reinstall on the same computer keeps that device number.
3. **Connect a model** after you sign in: [how](install.md#models). For a model server on this same computer, use the computer's own network address, not `localhost`, which means the virtual machine itself.

### Keep the computer awake

Harness sleeps when the computer does. In *Settings → System → Power*, set *Sleep* to *Never* while plugged in. The virtual machine starts with Windows, before anyone signs in, and shuts down cleanly with it.

If Harness is not back after you shut the computer down and turn it on again (but is after a *Restart*), turn off *fast startup*: *Control Panel → Power Options → Choose what the power buttons do*.

### Choices

Add these to the `install` line if the usual choice does not suit you:

| Option | What it does |
|---|---|
| `-Name study` | opens Harness at `https://study.local/`. Needed when another device is already called `harness` |
| `-Admin alex` | the username of your Administrator account, without being asked |
| `-MemoryGB 12` | memory for the virtual machine. To change it later: `harness stop`, then `harness install -MemoryGB 12` |
| `-DiskGB 200` | how large its disk may grow |
| `-DiskFolder D:\Harness` | puts its disk on another drive, in a new or empty folder |
| `-NetworkAdapter "Ethernet 2"` | the network adapter to share, if there are several |
| `-Yes` | asks nothing |

The disk and the network adapter are chosen once, when the virtual machine is made. With another choice later, `harness install` says that it has no effect. To change them, use *Hyper-V Manager*, or uninstall and install again with a [backup](#backups).

## Everyday commands

After the install, open a new **Terminal (Admin)** and use `harness`:

| Command | What it does |
|---|---|
| `harness status` | what is running, and where to open it |
| `harness doctor` | checks everything; `--fix` repairs what is safe to repair |
| `harness upgrade` | moves to the newest release, with a backup first; `--to <release>` picks one |
| `harness backup` | backs up the database and its keys, and copies the backup to this computer |
| `harness restore <file>` | puts a backup back. Without a file it lists the ones on this computer |
| `harness logs [server\|web\|postgres\|companion]` | the last lines of a part's log |
| `harness start`, `harness stop` | starts the virtual machine and waits until Harness answers, or shuts it down. A stopped one starts again with Windows |
| `harness admin <name>`, `harness recover <account ID>` | sign-in links, [as on Linux](install.md#everyday-commands) |
| `harness shell` | a command line inside the virtual machine |
| `harness uninstall` | see [below](#uninstall) |

Messages from inside the virtual machine are written for Linux. Where one says `sudo harness doctor --fix`, type `harness doctor --fix` here. Any other command it suggests belongs in `harness shell`.

## Backups

`harness backup` keeps the newest seven backups in `C:\Program Files\Harness\backups`, which only Administrators can open. A backup holds the keys to every saved password and sign-in in Harness. Copy the newest one somewhere safe now and then, and only where you would keep passwords.

[Going back to a backup](install.md#going-back-to-a-backup) explains what restoring does. A file made by `uninstall` can be restored with `--as-is`, because nothing ran after it.

To move to a new computer: `harness uninstall` on the old one, copy the backup file, install on the new one, then `harness restore --as-is <file>`.

## Uninstall

`harness uninstall` stops Harness, saves a last backup on this computer, and tells you where it is. Then it asks you to type `delete`; only after that does it remove the virtual machine and its disk. With any other answer, nothing is removed and Harness starts again. Your backups stay, and Hyper-V stays turned on.

## When something is wrong

- **Anything at all:** start with `harness doctor`.
- **`harness.local` does not open, but the address does:** the device cannot look up `.local` names. See [Trust](install.md#trust).
- **The address has changed:** reserve it in your router, then run `harness install` once. It sets Harness to the new address and keeps everything else.
- **"The virtual machine did not start"**, with a message about memory: close some programs and run `harness start`.
- **The virtual machine gets no address:** check the cable. Some company networks and routers allow only one device per socket. You can watch its screen in *Hyper-V Manager* (double-click *Harness*); nobody can sign in there, on purpose.
- **Downloads fail with `lookup ghcr.io: Try again`:** your router's name server has a fault that [the Linux guide](install.md#when-something-is-wrong) describes. Run `harness shell` and apply its fix there.
- **The clock shows the wrong time zone:** Harness takes the time zone Windows has at install. To change it: `harness shell`, then `sudo timedatectl set-timezone Europe/Paris`, then `exit`, `harness stop` and `harness start`.
- **To update the `harness` command on Windows itself**, repeat the two lines under [Install](#install). `harness upgrade` updates Harness, not this command.

## What is on your computer

Everything is in `C:\Program Files\Harness`: the command, the virtual machine's disk (`vm`) and your backups (`backups`). Only Administrators can open the last two. The script also adds the virtual machine and a virtual switch, both called *Harness*, to Hyper-V.

The disk is made on your computer from [Ubuntu's own release image](https://cloud-images.ubuntu.com/releases/noble/); its checksum is fixed in the script, and so is that of the finished disk. The virtual machine accepts sign-ins only with an SSH key made on your computer, never with a password. The small disc that sets it up is taken out and deleted after its first start.
