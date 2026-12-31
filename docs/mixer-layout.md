# Saved mixer layout

The daemon reads the layout from `mixer.json` before building its graph.
Stop the daemon before editing this file manually: while running, its normal
settings saves overwrite the file with the live configuration.

`userChannels` is an ordered list of application and capture channels and
`mixes` an ordered list of every editable mix, including Monitor A and B.
Each entry has a stable `id` and a display `name`; a mix also has a `kind`,
`virtualMic` (published as a capture device) or `monitor` (an output mix with
no capture device). A mix without `kind` is a virtual microphone. For example:

```json
{
  "userChannels": [{"id": "podcast", "name": "Interview"}],
  "mixes": [{"id": "headphones", "name": "Headphones", "kind": "monitor"},
            {"id": "recording", "name": "Recording"}]
}
```

These are fields in the existing settings object; retain its other fields when
editing. Missing or null `mixes` reads the older `userMixes` list, with Monitor A
and B kept ahead of it; a missing or null legacy list also keeps Stream and Chat.
Daemon saves write `mixes`, so removing or renaming a built-in monitor
survives a restart. They also write `userMixes` with every mix except Monitor A
and B, in the same order and with the same kinds, because 0.2.0 reads only that
list and drops `mixes` when it saves. Going back to 0.2.0 therefore keeps every
added monitor mix and virtual microphone; it restores Monitor A and B with
their default names and keeps at most 16 of the others. When both fields exist,
`mixes` wins.

While monitoring is paused, adding a monitor keeps its master muted. Deleting
one removes only its id from the paused listening selection. The pause clears
if its last previously open monitor is deleted; remaining individual mutes stay
closed. When microphones are included in the pause, they resume in every mix
at that point. If a paused output route refuses removal, deletion is refused before
saving, with the layout and pause retained. Renaming changes no id or mute. The pause, mutes and layout edits are
saved together and restored after a daemon restart. Clients resolve saved output
feeds by surviving mix ids, ignoring whitespace and removed ids. An empty or
entirely stale feed follows the default monitor, just as the daemon does.

A single invalid entry is dropped and logged with its path, and the rest of the
file still applies. A value of the wrong type, such as `"0.5"` for a level,
counts as an invalid entry. Inside a list or a map only that entry goes;
anywhere else the daemon drops that one field. The next save writes the file
without it. Comments and trailing commas left by a hand edit are accepted.

Each save first copies the file it replaces to `mixer.json.bak`, as long as
that file still holds a JSON object, so the backup is the last good file
before the current one. A file that cannot be parsed at all, an empty one
included, is copied to `mixer.json.corrupt` before the next save replaces it.
When `mixer.json` is missing, empty or cannot be parsed, the daemon starts
from the backup and logs that; with neither, it starts with defaults. To
reset the mixer settings, stop the daemon and remove both files. Each save
reaches the disk before it replaces the old file, so a power loss right
after a save leaves either the old file or the new one.

`version` names the format of the release that last saved the file. A file
without it was written by an older release. Every save writes back the
top-level keys this release does not know, such as a setting a newer release
added, so stepping back one release and moving a fader does not erase them.
Unknown keys inside a channel, a mix, an insert or an EQ are not kept,
because the daemon rebuilds those from its own state on each save.

An empty or malformed explicit mix list with no monitor is repaired to one Monitor A with every send
muted, ignoring stale saved levels for that synthesized monitor. At the size
limit the last accepted virtual microphone is dropped to make room. An empty
application list falls back to System so incoming applications have a destination.

The settings must be a regular file of at most 16 MiB. Pipes, devices and
sockets are refused without reading them or replacing an earlier
`mixer.json.corrupt` or `mixer.json.bak` copy.

Only hardware inputs and Aux (`auxout`) remain structural. They are always
in the layout, and one the connected device has no hardware for has no
PipeWire nodes ([`present`](api.md)). Monitor A
(`monitor`) and Monitor B (`monitor2`) can be renamed, moved or removed;
at least one monitor mix must remain. The `ignore` application target is reserved.
Invalid or duplicate entries are ignored; ids compare without regard to case,
an entry that repeats a structural id is dropped, and so is a mix of any
other kind. IDs contain at most 36 lowercase ASCII letters, digits,
underscores or hyphens, beginning with a letter. Names contain 1 to 60
printable characters and are trimmed. At most 32 editable channels and 18
editable mixes, including Monitor A/B and both mix kinds, are restored.
This keeps the same maximum graph size as the older 16 user mixes plus two
fixed monitors. A virtual microphone cannot reuse the ids `monitor` or `monitor2`. A mix with no
saved send levels starts with every send muted, as a mix created while the
daemon runs does.

Node names derive from IDs, not labels. The list order survives a settings
save and restart. Clients draw the channels and mixes in this order, and the
order decides nothing else. An application whose channel no longer exists
goes to the fallback application channel: `system`, or when `system` has
been deleted, the application channel whose id sorts first. The fallback is
never a hardware input or a capture channel and never depends on the list
order, so reordering moves no application. Ignored applications stay
ignored. Existing monitor-feed settings and profile semantics are unchanged.

This file owns the channels and mixes: which exist, their names, their
order, their routing and their per-item appearance. It says nothing about
how the desktop UI arranges its sections. Where the UI's header
and five sections go, whether a section starts folded or hidden, and the
order of the header's actions come from the skin's optional `layout`
([skins.md](skins.md#layout)), and the moves a user makes with Arrange,
including the hidden sections they show again, are UI preferences in
`ui.json`.
Choosing a skin never sends a layout command, and a channel or mix order
set here never moves a section. Under a skin that draws the submixer as
mix banks, the mix each bank shows is a UI preference in `ui.json`
too. Picking one never changes the order kept here, and the banks list
the channels in that order. Whether the submixer sits in the UI
or in a window of its own is a UI preference in `ui.json` as well, and so are
the size it is drawn at in that window and the record of which skins'
pop-out defaults have applied; none of them is part of this file or of a
profile.

The optional `inputBindings` field in `mixer.json` is machine wiring. It
maps a hardware strip to the source it is bound to:

```json
{
  "inputBindings": {
    "xlr1": {"source": "alsa_input.usb-046d_Logi_4K_Stream_Edition_C971DF30-03.analog-stereo", "pair": 0, "monoChannel": 1},
    "xlr2": {"source": "alsa_input.usb-headset", "pair": 0, "monoChannel": 0}
  }
}
```

`xlr1` and `xlr2` are the only keys; a strip left out, and Aux In and Line
In always, takes the interface's capture pair. `source` is the exact node name,
`pair` is 0 and `monoChannel` is the zero-based port fed to both sides of
the strip, 0 when absent. `unit` is present only for a source that belonged
to a supported Elgato interface when it was bound, as that unit's id
(`"unit": "0fd9:0070@1234567890abcdef"`, or the bare model id for a unit
that has none of its own); the daemon writes it, and while the exact source
is missing the strip follows that unit's renamed source. When the daemon
reads the file it drops an entry with another key, with a source or port the
command would refuse, or with a `unit` that is not such an id, and its log
names the entry. A binding does not change channel ids or order and is not
exported into profiles. A file written before this field existed holds
XLR 1's source as `"primaryInput": {"source": "...", "channel": 0}`; when
`inputBindings` is absent it is read as XLR 1's binding, and the next save
writes `inputBindings` only. `setInputBinding` changes the field live; see
[the API](api.md#input-bindings).

## Appearance

`appearance` maps `channel:<id>`, `mix:<id>`, `output:phones1` or
`output:phones2` to how that item is drawn:

```json
{
  "appearance": {
    "channel:music": {"icon": "music", "colour": "#2E9BFF", "hidden": false},
    "channel:sfx": {"icon": "", "hidden": true},
    "channel:game": {"icon": "none"},
    "mix:stream": {"icon": "◆", "colour": "#FF7A00"},
    "output:phones1": {"icon": "headset", "colour": "#2E9BFF"}
  }
}
```

`icon` is one of:

- empty or absent: the default for the item's kind, which the daemon
  publishes in the state as `defaultIcon` ([api.md](api.md)). XLR 1 and
  XLR 2 wear `mic` on a real XLR jack, `microphone` on a Wave:3's,
  Wave:3 MK.2's or Wave:1's capsule or another source, and `headset` on a Bluetooth
  headset's source (`bluez_input.`); Aux In and Line In wear `jack`, mono capture inputs `microphone`,
  `bluez_input.` capture sources `headset`, stereo capture pairs `camera`, the
  shipped application channels `game`, `music`, `browser`, `cog` (System),
  `chat` (Voice Chat) and `burst` (SFX), any other application channel
  `apps`, monitor mixes `headset`, Stream `broadcast`, Chat `people`, any
  other virtual microphone `podcast`, and the Aux port `jack`;
- `none`: no icon at all;
- one of the text glyphs ● ♪ ♫ ✦ ◆ ▶ ◉, drawn as text, as layouts from
  before the icon set keep them;
- an icon name: a lower-case letter followed by up to 31 lower-case
  letters, digits or hyphens. The built-in set is `mic`, `microphone`, `headset`,
  `speaker`, `jack`, `music`, `game`, `browser`, `chat`, `people`,
  `broadcast`, `camera`, `bell`, `star`, `globe`, `cog`, `film`, `voice`,
  `podcast`, `record`, `apps`, `burst`, `monitor` and `dollar`; a skin may add names
  of its own ([skins.md](skins.md#icons)).

The daemon checks a name's shape only, so a layout may keep the name of an
icon only one skin draws. A client that cannot draw a name draws the
default instead: the UI when it wears another skin, the terminal mixer
and the Stream Deck plugin always, unless the name is in the built-in set.
The terminal mixer draws each built-in icon as one text character.

`colour` is `#RRGGBB`; absent or null keeps the skin's colours. `hidden`
leaves a channel's strip out of the full mixer of the UI, the terminal
mixer and the Omarchy bar's popout; the channel keeps its sends, meter, applications and audio, and
stays in the layout editor, the application pickers and the Stream Deck
targets.

A mix takes `hidden` under the same rule, Monitor A, Monitor B, Stream,
Chat and Aux included. A hidden mix keeps its audio, its outputs and
monitor feeds, its sends, volume, mute and plugin chain; only its master
and its column leave the full mixer. The UI's classic strips drop its
master tile and the send rows into it. Mix banks leave it out of their
pickers. A mix matrix drops its column head and the cell under it in
every row, so the other columns stay lined up. The compact view draws
every mix, so it leaves a hidden mix out too. The mini view draws the one
mix chosen for it, hidden or not. The terminal mixer leaves
a hidden mix out of its Mixer section and keeps it in Matrix. The Omarchy
bar's popout leaves out its master and skips it with the send arrows. A hidden mix
stays in the layout editor, in every output's feed picker and in the
Stream Deck targets. With every mix hidden the full mixer draws the
channels with no sends and the matrix has row heads and no columns. The
MONITOR and HEADPHONES cards are not mixes and never hide.

The UI's **Show hidden**, in the SUBMIXER header, draws hidden
channels and mixes in their places, faded to `Ox.Mixer.HiddenOpacity`
and fully usable. It is a UI preference in `ui.json`
(`showHiddenItems`); the layout and the profiles do not change.
The two headphone outputs are hardware, not channels: they take an icon
and a colour, drawn before their labels in the UI's HEADPHONES card,
default to `headset` and are never hidden.
A key of more than 44 characters or a value outside these rules is
dropped and logged; an entry for an id the layout does not hold is dropped
without a note. An entry
equal to the default is not written. Deleting a channel or a mix deletes
its entry. Appearance belongs to the layout, so profiles neither save nor
recall it.

## Other fields

The rest of the settings object is the live state the daemon writes back on
every save. Every field is optional on read; an absent one is empty or off.

| Field | Holds |
|---|---|
| `mixVolumes` | mix id to master level |
| `mixMuted` | mix ids whose master is muted |
| `levels` | `channel\|mix` to send level |
| `channelVolumes` | channel id to its own volume, 0 to 1, the hardware inputs included; an absent channel is at 100% |
| `channelMuted` | `channel\|mix` cells whose send is muted |
| `linkedSends` | channel ids whose sends are linked, so every mix gets one level; see [api.md](api.md#linked-sends). A name that is not a channel of the layout is skipped, and a linked channel whose sends differ takes its first mix's level on load. `setLinkedSends` writes it. A profile carries it too |
| `monitorOutputs` | the selected outputs, in order; the first one is what `@monitor` resolves to |
| `monitorOutput` | the older single selection, read only when `monitorOutputs` is empty |
| `monitorFeeds` | output to feed, see [Output feeds](#output-feeds) |
| `monitorIdleRelease` | the selected Bluetooth outputs whose link comes down while their feed is silent, see [api.md](api.md) `setMonitorIdleRelease`. Empty when absent; a name that is not a `bluez_output.*` sink or not in `monitorOutputs` is dropped. A profile carries it too |
| `monitorOutputLabels` | selected output name to the description it last had in the device list, reported as the mixer state's `monitorOutputLabels` so a client can name an output that is away. Empty when absent; null entries are dropped, and so is the entry of an output that is not selected. Saved here only, never in profiles |
| `monitorMuted` | pause every selected monitor output without changing mix or channel mutes, levels or feeds; false when absent. Saved here only, and unchanged by profile recall |
| `monitorMuteMicrophones` | false when absent; also pause XLR 1, XLR 2 and mono capture channels in all mixes while `monitorMuted` is true. Raw send mutes stay unchanged. Saved here only, never in profiles; [API behaviour and limits](api.md#monitoring-and-microphones) |
| `outputVolumeLock` | null or absent when no output is locked, otherwise `{device, volume}`: the exact PipeWire sink name whose volume OpenXLR holds and the held level on the desktop scale, 0 to 1.5. `channelVolumes` is added when the sink's channels were at different levels, one value per channel with the first equal to `volume`, and restores that balance. An entry whose `device` is not an exact output name or is an OpenXLR sink, or whose levels are missing or out of range, is dropped on load with a note. `setOutputVolumeLock` writes it. Saved here only, never in profiles |
| `monitorOutputMutes` | exact physical output name to its previous native mute flag while OpenXLR owns a monitor mute. Empty when absent; null entries and names that are not an exact physical output are dropped. An output outside `monitorOutputs` keeps its entry while its release is pending, and the next start puts its flag back. Saved here only, never in profiles, so pause/resume can restore native flags across daemon restarts |
| `auxPortEnabled` | whether the Aux mix reaches the USB Aux port; when absent, a saved `#usbaux` monitor selection turns it on once and is dropped from the selection |
| `enforcedDefaultSink` | the output held as the system default, or `@monitor`; `setEnforcedDefaults` and `setMainOutput` write it |
| `enforcedDefaultSource` | the source held as the system default |
| `appOverrides` | application identity to remembered channel |
| `appVolumes` | application identity to the playback volume `setAppVolume` saved for it, 0 to 1.5 in hundredths, up to 512 entries. An entry the daemon cannot use is dropped. Machine settings, never in a profile |
| `routeAppsByDefault` | apply name rules to applications without an explicit assignment; true when absent. False leaves them not managed. Explicit assignments still win. Machine setting, never recalled by a profile |
| `blockSize` | the quantum forced on OpenXLR's graph in frames, 256, 512 or 1024; absent leaves it to PipeWire. Another value is dropped on load. Machine setting, never recalled by a profile; [API behaviour](api.md#block-size) |
| `preserveBrowserOutputs` | leave recognized Chromium playback on its browser/desktop-selected output; false when absent. Machine setting, never recalled by a profile |
| `browserSiteChannels` | up to 128 canonical HTTP(S) origins to application channel ids for the optional [browser companion](browser-routing.md). Deleting a channel moves its defaults to the fallback application channel; unknown channels in loaded settings are discarded. Machine settings only; live tab titles, ids and sessions are not saved |
| `browserSiteVolumes` | up to 128 canonical HTTP(S) origins to the playback volume remembered for their routed tabs, 0 to 1.25 in hundredths; `setBrowserTabVolume` with `remember` writes it. Machine settings, never in a profile |
| `knownApps` | `{identity, label, channelId}` for every application seen |
| `lowCutHz` | the software low cut, 0, 80 or 120 |
| `softClipGuard` | the software ClipGuard |
| `inserts` | insert chains by `xlr1`, `xlr2`, capture channel id or `mix:<id>` |
| `eq` | the [microphone EQ](api.md#microphone-eq) of `xlr1`, `xlr2` and every capture input, on one mono port or a stereo pair, by channel id. Its `gainDb` is the whole curve's gain, 0 dB in older files |
| `noiseRemoval` | channel id to `{enabled, engine, strength}`, the microphone's [noise removal](api.md#noise-removal); a microphone absent here has it off |
| `voiceChanger` | channel id to `{enabled, voice, pitch, formant}`, the microphone's [voice changer](api.md#voice-changer); a microphone absent here has it off |
| `dryMonitors` | mix id to `true` for each monitor mix that hears the microphones [dry](api.md#dry-monitor), before their effects; a monitor mix absent here, or false, hears them processed |
| `mixEq` | mix id to `{enabled, bands, gainDb}`, the mix's [output EQ](api.md#output-eq) in the microphone EQ's shape; a mix absent here has the defaults with the EQ off, and an id that is no mix of the layout is dropped |
| `compressor` | channel id to `{enabled, threshold, ratio, attack, release, knee, makeup}`, the microphone's [compressor](api.md#compressor-and-expander) on this computer; a microphone absent here has it off |
| `expander` | channel id to `{enabled, threshold, ratio, range, attack, release, hold}`, the microphone's [expander](api.md#compressor-and-expander) on this computer; a microphone absent here has it off |
| `eqProcessing` | channel id to `device` or `software`, where that microphone's EQ runs; machine wiring, never in a profile |
| `dynamicsProcessing` | channel id to `device` or `software`, where that microphone's compressor and expander run; machine wiring, never in a profile |
| `hardwareRestore` | `"18"` and `"54"` to 32 hex digits: the first 16 bytes of that section of the Wave XLR Pro's block 0x0001 as they were before a second or third jack feed first used it. The daemon writes them back and drops the entry once no jack plays that section. Any other section or length is dropped with a note; machine wiring, never in a profile |
| `mixing` | `software` (the default) or `hardware`: where the mixes the Wave XLR Pro's jacks play are built, see [hardware mixing](api.md#hardware-mixing). Any other value is read as `software` with a note; machine wiring, never in a profile |
| `hardwarePairs` | channel id to the USB playback pair it streams on in hardware mixing: 0 to 7. Pair 5 is a channel pair like the others in the mode, where the unit builds the Aux mix itself. An entry with another pair, or a pair an earlier entry holds, is dropped with a note. Kept across restarts and layout edits; machine wiring, never in a profile |
| `hardwareSections` | feed (`monitor`, `monitor+monitor2`) to the section of the Wave XLR Pro's block 0x0001 it takes in hardware mixing: 0, 18 or 54. The Aux mix always takes section 36 and is not kept here. Checked like `hardwarePairs` |
| `hardwareEntry` | while hardware mixing runs or is being left: `{section0, section36, section0Level, jacks, offsets, outputVolume, leaving}`, what the unit held before the mode (sections 0 and 36 as 32 hex digits, byte 98) and the mode's own levels (each jack's base in dB, how far each jack was lowered on entry, which leaving gives back, and the jacks' output volume). Absent otherwise. One that does not read is dropped whole with a note; machine wiring, never in a profile |
| `mixMaximizer` | mix id to the Wave XLR Pro's maximizer amount, 1 to 100, which runs while [hardware mixing](api.md#hardware-mixing) builds the mix alone in a section. A mix absent here has it off, and an amount out of range is dropped. Never in a profile |
| `compensateMixLatency` | the latency compensation switch across mixes, see [api.md](api.md) |
| `exclusiveGroups` | exclusive channel groups, see [Exclusive groups](#exclusive-groups) |
| `ducking` | the [ducking](api.md#ducking) setup, `{enabled, keys, channels, mixes, sensitivity, amount, speed, processing}`, with one to eight `keys`; a file from before several keys holds `key`, one channel id, which loads as that one key. Absent takes the defaults, off, and the next save writes them; one without `mixes` lowers in the default monitor mix. Unknown ids are dropped and an unknown preset or processing word is reset to its default, each with a note |

The microphone `eq` tables keep their band count, from one to sixteen. The
four-band default is unchanged; a profile also retains the full table. A
supported unit runs at most four bands, with empty slots off. Larger tables
use software and leave the saved processing preference intact.

A null field or a null entry inside one is dropped and logged; so is a
non-finite number in `mixVolumes`, `levels`, `channelVolumes` or an insert's `params`. A
`monitorFeeds` entry for an output that is not selected is removed the next
time the selection is written.

## Editing while running

The UI's Edit layout button, and the commands below over the API,
edit the running graph. Adding or reordering preserves existing routes;
renaming an application channel can cause a short gap on that channel,
and deleting a virtual microphone disconnects its recorders. A command
whose ids, names or lists fail validation is refused before anything
changes. Each one is then saved before it is acknowledged, with the
whole settings object, so a fader move pending in the debounced save is
on disk with it and an earlier save error is cleared; a failed save
restores the previous layout and reports an error. A rename to the current
name also saves the pending settings, without changing any audio node.
Ordinary fader saves keep their
debounced, retried behaviour.

- `createChannel {name, icon?}` adds an application channel. Only its sink
  is loaded; it starts muted in every mix. `icon` takes the values listed
  under [Appearance](#appearance) and is saved with the channel in the same
  write; absent or empty leaves the default. The sink's sends into the mixes
  must appear within three seconds, or the sink is unloaded again and
  the command fails: a send that showed up later would carry PipeWire's
  defaults, full level and unmuted, instead of the stored fader.
- `renameChannel {channel, name}` saves the name and reloads that channel's
  playback device under it, so desktop applets show the new name at once.
  PipeWire parks the streams that were playing into it on the default
  output for the moment the sink is away, and the daemon puts them back.
  A capture channel's sink is hidden, so its name changes without a reload.
- `deleteChannel {channel}` removes an application or capture channel. Apps
  routed to it, remembered assignments included, and whatever is playing
  into its sink at that moment move to the fallback application channel
  (`system`, or the remaining application channel whose id sorts first);
  remembered website defaults move there too, in the same saved change.
  Tab-only browser choices for that channel return to Browser default;
  then its sink is unloaded, and a capture channel's links, insert hosts,
  EQ stage and session stop with it. Its insert key and its `eq` entry are removed from the saved settings. The last application channel stays.
- `createMix {name, kind?, icon?}` adds a user mix after the existing ones,
  ahead of Aux, with `icon` as `createChannel` takes it. Without `kind`, or with `kind: "virtualMic"`, it is a virtual
  microphone. With `kind: "monitor"` it is a monitor mix: one sink and no
  capture device, for an output to follow. Its master is the sink's own
  volume, so desktop volume controls move it and it goes to 150% like
  Monitor A and Monitor B. The channel sinks feed the mix sinks by name
  pattern, so every channel grows a send into the new mix by itself, muted
  before a virtual microphone's capture device is published. If a
  channel's send has not appeared within three seconds the mix is removed
  again and the command fails, for the same reason. Creating a monitor
  never changes an existing output's feed: an implicit feed is saved explicitly
  if the new monitor would become the default. A saved feed naming a removed
  mix keeps its surviving mixes or fallback when that id is created again.
  Removed built-in monitor ids
  remain reserved when generating a new mix id. A monitor created while
  monitoring is paused also starts with its master muted, so resuming keeps
  the listening selection from before the pause.
- `renameMix {mix, name}` changes the name of a user mix in OpenXLR only.
  Reloading its sink or capture device would drop every app using it onto
  another device, so the PipeWire description keeps the old name until the
  daemon restarts; the state carries `renamedSinceStart` and the UI
  shows a restart hint.
- `deleteMix {mix}` removes a user mix with its sends and inserts, and a
  virtual microphone's capture device with it; anything recording from that
  device loses it. Outputs listening to the mix keep the other mixes in
  their feed, or return to the default monitor mix if none remain. The last monitor mix
  cannot be deleted. An
  enforced default source that was this microphone, or an enforced default
  sink that was this mix, is cleared, and the desktop chooses the default.
  All of that is part of the saved deletion and rolls back with it when
  saving fails.
- `setExclusiveGroup {group?, name, channels}` creates an exclusive group
  when `group` is absent, or replaces the name and members of a known one.
  `deleteExclusiveGroup {group}` removes one and leaves every send's mute
  as it is. See [Exclusive groups](#exclusive-groups).
- `setLayoutOrder {channels, mixes}` reorders the editable ids. Supply every
  application and capture channel id and every monitor or virtual microphone
  mix id exactly once; only hardware inputs and Aux keep their positions. No node
  changes. The UI applies the published order to channel tiles, mix
  controls and send rows while retaining the existing controls and their
  values. The layout editor's arrows, a tile dragged in the UI's
  Arrange mode and Ctrl+Left/Right in the terminal mixer all send this
  command with both complete lists; a drag places the item before or
  after the tile it was dropped on.
- `setLayoutAppearance {channel | mix | output, appearance}` replaces one
  item's `icon`, `colour` and `hidden` as described under
  [Appearance](#appearance), hardware inputs and Monitor A/B and Aux
  included; `output` is `phones1` or `phones2`. No node changes.

Every edit keeps the [ducking](api.md#ducking) setup in step in the same
save: a deleted channel leaves `ducking.channels`, a deleted mix leaves
`ducking.mixes`, and a deleted key leaves `ducking.keys`; deleting the last
key turns ducking off and resets the keys to `xlr1`. A new channel or mix
is not added to the setup; a new
channel starts muted in every mix anyway. A rename keeps the id, so the
setup is unchanged.

The [soundboard](api.md#soundboard) plays its clips into the application
channel with the id `sfx`, so SFX's fader, mutes and sends carry them.
Renaming SFX keeps the board working, since the id stays; hiding it keeps
its audio, so the clips still play; reordering changes nothing. Deleting it
stops the soundboard's player and unlinks it from the graph, turns the
board off and leaves `mixer.soundboard.channel` null with a sentence in its
`error`. `setSoundboard {enabled: true}` then creates an application channel
named SFX, whose id is `sfx`, muted in every mix like any created channel,
and links the player into it. An application channel that already has the
id `sfx` is used as it is; a capture input with that id is not, and turning
the board on is refused with a sentence. Deleting SFX
removes it from `ducking.channels` like any channel, and recreating it does
not add it back. The board's library is `soundboard.json` beside
`mixer.json`, and its clips are copied into
`$XDG_DATA_HOME/openxlr/soundboard/` (default
`~/.local/share/openxlr/soundboard/`); neither is part of this file or of a
profile.

Every added channel or mix costs pipewire-pulse a few dozen open files;
the daemon refuses an addition the server has no room for, and the packages
raise the server's limit ([manual: open-file limit](manual.md#open-files)).

Ids are generated from names: lowercase letters and digits with hyphens,
starting with a letter, at most 28 characters, made unique against the
existing ids and the reserved ones with a numeric suffix (`-2`, `-3`). A
name that leaves nothing usable becomes `channel` or `mix`, and one that
starts with a digit gets that word in front. An id never changes
afterwards, so node names, profiles and Stream Deck keys survive a rename.

Other manual changes, including external PipeWire descriptions, take effect
at startup.

## Capture inputs

`createCaptureChannel {name, source, capturePair, captureMonoChannel}` adds
a channel from an external PipeWire capture source. `source` is its exact
`node.name`, at most 256 printable characters. `capturePair` is a zero-based
stereo pair from 0 to 31 and defaults to 0. Mono sources feed both sides.
Optional `captureMonoChannel`, 0 to 63 and only with pair 0, takes that one
port of a multichannel source and feeds it to both sides; the third port is
the Wave XLR Pro's second microphone. A missing pair or port stays silent.
The source must be present in the daemon's `devices` list when creating the
channel. After creating a source externally, wait for the daemon to list it;
separate PipeWire registry subscriptions can observe its arrival at different
times. OpenXLR's own devices and sink monitor sources are not capture inputs,
to avoid direct feedback: a name starting with `OpenXLR` or ending in
`.monitor` is refused.

Capture channels share the editable-channel limit of 32. They start muted in
all mixes. Their hidden combine sink supports the existing sends, faders,
meters and scene recall. They are excluded from application-routing choices.
At least one application channel must remain; restoring a layout containing
only capture inputs reserves a slot for a System application channel. Its
application identity is retained even if a discarded capture entry had the
same id and display name.

Bindings are stored in `userChannels`, for example
`{"id":"second-mic","name":"Second microphone","captureSource":"alsa_input.usb-headset","capturePair":0}`.
An entry may also carry `captureMonoChannel`, `captureUnit` and
`captureOwnClock`.
`captureUnit` is null, an instance id such as `0fd9:0070@0123456789abcdef`,
or a bare model id such as `0fd9:0070`, validated by `SourceBinding.IsUnitId`.
The daemon writes it when creating a capture on a node marked with
`devices[].drivenUnit`. An existing capture gets it once, when its exact
source is first seen on an attached supported unit, and the layout is saved.
It is reported as the channel's `binding.unit`, not a separate state field.
An entry without `captureSource` is an application channel, as in older
files; one that carries a `capturePair` other than 0, `captureMonoChannel`
or `captureUnit` without a source is dropped.
Invalid capture bindings are discarded, not converted into application channels.
The binding belongs to the layout, not a profile. Rename, reorder and delete
use the existing channel commands. Renaming leaves the capture graph running.

`setCaptureSource {channel, source, capturePair?, captureMonoChannel?}` changes
that channel's source or ports in place. It accepts only a capture input id,
with the same source and port limits as creation, and may name an offline
source. An omitted pair is 0; an omitted mono port selects a stereo pair.
The channel keeps its id, name, send levels, channel volume, insert chain,
exclusive group and appearance. All its monitor-kind sends are muted; other
send mutes stay as they were. Sound Check on this channel ends with a reason.
A change between mono and stereo is refused while the chain holds any insert,
even a bypassed or unavailable one. Remove those inserts first. An empty
pair-0 chain on a one-channel source follows the existing mono migration.
Changing ports on the same source also rewires and mutes the monitor sends.
Submitting an unchanged binding only saves it, as does one whose only change
is a newly learned unit; neither mutes anything.

The command writes the existing `captureSource`, `capturePair`,
`captureMonoChannel` and `captureUnit` fields, without adding layout or state
fields. A selected source belonging to an attached supported unit records
that unit. A different source clears the previous unit when no new unit is
known; first sight can learn it later. Selecting the same saved source while
its unit is absent keeps the remembered unit. The state reports the result in
`binding`, `microphone`, `chainWidth` and the existing connection fields.
The binding and monitor mutes are saved before the graph changes. A failed
save restores both and leaves any Sound Check take running. Rebinding rebuilds
only this input's route and keeps the combine and its sends; a running plugin
editor may close when its chain restarts. Profiles never restore this wiring.

`setCaptureGain {channel, value}` sets a capture input's gain in dB: the
volume of its source, which the audio server keeps, so nothing is added to
the layout or a profile. The state reports it in the channel's
`captureGain`, on a source that OpenXLR does not drive; a capture input on
a Wave unit has the unit's gain instead
([api.md](api.md#capture-input-gain)). `setCaptureMuted {channel, value}`
and `toggleCaptureMuted {channel}` set and flip the same source's own mute,
which the state reports as `captureGain.muted`. Neither is saved.

`setCaptureOwnClock {channel, value}` puts a capture input's device on a
clock of its own, carried into the mixer by a clock bridge, or with `false`
back on the mixer's clock ([api.md](api.md#own-clock)). It is saved in the
entry as `captureOwnClock: true`, written only while on. A profile keeps
it as well, and recalling one sets it and saves the entry. The command
saves before it rewires the input; a failed save changes nothing. The
state reports it in the channel's `ownClock`.

Disconnected sources retain their exact binding and faders. They reconnect
when that node and pair return. With `captureUnit`, a missing exact name
follows the one source on that unit's card with the selected port, through
profile changes and replugging. More than one source on the card is never
guessed at, nor are attached units sharing an indistinguishable model id.
The saved name, chain, sends and channel id stay unchanged.
While two nodes share the source's name the channel stays silent with a
warning, until the name is unique again.
Both sides of the channel must connect before the input reports connected.
If only one link succeeds, it is removed and the next sweep retries the
whole connection, including the two links used for a mono source.

`setWaveInterfaceEnabled {device, value: false, keepChannels: true}` leaves
the unit's capture channels and chains in the layout. Without `keepChannels`,
or with false, it deletes them through `deleteChannel`. The saved unit id
finds them even while the unit is unplugged; older entries without it use
unambiguous source fragments.

Multiple interfaces can therefore supply audio simultaneously, independently
of the interface selected for hardware controls. Hardware controls still
target their unit. The software low cut and ClipGuard stay on the XLR
strips.
Application channels host a stereo insert chain through the API, with
`chainWidth: 2` ([api.md](api.md#application-channel-chains)).
Capture inputs host their own insert chains through the API. A binding with
`captureMonoChannel` has `microphone: true` and `chainWidth: 1`; a pair has
`microphone: false` and `chainWidth: 2`, even while disconnected. Every
capture input also has the microphone EQ, on a mono stage or a stereo one,
which runs in software ahead of its inserts and is saved in `mixer.json`
under `eq` by its channel id, like XLR 1's
([api.md](api.md#eq-on-capture-inputs)).

The daemon moves a pair-0 capture input with no mono port to
`captureMonoChannel: 0` when its source reports `audio.channels: 1` and its
saved insert list is empty. It logs the change and saves it in
`mixer.json`. Existing links stay in place, since a lone source port already
feeds both sides. Missing sources, unknown channel counts, other pairs and
nonempty chains, including bypassed inserts, keep their binding and width.

An active chain uses `OpenXLR_lc_<id>_<generation>_in/_out` before the
existing combine. Without active inserts, no node is added. The new route
is connected before the old one stops. Each chained channel owns and heals
its links independently; the direct-feed healer handles unchained channels.
A source going away stops its chain, and its return rebuilds it. Load errors
leave the direct feed playing. Three host failures within five minutes leave
that channel on its direct feed with the reason on its inserts.

The settings loader checks insert keys against the restored layout. It
keeps XLR 1, XLR 2, known mixes and capture channels, and drops and logs any
other key. An insert whose plugin does not fit the width stays saved and
reports an error. Profiles
include capture chains, with an empty list for every input that has none;
a profile missing a capture key leaves that chain alone. Deleting a capture
input stops its chain after the removal is saved. Saved profiles retain the
key, so recreating the same id can restore it on recall.

## Exclusive groups

An exclusive group is a named list of channels of which only one is heard.
`exclusiveGroups` holds them:

```json
"exclusiveGroups": [
  {"id": "microphones", "name": "Microphones", "channels": ["xlr1", "headset"]}
]
```

A member is open while any of its sends is unmuted. Unmuting a member's send
in any mix mutes every send of the other members, in every mix, before the
new send opens; send levels do not change. If one of those mutes cannot be
written yet, the new send stays silent until it has been. Muting the open
member leaves the whole group muted.

A group has 2 to 36 distinct members, any channels, hardware inputs
included, and a channel is in one group at most. At most 16 groups are
restored. The id follows the channel id rules and is generated from the
name the same way, with `group` as the fallback word; the member order is
the order `cycleExclusiveGroup` steps through. An entry that breaks these
rules is dropped and logged, a member whose channel no longer exists is
removed, and a group left with fewer than two members is removed too.
Deleting a channel takes it out of its group the same way.

The daemon never picks a member for you. If more than one member is open
when a group is saved, when the settings file is read or when a profile is
recalled, it mutes every member of that group. Profiles store the send
mutes and not the groups, so a profile recalls into the groups that exist.

On a Wave XLR Pro, XLR 1 in a group does not use the interface's
zero-latency path to the headphone jacks. That path bypasses the mixer, so
the group could not mute it; the microphone reaches the jacks through its
Monitor send instead, with the latency of the PipeWire graph.

## Output feeds

`monitorFeeds` records the mixes included in each selected output, as one mix
id or several joined with `+`. Every mix in a feed reaches the output at
unity, as a direct port link from the mix; a blend at other levels is a mix
of its own, with the sends set there. An output without an entry, or with
an empty or unknown one, hears the default monitor mix: `monitor` when it
exists, otherwise the monitor whose id sorts first. Display order never changes
this default, which the state reports as `defaultMonitorMix`. Creating a monitor
whose id sorts earlier keeps existing fallback outputs on their previous monitor
by saving that feed explicitly, including outputs with stale unknown feed ids.
A profile saves the feed of every selected output, the default ones included,
so recalling it after the default changed keeps each output on its saved mixes.
Deleting a mix drops it from every feed. The jacks of one interface share a return bus, so they
are written with one feed.

`outputRoutes`, the per-route level list that 0.1.40 and 0.1.41 wrote, is
ignored on read, in this file and in profiles.

If a channel or mix deletion cannot be saved, its previous routing settings
and any pending volume or mute writes are restored together. The normal
reconciliation keeps retrying those writes when PipeWire becomes available.
