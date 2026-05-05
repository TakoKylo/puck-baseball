# puck-baseball

A Wii Baseball mod for [Puck](https://store.steampowered.com/app/2994020/Puck/) — physics-based baseball on a custom stadium, played with mouse and keyboard.

## Prerequisites

- [Puck](https://store.steampowered.com/app/2994020/Puck/) (client)
- Puck Dedicated Server (optional, for hosting)
- [.NET SDK](https://dotnet.microsoft.com/download) (build only)
- Puck mod template libs at `../PuckMods/TemplateMod/libs/`

## Building

The build automatically deploys the DLL and all assets to the Puck plugin folders.

**Deploy to both client and server:**
```
dotnet build puck-baseball.csproj --verbosity quiet
```

**Deploy to client only:**
```
dotnet build puck-baseball.csproj -c Client --verbosity quiet
```

**Deploy to server only:**
```
dotnet build puck-baseball.csproj -c Server --verbosity quiet
```

Output paths (auto-copied on build):
- Client: `Puck/Plugins/puck-baseball/`
- Server: `Puck Dedicated Server/Plugins/puck-baseball/`

## Repo Structure

```
src/
  Plugin.cs           # Entry point
  Shared/
    StadiumReplacer.cs  # Replaces hockey rink with baseball stadium
assets/
  stadium.bundle        # Unity AssetBundle (custom stadium)
blender/                # Blender source files
```

## Logs

- Client: `C:\Program Files (x86)\Steam\steamapps\common\Puck\Logs\Puck.log`
- Server: `C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Logs\Puck.log`
