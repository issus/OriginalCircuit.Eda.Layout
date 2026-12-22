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
- What is already on the board stays as it is. New tracks compete for space: they may cross at first, and each pass makes that
  dearer and routes again what is in conflict.
- Every step a track takes is measured against the true shapes, so fine-pitch pads need not lie on the grid.
- Vias go through the whole board. One in a small pad is a last resort (`ViaInPad`).
- What cannot be joined is reported with what walls it in.
- The same board and options give the same result every time, unless a time limit cuts it short.

Poured copper is not in the way, since it is poured again round the new tracks. Pour, route, pour, then route once more for what
the new pours leave open. Inner layers that one net's copper mostly fills are not routed on; name `Layers` to choose yourself.

Differential pairs are not routed yet; their nets are listed among the failures.

## Checks

```csharp
foreach (var v in ClearanceCheck.Run(board)) Console.WriteLine(v.Description);

var open = BoardConnectivity.Find(board).Where(net => net.Value.Count > 1);   // nets still in pieces
```

`BoardRules` answers what the rules say about one net: `TrackWidth(net, layer)`, `PairGap(net, layer)`, `ViaSize(net)`,
`MayRoute(net, layer)`.

## Building

The Abstractions repository is expected beside this one. To use it from elsewhere, set `EdaAbstractionsProject` in a
`Directory.Build.local.props`.

```
dotnet test OriginalCircuit.Eda.Layout.sln
```
