<p align="center">
  <img src="docs/banner.png" alt="Zand Download Manager: every internet connection you have, at once. Measured, average of four tests: cable 646 Mbps, Wi-Fi 306 Mbps, together 949 Mbps." width="860">
</p>

<p align="center">
  <a href="https://github.com/kingstar8405-byte/ZandDM/releases/latest"><img src="https://img.shields.io/github/v/release/kingstar8405-byte/ZandDM?label=version&color=1160E6" alt="Latest version"></a>
  <a href="https://github.com/kingstar8405-byte/ZandDM/releases"><img src="https://img.shields.io/github/downloads/kingstar8405-byte/ZandDM/total?color=1160E6" alt="Downloads"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-1160E6" alt="MIT license"></a>
  <img src="https://img.shields.io/badge/Windows-11%20x64-1160E6" alt="Windows 11, 64-bit">
</p>

<p align="center"><b><a href="https://github.com/kingstar8405-byte/ZandDM/releases/latest/download/ZandDM-Setup.exe">Download for Windows 11</a></b> &nbsp;·&nbsp; <a href="README.fa.md">فارسی</a></p>

You have a cable, Wi-Fi and a phone with data. Windows uses one and ignores the rest.

**Zand Download Manager** splits every download over all of them. Its **MultiNet** side does the same for the rest of your PC: share all traffic between your connections, or pick one per app. Games on the cable, updates on Wi-Fi, one app with no internet at all.

Free, open source, fully native (WinUI 3). No account, no ads, no tracking, no server in the middle, no driver.

![Downloads](docs/downloads.png)

## What you get

**Downloads**
- One file over all connections at the same time, in many parts
- Paste a whole list of links with **Ctrl+V**, or drop text or a text file on the window. Every link is found, checked and named before you start
- Continues after a lost connection, a restart, or a cable pulled out halfway
- Queue, schedule, speed limits, sorting by file type, SHA-256 check
- Extension for Chrome, Edge and Brave

**MultiNet**
- Share the traffic of all apps between your connections with one switch
- Choose per app: a certain connection, all together, or no internet
- Lock an app to a connection, so it goes offline rather than moving to another
- Keep a connection as backup, or give it a monthly data limit

**Speed test with your choice of server**
- Google, Cloudflare, Hetzner, and seven hosting companies in Iran, each with its response time
- Or your own server: any link to a file of 5 MB or more

**Updates inside the app**
- New versions come from this page. The installer is checked against GitHub's checksum before it starts, and nothing is installed without your click

![A pasted list of links](docs/many-links.png)

![MultiNet](docs/multinet.png)

## Install

1. Download [ZandDM-Setup.exe](https://github.com/kingstar8405-byte/ZandDM/releases/latest/download/ZandDM-Setup.exe) and run it.
2. Windows asks for permission once, for the small background service that MultiNet needs.

The installer is not code-signed yet, so SmartScreen may say "Windows protected your PC". Choose **More info > Run anyway**, or check the file first: `Get-FileHash ZandDM-Setup.exe` must show the SHA-256 listed on the [release page](https://github.com/kingstar8405-byte/ZandDM/releases/latest).

Remove it like any other app, in Windows Settings > Apps.

## Will it be faster for me?

It adds up **separate** internet lines. On our PC, the cable reached 646 Mbps, Wi-Fi 306 Mbps, and both together 949 Mbps (average of four tests, speeds went up and down between them). Your numbers depend on your lines and on the server.

It cannot help when:
- both connections go through the same router and the same line (the app tells you when it sees this),
- the server itself is the slow part,
- another app moves one big file over a single connection. MultiNet shares *connections*, not packets. Browsers, Steam and torrents open many and gain; for one big file, download it with Zand.

## Good to know

- Some sites, such as banks, dislike a changing address. Give your browser one fixed connection on the Apps page if a site keeps signing you out.
- A VPN that carries all traffic pauses sharing. Rules for single apps keep working.
- A new choice applies to new connections. Calls and games that are already running are not cut. Only "No internet" cuts at once.
- The last speed test also decides how MultiNet divides traffic, so test against the kind of server you use most.
- A speed test runs at full speed for about 20 seconds, so on a fast line it can use more than 1 GB. Keep that in mind on mobile data.
- Rules live in memory only. Stop or remove the service and Windows is back to normal at once.
- Links must start with http or https. Magnet and FTP links are counted but skipped. A list holds up to 2000 links.
- The speed test servers in Iran are public Ubuntu mirrors run by the companies named in the list.

## How it works

`ZandDM.Service` uses the Windows Filtering Platform's connection policies to pick the way out for each new connection. That is part of Windows 11, so no driver is installed. `ZandDM.exe` is the window; it talks to the service through a pipe that only your account can open. Downloads do not need the service: every part is bound to a connection directly.

| Folder | Content |
| --- | --- |
| `src/ZandDM.Core` | Connections, rules, download engine, updater |
| `src/ZandDM.Service` | Background service. `--selftest report.txt` checks routing on your PC (run as administrator) |
| `src/ZandDM.App` | The app |
| `extension` | Browser extension |
| `setup`, `build.ps1` | Installer |
| `tests/ZandDM.Tests` | Tests: `dotnet run -c Release` |

To build it yourself, install the [.NET 10 SDK](https://dotnet.microsoft.com/download) and run `.\build.ps1`. The installer appears in `dist`.

## Take part

Found a bug, or want a server or feature added? [Open an issue](https://github.com/kingstar8405-byte/ZandDM/issues). If Zand makes your downloads faster, a star helps other people find it.

[MIT license](LICENSE)
