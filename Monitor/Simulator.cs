using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

// Side-view joint angles in degrees. Torso is measured from straight up, limbs from straight down.
// Positive angles point toward the direction the person faces.
public struct Pose
{
    public double Torso, Thigh, Shin, Arm, Fore;
    public Pose(double torso, double thigh, double shin, double arm, double fore)
    {
        Torso = torso; Thigh = thigh; Shin = shin; Arm = arm; Fore = fore;
    }
    public static Pose Lerp(Pose a, Pose b, double u)
    {
        return new Pose(a.Torso + u * (b.Torso - a.Torso), a.Thigh + u * (b.Thigh - a.Thigh),
            a.Shin + u * (b.Shin - a.Shin), a.Arm + u * (b.Arm - a.Arm), a.Fore + u * (b.Fore - a.Fore));
    }
    public Pose Plus(Pose d, double u)
    {
        return new Pose(Torso + u * d.Torso, Thigh + u * d.Thigh, Shin + u * d.Shin, Arm + u * d.Arm, Fore + u * d.Fore);
    }
    public static readonly Pose Stand = new Pose(0, 0, 0, 8, 14);
    public static readonly Pose Chair = new Pose(6, 88, 3, 22, 70);
    public static readonly Pose SitLegsOut = new Pose(12, 90, 90, 25, 45);
    public static readonly Pose SitKneesUp = new Pose(16, 128, 22, 35, 60);
    public static readonly Pose Supine = new Pose(-90, 88, 90, 85, 90);
    public static readonly Pose Prone = new Pose(90, -88, -90, 100, 95);
    public static readonly Pose Kneel = new Pose(80, 2, -88, 5, 0);
    public static readonly Pose Squat = new Pose(35, 102, -25, 40, 60);
    public static readonly Pose Bend = new Pose(78, 6, 0, -4, -4);
    public static readonly Pose Buckled = new Pose(28, 105, -45, 20, 30);
    public static readonly Pose Slumped = new Pose(24, 82, 84, 8, 10);
    public static readonly Pose Stumble = new Pose(22, -8, -4, 50, 70);
}

public enum EventKind
{
    Walk, Stand, SitChair, SitQuick, Bend, Crouch, KneelBrief, EmptyRoom,
    NapFloor, NapBed, FlopBack, SitFloor, Exercise,
    TripForward, FallBackward, Collapse, SlideDown, FallTowardCamera, FallFromChair, FallRecover,
    AlreadyLying
}

// One randomized, deterministic thermal sequence with ground-truth timing.
public sealed class Episode
{
    public static readonly EventKind[] Kinds = (EventKind[])Enum.GetValues(typeof(EventKind));
    public const int Width = 240, Height = 320;

    public readonly EventKind Kind;
    public readonly int Label, Seed;
    public readonly double Length;
    public double Onset = double.NaN, LowFrom = double.NaN, Settled = double.NaN, Recover = double.NaN;
    public bool ShouldAlert, AlertOptional;
    public double Floor;

    sealed class Key
    {
        public double T, X, Surface, Yaw;
        public Pose P;
        public int Ease;
        public bool Walk;
    }
    sealed class Bump
    {
        public double T, Duration, Dx;
        public Pose D;
    }
    sealed class Wave
    {
        public double From, To, Period;
        public Pose D;
    }

    const int Smooth = 0, Gravity = 1, Linear = 2;
    readonly List<Key> keys = new List<Key>();
    readonly List<Bump> bumps = new List<Bump>();
    readonly List<Wave> waves = new List<Wave>();
    readonly List<double> impacts = new List<double>();
    readonly Random rng;

    // Scene
    double floorTop, feetY, scale, bedTop = double.NaN, bedLeft, bedRight, blanketFrom = double.NaN, kDepth = .3;
    int facing = 1;
    bool present = true, ceilingLight, radiator, pet;
    double radiatorX, radiatorY, petY, petSpeed, petX0, lightX, wallShift;
    Color skin, shirt, trousers;
    double stepRate, jitter;
    readonly double[] limbScale = new double[3];

    Episode(EventKind kind, int seed, double length)
    {
        Kind = kind;
        Seed = seed;
        Length = length;
        Label = ClassOf(kind);
        rng = new Random(seed * 7919 + (int)kind * 104729);
    }

    public static int ClassOf(EventKind kind)
    {
        switch (kind)
        {
            case EventKind.NapFloor: case EventKind.NapBed: case EventKind.FlopBack:
            case EventKind.SitFloor: case EventKind.Exercise:
                return SequenceModel.Intentional;
            case EventKind.TripForward: case EventKind.FallBackward: case EventKind.Collapse:
            case EventKind.SlideDown: case EventKind.FallTowardCamera: case EventKind.FallFromChair:
            case EventKind.FallRecover:
                return SequenceModel.Fall;
            case EventKind.AlreadyLying:
                return SequenceModel.Unseen;
            default:
                return SequenceModel.Upright;
        }
    }

    double R(double a, double b) { return a + (b - a) * rng.NextDouble(); }
    bool Chance(double p) { return rng.NextDouble() < p; }

    // Sequence label for a window that ends at time t. -1 means ambiguous: not used for training.
    public int LabelAt(double t)
    {
        if (Label == SequenceModel.Upright || Label == SequenceModel.Unseen) return Label;
        if (t < Onset) return SequenceModel.Upright;
        if (t < LowFrom - .3) return -1;
        if (!double.IsNaN(Recover))
        {
            if (t >= Recover + .5) return SequenceModel.Upright;
            if (t >= Recover - 1.5) return -1;
        }
        if (t < Settled + 6) return Label;
        if (t < Settled + 8.5) return -1;
        return SequenceModel.Unseen;
    }

    // ----- Script building -----
    double now, x, surface, yaw;
    Pose pose;

    void Add(double duration, Pose p, int ease, double dx, double newSurface, double newYaw, bool walk)
    {
        now += Math.Max(.01, duration);
        x += dx;
        pose = p;
        surface = newSurface;
        yaw = newYaw;
        keys.Add(new Key { T = now, P = p, Ease = ease, X = x, Surface = surface, Yaw = yaw, Walk = walk });
    }
    void Hold(double d) { Add(d, pose, Smooth, 0, surface, yaw, false); }
    void Move(double d, Pose p, int ease) { Add(d, p, ease, 0, surface, yaw, false); }
    void MoveTo(double d, Pose p, int ease, double newSurface, double newYaw) { Add(d, p, ease, 0, newSurface, newYaw, false); }
    void WalkTo(double target)
    {
        double distance = Math.Abs(target - x);
        if (distance < 4) return;
        facing = target > x ? 1 : -1;
        double speed = scale * R(.35, .6);
        Add(distance / speed, Pose.Stand, Linear, target - x, surface, yaw, true);
    }
    void Fidget(double from, double to, double amount)
    {
        for (double t = from + R(1, 4); t < to - 1; t += R(2.5, 7))
            bumps.Add(new Bump {
                T = t, Duration = R(.8, 2),
                D = new Pose(R(-8, 8) * amount, R(-15, 15) * amount, R(-15, 15) * amount, R(-30, 30) * amount, R(-30, 30) * amount),
                Dx = R(-.03, .03) * scale * amount
            });
    }
    double Clamp(double v, double lo, double hi) { return Math.Max(lo, Math.Min(hi, v)); }

    // Face the side with more room, so the body lands mostly inside the frame.
    void FaceOpen(bool headForward)
    {
        int open = x < Width / 2.0 ? 1 : -1;
        facing = headForward ? open : -open;
    }

    void Prelude()
    {
        Hold(R(.4, 2.5));
        if (Chance(.6)) WalkTo(Clamp(x + R(-.8, .8) * scale, .25 * Width, .75 * Width));
        if (Chance(.3)) { Move(R(.6, 1.2), Pose.Bend, Smooth); Move(R(.6, 1.2), Pose.Stand, Smooth); }
        Hold(R(.3, 1.5));
    }

    void Impact()
    {
        impacts.Add(now);
        LowFrom = Settled = now;
    }

    void AfterFall(bool attempts)
    {
        double start = now;
        if (attempts && Chance(.45))
            for (double t = now + R(1.5, 4); t < Length - 2; t += R(4, 9))
                bumps.Add(new Bump { T = t, Duration = R(1, 2.2), D = new Pose(-18, 10, 0, 20, 10), Dx = 0 });
        else if (Chance(.4)) Fidget(start, Length, .35);
        ShouldAlert = true;
    }

    void Settle(double amount)
    {
        Fidget(now, Math.Min(Length, now + R(8, 20)), amount);
    }

    public static Episode Create(EventKind kind, int seed, double length)
    {
        return Create(kind, seed, length, double.NaN);
    }

    // fixedFloor places the far edge of the floor at that fraction of the image height.
    public static Episode Create(EventKind kind, int seed, double length, double fixedFloor)
    {
        var e = new Episode(kind, seed, length);
        e.fixedFloor = fixedFloor;
        e.Build();
        return e;
    }
    double fixedFloor = double.NaN;

    void Build()
    {
        // Camera and room
        floorTop = R(.57, .70) * Height;
        if (!double.IsNaN(fixedFloor)) floorTop = fixedFloor * Height;
        double depth = R(.3, 1);
        feetY = floorTop + depth * (.975 * Height - floorTop);
        scale = Height * (.40 + .45 * depth) * R(.9, 1.08);
        Floor = Clamp(floorTop / Height + R(-.03, .03), .35, .9);
        if (!double.IsNaN(fixedFloor)) Floor = fixedFloor;
        kDepth = R(.12, .3);
        ceilingLight = Chance(.6);
        lightX = R(.1, .9) * Width;
        radiator = Chance(.25);
        radiatorX = R(.05, .8) * Width;
        radiatorY = R(.45, .75) * Height;
        pet = Chance(.08);
        petY = R(floorTop + 20, Height - 10);
        petX0 = R(0, Width);
        petSpeed = R(-30, 30);
        wallShift = R(-8, 8);
        Color[] skins = { Color.OrangeRed, Color.FromArgb(240, 40, 30), Color.FromArgb(255, 95, 20), Color.FromArgb(255, 140, 0) };
        Color[] shirts = { Color.Orange, Color.YellowGreen, Color.Gold, Color.FromArgb(120, 220, 60), Color.FromArgb(255, 120, 40), Color.FromArgb(60, 190, 120) };
        Color[] legs = { Color.FromArgb(110, 210, 70), Color.FromArgb(160, 220, 40), Color.FromArgb(70, 190, 110), Color.FromArgb(200, 210, 40), Color.FromArgb(60, 170, 140) };
        skin = skins[rng.Next(skins.Length)];
        shirt = shirts[rng.Next(shirts.Length)];
        trousers = legs[rng.Next(legs.Length)];
        for (int i = 0; i < 3; i++) limbScale[i] = R(.92, 1.08);
        stepRate = R(1.6, 2.2);
        jitter = R(0, .006);

        x = R(.25, .75) * Width;
        facing = Chance(.5) ? 1 : -1;
        yaw = R(0, 35);
        pose = Pose.Stand;
        surface = 0;
        now = 0;
        keys.Add(new Key { T = 0, P = pose, X = x, Surface = 0, Yaw = yaw });
        Onset = double.NaN;

        switch (Kind)
        {
            case EventKind.EmptyRoom:
                present = false;
                radiator = radiator || Chance(.4);
                pet = pet || Chance(.3);
                break;
            case EventKind.Walk:
                Hold(R(.2, 1));
                while (now < Length)
                {
                    WalkTo(R(.2, .8) * Width);
                    Hold(R(.2, 2));
                }
                break;
            case EventKind.Stand:
                Hold(1);
                Fidget(0, Length, 1);
                break;
            case EventKind.SitChair:
            case EventKind.SitQuick:
                Prelude();
                if (Kind == EventKind.SitQuick) Move(R(.35, .7), Pose.Chair, Gravity);
                else Move(R(.9, 2), Pose.Chair, Smooth);
                Fidget(now, Length, .8);
                if (Chance(.35)) { Hold(R(4, 12)); Move(R(.9, 1.6), Pose.Stand, Smooth); }
                break;
            case EventKind.Bend:
                while (now < Length - 3)
                {
                    Prelude();
                    Move(R(.6, 1.3), Pose.Bend, Smooth);
                    Hold(R(.5, 3));
                    Move(R(.6, 1.3), Pose.Stand, Smooth);
                }
                break;
            case EventKind.Crouch:
                while (now < Length - 3)
                {
                    Prelude();
                    Move(R(.6, 1.3), Chance(.5) ? Pose.Squat : Pose.Lerp(Pose.Squat, Pose.Bend, .4), Smooth);
                    Hold(R(1, 5));
                    Move(R(.7, 1.4), Pose.Stand, Smooth);
                }
                break;
            case EventKind.KneelBrief:
                Prelude();
                Move(R(1, 1.8), Pose.Kneel, Smooth);
                Fidget(now, now + 6, .6);
                Hold(R(2, 6));
                Move(R(1, 1.8), Pose.Squat, Smooth);
                Move(R(.8, 1.4), Pose.Stand, Smooth);
                break;

            case EventKind.NapFloor:
                Prelude();
                Onset = now;
                FaceOpen(false);
                if (Chance(.4)) { Move(R(1.2, 2.2), Pose.Kneel, Smooth); Hold(R(.3, 1.2)); }
                Move(R(1.4, 3), Chance(.5) ? Pose.SitKneesUp : Pose.SitLegsOut, Smooth);
                LowFrom = now;
                Hold(R(.5, 3.5));
                if (Chance(.3)) MoveTo(R(1, 2), Pose.Lerp(Pose.SitLegsOut, Pose.Supine, .5), Smooth, 0, yaw);
                MoveTo(R(1.5, 3.5), Pose.Supine, Smooth, 0, Chance(.3) ? R(40, 75) : yaw);
                Settled = now;
                Settle(.6);
                if (Chance(.25)) blanketFrom = now + R(1, 4);
                break;
            case EventKind.NapBed:
                Prelude();
                bedTop = feetY - R(.22, .32) * scale;
                FaceOpen(false);
                {
                    // The feet stay near x, and the body extends behind the person when lying back.
                    double reach = 1.05 * scale * Math.Max(.4, Cos(yaw));
                    bedLeft = Math.Min(x, x - facing * reach) - .12 * scale;
                    bedRight = Math.Max(x, x - facing * reach) + .12 * scale;
                }
                Onset = now;
                Move(R(1, 2.2), Pose.Chair, Smooth);
                LowFrom = now;
                Hold(R(.5, 3));
                MoveTo(R(1.6, 3.2), Pose.Supine, Smooth, 1, yaw);
                Settled = now;
                Settle(.6);
                if (Chance(.5)) blanketFrom = now + R(1, 5);
                break;
            case EventKind.FlopBack:
                Prelude();
                FaceOpen(false);
                Onset = now;
                Move(R(1.4, 2.6), Pose.SitLegsOut, Smooth);
                LowFrom = now;
                Hold(R(1, 3.5));
                Move(R(.45, .9), Pose.Supine, Gravity);
                Settled = now;
                Settle(.5);
                break;
            case EventKind.SitFloor:
                Prelude();
                FaceOpen(false);
                Onset = now;
                Move(R(1.4, 3), Chance(.5) ? Pose.SitKneesUp : Pose.SitLegsOut, Smooth);
                LowFrom = Settled = now;
                Fidget(now, Length, 1);
                if (Chance(.4)) { Hold(R(3, 8)); Move(R(1.5, 3), Pose.Lerp(Pose.SitLegsOut, Pose.Supine, .35), Smooth); }
                break;
            case EventKind.Exercise:
                Prelude();
                FaceOpen(false);
                Onset = now;
                Move(R(1.4, 2.6), Pose.SitLegsOut, Smooth);
                LowFrom = now;
                Hold(R(.3, 1.5));
                Move(R(1.2, 2.2), Pose.Supine, Smooth);
                Settled = now;
                waves.Add(new Wave {
                    From = now + R(.5, 2), To = Length, Period = R(1.6, 3.2),
                    D = Chance(.5) ? new Pose(45, 0, 0, 20, 20) : new Pose(0, 50, 45, 0, 0)
                });
                break;

            case EventKind.TripForward:
            case EventKind.FallTowardCamera:
                Prelude();
                if (Kind == EventKind.FallTowardCamera) yaw = R(55, 85);
                FaceOpen(true);
                Onset = now;
                if (Chance(.35)) Move(R(.2, .35), Pose.Stumble, Smooth);
                if (Chance(.5)) Move(R(.55, 1.0), Pose.Prone, Gravity);
                else MoveTo(R(.6, 1.0), Pose.Prone, Gravity, 0, Kind == EventKind.FallTowardCamera ? yaw : R(20, 60));
                Impact();
                AfterFall(true);
                break;
            case EventKind.FallBackward:
                Prelude();
                FaceOpen(false);
                Onset = now;
                if (Chance(.35))
                {
                    Move(R(.3, .45), Pose.SitKneesUp, Gravity);
                    Move(R(.25, .4), Pose.Supine, Gravity);
                }
                else Move(R(.6, 1.1), Pose.Supine, Gravity);
                Impact();
                AfterFall(false);
                break;
            case EventKind.Collapse:
                Prelude();
                bool forward = Chance(.5);
                FaceOpen(forward);
                Onset = now;
                Move(R(.35, .6), Pose.Buckled, Gravity);
                Move(R(.4, .8), forward ? Pose.Prone : Pose.Supine, Gravity);
                Impact();
                AfterFall(false);
                break;
            case EventKind.SlideDown:
                Prelude();
                FaceOpen(false);
                Onset = now;
                Move(R(1.3, 2.8), Pose.Slumped, Gravity);
                LowFrom = now;
                if (Chance(.7))
                {
                    Hold(R(.3, 2));
                    Move(R(.5, .9), Pose.Supine, Gravity);
                    impacts.Add(now);
                }
                Settled = now;
                AfterFall(false);
                break;
            case EventKind.FallFromChair:
                Prelude();
                Move(R(1, 2), Pose.Chair, Smooth);
                Hold(R(2, 5));
                FaceOpen(true);
                Onset = now;
                MoveTo(R(.5, .9), Pose.Prone, Gravity, 0, R(0, 50));
                Impact();
                AfterFall(true);
                break;
            case EventKind.FallRecover:
                Prelude();
                FaceOpen(true);
                Onset = now;
                Move(R(.55, 1.0), Pose.Prone, Gravity);
                Impact();
                Hold(R(.8, 2.2));
                Move(R(1, 1.5), Pose.Kneel, Smooth);
                Hold(R(.2, .6));
                Move(R(.9, 1.4), Pose.Squat, Smooth);
                Move(R(.8, 1.2), Pose.Stand, Smooth);
                Recover = now;
                AlertOptional = true;
                break;

            case EventKind.AlreadyLying:
                pose = Chance(.6) ? Pose.Supine : Pose.Prone;
                yaw = Chance(.3) ? R(40, 75) : R(0, 30);
                x = R(.35, .65) * Width;
                keys[0] = new Key { T = 0, P = pose, X = x, Surface = 0, Yaw = yaw };
                Hold(1);
                ShouldAlert = true;
                break;
        }
        if (now < Length) Hold(Length - now + 1);
    }

    // ----- Rendering -----

    static double Ease(double u, int ease)
    {
        u = Math.Max(0, Math.Min(1, u));
        if (ease == Gravity) return u * u;
        if (ease == Linear) return u;
        return u * u * (3 - 2 * u);
    }

    void State(double t, out Pose p, out double px, out double surf, out double yw, out double swing)
    {
        swing = 0;
        Key a = keys[0], b = keys[0];
        int i = 1;
        while (i < keys.Count && keys[i].T <= t) i++;
        if (i >= keys.Count) { a = b = keys[keys.Count - 1]; }
        else { a = keys[i - 1]; b = keys[i]; }
        double u = a == b ? 1 : (t - a.T) / (b.T - a.T);
        double e = Ease(u, b.Ease);
        p = Pose.Lerp(a.P, b.P, e);
        px = a.X + e * (b.X - a.X);
        surf = a.Surface + Ease(u, Smooth) * (b.Surface - a.Surface);
        yw = a.Yaw + Ease(u, Smooth) * (b.Yaw - a.Yaw);
        if (b.Walk && a != b) swing = Math.Sin(2 * Math.PI * stepRate * (t - a.T) / 2) * Math.Min(1, Math.Min(t - a.T, b.T - t) * 3);
        foreach (Bump k in bumps)
            if (t > k.T && t < k.T + k.Duration)
            {
                double s = Math.Sin(Math.PI * (t - k.T) / k.Duration);
                p = p.Plus(k.D, s);
                px += k.Dx * s;
            }
        foreach (Wave w in waves)
            if (t > w.From && t < w.To)
                p = p.Plus(w.D, .5 - .5 * Math.Cos(2 * Math.PI * (t - w.From) / w.Period));
        p.Torso += .8 * Math.Sin(2 * Math.PI * t / 4.2);
    }

    struct Seg
    {
        public double X1, Y1, X2, Y2, Width;
        public Color Color;
    }

    static double Sin(double deg) { return Math.Sin(deg * Math.PI / 180); }
    static double Cos(double deg) { return Math.Cos(deg * Math.PI / 180); }

    // Small per-frame camera noise, repeatable for a given time.
    double Noise(double t, int channel)
    {
        int h = (int)Math.Round(t * 1000) * 73856093 ^ Seed * 19349663 ^ channel * 83492791;
        h = (h ^ (h >> 13)) * 1274126177;
        return ((h & 0xffff) / 65535.0 - .5) * 2;
    }

    public Bitmap Render(double t)
    {
        return Render(t, 1);
    }

    // Training renders at 0.4 scale (96 x 128), the resolution the detector works at anyway.
    public Bitmap Render(double t, double factor)
    {
        var image = new Bitmap(Math.Max(1, (int)Math.Round(Width * factor)), Math.Max(1, (int)Math.Round(Height * factor)));
        using (Graphics g = Graphics.FromImage(image))
        {
            g.ScaleTransform((float)factor, (float)factor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int ws = (int)wallShift;
            using (var wall = new LinearGradientBrush(new Rectangle(0, 0, Width, Height),
                Color.FromArgb(18, 25 + ws / 2, 135 + ws), Color.FromArgb(20, 45 + ws / 2, 170 + ws), 90f))
                g.FillRectangle(wall, 0, 0, Width, Height);
            using (var floor = new SolidBrush(Color.FromArgb(20, 36 + ws / 2, 150 + ws)))
                g.FillRectangle(floor, 0, (float)floorTop, Width, (float)(Height - floorTop));
            if (ceilingLight) g.FillEllipse(Brushes.OrangeRed, (float)lightX - 7, 10, 14, 7);
            if (radiator)
                using (var b = new SolidBrush(Color.FromArgb(255, 150, 30)))
                    g.FillRectangle(b, (float)radiatorX, (float)radiatorY, 26, 18);
            if (pet)
            {
                double px = ((petX0 + petSpeed * t) % (Width + 60) + Width + 60) % (Width + 60) - 30;
                using (var b = new SolidBrush(Color.FromArgb(255, 170, 20)))
                    g.FillEllipse(b, (float)px, (float)petY - 9, 34, 16);
            }
            if (!double.IsNaN(bedTop))
            {
                using (var bed = new SolidBrush(Color.FromArgb(28, 55, 168)))
                    g.FillRectangle(bed, (float)bedLeft, (float)bedTop, (float)(bedRight - bedLeft), (float)(feetY - bedTop + 4));
            }
            if (present) DrawPerson(g, t);
        }
        return image;
    }

    void DrawPerson(Graphics g, double t)
    {
        Pose p;
        double px, surf, yw, swing;
        State(t, out p, out px, out surf, out yw, out swing);
        double s = scale * (1 + jitter * Noise(t, 1));
        double torso = .30 * limbScale[0], thigh = .245 * limbScale[1], shin = .25 * limbScale[1];
        double upper = .17 * limbScale[2], fore = .16 * limbScale[2], head = .062;
        // Body-frame points: x forward, y up, units of standing height.
        double sx = torso * Sin(p.Torso), sy = torso * Cos(p.Torso);
        double hx = (torso + .04 + head) * Sin(p.Torso), hy = (torso + .04 + head) * Cos(p.Torso);
        var segs = new List<Seg>();
        var heads = new List<double[]>();
        double sw = 22 * swing;
        for (int side = -1; side <= 1; side += 2)
        {
            double th = p.Thigh + side * (3 + sw), sh = p.Shin + side * (2 + sw) - Math.Abs(sw) * .6;
            double kx = thigh * Sin(th), ky = -thigh * Cos(th);
            double fx = kx + shin * Sin(sh), fy = ky - shin * Cos(sh);
            segs.Add(new Seg { X1 = 0, Y1 = 0, X2 = kx, Y2 = ky, Width = .075, Color = trousers });
            segs.Add(new Seg { X1 = kx, Y1 = ky, X2 = fx, Y2 = fy, Width = .06, Color = trousers });
            segs.Add(new Seg { X1 = fx, Y1 = fy, X2 = fx + .03, Y2 = fy, Width = .045, Color = Color.Gold });
            double ar = p.Arm + side * (4 - sw), fr = p.Fore + side * (4 - sw);
            double ex = sx + upper * Sin(ar), ey = sy - upper * Cos(ar);
            double wx = ex + fore * Sin(fr), wy = ey - fore * Cos(fr);
            segs.Add(new Seg { X1 = sx, Y1 = sy, X2 = ex, Y2 = ey, Width = .055, Color = shirt });
            segs.Add(new Seg { X1 = ex, Y1 = ey, X2 = wx, Y2 = wy, Width = .045, Color = skin });
        }
        segs.Insert(2, new Seg { X1 = 0, Y1 = 0, X2 = sx, Y2 = sy, Width = .14, Color = shirt });
        heads.Add(new[] { hx, hy, head });

        // Project: facing direction and yaw foreshorten x; depth raises distant points slightly.
        double cy = Cos(yw), sy2 = Sin(yw);
        Func<double, double> imgX = bx => facing * bx * cy * s;
        Func<double, double, double> imgY = (bx, by) => -by * s - kDepth * bx * sy2 * s;
        double lowest = double.NegativeInfinity, footX = 0;
        foreach (Seg q in segs)
        {
            lowest = Math.Max(lowest, imgY(q.X1, q.Y1) + q.Width * s / 2);
            lowest = Math.Max(lowest, imgY(q.X2, q.Y2) + q.Width * s / 2);
        }
        foreach (double[] h in heads) lowest = Math.Max(lowest, imgY(h[0], h[1]) + h[2] * s);
        // Anchor horizontally at the feet so a topple pivots around them.
        footX = imgX(segs[1].X2);
        double ground = feetY;
        if (!double.IsNaN(bedTop)) ground = feetY + surf * (bedTop - feetY);
        double bounce = 0;
        foreach (double ti in impacts)
            if (t > ti && t < ti + .35) bounce += .03 * s * Math.Sin(Math.PI * (t - ti) / .35) * Math.Exp(-(t - ti) / .15);
        double ox = px - footX + Noise(t, 2) * 1.2, oy = ground - lowest - bounce + Noise(t, 3) * 1.2;

        foreach (Seg q in segs)
            using (var pen = new Pen(q.Color, (float)Math.Max(1.5, q.Width * s)))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                g.DrawLine(pen, (float)(ox + imgX(q.X1)), (float)(oy + imgY(q.X1, q.Y1)),
                    (float)(ox + imgX(q.X2)), (float)(oy + imgY(q.X2, q.Y2)));
            }
        using (var b = new SolidBrush(skin))
            foreach (double[] h in heads)
            {
                float r = (float)(h[2] * s);
                g.FillEllipse(b, (float)(ox + imgX(h[0])) - r, (float)(oy + imgY(h[0], h[1])) - r * 1.1f, 2 * r, 2.2f * r);
            }
        if (!double.IsNaN(blanketFrom) && t >= blanketFrom)
        {
            // A blanket hides much of the warm body below the shoulders.
            double x1 = ox + imgX(0), x2 = ox + imgX(segs[1].X2);
            double y1 = oy + imgY(0, 0), y2 = oy + imgY(segs[1].X2, segs[1].Y2);
            float left = (float)Math.Min(x1, x2) - (float)(.05 * s), right = (float)Math.Max(x1, x2) + (float)(.06 * s);
            float top = (float)Math.Min(y1, y2) - (float)(.1 * s), bottom = (float)Math.Max(y1, y2) + (float)(.05 * s);
            using (var b = new SolidBrush(Color.FromArgb(34, 82, 196)))
                g.FillRectangle(b, left, top, right - left, bottom - top);
        }
    }

    // Irregular frame times, like a screen capture of a live viewer.
    public List<double> FrameTimes(double fps, Random random)
    {
        var times = new List<double>();
        for (double t = 0; t < Length; )
        {
            times.Add(t);
            t += (1 / fps) * (.75 + .5 * random.NextDouble());
            if (random.NextDouble() < .01) t += .2 + .4 * random.NextDouble();
        }
        return times;
    }
}
