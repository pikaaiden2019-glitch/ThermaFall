using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

// Builds the training data, trains both models, chooses alert thresholds and scores
// complete monitoring runs. Everything is seeded, so a run can be repeated exactly.
static class Training
{
    public const int Window = 80, Hidden = 32;
    public const double Fast = 4, Slow = 20, Rest = 600, RenderScale = .4;
    // Disjoint seed ranges keep training, threshold tuning and testing separate.
    const int TrainSeeds = 1000000, ValidationSeeds = 2000000, TestSeeds = 3000000, ShiftedSeeds = 4000000;

    public sealed class Sequence
    {
        public Episode Episode;
        public List<double[]> Steps;
        public Func<double, int> Labels;
        // Time of each step. Null means step k is at k * 0.1 s.
        public List<double> Times;
    }

    static string ModelDirectory()
    {
        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Monitor");
    }
    public static string LstmPath { get { return Path.Combine(ModelDirectory(), "fall-lstm.txt"); } }
    public static string FramePath { get { return Path.Combine(ModelDirectory(), "fall-single-frame.txt"); } }
    public static string ReportPath { get { return Path.Combine(ModelDirectory(), "evaluation.md"); } }

    static EventKind PickKind(Random r)
    {
        // Falls and intentional lie-downs are rarer in life but need more examples to learn.
        double total = 0;
        foreach (EventKind k in Episode.Kinds) total += Weight(k);
        double pick = r.NextDouble() * total;
        foreach (EventKind k in Episode.Kinds)
        {
            pick -= Weight(k);
            if (pick <= 0) return k;
        }
        return EventKind.Walk;
    }
    static double Weight(EventKind k)
    {
        switch (Episode.ClassOf(k))
        {
            case SequenceModel.Intentional: return 1.6;
            case SequenceModel.Fall: return 1.2;
            case SequenceModel.Unseen: return 1.2;
            default: return 1;
        }
    }

    public static Sequence Simulate(Episode e, Random random, double fpsLow, double fpsHigh)
    {
        var track = new FeatureTrack(1000000);
        var steps = new List<double[]>();
        double fps = fpsLow + (fpsHigh - fpsLow) * random.NextDouble();
        foreach (double t in e.FrameTimes(fps, random))
        {
            Blob blob;
            using (Bitmap frame = e.Render(t, RenderScale)) blob = Detector.Detect(frame);
            int added = track.Add(t, blob, (double)Episode.Width / Episode.Height, e.Floor);
            var window = track.Window(added);
            for (int i = 0; i < added; i++) steps.Add(window[i]);
        }
        return new Sequence { Episode = e, Steps = steps, Labels = e.LabelAt };
    }

    static List<Sequence> Generate(int count, int seedBase, double length, double fpsLow, double fpsHigh, string name)
    {
        var watch = Stopwatch.StartNew();
        var result = new Sequence[count];
        Parallel.For(0, count, i =>
        {
            var r = new Random(seedBase + i);
            EventKind kind = PickKind(r);
            result[i] = Simulate(Episode.Create(kind, seedBase + i, length), r, fpsLow, fpsHigh);
        });
        Console.WriteLine("{0}: {1} sequences in {2:F0} s", name, count, watch.Elapsed.TotalSeconds);
        return result.ToList();
    }

    static List<Sample>[] Samples(List<Sequence> data, int stride)
    {
        var byClass = new List<Sample>[4];
        for (int c = 0; c < 4; c++) byClass[c] = new List<Sample>();
        foreach (Sequence s in data)
            for (int k = 0; k < s.Steps.Count; k += stride)
            {
                int label = s.Labels(s.Times == null ? k * FeatureTrack.Step : s.Times[k]);
                if (label >= 0) byClass[label].Add(new Sample { Steps = s.Steps, End = k, Label = label });
            }
        return byClass;
    }

    static int[,] Confusion(SequenceModel m, List<Sample>[] byClass)
    {
        var confusion = new int[4, 4];
        var all = byClass.SelectMany(l => l).ToList();
        object gate = new object();
        Parallel.For(0, all.Count, () => new SequenceModel.Workspace(m), (i, st, ws) =>
        {
            double[] p = Trainer.Probabilities(m, all[i], ws);
            int best = 0;
            for (int k = 1; k < 4; k++) if (p[k] > p[best]) best = k;
            lock (gate) confusion[all[i].Label, best]++;
            return ws;
        }, ws => { });
        return confusion;
    }

    static double Accuracy(int[,] c)
    {
        double right = 0, total = 0;
        for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) { total += c[i, j]; if (i == j) right += c[i, j]; }
        return total > 0 ? right / total : 0;
    }

    static double BalancedAccuracy(int[,] c)
    {
        double sum = 0;
        int classes = 0;
        for (int i = 0; i < 4; i++)
        {
            double row = 0;
            for (int j = 0; j < 4; j++) row += c[i, j];
            if (row > 0) { sum += c[i, i] / row; classes++; }
        }
        return classes > 0 ? sum / classes : 0;
    }

    static SequenceModel TrainModel(string name, int window, bool[] mask, List<Sequence> train, List<Sample>[] trainSamples,
        List<Sample>[] validation, int epochs, int seed)
    {
        var m = new SequenceModel(FeatureTrack.Size, Hidden, 4, window, mask) { Name = name };
        m.Initialize(new Random(seed));
        Trainer.Normalize(m, train.Select(s => s.Steps));
        Console.WriteLine("Training {0}: {1} weights, {2}-step window", name, m.ParameterCount, window);
        var watch = Stopwatch.StartNew();
        Trainer.Fit(m, trainSamples, 6000, epochs, 32, .004, seed, (epoch, loss) =>
        {
            if (epoch % 4 != 0 && epoch != epochs) return String.Format("  epoch {0,2}  loss {1:F3}", epoch, loss);
            var c = Confusion(m, validation);
            return String.Format("  epoch {0,2}  loss {1:F3}  validation balanced accuracy {2:P1}  ({3:F0} s)",
                epoch, loss, BalancedAccuracy(c), watch.Elapsed.TotalSeconds);
        });
        return m;
    }

    // Highest smoothed probability during the first seconds of each low episode, as the monitor latches it.
    static void EpisodeScores(SequenceModel m, Sequence s, out double fall, out double rest)
    {
        fall = rest = 0;
        Episode e = s.Episode;
        var ws = new SequenceModel.Workspace(m);
        var last = new Queue<double[]>();
        double from = double.IsNaN(e.LowFrom) ? 0 : e.LowFrom - 1.5;
        double to = double.IsNaN(e.Settled) ? e.Length : e.Settled + 6;
        if (e.Label == SequenceModel.Upright) { from = 0; to = e.Length; }
        for (int k = 10; k < s.Steps.Count; k++)
        {
            double[] p = (double[])m.Predict(FeatureTrack.Window(s.Steps, k, m.Window), ws).Clone();
            last.Enqueue(p);
            if (last.Count > 3) last.Dequeue();
            double t = k * FeatureTrack.Step;
            if (t < from || t > to) continue;
            if (!double.IsNaN(e.Recover) && t > e.Recover - 1.5) continue;
            double f = last.Average(q => q[SequenceModel.Fall]), r = last.Average(q => q[SequenceModel.Intentional]);
            fall = Math.Max(fall, f);
            rest = Math.Max(rest, r);
        }
    }

    // Safety-first thresholds: no validation fall may be treated as an intentional rest,
    // and the fall path may not fire on any validation episode without a fall.
    static void ChooseThresholds(SequenceModel m, List<Sequence> validation, StringBuilder log)
    {
        // Each validation episode gives its latched (fall, rest) scores, as the monitor would see them.
        var scored = new List<double[]>();
        var perKind = new SortedDictionary<string, List<double[]>>();
        object gate = new object();
        Parallel.ForEach(validation, s =>
        {
            double f, r;
            EpisodeScores(m, s, out f, out r);
            lock (gate)
            {
                scored.Add(new[] { f, r, s.Episode.Label });
                string key = Describe(s.Episode.Kind);
                if (!perKind.ContainsKey(key)) perKind[key] = new List<double[]>();
                perKind[key].Add(new[] { f, r });
            }
        });
        foreach (var kv in perKind)
            Console.WriteLine("    {0,-28} fall max {1:F3} median {2:F3}   rest max {3:F3} median {4:F3}", kv.Key,
                kv.Value.Max(v => v[0]), kv.Value.Select(v => v[0]).OrderBy(v => v).ElementAt(kv.Value.Count / 2),
                kv.Value.Max(v => v[1]), kv.Value.Select(v => v[1]).OrderBy(v => v).ElementAt(kv.Value.Count / 2));
        // Grid search with hard safety constraints: no validation fall may get the rest verdict,
        // and no episode without a fall may get the fall verdict. Among the best settings, take the
        // most conservative (highest) thresholds.
        var grid = new List<double>();
        for (double v = .5; v <= .9951; v += .005) grid.Add(Math.Round(v, 3));
        foreach (double v in new[] { .997, .998, .999, .9995, .9999, 1.01 }) grid.Add(v);
        double bestF = 1.01, bestR = 1.01;
        int best = -1, bestRest = 0, bestFall = 0, intentional = 0, falls = 0;
        foreach (double tf in grid)
            foreach (double tr in grid)
            {
                int good = 0, restOk = 0, fallOk = 0;
                bool safe = true;
                foreach (double[] e in scored)
                {
                    bool fall = e[0] >= tf, rest = e[1] >= tr;
                    bool fallVerdict = fall && !rest, restVerdict = rest && !fall;
                    int c = (int)e[2];
                    if (c == SequenceModel.Fall && restVerdict) { safe = false; break; }
                    if (c != SequenceModel.Fall && fallVerdict) { safe = false; break; }
                    if (c == SequenceModel.Fall && fallVerdict) { good++; fallOk++; }
                    if (c == SequenceModel.Intentional && restVerdict) { good++; restOk++; }
                }
                if (!safe) continue;
                if (good > best || (good == best && tf + tr > bestF + bestR))
                {
                    best = good; bestF = tf; bestR = tr; bestRest = restOk; bestFall = fallOk;
                }
            }
        foreach (double[] e in scored)
        {
            if ((int)e[2] == SequenceModel.Intentional) intentional++;
            if ((int)e[2] == SequenceModel.Fall) falls++;
        }
        m.FallThreshold = bestF;
        m.RestThreshold = bestR;
        string line = String.Format(CultureInfo.InvariantCulture,
            "{0}: fall threshold {1:F4}, rest threshold {2:F4}. On validation, {3}/{4} intentional lie-downs get the rest verdict and {5}/{6} falls get the fall verdict, with no fall treated as rest and no non-fall treated as a fall.",
            m.Name, m.FallThreshold, m.RestThreshold, bestRest, intentional, bestFall, falls);
        Console.WriteLine(line);
        log.AppendLine("- " + line);
    }

    public sealed class Outcome
    {
        public EventKind Kind;
        public bool ShouldAlert, Optional;
        public double[] FirstAlert = new double[3];
        public double Reference;
    }

    static readonly string[] Systems = { "v11 rules", "single-frame model", "LSTM (8 s history)" };

    public static List<Outcome> Run(SequenceModel frameModel, SequenceModel lstm, int count, int seedBase,
        double length, double fpsLow, double fpsHigh, bool everyKind)
    {
        var outcomes = new Outcome[count];
        Parallel.For(0, count, i =>
        {
            var r = new Random(seedBase + i);
            EventKind kind = everyKind ? Episode.Kinds[i % Episode.Kinds.Length] : PickKind(r);
            Episode e = Episode.Create(kind, seedBase + i, length);
            var detectors = new[] {
                new Detector(Fast, Slow, e.Floor),
                frameModel == null ? null : new Detector(Fast, Slow, e.Floor, frameModel, Rest),
                lstm == null ? null : new Detector(Fast, Slow, e.Floor, lstm, Rest)
            };
            var o = new Outcome {
                Kind = kind, ShouldAlert = e.ShouldAlert, Optional = e.AlertOptional,
                Reference = double.IsNaN(e.Settled) ? 0 : e.Settled
            };
            for (int d = 0; d < 3; d++) o.FirstAlert[d] = double.NaN;
            double fps = fpsLow + (fpsHigh - fpsLow) * r.NextDouble();
            foreach (double t in e.FrameTimes(fps, r))
            {
                Blob blob;
                using (Bitmap frame = e.Render(t, RenderScale)) blob = Detector.Detect(frame);
                int fw = (int)Math.Round(Episode.Width * RenderScale), fh = (int)Math.Round(Episode.Height * RenderScale);
                for (int d = 0; d < 3; d++)
                {
                    if (detectors[d] == null) continue;
                    Result res = detectors[d].Observe(t, blob, fw, fh, true);
                    if (res.Alert && double.IsNaN(o.FirstAlert[d])) o.FirstAlert[d] = t;
                }
            }
            outcomes[i] = o;
        });
        return outcomes.ToList();
    }

    static string Pct(int a, int b) { return b == 0 ? "—" : String.Format("{0}/{1} ({2:P0})", a, b, (double)a / b); }

    public static string Summarize(List<Outcome> outcomes, string title, bool[] available)
    {
        var s = new StringBuilder();
        s.AppendLine("### " + title);
        s.AppendLine();
        s.AppendLine("| Measure | " + String.Join(" | ", Systems) + " |");
        s.AppendLine("| --- | ---: | ---: | ---: |");
        Func<Func<Outcome, bool>, Func<Outcome, int, bool>, string> row = (filter, hit) =>
        {
            var set = outcomes.Where(filter).ToList();
            var cells = new string[3];
            for (int d = 0; d < 3; d++) cells[d] = available[d] ? Pct(set.Count(o => hit(o, d)), set.Count) : "—";
            return String.Join(" | ", cells);
        };
        s.AppendLine("| Falls and unattended floor episodes alerted | " +
            row(o => o.ShouldAlert, (o, d) => !double.IsNaN(o.FirstAlert[d])) + " |");
        s.AppendLine("| Intentional lie-downs with a false alert | " +
            row(o => Episode.ClassOf(o.Kind) == SequenceModel.Intentional, (o, d) => !double.IsNaN(o.FirstAlert[d])) + " |");
        s.AppendLine("| Everyday upright activity with a false alert | " +
            row(o => Episode.ClassOf(o.Kind) == SequenceModel.Upright, (o, d) => !double.IsNaN(o.FirstAlert[d])) + " |");
        s.AppendLine("| Falls with quick recovery that alerted (acceptable) | " +
            row(o => o.Optional, (o, d) => !double.IsNaN(o.FirstAlert[d])) + " |");
        var lat = new string[3];
        for (int d = 0; d < 3; d++)
        {
            var v = outcomes.Where(o => o.ShouldAlert && Episode.ClassOf(o.Kind) == SequenceModel.Fall && !double.IsNaN(o.FirstAlert[d]))
                .Select(o => o.FirstAlert[d] - o.Reference).OrderBy(x => x).ToList();
            lat[d] = !available[d] || v.Count == 0 ? "—" : String.Format(CultureInfo.InvariantCulture, "{0:F1} s", v[v.Count / 2]);
        }
        s.AppendLine("| Median delay from floor contact to alert (falls) | " + String.Join(" | ", lat) + " |");
        s.AppendLine();
        s.AppendLine("| Scenario | Runs | Should alert | " + String.Join(" | ", Systems) + " |");
        s.AppendLine("| --- | ---: | --- | ---: | ---: | ---: |");
        foreach (EventKind k in Episode.Kinds)
        {
            var set = outcomes.Where(o => o.Kind == k).ToList();
            if (set.Count == 0) continue;
            string expected = set[0].ShouldAlert ? "yes" : set[0].Optional ? "optional" : "no";
            var cells = new string[3];
            for (int d = 0; d < 3; d++)
                cells[d] = available[d] ? set.Count(o => !double.IsNaN(o.FirstAlert[d])) + " alerted" : "—";
            s.AppendLine(String.Format("| {0} | {1} | {2} | {3} |", Describe(k), set.Count, expected, String.Join(" | ", cells)));
        }
        s.AppendLine();
        return s.ToString();
    }

    public static string Describe(EventKind k)
    {
        switch (k)
        {
            case EventKind.Walk: return "Walking";
            case EventKind.Stand: return "Standing, gesturing";
            case EventKind.SitChair: return "Sit on chair";
            case EventKind.SitQuick: return "Drop quickly onto chair";
            case EventKind.Bend: return "Bend to pick up";
            case EventKind.Crouch: return "Crouch";
            case EventKind.KneelBrief: return "Kneel briefly";
            case EventKind.EmptyRoom: return "Empty room, warm objects";
            case EventKind.NapFloor: return "Lie down on floor to rest";
            case EventKind.NapBed: return "Lie down on bed";
            case EventKind.FlopBack: return "Sit, then flop back quickly";
            case EventKind.SitFloor: return "Sit on floor";
            case EventKind.Exercise: return "Floor exercise";
            case EventKind.TripForward: return "Trip forward";
            case EventKind.FallBackward: return "Fall backward";
            case EventKind.Collapse: return "Knees buckle";
            case EventKind.SlideDown: return "Slow slide to floor";
            case EventKind.FallTowardCamera: return "Fall toward camera";
            case EventKind.FallFromChair: return "Fall out of chair";
            case EventKind.FallRecover: return "Fall, then get up";
            case EventKind.AlreadyLying: return "Already lying when seen";
        }
        return k.ToString();
    }

    static string ConfusionTable(int[,] c)
    {
        var s = new StringBuilder();
        s.AppendLine("| True class \\ predicted | " + String.Join(" | ", SequenceModel.ClassNames) + " |");
        s.AppendLine("| --- | ---: | ---: | ---: | ---: |");
        for (int i = 0; i < 4; i++)
        {
            double row = 0;
            for (int j = 0; j < 4; j++) row += c[i, j];
            var cells = new string[4];
            for (int j = 0; j < 4; j++) cells[j] = row > 0 ? String.Format("{0:P0}", c[i, j] / row) : "—";
            s.AppendLine("| " + SequenceModel.ClassNames[i] + " | " + String.Join(" | ", cells) + " |");
        }
        return s.ToString();
    }

    public static int Train(string[] args)
    {
        int scale = args.Length > 1 ? int.Parse(args[1]) : 1800;
        int epochs = args.Length > 2 ? int.Parse(args[2]) : 24;
        var total = Stopwatch.StartNew();
        var log = new StringBuilder();
        Console.WriteLine("Simulating thermal sequences through the live detector...");
        var train = Generate(scale, TrainSeeds, 30, 7, 14, "training");
        // A few dozen real clips next to thousands of simulated ones: each real clip counts 20 times.
        var real = Recordings.Load(log);
        for (int copy = 0; copy < 20; copy++) train.AddRange(real);
        var validation = Generate(Math.Max(200, scale / 6), ValidationSeeds, 30, 7, 14, "validation");
        var trainSamples = Samples(train, 2);
        var validationSamples = Samples(validation, 3);
        Console.WriteLine("Training windows by class: " + String.Join(", ",
            Enumerable.Range(0, 4).Select(c => SequenceModel.ClassNames[c] + " " + trainSamples[c].Count)));

        SequenceModel lstm = TrainModel("lstm", Window, FeatureTrack.All, train, trainSamples, validationSamples, epochs, 11);
        SequenceModel frame = TrainModel("single-frame", 1, FeatureTrack.PostureOnly, train, trainSamples, validationSamples, Math.Max(8, epochs / 2), 12);
        ChooseThresholds(lstm, validation, log);
        ChooseThresholds(frame, validation, log);
        Directory.CreateDirectory(ModelDirectory());
        lstm.Save(LstmPath);
        frame.Save(FramePath);
        Console.WriteLine("Saved " + LstmPath);
        Report(lstm, frame, validationSamples, log, total);
        return 0;
    }

    public static int Evaluate()
    {
        var log = new StringBuilder();
        log.AppendLine("- Loaded saved model weights and re-chose thresholds on validation data.");
        var validation = Generate(300, ValidationSeeds, 30, 7, 14, "validation");
        SequenceModel lstm = SequenceModel.Load(LstmPath), frame = SequenceModel.Load(FramePath);
        ChooseThresholds(lstm, validation, log);
        ChooseThresholds(frame, validation, log);
        if (Environment.GetCommandLineArgs().Contains("thresholds")) return 0;
        lstm.Save(LstmPath);
        frame.Save(FramePath);
        Report(lstm, frame, Samples(validation, 3), log, Stopwatch.StartNew());
        return 0;
    }

    static void Report(SequenceModel lstm, SequenceModel frame, List<Sample>[] validationSamples, StringBuilder log, Stopwatch total)
    {
        Console.WriteLine("Scoring complete monitoring runs on held-out sequences...");
        var test = Generate(630, TestSeeds, 30, 7, 14, "test windows");
        var testSamples = Samples(test, 3);
        var lstmConfusion = Confusion(lstm, testSamples);
        var frameConfusion = Confusion(frame, testSamples);
        var available = new[] { true, true, true };
        var runs = Run(frame, lstm, 630, TestSeeds + 500000, 40, 7, 14, true);
        var shifted = Run(frame, lstm, 420, ShiftedSeeds, 40, 4, 7, true);

        var s = new StringBuilder();
        s.AppendLine("# ThermoCare sequence model evaluation");
        s.AppendLine();
        s.AppendLine("Generated " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " by `ThermoCareSentinel --train`. ");
        s.AppendLine("**All sequences below are simulated.** They come from the project's own generator, rendered in the Rainbow palette and passed through the same warm-region detector as the live monitor. They test whether the method can use motion history. They do not measure accuracy with real people, real rooms or older adults.");
        s.AppendLine();
        s.AppendLine("## Method");
        s.AppendLine();
        s.AppendLine(String.Format("- Features: {0} numbers per 0.1 s step ({1}). No images are kept.", FeatureTrack.Size, String.Join(", ", FeatureTrack.Names)));
        s.AppendLine(String.Format("- LSTM: one layer, {0} hidden units, {1} weights, reads the last {2:F0} s.", lstm.Hidden, lstm.ParameterCount, lstm.Window * FeatureTrack.Step));
        s.AppendLine(String.Format("- Single-frame baseline: the same network given one step and posture features only ({0} weights).", frame.ParameterCount));
        s.AppendLine("- Alert fusion: a fall-like history alerts after 4 s low and 1.25 s settled. A confident intentional lie-down extends the stillness timer to 10 minutes. Anything else keeps the v11 20 s stillness rule. The v11 rapid-descent rule still applies unless the model is confident the lie-down was intentional.");
        s.AppendLine("- Training, threshold selection and testing use separate random seeds. Each test scenario type appears equally often.");
        s.AppendLine();
        s.AppendLine("## Thresholds chosen on validation data");
        s.AppendLine();
        s.Append(log);
        s.AppendLine();
        s.AppendLine("## Complete monitoring runs (40 s each)");
        s.AppendLine();
        s.Append(Summarize(runs, "Held-out simulated runs, 7–14 frames per second", available));
        s.Append(Summarize(shifted, "Stress test: 4–7 frames per second (lower than training)", available));
        s.AppendLine("## Window classification on held-out sequences");
        s.AppendLine();
        s.AppendLine(String.Format("LSTM balanced accuracy {0:P1}. Single-frame balanced accuracy {1:P1}. Rows are true classes.",
            BalancedAccuracy(lstmConfusion), BalancedAccuracy(frameConfusion)));
        s.AppendLine();
        s.AppendLine("**LSTM**");
        s.AppendLine();
        s.Append(ConfusionTable(lstmConfusion));
        s.AppendLine();
        s.AppendLine("**Single frame**");
        s.AppendLine();
        s.Append(ConfusionTable(frameConfusion));
        s.AppendLine();
        s.AppendLine("## Limits");
        s.AppendLine();
        s.AppendLine("- The simulator encodes our assumptions: falls accelerate and end with an impact, intentional lie-downs pass through a controlled sit. A real person who lies down abruptly, or a fall that looks controlled, may be classified differently.");
        s.AppendLine("- Results on simulated data are not real-world accuracy. Real staged recordings, held out by participant, are required before any accuracy claim.");
        s.AppendLine("- The monitor sounds a local check-in. It does not diagnose injury or contact anyone.");
        File.WriteAllText(ReportPath, s.ToString());
        Console.WriteLine();
        Console.WriteLine(s.ToString());
        Console.WriteLine("Wrote {0} in {1:F0} s", ReportPath, total.Elapsed.TotalSeconds);
    }

    public static int Bench(string[] args)
    {
        double scale = args.Length > 1 ? double.Parse(args[1], CultureInfo.InvariantCulture) : RenderScale;
        int threads = args.Length > 2 ? int.Parse(args[2]) : Environment.ProcessorCount;
        var w = Stopwatch.StartNew();
        int frames = 0;
        Parallel.For(0, threads * 4, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
        {
            var e = Episode.Create(Episode.Kinds[i % Episode.Kinds.Length], i, 10);
            for (double t = 0; t < 10; t += .1)
                using (Bitmap f = e.Render(t, scale)) { Detector.Detect(f); System.Threading.Interlocked.Increment(ref frames); }
        });
        Console.WriteLine("scale {0}, {1} threads: {2:F0} frames/s", scale, threads, frames / w.Elapsed.TotalSeconds);
        return 0;
    }

    // A grid of frames from one simulated sequence, for checking the generator by eye.
    public static int Sheet(string[] args)
    {
        var kind = (EventKind)Enum.Parse(typeof(EventKind), args[1], true);
        int seed = args.Length > 2 ? int.Parse(args[2]) : 1;
        string output = args.Length > 3 ? args[3] : kind + ".png";
        var e = Episode.Create(kind, seed, 30);
        int cols = 10, rows = 3, cw = 96, ch = 128;
        using (var sheet = new Bitmap(cols * cw, rows * ch))
        using (Graphics g = Graphics.FromImage(sheet))
        using (var font = new Font("Segoe UI", 8))
        {
            var detector = new Detector(Fast, Slow, e.Floor);
            for (int i = 0; i < cols * rows; i++)
            {
                double t = i * e.Length / (cols * rows);
                using (Bitmap f = e.Render(t))
                {
                    Blob b = Detector.Detect(f);
                    Result r = detector.Step(f, t);
                    var cell = new Rectangle(i % cols * cw, i / cols * ch, cw, ch);
                    g.DrawImage(f, cell);
                    if (b.Found)
                        using (var pen = new Pen(r.Low ? Color.Orange : Color.Aquamarine, 2))
                            g.DrawRectangle(pen, cell.X + b.Box.X * cw, cell.Y + b.Box.Y * ch, b.Box.Width * cw, b.Box.Height * ch);
                    using (var pen = new Pen(Color.White, 1) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash })
                        g.DrawLine(pen, cell.X, cell.Y + (float)e.Floor * ch, cell.Right, cell.Y + (float)e.Floor * ch);
                    g.DrawString(t.ToString("F1") + " s  " + e.LabelAt(t), font, Brushes.White, cell.X + 2, cell.Y + 2);
                }
            }
            sheet.Save(output, ImageFormat.Png);
        }
        Console.WriteLine("{0}: onset {1:F1}, low {2:F1}, settled {3:F1}, alert expected {4}", kind, e.Onset, e.LowFrom, e.Settled, e.ShouldAlert);
        return 0;
    }
}
