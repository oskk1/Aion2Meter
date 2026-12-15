# Aion2Meter

A passive DPS meter overlay for AION 2 (C# / WPF, 400 x 200 px). It only **reads** the game's
network traffic through Npcap. It never opens the game process, never injects, never sends anything.

## You need

1. Windows 10 / 11
2. [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (to build)
3. [Npcap](https://npcap.com/) - tick **"Install Npcap in WinPcap API-compatible Mode"** and
   **"Support loopback traffic"**. Leave "Restrict access to Administrators only" unticked,
   otherwise run the meter as administrator.

## Build and run

Open a terminal in this folder:

```
dotnet run -c Release -- --selftest      # decoder checks, result shows in a message box
dotnet run -c Release -- --demo          # fake party, no Npcap needed (check the UI)
dotnet run -c Release -- --me YourName   # live
```

Make a single .exe you can copy anywhere (no .NET install needed to run it):

```
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

The exe ends up in `bin\Release\net8.0-windows\win-x64\publish\`.

Play AION 2 in **borderless windowed** mode, otherwise no overlay can be drawn over the game.

## Options

| Option | What |
| --- | --- |
| `--me NAME` | your character name (your row gets an outline) |
| `--detect-relays` | find the game on any TCP flow (ExitLag, VPN, ping reducers) |
| `--iface TEXT` | only capture adapters whose name contains TEXT (repeatable) |
| `--list-ifaces` | show adapter names |
| `--port N` | game server port (default 13328) |
| `--pcap FILE` | replay a Wireshark capture instead of live traffic |
| `--opcodes FILE` | JSON opcode overrides after a game patch, e.g. `{"hit": ["0438", "0538"]}` |
| `--stats` | write opcode counts to `stats.txt` next to the exe every 5 s |
| `--selftest` | run the built-in decoder tests |

## Hotkeys (global)

`Ctrl+Alt+L` lock / unlock (locked = click-through) - `Ctrl+Alt+R` reset - `Ctrl+Alt+H` hide / show

## Files

| File | What |
| --- | --- |
| `Protocol.cs` | byte reader, LZ4, frame decoder, record parsers (hit, tick, identity, spawn) |
| `Capture.cs` | packet -> TCP parsing, stream reassembly, per-connection state, SharpPcap capture |
| `Meter.cs` | DPS maths and the combat decoder (who hit what, summons credited to owners) |
| `Settings.cs` | **tweakables**: window size / position / transparency %, rows, fonts, colours, timings, hotkeys, port |
| `Overlay.cs` | the transparent WPF window, lock / Alt+click unlock, hotkeys |
| `ClassIcons.cs` | class icon left of each name (PNGs from `Icons\`, or a two-letter badge) |
| `SavedSettings.cs` | what the meter remembers between runs (`%APPDATA%\Aion2Meter\settings.json`) |
| `Native.cs` | Win32 calls used by the overlay |
| `Program.cs` | command line, demo mode, wiring |
| `SelfTest.cs` | the `--selftest` checks |

## Caveats

* The packet layouts come from community write-ups of the Global client and are not verified by the
  author against a live client. After a game patch opcodes may move: use `--stats` and `--opcodes`.
* If the footer says "decoder mismatch", the layouts no longer fit.
* Crowds at world bosses: the server sends few players' hits, so numbers there are partial.
* NCSOFT has not approved third-party meters. Use at your own risk.
