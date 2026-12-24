# Checking and editing a board from the command line

`eda-layout` checks a board and edits it from a list. You write what is to be done, try it, read what it made better and worse,
and save the board only when it is right. No code is needed.

```
dotnet build -c Release tools/OriginalCircuit.Eda.Layout.Cli --artifacts-path ~/eda-layout      # a folder of your own
alias eda-layout=~/eda-layout/bin/OriginalCircuit.Eda.Layout.Cli/release/eda-layout

eda-layout check Board.PcbDoc                                   # what is wrong with it
eda-layout try Board.PcbDoc edits.json                          # what the edits would do; saves nothing
eda-layout apply Board.PcbDoc edits.json --out Board-2.PcbDoc   # does them, and saves if nothing is worse
eda-layout check Board-2.PcbDoc --against Board.PcbDoc          # what differs between two boards
eda-layout review Board-2.PcbDoc                                # how well it is routed, beyond the rules
eda-layout draw Board-2.PcbDoc --out pictures                   # what it looks like: all of it, and each layer with its zones
eda-layout plan Board.PcbDoc --afresh                           # where nets would run, and where there is no room
eda-layout intent Board.PrjPcb                                  # what the schematics tell of how parts belong together
eda-layout rules Board.PcbDoc --project Board.PrjPcb            # the design rules its schematics ask for and it lacks
eda-layout currents Board.PrjPcb                                # what flows in its supplies, and what parts have not said they draw
```

It ends with 0 when all is well, 1 when a board has errors, got worse, or an edit could not be done, and 2 when it was called
wrongly. `--json` gives the result as JSON. `--each 50` lists up to 50 of anything instead of 12.

## Work in this order

1. `check` the board as you got it. Keep the file: every later version is held against it.
2. `show` the nets and parts you are going to touch, for their places.
3. Write a short list of edits, `try` it, read the notes, change the list. Ten edits you understand are better than a hundred.
4. `apply` it to a new file. Go on from that one.
5. At the end `check --against` the first file, look at its pictures (`draw`), and let the program the board belongs to run its own design rule check. What
   `eda-layout` does not look at is listed under "Not checked".

## A list of edits

```json
[
  { "do": "move", "part": "C12", "to": [42.5, 18.0], "rotation": 90, "fit": 1 },
  { "do": "delete", "nets": ["SPI_CLK", "SPI_MOSI"] },
  { "do": "via", "at": [40.2, 19.1], "net": "GND", "fit": 0.5 },
  { "do": "moveVia", "at": [38.0, 21.5], "by": [0.1, 0], "note": "room for SPI_CLK" },
  { "do": "track", "points": ["U3.7", [41, 20], "R8.1"], "layer": "top" },
  { "do": "route", "nets": "SPI_*", "seconds": 60 }
]
```

- Edits are done one after another; each sees what the ones before it did. The first that cannot be done stops the list, and
  nothing is saved. A misspelt field is a mistake, not something passed over.
- Places are `[x, y]` in millimetres from the board's origin, as its own program shows them, or a pad, `"U3.7"`. An area is
  `[x1, y1, x2, y2]` or a list of places. Way round and sign are as on the board seen from the top: y goes up, angles go
  counterclockwise.
- Nets are a name, `"SPI_*"`, `"class:DDR"` or a list. Parts are a name, `"C1*"`, `"channel:DRV1"` or a list. Layers go by name,
  number, `"top"` or `"bottom"`.
- `{"edits": [...], "currents": {"5V": 3}, "pour": false}` also checks that 5V can carry 3 A, and leaves the zones as they are.
  `power` and `route` make its copper as wide, and its vias as large or as many, as the 3 A ask and there is room for; the check tells
  where there was not. Give what the largest single load draws, not the sum: it is asked of the way to each part. Better, let the parts
  state what they draw (see Currents), and use this for what no part tells.
- `"loads": {"IC5.VDD": 0.5, "J3": 2}` beside them gives what parts draw where the schematics do not state it.
- `"layerUses": {"L2": "ground", "L3": "highSpeed", "L4": "power"}` beside them says what layers are for: `signal`, `highSpeed`,
  `ground` or `power`. Left out, it is read from the layers' names and what fills them.

`eda-layout ops` lists every edit with its fields:

| For | Edits |
|-----|-------|
| Parts | `move`, `beside`, `padAt`, `moveGroup`, `copyChannel`, `place` |
| Copper by hand | `track`, `via`, `moveVia`, `delete`, `unroute`, `deadEnds` |
| Copper worked out | `power`, `route`, `bus`, `repair`, `fanOut`, `stitch`, `fence`, `round`, `returnVias`, `tune`, `finish` |
| Zones | `zone`, `changeZone`, `deleteZone`, `pour` |
| Nets and rules | `padNet`, `rules`, `rule`, `addRule`, `removeRule` |

Changing a part's footprint needs a library and is not among them.

## A whole board

To lay a board out from its schematics, give the project, and let each step find what the one before it left:

```json
{
  "loads": { "IC1.VDD": 0.8, "J4": 6 },
  "layerUses": { "L2": "ground", "L5": "ground" },
  "edits": [
    { "do": "rules", "volts": { "VBATT": 50 } },
    { "do": "place" },
    { "do": "power" },
    { "do": "route", "seconds": 300, "finish": true },
    { "do": "deadEnds" }
  ]
}
```
```
eda-layout apply Board.PcbDoc whole.json --project Board.PrjPcb --out Board-2.PcbDoc
eda-layout review Board-2.PcbDoc
eda-layout draw Board-2.PcbDoc --out pictures
```

- **`rules`** comes first, as all that follows goes by the design rules (see Design rules).
- **`place`** comes before routing. The schematics tell which capacitor is for which pin, and what makes up a converter; the small parts
  that stand far from their pins go to them, and others are nudged, turned or swapped where the routing planned for the whole board gets
  shorter by it. A locked part stays, and so do connectors, buttons and test points unless named. Lock what has to be where it is.
- **`power`** gives layers of ground their copper, divides layers of supplies, and covers the loops of converters and motor drives with
  areas instead of tracks. A board that has zones keeps them unless `"replace": true`.
- **`route`** does what is fast first and brings supplies down to their layers. `"viaInPad": "freely"` is for boards made with vias
  filled and capped: a note says how many of them there are, as the board file itself does not tell the maker.
- **`finish`** puts ground vias beside fast signals that change layers, then matches lengths.
- A board that is routed already is taken up first: put `{ "do": "unroute" }` before `place`, and `"replace": true` in `power`. To
  change a part of it only, do not: name the nets in `route` with `"replace": true`.

"All is joined" does not say that it is good. Read all of the report, run `review`, and look at the pictures of every layer, beside those of
the board you began with. Look for supplies on thin tracks, ground cut by what crosses it, fast nets with no way for their current to return,
islands of copper that do nothing, and detours. Then look closer where it matters:

```
eda-layout draw Board-2.PcbDoc --out usb.png --area 8,6,26,20 --net "USB_*" --problems
```

`--area` is in the same millimetres as an edit's places, and the picture has them along its edges. `--net` dims all other nets, `--problems`
marks what `check` finds.

A net of the mains, or any other that has to stay away from the rest for people's safety, needs a clearance rule of its own (`addRule`), given
by a person, before it is routed. Nor does the tool know whether an antenna, a filter or a coupler still does what it was drawn for.

`review` tells of pairs that part, vias that could be spared, fast tracks without copper beneath, layer changes without a ground via,
groups spread over many layers, supply areas cut by tracks, and places where a supply is much narrower than elsewhere.

`plan` takes seconds where routing takes minutes. Where it says that more tracks want through than fit, move parts there or give the board
more layers; no router will do it.

## Design rules

`rules` reads from the schematics what the board has to keep, and gives it to the board as design rules, so that the router, `check` and the
board's own program all hold it to the same. Look first, then make them the first edit of a list:

```
eda-layout rules Board.PcbDoc --project Board.PrjPcb --volts VBATT=50 --parts J5=USB3,IC2=none
```
```json
[{ "do": "rules", "volts": { "VBATT": 50 }, "parts": { "J5": "USB3", "IC2": "none" } }]
```

- **Voltages** come from voltage directives on nets and from names such as `3V3`. Nets above 30 V get the clearances of IPC-2221 where the board
  keeps less. Give the ones it asks about: with `volts`, or better, by a directive in the schematic, where they stay.
- **Interfaces** (DDR, HDMI, USB, Ethernet, PCIe, MIPI, LVDS, SD and others) are told by the names of pins. They get their pairs, impedances,
  matched and greatest lengths, layers and return paths. `parts` says what a part's pins do not.
- **"To settle"** lists what a person has to answer: a voltage that is not told, a rule of the board that asks something else than the
  interface, a net its group's rule leaves out, a pair that is crossed. Pass these on; do not guess them.
- Every limit says where it is from. Where that is "general practice", or a guide for another chip, look into the guide of the chip that is
  there and give its figures with `library`: `[{"name": "DDR3", "limits": {"single": {"ohms": 45, "from": "the guide"}}}]`.
- Rules the board has stay as they are. On a board that is routed already, new rules can find much that was not looked at before: that is
  not worse copper.

## Currents

```
eda-layout currents Board.PrjPcb                                          # what is known, and what is not told
eda-layout currents Board.PrjPcb --loads IC5.VDD=0.5,J3=2 --volts VIN=12  # trying figures
eda-layout check Board.PcbDoc --project Board.PrjPcb                      # whether the copper can carry it
```

A current is stated on the part that draws it, never on a net, as each branch only needs copper for what is behind it. In the schematic, or in
the library, give the part a parameter: `Current` = `250mA` when it has one supply, or `Current VDDIO` = `80mA` with the name of the pin or the
net. What regulators and ferrites carry follows from that. At a regulator, `Current 3V3` = `2A` says what the supply is made for. At a
motor's connector `Current` is that of a phase.

- What parts have not stated is listed under "To settle". Take it from their data sheets, the largest there is in this use, or ask; a figure that is
  guessed has to be said to be one.
- With `--project`, `try` and `apply` go by the same: `power`, `fanOut` and `route` make each branch as wide as its share asks, and the check tells
  where one is too narrow: "3V3 is to bring 2 A from L4 to IC7, and 1.4 A go through a neck 0.4 mm wide".
- Capacities are by IPC-2221 for a rise of 10 K, which is cautious for inner layers. The way back through ground is not looked at: see to that
  yourself where currents are large.

## What an edit tells

An edit by hand is done even where it breaks a rule, since the next one may put that right. The notes say what it is now too near,
by how much, under which rule, and where there would be room:

```
1. moveVia: SPI_CLK from (38, 21.5) to (38.1, 21.5), with the ends of 2 tracks
   - at (38.1, 21.5) it is 0.04 mm from track (3V3) on Bottom Layer, not 0.1 (Clearance)
   - the nearest place that is clear is (38.04, 21.5)
```

With `"fit": 0.5` a via (or a part) takes the nearest clear place within 0.5 mm instead, and the edit fails when there is none.

After the edits comes what changed: problems that are new and gone, the nets whose tracks or vias are not as they were (all others
are exactly the same), their length and delay before and after with how far each is short of its matched group, the parts moved and
the pours with other copper.

"Better" means fewer problems of some kind and more of none; `apply` saves that, or no change. When it is "worse" or "mixed" it saves only with `--anyway`:
for a step on the way, such as taking a net up to route it by hand in the next list.

## Zones

Zones that flow round copper you changed are poured again at the end, and no others. Two things look at poured copper, so pour
before them if you changed something: `deadEnds` does so itself, since a track may end on a pour; put a `pour` before a `stitch`.

## Moving parts

A moved part leaves its tracks behind. Follow it with `repair`, which takes up what now clashes and routes those nets again, or
`delete` and `route` its nets. `moveGroup` takes the tracks and vias that join only the parts of the group along.

## Copying a channel

When a sheet of the schematic is on the board several times, lay one out and copy it:

```
eda-layout channels Board.PcbDoc
```
```json
[
  { "do": "copyChannel", "from": "DRV1", "to": ["DRV2", "DRV3"] },
  { "do": "route" }
]
```

- Parts are matched by their place in the schematic, not by their names. Each copy is laid out round the part with the most pads
  (`"anchor"` names another), which stays where it is unless `"at": {"DRV2": [60, 20]}` says where it goes.
- Copied are the parts' places, the tracks, arcs and vias within the channel and its local zones, each on the copy's own nets.
  Nets shared by all channels, such as ground, stay shared.
- What leads out of the channel is not copied, as it goes elsewhere for each: the notes list those nets, to be routed.
- What was in the copy and differs is taken up. The notes say what moved and by how far, what has no counterpart, and what the
  copy would hit at its new place.
- Try it first with `"routing": false` to see only what the parts would do.

## Matching lengths

`{"do": "tune"}` lengthens nets and pairs until every matched length rule is kept. Do it last: tuned tracks take up the room others
would need. Its notes give each net's length before, after and wanted, and why one could not be brought there. Where many are short for
want of room, plan for it: a longer way for the shortest nets, or parts farther apart.

## High frequencies

```json
[
  { "do": "route", "nets": "RF_*", "layers": "top", "viaCost": 20 },
  { "do": "round", "nets": "RF_*" },
  { "do": "fence", "nets": "RF_*", "net": "GND", "frequency": 10 }
]
```

Route them before anything else, on one layer and over whole ground. `round` makes arcs of the corners; `fence` sets ground vias along
both sides, close enough for the frequency in GHz. `bus` keeps nets that go the same way side by side, along a `path` you may give.
