using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

// Estimates how warm the room is. The Rainbow colors alone only say "warmer" or "cooler", because TopView
// stretches them to whatever is in view. TopView prints the real range at the ends of its color bar, so we
// read those two numbers with Windows' built-in text recognition (on this computer, nothing is sent anywhere),
// turn each image color into a temperature using the bar, and take the typical value of everything except
// the person. The camera sees surfaces (walls, floor, furniture), so this approximates the air temperature.
sealed class RoomTemperature
{
    // The WHO recommends at least 18 °C (64 °F) indoors in cold seasons to protect health (Housing and health
    // guidelines, 2018).
    public const double ColdCelsius = 18;

    readonly Rectangle bar;          // The color bar, in screen coordinates.
    readonly OcrEngine engine;

    RoomTemperature(Rectangle bar, OcrEngine engine) { this.bar = bar; this.engine = engine; }

    public Rectangle Bar { get { return bar; } }
    public static RoomTemperature ForTest(Rectangle bar) { return new RoomTemperature(bar, OcrEngine.TryCreateFromUserProfileLanguages()); }

    // Looks for TopView's color bar: a tall, thin, strongly colored strip. Null when there is none.
    public static RoomTemperature Find(Rectangle window, out string problem)
    {
        problem = null;
        var screen = Rectangle.Intersect(window, System.Windows.Forms.SystemInformation.VirtualScreen);
        if (screen.Width < 64 || screen.Height < 64) { problem = "TopView's window is off screen."; return null; }
        Rectangle found;
        using (var shot = new Bitmap(screen.Width, screen.Height, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(screen.Location, Point.Empty, screen.Size);
            found = LocateBar(shot);
        }
        if (found.IsEmpty) { problem = "TopView's color scale is not visible."; return null; }
        found.Offset(screen.Location);
        OcrEngine engine = null;
        try { engine = OcrEngine.TryCreateFromUserProfileLanguages(); } catch (Exception) { }
        if (engine == null) { problem = "Windows text recognition is not available."; return null; }
        return new RoomTemperature(found, engine);
    }

    public static Rectangle LocateBar(Bitmap shot)
    {
        int w = shot.Width, h = shot.Height;
        bool[] colored = Mask(shot);
        var seen = new bool[w * h];
        var queue = new int[w * h];
        Rectangle best = Rectangle.Empty;
        for (int start = 0; start < w * h; start++)
        {
            if (!colored[start] || seen[start]) continue;
            int head = 0, tail = 0, left = w, top = h, right = 0, bottom = 0;
            queue[tail++] = start;
            seen[start] = true;
            while (head < tail)
            {
                int p = queue[head++], x = p % w, y = p / w;
                left = Math.Min(left, x); right = Math.Max(right, x);
                top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                if (x > 0 && colored[p - 1] && !seen[p - 1]) { seen[p - 1] = true; queue[tail++] = p - 1; }
                if (x < w - 1 && colored[p + 1] && !seen[p + 1]) { seen[p + 1] = true; queue[tail++] = p + 1; }
                if (y > 0 && colored[p - w] && !seen[p - w]) { seen[p - w] = true; queue[tail++] = p - w; }
                if (y < h - 1 && colored[p + w] && !seen[p + w]) { seen[p + w] = true; queue[tail++] = p + w; }
            }
            int bw = right - left + 1, bh = bottom - top + 1;
            if (bh >= 150 && bw <= 30 && bh >= 10 * bw && bh > best.Height) best = new Rectangle(left, top, bw, bh);
        }
        return best;
    }

    static bool[] Mask(Bitmap shot)
    {
        int w = shot.Width, h = shot.Height;
        var data = shot.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        var px = new byte[data.Stride * h];
        Marshal.Copy(data.Scan0, px, 0, px.Length);
        shot.UnlockBits(data);
        var colored = new bool[w * h];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = y * data.Stride + x * 3;
            int b = px[i], g = px[i + 1], r = px[i + 2];
            int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            colored[y * w + x] = max >= 30 && max - min >= 45;
        }
        return colored;
    }

    // One reading. frame: the camera image as the monitor sees it; person: the tracked box (empty if none).
    // Returns false with a reason when the scale cannot be read.
    public bool Measure(Bitmap frame, RectangleF person, out double celsius, out string problem)
    {
        celsius = double.NaN;
        problem = null;
        // The bar and the numbers just above and below it.
        var area = Rectangle.FromLTRB(bar.Left - 70, bar.Top - 70, bar.Right + 70, bar.Bottom + 70);
        area.Intersect(System.Windows.Forms.SystemInformation.VirtualScreen);
        using (var shot = new Bitmap(area.Width, area.Height, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(area.Location, Point.Empty, area.Size);
            return Measure(shot, area.Location, frame, person, out celsius, out problem);
        }
    }

    // The same, from a picture of the screen whose top-left corner is at origin (used by tests).
    public bool Measure(Bitmap shot, Point origin, Bitmap frame, RectangleF person, out double celsius, out string problem)
    {
        celsius = double.NaN;
        problem = null;
        double high, low;
        var scale = new List<KeyValuePair<Color, double>>();
        var area = new Rectangle(origin, shot.Size);
        {
            int bx = bar.Left - area.Left, by = bar.Top - area.Top;
            var top = Rectangle.Intersect(new Rectangle(bx + bar.Width / 2 - 60, by - 62, 120, 60), new Rectangle(0, 0, shot.Width, shot.Height));
            var bottom = Rectangle.Intersect(new Rectangle(bx + bar.Width / 2 - 60, by + bar.Height + 2, 120, 60), new Rectangle(0, 0, shot.Width, shot.Height));
            if (!Number(shot, top, out high) || !Number(shot, bottom, out low))
            {
                problem = "TopView's temperature scale could not be read.";
                return false;
            }
            // The bar runs from the highest temperature at the top to the lowest at the bottom.
            int cx = bx + bar.Width / 2;
            for (int y = by + 1; y < by + bar.Height - 1; y++)
                scale.Add(new KeyValuePair<Color, double>(shot.GetPixel(cx, y), high + (low - high) * (y - by) / (double)(bar.Height - 1)));
        }
        if (!(high > low) || high - low > 200 || low < -40 || high > 400)
        {
            problem = "TopView's temperature scale did not make sense.";
            return false;
        }
        // Everything in view except the person, on a coarse grid.
        var temps = new List<double>();
        var cache = new Dictionary<int, double>();
        var ignore = RectangleF.Inflate(person, .03f, .03f);
        for (int gy = 0; gy < 48; gy++)
        for (int gx = 0; gx < 36; gx++)
        {
            float fx = (gx + .5f) / 36, fy = (gy + .5f) / 48;
            if (!person.IsEmpty && ignore.Contains(fx, fy)) continue;
            Color c = frame.GetPixel((int)(fx * frame.Width), (int)(fy * frame.Height));
            int key = (c.R >> 2) << 12 | (c.G >> 2) << 6 | (c.B >> 2);
            double t;
            if (!cache.TryGetValue(key, out t))
            {
                int best = int.MaxValue;
                foreach (var s in scale)
                {
                    int dr = s.Key.R - c.R, dg = s.Key.G - c.G, db = s.Key.B - c.B, d = dr * dr + dg * dg + db * db;
                    if (d < best) { best = d; t = s.Value; }
                }
                cache[key] = t;
            }
            temps.Add(t);
        }
        if (temps.Count < 100) { problem = "Too little of the room is visible."; return false; }
        temps.Sort();
        double typical = temps[temps.Count / 2];
        // TopView can show Fahrenheit. Indoors, a scale entirely above 45 is Fahrenheit, not Celsius.
        celsius = low > 45 ? (typical - 32) * 5 / 9 : typical;
        return true;
    }

    // Reads one number from part of the screen, using the text recognition built into Windows.
    bool Number(Bitmap shot, Rectangle part, out double value)
    {
        value = double.NaN;
        if (part.Width < 10 || part.Height < 10) return false;
        string text;
        using (var crop = shot.Clone(part, shot.PixelFormat))
        using (var big = new Bitmap(crop, crop.Width * 3, crop.Height * 3))
            text = Recognize(big);
        var m = Regex.Match(text.Replace(',', '.').Replace(" ", ""), @"-?\d+(\.\d+)?");
        return m.Success && double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    string Recognize(Bitmap image)
    {
        byte[] png;
        using (var ms = new MemoryStream()) { image.Save(ms, ImageFormat.Png); png = ms.ToArray(); }
        using (var stream = new InMemoryRandomAccessStream())
        {
            var writer = new DataWriter(stream);
            writer.WriteBytes(png);
            Wait(writer.StoreAsync());
            writer.DetachStream();
            stream.Seek(0);
            var decoder = Wait(BitmapDecoder.CreateAsync(stream));
            using (var bitmap = Wait(decoder.GetSoftwareBitmapAsync()))
                return Wait(engine.RecognizeAsync(bitmap)).Text ?? "";
        }
    }

    // Windows operations finish in the background; the readings are short, so waiting here is fine.
    static T Wait<T>(IAsyncOperation<T> operation)
    {
        var started = DateTime.UtcNow;
        while (operation.Status == AsyncStatus.Started)
        {
            if ((DateTime.UtcNow - started).TotalSeconds > 3) throw new TimeoutException("Text recognition timed out.");
            Thread.Sleep(2);
        }
        if (operation.Status != AsyncStatus.Completed) throw new InvalidOperationException("Text recognition failed.");
        return operation.GetResults();
    }

    public static string Format(double celsius, bool fahrenheit)
    {
        return fahrenheit ? (celsius * 9 / 5 + 32).ToString("F0") + " °F" : celsius.ToString("F1") + " °C";
    }
}
