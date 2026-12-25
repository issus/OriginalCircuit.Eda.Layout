# Checking and editing a board from the command line

`eda-layout` checks a board and edits it from a list. You write what is to be done, try it, read what it made better and worse,
and save the board only when it is right. No code is needed.

## The tool

```
dotnet build -c Release tools/OriginalCircuit.Eda.Layout.Cli --artifacts-path ~/eda-layout      # a folder of your own
alias eda-layout=~/eda-layout/bin/OriginalCircuit.Eda.Layout.Cli/release/eda-layout

eda-layout check Board.PcbDoc                                   # what is wrong with it
eda-layout try Board.PcbDoc edits.json                          # what the edits would do; saves nothing
eda-layout apply Board.PcbDoc edits.json --out Board-2.PcbDoc   # does them, and saves if nothing is worse
eda-layout check Board-2.PcbDoc --against Board.PcbDoc          # what differs between two boards
eda-layout show Board.PcbDoc --part U3                          # where things are
eda-layout review Board-2.PcbDoc                                # how well it is routed, beyond the rules
eda-layout draw Board-2.PcbDoc --out pictures                   # what it looks like: all of it, and each layer with its zones
eda-layout plan Board.PcbDoc --afresh                           # where nets would run, and where there is no room
```

It opens Altium boards (`.PcbDoc`) and projects (`.PrjPcb`), and needs AltiumSharp beside this repository to be built: see
[Building](../../README.md#building). It ends with 0 when all is well, 1 when a board has errors, got worse, or an edit could not be done, and 2 when it was called wrongly.
[Commands](commands.md) has all of them, with their options and the JSON they give.

## Work in this order

1. `check` the board as you got it. Keep the file: every later version is held against it.
2. `show` the nets and parts you are going to touch, for their places.
3. Write a short list of edits, `try` it, read the notes, change the list. Ten edits you understand are better than a hundred.
4. `apply` it to a new file. Go on from that one.
5. At the end `check --against` the first file, look at its pictures (`draw`), and let the program the board belongs to run its own design rule check. What
   `eda-layout` does not look at is listed under "Not checked".

For a whole board, from schematics to finished copper, see [Laying out a board](laying-out-a-board.md).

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
  nothing is saved.
- A misspelt field is a mistake, not something passed over: "Edit 1 (via) has no field "nett"; it has at, net?, diameter?, hole?, fit?".
- Every edit may have a `"note"`: why it is there. It does nothing. Comments (`// …`) and a comma after the last entry are allowed.

[Edits](edits.md) has every edit with its fields; `eda-layout ops` lists them in short:

| For | Edits |
|-----|-------|
| Parts | `move`, `beside`, `padAt`, `moveGroup`, `copyChannel`, `place` |
| Copper by hand | `track`, `via`, `moveVia`, `delete`, `unroute`, `deadEnds` |
| Copper worked out | `power`, `keepOut`, `route`, `bus`, `repair`, `fanOut`, `stitch`, `fence`, `round`, `returnVias`, `tune`, `finish` |
| Zones | `zone`, `changeZone`, `deleteZone`, `pour` |
| Nets and rules | `padNet`, `rules`, `rule`, `addRule`, `removeRule` |

Changing a part's footprint, adding a part, locking one, and changing the outline or the stackup are not among them: the board's own program does that.

### How values are written

| Value | Written as |
|-------|------------|
| A place | `[x, y]` in millimetres from the board's origin, as its own program shows them, or a pad: `"U3.7"` |
| An area | `[x1, y1, x2, y2]`, two corners, or a list of three places or more |
| Directions | As on the board seen from the top, for parts on the bottom too: y goes up, angles are degrees counterclockwise |
| Nets | `"SPI_CLK"`, `"SPI_*"`, `"class:DDR"`, or a list of these |
| Parts | `"C12"`, `"C1*"`, `"channel:DRV1"`, or a list of these |
| Layers | A name as the board has it, a number, `"top"` or `"bottom"`, or a list |
| Lengths | Millimetres. Delays are picoseconds, angles degrees, times seconds |
| A width or a gap in a rule | One number for exactly that, or `[least, usual, most]` |
| A choice | Any case: `"lastResort"`, `"LastResort"` |

### What a list can say beside its edits

A list may be an object, with the edits in `"edits"`:

```json
{
  "loads": { "IC5.VDD": 0.5, "J3": 2 },
  "currents": { "5V": 3 },
  "layerUses": { "L2": "ground", "L3": "highSpeed", "L4": "power" },
  "edits": [ { "do": "power" }, { "do": "route" } ]
}
```

| Field | What it says |
|-------|--------------|
| `edits` | The edits. Needed |
| `loads` | What parts draw, in amperes, where the schematics do not state it: a part, or a pin of it by name or number. Needs `--project` |
| `currents` | A current in amperes for a net, asked of the way to each of its parts. See [Currents](rules-and-currents.md#currents) for why `loads` is better |
| `layerUses` | What layers are for: `signal`, `highSpeed`, `ground` or `power`. Left out, it is read from the layers' names and what fills them |
| `pour` | `false` leaves out the pour at the end of the list. `route`, `deadEnds` and `pour` pour what they need all the same |

`loads` and `currents` make `power`, `fanOut` and `route` lay copper wide enough, as far as there is room; the check at the end tells where there was not.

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

| It says | That means | `apply` |
|---------|------------|---------|
| Better | Fewer problems of some kind, more of none | saves |
| Same | As many of each kind | saves |
| Worse | More of some kind, fewer of none | saves only with `--anyway` |
| Mixed | Fewer of one kind, more of another | saves only with `--anyway` |

**The verdict counts problems, and nothing else.** A ground that lost most of its copper, a clock that got twice as long or a pair on another layer is no problem to it. So read
"Pours with other copper" and the lengths under "Nets with other tracks or vias" as well, and look at the pictures.

`--anyway` is for a step on the way, such as taking a net up to route it by hand in the next list. It does not save a list that was not finished.

## Zones

Zones that flow round copper you changed are poured again at the end, and no others. Two things look at poured copper, so pour
before them if you changed something: `deadEnds` does so itself, since a track may end on a pour; put a `pour` before a `stitch`.

## Moving parts

A moved part leaves its tracks behind. Follow it with `repair`, which leads what now clashes round it, and with `route` for the part's own nets, or
`delete` and `route` those. `moveGroup` takes the tracks and vias that join only the parts of the group along.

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

## Mistakes that are easily made

| Mistake | What happens | Do this |
|---------|--------------|---------|
| Going on from the first file after `apply` | The edits of the step before are lost | Go on from the file `--out` named |
| Going by the verdict alone | "Better" with a ground that has lost its copper | Read what changed in nets and pours, and look at the layers |
| Reading "all is joined" as done | Problems of other kinds go unseen | Read the whole report, `review`, and the pictures |
| Raising `--each` never | "… and 31 more" hides what matters | `--each 200`, or `--json` |
| Changing a rule to make an error go | The board cannot be made, or does not work | Change the copper. A rule is changed only when the limit itself is wrong |
| Leaving `--project` out | Capacitors, loops and currents are not known; `rules` and `loads` fail | Give it with `try`, `apply`, `check` and `plan` |
| Tuning before the last routing | Lengths change again | `tune` and `finish` come last |
| Taking a place from a picture by eye | A pad is missed by a tenth | Take it from `show`, or name the pad |
| `unroute` without `nets` for a small change | All routing done by hand is gone | Name the nets, or use `repair` |
