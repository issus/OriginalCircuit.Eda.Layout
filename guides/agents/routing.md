# Routing

How the router works, every parameter it has, and what to do about what it cannot join. The edits meant here are `route`, `bus`, `repair`,
`finish`, `tune`, `round`, `fence` and `returnVias`; all their fields are in [Edits](edits.md). For a whole board see
[Laying out a board](laying-out-a-board.md).

## What it does

1. **Grounds and supplies go down to their layers first.** Each supply pad gets a via near it, and wide pads get several. That is so before any
   signal can take the place.
2. **It plans the whole board** in coarse squares: which way each net goes, on which layers, and which fast signals stay together.
3. **It finds the ways as bands**, which can be pushed aside by others, and works out their exact places afterwards. Tracks are packed as closely as the
   rules allow, and pulled tight. Pairs go first, then what is fast, then the rest.
4. **Nets compete for room.** They may cross at first; each pass makes that dearer and routes again what is in conflict, until nothing is.
5. **What bands cannot join is routed on a grid**, among the bands.
6. **Zones are poured, and it looks again.** New tracks cut pours up, and pours leave pads out. So routing and pouring take turns, in up to ten rounds, until all
   is joined or nothing more can be. What one round laid the next may move; what was on the board before stays, unless you say otherwise.
7. **At the end** tracks of supplies are widened where there is room, vias made larger or added where a current asks for it, and ends that lead nowhere
   taken up.

Widths, gaps, via sizes, layers, and distances to holes and edges all come from the **board's design rules**, for each net, layer and kind of object. The router does not
break a rule to join a net: it leaves the net open and says why. If a limit is wrong, change the rule ([`rule`](edits.md#rule)), not the router.

## Which nets are what

The router treats nets by their role. If a net is routed as something it is not, this is where to look.

| Role | Told by | What that means |
|------|---------|-----------------|
| Pair | It is in a differential pair of the board | Two tracks side by side at the rule's gap; both change layers together |
| Ground | `GND`, `VSS`, `GROUND`, `EARTH` in its name, or the name `0V`; and a zone, plane or more than 2 pads | Down to its layer first; never cut on its own layer |
| Power | A supply rule with a voltage; or more than 2 pads and a zone, a plane or a name such as `3V3`, `+5V_USB`, `VDD_CORE`, `VBATT` | Wide tracks, areas, vias for its current |
| Controlled | Its width rule has an impedance | Width by layer; keeps over whole supply or ground copper; vias are dearer |
| Signal | All others | |

A name that goes on to say that it watches or steers a supply (`3V3_EN`, `VBATT_SENSE`, `VDD_FB`, `5V_PGOOD`) is a signal.

**Fast** nets are pairs, those with an impedance, those a return path rule names, those matched to others within about 50 ps, and what continues
such a net through a series part. They are routed first and kept short, on one layer and over a whole reference. Nothing tells the router that a net is fast but the
rules: that is what [`rules`](rules-and-currents.md#interfaces) is for.

## Parameters

Of the edits `route` and `bus`. All may be left out.

| Field | Default | What it does | Change it when |
|-------|---------|--------------|----------------|
| `nets` | all that are open | Which nets to route (`bus` needs it) | You want some nets before others, or leave the rest alone |
| `layers` | the signal layers their rules allow | Where they may run. Naming a layer allows it even if it is for ground or supplies | A net belongs on one layer: RF on top |
| `viaCost` | 2 mm | The detour a via is worth avoiding. On fast nets a via costs three times as much | 5 to 20 to keep nets on one layer; 0.5 to 1 on a crowded board with many layers |
| `seconds` | no limit | When a **round** stops improving and settles for what it has. There can be as many rounds as `rounds` says, and each can go over it by a fifth or so | The board is large. 60 for some nets, 300 for a full board |
| `rounds` | 10 | How often to route and pour in turn, at most. It stops by itself when nothing more comes of it | 2 or 3 for a quick look |
| `makeWay` | false | Lets tracks that were on the board before move if they wall a net in, and routes those nets again. Pairs stay. Only what leaves less unjoined is kept | A few nets stay open behind routing that need not stay as it is |
| `replace` | false | Takes up the nets' own routing first. Needs `nets` | You want them routed afresh |
| `grid` | by widths and gaps, 0.05 to 0.1 mm | The distance between places a track can turn, for what is routed on the grid (`route` only) | Seldom. Finer takes much longer |
| `viaInPad` | `lastResort` | See [Vias in pads](#vias-in-pads) | The board is made for it |
| `supplyWidth` | 0.5 mm | How wide to make supply tracks whose current is not known, as far as rules and room allow (`route` only) | Small parts (0.3), or a board with more current (1) |
| `finish` | false | Does what [`finish`](edits.md#finish) does afterwards (`route` only) | It is the last routing of these nets |
| `path`, `corridor`, `lanes` | | See [Buses](#buses) (`bus` only) | |

Beside the edits, for all of the list:

| Field | What it does for routing |
|-------|--------------------------|
| `layerUses` | Says what layers are for. Nothing is routed on ground, no signal on a layer of supplies |
| `currents`, `loads` | Make tracks and vias as wide as the current asks, where there is room |

What is known of currents decides widths before `supplyWidth` does. See [Currents](rules-and-currents.md#currents).

Pads need not be on the layers you name. A net with `"layers": "L3"` and its pads on top leaves each by a short piece of track and a via, or by a via in the pad where
`viaInPad` allows it.

## Keeping others away

The router knows clearances, but not that a slow control line does harm between two clocks. Marking a layer as high speed only makes slow nets
avoid it where they can. To keep them out, say so before you route:

```json
[
  { "do": "route", "nets": "CLK_*", "layers": "L3" },
  { "do": "keepOut", "layers": "L3", "except": "CLK_*" },
  { "do": "keepOut", "area": [20, 10, 34, 22], "nets": ["SPI_*", "I2C_*"] },
  { "do": "route" }
]
```

[`keepOut`](edits.md#keepout) holds for the rest of the list, and for that list only. Pads of a net in an area that is closed to it stay open: the notes name them.

## Route again

```json
[
  { "do": "route", "nets": ["SPI_CLK", "SPI_MOSI"], "replace": true, "viaCost": 6, "seconds": 60 }
]
```

The same list gives the same result each time, unless a round runs into `seconds`. To get another one, change something that matters: the order (route the net that
suffers first, in an edit of its own), the layers, `viaCost`, what may move, or where parts stand.

## Vias in pads

| `viaInPad` | What it does |
|------------|--------------|
| `never` | No via touches a surface pad of its net, except pads wide enough for a via and solder |
| `lastResort` | Only where any other way is much longer, or there is none |
| `freely` | As anywhere else: straight down from the pad is as good as any way |

An open via in a small pad draws the solder away. `freely` is for boards made with vias **filled with epoxy and capped with copper**, which the maker charges for.
The board file does not tell the maker: a note says how many vias need it, and you have to pass that on. Ask before you use it. For ball grids of 0.5 mm pitch and less
there is often no other way.

## Vias in ball grids

Vias get the size their rule prefers, or a larger one for a current. Between the balls of a grid that is often too large. There `fanOut`, `route` and
`bus` take the largest that fits and leaves a track a way between two of them, if the rule's least allows one: one the board has already, or a usual size such as
0.45 mm with a 0.2 mm hole. So give the via rule its range, [least, usual, most], and not one size: `rule` changes it. Signals that end in such a grid
have the small vias all along, supplies only where the usual one finds no place.

## Fanning out

Under parts with many rows of pads, lead the inner pads down before you route:

```json
[
  { "do": "fanOut", "parts": "U1", "reach": 1.2 },
  { "do": "route" }
]
```

The two outer rows are left without vias, as tracks reach them; supply pads always get one. Pads there was no room beside are in the notes.
`route` does this for grounds and supplies by itself.

## Pairs

- A pair is one because the board says so. `rules` adds the pairs of the interfaces it knows; for others make them in the board's program.
- Gap, width and how far the two may run apart come from the pair's rule. A pair with no room for that, or with its pads next to
  each other, is routed as two nets.
- A note such as "USB runs 3.2 mm uncoupled, over 2" means that its rule is broken: give it room at its pads, or turn the part, so that the two
  leave side by side.
- Series parts (coupling capacitors, resistors) are best placed side by side, square to the pair.

## Buses

Nets that belong together and go the same way:

```json
[
  { "do": "bus", "nets": "class:DDR_BYTE0", "layers": "L3" },
  { "do": "bus", "nets": ["D0", "D1", "D2", "D3", "CLK"], "path": [[12, 30], [28, 30], [40, 18]], "corridor": 4 }
]
```

They are laid as lanes: at one distance from each other from end to end, with bends one within the other, straight or at 45 degrees. A net stays
on one layer, and has no vias but those that lead its pads down to it. The outcome says how many lanes there are on which layer, how far apart, and
how many nets are left for the router:

```
1. bus: 30 lanes, 15 on L1-TOP 0.3 mm apart, 15 on L3-SIG 0.3 mm apart, with 30 vias; all is joined
```

- Lay buses before other nets, while there is room for all of the lanes together. Then route the rest.
- The nets of one layer have to lie in the same order at both ends. Connectors that face each other as mirror images need one layer for each row
  and the fewest vias. Two that stand the same way round, joined pin to pin, need two vias a net, as the front row at one is the rear row at the other.
  Turn a connector or swap its pins if you may.
- Nets with ends in several places are taken as a bus for each pair of places.
- With `path` the middle of the lanes follows it: from near one end to near the other. Without it they go the shortest way with few bends. To keep
  them out of an area give [`keepOut`](edits.md#keepout) first.
- `corridor` is how wide the lanes of a layer are together. Left out they are a track's width apart, or the clearance if that is more. Give more
  if lengths are to be matched afterwards, or against coupling.
- Pairs lie side by side at the gap of their rule.
- A note such as "no lane for D3: Its pads lie in another order at the two ends" tells what to change: the order of the pins, or one layer more.
  "There is no way as wide as the lanes" means that something stands in the way, or that `corridor` is too wide. Fewer than three lanes on a layer are
  not laid ("It would be alone"), unless the bus has only a few nets: the router finds a better way for those.
- On a full board, as between a processor and its memory among other tracks, there is often no room for lanes. The router then does it net by net, and the outcome says so.
- Look at the picture afterwards. If only some of the nets have lanes, take all of them up (`"replace": true`) and give another layer or a `path`,
  rather than keep a bus of which half goes its own way.
- One layer for each group of a memory bus, over ground, is better than all groups over all layers. The router keeps fast groups together by
  itself; `bus` is for when you want it otherwise.

## Lengths

Matched lengths come from the board's rules: `rules` makes those of the interfaces it knows, and `addRule` others. `finish`, or `tune` without any
nets, lengthens what is too short.

```json
[
  { "do": "addRule", "name": "ADC data", "nets": "ADC_D*", "delay": 25 },
  { "do": "route", "nets": "ADC_*" },
  { "do": "tune" }
]
```

| Field of `tune` | Default | What it does |
|-----------------|---------|--------------|
| `nets`, `pairs` | all matched length rules | Matches just these to each other, whatever the rules say |
| `tolerance` or `delay` | | With `nets` or `pairs`: how far apart they may stay, in mm or in ps. One of the two |
| `target` | the longest of them | The length or delay to reach |
| `amplitude` | 4 mm | How far a meander may reach from its track |
| `gap` | 3 × width | Between its legs. For a pair at least one and a half times what the two tracks take up |
| `corners` | `chamfered` | Or `rounded` |

- Do it last. Meanders take up the room other nets would need, and any routing after it changes lengths.
- A net's own length rule is never exceeded.
- "There is no room beside its tracks for all it is short of": give the shortest nets a longer way (route them apart from the others), keep the group
  farther from its neighbours, or bring the parts closer to each other, so that the longest gets shorter.
- Lengths are measured without vias, as programs that match lengths do. Delays come from the impedance profile of the layer, and from the
  stackup where there is none.
- A rule for signal paths measures from chip to chip, through series parts. That is what counts for DDR and the like.

## RF

```json
[
  { "do": "route", "nets": "RF_*", "layers": "top", "viaCost": 20 },
  { "do": "round", "nets": "RF_*" },
  { "do": "fence", "nets": "RF_*", "net": "GND", "frequency": 10 }
]
```

- First of all nets, on one layer, over whole ground.
- The width comes from a rule with an impedance. `rules` works one out for the stackup when it knows the interface; for others give the net a width rule.
- `round` makes arcs of three times the width, or `radius`. `fence` sets ground vias along both sides, a pair's on its outside, a twentieth of a wavelength apart at `frequency` in
  GHz, or `pitch` mm.
- Filters, couplers, antennas and matching networks are drawn by a person. Lock them, and route up to them.

## Return vias

Where a fast signal goes through a via to a layer that has another ground beside it, its return current needs a way as well. `finish` and `returnVias` put a ground via
within 1.5 mm (`within`) of such a via. Where there was no room, the notes say so: move the signal's via, or keep the net on
one layer.

## When a net fails

Its note says which pad is not joined, where, why, and what walls it in:

```
- SPI_MISO: pad U3.14 at (31.2, 14.85) is not joined: There is no way through, behind track (3V3) on Top Layer, pad U3.13 (SPI_CLK)
```

| Reason | What it means | What to do |
|--------|---------------|------------|
| "There is no way through" | Walled in by copper that may not move, named after "behind" | Move the via or track that is named; `"makeWay": true`; another layer; move the part. If only pads are named, the rules leave no room between them |
| "Every way is taken by other tracks" | New tracks of other nets need the same place | More `seconds`; route this net first, by itself; make room in the placement |
| "It is on Top Layer, where the net may have no track, and no via leads from it to L3" | A layer rule keeps the net off the layer its own pad is on | Place a `via` in the pad, or let the rule have the pad's layer |
| "Its rules leave it no layer to be routed on" | Its routing layer rule, `layers` and `layerUses` have nothing in common | Correct the one that is wrong |

First look: `draw --area` round the place, with `--net` for the one that failed, and `show --at x,y` for what is there. Then change one thing, and
`try` again.

## A track by hand

Some connections are quicker drawn than explained:

```json
[
  { "do": "track", "points": ["U3.14", [31.2, 16.2], [33, 18]], "layer": "top" },
  { "do": "via", "at": [33, 18], "net": "SPI_MISO" },
  { "do": "route", "nets": "SPI_MISO" }
]
```

You lay the part that matters, and the router does the rest. Each piece is told of where it is too near something, but laid all the same.

## From code

In .NET the router has some more parameters, for programs that use the library themselves. An edit list has no field for those marked "code only".
The lanes of `bus` are `BusLanes.Plan` with `LaneOptions`; what it refuses is for the router.

| `RoutingOptions` | Default | In a list |
|------------------|---------|-----------|
| `Nets` | all that are open | `nets` |
| `Layers` | what the rules allow | `layers` |
| `LayerUses` | read from the board | `layerUses` |
| `Bands` | true | code only. False routes everything on the grid |
| `AnyAngle` | false | code only. Tracks the shortest way instead of straight and diagonal |
| `Grid` | by widths and gaps | `grid` |
| `MaxPasses` | 40 | code only |
| `MayUse` | every net on every layer | `keepOut` with `layers` |
| `ViaCost` | 2 mm | `viaCost` |
| `FastViaCost` | 3 | code only. How many times as dear a via is on a fast net |
| `ViaInPad` | `LastResort` | `viaInPad` |
| `KeepClearOfZones` | false | code only. For zones that are not to be poured again |
| `DefaultWidth` | 0.2 mm | code only. Where no rule gives one |
| `DefaultClearance` | 0.2 mm | code only. Where no rule gives one |
| `DefaultViaDiameter` | 0.6 mm | code only. Where no rule gives one |
| `DefaultViaHole` | 0.3 mm | code only. Where no rule gives one |
| `MayMove` | none | code only. Which tracks and vias may move, one by one |
| `MakeWay` | false | `makeWay` |
| `ForNet` | none | code only. `NetRouting`: `Layers`, `Order` (lower goes first) and `Width` of one net. In a list, give the net an edit of its own |
| `Buses` | none | `bus`. `RoutingBus`: `Path`, `Corridor`, `Layers` |
| `Areas` | none | `keepOut` with `area`. `RoutingArea`: an outline that is `Cost` times as dear or shut, on some `Layers`, and only for what it `AppliesTo` |
| `ReferenceGapCost` | 5 | code only. How many times as dear a fast track is without copper beside it |
| `SupplyWidth` | 0.5 mm | `supplyWidth` |
| `Amperes` | none | `currents` |
| `Supplies` | none | `loads`, and what the schematics state |
| `DropSupplies` | true | code only |
| `SupplyCutCost` | 4 | code only. For a track that cuts another supply's area |
| `GroundCutCost` | 1.7 | code only. For a track on the layer with the most ground, on a board without a ground layer |
| `PlanFirst` | true | code only |
| `TimeLimit` | none | `seconds` |

`Autorouter.RouteAndPour(board, pour, options, rounds)` is what `route` runs. `new Autorouter(board, options).Route()` does one round and changes nothing until its result is
applied.
