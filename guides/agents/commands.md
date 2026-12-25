# Commands

Every command of `eda-layout`, its options, and what comes back. How to work with them is in
[Checking and editing from the command line](editing-boards.md). `eda-layout` by itself prints a short form of this.

| Command | What it does | Changes a file |
|---------|--------------|----------------|
| [`check`](#check) | What is wrong with a board, or what has changed since another | no |
| [`try`](#try-and-apply) | What a list of edits would do | no |
| [`apply`](#try-and-apply) | Does it, and saves the board | writes `--out` |
| [`review`](#review) | How well it is routed, beyond the rules | no |
| [`plan`](#plan) | Where nets would run, and where there is no room | no |
| [`show`](#show) | What is on a net, at a part, in an area or at a place | no |
| [`draw`](#draw) | Pictures | writes `--out` |
| [`channels`](#channels) | What is on the board several times | no |
| [`intent`](#intent) | What the schematics tell of how parts belong together | no |
| [`rules`](#rules) | The design rules the schematics ask for and the board lacks | no |
| [`currents`](#currents) | What flows in the supplies | no |
| [`ops`](#ops) | The edits there are | no |

## What is the same for all

- **Exit codes**: 0 when all is well. 1 when a board has errors, got worse, or an edit could not be done, and when `show` finds nothing. 2 when it was called wrongly, or a file
  cannot be read; the reason is on standard error.
- **`--json`** gives the result as JSON on standard output (not for `draw`). Remarks on the file itself go to standard error.
- **`--each <n>`** is how many of anything the text lists: 12 when not given. It ends with "… and 31 more" where there are more. JSON
  is always complete, and `show`, `channels`, `draw` and `ops` do not take it: they list all.
- **Lists of figures** are written `NAME=number,NAME=number`, without spaces: `--loads IC5.VDD=0.5,J3=2`.
- **Places** are `x,y` in millimetres from the board's origin; areas `x1,y1,x2,y2`.
- In JSON lengths are millimetres, delays picoseconds, currents amperes, places `[x, y]`. Names of kinds begin with a small letter as values (`"clearance"`), and with a capital as keys of
  `counts` (`"Clearance"`). A field with nothing to say may be left out.

## check

```
eda-layout check Board.PcbDoc
eda-layout check Board-2.PcbDoc --against Board.PcbDoc
eda-layout check Board-2.PcbDoc --project Board.PrjPcb --loads J3=2 --each 50
eda-layout check Board-2.PcbDoc --currents 5V=3,12V=1.5
```

| Option | What it does |
|--------|--------------|
| `--against <board>` | Tells what differs from an earlier board, in place of all that is wrong. Ends with 1 only if it is worse or mixed |
| `--project <project>` | Checks whether the copper can bring the parts what the schematics state that they draw |
| `--loads <list>` | What parts draw where the schematics do not state it. Needs `--project` |
| `--volts <list>` | Voltages the schematics do not give. Needs `--project` |
| `--currents <list>` | Currents of nets, asked of the way to each part |

What each kind of problem means is in [Checks and review](checks.md).

```
{ "errors": 2, "warnings": 5, "counts": { "Clearance": 2, "Placement": 5 },
  "problems": [ { "kind": "clearance", "error": true, "subject": "…", "message": "…", "at": [14.05, 11.41] } ],
  "matched": [ { "rule": "…", "unit": "ps", "limit": 10, "spread": 14.2, "members": { "DQ0": 212.4 } } ],
  "nets": { "DQ0": { "length": 36.1, "delay": 212.4, "vias": 2 } },
  "notChecked": [ "…" ] }
```

`subject` is the same for the same problem before and after an edit. In it a copper layer goes by its place from the top, such as `L3`, whatever its name.

With `--against`:

```
{ "verdict": "better", "errors": [25, 4], "counts": { "Clearance": [21, 0] }, "new": [ … ], "gone": [ … ],
  "nets": [ { "net": "INA", "added": 16, "removed": 10, "before": { "length": 15.6, "delay": 90.8, "vias": 1 }, "after": { … }, "matches": [ … ] } ],
  "netsUnchanged": 12, "viasOtherwiseCovered": [ { "net": "GND", "at": [40.2, 19.1], "top": false, "bottom": false } ], "parts": [ … ], "zones": [ { "zone": "…", "before": 591.5, "after": 602.1 } ], "rules": [ … ], "notChecked": [ … ] }
```

`viasOtherwiseCovered` has the new or changed vias that solder mask covers otherwise than most of the vias before.

## try and apply

```
eda-layout try Board.PcbDoc edits.json --project Board.PrjPcb
eda-layout apply Board.PcbDoc edits.json --project Board.PrjPcb --out Board-2.PcbDoc
echo '[{"do": "deadEnds"}]' | eda-layout try Board.PcbDoc -
```

| Option | What it does |
|--------|--------------|
| `--project <project>` | The schematics: which part is for which pin, the loops of converters, interfaces, what parts draw |
| `--out <board>` | Where to save. Needed by `apply`, and only there |
| `--anyway` | Saves although something is worse (`apply`). Not a list that was not finished |
| `--force` | Writes over a file that is there (`apply`) |

`-` in place of the edits' file reads them from standard input. The list is read before the board, so a mistake in it shows at once.

```
{ "complete": true, "saved": "/work/Board-2.PcbDoc", "seconds": 7.7,
  "edits": [ { "number": 1, "operation": "route", "done": true, "message": "made 55 connections …", "notes": [ "…" ] } ],
  "change": { "verdict": "better", … } }
```

`change` is as in `check --against`. `saved` is there only when it was. Look at `complete` first: when it is false, the last of `edits` tells why, and there is no use in
the rest.

## review

```
eda-layout review Board-2.PcbDoc
```

Tells what breaks no rule and still is not as it should be: see [Review](checks.md#review). Pour the zones first. It ends with 0 whatever it finds.

```
{ "fastNets": [ { "net": "USB_P", "length": 18.2, "vias": 0 } ],
  "remarks": [ { "kind": "noReference", "subject": "USB_P", "amount": 3.1, "message": "…" } ] }
```

"0 fast nets" on a board with interfaces means that its rules do not tell: see [Which nets are what](routing.md#which-nets-are-what).

## plan

```
eda-layout plan Board.PcbDoc --project Board.PrjPcb --afresh
```

Plans the ways of all nets in coarse squares, in seconds, where routing takes minutes.

| Option | What it does |
|--------|--------------|
| `--afresh` | Plans as though nothing were routed. Without it only what is open is planned, round what is there |
| `--project <project>` | Lets it know which signals belong together |

"Tight at 31.2, 14.8 on L3: 9 tracks want through where 6 fit, by U3" is where to move parts or free a layer. "No way at all for" lists nets that cannot be joined as things
stand. A plan that fits is a good sign and no promise: it does not see single pads.

```
{ "length": 1580.2, "vias": 64, "cut": [], 
  "tightSpots": [ { "at": [31.2, 14.8], "layer": "L3", "wanted": 9, "room": 6, "nets": [ "…" ], "near": [ "U3" ] } ],
  "ways": [ { "net": "SCL", "length": 22.4, "vias": 1, "legs": [ { "layer": "Top Layer", "from": [10, 12], "to": [18, 12] } ] } ] }
```

## show

```
eda-layout show Board.PcbDoc --net SPI_CLK
eda-layout show Board.PcbDoc --part U3
eda-layout show Board.PcbDoc --area 10,10,25,20
eda-layout show Board.PcbDoc --at 38.0,21.5
```

Exactly one of the four. `--net` and `--part` take one name. `--at` shows what is within a quarter of a millimetre. Use it to take places from, rather than from a picture.

```
[ { "kind": "track", "net": "SPI_CLK", "layer": "Top Layer", "at": [20.94, 23.55], "to": [27.5, 23.55], "width": 0.3 } ]
```

`kind` is `part`, `pad`, `via`, `track`, `arc` or `zone`. Others have `name`, `size`, `hole`, `rotation` and `side`. A zone is given by the box round it.

## draw

```
eda-layout draw Board-2.PcbDoc --out pictures
eda-layout draw Board-2.PcbDoc --out usb.png --area 8,6,26,20 --net "USB_*" --problems
eda-layout draw Board-2.PcbDoc --out l3.png --layers L3 --scale 30
```

| Option | What it does |
|--------|--------------|
| `--out <folder or .png>` | A folder gets `all.png`, with all layers and no zones, and a picture of each layer with its zones. A `.png` gets all chosen layers in one picture; it shows zones when that is one layer |
| `--layers <list>` | Only these: names, numbers, `top`, `bottom` |
| `--area <x1,y1,x2,y2>` | Only this part of the board. The picture has the places along its edges |
| `--net <list>` | These nets bright, the others dim: `USB_*,VBUS` |
| `--problems` | Marks what `check` finds |
| `--scale <n>` | Pixels to a millimetre. Left out, the longer side gets 2000 pixels, and never more than 60 to a millimetre |
| `--force` | Writes over pictures that are there |

Zones that are not poured are not in the picture; it says how many there are.

## channels

```
eda-layout channels Board.PcbDoc
```

The sheets of the schematic that are on the board several times, for [`copyChannel`](edits.md#copychannel) and for `"channel:NAME"`. In JSON a list of kinds, each a list of its
channels:

```
[ [ { "name": "DRV1", "parts": [ "Q1", "Q2", "C20" ] }, { "name": "DRV2", "parts": [ "Q3", "Q4", "C30" ] } ] ]
```

## intent

```
eda-layout intent Board.PrjPcb
```

What the schematics tell, and what `place`, `power` and `route` go by. Look through it before you rely on them.

| Part | What it lists |
|------|---------------|
| `loops` | The loops of converters and motor drives: `node` that swings, `supply`, `return`, `switches`, `capacitors`, `inductor`, `output` |
| `attachments` | Small parts: which chip (`to`) and `pins` each is for, on which `net`, and its `kind`: `decoupling`, `output`, `power`, `protection`, `support`, `series`, `pull` |
| `rails` | Supplies: `volts`, `sources`, `loads`, `microfarads` |
| `bundles` | Signals that go `between` the same parts |

`evidence` says how sure it is: `drawn` (joined by wires on the sheet), `circuit` (they share a net that joins little else), `sheet` (only on one sheet, joined by name).

## rules

```
eda-layout rules Board.PcbDoc --project Board.PrjPcb --volts VBATT=50 --parts J5=USB3,IC2=none
```

| Option | What it does |
|--------|--------------|
| `--project <project>` | The schematics. Needed |
| `--volts <list>` | Voltages of nets the schematics do not give |
| `--parts <list>` | What is at parts whose pins do not tell it, or `none` |
| `--library <file>` | Interfaces to know besides, or other limits: a JSON file |
| `--narrowest <mm>` | The least track and gap for an impedance |
| `--replace` | Gives rules of the same name what they would have now |

It shows what the [`rules` edit](edits.md#rules) would give the board, and changes nothing. See [Interfaces](rules-and-currents.md#interfaces).

```
{ "interfaces": [ { "name": "USB2", "kind": "USB2", "title": "…", "hosts": [ "U1" ], "devices": [ "J5" ], "signals": [ … ] } ],
  "pairs": [ … ], "signalPaths": [ … ], "classes": [ … ],
  "rules": [ { "name": "USB2_Pairs", "limit": "…", "comment": "…" } ], "changed": [ … ],
  "remarks": [ { "subject": "U5V", "message": "…", "question": true } ] }
```

Remarks with `question` true are those a person has to settle.

## currents

```
eda-layout currents Board.PrjPcb --loads IC5.VDD=0.5,J3=2 --volts VIN=12
```

| Option | What it does |
|--------|--------------|
| `--loads <list>` | What parts draw, in amperes, where the schematics do not state it |
| `--volts <list>` | Voltages the schematics do not give |

```
{ "supplies": [ { "net": "3V3", "volts": 3.3, "amperes": 1.2, "from": [ "U7" ],
    "to": [ { "part": "U1", "amperes": 0.8, "origin": "stated", "reason": "…" } ], "rest": 0, "untold": [ "IC4" ] } ],
  "remarks": [ … ] }
```

`untold` are parts of which nothing is known. See [Currents](rules-and-currents.md#currents).

## ops

```
eda-layout ops
```

Lists every edit with its fields; those with a question mark may be left out. With `--json` a list of `name`, `fields` and `summary`.
