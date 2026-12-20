// SPIKE (row R3e3, Issue #515). Not product code.
using System.Globalization;
using System.Text;

namespace HyperPlot.ElementDensity;

/// <summary>
/// Hypothesis 1: the color of a bin of a numeric-color layer, against the image of the elements drawn one by one in the
/// order of the records (coverage antialiasing, OVER), on white.
/// </summary>
public static class ColorRun
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static (double R, double G, double B) Viridis(double t)
    {
        t = Math.Clamp(t, 0, 1);
        double P(double c0, double c1, double c2, double c3, double c4, double c5, double c6)
        {
            var r = c6;
            r = c5 + (t * r);
            r = c4 + (t * r);
            r = c3 + (t * r);
            r = c2 + (t * r);
            r = c1 + (t * r);
            return c0 + (t * r);
        }

        return (
            255 * Math.Clamp(P(0.2777273272234177, 0.1050930431085774, -0.3308618287255563, -4.634230498983486, 6.228269936347081, 4.776384997670288, -5.435455855934631), 0, 1),
            255 * Math.Clamp(P(0.005407344544966578, 1.404613529898575, 0.214847559468213, -5.799100973351585, 14.17993336680509, -13.74514537774601, 4.645852612178535), 0, 1),
            255 * Math.Clamp(P(0.3340998053353061, 1.384590162594685, 0.09509516302823659, -19.33244095627987, 56.69055260068105, -65.35303263337234, 26.3124352495832), 0, 1));
    }

    struct Over : IAdd
    {
        public double[] R, G, B, A;
        public int S;
        public double Cr, Cg, Cb, Alpha;

        public void Add(int i, int j, double m)
        {
            var a = Alpha * Math.Min(1, m);
            var k = (j * S) + i;
            R[k] = (Cr * a) + (R[k] * (1 - a));
            G[k] = (Cg * a) + (G[k] * (1 - a));
            B[k] = (Cb * a) + (B[k] * (1 - a));
            A[k] = a + (A[k] * (1 - a));
        }
    }

    struct Stats : IAdd
    {
        public double[] W, WV, WR, WG, WB, V, Max, Last;
        public int[] C;
        public int S;
        public double Value, Index, Cr, Cg, Cb;

        public void Add(int i, int j, double m)
        {
            var k = (j * S) + i;
            W[k] += m;
            WV[k] += m * Value;
            WR[k] += m * Cr;
            WG[k] += m * Cg;
            WB[k] += m * Cb;
            V[k] += Value;
            C[k]++;
            if (Value > Max[k])
            {
                Max[k] = Value;
            }

            if (Index > Last[k])
            {
                Last[k] = Index;
            }
        }
    }

    public static void Run(StringBuilder o)
    {
        const int S = 512;
        const int Base = 2048;
        o.AppendLine("# Color of a bin (view 512 x 512 px over the whole range; bins = pixels, 2 levels above a float32 base of 2048)");
        o.AppendLine();
        o.AppendLine("Reference: the elements drawn one by one in record order, coverage min(1, measure) times opacity, OVER, then on white.");
        o.AppendLine("Density: alpha = opacity * W for W <= 1, else 1 - (1 - opacity)^W (W = measure per pixel); color by the reduction.");
        o.AppendLine("Columns: the mean / p99 / max over pixels of the largest of the 3 channel differences (0-255) after compositing on white,");
        o.AppendLine("over the pixels that either image touches. The reductions' columns use the reference's alpha (the color error alone);");
        o.AppendLine("'alpha only' is the reference's color under the density alpha (the alpha error alone).");
        o.AppendLine("'wmean vs ideal' uses the density alpha for wmean; 'ref vs ideal' is the per-element drawing against the ideal;");
        o.AppendLine("'ref vs reversed ref': the per-element drawing against itself drawn in the reverse order (its own dependence on the order).");
        o.AppendLine("wmean = colormap(sum w v / sum w) from the 2 x 2 pyramid (the hypothesis); cmean = sum w colormap(v) / sum w (3 channels);");
        o.AppendLine("mean = datashader mean (sum v / count of elements touching the pixel; not a 2 x 2 sum for elements over several bins);");
        o.AppendLine("last = the value of the last element in record order touching the pixel; max = the largest value.");
        o.AppendLine("ideal: for scenes without overlap, sum w colormap(v) + (1 - sum w) white, the box-filtered image without conflation.");
        o.AppendLine();
        o.AppendLine("| scene | n | opacity | wmean | cmean | mean | last | max | alpha only | wmean vs ideal | ref vs ideal | ref vs reversed ref |");
        o.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        var scenes = new (string Name, int N, double Alpha, bool NoOverlap)[]
        {
            ("rect-heatmap", 2048 * 2048, 1, true),
            ("rect-heatmap", 400 * 400, 1, true),
            ("bar", 1_000_000, 1, true),
            ("bar", 200, 1, true),
            ("rect-uniform", 1_000_000, 1, false),
            ("rect-uniform", 1_000_000, 0.5, false),
            ("rect-cluster", 1_000_000, 1, false),
            ("rect-cluster", 1_000_000, 0.5, false),
            ("segment", 1_000_000, 1, false),
            ("segment", 1_000_000, 0.5, false),
            ("rule-v", 1_000_000, 1, false),
        };
        foreach (var sc in scenes)
        {
            var e = Elements.Make(sc.Name, sc.N, 11);
            var n = e.N;
            var px = S * S;
            var over = new Over { R = new double[px], G = new double[px], B = new double[px], A = new double[px], S = S, Alpha = sc.Alpha };
            var st = new Stats
            {
                W = new double[px], WV = new double[px], WR = new double[px], WG = new double[px], WB = new double[px],
                V = new double[px], Max = new double[px], Last = new double[px], C = new int[px], S = S,
            };
            Array.Fill(st.Max, double.NegativeInfinity);
            Array.Fill(st.Last, -1);
            for (var i = 0; i < n; i++)
            {
                var c = Viridis(e.V[i]);
                (over.Cr, over.Cg, over.Cb) = c;
                (st.Cr, st.Cg, st.Cb) = c;
                st.Value = e.V[i];
                st.Index = i;
                Raster.Visit(e.Kind, e.X0[i], e.Y0[i], e.X1[i], e.Y1[i], S, ref over);
                Raster.Visit(e.Kind, e.X0[i], e.Y0[i], e.X1[i], e.Y1[i], S, ref st);
            }

            // The same drawing in the reverse order: how much the per-element image itself depends on the order.
            var rev = new Over { R = new double[px], G = new double[px], B = new double[px], A = new double[px], S = S, Alpha = sc.Alpha };
            for (var i = n - 1; i >= 0; i--)
            {
                (rev.Cr, rev.Cg, rev.Cb) = Viridis(e.V[i]);
                Raster.Visit(e.Kind, e.X0[i], e.Y0[i], e.X1[i], e.Y1[i], S, ref rev);
            }

            // The hypothesis' channels from the float32 2 x 2 pyramid of a finer base.
            var bw = new float[Base * Base];
            var bv = new float[Base * Base];
            var add = new AddFloat { W = bw, WV = bv, G = Base };
            for (var i = 0; i < n; i++)
            {
                add.Value = e.V[i];
                Raster.Visit(e.Kind, e.X0[i], e.Y0[i], e.X1[i], e.Y1[i], Base, ref add);
            }

            var pw = Pyramid.Build(bw, Base)[2];
            var pv = Pyramid.Build(bv, Base)[2];
            var unit = e.Kind == Kind.Rect ? (Base / S) * (Base / S) : (Base / S);
            var diff = new List<double>[7];
            for (var d = 0; d < diff.Length; d++)
            {
                diff[d] = new List<double>(px);
            }

            var refIdeal = new List<double>(px);
            var refRev = new List<double>(px);
            for (var k = 0; k < px; k++)
            {
                var w = pw[k] / (double)unit;
                if (over.A[k] <= 0 && w <= 0)
                {
                    continue;
                }

                var aD = w <= 1 ? sc.Alpha * w : 1 - Math.Pow(1 - sc.Alpha, w);
                var refR = over.R[k] + ((1 - over.A[k]) * 255);
                var refG = over.G[k] + ((1 - over.A[k]) * 255);
                var refB = over.B[k] + ((1 - over.A[k]) * 255);
                double Diff((double R, double G, double B) c, double a) =>
                    Math.Max(Math.Abs((c.R * a) + ((1 - a) * 255) - refR), Math.Max(Math.Abs((c.G * a) + ((1 - a) * 255) - refG), Math.Abs((c.B * a) + ((1 - a) * 255) - refB)));
                var wmean = w > 0 ? Viridis(pv[k] / pw[k]) : (0, 0, 0);
                var cmean = st.W[k] > 0 ? (st.WR[k] / st.W[k], st.WG[k] / st.W[k], st.WB[k] / st.W[k]) : (0, 0, 0);
                var mean = st.C[k] > 0 ? Viridis(st.V[k] / st.C[k]) : (0, 0, 0);
                var last = st.Last[k] >= 0 ? Viridis(e.V[(int)st.Last[k]]) : (0, 0, 0);
                var max = st.C[k] > 0 ? Viridis(st.Max[k]) : (0, 0, 0);
                // The reductions under the reference's own alpha: the color error alone.
                var aR = over.A[k];
                diff[0].Add(Diff(wmean, aR));
                diff[1].Add(Diff(cmean, aR));
                diff[2].Add(Diff(mean, aR));
                diff[3].Add(Diff(last, aR));
                diff[4].Add(Diff(max, aR));
                // The alpha alone: the reference's own color (unpremultiplied) under the density alpha.
                var refColor = over.A[k] > 0 ? (over.R[k] / over.A[k], over.G[k] / over.A[k], over.B[k] / over.A[k]) : (0.0, 0.0, 0.0);
                diff[5].Add(Diff(refColor, aD));
                refRev.Add(Math.Max(Math.Abs(rev.R[k] + ((1 - rev.A[k]) * 255) - refR), Math.Max(Math.Abs(rev.G[k] + ((1 - rev.A[k]) * 255) - refG), Math.Abs(rev.B[k] + ((1 - rev.A[k]) * 255) - refB))));
                if (sc.NoOverlap)
                {
                    var cov = Math.Min(1, st.W[k]);
                    var iR = st.WR[k] + ((1 - cov) * 255);
                    var iG = st.WG[k] + ((1 - cov) * 255);
                    var iB = st.WB[k] + ((1 - cov) * 255);
                    var wc = wmean;
                    var dW = Math.Max(Math.Abs((wc.Item1 * aD) + ((1 - aD) * 255) - iR), Math.Max(Math.Abs((wc.Item2 * aD) + ((1 - aD) * 255) - iG), Math.Abs((wc.Item3 * aD) + ((1 - aD) * 255) - iB)));
                    diff[6].Add(dW);
                    refIdeal.Add(Math.Max(Math.Abs(refR - iR), Math.Max(Math.Abs(refG - iG), Math.Abs(refB - iB))));
                }
            }

            string F(List<double> l)
            {
                if (l.Count == 0)
                {
                    return "-";
                }

                l.Sort();
                return string.Create(Inv, $"{l.Average():F2} / {l[(int)(0.99 * (l.Count - 1))]:F1} / {l[^1]:F1}");
            }

            o.AppendLine(string.Create(Inv, $"| {sc.Name} | {n:N0} | {sc.Alpha} | {F(diff[0])} | {F(diff[1])} | {F(diff[2])} | {F(diff[3])} | {F(diff[4])} | {F(diff[5])} | {F(diff[6])} | {F(refIdeal)} | {F(refRev)} |"));
        }

        o.AppendLine();
    }
}
