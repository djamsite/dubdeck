# DubDeck

### The tape deck for your files.

**DubDeck copies files and folders on Windows.** It can prove that a copy arrived intact, and it continues after a stop or a crash. It is a modern answer to the old **RichCopy** and **robocopy** tools.

**Dub** is the old word for copying one tape onto another, and it comes from *double*. The **deck** is the machine that does it.
Put in the original, press Start, and get an exact double.

If you love mechanical retro tape players and want an advanced copy tool with all the bells and whistles, DubDeck is your
machine. **Press play on your backups.**

A copy should be **safe** (checks, retries, resume), **fast** (Windows' own copy engine, several files at once) and **kind to the
PC** (speed limits, and an eye on processor and memory).

![DubDeck copying a folder: the reels turn and the needle follows the speed](docs/pictures/demo.webp)

**On this page:** [Download](#download) | [Tour](#tour) | [What it can do](#what-it-can-do) | [Command line](#command-line) |
[Why it is safe](#why-it-is-safe) | [For developers](#for-developers)

## Download

<a href="https://apps.microsoft.com/detail/9PGV7SPRTKT6"><img src="https://get.microsoft.com/images/en-us%20dark.svg" alt="Get DubDeck from Microsoft" width="200"></a>

**[Microsoft Store](https://apps.microsoft.com/detail/9PGV7SPRTKT6), the easy way.** It is free and signed by Microsoft.

**Or the installer** from [Releases](https://github.com/djamsite/dubdeck/releases/latest): `DubDeck-Setup-<version>.msi`. Take this
one if you need to copy owners and audit rules, or files that are open in other programs. The Store version has no administrator
rights, so it leaves those two out. The two versions do not share jobs and settings.

Both are for 64-bit Windows 10 and 11.

The installer is not signed, so Windows may say *Windows protected your PC*. Press **More info**, then **Run anyway**, but only
for a file from this page. The release shows its SHA-256; compare it with `Get-FileHash DubDeck-Setup-1.0.msi`.

DubDeck has no account, no advertising and no tracking. It does not send your data anywhere.

## Tour

The files and disks in these pictures are made up.

### 1. Choose what to copy and where

Load the first tape with files and folders, and the second with the place they go to. You can also drag them in from Explorer.
Mirror and Move delete files, so they sit under a red cover that you have to lift first.

![Steps 1 and 2, copy from and copy to](docs/pictures/choose.png)

Tick any mix of files and folders, on more than one disk.

![Ticking folders to copy](docs/pictures/pick.png)

### 2. Pick the kind of job

This step is optional. Turn the big knob to a mode, such as NAS, Verified or Backup. The six small knobs change one thing each.

![The mode knob and the six small knobs](docs/pictures/modes.png)

The coloured keys open every setting behind a knob, in plain words. This is Filter: which files come along.

![The Filter settings](docs/pictures/filter.png)

Pace decides how hard DubDeck pushes the PC and the network.

![The Pace settings](docs/pictures/pace.png)

### 3. Read what will happen, then start

The screen says in words what the job will do. **Dry run** rehearses it without writing anything. **Check** compares two copies.

![The summary with the Start, Dry run, Check and Timer keys](docs/pictures/launch.png)

**Timer** runs a job later, once or again and again.

![Setting a timer for every night](docs/pictures/timer.png)

### 4. Watch it run

Reels, gauges and a row for each job. Several jobs run at once, and the others wait their turn.

![Three jobs running](docs/pictures/running.png)

Press a job to open its tape deck, as in the first picture. Move the two sliders to change the speed limit and the number of
files at once while it copies.

The **side monitor** is a small window that stays in view. It shows every running job, with pause and stop.

<img src="docs/pictures/side.png" alt="The side monitor with three jobs" width="250">

### 5. See how it went

Every problem is listed with its reason. **Retry failed** tries only those files again.

![A finished job with one problem](docs/pictures/problems.png)

**Full report** opens an Excel file with charts, and a list of every file.

![The Excel report](docs/pictures/report.png)

Finished jobs move to **History**. Run them again from there.

![The history list](docs/pictures/history.png)

### 6. Make it yours

Four themes, five cases, two kinds of knobs, and tape sounds if you want them. **About** at the end shows your version and a
link to this page.

![The settings window](docs/pictures/settings.png)

This is Champagne with the walnut case.

![The Champagne theme with walnut sides](docs/pictures/theme.png)

### 7. Learn it inside the app

**How to**, at the top right, explains DubDeck with small moving pictures. There are 12 pages.

![The How to window with its 12 pages](docs/pictures/howto/menu.png)

**Show me on the machine** closes the text and points at the real keys, one step at a time.

![The guided tour pointing at step 1](docs/pictures/howto/tour.png)

Press a title to see that page.

<details>
<summary>Which mode do I use?</summary>

![How to page: Which mode do I use?](docs/pictures/howto/modes.png)

</details>

<details>
<summary>Filter, Pace, Compare and the other keys</summary>

![How to page: Filter, Pace, Compare and the other keys](docs/pictures/howto/keys.png)

</details>

<details>
<summary>Follow running jobs</summary>

![How to page: Follow running jobs](docs/pictures/howto/run.png)

</details>

<details>
<summary>Inside a job: the tape deck</summary>

![How to page: Inside a job: the tape deck](docs/pictures/howto/deck.png)

</details>

<details>
<summary>History and crashes</summary>

![How to page: History and crashes](docs/pictures/howto/history.png)

</details>

<details>
<summary>Make it faster</summary>

![How to page: Make it faster](docs/pictures/howto/speed.png)

</details>

<details>
<summary>Check the copy</summary>

![How to page: Check the copy](docs/pictures/howto/check.png)

</details>

<details>
<summary>Mirror and Move</summary>

![How to page: Mirror and Move](docs/pictures/howto/remove.png)

</details>

<details>
<summary>If something goes wrong</summary>

![How to page: If something goes wrong](docs/pictures/howto/resume.png)

</details>

<details>
<summary>What to tweak</summary>

![How to page: What to tweak](docs/pictures/howto/tweak.png)

</details>

<details>
<summary>Questions</summary>

![How to page: Questions](docs/pictures/howto/questions.png)

</details>

## What it can do

- **Jobs:** several at the same time, a queue for the rest, and a timer.
- **Modes:** `NAS` (the default), `Balanced`, `Fast`, `Verified`, `Gentle`, `Mirror`, `Move` and `Backup`, plus your own.
- **Checking:** size and date, or every byte with xxHash128 or SHA-256. The byte check reads the copy back from the disk, past the
  Windows cache.
- **Pause, stop and continue:** a stopped or crashed job continues where it was. Files of 32 MB and more continue from the middle.
- **Lost connections:** if a NAS or a USB drive drops out, the job waits for it for up to 30 minutes and carries on.
- **Care for the PC:** a speed limit for each job, and in most modes fewer files at once when the processor or memory gets busy.
- **What to do with existing files:** skip unchanged ones (by size and date, or by content), replace, keep the newer one, or keep both.
- **Filters:** by name, type, folder, size and date.
- **Details:** long paths, dates, attributes and permissions. As administrator also owners, and files that are open in other programs.
- **Four ways to use it:** the Windows app, a web page, a command line and a REST API, all with the same engine.

## From Explorer, and from a USB stick

Both versions add **Copy with DubDeck** and **Copy to here with DubDeck** to the right-click menu. On Windows 11 the installer's
are under *Show more options*. Files can also be dragged onto step 1, and a folder onto step 2. For a USB stick: copy the published
folder and put an empty `portable.txt` next to `DubDeck.exe`; jobs and settings then stay in its `data` folder.

## Command line

`dubdeck-cli` is not in the installer yet. Build it from the source, see [For developers](#for-developers).

```powershell
dubdeck-cli C:\Data D:\Backup                       # default NAS preset
dubdeck-cli \\nas\photos E:\Photos --preset verified --bw 50 --exclude "*.tmp"
dubdeck-cli C:\Logs D:\Logs --mirror --dry-run      # preview a mirror, write nothing
dubdeck-cli D:\Photos E:\Photos --check             # compare two copies, write nothing
dubdeck-cli D:\A E:\A --checksums --report r.xlsx   # checksum list in the destination, Excel report with charts (or r.csv)
dubdeck-cli C:\Data E:\Data --owner                 # permissions, owner, audit rules (as administrator)
dubdeck-cli presets                                 # list modes
```

Keys while a copy runs: `P` pause/resume, `+`/`-` threads, `Q` stop (resumable).
Exit-code bits (robocopy-style): `1` copied, `2` removed, `8` failures, `16` fatal, `32` stopped.

## Why it is safe

- **No half files:** data goes to a `.dubpart` file first. It gets its real name only when it is complete, and checked if you asked
  for that. New files under 1 MB are written directly, for speed. If a crash cuts one short, its date is wrong and the next run
  copies it again.
- **Mirror has a safety catch:** it deletes nothing if the source is empty or if a source folder could not be read. A lost
  connection cannot wipe your backup.
- **Move is careful:** the original is deleted only after the copy is on the disk. The Move mode also checks every byte first.
- **Changed while copying:** if a file changes during the copy, DubDeck notices and copies it again.

## For developers

### Layout

```
src/DubDeck.Core      the engine (no UI or web parts): CopyJob, options, resource monitor, journal
src/DubDeck.Service   JobManager (queue, persistence, scheduler) + Facade, shared by every front-end
src/DubDeck.App       native Windows app: WPF window hosting WebView2, in-process bridge, tray icon
src/DubDeck.Server    ASP.NET minimal-API service + SSE, hosts the web UI, runs as a Windows Service
src/DubDeck.Cli       `dubdeck-cli` command-line tool
ui/                   the pages: plain HTML, CSS and JS, no build step (the same files serve app + web)
installer/            WiX MSI definition
tests/DubDeck.Tests   xUnit correctness + stress suite
```

The **desktop app** and the **web server** run the *same* pages over the *same* engine. The app
detects it's inside WebView2 and routes every call through an in-process JSON bridge (no HTTP); in a
browser the same pages fall back to fetch + Server-Sent Events.

### Build and run

```powershell
# engine + service + CLI + tests
dotnet build -c Release
dotnet test  -c Release

# run the service (serves the UI at http://127.0.0.1:8640)
dotnet run -c Release --project src/DubDeck.Server
```

### The pages

`ui/public/console/`: `index.html` + `console.js` is the main window, `core.js` holds the options, the file browser and the
link to the engine (WebView2 messages in the app, HTTP + SSE in a browser). `mini.html` is the side monitor, and with `?job=ID`
the own window of one job. `ui/public/index.html` only forwards to the console. A build copies `ui/public` next to the program.

### Native desktop app + MSI

```powershell
dotnet run -c Release --project src/DubDeck.App   # run the native app directly, or:

# publish a self-contained app folder and package an installer (WiX v5)
dotnet publish src/DubDeck.App -c Release -r win-x64 --self-contained true -o dist/app-publish
dotnet tool install --global wix --version 5.0.2
wix build installer/DubDeck.wxs -arch x64 -b pub="$PWD/dist/app-publish" -b proj="$PWD" -o dist/DubDeck-Setup.msi
```

Building needs the .NET 10 SDK. The Microsoft Store package: `installer/store/build.ps1`, see `docs/store/LISTING.md`.

The MSI installs to `Program Files\DubDeck`, adds Start-menu + Desktop shortcuts, and appears in
Programs & Features (upgrade/uninstall supported). The app needs the Microsoft Edge **WebView2
runtime**, which ships with Windows 10/11. The self-contained build bundles .NET, so no runtime
install is required.

### REST API

```
GET  /api/jobs                list jobs + live snapshots
POST /api/jobs                create (and optionally start) a job
POST /api/jobs/{id}/pause|resume|stop|start
GET  /api/jobs/{id}/report.csv   every file of the last run
GET  /api/jobs/{id}/report.xlsx  the same as an Excel workbook with charts
POST /api/jobs/{id}/tune      change threads / bandwidth live
GET  /api/events              Server-Sent Events: every job + system load, 1 Hz
```

Loopback callers are trusted, except web pages from another site; remote callers send the `X-Api-Key` from Settings.

### Install as a Windows service

```powershell
# in PowerShell as administrator
dotnet publish src/DubDeck.Server -c Release -r win-x64 --self-contained false -o "$env:ProgramFiles\DubDeck Server"
New-Service DubDeck -StartupType Automatic -BinaryPathName "`"$env:ProgramFiles\DubDeck Server\DubDeck.Server.exe`" --urls http://127.0.0.1:8640"
sc.exe start DubDeck
```

Keep it under `Program Files`. In a folder such as `C:\DubDeck` everybody on the PC could swap the program and take over the
service, so DubDeck refuses to start as a service there. The service needs the ASP.NET Core 10 runtime on that PC. Or publish it with `--self-contained true`.

Behind a proxy or a port forward, always start the server with `--require-key`.

A service runs with more rights than the people who use the PC, so its page always asks for a key. An administrator finds it as
`apiKey` in `%ProgramData%\DubDeck\settings.json`. To give the service fewer rights, run it under an account of its own that can
only reach the folders it copies (`sc.exe config DubDeck obj= ".\account" password= ...`).

Jobs, presets and settings live in `%ProgramData%\DubDeck` (service) or `%LocalAppData%\DubDeck`
(interactive). Interrupted jobs auto-resume on startup.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the pipeline and design decisions.
