# quasimorph_streamer_console_mod
[Universal Streamer Console](https://github.com/Senpasi/StreamerConsole) integration mod for Quasimorph.

This is an example mod showing how to integrate with the console.
The following events have been implemented:
- append random wound (rnd_wound)
- remove random wound (cure_wound)
- remove all wounds (cure_all_wounds)
- recover HP (cure)
- spawn items
- spawn enemies near player

## Installation
On non-steam versions:
- Create "Mods" folder in the game folder
- Extract the zip archive into the created folder.

On steam versions:
- Install any mod from steam workshop
- Find it's folder (usual C:\SteamLibrary\steamapps\workshop\content\2059170\xxx)
- Extract the zip archive into this folder
- Optional: you can append dll's filename in "modmanifest.json" if you want to use both mods

The mod communicates with the console using the named pipes protocol:

## Named Pipes Protocol

### Pipes

| Direction | Pipe name | Role |
|-----------|-----------|------|
| Game → Console | `game-event-pipe` | **Server** side (the game). The console connects as a **client** to send commands *to* the game. |
| Console → Game | `game-event-pipe-response` | **Client** side (the game). The game opens this as a **server**; the console connects as a client to send data *to* the game. |

In practice the data flow is:

```
Console  ──write──>  game-event-pipe  ──>  Game (reads events)
Game       ──write──>  game-event-pipe-response  ──>  Console (sends responses)
```

### Message Format

All messages are **UTF-8 encoded plain text**, terminated by a newline (`\n`).

Each message is a **single JSON object**. No batching or framing is required — every line is a complete message.

### Game → Console (Events)

The game sends JSON events to the console through `game-event-pipe`. The console reads these events and dispatches them internally.

#### Event JSON Structure

```json
{
  "event_id": "string",   // Required. Identifies the event type.
  "name": "string"        // Optional. Human-readable label for the event.
}
```

#### Supported `event_id` Values

| `event_id`        | Description                                                                                              |
|-------------------|----------------------------------------------------------------------------------------------------------|
| `custom_event`    | Custom user-defined event (placeholder for extensibility).                                               |
| `rnd_wound`       | Apply a random wound to the active operative (during combat).                                            |
| `cure`            | Fully restore HP of the active operative.                                                                |
| `cure_wound`      | Heal one random wound on the active operative.                                                           |
| `cure_all_wounds` | Heal all wounds on the active operative.                                                                 |
| `food`            | Restore starvation.                                                                                      |
| `spawn_items`     | Spawn items.                                                                                             |
| `spawn_enemies`   | Spawn enemies group. If units is undefined spawns random level enemies with Plan.MonstersPointsLimit / 2 |

#### Example

```json
{"event_id": "cure", "name": "Heal operative"}
```
or spawn weapon:
```json
{
  "event_id": "spawn_items", 
  "name": "Spawn assault riffle",
  "items": [
    {"id": "sun_laser_assault_1"},
    {"id": "battery_basic_ammo", "count": 40}
  ]
}
```
or spawn units:
```json
{
  "event_id": "spawn_enemies", 
  "name": "Spawn enemies",
  "units": [
    {"id": "clonewarrior"},
    {"id": "plb_cyborg_battle", "count": 2}
  ]
}
```

#### Where can I find item and enemy IDs?
The easiest way to find item IDs - [game wiki](https://quasimorph.wiki.gg/wiki/Quasimorph_Wiki).
Enemy IDs are not listed on the wiki, so you will have to use a complex path - analyzing the Quasimorph_Data\resources.assets file.
To do this I used the AssetBundleExtractor program, then looking for TextAsset. The most interesting was config_units with mobclasses table, i put it in [_docs/config_units_mobclasses.md](_docs/config_units_mobclasses.md) (for game version 1.0.2).

### Console → Game (Responses)

The console can send response messages back to the game through `game-event-pipe-response`. Responses are plain text strings sent line by line.

Currently the game does not parse console responses for display — they are queued and available via the `OnMessageReceived` callback for future extensibility.

### Reliability & Queues

- Both directions use an internal **bounded queue** (max 100 messages). If a queue is full, the oldest message is dropped.
- The read thread runs as a background thread, continuously listening for new pipe connections.
- The write thread retries with a 500 ms delay on connection timeout or IO errors.

### Extending the Protocol

To add a new event:

1. Add a new `else if` branch for the `event_id` in `EventsProcessor.ProcessEvent()`.
2. I recommend enqueue a deferred action via `statusManager.EnqueueDeferredAction()` to avoid blocking the event loop and multithread problems.
3. Document the new `event_id` in this README.