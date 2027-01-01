# Dangerously Offline · Server

An offline, custom private server for a certain space game.

**Licensed version of the Game with the Odyssey DLC required.**

[Join Discord](https://discord.gg/GyyhRHtYd)

## Build

Use the .NET 10 SDK and Git.

```sh
git submodule update --init --recursive
dotnet build -c Release
dotnet test -c Release --no-build
```

This alpha builds the server and its shared libraries. Gameplay also requires local catalogues and a matching resource pack. [Data setup](DATA.md) · [Client](https://github.com/Sai-Hakuto/Dangerously-Offline-v2-Client) · [Licence](LICENSE)
