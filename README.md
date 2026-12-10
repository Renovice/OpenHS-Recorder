# OpenHS Recorder

Record your Hearthstone games so the **OpenHS** community project can rebuild cards, effects and animations exactly like the real game.

## ⚠️ Read first

- This installs a game mod (BepInEx + the OpenHS recorder) into your Hearthstone.
- This is a plugin logger. Technically it's against Blizzard's terms of service, but it isn't invasive and doesn't change the game in any way: it only logs the game, much like HSReplay does. The risk of a ban is rather small. If you don't mind the risk, use it on your main account; if you'd rather not risk it, ideally use it on a second account.
- The recorder only writes files on your own PC. Nothing is uploaded. You decide what to send.

## How to use

1. Download `OpenHS-Recorder.exe` from the [Releases](../../releases) page.
2. Close Hearthstone and run it (Windows asks for administrator rights: Hearthstone lives in Program Files).
3. It finds your Hearthstone folder by itself (or press **Browse...** and pick the folder with `Hearthstone.exe`).
4. Press **Install recorder**.
5. Play normally. Every game, adventure, pack opening and menu is recorded.
6. When you want to send them: close Hearthstone, open the tool, press **Make the file to send (zip)**.
   A zip appears on your Desktop (`OpenHS-recordings-<date>.zip`) and Explorer opens on it. **Send that file.**

The recorder writes several files while you play (one recording per session plus the game's own log). The zip gathers the new
ones into one file to send, with every BattleTag removed. Only games you haven't sent yet go in (tick *Include games I already
sent* for all of them). **Show recordings folder** just opens the raw files; send the zip, not those (they still have BattleTags).
**Uninstall** removes the recorder (and BepInEx, unless other mods use it); your recordings stay.

## Privacy

Before anything is packed, every **BattleTag** (yours, opponents', friends', including bare player names in `Power.log`), every **Battle.net account id**, **sensitive JSON/social RPC fields** (emails, order/account ids, friend/whisper/chat payloads), **local user paths**, and **absolute wall-clock timestamps** (rebased to keep exact relative timings) are scrubbed or replaced by placeholders such as `PlayerAx#0000`. The BattleTag and account-id placeholders keep the exact byte length, so the recorded protobuf game data stays valid.
Login, password and token messages are never recorded in the first place (the recorder blanks them).

## What is recorded

- `BepInEx\HsRecorder\session-*.jsonl`: the game's network messages and what happens on screen (effects, animations, timings).
- `Power.log` from each game's log folder: the game's own log of every play.

## Building

Requires the .NET SDK. Run `build.bat`: it zips `payload\` into the exe and writes `bin\OpenHS-Recorder.exe`.

## Credits and licences

- [BepInEx](https://github.com/BepInEx/BepInEx) 5.4.23 (LGPL-2.1) and [Unity Doorstop](https://github.com/NeighTools/UnityDoorstop) 4 (LGPL-2.1):
  the mod loader, shipped unmodified in `payload\`.
- `payload\BepInEx\unstripped_corlib`: unstripped Mono class libraries (MIT), Newtonsoft.Json (MIT), UniTask (MIT).
- HsRecorder and this tool: part of the OpenHS project.

Hearthstone is a trademark of Blizzard Entertainment. This project is not affiliated with or endorsed by Blizzard.
