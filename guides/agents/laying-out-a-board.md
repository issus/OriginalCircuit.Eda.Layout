# Laying out a board

From schematics to finished copper: what to settle, what to do in which order, how to tell whether it is good, and what to do when it is not.
How lists of edits are written is in [Checking and editing from the command line](editing-boards.md); every edit is in [Edits](edits.md).

## What you need

- **A board file with its parts on it.** The nets, footprints and board outline have to be there: `eda-layout` places and routes parts, and does
  not bring them over from the schematics. For Altium that is Update PCB, or AltiumSharp's
  [Schematic to board](https://github.com/issus/AltiumSharp/blob/master/guides/agents/schematic-to-board.md).
- **The project with the schematics** (`.PrjPcb`). Without it the tool does not know which capacitor is for which pin, what makes up a
  converter, what interfaces there are or what anything draws. Give it with `--project` wherever an option for it exists.
- **The stackup**, with its thicknesses and dielectric constants, if anything has an impedance.
- **The maker's limits** as design rules: least width and gap, via sizes, distance to the edge, and [from holes to copper](rules-and-currents.md#copper-beside-holes).

## What to settle first

Ask these before you begin. Each changes the whole board, and none can be read from the files with certainty.

| Ask | As it decides |
|-----|---------------|
| Which parts must be where they are? | What to lock |
| How many layers, and what is each for? | Whether there is whole ground beneath what is fast, and where supplies go |
| Is the board made with vias filled and capped? | Whether [vias may stand in pads](routing.md#vias-in-pads). It costs money, and the board file does not order it |
| Which nets can be above 30 V, and how high? | Clearances |
| Does anything carry mains, or have to be isolated? | Clearances for people's safety. These are given by a person, never worked out here |
| What do the large loads draw, at most? | Widths, areas and vias |
| Which chip guides are to be followed? | Impedances and matched lengths, where the usual ones do not fit |
| What do the RF parts need? | Lines, keepouts and shapes, which the tool leaves as they are drawn |

If nobody can answer, go on with what is usual, and list each assumption in your report.

## Read the design

```
eda-layout check Board.PcbDoc                                  # what is wrong with it as it is
eda-layout intent Board.PrjPcb                                 # loops, small parts and their pins, supplies, bundles of signals
eda-layout rules Board.PcbDoc --project Board.PrjPcb           # the rules its schematics ask for and it lacks
eda-layout currents Board.PrjPcb                               # what flows, and which parts have not said what they draw
eda-layout channels Board.PcbDoc                               # what is there several times, and need be laid out only once
eda-layout plan Board.PcbDoc --project Board.PrjPcb --afresh   # where nets would run, and where there is no room
```

Check that `intent` has understood the design: every converter should be among the loops to keep tight, and each decoupling capacitor at the right
chip. What it gets wrong is mostly a matter of names: see [How parts and nets are told](rules-and-currents.md#how-parts-and-nets-are-told).

## In this order

Each step goes by what the one before it left. Save each as a file of its own, so that you can go back.

| Step | Edit | Why here |
|------|------|----------|
| 1. Rules | `rules`, `addRule` | All that follows goes by them |
| 2. Fixed parts | `move`, `padAt`, `beside` | Everything else is placed round them |
| 3. Placement | `place` | Decides how long and how crowded everything gets |
| 4. Power | `power` | Areas need room, and tracks can go round them |
| 5. What is delicate | `route` for RF, `bus` for wide buses | They get the short ways, on their own layers |
| 6. The rest | `route` | Fast nets go first by themselves |
| 7. Finishing | `finish`, `stitch`, `deadEnds` | Return vias and lengths need routing that stays |
| 8. Judging | `check`, `review`, `draw` | See below |

For a board without anything delicate one list does it all:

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

`apply` saves only what is no worse than before. A step on the way often is: a board whose tracks were taken up has open nets. Give `--anyway` for
such a step, and hold the end result against the board you started from: `check Board-9.PcbDoc --against Board.PcbDoc`.

## Rules

`{ "do": "rules" }` makes design rules of what the schematics tell: clearances for voltages above 30 V, and impedances, pairs, matched lengths and
return paths for the interfaces it knows. See [Design rules and currents](rules-and-currents.md). Look at them with the `rules` command
first. Then add by hand what only you know:

```json
[
  { "do": "rules", "volts": { "VBATT": 50 } },
  { "do": "addRule", "name": "Mains", "nets": ["L", "N"], "clearance": 6.5, "note": "given by the board's owner" },
  { "do": "addRule", "name": "Motor", "nets": "PHASE_*", "width": [0.5, 2, 10] }
]
```

## Layers

The router and the power plan need to know what each layer is for. They read it from the layers' names (`GND`, `PWR`, `HS`, `SIG`), from planes and
from what is poured there. Where that does not tell, say it with `"layerUses"` beside the edits.

| Use | What goes on it |
|-----|-----------------|
| `signal` | Tracks of any signal |
| `highSpeed` | Pairs, and nets with an impedance. Others stay off it where they can |
| `ground` | Ground, whole. Nothing is routed on it |
| `power` | Supplies, each with an area of its own. No signal is routed on it |

What is usual, from the top down:

| Layers | Uses |
|--------|------|
| 4 | signal, ground, power, signal |
| 6 | signal, ground, high speed, power, ground, signal |
| 8 | signal, ground, high speed, ground, power, high speed, ground, signal |

More layers go on in the same way, signal and ground by turns, with the supplies in the middle. Every layer with fast signals should have a whole
ground beside it. On two layers keep the bottom for ground as far as it goes: the router makes tracks that cut it dearer by itself.

## Placement

1. Put the parts that have to be somewhere where they belong, and have them locked: in the board's program, as no edit does it.
2. Place by hand what follows from them: protection at its connector, the converter near its input, chips so that the sides that talk to each other
   face each other.
3. Let `place` do the rest.

```json
[
  { "do": "padAt", "part": "J1", "pad": "1", "to": [12.5, 3.0], "note": "from the drawing of the case" },
  { "do": "beside", "part": "D1", "of": "J1", "way": "up", "gap": 0.5 },
  { "do": "move", "part": "U3", "to": [30, 22], "rotation": 90, "fit": 2 },
  { "do": "place" }
]
```

- **What `place` does**: small parts that stand far from the pins they are drawn at go to them; then parts are nudged, turned or swapped where the
  routing *planned* for the whole board gets shorter by it. A chip moves with the small parts that belong to it.
- **What it does not do**: lay a board out from a heap of parts. Bring the parts to about where they belong first. It moves what is in reach (3 mm, or
  more with `"within"`).
- **What stays**: locked parts always. Connectors, buttons, test points and parts without a net, unless named in `"parts"`.
- It does not see heat, noise, height above the board, or that a person has to reach a button. You have to.

Then look at the plan again. It takes seconds, where routing takes minutes:

```
eda-layout plan Board-3.PcbDoc --project Board.PrjPcb --afresh
```

"Tight at 31.2, 14.8 on L3: 9 tracks want through where 6 fit, by U3" is a matter of placement: turn or move what stands there, or give the board more
layers. Come back to this step as often as it takes, for all later steps cost more.

## Power

`power` gives grounds and supplies their copper before any signal is routed. It fills the ground layers, divides the supply layers among the supplies,
covers the loops of converters and motor drives with areas instead of tracks, joins the layers with vias, and floods the outer layers with ground.

- It goes by what parts draw, if that is known: see [Currents](rules-and-currents.md#currents). Without it areas are at least 1.5 mm wide
  (`"width"`).
- The loops of converters come from the schematics: without `--project` they are left out.
- What has zones is left as it is, unless `"replace": true` takes them away first.
- Its notes name the pads an area does not reach. The router joins them with tracks: look at each that carries much.
- Areas on inner layers stay empty until vias reach them, as a pour with nothing of its net in it is taken away. That is no fault at this step: `route` leads the
  supplies' pads down first, and pours again.

**Two grounds** share the board between them, each where its pads are, with no more than the usual clearance in between. If the two sides are **isolated** from each other, as at an
isolator, an optocoupler or a transformer, that is not enough, and nothing in the files tells the tool. Before `power` and `route`, have two things made in the board's program: a keepout for tracks, vias and pours
along the barrier on all layers, under the isolator too, and a clearance rule between the net classes of the two sides. The router, the pours and the checks keep both. Then look at the barrier on every layer.

A board without ground layers gets ground on its outer layers. Join the two after routing, as each track there cuts them:

```json
[
  { "do": "pour" },
  { "do": "stitch", "area": [2, 2, 58, 38], "net": "GND", "pitch": 5 }
]
```

## Route

**Route the sensitive nets first, look at them, and then limit where all others may go.** One `route` for the whole board soon says "all is joined", and may
have put controls between two clocks or beside a sensitive input. No check finds that: only the pictures show it. [Routing](routing.md) has all of the parameters.

```json
[
  { "do": "route", "nets": "RF_*", "layers": "top", "viaCost": 20 },
  { "do": "round", "nets": "RF_*" },
  { "do": "fence", "nets": "RF_*", "net": "GND", "frequency": 10 },
  { "do": "bus", "nets": "class:CAMERA", "layers": "L3" },
  { "do": "keepOut", "layers": "L3", "except": "class:CAMERA" },
  { "do": "route", "seconds": 300 },
  { "do": "finish" },
  { "do": "deadEnds" }
]
```

**Channels that repeat**: place and route one of them until it is good, copy it with [`copyChannel`](edits.md#copychannel), and only then route what leads out of them. Routed all at once
no two come out alike.

## Look at it

A board that is fully joined can still be useless. Read all of the report, run the review, and look at the pictures, beside those of the board
you began with.

```
eda-layout check Board-9.PcbDoc --project Board.PrjPcb --each 50
eda-layout review Board-9.PcbDoc
eda-layout draw Board-9.PcbDoc --out pictures
eda-layout draw Board-9.PcbDoc --out usb.png --area 8,6,26,20 --net "USB_*" --problems
```

A folder gets `all.png` with all layers over each other, and one picture of each layer with its zones. Look at every one, for:

| Look for | It should be |
|----------|--------------|
| Supplies | Wide from where they come in to what draws much. No large pad on a thin track |
| Ground beneath what is fast | Whole, all along the way. No slot, no row of vias that has cut it through |
| Converters | Input capacitor, switches and ground close together, joined by areas. The switching node small |
| Feedback and sense lines | Away from the switching node and the inductor, joined at the output they measure |
| Pairs | Side by side from end to end, the same way round everything |
| Detours | None: a net that goes round the board is a sign of a wrong placement or a wrong turn earlier on |
| Islands of copper | Joined by vias, or gone |
| Vias | Few on fast nets, each with a ground via beside it. No rows that cut a supply area |
| Analogue corners | Without digital tracks through them |
| Isolation barriers | Bare from edge to edge, on every layer, also under the isolator |
| Edges and holes | Copper well away from both |

[Checks and review](checks.md) tells what each kind of problem means and what to do about it.

## When it does not work out

| What you see | What to do, the first that fits |
|--------------|---------------------------------|
| `plan` finds tight places | Turn or move the parts there; spread them; free a layer; more layers |
| A few nets stay open, with blockers named | `route` those nets with `"makeWay": true`; more `"seconds"`; move the blocker; `"viaInPad": "freely"` if the board is made for it |
| Many nets stay open | Go back to the placement. More time will not do it |
| Nets fail at a fine-pitch part | See whether rules leave room between its pads: the net's width and twice the clearance must fit. A clearance for a voltage is often what does not |
| "Its rules leave it no layer to be routed on" | Routing layer rule, or `"layerUses"` that names its layers ground or power |
| A supply neck is too thin | `power` with its currents known; a `zone` over it; a second layer with `stitch` |
| Matched lengths cannot be reached | Give the shortest nets a longer way or its group more room, then `tune` again. See [Lengths](routing.md#lengths) |
| Better in one thing, worse in another (Mixed) | Read "New". If it is what the next step puts right, save it with `--anyway` |
| The same step makes it no better the third time | Stop. Change what the step before it left, or ask |

## A change to a board that is routed

Leave what works alone. Name the nets and parts, and never `unroute` all of it for a change in one corner.

```json
[
  { "do": "move", "part": "C12", "to": [42.5, 18.0], "fit": 1 },
  { "do": "repair" },
  { "do": "route", "nets": ["3V3", "GND"] },
  { "do": "deadEnds" }
]
```

`repair` leads what now clashes round what is in its way and leaves the rest of those nets; what it cannot, it routes again. The report's "Nets with other tracks or vias" should
name the nets you meant to touch, and no others.

To lay a routed board out all over again, take the routing up first and let `power` replace the zones:

```json
[
  { "do": "unroute" },
  { "do": "place" },
  { "do": "power", "replace": true },
  { "do": "route", "seconds": 300, "finish": true },
  { "do": "deadEnds" }
]
```

That throws away what a person did by hand, such as stitching vias and areas shaped for heat. Do it only when asked to.

## What to report

When you hand the board over, say:

- which file is the result, and which one it was made from;
- what `check` says, in numbers, before and after, and what is still wrong;
- each net that is still open, with the reason;
- each figure you assumed: currents, voltages, impedances, layer uses;
- what is under "To settle", and who has to answer it;
- whether any vias stand in pads and have to be filled and capped;
- what was not checked, from the end of the report, and that the board's own program still has to run its design rule check.

## What the tools do not know

- Heat, beyond how wide copper is for a current. Not what gets hot, nor where the air goes.
- Coupling between nets, losses, and what vias do to an impedance. For memory buses at speed and microwave structures use a tool that does.
- Whether an antenna, a filter or a coupler still does what it was drawn for.
- Insulation for people's safety. Creepage over slots and between layers is not looked at either.
- Silkscreen, solder mask and paste: the board's own program checks those.
- Whether parts fit in the case, beyond the height and distance rules the board has.
- The way of a current back through ground.
