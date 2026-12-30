<p align="center"><img src="docs/logo.svg" alt="" width="104"></p>

<h1 align="center">ZandFuse</h1>

<p align="center"><b>One download over every internet connection you have.</b><br>Cable, Wi-Fi and phone, at the same time. Free and open source, for Windows 11.</p>

<p align="center"><b><a href="https://github.com/zandhq/ZandFuse/releases/latest/download/ZandFuse-Setup.exe">Download for Windows 11</a></b> &nbsp;·&nbsp; <a href="#will-it-be-faster-for-me">Will it be faster for me?</a> &nbsp;·&nbsp; <a href="README.fa.md">فارسی</a></p>

<p align="center">
  <a href="https://github.com/zandhq/ZandFuse/releases/latest"><img src="https://img.shields.io/github/v/release/zandhq/ZandFuse?label=version&color=1160E6" alt="Latest version"></a>
  <a href="https://github.com/zandhq/ZandFuse/actions/workflows/build.yml"><img src="https://img.shields.io/github/actions/workflow/status/zandhq/ZandFuse/build.yml?branch=main&label=tests" alt="Tests"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-1160E6" alt="MIT license"></a>
</p>

<p align="center"><img src="docs/demo.gif" alt="A 1.4 GB file downloads through two connections at once. Blue parts of the bar arrive by cable, orange parts by Wi-Fi. At the end, 76% came by cable and 24% by Wi-Fi." width="860"></p>
<p align="center"><sub>A real 1.4 GB download, in real time.</sub></p>

Your PC has a cable, Wi-Fi, and a phone with data nearby. Windows sends everything through one of them and lets the rest sit idle.

ZandFuse is a download manager that splits each file over all of them. It can also share the traffic of your other apps between your connections, or tie an app to one of them: games on the cable, updates on Wi-Fi, one app with no internet at all.

No account, no ads, no tracking, no server in the middle, no driver.

## What it does

**Downloads**
- Splits one file over all connections, in many parts
- Finds every link in a pasted list, text or dropped file, then checks names and sizes before you start
- Continues after a lost connection or a restart
- Queue, schedule, speed limits, sorting by file type, SHA-256 check
- Extension for Chrome, Edge and Brave

**MultiNet: your other apps**
- One switch shares all traffic between your connections
- Or choose per app: a certain connection, all together, or no internet
- Lock an app to a connection, so it goes offline rather than moving to another
- Keep a connection as backup, or give it a monthly data limit

**Speed test**
- Measures each connection alone, then all together, with a server you choose: Google, Cloudflare, Hetzner, seven hosting companies in Iran, or your own
- Makes a picture of the result to share, without your network's name in it

![Three downloads, each using cable and Wi-Fi](docs/downloads.png)

![A list of eleven pasted links with names and sizes](docs/many-links.png)

![MultiNet shares the traffic of all apps between two connections](docs/multinet.png)

## Will it be faster for me?

It adds up **separate** internet lines. On our PC, six tests averaged 669 Mbps by cable, 264 by Wi-Fi, and 926 together. The slower your best line is, the more a second one adds.

It cannot help when:
- both connections end in the same router and the same line (the app tells you when it sees this),
- the server itself is the slow part,
- your one line already fills what your PC or router can carry.

## When something else fits better

- **You want one single connection to go faster or to survive a line change**, such as a video call. That needs a server in the middle that joins the lines again, which is what a bonding VPN like Speedify does. ZandFuse shares *connections*, not packets.
- **You use Windows 10, or want rules by website.** [HypoMux](https://github.com/Hypostasis-Cat/HypoMux) does both.
- **You download torrents, or use a Mac or Linux.** [Gopeed](https://github.com/GopeedLab/gopeed) and [Motrix](https://github.com/agalwood/Motrix) do both.

## Install

1. Download [ZandFuse-Setup.exe](https://github.com/zandhq/ZandFuse/releases/latest/download/ZandFuse-Setup.exe) and run it.
2. Windows asks for permission once, for the small background service that MultiNet needs.

The installer is not code-signed yet, so Windows may say "Windows protected your PC". Choose **More info > Run anyway**. You don't have to take our word for the file: GitHub builds it from the code on this page, and with the [GitHub CLI](https://cli.github.com) you can check that yours is the one:

```
gh attestation verify ZandFuse-Setup.exe --repo zandhq/ZandFuse
```

New versions show up inside the app. The installer is checked against GitHub's checksum first, and nothing is installed without your click. To remove ZandFuse, use Windows Settings > Apps.

## Good to know

- Some sites, such as banks, dislike a changing address. Give your browser one fixed connection on the Apps page if a site keeps signing you out.
- A VPN that carries all traffic pauses sharing. Rules for single apps keep working.
- A new choice applies to new connections. Calls and games that are already running are not cut. Only "No internet" cuts at once.
- A big download that was already running, for example in Steam, stays on its old connection. ZandFuse notices and offers to reconnect that app. It asks first.
- A monthly data limit counts for MultiNet and for downloads. The background service does the counting.
- The last speed test also decides how MultiNet divides traffic, so test against the kind of server you use most.
- A speed test runs at full speed for about 20 seconds. On a fast line that can be more than 1 GB, so keep it in mind on mobile data.
- Rules live in memory only. Stop or remove the service and Windows is back to normal at once.
- Links must start with http or https. A list holds up to 2000 links.
- Taking screenshots? **Settings > Hide network names** leaves your Wi-Fi name and addresses out.

## How it works

Downloads: every part of a file is a separate request, and each one is bound to one connection. A part that stalls or loses its line moves to another. No service or admin rights are involved.

Other apps: `ZandFuse.Service` uses the connection policies of the Windows Filtering Platform to pick the way out for each new connection. Windows numbers new connections one after another, and each of your lines gets its share of those numbers. So a program that opens eight at the same moment, like Steam, still uses all lines. The policies are part of Windows 11, so there is no driver, no proxy and no virtual adapter. The window talks to the service through a pipe that only your account can open.

| Folder | Content |
| --- | --- |
| `src/ZandFuse.Core` | Connections, rules, download engine, updater |
| `src/ZandFuse.Service` | Background service. `--selftest report.txt` checks routing on your PC, also while ZandFuse is in use (run as administrator) |
| `src/ZandFuse.App` | The app (WinUI 3) |
| `extension` | Browser extension |
| `setup`, `build.ps1` | Installer |
| `tests/ZandFuse.Tests` | Tests: `dotnet run -c Release` |

To build it yourself, install the [.NET 10 SDK](https://dotnet.microsoft.com/download) and run `.\build.ps1`. The installer appears in `dist`.

## Take part

Does it work with your router, phone or VPN? [Tell us in the discussions](https://github.com/zandhq/ZandFuse/discussions), good or bad. For bugs and wishes, [open an issue](https://github.com/zandhq/ZandFuse/issues/new/choose). To change something yourself, see [CONTRIBUTING.md](CONTRIBUTING.md).

If ZandFuse makes your downloads faster, a star helps other people find it.

<sub>Called Zand Download Manager until version 1.1.3. [MIT license](LICENSE).</sub>
