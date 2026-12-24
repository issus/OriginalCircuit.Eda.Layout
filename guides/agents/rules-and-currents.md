# Design rules and currents from the schematics

What a board has to keep, and what flows on it, is stated once, in the schematic. From there it becomes design rules of the board and widths of copper, and
the router, the checks and the board's own program all go by the same.

```
eda-layout rules Board.PcbDoc --project Board.PrjPcb      # what the board lacks; changes nothing
eda-layout currents Board.PrjPcb                          # what flows, and what is not told
```

Neither command changes a file. The [`rules` edit](edits.md#rules) puts the rules on the board; currents are used wherever a list is run with `--project`.

## What to state in the schematic

| On | State | Such as | For |
|----|-------|---------|-----|
| A net | A directive (parameter set) with a voltage | `Voltage` = `48V` | Clearances, and what converters take |
| A part with one supply | `Current` | `250mA` | Widths, areas, vias, the current check |
| A part with several supplies | `Current` and the pin's name or number, or the net | `Current VDDIO` = `80mA` | The same, for each |
| A regulator | `Current` and its output net | `Current 3V3` = `2A` | What the supply is made for, where its parts do not state all |
| A switching regulator | `Efficiency` | `92%` | What it takes from its input. 85 % when it does not say |
| A motor's connector | `Current` | `20A` | The current of a phase |
| A connector that feeds another board | `Current` and the net | `Current 5V` = `1.5A` | As any load |

Values take `A`, `mA`, `uA`, or a number alone for amperes. Where a text has several, the largest counts. The parameters may be on the part in the schematic or in its
library.

**A current is stated on the part that draws it, never on a net.** A rail that feeds four regulators and a chip carries the sum at its source and only a
share on each branch. Stated on the net, every branch would have to carry all of it.

If you cannot change the schematics, give the same with each command: `--volts VBATT=48`, `--loads IC5.VDD=0.5,J3=2`, or in a list of edits:

```json
{
  "loads": { "IC5.VDD": 0.5, "J3": 2 },
  "edits": [ { "do": "rules", "volts": { "VBATT": 48 } } ]
}
```

Then have it put into the schematic, or the next one to work on the board will not have it.

## Voltages

- They come from voltage directives on nets, and from names that tell them: `3V3`, `+12V`, `VDD_1V8`, `5V_USB`, `-5V`.
- Nets above **30 V** get a clearance rule by IPC-2221, for outer layers, inner layers and pads, unless the board's rules keep more already.
- Above 60 V a remark says that the voltage is dangerous to people. **The clearances made here are for the board to work, not for safety.** Those that protect people come from a
  person who knows the standard that applies: add them with `addRule`.
- The gate drive and bootstrap nets of a half bridge ride on the switching node: they are taken to be up to 15 V above it.
- A supply whose voltage nothing tells is listed under "To settle".

## Copper beside holes

A drill may wander, so makers ask for more room between a hole and copper of another net than between two tracks: often 0.2 mm or more. Few boards have a rule
for it, and without one **no check tells**: a mounting hole without copper keeps only the plain clearance, perhaps 0.1 mm. Give it to every clearance rule the board has,
then pour the zones again and check:

```json
[
  { "do": "rule", "name": "Clearance", "holeToCopper": 0.2 },
  { "do": "pour", "all": true }
]
```

- It is measured from the edge of the drilled hole, not from the copper round it. It goes for holes without copper, for plated ones and for vias.
- `route`, `bus`, `fanOut`, `stitch`, `fence`, `pour` and `check` all keep to it. Within one part it is the footprint's business.
- In Altium it is the Hole row of the clearance rule's matrix, so Altium's own check looks for it too.
- A rule has one distance for all of its holes. If the maker gives several, take the largest that the board has room for.

## Interfaces

Known are DDR3, DDR4, LPDDR4, HyperBus, QSPI, RGMII, SGMII, Ethernet, USB2, USB3, HDMI, DisplayPort, PCIe, SATA, MIPI, JESD204, LVDS, ULPI, SD, parallel Video, Clock and RF. MII and
RMII are known and ask for nothing.

They are told by the names of the pins they join, and by what the parts are. The board then gets, as far as it lacks them:

- differential pairs, with width and gap for their impedance on each layer, worked out for the board's stackup;
- widths for impedances of single tracks;
- matched lengths: within a pair, a byte lane, a bus; and the greatest length;
- signal paths, where lengths count from chip to chip through series parts;
- net classes, the layers they are to run on, and return path rules.

```json
[
  { "do": "rules", "parts": { "J5": "USB3", "IC2": "none" }, "narrowest": 0.09 }
]
```

| Field, option | What it is for |
|---------------|----------------|
| `volts`, `--volts` | Voltages of nets the schematics do not tell |
| `parts`, `--parts` | What is at a part whose pins do not tell it, by the name of an interface; `none` for a part that was taken for one it is not |
| `library`, `--library` | Other limits, or interfaces of your own: see below |
| `narrowest`, `--narrowest` | The least track and gap for an impedance: 0.1 mm, or less where the board's rules allow less |
| `voltages`, `interfaces` | `false` leaves that half out (edit only) |
| `replace`, `--replace` | Gives rules of the same name what they would have now. Otherwise rules the board has stay as they are |

### What to do with "To settle"

A person has to answer these. Pass them on, with your proposal:

| Remark | Answer it with |
|--------|----------------|
| A voltage is not told | A directive on the net, or `volts` |
| A rule of the board asks something else than the interface | Whichever is right. The board's rule stands until it is changed or `replace` is given |
| A net is left out of its group's rule | Add it to the class in the board's program |
| A pair's two nets are crossed at a part | Correct the schematic, unless the chip can swap them |
| An impedance cannot be had on a layer | Another stackup, a narrower limit (`narrowest`), or keeping the net off that layer |

### Where a limit is from

Each limit names its source. A chip's guide goes before what is usual for the interface. **Where it says "general practice", or names the guide of
another chip, look into the guide of the chip that is there** and give its figures:

```json
[
  {
    "do": "rules",
    "library": [
      { "name": "DDR3", "limits": { "single": { "ohms": 45, "from": "the processor's hardware guide" } } },
      { "name": "USB2", "limits": { "pair": { "within": "0.5 mm", "from": "the processor's hardware guide" } } }
    ]
  }
]
```

What you do not give stays as it was. For the command line put the same list into a file: `--library limits.json`.

### An interface of your own

```json
[
  {
    "do": "rules",
    "library": [
      {
        "name": "ScanBus",
        "title": "bus of the scanner board",
        "signals": { "D": "SC_D{i}", "CK": "SC_CK{p}" },
        "pairs": ["CK"],
        "needs": ["D*4", "CK"],
        "limits": {
          "single": { "ohms": 50, "from": "the scanner's data sheet" },
          "pair": { "ohms": 100, "within": "5 ps", "from": "the scanner's data sheet" },
          "groups": [{ "name": "data", "of": ["D", "CK"], "within": "50 ps", "from": "the scanner's data sheet" }],
          "longest": { "length": "120 mm", "from": "the scanner's data sheet" }
        }
      }
    ]
  }
]
```

| Field | What it is |
|-------|------------|
| `name`, `title` | How it is called, and in words |
| `like` | The name of another whose signals and limits it has, where it does not give its own |
| `parts` | A pattern a part's value, description or library name has to match |
| `signals` | Its signals, each with a pattern for the **names of pins**. `{i}` stands for a number, `{p}` for what tells the halves of a pair apart (P and N, + and -, and so on), `{n}` for the mark of a signal that is low when active. Groups `(?<l>…)` and `(?<c>…)` tell lanes and channels apart |
| `nets` | The same for the names of nets, where pins do not tell |
| `pairs` | Which signals are pairs |
| `needs` | What has to be there for it to be this interface: `D*8` is eight of `D` |
| `marks`, `without` | Signals that only serve to tell it by, and signals that must not be there |
| `each`, `pooled` | `true`: each pair is an interface by itself; all lines on the board are taken together |
| `limits.single` | `ohms` of single tracks |
| `limits.pair` | `ohms` of pairs, and `within`: how far the two may differ |
| `limits.groups` | What has to match: `name`, `of` (signals), `within`, and `byLane`, `byChannel` for each byte or channel by itself, `chain` for joining the chips one after another |
| `limits.longest` | The greatest `length` |
| `limits.notes` | What to tell the person who asks for the rules |
| `from` | At each limit: who asks it |
| `hosts` | Other limits for certain chips: `parts` (a pattern for the part's number) and `limits`. They go before the others when such a part is at either end |

Patterns are regular expressions for the whole name, which is held against them in capitals. An entry with a name that is known and nothing but `limits` and `hosts` changes what that
interface asks; one with `signals` takes its place. Amounts are texts with a unit: `5 mil`, `0.1 mm`, `1 in`, `10 ps`, `1 ns`.

### On a board that is routed already

New rules find what was not looked at before: more errors after `rules` do not mean worse copper. Compare later versions with the board that has the
rules, not with the one before.

## Currents

```
eda-layout currents Board.PrjPcb                                          # what is known, and what is not told
eda-layout currents Board.PrjPcb --loads IC5.VDD=0.5,J3=2 --volts VIN=12  # trying figures
eda-layout check Board.PcbDoc --project Board.PrjPcb                      # whether the copper can carry it
```

From what the parts state it works out the rest, back to front:

- a linear regulator takes what it gives; a switching one takes what it gives by the two voltages and its efficiency;
- ferrites, fuses, inductors and series resistors of up to 0.5 Ω carry what is behind them;
- the phases of a motor take what they need from the supply by turns;
- the result is held against the rating in the part's library entry, if it has one (`Current Rating`, `Rated Current`).

Where a part states nothing, a supply current in its library entry counts (`Supply Current`, `Current - Supply`, `Current Consumption`). What nobody has stated is listed, not guessed. Take it from the data
sheet: the largest there is in this use, not the absolute maximum. Say so if it is a guess.

**What uses them**: `power`, `fanOut` and `route` make each branch as wide, and its vias as large or as many, as its share asks and there is room for. The check tells where one is
too narrow: "3V3 is to bring 2 A from L4 to IC7, and 1.4 A go through a neck 0.4 mm wide".

`currents` in a list, or `--currents`, states a current for a net instead: `{"currents": {"5V": 3}}` asks 3 A of the way to each part. Use it for what no part
tells, with what the largest single load draws and not the sum.

How much copper carries is worked out by IPC-2221, for 10 K warmer than the board. That is cautious for inner layers. About what it comes to, with copper of 35 µm:

| Current | Outer layer | Inner layer |
|---------|-------------|-------------|
| 0.5 A | 0.12 mm | 0.30 mm |
| 1 A | 0.30 mm | 0.78 mm |
| 2 A | 0.78 mm | 2.03 mm |
| 3 A | 1.37 mm | 3.56 mm |
| 5 A | 2.77 mm | 7.19 mm |
| 10 A | 7.19 mm | 18.72 mm |
| 20 A | 18.72 mm | 48.69 mm |

A via with a 0.3 mm hole carries about 1.4 A, one with a 0.2 mm hole about 1 A. Copper is taken as 35 µm thick where the stackup does not say, and the plating of holes as 20 µm. The way back through ground is not followed: see to that yourself where
currents are large.

## How parts and nets are told

The tools go by the way schematics are usually drawn. If `intent` gets something wrong, it is mostly one of these.

| Is taken for | If |
|--------------|----|
| Capacitor, resistor, inductor | `C`, `CP`; `R`, `RS`, `RT`; `L`, `FB`, with 4 pins at most |
| Diode, crystal | `D`, `LED`, `TVS`, `ZD`; `Y`, `X`, `XTAL` |
| Transistor | Pins named gate, drain and source, or base, collector and emitter; or `Q`, `T`, `M` with 3 to 9 pins |
| Connector, switch | `J`, `P`, `CN`, `CON`, `SW`, `S`, `K` |
| Fuse; test point | `F`, `FU`, `PTC` with 2 pins; `TP` |
| Chip | Anything else with 3 pins or more |
| What a regulator gives | A pin of the type power output, or named `OUT`, `VOUT`, `VREG`, `VO` |
| A supply, a ground | See [Which nets are what](routing.md#which-nets-are-what) |
| A value | The comment, or the parameters `Value`, `Capacitance`, `Resistance`, `Inductance`: `10uF`, `100n`, `4.7k` |

The surest sign that parts belong together is that they are drawn together, joined by wires on one sheet. A capacitor drawn at its pin is placed at that pin. One that is
drawn in a row of others in a corner of the sheet, joined by the supply's name, only tells its net: it goes to the nearest chip on that sheet.
