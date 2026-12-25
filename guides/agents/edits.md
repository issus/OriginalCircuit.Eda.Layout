# Edits

Every edit a list can have, with its fields. How a list is written, and how places, areas, nets, parts and layers are given, is in
[Checking and editing from the command line](editing-boards.md#a-list-of-edits). `eda-layout ops` prints this in short, for the version you have.

Lengths are millimetres. A field without a default has to be given, unless the text says otherwise. Every edit may have a `"note"` as well.

| Parts | Copper by hand | Copper worked out | Zones | Nets and rules |
|-------|----------------|-------------------|-------|----------------|
| [`move`](#move) | [`track`](#track) | [`power`](#power) | [`zone`](#zone) | [`padNet`](#padnet) |
| [`beside`](#beside) | [`via`](#via) | [`route`](#route) | [`changeZone`](#changezone) | [`rules`](#rules) |
| [`padAt`](#padat) | [`moveVia`](#movevia) | [`bus`](#bus) | [`deleteZone`](#deletezone) | [`rule`](#rule) |
| [`moveGroup`](#movegroup) | [`delete`](#delete) | [`repair`](#repair) | [`pour`](#pour) | [`addRule`](#addrule) |
| [`place`](#place) | [`unroute`](#unroute) | [`fanOut`](#fanout) | | [`removeRule`](#removerule) |
| [`copyChannel`](#copychannel) | [`deadEnds`](#deadends) | [`stitch`](#stitch) | | |
| | | [`returnVias`](#returnvias) | | |
| | | [`finish`](#finish) | | |
| | | [`tune`](#tune) | | |
| | | [`round`](#round) | | |
| | | [`fence`](#fence), [`keepOut`](#keepout) | | |

## Parts

What a part was joined to stays behind when it moves: follow with [`repair`](#repair), or `delete` and `route`. Only `moveGroup` takes copper along. An edit that names
a locked part moves it all the same.

### move

Moves a part, turns it, or puts it on the other side.

| Field | Default | What it is |
|-------|---------|------------|
| `part` | | The part |
| `to` | where it is | The place for its reference point |
| `by` | `[0, 0]` | `[dx, dy]` from there |
| `rotation` | as it is | Its angle, in degrees counterclockwise |
| `turn` | 0 | By how much to turn it |
| `side` | as it is | `top` or `bottom` |
| `fit` | | How far it may go from there to where it hits nothing |

At least one of `to`, `by`, `rotation`, `turn` and `side` is needed. Without `fit` it is moved in any case, and the notes say what it hits and where the nearest clear place
within 2 mm is. With `fit` it takes the nearest clear place, and the edit fails when there is none.

```json
[{ "do": "move", "part": "U3", "to": [30, 22], "rotation": 90, "fit": 2 }]
```

### beside

Puts a part beside another, courtyard to courtyard.

| Field | Default | What it is |
|-------|---------|------------|
| `part`, `of` | | The part, and the one it goes beside |
| `way` | `right` | On which side of it: `left`, `right`, `up`, `down` |
| `gap` | 0.25 | Between the courtyards |
| `lineUp` | `middles` | What is in line: `middles`, `lowEdges` (left or lower), `highEdges` (right or upper), `origins` (the reference points) |
| `rotation`, `side` | as it is | As in `move` |

```json
[{ "do": "beside", "part": "C7", "of": "U3", "way": "left", "gap": 0.3, "lineUp": "highEdges" }]
```

### padAt

Moves a part so that one of its pads is at a place, or in line with it.

| Field | Default | What it is |
|-------|---------|------------|
| `part`, `pad` | | The part, and the number of its pad |
| `to` | | The place, or another part's pad |
| `axis` | `both` | `x` or `y` to line up in one direction only |

```json
[{ "do": "padAt", "part": "R8", "pad": "1", "to": "U3.7", "axis": "y" }]
```

### moveGroup

Moves parts as a block, with the tracks and vias that join only them.

| Field | Default | What it is |
|-------|---------|------------|
| `parts` | | The parts |
| `by` | `[0, 0]` | `[dx, dy]` |
| `turn` | 0 | By how much to turn the block, in degrees |
| `about` | the middle of the block | The place to turn it about |
| `copper` | true | `false` leaves tracks and vias where they are |

```json
[{ "do": "moveGroup", "parts": ["U3", "C7", "C8", "L1"], "by": [4, 0], "turn": 90 }]
```

### place

Finds better places for parts, before routing: see [Placement](laying-out-a-board.md#placement).

| Field | Default | What it is |
|-------|---------|------------|
| `parts` | all that may move | Only these. Names connectors and the like that would stay otherwise |
| `within` | 3 | How far a part may go from where it stands. One that stands far from the pins it is for may go to them all the same |
| `far` | 5 | How far from its pins a part may stand that has to be near them, before that alone is reason to move it |
| `leastGain` | 3 | How much shorter the planned routing has to get for a move to be worth it |
| `turn` | true | Whether parts may be turned, by quarters |
| `swap` | true | Whether two parts with the same footprint may change places |
| `blocks` | true | Whether chips may move, with the small parts that belong to them |
| `seconds` | 120 | When to stop looking |

Locked parts stay. Connectors, buttons, test points and parts without a net stay unless named. Without `--project` which pins a small part is for is a guess, and none is moved far.

```json
[{ "do": "place", "within": 6, "seconds": 300 }, { "do": "place", "parts": ["U7", "channel:DRV1"], "blocks": false }]
```

### copyChannel

Lays channels out like one of them: see [Copying a channel](editing-boards.md#copying-a-channel).

| Field | Default | What it is |
|-------|---------|------------|
| `from` | | The channel that is laid out, as `eda-layout channels` names it |
| `to` | all others of its kind | The channels to lay out |
| `anchor` | the part with the most pads | The part of `from` the copies are laid out round |
| `at` | where they are | Where the anchor of a channel goes: `{"DRV2": [60, 20]}` |
| `parts`, `routing`, `zones` | true | `false` leaves that out |

```json
[{ "do": "copyChannel", "from": "DRV1", "to": "DRV2", "at": { "DRV2": [60, 20] }, "zones": false }]
```

## Copper by hand

These are done even where they break a rule. The notes say what is too near, and by how much.

### track

Lays a track through two places or more.

| Field | Default | What it is |
|-------|---------|------------|
| `points` | | The places. A pad among them has to be on the net and on the layer |
| `layer` | | The layer |
| `net` | that of the pad, via or track at either end | The net. Needed when neither end is on one |
| `width` | what the net's rule prefers on that layer | |

```json
[{ "do": "track", "points": ["U3.7", [41, 20], [41, 24], "R8.1"], "layer": "top", "width": 0.3 }]
```

### via

Adds a via through the whole board.

| Field | Default | What it is |
|-------|---------|------------|
| `at` | | The place, or a pad |
| `net` | the pad's | The net. Needed when `at` is not a pad |
| `diameter`, `hole` | what the net's rule prefers | |
| `fit` | | How far it may go from there to a clear place |
| `cover` | what the board's rules say | Whether solder mask covers it: `true`, `false`, or on one side only, `"top"` or `"bottom"` |

```json
[{ "do": "via", "at": [40.2, 19.1], "net": "GND", "fit": 0.5 }]
```

All new vias, the router's too, are covered with solder mask or open as the board's solder mask rule says. Where no rule covers vias but most of the board's are
covered all the same, new ones are as well. Say `cover` only for vias that are to differ, such as open ones to measure at. A via set on a track of another net
stays there: a `repair` of that net leads the track round it.

### moveVia

Moves a via. The tracks that end on it follow, and end on its centre.

| Field | Default | What it is |
|-------|---------|------------|
| `at` | | Where the via is |
| `net` | | Which via, where several are near |
| `to` or `by` | | The new place, or `[dx, dy]`. One of the two |
| `fit` | | How far it may go from there to where it and its tracks are clear |

```json
[{ "do": "moveVia", "at": [38.0, 21.5], "by": [0.1, 0], "fit": 0.2 }]
```

### delete

Takes up tracks, arcs and vias. Never copper that belongs to a part or a zone. Where there is nothing to take up a note says so, and the list goes on.

| Field | Default | What it is |
|-------|---------|------------|
| `nets`, `area`, `at` | | Which: of nets, in an area, or what is at a place. At least one. Given together, all have to hold |
| `layers` | all | Tracks and arcs on these only. Vias count on every layer |
| `kinds` | all three | `track`, `arc`, `via` |
| `touching` | false | `true` takes what is partly in the area too |

```json
[{ "do": "delete", "nets": "SPI_*", "area": [10, 10, 25, 20], "layers": "top", "kinds": "track", "touching": true }]
```

### unroute

Takes up tracks, arcs and vias of `nets`, or of **all** nets when none are given. Vias under large pads stay, as they lead heat.

```json
[{ "do": "unroute", "nets": "class:DDR" }]
```

### deadEnds

Takes up tracks and vias that lead nowhere, of `nets` or of all, and cuts tracks that go on past the last thing they join back to there. It pours what has changed first,
as a track may end on a pour.

```json
[{ "do": "deadEnds" }]
```

## Copper worked out

These keep the design rules. What there was no room for is in the notes.

### power

Gives grounds, supplies and the loops of converters their copper, before routing: see [Power](laying-out-a-board.md#power).

| Field | Default | What it is |
|-------|---------|------------|
| `nets` | all grounds and supplies | Only these |
| `width` | 1.5 | How wide an area is to be at its narrowest where the current is not known |
| `flood` | true | Whether to fill what is left of the outer layers with ground |
| `replace` | false | Whether to take the zones of these nets away first. Otherwise what has zones is left as it is |

A supply gets an area on a supply layer when its pads are more than 8 mm apart. The loops of converters need `--project`.

```json
[{ "do": "power", "nets": ["GND", "3V3"], "width": 2, "replace": true }]
```

### route

Routes what is open. What each field does, and when to change it, is in [Routing](routing.md#parameters).

| Field | Default | What it is |
|-------|---------|------------|
| `nets` | all that are open | The nets |
| `layers` | what their rules allow | The layers |
| `makeWay` | false | Whether routing that was there may move where it walls a net in |
| `replace` | false | Whether to take these nets' routing up first. Needs `nets` |
| `seconds` | no limit | When a round settles for what it has |
| `rounds` | 10 | How many rounds of routing and pouring at most |
| `grid` | 0.05 to 0.1, by the rules | The grid, for what is routed on one |
| `viaCost` | 2 | The detour a via is worth avoiding |
| `viaInPad` | `lastResort` | `never`, `lastResort` or `freely`: see [Vias in pads](routing.md#vias-in-pads) |
| `supplyWidth` | 0.5 | How wide to make supply tracks whose current is not known |
| `finish` | false | Whether to do what `finish` does afterwards |

```json
[{ "do": "route", "nets": ["SPI_CLK", "SPI_MOSI"], "replace": true, "viaCost": 6, "seconds": 60 }]
```

### bus

Lays nets that lead from one place to another as even lanes, along a path when one is given: see [Buses](routing.md#buses). Nets that find no
lane are routed one by one afterwards, and the notes say why.

| Field | Default | What it is |
|-------|---------|------------|
| `nets` | | The nets. Their order does not matter for lanes: they lie as their pads do |
| `path` | found | Two places or more: the middle of the lanes, from near one end to near the other |
| `corridor` | as narrow as is good | How wide the lanes of a layer are together. More sets them farther apart |
| `layers` | the signal layers their rules allow | Where they may run, the one to fill first in front |
| `viaInPad` | `lastResort` | `freely` sets the vias into the pads, for boards made for it |
| `lanes` | true | false routes all of them with the router, side by side but not as even lanes |
| `replace` | false | Takes up the nets' own routing first. Nets that are routed in part get no lane without it |
| `makeWay`, `seconds`, `viaCost`, `rounds` | as in `route` | For those that are routed one by one |

```json
[{ "do": "bus", "nets": ["D0", "D1", "D2", "D3"], "path": [[12, 30], [28, 30], [40, 18]], "corridor": 3, "layers": "L3" }]
```

### keepOut

Keeps nets out of an area, or off whole layers, in all routing further down the list (`route`, `bus`, `repair`, and an area also in `fanOut`). It is not saved with the board, so
the next list has to say it again.

| Field | Default | What it is |
|-------|---------|------------|
| `area` | the whole board | Where |
| `layers` | all | On which layers. An `area`, `layers`, or both have to be given |
| `nets` | all | The nets to keep out |
| `except` | none | Or those that may go there, and no others |
| `cost` | closed | 5 makes a track in the area five times as dear, in place of closing it. For an `area` only |

Vias go through every layer, so an area closed on one layer is closed to the nets' vias. A whole layer that is closed lets vias through.
The notes name what is there already, which stays, and the pads in a closed area, which cannot be reached.

```json
[
  { "do": "keepOut", "layers": "L3", "except": "CLK_*" },
  { "do": "keepOut", "area": [20, 10, 34, 22], "nets": ["SPI_*", "I2C_*"] },
  { "do": "route" }
]
```

### repair

Leads tracks that clash round what is in their way, as after a via was set or parts have moved. About 1.5 mm of the track on either side of the place is laid
again, on the same layer and as wide as it was; the rest of the net stays where it is, and so does everything else. Where its layer has no way round, it goes by
another layer for as long as it must. If that fails too, or the net gets more than 5 mm longer, its connection is taken up back to the nearest junction and routed
again. The notes tell which nets went by another layer, which are narrower there, and which were routed again. What is too near by less than 0.0001 mm, as rounding makes it, stays.

| Field | Default | What it is |
|-------|---------|------------|
| `nets` | all | Only routing of these gives way. Name them when something else must stay, such as vias just set |
| `pairs` | true | Whether a differential pair is taken up whole, both nets of it, and routed again as a pair |
| `local` | true | `false` takes up every connection that clashes and routes it again. The router may then find it a better way, on other layers too |
| `route` | true | `false` only takes up, whole connections |

```json
[
  { "do": "via", "at": [40.2, 19.1], "net": "GND" },
  { "do": "repair", "nets": ["SCL", "SDA"] }
]
```

### fanOut

Gives inner pads, and supply pads, of parts a via each.

| Field | Default | What it is |
|-------|---------|------------|
| `parts` | | The parts |
| `reach` | 1.5 | How far a via may be from its pad's centre |

The two outer rows are left to tracks. Pads that are joined to a via already are passed over.

```json
[{ "do": "fanOut", "parts": ["U1", "U2"], "reach": 1.0 }]
```

### stitch

Joins a net's layers with vias, over an area or under a pad. Pour first if something changed: a via goes only where its net has copper on two layers. The result
tells such places from those without room. Cutouts in the pours stay free of vias.

| Field | Default | What it is |
|-------|---------|------------|
| `pad`, or `area` and `net` | | Where. One of the two |
| `pitch` | twice the diameter | From via to via |
| `count` | as many as fit | How many at most, those nearest the middle |
| `diameter`, `hole` | what the net's rule prefers | |
| `touchPads` | false | Whether vias may touch surface pads of the net other than `pad` |
| `cover` | what the board's rules say | Whether solder mask covers them, as for a [`via`](#via) |

```json
[
  { "do": "stitch", "pad": "U4.17", "pitch": 1.2, "hole": 0.3, "diameter": 0.5 },
  { "do": "pour" },
  { "do": "stitch", "area": [2, 2, 58, 38], "net": "GND", "pitch": 5 }
]
```

### returnVias

Adds ground vias beside signals that change to a layer with another reference.

| Field | Default | What it is |
|-------|---------|------------|
| `nets` | all fast nets | The signals |
| `within` | 1.5 | How far from the signal's via, centre to centre |
| `cover` | what the board's rules say | Whether solder mask covers them, as for a [`via`](#via) |

```json
[{ "do": "returnVias", "nets": "class:DDR", "within": 1 }]
```

### finish

Finishes what is routed: return vias, then matched lengths. Do it last.

| Field | Default | What it is |
|-------|---------|------------|
| `nets` | all | Only these |
| `returnVias`, `lengths` | true | `false` leaves that out |

```json
[{ "do": "finish", "lengths": false }]
```

### tune

Lengthens nets or pairs to match: see [Lengths](routing.md#lengths).

| Field | Default | What it is |
|-------|---------|------------|
| `nets`, `pairs` | everything a matched length rule names | Which are to match each other |
| `tolerance` or `delay` | | How far apart they may stay, in mm or ps. One of the two is needed with `nets` or `pairs`, and neither counts without |
| `target` | that of the longest | The length in mm, or the delay in ps, to reach |
| `amplitude` | 4 | How far a meander may reach from its track |
| `gap` | three times the width | Between the legs of a meander. For a pair at least one and a half times what its two tracks take up |
| `corners` | `chamfered` | Or `rounded` |

```json
[
  { "do": "tune" },
  { "do": "tune", "nets": "ADC_D*", "delay": 10, "corners": "rounded", "amplitude": 2 },
  { "do": "tune", "pairs": ["CAM_D0", "CAM_D1"], "tolerance": 0.2 }
]
```

### round

Makes the corners of nets' tracks into arcs.

| Field | Default | What it is |
|-------|---------|------------|
| `nets` | | The nets |
| `radius` | three times the track's width | Less where there is no room |

```json
[{ "do": "round", "nets": "RF_*", "radius": 1.5 }]
```

### fence

Sets ground vias along both sides of nets' tracks. The two nets of a pair are fenced as one line, on the outside, if `nets` has both. Where a
line is folded to match its length, the fence goes past the folds, not into them: do it after `tune`. No via goes into a cutout of the pours.

| Field | Default | What it is |
|-------|---------|------------|
| `nets` | | The nets |
| `net` | the board's ground | The net of the vias |
| `frequency` | 10 | The highest frequency to hold in, in GHz: the vias are a twentieth of its wavelength in the board apart |
| `pitch` | by the frequency | From via to via |
| `gap` | the track's width, or the clearance where that is more | From the track's edge to the vias' copper |
| `diameter`, `hole` | what the ground's rule prefers | |
| `cutSupplies` | false | Whether vias may stand as closely in the areas of supplies on other layers. Otherwise they leave at least half of such an area between them, and the notes tell of the gaps |
| `cover` | what the board's rules say | Whether solder mask covers them, as for a [`via`](#via) |

```json
[{ "do": "fence", "nets": "RF_*", "net": "GND", "frequency": 6 }]
```

## Zones

Zones round copper that changed are poured at the end of the list, and no others. `"pour": false` beside the edits leaves that out.

### zone

Adds a zone.

| Field | Default | What it is |
|-------|---------|------------|
| `net`, `layer`, `outline` | | Its net, its layer, and an area |
| `name` | none | Give it one: `changeZone`, `deleteZone` and `pour` go by it |
| `order` | after all others | When it is poured. A lower number goes first and gets the room |
| `like` | the board's usual settings | The name of a zone whose settings (thermals, islands, necks) it gets |

```json
[{ "do": "zone", "net": "3V3", "layer": "L4", "outline": [[10, 10], [30, 10], [30, 25], [10, 25]], "name": "3V3 core", "order": 0, "like": "GND top" }]
```

### changeZone

Gives a zone another `outline`, `net`, `layer` or `order`, by its `name`. The rest stays as it is. Only for a zone on one layer.

```json
[{ "do": "changeZone", "name": "3V3 core", "outline": [8, 8, 32, 26] }]
```

### deleteZone

Removes the zone with this `name`, and its copper.

```json
[{ "do": "deleteZone", "name": "3V3 core" }]
```

### pour

Pours the zones the edits before it have touched, and the `zones` named; or `all` of them with `true`. Needed only before an edit that looks at poured copper, such as `stitch`.

```json
[{ "do": "pour", "zones": ["GND top", "GND bottom"] }, { "do": "pour", "all": true }]
```

## Nets and rules

### padNet

Puts the `pad` on another `net`, as for a pin swap. **The schematic has to follow**, or the next update of the board takes it back: say so in your report.

```json
[{ "do": "padNet", "pad": "RN1.3", "net": "D4" }]
```

### rules

Gives the board the design rules its schematics ask for: see [Design rules and currents](rules-and-currents.md). Needs `--project`.

| Field | Default | What it is |
|-------|---------|------------|
| `voltages` | true | Whether to make clearances for voltages |
| `volts` | | Voltages of nets the schematics do not tell: `{"VBATT": 50}` |
| `interfaces` | true | Whether to make the rules of interfaces |
| `parts` | | What is at parts whose pins do not tell it: `{"J5": "USB3", "IC2": "none"}` |
| `library` | | Limits to change, or interfaces to add: see [Where a limit is from](rules-and-currents.md#where-a-limit-is-from) |
| `narrowest` | 0.1, or less where the board's rules allow it | The least track and gap for an impedance |
| `replace` | false | Whether rules of the same name get what they would have now |

```json
[{ "do": "rules", "volts": { "VBATT": 50 }, "parts": { "J5": "USB3" }, "interfaces": true }]
```

### rule

Changes the limit of the design rule with this `name`. Its scope and priority stay.

| Field | For a rule about |
|-------|------------------|
| `clearance` | Clearance, distance to the board's edge, hole to hole, component clearance |
| `holeToCopper` | Clearance: how far copper of other nets stays from the edge of any drilled hole, of vias too. 0 takes it out. See [Copper beside holes](rules-and-currents.md#copper-beside-holes) |
| `width` | Track width. One number, or `[least, usual, most]` |
| `diameter`, `hole` | Via size. One number, or `[least, usual, most]`. The least is what [ball grids](routing.md#vias-in-ball-grids) may get |
| `gap`, `uncoupled` | A differential pair's gap (as a width), and how far its two nets may run apart |
| `tolerance` or `delay` | Matched lengths, in mm or in ps |
| `length` | Length, as `[least, most]` |

```json
[
  { "do": "rule", "name": "Width", "width": [0.12, 0.2, 5] },
  { "do": "rule", "name": "Clearance", "holeToCopper": 0.2 },
  { "do": "rule", "name": "Pairs", "gap": 0.15, "uncoupled": 4 },
  { "do": "rule", "name": "Vias", "diameter": [0.4, 0.6, 1.2], "hole": [0.2, 0.3, 0.6] }
]
```

### addRule

Adds a design rule.

| Field | Default | What it is |
|-------|---------|------------|
| `name` | | Its name, which no other rule has |
| `nets` or `class` | everything | What it is for: nets, or a net class of the board |
| `clearance`, `width`, `tolerance`, `delay`, `length`, or `diameter` with `hole` | | The limit, as in `rule`. Exactly one |
| `holeToCopper` | what the board's general rule has | With `clearance`: the distance to drilled holes |
| `priority` | 1 | 1 goes before all others of its kind |

```json
[
  { "do": "addRule", "name": "High voltage", "class": "HV", "clearance": 1.5 },
  { "do": "addRule", "name": "ADC data", "nets": "ADC_D*", "delay": 25, "priority": 1 }
]
```

### removeRule

Removes the design rule with this `name`. Not to make an error go: the limit was there for a reason.

```json
[{ "do": "removeRule", "name": "Old width" }]
```
