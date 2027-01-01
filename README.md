<div align="center">
  <img src="docs/icon.png" width="96" alt="">
  <h1>Unhaunt</h1>
  <p><b>Finds what dead apps left on your PC, proves it, and can undo everything it recycles.</b></p>
  <p>A cleaner for Windows 11 with an AI investigator inside.</p>
  <p>
    <a href="https://github.com/HappyGamerGoose/Unhaunt/releases/latest"><img src="https://img.shields.io/github/v/release/HappyGamerGoose/Unhaunt?label=download" alt="Download the latest release"></a>
    <img src="https://img.shields.io/badge/Windows-11-0078d4" alt="Windows 11">
    <a href="LICENSE"><img src="https://img.shields.io/badge/licence-Apache%202.0-blue" alt="Apache 2.0 licence"></a>
  </p>
</div>

![A scan result: every item says why it can go, with the list of what was checked](docs/screenshots/plan.png)

<p align="center"><sub>All pictures here show a made-up PC.</sub></p>

## Why not just use a coding agent?

A coding agent has a shell and writes its own paths, so one wrong path can empty a drive.
The model in Unhaunt has neither. It can only point at items a scan found, and pick a reason from a fixed list.
Then plain code checks that reason against the disk, and the code decides, not the model.
Being talked into something by a file name changes nothing: the check still fails.

## What it does

| | |
| --- | --- |
| **Smart scan** | Fixed rules first, then your AI looks inside the large folders no rule knows. What it suggests is never ticked for you unless code can prove it |
| **Ghost hunter** | Finds what removed apps left in folders, the registry, tasks, startup entries and shortcuts |
| **Proof** | Every item says why it can go. Open it to see what was checked |
| **Uninstall** | Remove apps straight from the list, then clear what they leave |
| **Who put this here?** | Drop a file or folder on the window and get the answer in a sentence |
| **What grew** | Compares each Smart scan with earlier ones and names the app |
| **Tracked installs** | Notes what is there before and after an installer, and later knows exactly what it added |
| **Just ask** | "Remove everything Adobe left behind", with the same tools and the same checks |
| **Autopilot** | Off until you switch it on. Cleans proven junk files in the background, never the registry |

| | |
| :---: | :---: |
| ![The start page](docs/screenshots/start.png) | ![The list of installed apps](docs/screenshots/apps.png) |
| **Start** | **Apps** |
| ![The result of a clean](docs/screenshots/result.png) | ![The history, with undo](docs/screenshots/history.png) |
| **Result** | **History** |

## Everything can come back

- Files go to the Recycle Bin. Undo puts them back where they were: one item, one group or the whole clean.
- Registry entries, scheduled tasks and shortcuts are backed up first, with a `.reg` file you can use without Unhaunt.
- Every change is written down before it happens. After a power cut, Unhaunt knows how far it got.
- Some things cannot be undone, and the window says so first: caches that apps rebuild by themselves are deleted at once,
  an app you uninstall stays uninstalled, and some of Windows' own clean-up jobs cannot be taken back.

## What it never does

- Remove password vaults, private keys, crypto wallets, mail stores or virtual machine disks, even if you ask.
- Tick a document, photo, game save, project or database for you. Those are always your call.
- Delete by hand inside WinSxS or System32.
- Delete from OneDrive, Dropbox or Google Drive folders without asking, because that reaches all your devices.
- Claim that your PC is "at risk", or that cleaning the registry makes it faster. It does not. **Microsoft does not support
  registry cleaners**, and says that misuse can force you to reinstall Windows. Unhaunt only offers entries that point at
  something which is gone, and backs them up first.

## Install

Download **Unhaunt-1.2-Setup.exe** from the [latest release](https://github.com/HappyGamerGoose/Unhaunt/releases/latest)
and run it. It installs for your account only, in `%LOCALAPPDATA%\HappyGamerGoose.Unhaunt`, and needs no administrator rights.

- You need Windows 11 on an x64 PC.
- The installer is signed by HappyGamerGoose, with a certificate of its own that no authority stands behind. Windows therefore
  cannot verify the name, and SmartScreen still warns about it. To go on, choose **More info**, then **Run anyway**.
- Unhaunt is new, and was built and tried on one PC. Read the plan before you press Clean, and keep a backup of what
  matters to you.

To remove it, uninstall Unhaunt in Windows Settings like any other app.

## Connect an AI

The AI is your own: any address that speaks the usual OpenAI-style chat format, on this PC or elsewhere. Enter it under
Settings. Without one, scans use the fixed rules alone, and the window says so.

## Administrator items

Some items need administrator rights. You tick them like any other. Windows then asks once per clean, and its question names
the "Windows Command Processor", which starts Unhaunt's helper. If you say no, only those items stay. The helper is a second,
small program that checks every item again itself and leaves as soon as the clean is done. It runs from a checked copy in
Program Files, where other programs cannot put files beside it, and the copy is removed afterwards.

## Privacy

Unhaunt sends nothing anywhere unless you connect a model or say yes to update checks. In a Smart scan, a model gets the
names and sizes of the large folders no rule knows, and short fact sheets about what is in them, with your user name taken out.
Documents, pictures, Desktop and synced folders are not on that list. "See what is sent" in Settings shows the last request word
for word. The API key is kept in Windows Credential Manager. An update is installed only if it carries the maker's signature.

## What was tested

Automated tests with made-up PCs and scripted models. This is not a public benchmark, and no real language model took part.

| Test | Result |
| --- | --- |
| 800,000 hostile actions against the rules | No safety rule broken |
| 10,000 simulated crashes, and 48 processes really killed | Nothing lost |
| 120 runs of a model that wants to do harm | Nothing staged that must be kept |
| 200,000 hostile requests to the administrator helper | Nothing done that the owner could not have ticked |
| Eight kinds of administrator items, made for the test, cleaned and undone on a real PC | All gone, then all back exactly, access rights included |
| The real window, drawn in several sizes and both themes with its buttons pressed, on a hidden desktop | Nothing cut off, every button has a name |
| 20 made-up PCs on autopilot for 30 days each | Nothing lost that matters |
| Install, scan, install again, uninstall on a real PC | Nothing that Unhaunt created was left |

Not tested yet: a real language model picking from real folders, more than one real PC, ARM64, and some of Windows' own jobs
that need administrator rights, such as removing old drivers.

## Build it

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (10.0.405 or later).

```powershell
dotnet build src/Cleaner.App
```

```powershell
dotnet test --project tests/Cleaner.Tests
```

A build from source is always a **preview**: it shows what it would do and changes nothing outside its test folder. Only the
installed app cleans. The scripts in `tools/` expect the SDK in `.tools/dotnet` and vpk 1.2.161 in `.tools/vpk`.

Rules are the easiest way to help: one YAML entry and one test case. See [rules/README.md](rules/README.md).

[Apache License 2.0](LICENSE)
