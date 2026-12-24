using System.Numerics;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>A sheet of insulation beside a track.</summary>
/// <param name="Thickness">How thick it is.</param>
/// <param name="Permittivity">Its relative permittivity.</param>
public readonly record struct Slab(Coord Thickness, double Permittivity);

/// <summary>What a track, or a pair of them, looks like cut across.</summary>
/// <param name="Width">How wide each track is.</param>
/// <param name="Gap">The gap between the two of a pair; null for a single one.</param>
/// <param name="Thickness">How thick the copper is.</param>
public sealed record TrackSection(Coord Width, Coord? Gap, Coord Thickness)
{
    /// <summary>What lies between the track and the layer its return current is on, the nearest first.</summary>
    public required IReadOnlyList<Slab> Below { get; init; }

    /// <summary>What lies on the other side, the nearest first. Under air it is the solder mask, or nothing.</summary>
    public IReadOnlyList<Slab> Above { get; init; } = [];

    /// <summary>Whether there is copper for the return current on that side as well. When not, there is air.</summary>
    public bool IsClosed { get; init; }
}

/// <summary>What a track is to a signal.</summary>
/// <param name="Ohms">Its impedance: of a pair the differential one.</param>
/// <param name="Delay">How long a signal takes along it, in picoseconds per millimetre.</param>
public readonly record struct TrackImpedance(double Ohms, double Delay);

/// <summary>Works out impedances. Give rule planning another one to have them from a better solver.</summary>
public interface IImpedanceSolver
{
    /// <summary>Works out the impedance of a track or pair.</summary>
    /// <param name="section">What it looks like cut across.</param>
    /// <returns>Its impedance and delay.</returns>
    TrackImpedance Solve(TrackSection section);
}

/// <summary>
/// Works out impedances from the electric field round a track, at rest, on a mesh finest at the copper's edges. It leaves out what
/// changes with frequency, copper on the track's own layer, and the slope of etched sides, so take a few per cent off its word,
/// and have the board's maker work out the final widths.
/// </summary>
public sealed class StaticFieldSolver : IImpedanceSolver
{
    private const double LightDelay = 3.33564;      // picoseconds per millimetre in vacuum

    /// <summary>How fine the mesh is: how many steps the copper's thickness has at an edge.</summary>
    public int Fineness { get; init; } = 5;

    /// <inheritdoc/>
    public TrackImpedance Solve(TrackSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        if (section.Width <= Coord.Zero || section.Thickness <= Coord.Zero || section.Gap <= Coord.Zero || section.Below.Sum(s => s.Thickness.ToMm()) <= 0)
            throw new ArgumentException("A track needs a width, a thickness and insulation below it, and a pair a gap.", nameof(section));
        var mesh = new Mesh(section, Fineness);
        double with = mesh.Capacitance(true), without = mesh.Capacitance(false);
        var ohms = LightDelay * 1e-12 / 8.8541878e-15 / Math.Sqrt(with * without);      // both by the permittivity of vacuum, 8.854e-15 F/mm
        return new TrackImpedance(section.Gap is null ? ohms : 2 * ohms, LightDelay * Math.Sqrt(with / without));
    }

    // Half of the section: a single track is the same on both sides of its middle, and between a pair driven against each other
    // there is a line without voltage.
    private sealed class Mesh
    {
        private readonly double[] _x, _y;
        private readonly double[] _permittivity;        // of the cells
        private readonly bool[] _track;                 // of the nodes
        private readonly bool _isPair, _isClosed;

        public Mesh(TrackSection s, int fineness)
        {
            (_isPair, _isClosed) = (s.Gap is not null, s.IsClosed);
            double left = _isPair ? s.Gap!.Value.ToMm() / 2 : 0, right = left + (_isPair ? s.Width.ToMm() : s.Width.ToMm() / 2);
            double thick = s.Thickness.ToMm(), below = s.Below.Sum(b => b.Thickness.ToMm()), above = s.Above.Sum(b => b.Thickness.ToMm());
            double bottom = below, top = below + thick;
            if (!_isClosed) above = Math.Min(above, thick);         // solder mask is thin
            var reach = _isClosed ? 8 * Math.Max(below, above) : 25 * below;
            var end = _isClosed ? top + above : top + 25 * below;

            var xs = new List<double> { left, right, right + reach };
            if (_isPair) xs.Add(0);
            var ys = new List<double> { 0, bottom, top, end };
            for (double y = bottom, i = 0; i < s.Below.Count - 1; i++) ys.Add(y -= s.Below[(int)i].Thickness.ToMm());
            if (_isClosed) for (double y = top, i = 0; i < s.Above.Count - 1; i++) ys.Add(y += s.Above[(int)i].Thickness.ToMm());
            else if (above > 0)
            {
                ys.AddRange([bottom + above, top + above]);
                xs.Add(right + above);
                if (left > above) xs.Add(left - above);
            }
            var step = Math.Min(thick, Math.Min(right - left, below)) / fineness;
            (_x, _y) = (Lines(xs, [left, right], step), Lines(ys, [bottom, top], step));

            _permittivity = new double[(_x.Length - 1) * (_y.Length - 1)];
            for (var j = 0; j < _y.Length - 1; j++)
                for (var i = 0; i < _x.Length - 1; i++)
                    _permittivity[j * (_x.Length - 1) + i] = At((_x[i] + _x[i + 1]) / 2, (_y[j] + _y[j + 1]) / 2);
            _track = new bool[_x.Length * _y.Length];
            const double near = 1e-9;
            for (var j = 0; j < _y.Length; j++)
                for (var i = 0; i < _x.Length; i++) _track[j * _x.Length + i] = _x[i] >= left - near && _x[i] <= right + near && _y[j] >= bottom - near && _y[j] <= top + near;

            double At(double x, double y)
            {
                if (y < bottom) return Through(s.Below, bottom - y);
                if (_isClosed) return y > top ? Through(s.Above, y - top) : (s.Below[0].Permittivity + s.Above[0].Permittivity) / 2;       // what has flowed in beside it
                if (above <= 0) return 1;
                // The mask covers the board and the track as thick everywhere.
                var beside = Math.Max(left - x, x - right);
                return y < bottom + above || beside < above && y < top + above ? s.Above[0].Permittivity : 1;
            }
            static double Through(IReadOnlyList<Slab> slabs, double depth)
            {
                foreach (var slab in slabs)
                    if ((depth -= slab.Thickness.ToMm()) <= 0) return slab.Permittivity;
                return slabs[^1].Permittivity;
            }
        }

        // Lines through all the places given, close to each other at the copper's edges and ever wider apart away from them.
        private static double[] Lines(List<double> places, double[] edges, double step)
        {
            var fixedAt = places.Order().Aggregate(new List<double>(), (l, p) => { if (l.Count == 0 || p - l[^1] > 1e-7) l.Add(p); return l; });
            var lines = new List<double> { fixedAt[0] };
            for (var k = 1; k < fixedAt.Count; k++)
            {
                var (from, to) = (fixedAt[k - 1], fixedAt[k]);
                double Size(double at) => Math.Max(step, 0.3 * edges.Min(e => Math.Abs(at - e)));
                // Walked once to count the steps, and again with their sizes brought to end at the end.
                var sizes = new List<double>();
                for (var at = from; at < to - 1e-12;)
                {
                    var size = Size(at + Size(at) / 2);
                    sizes.Add(size);
                    at += size;
                }
                var scale = (to - from) / sizes.Sum();
                var place = from;
                foreach (var size in sizes) lines.Add(place += size * scale);
                lines[^1] = to;
            }
            return lines.ToArray();
        }

        // The capacitance of the track to what is round it, for one unit of length and by the permittivity of vacuum.
        public double Capacitance(bool insulated)
        {
            int nx = _x.Length, ny = _y.Length;
            double Of(int i, int j) => i < 0 || j < 0 || i >= nx - 1 || j >= ny - 1 ? 0 : insulated ? _permittivity[j * (nx - 1) + i] : 1;
            double Wide(int i) => i < 0 || i >= nx - 1 ? 0 : _x[i + 1] - _x[i];
            double High(int j) => j < 0 || j >= ny - 1 ? 0 : _y[j + 1] - _y[j];
            double Right(int i, int j) => (Of(i, j) * High(j) + Of(i, j - 1) * High(j - 1)) / 2 / Wide(i);     // from a node to the next
            double Up(int i, int j) => (Of(i, j) * Wide(i) + Of(i - 1, j) * Wide(i - 1)) / 2 / High(j);
            bool IsZero(int i, int j) => j == 0 || j == ny - 1 || i == nx - 1 || _isPair && i == 0;

            // The nodes whose voltage is asked, column by column, as a system of equations with a narrow band.
            var number = new int[nx * ny];
            var count = 0;
            for (var i = 0; i < nx; i++)
                for (var j = 0; j < ny; j++) number[j * nx + i] = IsZero(i, j) || _track[j * nx + i] ? -1 : count++;
            var band = ny + 1;
            var a = new double[count * (band + 1)];         // the lower half, by row: [row, column - row + band]
            var b = new double[count];
            for (var i = 0; i < nx; i++)
                for (var j = 0; j < ny; j++)
                {
                    if (i < nx - 1) Join(i, j, i + 1, j, Right(i, j));
                    if (j < ny - 1) Join(i, j, i, j + 1, Up(i, j));
                }
            void Join(int i1, int j1, int i2, int j2, double c)
            {
                int p = number[j1 * nx + i1], q = number[j2 * nx + i2];
                if (p >= 0) a[p * (band + 1) + band] += c;
                if (q >= 0) a[q * (band + 1) + band] += c;
                if (p >= 0 && q >= 0) a[Math.Max(p, q) * (band + 1) + Math.Min(p, q) - Math.Max(p, q) + band] -= c;
                else if (p >= 0 && _track[j2 * nx + i2]) b[p] += c;
                else if (q >= 0 && _track[j1 * nx + i1]) b[q] += c;
            }
            Solve(a, b, count, band);

            double Volts(int i, int j) => number[j * nx + i] is >= 0 and var n ? b[n] : _track[j * nx + i] ? 1 : 0;
            double energy = 0;
            for (var i = 0; i < nx; i++)
                for (var j = 0; j < ny; j++)
                {
                    if (i < nx - 1) energy += Right(i, j) * Math.Pow(Volts(i, j) - Volts(i + 1, j), 2);
                    if (j < ny - 1) energy += Up(i, j) * Math.Pow(Volts(i, j) - Volts(i, j + 1), 2);
                }
            return _isPair ? energy : 2 * energy;
        }

        private static double Dot(ReadOnlySpan<double> x, ReadOnlySpan<double> y)
        {
            var i = 0;
            var sum = Vector<double>.Zero;
            for (; i <= x.Length - Vector<double>.Count; i += Vector<double>.Count) sum += new Vector<double>(x[i..]) * new Vector<double>(y[i..]);
            var all = Vector.Sum(sum);
            for (; i < x.Length; i++) all += x[i] * y[i];
            return all;
        }

        // Cholesky's way with a band matrix, in place; b becomes the answer.
        private static void Solve(double[] a, double[] b, int n, int band)
        {
            var wide = band + 1;
            for (var i = 0; i < n; i++)
            {
                var first = Math.Max(0, i - band);
                for (var j = first; j <= i; j++)
                {
                    var from = Math.Max(first, j - band);
                    var sum = a[i * wide + j - i + band];
                    if (j > from)
                    {
                        var x = a.AsSpan(i * wide + from - i + band, j - from);
                        var y = a.AsSpan(j * wide + from - j + band, j - from);
                        sum -= Dot(x, y);
                    }
                    a[i * wide + j - i + band] = i == j ? Math.Sqrt(sum) : sum / a[j * wide + band];
                }
            }
            for (var i = 0; i < n; i++)
            {
                for (var k = Math.Max(0, i - band); k < i; k++) b[i] -= a[i * wide + k - i + band] * b[k];
                b[i] /= a[i * wide + band];
            }
            for (var i = n - 1; i >= 0; i--)
            {
                b[i] /= a[i * wide + band];
                for (var k = Math.Max(0, i - band); k < i; k++) b[k] -= a[i * wide + k - i + band] * b[i];
            }
        }
    }
}
