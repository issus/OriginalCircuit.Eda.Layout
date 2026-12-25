# Checks and review

What `eda-layout check` and `review` find, what it means, and what to do about it. Every limit comes from the board's design rules, except where it says otherwise.

```
eda-layout check Board-2.PcbDoc --project Board.PrjPcb --each 50
eda-layout review Board-2.PcbDoc
```

## How to read a report

1. **Compare, do not count.** A board from a person has errors as well, such as mounting holes larger than a rule allows. What matters is what is *new* since the board you were given:
   `check --against`.
2. **Errors before warnings.** Errors break a design rule or leave a net open. Warnings may be meant: a connector over the board's edge is where it should be.
3. **Shorts, clearances and open nets first.** Others often go with them.
4. **One cause, many lines.** Twenty clearances in one place are one part that stands wrong, or one rule. Look at the place with `draw --area … --problems`.
5. **Heed the warning about vias.** `check --against`, `try` and `apply` say so when new vias are open and most of those before were covered with solder mask, or the other way
   round. It is no rule's error and does not change the verdict, but the board would be made so.
6. **Read "Not checked" at the end.** It lists the kinds of rules nobody here looked at, and rules whose scope was not understood. Those limits are not kept by the router
   either.

An error is made right by changing copper or places. Change the rule only if the limit itself is wrong, and say that you did.

## Errors

| Kind | What it means | What to do |
|------|---------------|------------|
| `Short` | Copper of two nets touches | Look at once: `show --at`. Take up the one that is wrong and route it again, or `repair` |
| `Unrouted` | A net is in pieces. The message names what is apart | `route` with `nets`. If zones join it, `pour` first. If it fails: [When a net fails](routing.md#when-a-net-fails) |
| `Clearance` | Copper of two nets is nearer than their rule allows, or copper is too near a drilled hole ("the hole of …") | `repair` with these nets; or `moveVia`, `delete` and `route`. A zone: `pour`. Between two pads of one part: its footprint or the rule is wrong for the part |
| `Width` | A track is narrower or wider than its rule allows | Route the net again with `replace`. If its rule is for an impedance, the width depends on the layer |
| `RoutingLayer` | A track is on a layer its net may not be routed on | Route it again with `replace` |
| `ViaSize` | A via's copper or hole is outside its rule | Route again, or place the via with `diameter` and `hole` |
| `HoleSize` | A hole is smaller or larger than the rule for holes. Mounting holes are often larger than a general rule | Ask whether the rule is meant for this hole |
| `AnnularRing` | Too little copper round a hole | A larger `diameter` or a smaller `hole` |
| `HoleToHole` | Two holes are too near each other, of one net too | `moveVia`; a larger `pitch` when stitching |
| `EdgeClearance` | Copper is too near the board's edge or a cut-out, or beyond it | Move it. For a zone, bring its outline in with `changeZone` |
| `Length` | A net is shorter or longer than its rule allows | Too long: move the parts closer, route it first. Too short: `tune` with a `target` |
| `MatchedLength` | Nets, pairs or signal paths that should match differ by more than allowed | `tune`: see [Lengths](routing.md#lengths) |
| `Pair` | The two tracks of a pair are too near each other, or run apart for too long | Route the pair again; make room at its pads: see [Pairs](routing.md#pairs) |
| `Topology` | A pad is on a branch, where the rule wants the pads joined one after another | Route again with the chips in a row, in the order the signal passes them |
| `ReturnPath` | A track has no whole copper beneath or above it, where a rule asks for it | Find what cuts the ground there: a slot, a track, a row of vias. Move that, or the track |
| `Current` | A net's copper carries less than was asked for. The message says from where to where, how much, and what limits it. Only looked at with `--project` or `--currents` | `power` or `route` with the currents known; a `zone` over the neck; more vias with `stitch` |

`Unrouted` and `Current` go by poured copper: a zone that is not poured joins nothing.

## Warnings

| Kind | What it means | What to do |
|------|---------------|------------|
| `Placement` | A part cannot, or perhaps should not, be where it is: see below | `move` with `fit`, `beside` |
| `DeadEnd` | A track or via leads nowhere. It is an antenna, and may be left from a net that was moved | `deadEnds`. A test point or a stub that is meant stays: name the other `nets` |
| `OffCentre` | A track ends on a via beside its centre. It is joined, but some programs stop measuring the net's length there | Route the net again, or `moveVia` by nothing: `"by": [0, 0]` brings the ends to the centre |
| `SplitZone` | A pour is in several pieces. The message has their sizes, and which nets cut it | Large pieces: `stitch` each to the net on another layer, or move the track that cuts. Small ones do little |
| `UnpouredZone` | A zone has no copper | `pour` with `"all": true`. If it stays empty, nothing of its net is in it, or it lies wholly under one that is poured before |

### What is wrong with a place

| Finding | What it means |
|---------|---------------|
| `CourtyardOverlap` | Its courtyard and another part's on the same side overlap. By a tenth of a millimetre, between small parts, that is often meant |
| `LeadUnderPart` | A pad with a hole comes through under a part on the other side |
| `OffBoard` | A pad, or all of it, is off the board or in a cut-out |
| `OverEdge` | Its courtyard reaches over the board's edge, as a connector's may |
| `NearEdge` | A pad is nearer the edge than its rule allows |
| `PadsTooNear`, `HolesTooNear` | A pad or hole is too near another part's |
| `OnCopper` | A pad is too near a track, via or other copper of another net |
| `InKeepout` | A pad is in a keepout |
| `Height` | It is higher or lower than its rule allows |
| `TooNear` | It is nearer another part than their rule allows, or does not fit under or over it |

## Review

`review` looks at a routed board as a person would who asks not whether it is joined, but whether it will work. None of this breaks a rule. Pour first.

| Kind | What it means | What to do |
|------|---------------|------------|
| `PartedPair` | The two nets of a pair go different ways, for more than 2 mm at each pair of pads (or what its rule allows) | Room at the pads, both nets routed again |
| `NeedlessVias` | A fast net goes through more vias than one trip to another layer and back takes | Route it first, with a higher `viaCost` |
| `NoReference` | A fast net runs for more than 2 mm with no supply's or ground's copper on a layer next to it | Another layer, or ground beneath it |
| `NoReturnVia` | A fast net changes to a layer with another reference, and no ground via is near | `returnVias` |
| `SpreadGroup` | Fast signals between the same parts are spread over more than two layers | `bus` with `layers` |
| `CutSupply` | Signals run through a supply's area for more than 2 mm in all, and cut it up | Route those nets elsewhere: another layer, or a higher place in the order |
| `Bottleneck` | Wide copper is joined to the rest of its net by thin tracks only | A `zone`, a wider `track`, or `stitch` to another layer |

If the review says "0 fast nets" and the board has some, its rules do not say so. Give them with [`rules`](rules-and-currents.md#interfaces) before you believe that all is well.

## What neither looks at

- Rules listed under "Not checked": mostly silkscreen, solder mask, paste, testpoints, thermals.
- Whether a rule is right. A clearance of 0.1 mm at 400 V passes if that is what the board asks for.
- Coupling, losses, noise and heat. Creepage.
- Whether the board does what the schematics say in any other way than being joined like them.

So the board's own program has to run its design rule check, and a person has to look at it, before it is made.
