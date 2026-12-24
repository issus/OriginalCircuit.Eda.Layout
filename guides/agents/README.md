# Laying out and routing boards: guides for agents

These guides are for an agent (or a person) who lays out and routes printed circuit boards with `eda-layout`, the command-line tool of
OriginalCircuit.Eda.Layout. No code is needed. They state what the tools do, every parameter with its default, how to read what comes
back, and what the tools do not know, so that you do not promise it.

The test suite holds these guides against the code: every edit and field, command option, routing option and kind of problem has to be in
them, and every list of edits in them has to be one the tool accepts.

## The guides

| Guide | Use it to |
|-------|-----------|
| [Laying out a board](laying-out-a-board.md) | Take a board from its schematics to finished copper: what to ask, what to do in which order, how to judge it, what to do when stuck. **Start here for a whole board.** |
| [Checking and editing from the command line](editing-boards.md) | Learn the way of working: check, try, apply, compare; how a list of edits is written and what it tells. **Start here for a change to a board.** |
| [Routing](routing.md) | Know how the router works, every parameter it has, buses, pairs, lengths, RF, and what to do about a net that fails |
| [Design rules and currents from the schematics](rules-and-currents.md) | State voltages, interfaces and currents once, in the schematic, and have the router and the checks keep to them |
| [Edits](edits.md) | Look up an edit: each field, its unit and default, an example, what it leaves behind |
| [Commands](commands.md) | Look up a command: options, exit codes, the JSON it gives |
| [Checks and review](checks.md) | Look up a problem: what it means, whether it matters, what to do about it |

## Where to look

| I want to | Look at |
|-----------|---------|
| Install the tool | [editing-boards](editing-boards.md#the-tool) |
| Lay out and route a new board | [laying-out-a-board](laying-out-a-board.md) |
| Know what to ask the board's owner before I begin | [laying-out-a-board: What to settle first](laying-out-a-board.md#what-to-settle-first) |
| Choose what each layer is for | [laying-out-a-board: Layers](laying-out-a-board.md#layers) |
| Place parts, or move one | [laying-out-a-board: Placement](laying-out-a-board.md#placement), [edits: Parts](edits.md#parts) |
| Know whether the board can be routed at all, in seconds | [commands: plan](commands.md#plan) |
| Route a few nets again | [routing: Route again](routing.md#route-again) |
| Route a memory bus, a pair, an RF line | [routing](routing.md#buses) |
| Match lengths | [routing: Lengths](routing.md#lengths) |
| Put vias in pads | [routing: Vias in pads](routing.md#vias-in-pads) |
| Lay copper for supplies and converters | [laying-out-a-board: Power](laying-out-a-board.md#power), [edits: power](edits.md#power) |
| Say what a part draws | [rules-and-currents: Currents](rules-and-currents.md#currents) |
| Give the board the rules of DDR, USB, HDMI and others | [rules-and-currents: Interfaces](rules-and-currents.md#interfaces) |
| Copy a channel that is on the board several times | [editing-boards: Copying a channel](editing-boards.md#copying-a-channel) |
| Understand a problem in the report | [checks](checks.md) |
| See what the board looks like | [commands: draw](commands.md#draw), [laying-out-a-board: Look at it](laying-out-a-board.md#look-at-it) |

## Ten rules

1. **Never write over the board you were given.** Every step goes to a new file, and the last is held against the first.
2. **`try` before `apply`.** It costs seconds, and tells all that would change.
3. **Rules before copper.** The router, the checks and the board's own program all go by the board's design rules. A limit that is only in your
   head is kept by nobody.
4. **State facts where they stay.** Voltages and currents belong in the schematic, on the net or the part, not in one command line.
5. **Ask, do not guess**, what "To settle" lists. If you have to go on with a guess, say that it is one, every time you report.
6. **Lock what a person has placed** for a reason: connectors, buttons, antennas, mounting holes.
7. **Placement decides.** Where `plan` says that more wants through than fits, move parts. No setting of the router makes room.
8. **"All is joined" is not "done".** Read the whole report, run `review`, and look at a picture of every layer.
9. **Pour before you judge.** Zones that were not poured join nothing and hide what is wrong.
10. **Say what was not checked.** The report ends with a list of it: pass that on, and let the board's own program run its design rule check.
