# Dangerously Offline · Client

A launcher and client tools for a certain space game.

## Build

Use Windows, the .NET 10 SDK, Node.js 24 and pnpm 11.

```sh
git submodule update --init --recursive
dotnet build -c Release
dotnet test -c Release --no-build
cd Client/launcher-ui
pnpm install --frozen-lockfile
pnpm test
pnpm build
```

Run `pnpm dev` for the browser preview. The desktop shell uses Tauri and the .NET launcher host. This source edition excludes the game and the native game adapter.

[Server](https://github.com/Sai-Hakuto/Dangerously-Offline-v2-Server) · [Licence](LICENSE) · [Notices](NOTICES.md)
