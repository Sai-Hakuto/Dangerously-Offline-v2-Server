# Local data

The `WorldData` submodule pins the rule tables for this revision. Its [inventory](WorldData/catalog/runtime.json) lists the external resources the server expects. The [gameplay preset](defaults/gameplay.json) contains the settings used for a fresh Windows installation. It leaves diagnostic shortcuts off.

For a gameplay build, place the matching local JSON and TSV files in `Local/data/` before building. Check them against the [local input list](WorldData/catalog/local.json) with Python 3.11 or later.

```sh
python WorldData/tools/verify.py local Local/data
dotnet build -c Release
```

Get the [Patch 1 base resources](https://github.com/Sai-Hakuto/Dangerously-Offline-v2-Data/releases/tag/edo-web-40456047) and the original [economy and galaxy archives](https://github.com/Sai-Hakuto/Dangerously-Offline-v2-Data/releases/tag/v4.5.0.2-alpha.1). Build the native business module and the server from the same revision.

The default campaign opens with an invasion in Deciat, an alert in Asterope and non-human signals in Coalsack Sector VU-O b6-6. Keep the original Deciat scenario file for campaign mode. Upgrades preserve custom scenarios and explicit escalation settings.

This is an independent project. The project licence covers original code and tables. Game content belongs to its respective owners. The server references item identifiers from [EDCD FDevIDs](https://github.com/EDCD/FDevIDs). Tests use xUnit and the .NET test SDK.
