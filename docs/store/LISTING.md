# Microsoft Store: what to fill in

Make the package with `installer/store/build.ps1` (Name, Publisher and Shown come from Partner Center, page **Product identity**).
Upload `dist/DubDeck-Store-<version>.msix`. The Store signs it. Raise the version for every upload.

## Before the upload

- [ ] Developer account open, name "DubDeck" reserved
- [ ] `privacy.html`: fill in the three [PLACES], put it on a public web address
- [ ] A support email or page that may be public
- [ ] The package installed and tried once on a PC (copy, right-click menu, report, notification, uninstall)

## Name and category

DubDeck. Category: Utilities & tools. Price: Free (or your choice).

## Short description

Copy files and folders fast, check that they arrived intact, and continue after a stop.

## Description

DubDeck copies large folders between disks, USB drives and a NAS, and looks like a tape deck while it does.

Choose what to copy and where it goes, then press Start. Pause, stop and continue whenever you like. If the PC restarts halfway, DubDeck picks up where it was.

- Copies several files at once, with a speed limit you can move while it runs
- Skips files that are already there and unchanged
- Can check every copy byte by byte
- Waits for a sleepy NAS or an unplugged drive, and tries again
- Lists every problem with its reason, and retries only the files that failed
- Mirror and Move, which ask first and show what would be deleted
- Runs jobs on a schedule
- Full report in Excel format, with charts
- A small side monitor that stays in view
- Copy with DubDeck in the right-click menu

No account, no advertising, no tracking.

## Search words

copy files, file copy, backup, NAS, mirror, sync folders, verify

## Notes for certification

> DubDeck is a classic Win32 desktop program (WPF, .NET 10) packaged as MSIX. It needs runFullTrust because it copies any files and folders the user selects, on local disks and network shares, including attributes and permissions. It does not ask for administrator rights and sends no data to the publisher. To test: choose a folder at step 1, another at step 2, press Start.

The option "Shut down when finished" turns the PC off, only when the user switches it on. Mention it if the testers ask.

## Pictures

`docs/pictures/`, with made-up files. The Store takes up to ten: use the ones of 1600 x 1000, such as `choose`, `modes`, `running`, `deck` and `problems`.

## Different from the normal installer

- No administrator rights, so no "Files open in other programs" and no "Owner and audit rules". Both options are hidden.
- Jobs and settings are in the package's own folder (`%LocalAppData%\Packages\...\LocalState`). It does not take over the jobs of the
  normal installer, and uninstalling removes them.
- The right-click menu is a small DLL (`installer/store/menu.cpp`), directly in the Windows 11 menu. Not on whole drives.
