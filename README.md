# PlayerAgents

A headless multi-bot client for [**Crystal Mir 2**](https://github.com/Suprcode/Crystal). It logs in as many real player characters at once, plays them
with class-aware AI, and records what it learns so you can see how your server's database actually plays:
how fast each class levels, which maps give the best exp, which monsters kill low-level characters, and where
the economy or shops are broken.

It speaks the normal client protocol, so the server treats the bots as ordinary players. Nothing on the server
needs to change (apart from the optional settings below).

## Authorised use only

> **Only run these bots on servers you own or operate, or where the server owner has given you explicit permission.**
> PlayerAgents is a testing tool for server owners and developers. Using automated clients on someone else's
> server, against their rules, or to gain an advantage in a live game is not what this project is for, and we do
> not support or condone it. You are responsible for how you use it.

Because the bots speak the normal client protocol, they look like ordinary players to the server. If you run a
public server and do not want unauthorised bots (this one or any other), **we recommend that server owners
protect their client/server protocol**, for example by:

- **Obfuscating `Shared.dll`** (the assembly that defines the packets, enums and data structures), so it cannot be
  referenced or loaded as-is by a third-party tool.
- **Shuffling or remapping the packet IDs and packet layouts** (and changing them per release), so a client built
  against the stock protocol cannot talk to your server.
- Keeping your **client and `Shared.dll` private**: do not publish them, and do not give them to people you do not
  trust. PlayerAgents needs your client's `Shared.dll` and `.map` files to work.
- Using the server's own limits: per-IP connection and packet limits, login throttling, and account/IP blocking.

None of these is a guarantee on its own. Layering them makes unauthorised use much harder. If you are a server
owner testing your own server, keep your copy of PlayerAgents and your obfuscated `Shared.dll` together, and build
against that `Shared.dll` (see Setup).

## What it is for

- **Balance testing.** Run dozens or hundreds of characters for hours and compare levelling speed per class and per map.
- **Exp-rate testing.** Run at an accelerated game speed and read exp/hour per map from the logs.
- **Content testing.** Bots visit NPCs, buy and sell, repair, learn skill books, use storage, tame mounts and
  travel between maps, so broken shops, unreachable maps and missing books show up quickly.

## Design rule: nothing is hardcoded to one database

Skill levels, costs, ranges, monster stats, exp values, shop contents and map layouts are read from the server's
data or learned at runtime. The same build can be pointed at a different database. Anything the bots cannot read
directly (for example, whether a map blocks teleport scrolls) is learned by trying it and is stored in the memory
files.

## Features

### Gameplay AI (all five classes)

- Warrior, Wizard, Taoist, Assassin and Archer each have their own combat AI.
- Skills are used from the learned skill list, with the best spell chosen from learned damage statistics.
- Ranged classes kite, keep an effective shooting distance and treat monsters differently from melee classes
  because they can fight from range.
- Risk-aware target choice: monsters that have been killing characters are avoided, using a learned death rate
  rather than a fixed list. A bot that is already fighting something, or is next to it and healthy, fights back
  instead of freezing.
- Monsters that cannot be hurt by the bot's attack type (for example, tree-type monsters that only take melee
  hits) are skipped.
- Potions, repairs, mounts, grouping and levelling-map selection are handled automatically.

### Economy and NPCs

- Sell, repair, buy potions, torches, scrolls and food; ammunition/amulets for the classes that need them.
- Skill books: bots look for book sellers they can use (class and level requirements always apply), buy, and learn
  them. Books dropped by monsters are kept and learned too.
- Storage use, and a shop-blocking rule so a bot does not keep walking to a shop that sold it nothing.
- NPCs that nobody has opened yet are explored, and their stock is remembered for all bots.

### Trading between bots

Bots trade with each other through the normal player trade window, so the server applies every rule it applies to
human players (range, facing, bind flags, bag space, the trade delay).

- A bot with gear or skill books it will never use looks for a nearby bot (same map, within trade range, not
  fighting or shopping) that would use them: a piece of equipment that beats what it wears, or a skill book for its
  class that it has not learned.
- If the other bot has something the first one wants, they swap. Otherwise the item is simply handed over, which
  offloads it instead of selling it to an NPC.
- "Useful" comes from each bot's own equipment-scoring and book rules, nothing is hardcoded to one database.
- To trade the two bots walk next to each other, face each other, one sends the request, the other accepts, both
  put their items in, check that the other side's items are the ones agreed, then both confirm.
- Bots switch trading on at login (the equivalent of the `@AllowTrade` command). Set `"Trading": false` in
  `config.json` to turn all of this off.
- Matching happens between the bots running in the same process. Bots started as separate processes (for example
  by `launch_agents.bat`) do not trade with each other.
- A failed trade is cancelled (the server returns the items) and that pair of bots is not matched again for ten
  minutes.

### Travel

- Bots remember the doors they have walked through and build routes between maps from that.
- **Random Teleport scrolls** are used to cross large maps faster, and to get out of dead ends. A bot reads one
  when it is far from where it needs to be and a random landing spot would, on average, be closer. The bots learn
  which maps allow or block Random and Town Teleports (the server refuses with a message) and remember it.
- Town Teleport scrolls are used for sell/repair/buy rounds and as an emergency escape at low HP.

### NPC teleports

Some NPCs move players between maps (and are often the only way onto maps with no walkable route, such as islands).
The bots learn these on their own, with nothing about any particular NPC built in:

- An idle, healthy bot walks to an NPC whose buttons have not all been tried yet, opens its dialog and presses each
  button, following buttons that open further pages (up to three pages deep). Shop and storage buttons are left
  to the shopping code.
- After each press the bot records what happened: whether it was moved (and to which map and position), how much gold
  left its purse, and what the NPC said. Prices and level requirements are read from that text as well
  ("500 gold", "level 25"), so a refusal teaches the bots who may use a teleport.
- Everything is stored in that NPC's file under `npcs\`, in its `Buttons` list. Only one bot works through an NPC at
  a time, and a button that has been tried is never pressed again by another bot.
- The travel planner treats a confirmed teleport as a route between maps, next to the doors the bots have walked
  through. Teleports the bot cannot afford, or is too low level for, are left out. If a teleport stops working
  (refused, NPC gone) that route is avoided for a while and the bot plans another way.
- When a route uses a teleport, the bot walks up to the NPC and presses the same buttons in the same order.
- Maps that can only be reached by a teleport also count as known maps, so the bots can explore them.

A bot that tests a teleport button really is moved (and pays the price), so expect bots to end up on other maps
while the buttons are being tried.

### Learned memory shared by all bots

All stored as JSON in `memory\` next to the executable, shared between every agent in the process (and between runs):

| File | What it records |
|---|---|
| `npcs\` | One JSON file per NPC (for example `n0_Teleport_Harrison_300_300.json`): its position, what it sells and buys, and what each of its dialog buttons does (teleports, costs, level requirements, refusals). An old single `npc_memory.json` is split into these files automatically the first time it is found. |
| `movement_memory.json` | Doors and map-to-map connections |
| `exp_rate_memory.json` | Exp per hour per map, class and level |
| `monster_memory.json` | Highest damage seen from each monster, exp samples |
| `skill_stats_memory_v2.json` | Per class, spell, monster and level band: uses, hits, damage |
| `death_memory.json` | Where and to what bots die (decays over about three days) |
| `safezone_memory.json` | Safe zones |
| `map_teleport_memory.json` | Maps that allow or block Random/Town Teleport scrolls |
| `players\` | Per-character personality and group settings |

If you change the exp table, monster stats or other balance data, delete the matching memory files so the bots
re-learn instead of acting on stale numbers.

### Logging

- `logs\level_log.csv`: level-ups per character.
- `logs\activity_log.csv`: a time breakdown per character every five minutes (attacking, roaming, buying,
  travelling and so on) with map, level and exp gained.
- `logs\trade_log.csv`: one row per bot-to-bot trade attempt: time, `Completed` or `Failed`, the type (`Swap`: both
  give, `Gift`: only the bot that started it gives, `Request`: only the other bot gives), both characters (class and
  level), the map and what each side gave. `Reason` says why the trade was made (`Mutually needed`, `Other person
  needed` or `I needed`) and `FailReason` says why a failed trade failed (for example "partner never turned to face
  me" or "the server cancelled the trade"). Written by the bot that started the trade.
- `Error.txt`: errors with the character name and map. A bot whose agent crashes is restarted automatically,
  and the full exception is written here (`Agent error (restarting): …`). An error while handling a single server
  packet is logged as `Packet handler error (<packet>): …` and the bot keeps playing instead of disconnecting.
- With more than one agent the console is replaced by a live summary table (one line per bot), so the console
  itself is not a log. Read `Error.txt` for problems.

## Requirements

- Windows, [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (to build) or the .NET 8 runtime.
- A running Crystal server and the matching game **client folder**. The agents need the client's `.map` files and
  its compiled `Shared.dll` (they do not need to run the client). The server's `Shared.dll` is the same file and
  works equally well.
- No Crystal source is needed. PlayerAgents is a standalone project that compiles against the compiled `Shared.dll`.

## Setup

1. **Get the code and build**

   ```
   git clone https://github.com/JevLOMCN/Crystal-PlayerAgents.git
   cd Crystal-PlayerAgents
   dotnet build -c Release
   ```

   **Before the first build, set the path to your `Shared.dll`.** `PlayerAgents.csproj` has a `SharedDll` property
   whose default points at the author's client folder, so on any other machine the build fails with errors like
   `The type or namespace name 'Shared' could not be found` until you change it. Either edit the default in
   `PlayerAgents.csproj`:

   ```xml
   <SharedDll Condition="'$(SharedDll)' == ''">C:\path\to\your\client\Shared.dll</SharedDll>
   ```

   or override it for one build without editing the file:

   ```
   dotnet build -c Release -p:SharedDll="C:\path\to\your\client\Shared.dll"
   ```

   Output: `bin\Release\net8.0\PlayerAgents.exe`. Close any running agents before rebuilding, or the exe is locked.
   Rebuild if you update `Shared.dll` after changing packets or enums on the server.

2. **Configure** `config.json` (place it next to the exe; a default is created on first run):

   | Setting | Meaning |
   |---|---|
   | `ServerIP`, `ServerPort` | Your server (default `127.0.0.1`, `7000`) |
   | `PlayerCount` | Number of bots to run. Bots use accounts `acc001`, `acc002`… with password `pass001`… and characters `hero1`, `hero2`…. Missing accounts are created automatically. |
   | `Agents` | Alternative to `PlayerCount`: a list of `{ AccountID, Password, CharacterName }` |
   | `AccountID`, `Password`, `CharacterName` | A single bot (also settable with `--account`, `--password`, `--character`) |
   | `ConcurrentLogins` | How many characters may log in at the same moment |
   | `MaximumConnections` | Connection cap, `0` = no cap |
   | `AutoScale`, `AutoScaleMinCpu`, `AutoScaleMaxCpu`, `AutoScaleBatchSize` | Add or remove bots automatically to keep CPU between the two limits |
   | `GameSpeed` | **Must equal the server's `GameSpeed`.** All bot delays and exp/hour figures run in game time. `1` = normal |
   | `MapDirectory` | The client's `Map` folder (single backslashes are fine) |
   | `SharedDllPath` | The client's `Shared.dll`, or the folder that contains it |
   | `Debug` | Per-bot cycle counters in the summary table |
   | `Trading` | `true` (default) lets bots trade items with each other, `false` disables it |

   Point `MapDirectory` and `SharedDllPath` straight at your client folder so you do not need copies. The
   `SharedDllPath` DLL is loaded at run time, so the running agents always use the same `Shared.dll` as the client
   even if the build used a different copy.

3. **Server settings for testing**

   - `GameSpeed` in the server's `Settings.ini` matching the agents' `GameSpeed`.
   - Many bots send a lot of packets from one address. If your server has a per-IP packet limit
     (`Settings.MaxPacket`), exempt connections from the machine the agents run on, or the server may block their
     IP.

4. **Run**

   ```
   bin\Release\net8.0\PlayerAgents.exe
   ```

   or `launch_agents.bat`, which starts one `PlayerAgents.exe` per line (`account password character`) of an
   `account_password_charlist.txt` next to it.

Start small (`PlayerCount` of 1 to 5) the first time to confirm login, maps and the server speed are right, then scale up.

## Talking to the bots (whispers)

Whisper a bot from a normal player. Every command and chat gets one reply and does not change anything permanently,
except instructions, which send the bot somewhere.

### Chat

| You say | Bot replies |
|---|---|
| `wru`, `where are you`, `where are u`, `where r u` | `I am at <Map>` or just `<Map>` |
| `wuut`, `wyd`, `what are you doing`, `what are u up to`, `what u doing` | What it is doing now, e.g. `I'm killing <Monster> at <Map>`, `I'm restocking items/<types> at <Map>`, `I'm putting stuff in my storage at <Map>`, `I'm finding something to kill at <Map>` |

### Instructions

Start with `You should…`, `Go and…`, `Try and…`, `Head to…`, `Go to…`, `Travel to…`, `Hunt in…` or similar.

| You say | What happens |
|---|---|
| `You should go and hunt in D001` | Travels to map file `D001` if a route is known. Otherwise replies `I'm not sure where that is`. |
| `You should go to 123 45` | Walks to that cell on its current map (use this for a door it has not found) |
| `Go to n0 and hunt in D001 which is at 152,41` | Travels to `n0`, then walks to cell 152,41. If the cell is a door, it ends up in `D001` and stays |
| `You should try another map` | Its next map choice is an exploration pick |

Instructions take priority over shopping, selling and repairing: a bot on its way to a shop abandons the walk, and
shopping resumes once it has arrived. After stepping through a door the bot stays on the new map for about 40 game
minutes, recording the route and the exp rate. Dying cancels the instruction. Maps are named by their map file
(`D001`), not by their display title. A bot only travels to a map it already has a route to; give it the door's
cell on the map next to it to teach it a new route. Messages are matched on their opening words, so
`go to 123 45` works but a bare `123 45` does not.

While an instruction is being followed, `wuut` reports it, for example `I'm heading to 152,41 on n0 (currently at
SerpentValley)`. When travelling it also tells you how many Random Teleport scrolls the bot carries and whether
they are allowed on that map.

### Debug commands

Whisper these to a bot. Each is answered with a short whisper.

`debug` / `enddebug` (stream the bot's log to you), `focus` / `endfocus`, `sort`, `inventory`, `lastaction`, `path`,
`tame`, `sell` (force a sell/repair/buy round), `isolate`, `item <index>`, `goto <x> <y>`, `goto <map>`,
`goto <map> <x> <y>`, `bestmap <map>`.

## Troubleshooting

| Symptom | Likely cause and what to check |
|---|---|
| `Could not find <name>` when whispering | The character is offline (not logged in yet, or reconnecting). Search `Error.txt` for the name. |
| A bot keeps logging off and on | Check the server log for `Disconnected (reason N)`: `20` = the bot closed the connection (look for `Packet handler error` / `Agent error` in `Error.txt`), `21` = the bot sent nothing for the whole timeout, `22` = the bot asked to disconnect. |
| Many `Timed out waiting for NPC dialog` lines | The server is slow to answer NPC requests (heavy load, or a very high `GameSpeed`). Lower `PlayerCount` or `GameSpeed`. |
| Bots stand in a line at an NPC | They are waiting for the same NPC. A shop that sells nothing they need is skipped for ten game minutes. |
| Bots stay in a low-level area | The map choice is learned from exp rates. Delete `exp_rate_memory.json`, `monster_memory.json` and `death_memory.json` after changing balance data, or send a bot somewhere with the instructions above. |
| Exp/hour numbers look wrong | `GameSpeed` in `config.json` must match the server's `GameSpeed`. |
| `Shared.dll was not found` / `The map folder was not found` | Set `SharedDllPath` and `MapDirectory` in `config.json`. |

## Project layout

```
Crystal PlayerAgents\
  PlayerAgents.csproj       standalone project; references the compiled Shared.dll (SharedDll property)
  Program.cs                entry point, config, agent supervision (restarts dropped agents)
  GameClient*.cs            protocol client: login, packets, inventory, NPCs, skills, teleports, debug whispers
  AI\BaseAI.cs              shared behaviour: targeting, danger model, shopping, travel, chat, instructions
  AI\{Warrior,Wizard,Taoist,Assassin,Archer}AI.cs   class-specific combat
  memory\                   learned data (banks) and their JSON files
  Map\, Helpers\            map loading, pathfinding, movement
  ActivityLog.cs, LevelLog.cs, Logger.cs   logs and the summary table
```

## Notes and limits

- The console shows a summary table, not a log, when more than one bot runs. Use `Error.txt` and `logs\`.
- Random Teleport rules and shop stock are learned from play, so the first run on a new database is the least
  efficient one.
- Bots buy Random Teleport scrolls only if a shop on your server sells them.
- Characters are real characters: they gain items, gold and exp in your database. Use a test database.

## License

Public domain (see `LICENSE`).

