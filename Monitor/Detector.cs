using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

public sealed class Result
{
    public bool Found, Low, Rapid, Alert, Muted, ModelReady, Sudden;
    public double LowSeconds, StillSeconds, PFall, PRest, PUnseen;
    // 0 not low, 1 fall-like history, 2 intentional lie-down, 3 unclear history.
    public int Verdict;
    public double StillLimit;
    // Why the current check-in fired; empty when there is none.
    public string Reason = "";
    public RectangleF Box;
    // The person's outline as a simple polygon, in the same 0..1 units as Box. Null when unknown; drawing only.
    public PointF[] Outline;
}

// One subject and a fixed, upright camera. Times refer to the incoming frames.
// Without a sequence model this is exactly the v11 rule detector.
public sealed class Detector
{
    public const int NotLow = 0, FallLike = 1, Intentional = 2, Unclear = 3;
    private const double DescentWindow = 1.5;
    private const double MaxGap = 1.0;
    private const double OcclusionGrace = .35;
    // Only the descent counts: later scores, while the person already lies still, are ignored.
    // On live recordings the simulation-trained model scored people lying calmly as 100% fall.
    private const double LatchSeconds = 2;
    // With a model: a slow descent the model calls a fall gets a check-in after 30 s on the floor, moving or
    // not (a seizure or a struggle is not stillness). A low posture with no fall evidence gets one after
    // 5 min of stillness, or 10 min when the model saw a deliberate lie-down.
    public const double SlowFallSeconds = 30, UnclearStillSeconds = 300;
    private const double MemorySeconds = 1.5;
    private readonly double fastSeconds, slowSeconds, floorFraction, restSeconds;
    private readonly Queue<Observation> upright = new Queue<Observation>();
    private double lastTime, lastLow, lowSeconds, stillSeconds, standingStart;
    private bool rapid, alert, muted;
    private string reason = "";
    private RectangleF anchor;

    private readonly SequenceModel model;
    private readonly FeatureTrack track;
    private readonly SequenceModel.Workspace workspace;
    private readonly Queue<double[]> recent = new Queue<double[]>();
    private readonly Queue<double[]> lastPredictions = new Queue<double[]>();
    private readonly double[] smooth = new double[4];
    private bool ready;
    private double episodeStart, episodeFall, episodeRest, lastFallLike = double.NaN;
    private bool sawDescent;
    private double lastUpright = double.NaN;
    // Start of the current run of short, solid shapes entirely below the floor line.
    private double flatSince = double.NaN;
    private const double FlatSeconds = 2;
    // Sudden fall: the top of a standing person's box drops by a quarter of the image height within 0.45 s.
    // In our recordings every staged fall did this in 0.04–0.40 s; lie-downs and sitting took 0.48 s or longer.
    // It then alerts after 2.5 s on the floor, without waiting for stillness. Someone who gets up within 2.5 s does not trigger it.
    public const double SuddenDrop = .25, SuddenWindow = .45, SuddenLead = 2, SuddenConfirm = 2.5;
    private readonly Queue<double[]> tops = new Queue<double[]>();
    private double lastSudden = double.NaN;
    private bool sudden;

    private struct Observation
    {
        public double Time;
        public RectangleF Box;
    }

    public Detector(double fastSeconds, double slowSeconds, double floorFraction)
        : this(fastSeconds, slowSeconds, floorFraction, null, 600) { }

    // restSeconds: stillness allowed after a confidently intentional lie-down on the floor.
    public Detector(double fastSeconds, double slowSeconds, double floorFraction, SequenceModel model, double restSeconds)
    {
        if (!(fastSeconds > 0 && slowSeconds > 0 && floorFraction >= 0 && floorFraction <= 1 &&
              (model == null || restSeconds >= slowSeconds)))
            throw new ArgumentOutOfRangeException("Check the timers and floor fraction.");
        this.fastSeconds = fastSeconds;
        this.slowSeconds = slowSeconds;
        this.floorFraction = floorFraction;
        this.restSeconds = restSeconds;
        this.model = model;
        if (model != null)
        {
            if (model.Inputs != FeatureTrack.Size || model.Classes != 4)
                throw new ArgumentException("The sequence model does not match this feature set.");
            track = new FeatureTrack(Math.Max(model.Window, 10));
            workspace = new SequenceModel.Workspace(model);
        }
        Reset();
    }

    public SequenceModel Model { get { return model; } }

    public void Reset()
    {
        alert = muted = false;
        reason = "";
        lastTime = double.NaN;
        lastFallLike = double.NaN;
        lastUpright = double.NaN;
        LoseTrack();
    }

    public void Acknowledge()
    {
        if (!alert) return;
        alert = false;
        reason = "";
        muted = true;
        LoseTrack();
    }

    private void LoseTrack()
    {
        upright.Clear();
        standingStart = double.NaN;
        flatSince = double.NaN;
        tops.Clear();
        lastSudden = double.NaN;
        if (track != null) track.Clear();
        recent.Clear();
        lastPredictions.Clear();
        ready = false;
        EndLow();
    }

    private void EndLow()
    {
        lastLow = double.NaN;
        lowSeconds = stillSeconds = 0;
        rapid = false;
        sudden = false;
        episodeStart = double.NaN;
        episodeFall = episodeRest = 0;
        sawDescent = false;
    }

    private static float CenterY(RectangleF box)
    {
        return box.Top + box.Height / 2;
    }

    private static bool Moved(RectangleF box, RectangleF origin)
    {
        // Center motion is less sensitive to a small limb changing the silhouette.
        return Math.Abs(box.Left + box.Right - origin.Left - origin.Right) > .08 ||
               Math.Abs(CenterY(box) - CenterY(origin)) > .04 ||
               Math.Abs(box.Width - origin.Width) > .09 ||
               Math.Abs(box.Height - origin.Height) > .09;
    }

    private static bool Near(RectangleF a, RectangleF b)
    {
        // A drop can expand the box sideways, but should not jump across the room.
        return a.Left <= b.Right + .04 && b.Left <= a.Right + .04 &&
               a.Bottom + .10 >= b.Top && b.Bottom + .10 >= a.Top;
    }

    private bool RecentDescent(RectangleF box)
    {
        foreach (Observation prior in upright)
            if (Near(prior.Box, box) && CenterY(box) - CenterY(prior.Box) >= .16 &&
                box.Height <= .72 * prior.Box.Height) return true;
        return false;
    }

    public Result Step(Bitmap frame, double timestampSeconds)
    {
        if (frame == null) return Observe(timestampSeconds, new Blob(), 1, 1, false);
        return Observe(timestampSeconds, Detect(frame), frame.Width, frame.Height, true);
    }

    // Runs the model on the newest window and keeps a short, smoothed history.
    private void Predict(double t)
    {
        // One second of history is the minimum before the model's output is used.
        if (track.Count < 10) return;
        double[] p = model.Predict(track.Window(model.Window), workspace);
        lastPredictions.Enqueue((double[])p.Clone());
        while (lastPredictions.Count > 3) lastPredictions.Dequeue();
        Array.Clear(smooth, 0, smooth.Length);
        foreach (double[] q in lastPredictions)
            for (int k = 0; k < 4; k++) smooth[k] += q[k] / lastPredictions.Count;
        ready = true;
        recent.Enqueue(new[] { t, smooth[SequenceModel.Fall], smooth[SequenceModel.Intentional] });
    }

    private double RecentMax(int column)
    {
        double best = 0;
        foreach (double[] r in recent) best = Math.Max(best, r[column]);
        return best;
    }

    // Frame-level entry point. The evaluation reuses one detected blob for several detectors.
    public Result Observe(double timestampSeconds, Blob blob, int frameWidth, int frameHeight, bool hasFrame)
    {
        double t = timestampSeconds;
        RectangleF box = blob.Box;
        if (t < lastTime || t - lastTime > MaxGap || !hasFrame) LoseTrack();
        if (model != null && hasFrame && track.Add(t, blob, (double)frameWidth / frameHeight, floorFraction) > 0) Predict(t);
        while (recent.Count > 0 && t - recent.Peek()[0] > MemorySeconds) recent.Dequeue();
        double previous = lastTime;
        lastTime = t;
        // Dropouts pause the timers. A longer interruption breaks continuity.
        if (previous != lastLow && t - lastLow > OcclusionGrace) EndLow();
        if (box.IsEmpty)
        {
            standingStart = double.NaN;
            flatSince = double.NaN;
            // A drop is only measured on an unbroken track; losing the target in between means it may be someone else.
            tops.Clear();
            if (t - lastLow > OcclusionGrace) EndLow();
            return Output(false, box, false);
        }

        // Compare dimensions in pixels so portrait crops keep their actual aspect ratio.
        double aspect = box.Width * frameWidth / (box.Height * frameHeight);
        bool standing = aspect < .85 && box.Height >= .33 && CenterY(box) < floorFraction;
        while (upright.Count > 0 && t - upright.Peek().Time > DescentWindow)
            upright.Dequeue();
        if (!double.IsNaN(lastLow) && !Near(anchor, box)) EndLow();
        bool floor = CenterY(box) >= floorFraction && box.Height <= .46;
        bool drop = floor && (rapid || RecentDescent(box));
        bool modelDrop = model != null && floor && RecentMax(1) >= model.FallThreshold;
        // A descent toward the lens produces a more compact floor posture.
        // A compact shape without an observed descent is too ambiguous.
        // Someone lying along the camera's line of sight looks narrow, not wide. Count it as low when nothing
        // rises above the floor line and the shape is short and solid for 2 s. A low chair splits the body (low fill)
        // and in our recordings never held this shape for more than 1 s.
        bool flatNow = box.Top >= floorFraction && box.Height <= .30 && blob.Fill >= .45;
        if (!flatNow) flatSince = double.NaN;
        else if (double.IsNaN(flatSince)) flatSince = t;
        bool flat = flatNow && t - flatSince >= FlatSeconds;
        bool low = floor && (aspect >= 1.25 || (drop && aspect >= .95) || (modelDrop && aspect >= .75) || flat);
        if (standing)
        {
            if (double.IsNaN(standingStart)) standingStart = t;
            if (t - standingStart >= .6) muted = false;
            lastUpright = t;
            upright.Enqueue(new Observation { Time = t, Box = box });
        }
        else standingStart = double.NaN;
        // Head-drop speed. Each entry: time, box top, and the box while upright or bent.
        while (tops.Count > 0 && t - tops.Peek()[0] > SuddenWindow) tops.Dequeue();
        foreach (double[] s in tops)
        {
            var from = new RectangleF((float)s[2], (float)s[1], (float)s[3], (float)s[4]);
            // The start must look like the same person: a body-wide box whose bottom stays near the floor contact.
            // A jump of the tracker from a thin warm strip (a door frame, a lamp) to a person on the floor is not a drop.
            // The feet stay where they were, so the old box's middle lies over the new, lying box.
            double middle = from.Left + from.Width / 2;
            if (box.Top - s[1] >= SuddenDrop && Near(from, box) && from.Width >= .12 && box.Width >= .12 &&
                Math.Abs(box.Bottom - from.Bottom) <= .25 &&
                middle >= box.Left - .05 && middle <= box.Right + .05) { lastSudden = t; break; }
        }
        // The drop may start from a bent posture, so any tall box (not lying) can be the starting point.
        if (box.Height >= .33) tops.Enqueue(new double[] { t, box.Top, box.Left, box.Width, box.Height });

        if (low)
        {
            if (double.IsNaN(lastLow))
            {
                rapid = drop;
                // A sudden drop also covers a floor episode that restarts after flicker, until the person stands again.
                sudden = t - lastSudden <= SuddenLead ||
                         (t - lastSudden <= 10 && !(lastUpright > lastSudden));
                if (sudden) rapid = true;
                anchor = box;
                upright.Clear();
                // Include the moments just before the posture became low: that is where the descent is.
                episodeStart = t;
                episodeFall = RecentMax(1);
                episodeRest = RecentMax(2);
                // Intentional is only trusted when the model watched the person go down from upright.
                sawDescent = recent.Count > 0 && t - lastUpright <= 8;
            }
            else if (model != null && t - episodeStart <= LatchSeconds && ready)
            {
                episodeFall = Math.Max(episodeFall, smooth[SequenceModel.Fall]);
                episodeRest = Math.Max(episodeRest, smooth[SequenceModel.Intentional]);
            }
            double dt = previous == lastLow ? t - previous : 0;
            lastLow = t;
            lowSeconds += dt;
            if (Moved(box, anchor))
            {
                stillSeconds = 0;
                anchor = box;
            }
            else stillSeconds += dt;
            bool settled = stillSeconds >= Math.Min(1.25, fastSeconds);
            int verdict = Verdict();
            if (verdict == FallLike) lastFallLike = t;
            if (!muted && !alert)
            {
                if (sudden && lowSeconds >= SuddenConfirm) reason = "sudden drop, then " + SuddenConfirm.ToString("F1") + " s on the floor";
                else if (model == null && verdict == FallLike && lowSeconds >= fastSeconds && settled) reason = "fall-like movement, then " + fastSeconds.ToString("F0") + " s low";
                else if (model != null && verdict == FallLike && lowSeconds >= SlowFallSeconds) reason = "slow fall-like descent, then " + SlowFallSeconds.ToString("F0") + " s on the floor";
                else if (stillSeconds >= StillLimit(verdict)) reason = StillLimit(verdict).ToString("F0") + " s still in a low posture";
                else reason = "";
                if (reason.Length > 0) alert = true;
            }
        }
        else if (standing || t - lastLow > OcclusionGrace) EndLow();
        return Output(true, box, low);
    }

    private int Verdict()
    {
        double t0 = lastTime;
        // A sudden head drop is treated as a fall whatever the model says.
        if (sudden) return FallLike;
        if (model == null) return rapid ? FallLike : Unclear;
        bool fall = episodeFall >= model.FallThreshold;
        // Rest needs a confident score, no fall-like score, and an upright person seen within 8 s.
        bool rest = episodeRest >= model.RestThreshold && sawDescent;
        if (fall && !rest) return FallLike;
        if (rest && !fall) return Intentional;
        // The v11 box-shrink rule is not used here: on live recordings, tracker jumps triggered it.
        return Unclear;
    }

    private double StillLimit(int verdict)
    {
        if (verdict == Intentional) return restSeconds;
        return model == null ? slowSeconds : Math.Max(slowSeconds, UnclearStillSeconds);
    }

    private Result Output(bool found, RectangleF box, bool low)
    {
        int verdict = low ? Verdict() : NotLow;
        return new Result {
            Found = found, Box = box, Low = low, Rapid = low && verdict == FallLike, Sudden = low && sudden, Alert = alert, Muted = muted,
            LowSeconds = low ? lowSeconds : 0, StillSeconds = low ? stillSeconds : 0,
            ModelReady = ready, PFall = ready ? smooth[SequenceModel.Fall] : 0,
            PRest = ready ? smooth[SequenceModel.Intentional] : 0, PUnseen = ready ? smooth[SequenceModel.Unseen] : 0,
            Verdict = verdict, StillLimit = low ? StillLimit(verdict) : 0, Reason = alert ? reason : ""
        };
    }

    public const double MinHotShare = .02;

    public static Blob Detect(Bitmap frame)
    {
        double scale = Math.Min(1.0, 128.0 / Math.Max(frame.Width, frame.Height));
        int w = Math.Max(1, (int)Math.Round(frame.Width * scale));
        int h = Math.Max(1, (int)Math.Round(frame.Height * scale));
        byte[] rgb = new byte[w * h * 4];
        using (Bitmap small = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        {
            using (Graphics g = Graphics.FromImage(small)) g.DrawImage(frame, 0, 0, w, h);
            BitmapData data = small.LockBits(new Rectangle(0, 0, w, h),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(data.Scan0, rgb, 0, rgb.Length); }
            finally { small.UnlockBits(data); }
        }

        // A one-pixel border keeps eight-neighbor flood fill inside the image.
        int stride = w + 2;
        bool[] warm = new bool[stride * (h + 2)];
        int pixel = 0;
        for (int y = 1; y <= h; y++)
        for (int x = 1; x <= w; x++, pixel += 4)
        {
            int blue = rgb[pixel], green = rgb[pixel + 1], red = rgb[pixel + 2];
            // Keep cooler clothing attached to the warmer regions in the Rainbow palette.
            warm[y * stride + x] = Math.Max(red, green) - blue > 20 ||
                                   (green >= 120 && green - blue > -25);
        }

        int[] neighbors = { -stride - 1, -stride, -stride + 1, -1, 1, stride - 1, stride, stride + 1 };
        int[] queue = new int[w * h];
        int[] owner = new int[warm.Length];
        int component = 0, bestComponent = 0;
        int largest = w * h / 65;
        RectangleF best = RectangleF.Empty;
        float fill = 0;
        for (int start = 0; start < warm.Length; start++)
        {
            if (!warm[start]) continue;
            int count = 1, hot = 0, left = w, top = h, right = 0, bottom = 0;
            component++;
            owner[start] = component;
            queue[0] = start;
            warm[start] = false;
            for (int head = 0; head < count; head++)
            {
                int p = queue[head], x = p % stride, y = p / stride;
                // Body heat: the hottest palette colors (yellow to red) have a strong red channel.
                if (rgb[((y - 1) * w + (x - 1)) * 4 + 2] >= 170) hot++;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
                foreach (int offset in neighbors)
                {
                    int next = p + offset;
                    if (!warm[next]) continue;
                    warm[next] = false;
                    owner[next] = component;
                    queue[count++] = next;
                }
            }
            if (count <= largest) continue;
            // Ignore small thin fixtures and highly rectangular patches of constant heat.
            int width = right - left + 1, height = bottom - top + 1;
            if (height < .085 * h && width < .4 * w) continue;
            if (count > .95 * width * height && count < .05 * w * h) continue;
            // TopView stretches its colors to whatever is in view. With nobody there, walls turn green or teal
            // and look warm. A real person always includes hot colors: at least 4.4% of the box in every
            // tracked frame of our 74 recordings, against 0% for empty-room frames. Require 2%.
            if (hot < MinHotShare * width * height) continue;
            largest = count;
            bestComponent = component;
            best = RectangleF.FromLTRB((left - 1f) / w, (top - 1f) / h, (float)right / w, (float)bottom / h);
            fill = (float)count / (width * height);
        }
        // Reject palette washouts and tiny hot objects.
        if (largest > .78 * w * h || Math.Max(best.Width, best.Height) < .2) return new Blob();
        return new Blob { Box = best, Fill = fill, Outline = Trace(owner, stride, w, h, bestComponent) };
    }

    // Outline of one component: the left and right edge of each row, smoothed and reduced to a few corners.
    // Rows of an eight-connected component never have gaps, so the two edges always join up.
    static PointF[] Trace(int[] owner, int stride, int w, int h, int id)
    {
        var rows = new List<int>(); var lefts = new List<float>(); var rights = new List<float>();
        for (int y = 1; y <= h; y++)
        {
            int a = -1, b = -1;
            for (int x = 1; x <= w; x++)
                if (owner[y * stride + x] == id) { if (a < 0) a = x; b = x; }
            if (a < 0) continue;
            rows.Add(y); lefts.Add(a - 1); rights.Add(b);
        }
        int n = rows.Count;
        if (n < 2) return null;
        // A three-row median removes single-row spikes from palette noise.
        float[] l = Median(lefts), r = Median(rights);
        var left = new List<PointF>(); var right = new List<PointF>();
        for (int i = 0; i < n; i++)
        {
            float y0 = rows[i] - 1, y1 = rows[i];
            left.Add(new PointF(l[i], i == 0 ? y0 : (y0 + y1) / 2)); 
            right.Add(new PointF(r[i], i == 0 ? y0 : (y0 + y1) / 2));
        }
        left.Add(new PointF(l[n - 1], rows[n - 1])); right.Add(new PointF(r[n - 1], rows[n - 1]));
        // Loosen the tolerance until the shape has at most 14 corners.
        for (double tolerance = 1.2; ; tolerance *= 1.4)
        {
            List<PointF> a = Simplify(left, tolerance), b = Simplify(right, tolerance);
            if (a.Count + b.Count > 14 && tolerance < 40) continue;
            var shape = new List<PointF>();
            foreach (PointF q in a) shape.Add(new PointF(q.X / w, q.Y / h));
            for (int i = b.Count - 1; i >= 0; i--) shape.Add(new PointF(b[i].X / w, b[i].Y / h));
            return shape.ToArray();
        }
    }

    static float[] Median(List<float> v)
    {
        var m = new float[v.Count];
        for (int i = 0; i < v.Count; i++)
        {
            float a = v[Math.Max(0, i - 1)], b = v[i], c = v[Math.Min(v.Count - 1, i + 1)];
            m[i] = Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
        }
        return m;
    }

    // Douglas-Peucker: keep the end points and any point farther than the tolerance from the line between them.
    static List<PointF> Simplify(List<PointF> p, double tolerance)
    {
        var keep = new bool[p.Count];
        keep[0] = keep[p.Count - 1] = true;
        var spans = new Stack<int[]>();
        spans.Push(new[] { 0, p.Count - 1 });
        while (spans.Count > 0)
        {
            int[] s = spans.Pop();
            double dx = p[s[1]].X - p[s[0]].X, dy = p[s[1]].Y - p[s[0]].Y, len = Math.Sqrt(dx * dx + dy * dy);
            int far = -1; double most = tolerance;
            for (int i = s[0] + 1; i < s[1]; i++)
            {
                double d = len < 1e-6 ? Math.Sqrt(Math.Pow(p[i].X - p[s[0]].X, 2) + Math.Pow(p[i].Y - p[s[0]].Y, 2))
                    : Math.Abs(dy * (p[i].X - p[s[0]].X) - dx * (p[i].Y - p[s[0]].Y)) / len;
                if (d > most) { most = d; far = i; }
            }
            if (far < 0) continue;
            keep[far] = true;
            spans.Push(new[] { s[0], far }); spans.Push(new[] { far, s[1] });
        }
        var result = new List<PointF>();
        for (int i = 0; i < p.Count; i++) if (keep[i]) result.Add(p[i]);
        return result;
    }
}
