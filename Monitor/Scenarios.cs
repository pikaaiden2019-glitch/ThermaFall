using System;
using System.Drawing;
using System.Drawing.Drawing2D;

// Deterministic inputs for the on-screen walk-through and the event regression checks.
// All geometry is synthetic. The live detector receives only the rendered pixels.
static class Scenarios
{
    public static readonly string[] Names = {
        "Rapid descent", "Slow descent", "Sit quickly", "Get back up",
        "Already on floor", "Brief bend", "Walk across", "Empty room",
        "Seated on couch", "Floor exercise", "Distant fall", "Lie on bed",
        "Brief obstruction", "Hot object", "Shortened silhouette",
        "Lie down to rest", "Lie down on bed", "Sit, then flop back", "Sit on floor",
        "Trip forward", "Knees buckle", "Slow slide down", "Fall toward camera", "Fall out of chair"
    };
    // Scenarios from index 15 come from the randomized simulator with a fixed seed (not hand-picked).
    public const int Generated = 15;
    static readonly EventKind[] Kinds = {
        EventKind.NapFloor, EventKind.NapBed, EventKind.FlopBack, EventKind.SitFloor,
        EventKind.TripForward, EventKind.Collapse, EventKind.SlideDown, EventKind.FallTowardCamera, EventKind.FallFromChair
    };
    static readonly Episode[] episodes = new Episode[Kinds.Length];

    public static Episode EpisodeFor(int scenario)
    {
        int i = scenario - Generated;
        if (i < 0 || i >= Kinds.Length) return null;
        if (episodes[i] == null) episodes[i] = Episode.Create(Kinds[i], 1, 32, .65);
        return episodes[i];
    }

    static float Ramp(double time, double start, double duration)
    {
        double x = Math.Max(0, Math.Min(1, (time - start) / duration));
        return (float)(x*x*(3 - 2*x));
    }

    public static Bitmap Frame(int scenario, double t)
    {
        Episode generated = EpisodeFor(scenario);
        if (generated != null) return generated.Render(t);
        Bitmap image = new Bitmap(224, 256);
        using (Graphics g = Graphics.FromImage(image))
        using (var wall = new LinearGradientBrush(new Rectangle(0,0,224,256),
            Color.FromArgb(18,25,135), Color.FromArgb(20,45,170), 90f))
        using (var floor = new SolidBrush(Color.FromArgb(20,36,148)))
        using (var body = new LinearGradientBrush(new Rectangle(-34,-106,68,212),
            Color.OrangeRed, Color.YellowGreen, 90f))
        using (var limb = new Pen(Color.FromArgb(176,221,49), 14))
        using (var skin = new Pen(Color.Gold, 12))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.FillRectangle(wall, 0,0,224,256);
            g.FillRectangle(floor, 0,163,224,93);
            g.FillEllipse(Brushes.OrangeRed,19,9,12,6);
            if (scenario == 7 || (scenario == 12 && t > 2 && t < 4)) return image;
            if (scenario == 13)
            {
                g.FillRectangle(Brushes.Orange,35,181,58,16);
                return image;
            }

            float down = Ramp(t, 2, scenario == 1 ? 4.5 : 0.62);
            if (scenario == 8) down = Ramp(t,2,2.4);
            // Getting down to exercise is deliberate: 1.6 s, within the 0.64–1.96 s measured for sitting on the floor in our recordings.
            if (scenario == 9) down = Ramp(t,2,1.6);
            if (scenario == 4) down = 1;
            if (scenario == 3 || scenario == 5) down -= Ramp(t, 4, .72);
            if (scenario == 6 || scenario == 12) down = 0;
            bool sitting = scenario == 2 || scenario == 8;
            float scale = scenario == 10 ? .58f : 1;
            float x = scenario == 6 ? 112 + 64 * (float)Math.Sin(t) : 112;
            float targetY = sitting ? 164 : scenario == 11 ? 120 : 206;
            float y = 232 - 102 * scale + down * (targetY - (232 - 102 * scale));
            float angle = 90 * down;
            if (sitting) angle = 0;
            if (scenario == 8) angle = 24 * down;
            if (scenario == 5) angle *= 0.74f;
            if (scenario == 9) { y += down * 19 * (float)Math.Sin(3*t); angle += down*10*(float)Math.Sin(3*t); }
            g.TranslateTransform(x, y);
            g.RotateTransform(angle);
            float length = sitting ? 1 - .35f*down : scenario == 14 ? 1 - .49f*down : 1;
            g.ScaleTransform(scale, scale * length);
            g.FillEllipse(Brushes.OrangeRed,-15,-100,30,32);
            g.FillRectangle(Brushes.Gold,-7,-73,14,12);
            g.FillEllipse(body,-23,-66,46,92);
            limb.StartCap = limb.EndCap = LineCap.Round;
            foreach (int side in new int[]{-1,1})
            {
                g.DrawLine(limb, side*16,-49, side*27,10);
                g.DrawLine(skin, side*27,8, side*27,17);
                g.DrawLine(limb, side*10,11, side*14,91);
                g.DrawLine(skin, side*14,89, side*14,99);
            }
        }
        return image;
    }
}
