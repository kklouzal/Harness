# Installing Harness on Windows

On a Windows 11 computer, one double click installs Harness. You need no other computer and no experience with Linux or servers. Afterwards you open Harness in a browser, on this computer and on every phone, tablet and computer in your home network.

> **How far this is tested.** The installer ran from the double click to the uninstall on Windows 11 Enterprise, in English, in a virtual machine: as an administrator and as an ordinary user, with the restart, the first sign-in, opening Harness from another device, a start with nobody signed in, stop and start, backup and restore, and a changed network address. It has not run on a real computer yet. Nobody has tried Windows Home or Pro, Windows in another language, Wi-Fi, a real phone, waking up from sleep, another drive, or an upgrade to a newer release. If something goes wrong, please [open an issue](https://github.com/kklouzal/Harness/issues) with what the window said.

## What you need

- **Windows 11**, Home or Pro, on a computer with an Intel or AMD processor. (Windows 10 22H2 is let through, but nobody has tried it. Windows on Arm does not work.)
- **A computer with 16 GB of memory** or more. Harness uses up to half of it.
- **60 GB of free space**.
- An **internet connection** for about 5 GB of downloads, and half an hour to an hour, most of it without you.

## Install

1. Open [Install-Harness.bat](https://github.com/kklouzal/Harness/blob/master/deploy/windows/Install-Harness.bat) and click the **Download raw file** button (an arrow pointing down, at the top right of the file). If the browser warns about the file, choose *Keep*.
2. Double-click the downloaded file. Windows asks up to two questions: whether to open a file from the internet (**Run**, or *More info* → *Run anyway*), and whether it may change your computer (**Yes**). If your account is not an administrator's, it also wants an administrator's password, and once more after the restart.
3. A window opens that checks your computer and says what it will do. If something is missing, it says what, and changes nothing. Answer its few questions; pressing Enter takes the suggestion.
4. Most computers have to **restart** once. Save your work, type `yes` when it asks, and sign in as usual afterwards: the window comes back and goes on by itself.
5. Wait until the window says **Harness is ready**, then let it open Harness. Choose a password there, and [connect a model](install.md#models).

If anything interrupts it (a lost connection, a closed window, a restart), double-click the file again. It goes on where it stopped, and running it again on a finished installation only checks and repairs.

From then on, open Harness from the Start menu or at **https://harness.local/**.

### Phones and other computers

Each one has to trust Harness's certificate once: open `http://harness.local/api/https/ca-certificate` on it and follow [these steps](install.md#trust). Then open `https://harness.local/`.

### Keep the computer awake

Harness sleeps when the computer does. To keep it available: *Settings → System → Power → Sleep → Never* while plugged in. Harness starts with Windows, before anyone signs in.

### Choices

If the usual choice does not suit you, right-click the Start button, choose **Terminal (Admin)** and start the installer from there with one of these at the end:

```powershell
& "$HOME\Downloads\Install-Harness.bat" -Name study
```

| Option | What it does |
|---|---|
| `-Name study` | opens Harness at `https://study.local/`. Needed when another device is already called `harness` |
| `-DiskFolder D:\Harness` | puts Harness's files on another drive, in a new or empty folder. Only the first time |
| `-MemoryGB 12` | the most memory it may use |
| `-Admin alex` | your username, without being asked |
| `-Yes` | asks nothing |

The name and the memory can be changed later in the same way.

## Everyday commands

You rarely need them. Open a **Terminal** and type:

| Command | What it does |
|---|---|
| `harness status` | what is running, and where to open it |
| `harness doctor` | checks everything; `--fix` repairs what is safe to repair |
| `harness upgrade` | moves to the newest release, with a backup first |
| `harness backup` | backs up everything Harness knows, and says where |
| `harness restore <file>` | puts a backup back. Without a file it lists the ones on this computer |
| `harness stop` | stops Harness and frees its memory. It stays off, also after a restart, until `harness start` |
| `harness recover <username>` | a new sign-in link, when a password is lost |
| `harness uninstall` | see [below](#uninstall) |

`harness help` lists the rest. Windows asks for an administrator's permission each time and shows the answer in a new window.

Messages from Harness's Linux say `sudo harness ...`; type them here without `sudo`. Any other command they suggest belongs in `harness shell`, a command line in that Linux.

## Backups

`harness backup` keeps the newest seven backups in `C:\Program Files\Harness\backups`, which only administrators can open. A backup holds the keys to every saved password and sign-in in Harness. Copy the newest one somewhere safe now and then, and only where you would keep passwords.

[Going back to a backup](install.md#going-back-to-a-backup) explains what restoring does. To move to a new computer: `harness uninstall` on the old one, copy the backup file, install on the new one, then `harness restore --as-is <file>`.

## Uninstall

`harness uninstall` stops Harness, saves a last backup and says where it is. Then it asks you to type `delete`; only after that does it remove everything it added to Windows. (One folder, `C:\Users\HarnessLinux`, goes when Windows restarts the next time.) Your backups stay, and so does the Windows Subsystem for Linux with any other Linux you have there.

## When something is wrong

- **Anything at all:** start with `harness doctor`.
- **"Virtualization is turned off":** the window says where to turn it on. The exact words differ by computer; searching the web for your computer's model and "enable virtualization" shows pictures.
- **The browser warns about the certificate on this computer:** double-click the installer again and let this computer trust it. Then close all windows of the browser and open it again.
- **Phones and other computers cannot open it, this computer can:** `harness doctor` says whether Windows treats your network as a public one. If it is your own: *Settings → Network & internet → your network → Private network*. Some security programs have a firewall of their own that has to allow it too.
- **A device cannot find `harness.local`:** some Android versions and some networks do not know such names. See [Trust](install.md#trust) for a name in your router.
- **"Port 80 is already used by ...":** another program on your computer serves web pages. Close or uninstall it.
- **Windows will not run the downloaded file at all** (*Smart App Control*): right-click it → *Properties* → tick *Unblock* → *OK*, then double-click it again.
- **A model on this same computer:** give Harness the computer's own network address, not `localhost`, which means Harness's Linux itself.
- **To update the `harness` command itself,** double-click the installer again. `harness upgrade` updates Harness, not this command.

## What is on your computer

Harness runs on Linux. Windows can run Linux beside itself (the *Windows Subsystem for Linux*, WSL), and the installer adds that part of Windows from Microsoft if it is missing. In it, Harness gets a Linux of its own, set up exactly as [on a Linux computer](install.md).

That Linux belongs to a Windows account called *HarnessLinux*, which exists only to run it. Nobody can sign in with it: its password is random and was never kept. So your own Linux systems, if you have any, and Harness do not get in each other's way.

Everything is in `C:\Program Files\Harness` (Linux's files in `linux`, or in the folder you chose) and in the profile folder of that account. The installer also adds: two background tasks, *Harness* and *Harness name*; a firewall rule that lets devices on private and work networks reach ports 80, 443 and 8443, and one for finding the name; the forwarding of these ports; a Start menu entry; the `harness` command for every terminal (its folder, in *Path*); and, if you agreed, Harness's certificate among those Windows trusts. That certificate was made on your computer. Whoever gets hold of Harness's keys could use it to pretend to be another web site to a device that trusts it, which is one more reason to keep backups safe.

Linux's files grow as you use Harness and do not shrink by themselves.
