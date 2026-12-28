using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;

// A one-layer LSTM that reads a window of feature steps and outputs class probabilities.
// Written without libraries so training and the live monitor run the same arithmetic.
public sealed class SequenceModel
{
    public const int Upright = 0, Intentional = 1, Fall = 2, Unseen = 3;
    public static readonly string[] ClassNames = { "upright activity", "intentional lie-down", "fall", "low, onset not seen" };
    const string Magic = "thermocare-sequence-model 1";

    public readonly int Inputs, Hidden, Classes, Window;
    public readonly bool[] Mask;
    public readonly double[] Mean, Scale, P;
    public double FallThreshold = .8, RestThreshold = .9;
    public string Name = "lstm";
    readonly int wx, wh, bias, wy, by;

    public SequenceModel(int inputs, int hidden, int classes, int window, bool[] mask)
    {
        Inputs = inputs; Hidden = hidden; Classes = classes; Window = window;
        Mask = (bool[])mask.Clone();
        Mean = new double[inputs];
        Scale = new double[inputs];
        for (int k = 0; k < inputs; k++) Scale[k] = 1;
        int g = 4 * hidden;
        wx = 0;
        wh = wx + g * inputs;
        bias = wh + g * hidden;
        wy = bias + g;
        by = wy + classes * hidden;
        P = new double[by + classes];
    }

    public int ParameterCount { get { return P.Length; } }

    public void Initialize(Random random)
    {
        double sx = Math.Sqrt(6.0 / (Inputs + Hidden)), sy = Math.Sqrt(6.0 / (Hidden + Classes));
        for (int i = wx; i < bias; i++) P[i] = (2 * random.NextDouble() - 1) * sx;
        for (int i = bias; i < wy; i++) P[i] = 0;
        // A forget-gate bias of one helps the cell keep information early in training.
        for (int j = Hidden; j < 2 * Hidden; j++) P[bias + j] = 1;
        for (int i = wy; i < by; i++) P[i] = (2 * random.NextDouble() - 1) * sy;
        for (int i = by; i < P.Length; i++) P[i] = 0;
    }

    // Scratch space for one sequence. Reuse it to avoid allocations.
    public sealed class Workspace
    {
        public readonly double[][] X, H, C, G;
        public readonly double[] A, Prob, DH, DC, DA, DHNext;
        public Workspace(SequenceModel m)
        {
            int T = m.Window;
            X = Jagged(T, m.Inputs);
            H = Jagged(T + 1, m.Hidden);
            C = Jagged(T + 1, m.Hidden);
            G = Jagged(T, 4 * m.Hidden);
            A = new double[4 * m.Hidden];
            Prob = new double[m.Classes];
            DH = new double[m.Hidden];
            DC = new double[m.Hidden];
            DA = new double[4 * m.Hidden];
            DHNext = new double[m.Hidden];
        }
        static double[][] Jagged(int n, int m)
        {
            var a = new double[n][];
            for (int i = 0; i < n; i++) a[i] = new double[m];
            return a;
        }
    }

    static double Sigmoid(double x) { return 1 / (1 + Math.Exp(-x)); }

    // Window rows hold raw features, oldest first. Returns ws.Prob.
    public double[] Predict(double[][] window, Workspace ws)
    {
        int T = Window, I = Inputs, Hn = Hidden, G4 = 4 * Hidden;
        for (int t = 0; t < T; t++)
        {
            double[] raw = window[t], x = ws.X[t];
            for (int k = 0; k < I; k++)
                x[k] = Mask[k] ? (raw[k] - Mean[k]) / Scale[k] : 0;
        }
        Array.Clear(ws.H[0], 0, Hn);
        Array.Clear(ws.C[0], 0, Hn);
        double[] a = ws.A;
        for (int t = 0; t < T; t++)
        {
            double[] x = ws.X[t], h = ws.H[t], c = ws.C[t], hn = ws.H[t + 1], cn = ws.C[t + 1], g = ws.G[t];
            for (int j = 0; j < G4; j++)
            {
                double s = P[bias + j];
                int rx = wx + j * I, rh = wh + j * Hn;
                for (int k = 0; k < I; k++) s += P[rx + k] * x[k];
                for (int m = 0; m < Hn; m++) s += P[rh + m] * h[m];
                a[j] = s;
            }
            for (int j = 0; j < Hn; j++)
            {
                double ig = Sigmoid(a[j]), fg = Sigmoid(a[Hn + j]), gg = Math.Tanh(a[2 * Hn + j]), og = Sigmoid(a[3 * Hn + j]);
                g[j] = ig; g[Hn + j] = fg; g[2 * Hn + j] = gg; g[3 * Hn + j] = og;
                cn[j] = fg * c[j] + ig * gg;
                hn[j] = og * Math.Tanh(cn[j]);
            }
        }
        double[] hT = ws.H[T], p = ws.Prob;
        double max = double.NegativeInfinity;
        for (int k = 0; k < Classes; k++)
        {
            double s = P[by + k];
            for (int m = 0; m < Hn; m++) s += P[wy + k * Hn + m] * hT[m];
            p[k] = s;
            max = Math.Max(max, s);
        }
        double sum = 0;
        for (int k = 0; k < Classes; k++) { p[k] = Math.Exp(p[k] - max); sum += p[k]; }
        for (int k = 0; k < Classes; k++) p[k] /= sum;
        return p;
    }

    // Backpropagation through time after Predict. Adds weight * dLoss/dP into grad.
    public double Backward(Workspace ws, int label, double weight, double[] grad)
    {
        int T = Window, I = Inputs, Hn = Hidden, G4 = 4 * Hidden;
        double[] p = ws.Prob, hT = ws.H[T], dh = ws.DH, dc = ws.DC, da = ws.DA, dhn = ws.DHNext;
        double loss = -Math.Log(Math.Max(1e-12, p[label])) * weight;
        Array.Clear(dh, 0, Hn);
        Array.Clear(dc, 0, Hn);
        for (int k = 0; k < Classes; k++)
        {
            double dy = (p[k] - (k == label ? 1 : 0)) * weight;
            grad[by + k] += dy;
            for (int m = 0; m < Hn; m++)
            {
                grad[wy + k * Hn + m] += dy * hT[m];
                dh[m] += dy * P[wy + k * Hn + m];
            }
        }
        for (int t = T - 1; t >= 0; t--)
        {
            double[] g = ws.G[t], c = ws.C[t], cn = ws.C[t + 1], x = ws.X[t], h = ws.H[t];
            for (int j = 0; j < Hn; j++)
            {
                double ig = g[j], fg = g[Hn + j], gg = g[2 * Hn + j], og = g[3 * Hn + j];
                double tc = Math.Tanh(cn[j]);
                double dcj = dc[j] + dh[j] * og * (1 - tc * tc);
                da[j] = dcj * gg * ig * (1 - ig);
                da[Hn + j] = dcj * c[j] * fg * (1 - fg);
                da[2 * Hn + j] = dcj * ig * (1 - gg * gg);
                da[3 * Hn + j] = dh[j] * tc * og * (1 - og);
                dc[j] = dcj * fg;
            }
            Array.Clear(dhn, 0, Hn);
            for (int j = 0; j < G4; j++)
            {
                double d = da[j];
                if (d == 0) continue;
                grad[bias + j] += d;
                int rx = wx + j * I, rh = wh + j * Hn;
                for (int k = 0; k < I; k++) grad[rx + k] += d * x[k];
                for (int m = 0; m < Hn; m++)
                {
                    grad[rh + m] += d * h[m];
                    dhn[m] += d * P[rh + m];
                }
            }
            Array.Copy(dhn, dh, Hn);
        }
        return loss;
    }

    public void Save(string path)
    {
        var s = new StringBuilder();
        s.AppendLine(Magic);
        s.AppendLine("name " + Name);
        s.AppendLine(String.Format(CultureInfo.InvariantCulture, "shape {0} {1} {2} {3}", Inputs, Hidden, Classes, Window));
        s.Append("mask");
        foreach (bool b in Mask) s.Append(b ? " 1" : " 0");
        s.AppendLine();
        s.AppendLine("thresholds " + Num(FallThreshold) + " " + Num(RestThreshold));
        s.AppendLine("mean " + Join(Mean));
        s.AppendLine("scale " + Join(Scale));
        s.AppendLine("weights " + Join(P));
        File.WriteAllText(path, s.ToString());
    }

    static string Num(double v) { return v.ToString("R", CultureInfo.InvariantCulture); }
    static string Join(double[] v)
    {
        var parts = new string[v.Length];
        for (int i = 0; i < v.Length; i++) parts[i] = Num(v[i]);
        return String.Join(" ", parts);
    }

    public static SequenceModel Load(string path)
    {
        var lines = new Dictionary<string, string[]>();
        string[] all = File.ReadAllLines(path);
        if (all.Length == 0 || all[0].Trim() != Magic) throw new InvalidDataException("Not a ThermoCare sequence model.");
        for (int i = 1; i < all.Length; i++)
        {
            string[] parts = all[i].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0) lines[parts[0]] = parts;
        }
        Func<string, int, double> num = (key, i) => double.Parse(lines[key][i], CultureInfo.InvariantCulture);
        var maskParts = lines["mask"];
        var mask = new bool[maskParts.Length - 1];
        for (int i = 1; i < maskParts.Length; i++) mask[i - 1] = maskParts[i] == "1";
        var m = new SequenceModel((int)num("shape", 1), (int)num("shape", 2), (int)num("shape", 3), (int)num("shape", 4), mask);
        if (mask.Length != m.Inputs) throw new InvalidDataException("Model mask does not match its inputs.");
        if (lines.ContainsKey("name") && lines["name"].Length > 1) m.Name = lines["name"][1];
        m.FallThreshold = num("thresholds", 1);
        m.RestThreshold = num("thresholds", 2);
        Fill(lines["mean"], m.Mean);
        Fill(lines["scale"], m.Scale);
        Fill(lines["weights"], m.P);
        return m;
    }

    static void Fill(string[] parts, double[] target)
    {
        if (parts.Length - 1 != target.Length) throw new InvalidDataException("Model file has the wrong number of values.");
        for (int i = 0; i < target.Length; i++) target[i] = double.Parse(parts[i + 1], CultureInfo.InvariantCulture);
    }

    // Compares backpropagation with finite differences on a tiny random model.
    public static double GradientCheck(int seed)
    {
        var r = new Random(seed);
        var m = new SequenceModel(3, 4, 3, 5, new[] { true, true, true });
        m.Initialize(r);
        for (int i = 0; i < m.P.Length; i++) m.P[i] += .3 * (r.NextDouble() - .5);
        var x = new double[5][];
        for (int t = 0; t < 5; t++) x[t] = new[] { r.NextDouble() * 2 - 1, r.NextDouble() * 2 - 1, r.NextDouble() * 2 - 1 };
        var ws = new Workspace(m);
        var grad = new double[m.P.Length];
        m.Predict(x, ws);
        m.Backward(ws, 1, 1, grad);
        double worst = 0, eps = 1e-6;
        for (int i = 0; i < m.P.Length; i++)
        {
            double keep = m.P[i];
            m.P[i] = keep + eps;
            double up = -Math.Log(m.Predict(x, ws)[1]);
            m.P[i] = keep - eps;
            double down = -Math.Log(m.Predict(x, ws)[1]);
            m.P[i] = keep;
            double numeric = (up - down) / (2 * eps);
            double error = Math.Abs(numeric - grad[i]) / Math.Max(1e-4, Math.Abs(numeric) + Math.Abs(grad[i]));
            worst = Math.Max(worst, error);
        }
        return worst;
    }
}

public struct Sample
{
    public List<double[]> Steps;
    public int End, Label;
}

// Mini-batch Adam with gradients computed in parallel.
public static class Trainer
{
    public static void Normalize(SequenceModel m, IEnumerable<List<double[]>> sequences)
    {
        int I = m.Inputs;
        var sum = new double[I];
        var sq = new double[I];
        long n = 0;
        foreach (var seq in sequences)
            foreach (var f in seq)
            {
                for (int k = 0; k < I; k++) { sum[k] += f[k]; sq[k] += f[k] * f[k]; }
                n++;
            }
        for (int k = 0; k < I; k++)
        {
            m.Mean[k] = n > 0 ? sum[k] / n : 0;
            double v = n > 0 ? sq[k] / n - m.Mean[k] * m.Mean[k] : 1;
            m.Scale[k] = Math.Max(1e-3, Math.Sqrt(Math.Max(0, v)));
        }
    }

    public static double[] Probabilities(SequenceModel m, Sample s, SequenceModel.Workspace ws)
    {
        return m.Predict(FeatureTrack.Window(s.Steps, s.End, m.Window), ws);
    }

    public static void Fit(SequenceModel m, List<Sample>[] byClass, int perClass, int epochs, int batch,
        double rate, int seed, Func<int, double, string> report)
    {
        var random = new Random(seed);
        int n = m.ParameterCount;
        var first = new double[n];
        var second = new double[n];
        long step = 0;
        for (int epoch = 1; epoch <= epochs; epoch++)
        {
            // Equal numbers of each class every epoch, so rare events are not ignored.
            var order = new List<Sample>();
            foreach (var list in byClass)
                if (list.Count > 0)
                    for (int i = 0; i < perClass; i++) order.Add(list[random.Next(list.Count)]);
            for (int i = order.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                Sample tmp = order[i]; order[i] = order[j]; order[j] = tmp;
            }
            double lr = rate * .5 * (1 + Math.Cos(Math.PI * (epoch - 1) / epochs));
            double totalLoss = 0;
            for (int start = 0; start < order.Count; start += batch)
            {
                int count = Math.Min(batch, order.Count - start);
                var grad = new double[n];
                object gate = new object();
                double batchLoss = 0;
                Parallel.For(0, count,
                    () => new Local(m),
                    (i, state, local) =>
                    {
                        Sample s = order[start + i];
                        Probabilities(m, s, local.Ws);
                        local.Loss += m.Backward(local.Ws, s.Label, 1.0 / count, local.Grad);
                        return local;
                    },
                    local =>
                    {
                        lock (gate)
                        {
                            for (int k = 0; k < n; k++) grad[k] += local.Grad[k];
                            batchLoss += local.Loss;
                        }
                    });
                totalLoss += batchLoss * count;
                double norm = 0;
                for (int k = 0; k < n; k++) norm += grad[k] * grad[k];
                norm = Math.Sqrt(norm);
                double clip = norm > 5 ? 5 / norm : 1;
                step++;
                double b1 = .9, b2 = .999, c1 = 1 - Math.Pow(b1, step), c2 = 1 - Math.Pow(b2, step);
                for (int k = 0; k < n; k++)
                {
                    double g = grad[k] * clip + 1e-5 * m.P[k];
                    first[k] = b1 * first[k] + (1 - b1) * g;
                    second[k] = b2 * second[k] + (1 - b2) * g * g;
                    m.P[k] -= lr * (first[k] / c1) / (Math.Sqrt(second[k] / c2) + 1e-8);
                }
            }
            string line = report(epoch, totalLoss / Math.Max(1, order.Count));
            if (line != null) Console.WriteLine(line);
        }
    }

    sealed class Local
    {
        public readonly SequenceModel.Workspace Ws;
        public readonly double[] Grad;
        public double Loss;
        public Local(SequenceModel m) { Ws = new SequenceModel.Workspace(m); Grad = new double[m.ParameterCount]; }
    }
}
