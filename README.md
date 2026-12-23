# OriginalCircuit.Eda.Layout

Checks and routes printed circuit boards of any EDA format, in .NET.

It works on `IPcbDocument` from [OriginalCircuit.Eda.Abstractions](https://github.com/issus/OriginalCircuit.Eda.Abstractions), which
gives a board's copper, holes, layers, outline, nets, zones, keepouts and design rules without saying which program made it. A
format library that implements it (AltiumSharp does) gets everything here.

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
  pads. `RoutingResult.Pairs` gives each pair's lengths and how much of it is coupled. A pair with no room for that, or with its
  pads next to each other, is routed as two nets.
- Every step a track takes is measured against the true shapes, so fine-pitch pads need not lie on the grid.
- Vias go through the whole board. One in a small pad is a last resort (`ViaInPad`).
- What cannot be joined is reported with what walls it in.
- The same board and options give the same result every time, unless a time limit cuts it short.

Poured copper is not in the way, since it is poured again round the new tracks. That can cut off pads the pour used to reach, so
a board with zones is routed and poured in turn until all is joined:

```csharp
var rounds = Autorouter.RouteAndPour(board, pour: () => altiumBoard.PourAll());
```

Each round may move what the ones before it laid. Inner layers that one net's copper mostly fills are not routed on; name `Layers`
to choose yourself.

## Checks

```csharp
foreach (var v in ClearanceCheck.Run(board)) Console.WriteLine(v.Description);

var open = BoardConnectivity.Find(board).Where(net => net.Value.Count > 1);   // nets still in pieces
```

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
lost its net gets back the one of the pads it joins. `RoutingRepair.FindDeadEnds` finds what leads nowhere on any board.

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

`Check` holds the board against its length, matched length and differential pair rules, by length or by delay as each rule asks. Delays come from the board's impedance profiles; where a net has none they are estimated from the stackup and marked `IsDelayEstimated`. A net between two pads is measured from pad centre to pad centre. Vias add neither length nor delay.

## Building

The Abstractions repository is expected beside this one. To use it from elsewhere, set `EdaAbstractionsProject` in a
`Directory.Build.local.props`.

```
dotnet test OriginalCircuit.Eda.Layout.sln
```
