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
```

It ends with 0 when all is well, 1 when a board has errors, got worse, or an edit could not be done, and 2 when it was called
wrongly. `--json` gives the result as JSON. `--each 50` lists up to 50 of anything instead of 12.

## Work in this order

1. `check` the board as you got it. Keep the file: every later version is held against it.
2. `show` the nets and parts you are going to touch, for their places.
3. Write a short list of edits, `try` it, read the notes, change the list. Ten edits you understand are better than a hundred.
4. `apply` it to a new file. Go on from that one.
5. At the end `check --against` the first file, and let the program the board belongs to run its own design rule check. What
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

`eda-layout ops` lists every edit with its fields:

| For | Edits |
|-----|-------|
| Parts | `move`, `beside`, `padAt`, `moveGroup`, `copyChannel` |
| Copper by hand | `track`, `via`, `moveVia`, `delete`, `deadEnds` |
| Copper worked out | `route`, `repair`, `fanOut`, `stitch`, `returnVias`, `tune` |
| Zones | `zone`, `changeZone`, `deleteZone`, `pour` |
| Nets and rules | `padNet`, `rule`, `addRule`, `removeRule` |

Changing a part's footprint needs a library and is not among them.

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
would need. Its notes give each net's length before, after and wanted, and why one could not be brought there.
