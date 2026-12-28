using System;
using System.Collections.Generic;
using System.Drawing;

// The warm region found in one frame. Only these numbers reach the sequence model.
public struct Blob
{
    public RectangleF Box;
    public float Fill;
    public PointF[] Outline;
    public bool Found { get { return !Box.IsEmpty; } }
}

// Turns irregular frames into a steady 10 Hz list of 14 numbers per step.
// Live monitoring, the simulator, recorded clips and training all use this class,
// so the model always sees features computed the same way.
public sealed class FeatureTrack
{
    public const double Step = .1;
    public const int Size = 14;
    const int Geometry = 9;
    public static readonly string[] Names = {
        "present", "center y", "top", "bottom", "height", "width", "log aspect", "fill",
        "center minus floor", "center y speed", "top speed", "height speed", "aspect speed", "sideways speed"
    };
    // A single-frame model sees posture only. Velocities need history, so they are hidden from it.
    public static readonly bool[] PostureOnly = {
        true, true, true, true, true, true, true, true, true, false, false, false, false, false
    };
    public static readonly bool[] All = {
        true, true, true, true, true, true, true, true, true, true, true, true, true, true
    };

    readonly List<double[]> steps = new List<double[]>();
    readonly int capacity;
    double next, lastTime;
    double[] lastGeometry, previousStep;

    public FeatureTrack(int capacity)
    {
        this.capacity = Math.Max(1, capacity);
        Clear();
    }

    public int Count { get { return steps.Count; } }
    // Time the next step will be emitted. The newest step is one Step earlier.
    public double NextStepTime { get { return next; } }

    public void Clear()
    {
        steps.Clear();
        next = lastTime = double.NaN;
        lastGeometry = previousStep = null;
    }

    static double[] Measure(Blob blob, double frameAspect, double floor)
    {
        RectangleF b = blob.Box;
        double cy = b.Top + b.Height / 2, width = b.Width * frameAspect;
        return new double[] {
            cy, b.Top, b.Bottom, b.Height, width, Math.Log(Math.Max(1e-3, width / Math.Max(1e-3, b.Height))),
            blob.Fill, cy - floor, (b.Left + b.Width / 2) * frameAspect
        };
    }

    // Adds one observation and returns the number of 10 Hz steps it completed.
    public int Add(double t, Blob blob, double frameAspect, double floor)
    {
        if (!double.IsNaN(lastTime) && (t < lastTime || t - lastTime > 1.0)) Clear();
        double[] geometry = blob.Found ? Measure(blob, frameAspect, floor) : null;
        if (double.IsNaN(next)) next = t;
        int emitted = 0;
        while (next <= t + 1e-6)
        {
            double[] g = geometry;
            // Interpolate between frames so a slow or uneven frame rate gives similar velocities.
            if (g != null && lastGeometry != null && t > lastTime)
            {
                double u = Math.Max(0, Math.Min(1, (next - lastTime) / (t - lastTime)));
                g = new double[Geometry];
                for (int k = 0; k < Geometry; k++) g[k] = lastGeometry[k] + u * (geometry[k] - lastGeometry[k]);
            }
            Emit(g);
            next += Step;
            emitted++;
        }
        lastTime = t;
        lastGeometry = geometry;
        return emitted;
    }

    void Emit(double[] g)
    {
        var f = new double[Size];
        if (g != null)
        {
            f[0] = 1;
            for (int k = 0; k < 8; k++) f[k + 1] = g[k];
            if (previousStep != null)
            {
                // Units per second.
                f[9] = (g[0] - previousStep[0]) / Step;
                f[10] = (g[1] - previousStep[1]) / Step;
                f[11] = (g[3] - previousStep[3]) / Step;
                f[12] = (g[5] - previousStep[5]) / Step;
                f[13] = Math.Abs(g[8] - previousStep[8]) / Step;
            }
            previousStep = g;
        }
        else if (steps.Count > 0)
        {
            // Hold the last known posture and mark the target as missing.
            double[] last = steps[steps.Count - 1];
            for (int k = 1; k <= 8; k++) f[k] = last[k];
            previousStep = null;
        }
        steps.Add(f);
        if (steps.Count > capacity) steps.RemoveAt(0);
    }

    // The most recent steps, oldest first. Missing history repeats the oldest step.
    public double[][] Window(int length)
    {
        return Window(steps, steps.Count - 1, length);
    }

    public static double[][] Window(IList<double[]> sequence, int end, int length)
    {
        if (sequence.Count == 0 || end < 0) return null;
        var window = new double[length][];
        for (int i = 0; i < length; i++)
            window[i] = sequence[Math.Max(0, end - length + 1 + i)];
        return window;
    }
}
