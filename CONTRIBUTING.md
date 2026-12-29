# Contributing

Thanks for wanting to help. The most useful things, in this order:

1. **Try it with your setup** and [tell us how it went](https://github.com/zandhq/ZandFuse/discussions): router, phone, VPN, speeds alone and together.
2. **Report what breaks** with a [bug report](https://github.com/zandhq/ZandFuse/issues/new/choose). A link that shows the problem is worth a lot.
3. **Fix or add something.** For anything bigger than a small fix, open an issue first so nobody works for nothing.

## Build and test

You need Windows 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```
dotnet run --project tests/ZandFuse.Tests -c Release   # all tests, about 20 seconds
dotnet run --project src/ZandFuse.App                  # the app, without MultiNet
.\build.ps1                                            # the installer, in dist
```

To try your build next to an installed copy, set `ZANDFUSE_DATA` to an empty folder before you start it. That copy keeps its own settings and leaves your PC's routing alone.

Changes in `src/ZandFuse.Service` affect the traffic of the whole PC. Run its self-test as administrator before you send them: `ZandFuse.Service.exe --selftest report.txt`.

## Style

- Few files, short methods, no new packages without a good reason. The app has one dependency: WinUI.
- Write for people who don't know networking. "Your cable is offline" beats "interface down".
- A bug fix comes with a test that fails without it, where that is possible.