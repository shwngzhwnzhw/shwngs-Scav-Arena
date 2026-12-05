# shwng's Scav Arena

Offline SPT tool for recording videos: the game's own spawns are switched off and only this mod's scavs come at you.

## Features

- **Block Natural Spawns:** no scavs, PMCs, bosses or waves from the game.
- **Saved spot:** Ctrl+F7 saves where you stand for this map, F7 teleports you there.
- **Waves:** F8 spawns a wave of scavs on the map's spawn points around you, preferring ones you can't see.
- **Auto Scavs:** keeps a fixed number of scavs alive; each one that dies is replaced near you.
- **Rush:** while a scav can't see you it walks or sprints straight at you. When it sees you, the game's own fighting takes over.
- **Ambushers:** a separate group with its own count.
  - They go to a hidden spot 5–25 m from you, crouch and wait.
  - If you move farther than *Ambush Leave Distance* from their spot, they pick a new spot near you.
- **Respawn Far Scavs:** a scav that ends up too far away (and off screen) is removed and a new one spawns near you, so this works anywhere on the map.
- **Corpses:** bodies of the mod's scavs, and the guns they dropped, are removed after a while once they are off screen.
- **Free cam:** F9. Labels over the mod's scavs show their distance and what they are doing.

All settings are in F12 → Scav Arena.

## Requirements

- [BigBrain](https://github.com/DrakiaXYZ/SPT-BigBrain) by DrakiaXYZ. Rush and Ambushers are custom bot brain layers.

## Install

Put `shwng.ScavArena.dll` in `BepInEx\plugins\`.

## Building from source

The project references the game's DLLs, so it builds against an SPT install. Clone it two folders below the game folder (for example `<SPT>\dev\`), or pass the path:

```powershell
dotnet build -c Release -p:GameDir="X:\SPT"
```

## License

[CC BY-NC 4.0](LICENSE): free to share and adapt with credit, no commercial use.
