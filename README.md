# OriginalCircuit.Eda.Layout

Checks and routes printed circuit boards of any EDA format, in .NET.

It works on `IPcbDocument` from [OriginalCircuit.Eda.Abstractions](https://github.com/issus/OriginalCircuit.Eda.Abstractions), which
gives a board's copper, holes, layers, outline, nets, zones, keepouts and design rules without saying which program made it. A
format library that implements it (AltiumSharp does) gets everything here.

## From the command line

```
eda-layout check Board.PcbDoc                                   what is wrong with it
eda-layout try Board.PcbDoc edits.json                          what a list of edits would do
eda-layout apply Board.PcbDoc edits.json --out Board-2.PcbDoc   does it, and saves the board if nothing is worse
eda-layout draw Board-2.PcbDoc --out pictures                   draws it, layer by layer
```

[Checking and editing a board from the command line](guides/agents/editing-boards.md) tells how, for people and for agents. The tool
is in `tools/` and opens Altium boards through AltiumSharp; another format needs one more case in `BoardFile`.

## Routing

```csharp
var result = new Autorouter(board, new RoutingOptions { Nets = ["SPI_CLK", "SPI_MOSI"] }).Route();

foreach (var failure in result.Failures)
    Console.WriteLine($"{failure.NetName}: {failure.From}: {failure.Reason} {string.Join(", ", failure.Blockers)}");

result.Apply(board);   // nothing is on the board until now
```

- Widths (per layer, and from impedance profiles), clearances (per net, layer and kind of object), via sizes, annular rings,
  routing layers, hole and edge distances all come from the board's design rules.
- What is already on the board stays as it is, unless `MayMove` lets a track or via make way. New tracks compete for space:
  they may cross at first, and each pass makes that dearer and routes again what is in conflict.
- Differential pairs run side by side at their rule's gap and width, change layers together, and part only for the legs to their
  pads. One that would run apart for longer than its rule allows is tried again from nearer its
  pads. `RoutingResult.Pairs` gives each pair's lengths and how much of it is coupled. A pair with no room for that, or with its
  pads next to each other, is routed as two nets.
- Every step a track takes is measured against the true shapes, so fine-pitch pads need not lie on the grid.
- Vias go through the whole board. One in a small pad is a last resort, unless `ViaInPad` is `Freely`: that is for boards made with
  vias filled and capped, and `RoutedVia.TouchesPad` tells which have to be.
- `LayerUses` says which layers are ground, supplies or for fast signals; left out, it is read from their names and what fills them.
  Nothing is routed on a ground layer, and no signal on one for supplies.
- What cannot be joined is reported with what walls it in.
- `ForNet` gives a net its own layers and place in the order. `Areas` makes parts of the board dearer, or shuts them, for some nets
  or all: digital nets out of the analogue corner, for one. Tracks with a controlled impedance keep over supply copper, and so off
  the splits between pours, unless the way round is much longer (`ReferenceGapCost`).
- The same board and options give the same result every time, unless a time limit cuts it short.

In what order, and how:

1. **A plan.** All nets are led through a coarse map of the board together and share out its room, layer by layer. What follows keeps to it where
   it can (`PlanFirst`).
2. **What matters most.** Differential pairs, then tracks between large pads and copper of nets with a large current (`Amperes`, or wide copper drawn
   already), then other nets with an impedance or a length to keep. These stay over whole reference copper and change layers as little as they can.
3. **The rest**, in ways between the obstacles instead of on a grid, so that tracks lie close together; `AnyAngle` lets them run at any angle.
   A search on a grid finds what is left over.
4. **Competition.** Tracks may cross at first; each pass makes crossing dearer and lays what is in conflict anew, pushing others aside.
5. **Tidying.** Detours that are no longer needed go, and tracks are as wide as their rules prefer wherever there is room.

Signals pay for cutting up ground and supply areas (`GroundCutCost`, `SupplyCutCost`), and for running between the pads of a part that a fast
signal goes through. Supplies get tracks of `SupplyWidth`, and their pads are led straight down to a layer that has their copper (`DropSupplies`).
Where `Amperes` tells a net's current, its tracks are as wide as that asks, and its vias as large or as many, as far as there is room: up to
four times `SupplyWidth`, beyond which it wants an area.

`Buses` keeps nets side by side, along a path you may give:

```csharp
new RoutingOptions { Buses = [new RoutingBus(["D0", "D1", "D2", "D3"]) { Path = [from, corner, to] }] }
```

Large parts are best led out first. `FanOut` gives each pad in the middle of a ball grid, and each supply pad, a via of its own beside it:

```csharp
var fan = FanOut.Plan(board, part);     // fan.Refused says which pads there was no room beside
fan.Apply(board);
```

Poured copper is not in the way, since it is poured again round the new tracks. That can cut off pads the pour used to reach, so
a board with zones is routed and poured in turn until all is joined:

```csharp
var rounds = Autorouter.RouteAndPour(board, pour: () => altiumBoard.PourAll());
```

Each round may move what the ones before it laid. With `MakeWay` it may also move what was on the board before and walls a
connection in, as long as fewer are then left open. A net that comes apart again when it is poured is next joined between its
pads, tracks and vias, which no pour can undo. Inner layers that one net's copper mostly fills are not routed on; name `Layers`
to choose yourself.

`RoutingFinish.Run(board, pour)` then adds the ground vias that fast signals need where they change layers, and matches lengths.

### Is it good?

A board where all is joined can still be a bad one. `RoutingReview.Of(board).Remarks` lists pairs that part, vias that could be spared, fast
tracks without copper beneath, layer changes without a ground via, groups spread over many layers, supply areas cut by tracks, and wide
copper joined by thin tracks only. Look at the board as well (see Views), with its zones poured.

## From the schematics

`DesignIntent` reads from a netlist how parts belong together, with no more to go by than how the sheets are drawn:

```csharp
var intent = DesignIntent.Read(netlist);        // any INetlist: in AltiumSharp, from ProjectNetlistBuilder
// intent.Attachments   which capacitor, resistor or crystal is for which pin of which chip
// intent.Loops         the parts a converter's or motor drive's switched current goes through
// intent.Rails         the supplies, and what makes and uses them
// intent.Bundles       nets that go from the same part or sheet to the same other
```

The steps that come before routing go by it:

```csharp
var places = PlacementPlan.Make(board, new PlacementOptions { Intent = intent });
foreach (var move in places.Moves) Console.WriteLine(move);
places.Apply(board);

var power = PowerPlan.Make(board, new PowerPlanOptions { Intent = intent });
power.Apply(board);
pour();
Autorouter.RouteAndPour(board, pour, new RoutingOptions { Areas = power.KeepOff });
```

- **`PlacementPlan`** brings small parts to the pins they are for, and nudges, turns or swaps others where the plan of the whole board's
  routing gets shorter by it. Parts that are `Locked` stay, and so do connectors, buttons and test points unless `MayMove` says otherwise.
- **`PowerPlan`** makes areas instead of tracks for what carries current: whole layers of ground, supplies dividing the layers given to
  them, the loops of converters close round their parts, and ground over what is left of the outer layers. `Gaps` tells which pads an
  area could not reach.
- **`BoardPlan`** is the plan the router begins with, to be had by itself in seconds: `TightSpots` are the places where more tracks
  want through than fit.

## High frequencies

```csharp
CornerRounding.Plan(board, ["RF_IN"]).Apply(board);                                       // corners to arcs
new ViaStitcher(board).Fence(["RF_IN"], "GND", new FenceOptions { Frequency = 10 }).Apply(board);   // ground vias along both sides
```

There is no field solver here. Impedances are those of the board's profiles, delays come from its stackup, and nothing is known of coupling: check
memory buses and microwave structures with a tool that does.

## Lists of edits

What the command line does is there in code, on any board:

```csharp
var run = BoardEdits.Parse(json).Run(board, pour: zones => altiumBoard.Pour(zones.Cast<PcbPolygon>()));
Console.WriteLine(run.ToText());                          // each edit with its notes, then what changed
if (run.Change?.Verdict == Verdict.Better) await board.SaveAsync(path);
```

`BoardReport.Of(board)` runs every check here and notes where nets, parts and zones stand. `BoardComparison.Between(before, after)`
gives the problems that are new and gone, the nets whose copper changed, with their lengths and delays, and whether the board is better.

## Channels

A sheet of the schematic that is on the board several times need be laid out only once:

```csharp
var drivers = BoardChannels.Find(board)[0];               // Channels, each with a Name and its Parts
var copy = ChannelCopy.Plan(board, drivers.Channels[0], drivers.Channels.Skip(1).ToList());
foreach (var t in copy.Targets)
    Console.WriteLine($"{t.Channel.Name}: {t.Moves.Count} parts move, {t.Findings.Count} things in the way, still to route: {string.Join(", ", t.NetsToRoute)}");
copy.Apply();
```

Parts are matched by `IPcbComponent.SchematicPath`. Tracks, arcs, vias and local zones within the channel are copied to the copy's own
nets, and what differs there is taken up; what leads out is left to be routed. A copy that is alike already stays untouched.

## Checks

```csharp
foreach (var v in ClearanceCheck.Run(board)) Console.WriteLine(v.Description);

var open = BoardConnectivity.Find(board).Where(net => net.Value.Count > 1);   // nets still in pieces
```

`RuleCheck.Run(board)` holds widths, routing layers, via and hole sizes, annular rings, distances between holes and to the board's edge
against their rules.

`BoardRules` answers what the rules say about one net, in one object:

```csharp
var rules = new BoardRules(board);
var usb = rules.For("USB_P", layer: 1);   // Role, Width, Clearance, ViaDiameter, ViaHole, Impedance, DelayPerMillimetre,
                                          // Pair, Partner, PairGap, MaxUncoupledLength, MatchedWith, MayRoute
```

`ClearanceProbe` tells what a track or via would be too near before it is on the board:

```csharp
var probe = new ClearanceProbe(board);
foreach (var hit in probe.Track(from, to, width, layer: 1, net: "SCL"))   // the worst first
    Console.WriteLine($"{hit.Gap.ToMm()} mm from {hit.Description}, not {hit.Required.ToMm()} ({hit.Rule})");
```

## Repair

After parts have moved, some routing no longer fits:

```csharp
var plan = RoutingRepair.Plan(board);          // changes nothing
foreach (var clash in plan.Clashes) Console.WriteLine(clash.Description);

plan.Apply();                                  // or move the part instead, and plan again
Autorouter.RouteAndPour(board, pour, new RoutingOptions { Nets = plan.Nets });
```

The plan takes up the tracks, arcs and vias that clash and what then leads nowhere, back to the nearest junction, and leaves the
rest of the net. A differential pair goes whole, both nets of it (`KeepPairsWhole`). `Keep` names what must stay. Copper that has
lost its net gets back the one of the pads it joins. `RoutingRepair.FindDeadEnds` finds what leads nowhere on any board;
`TakeDeadEnds` takes it up, and cuts tracks back to the last thing they join.

## Placement

```csharp
var placement = new BoardPlacement(board);
foreach (var f in placement.Check()) Console.WriteLine(f.Message);      // "The courtyards of C18 and C17 overlap by 1.1 mm"

// Beside another part, courtyard to courtyard, turned by 90 degrees; look before moving.
var pose = placement.Beside(c1, Direction.Right, u1, gap, pose: placement.PoseOf(c1) with { Rotation = 90 });
if (placement.Try(c1, pose).Count == 0) placement.Place(c1, pose);
```

- `Check` and `Try` find courtyards that overlap (and by how much), leads that come through under a part on the other side, pads too
  near pads, tracks, vias, holes, keepouts and the board's edge, parts off the board or over its edge, and parts that break a
  height or component clearance rule. A part that draws no courtyard is taken as the ground its pads and body cover.
- `WithPadAt` lines up a pad with a place, in X, in Y or both. `MoveGroup` moves parts as a block, with the tracks and vias that
  join only them; `TryGroup` looks first.
- `BoardPlacement.Loop(pads)` measures the loop a converter's current takes: its area and length, in straight lines between pads.
- `PathFrom(pad)` lists a net's pads in the order its copper reaches them, each with the pad it lies behind, to see that
  protection comes first.
- `Facing(connector)` tells whether a connector opens towards the nearest edge of the board. It works out the opening from how far the
  body reaches beyond the pads; give the direction yourself for one that stands upright.
- `PadPositions` notes where the pads are, to list the parts whose pads turned when footprints were changed.

What a moved part was joined to stays behind; see Repair.

## Lengths

```csharp
var lengths = new BoardLengths(board);
var clock = lengths.Net("CLK");                       // Length, Delay in picoseconds, ByLayer, Vias, IsJoined
var usb = lengths.Pair(board.DifferentialPairs[0]);   // CoupledLength, UncoupledLength, LeastGap
foreach (var f in lengths.Check()) Console.WriteLine(f.Message);
```

`Check` holds the board against its length, matched length and differential pair rules, by length or by delay as each rule asks. Delays come from the board's impedance profiles; where a net has none they are estimated from the stackup and marked `IsDelayEstimated`. A net between two pads is measured from pad centre to pad centre. `Length` and `Delay` leave vias out, as programs that match lengths do; `ViaDelay` and `PhysicalDelay` have them in, and `DeadEnds` is what leads nowhere.

`lengths.Between(from, to)` measures from pad to pad along the copper, and through parts in series, such as the resistor between two chips.

### Vias, currents and zones

```csharp
var stitcher = new ViaStitcher(board);
var thermal = stitcher.Stitch(pad, new StitchOptions { Pitch = Coord.FromMm(1.2) });     // or an area and a net
foreach (var r in thermal.Refused) Console.WriteLine($"{r.Location}: {r.Reason}");
var returns = stitcher.ReturnVias();                      // ground vias beside signals that change their reference layer
thermal.Apply(board);

foreach (var p in CurrentCheck.Run(board, "5V", current: 3).Where(p => !p.IsEnough))
    Console.WriteLine($"{p.From} to {p.To} carries {p.Capacity:0.0} A: {string.Join(" and ", p.Limits.Select(l => l.Description))}");

foreach (var z in ZoneCheck.FindSplits(board)) Console.WriteLine(z.Description);   // pours cut in pieces, and by which nets
```

- A via is placed only where it keeps every rule and joins copper of its net on two layers or more.
- `CurrentCheck` counts tracks, vias and pours side by side together, and finds the narrowest place on the way. Capacities are by
  IPC-2221, for a rise of 10 K unless told otherwise. It says what the copper can carry, not how the current divides.

### Tuning

```csharp
LengthTuner.MatchToRules(board);                          // every matched length rule, in as many goes as it takes

var tuner = new LengthTuner(board, new TuningOptions { Corners = MeanderCorners.Rounded });
var result = tuner.TuneToRules();                         // the same in one go, to look at before it is on the board
// or: tuner.MatchDelays(["DQ0", "DQ1", "DQ2"], tolerance: 2);
// or: tuner.MatchLengths(["USB0", "USB1"], Coord.FromMm(0.1));   nets or differential pairs

foreach (var n in result.Lengths.Where(n => n.Reason is not null)) Console.WriteLine($"{n.Name}: {n.After} of {n.Target}. {n.Reason}");
result.Apply(board);                                      // then pour the zones again
```

- Meanders go to both sides of the straight parts of a track, the longest first, as high as there is room for by the clearance rules, over as
  many parts as it takes. What is short by more than the tolerance is brought to the middle of what the tolerance allows.
- A differential pair is lengthened as one: both tracks keep their gap and gain the same. The two nets are evened out where one of
  them runs alone first, then by low bows away from the other.
- A net's own length rule is never exceeded. What could not be matched is listed with the reason.

## Views

`BoardView` draws part of a board, and nothing outside it, on any `IRenderContext`:

```csharp
var view = new BoardView(board, new BoardViewOptions
{
    Area = new CoordRect(from, to), Scale = 40, Layers = [1, 2], Highlight = ["USB_P", "USB_N"], ShowRatsnest = true,
    Marks = ClearanceCheck.Run(board).Select(v => new ViewMark(v.At)).ToList(),
});
await new RasterRenderer().RenderAsync(view.Draw, "area.png", new RenderOptions { Width = view.Width, Height = view.Height });
```

`Ratsnest.Find(board)` lists the shortest connections still to be made.

## Building

AltiumSharp is expected beside this repository, with its submodules: the command-line tool uses it, and all is built on the copy of
Abstractions within it. The library alone needs only the Abstractions repository beside it. To use either from elsewhere, set
`AltiumProject` and `EdaAbstractionsProject` in a `Directory.Build.local.props`; both must come to the same copy of Abstractions. The
tool's pictures are drawn by Eda.Rendering, which it takes from within AltiumSharp unless `EdaRasterProject` names another.

```
dotnet test OriginalCircuit.Eda.Layout.sln
```
