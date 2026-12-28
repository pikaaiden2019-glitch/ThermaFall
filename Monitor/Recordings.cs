using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

// Real training clips. Each clip stores only the tracked box per frame: no image is written.
// Folder: %LOCALAPPDATA%\ThermoCare\FeatureClips\<label>\<time>.csv (outside OneDrive).
static class Recordings
{
    public static readonly string[] Labels = { "Everyday activity", "Intentional lie-down", "Staged fall (padded)" };
    static readonly string[] Folders = { "everyday", "lie-down", "fall" };
    static readonly int[] Classes = { SequenceModel.Upright, SequenceModel.Intentional, SequenceModel.Fall };
    const string Magic = "# thermocare-feature-clip 1";

    public static string Root
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThermoCare", "FeatureClips"); }
    }

    public static int Count(int label)
    {
        string dir = Path.Combine(Root, Folders[label]);
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.csv").Length : 0;
    }

    public sealed class Clip
    {
        readonly int label;
        readonly double floor;
        readonly StringBuilder rows = new StringBuilder();
        double start = double.NaN;
        public Clip(int label, double floor) { this.label = label; this.floor = floor; }
        public double Seconds { get; private set; }

        public void Add(double t, Blob blob, double frameAspect)
        {
            if (double.IsNaN(start)) start = t;
            Seconds = t - start;
            rows.AppendLine(String.Format(CultureInfo.InvariantCulture, "{0:F3},{1},{2:F4},{3:F4},{4:F4},{5:F4},{6:F4},{7:F4}",
                t - start, blob.Found ? 1 : 0, blob.Box.Left, blob.Box.Top, blob.Box.Right, blob.Box.Bottom, blob.Fill, frameAspect));
        }

        public string Save()
        {
            return Save(DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
        }

        // A fixed name lets a re-import overwrite the same clip instead of duplicating it.
        public string Save(string name)
        {
            string dir = Path.Combine(Root, Folders[label]);
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, name + ".csv");
            var text = new StringBuilder();
            text.AppendLine(Magic);
            text.AppendLine("# label " + Folders[label]);
            text.AppendLine("# floor " + floor.ToString("R", CultureInfo.InvariantCulture));
            text.AppendLine("t,found,left,top,right,bottom,fill,frame_aspect");
            text.Append(rows);
            File.WriteAllText(path, text.ToString());
            return path;
        }
    }

    // Replays every saved clip through the same feature code as the live monitor.
    public static List<Training.Sequence> Load(StringBuilder log)
    {
        var list = new List<Training.Sequence>();
        for (int i = 0; i < Folders.Length; i++)
        {
            string dir = Path.Combine(Root, Folders[i]);
            if (!Directory.Exists(dir)) continue;
            foreach (string file in Directory.GetFiles(dir, "*.csv"))
            {
                // Held-out recordings are only for testing.
                if (VideoClips.IsHeldOut(Path.GetFileNameWithoutExtension(file))) continue;
                try { list.Add(Read(file, Classes[i])); }
                catch (Exception ex) { Console.WriteLine("Skipped {0}: {1}", file, ex.Message); }
            }
        }
        string line = list.Count == 0 ? "No real recorded clips found; training used simulated sequences only." :
            String.Format("Added {0} real recorded clips from {1}.", list.Count, Root);
        Console.WriteLine(line);
        log.AppendLine("- " + line);
        return list;
    }

    static Training.Sequence Read(string file, int label)
    {
        string[] lines = File.ReadAllLines(file);
        if (lines.Length < 5 || lines[0] != Magic) throw new InvalidDataException("not a feature clip");
        double floor = double.Parse(lines[2].Substring("# floor ".Length), CultureInfo.InvariantCulture);
        var track = new FeatureTrack(1000000);
        var steps = new List<double[]>();
        var times = new List<double>();
        for (int i = 4; i < lines.Length; i++)
        {
            string[] f = lines[i].Split(',');
            if (f.Length < 8) continue;
            Func<int, float> v = k => float.Parse(f[k], CultureInfo.InvariantCulture);
            var blob = new Blob();
            if (f[1] == "1") blob = new Blob { Box = System.Drawing.RectangleF.FromLTRB(v(2), v(3), v(4), v(5)), Fill = v(6) };
            int added = track.Add(double.Parse(f[0], CultureInfo.InvariantCulture), blob, v(7), floor);
            var window = track.Window(added);
            for (int k = 0; k < added; k++)
            {
                steps.Add(window[k]);
                // Real step times, so a capture stall does not shift the labels.
                times.Add(track.NextStepTime - (added - k) * FeatureTrack.Step);
            }
        }
        // The low phase starts at the first step whose center is below the floor line with a short box.
        int lowStep = -1;
        for (int k = 0; k < steps.Count; k++)
            if (steps[k][0] > 0 && steps[k][8] > 0 && steps[k][4] <= .46) { lowStep = k; break; }
        double low = lowStep < 0 ? double.NaN : times[lowStep];
        Func<double, bool> lowAt = t =>
        {
            int k = times.BinarySearch(t);
            if (k < 0) k = Math.Max(0, ~k - 1);
            double[] f = steps[Math.Min(k, steps.Count - 1)];
            return f[0] > 0 && f[8] > 0 && f[4] <= .46;
        };
        return new Training.Sequence {
            Steps = steps,
            Times = times,
            Labels = t =>
            {
                if (label == SequenceModel.Upright) return SequenceModel.Upright;
                if (double.IsNaN(low)) return -1;
                if (t < low - 1) return SequenceModel.Upright;
                if (t < low - .3) return -1;
                if (t < low + 6) return label;
                if (t < low + 8.5) return -1;
                // Someone who got back up is upright again, not lying with an unseen onset.
                return lowAt(t) ? SequenceModel.Unseen : SequenceModel.Upright;
            }
        };
    }
}
