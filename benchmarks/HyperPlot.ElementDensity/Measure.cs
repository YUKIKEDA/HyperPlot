// SPIKE (row R3e3, Issue #515). Not product code.
using System.Globalization;
using System.Text;

namespace HyperPlot.ElementDensity;

/// <summary>Hypothesis 3: the measure, its 2 × 2 sums, the float error, and whether thin elements survive.</summary>
public static class MeasureRun
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static void Run(StringBuilder o)
    {
        const int G = 2048;
        o.AppendLine("# Measure: 2 x 2 sums against a direct rasterization at each level (base side 2048)");
        o.AppendLine();
        o.AppendLine("Float32 base accumulated per element, pyramid by float32 2 x 2 sums; reference: each level rasterized directly in double.");
        o.AppendLine("relmax: the largest |pyramid - direct| / direct over bins with direct > 1e-9 of the largest bin; relsum: sum |diff| / sum direct.");
        o.AppendLine("half: the same levels stored as IEEE half (2 B), relmax of the stored value against direct.");
        o.AppendLine();
        o.AppendLine("| scene | n | level side | relmax f32 | relsum f32 | relmax half | total direct | total pyramid |");
        o.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var name in new[] { "rect-uniform", "rect-heatmap", "bar", "segment", "rule-v", "rect-cluster" })
        {
            var n = 200_000;
            var e = Elements.Make(name, n, 7);
            var w = new float[G * G];
            var wv = new float[G * G];
            var add = new AddFloat { W = w, WV = wv, G = G };
            for (var i = 0; i < n; i++)
            {
                add.Value = e.V[i];
                Raster.Visit(e.Kind, e.X0[i], e.Y0[i], e.X1[i], e.Y1[i], G, ref add);
            }

            var pyr = Pyramid.Build(w, G);
            for (var li = 0; li < pyr.Count; li++)
            {
                var s = G >> li;
                if (s < 1 || (li % 2 == 1 && s > 2))
                {
                    continue;
                }

                // Direct at side s in units of the base bins: scale area by (G/s)^2, length by G/s.
                var dw = new double[s * s];
                var dv = new double[s * s];
                var d = new AddWeighted { W = dw, WV = dv, G = s };
                for (var i = 0; i < n; i++)
                {
                    d.Value = e.V[i];
                    Raster.Visit(e.Kind, e.X0[i], e.Y0[i], e.X1[i], e.Y1[i], s, ref d);
                }

                var scale = e.Kind == Kind.Rect ? (double)(G / s) * (G / s) : (G / s);
                double max = 0;
                for (var k = 0; k < dw.Length; k++)
                {
                    max = Math.Max(max, dw[k] * scale);
                }

                double relmax = 0, relHalf = 0, sumDiff = 0, sumDirect = 0, totP = 0;
                var lv = pyr[li];
                for (var k = 0; k < dw.Length; k++)
                {
                    var dir = dw[k] * scale;
                    sumDirect += dir;
                    totP += lv[k];
                    sumDiff += Math.Abs(lv[k] - dir);
                    if (dir > 1e-9 * max)
                    {
                        relmax = Math.Max(relmax, Math.Abs(lv[k] - dir) / dir);
                        relHalf = Math.Max(relHalf, Math.Abs((double)(Half)lv[k] - dir) / dir);
                    }
                }

                o.AppendLine(string.Create(Inv, $"| {name} | {n:N0} | {s} | {relmax:E2} | {sumDiff / sumDirect:E2} | {relHalf:E2} | {sumDirect:E6} | {totP:E6} |"));
            }
        }

        o.AppendLine();
        Thin(o);
    }

    // Thin elements alone in an empty grid: is their bin above 0 at every level, in float32 and in half?
    static void Thin(StringBuilder o)
    {
        const int G = 2048;
        o.AppendLine("# Thin elements (each alone, base side 2048; sizes in base bins)");
        o.AppendLine();
        o.AppendLine("| element | measure (base units) | f32 > 0 at all levels | half > 0 at all levels | half at the base | f32 at side 1 |");
        o.AppendLine("| --- | --- | --- | --- | --- | --- |");
        var cases = new (string Name, Kind K, double X0, double Y0, double X1, double Y1)[]
        {
            ("rect 0.01 x 0.01 bin", Kind.Rect, 100.3, 200.3, 100.31, 200.31),
            ("rect 1e-4 x 1 bin", Kind.Rect, 100.3, 200, 100.3001, 201),
            ("rect 1e-6 x 1e-6 bin", Kind.Rect, 100.3, 200.3, 100.300001, 200.300001),
            ("rect 1e-6 x 100 bins (bar)", Kind.Rect, 100.3, 0, 100.300001, 100),
            ("rect width 0 x 10 bins", Kind.Rect, 100.3, 200, 100.3, 210),
            ("segment length 1e-3 bin", Kind.Segment, 100.3, 200.3, 100.301, 200.3),
            ("segment length 1e-6 bin", Kind.Segment, 100.3, 200.3, 100.300001, 200.3),
            ("segment length 0", Kind.Segment, 100.3, 200.3, 100.3, 200.3),
        };
        foreach (var c in cases)
        {
            var w = new float[G * G];
            var wv = new float[G * G];
            var add = new AddFloat { W = w, WV = wv, G = G, Value = 1 };
            Raster.Visit(c.K, c.X0 / G, c.Y0 / G, c.X1 / G, c.Y1 / G, G, ref add);
            double m = 0;
            foreach (var v in w)
            {
                m += v;
            }

            var pyr = Pyramid.Build(w, G);
            var allF = true;
            var allH = true;
            foreach (var lv in pyr)
            {
                float best = 0;
                foreach (var v in lv)
                {
                    best = Math.Max(best, v);
                }

                allF &= best > 0;
                allH &= (float)(Half)best > 0;
            }

            float baseMax = 0;
            foreach (var v in w)
            {
                baseMax = Math.Max(baseMax, v);
            }

            o.AppendLine(string.Create(Inv, $"| {c.Name} | {m:E3} | {allF} | {allH} | {(float)(Half)baseMax:E3} | {pyr[^1][0]:E3} |"));
        }

        o.AppendLine();
    }
}
