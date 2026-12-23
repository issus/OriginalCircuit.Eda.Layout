using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>A connection still to be made between two pieces of a net.</summary>
/// <param name="NetName">The net.</param>
/// <param name="From">A place on one piece.</param>
/// <param name="To">The place nearest it on the other.</param>
public sealed record MissingConnection(string NetName, CoordPoint From, CoordPoint To)
{
    /// <summary>How far apart the two are.</summary>
    public Coord Length => Coord.FromRaw((int)Math.Round(NetGraph.Length(Pt.Of(From), Pt.Of(To))));
}

/// <summary>Finds what is left to route.</summary>
public static class Ratsnest
{
    /// <summary>Finds the shortest connections that would join up every net.</summary>
    /// <param name="board">The board.</param>
    /// <returns>One connection fewer than each net has pieces, by net.</returns>
    public static IReadOnlyList<MissingConnection> Find(IPcbDocument board) => Find(new LayoutBoard(board, new BoardRules(board)));

    internal static IReadOnlyList<MissingConnection> Find(LayoutBoard layout)
    {
        var missing = new List<MissingConnection>();
        foreach (var net in layout.ByNet.Where(n => n.Any(s => s.Source is IPcbPad)).Select(n => n.Key).Order(StringComparer.OrdinalIgnoreCase))
        {
            // Pads, vias and the ends of tracks stand for a piece.
            var pieces = BoardConnectivity.Islands(layout, net, []).Where(i => i.Any(s => s.Source is IPcbPad))
                .Select(i => i.Where(s => s.Zone is null).SelectMany(s => s.Source is IPcbPad p ? [Pt.Of(p.Location)] : s.Lines.Length > 0 ? new[] { s.Lines[0].A, s.Lines[^1].B } : []).Distinct().ToList()).ToList();
            if (pieces.Count < 2) continue;
            // Grow from the first piece, always by the nearest one left.
            var near = pieces.Select(_ => (D: double.MaxValue, From: default(Pt), To: default(Pt))).ToArray();
            var joined = new bool[pieces.Count];
            var last = 0;
            for (var n = 1; n < pieces.Count; n++)
            {
                joined[last] = true;
                for (var i = 0; i < pieces.Count; i++)
                {
                    if (joined[i]) continue;
                    foreach (var a in pieces[last])
                        foreach (var b in pieces[i])
                            if (NetGraph.Length(a, b) is var d && d < near[i].D) near[i] = (d, a, b);
                }
                last = Enumerable.Range(0, pieces.Count).Where(i => !joined[i]).MinBy(i => near[i].D);
                missing.Add(new MissingConnection(net, near[last].From.ToCoordPoint(), near[last].To.ToCoordPoint()));
            }
        }
        return missing;
    }
}
