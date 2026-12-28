using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

sealed class CropPicker : Form
{
    Point anchor;
    bool dragging;
    public Rectangle Selection { get; private set; }
    // Why the automatic search failed, shown above the drag instructions.
    public string Hint { get; set; }

    public CropPicker()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = SystemInformation.VirtualScreen;
        BackColor = Color.Black;
        Opacity = .42;
        TopMost = true;
        DoubleBuffered = true;
        Cursor = Cursors.Cross;
        KeyPreview = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) DialogResult = DialogResult.Cancel;
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) { DialogResult = DialogResult.Cancel; return; }
        dragging = Capture = true;
        anchor = e.Location;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!dragging) return;
        Selection = Rectangle.FromLTRB(Math.Min(anchor.X, e.X), Math.Min(anchor.Y, e.Y),
            Math.Max(anchor.X, e.X), Math.Max(anchor.Y, e.Y));
        Invalidate();
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!dragging) return;
        OnMouseMove(e);
        dragging = Capture = false;
        if (Selection.Width < 64 || Selection.Height < 64) return;
        Selection = RectangleToScreen(Selection);
        DialogResult = DialogResult.OK;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        using (var pen = new Pen(Color.Aquamarine, 4))
        using (var font = new Font("Segoe UI", 16, FontStyle.Bold))
        {
            var origin = PointToClient(Screen.FromPoint(Cursor.Position).WorkingArea.Location);
            e.Graphics.DrawString("Drag around the Rainbow image only     /     Esc to cancel",
                font, Brushes.White, origin.X+20, origin.Y+18);
            if (!String.IsNullOrEmpty(Hint))
                e.Graphics.DrawString(Hint, font, Brushes.Orange, origin.X+20, origin.Y+52);
            if (dragging) e.Graphics.DrawRectangle(pen, Selection);
        }
    }
}

// Finds the thermal image inside the TopView window, so nobody has to drag a box around it.
// TopView's own interface is grey and white; the Rainbow image is the one large, solidly colored rectangle.
static class TopViewFinder
{
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT bounds);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

    // Brings TopView forward and returns the image's screen rectangle. Empty, with a reason, when it fails.
    public static Rectangle Find(out string problem)
    {
        problem = null;
        IntPtr window = IntPtr.Zero;
        foreach (var p in Process.GetProcessesByName("TopView"))
        {
            if (p.MainWindowHandle != IntPtr.Zero) window = p.MainWindowHandle;
            p.Dispose();
        }
        if (window == IntPtr.Zero) { problem = "TopView is not open."; return Rectangle.Empty; }
        if (IsIconic(window)) ShowWindow(window, 9);
        SetForegroundWindow(window);
        // Give TopView time to come forward and repaint.
        for (int i = 0; i < 8; i++) { Application.DoEvents(); System.Threading.Thread.Sleep(60); }
        RECT r;
        if (!GetWindowRect(window, out r)) { problem = "TopView's window could not be read."; return Rectangle.Empty; }
        var bounds = Rectangle.Intersect(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), SystemInformation.VirtualScreen);
        if (bounds.Width < 64 || bounds.Height < 64) { problem = "TopView's window is off screen."; return Rectangle.Empty; }
        using (var shot = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
            Rectangle found = Locate(shot);
            if (found.IsEmpty)
            {
                problem = "No camera image found in TopView. Check that the camera is streaming in the Rainbow palette.";
                return Rectangle.Empty;
            }
            found.Offset(bounds.Location);
            return found;
        }
    }

    // The largest connected block of strongly colored pixels, if it is big and solid enough to be the image.
    public static Rectangle Locate(Bitmap shot)
    {
        const int step = 2;
        int w = shot.Width / step, h = shot.Height / step;
        var data = shot.LockBits(new Rectangle(0, 0, shot.Width, shot.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        var px = new byte[data.Stride * shot.Height];
        Marshal.Copy(data.Scan0, px, 0, px.Length);
        shot.UnlockBits(data);
        var colored = new bool[w * h];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = y * step * data.Stride + x * step * 3;
            int b = px[i], g = px[i + 1], r = px[i + 2];
            int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            // Grey interface: channels nearly equal. Image: one channel well above another.
            colored[y * w + x] = max >= 30 && max - min >= 45;
        }
        var seen = new bool[w * h];
        var queue = new int[w * h];
        Rectangle best = Rectangle.Empty;
        int bestCount = 0;
        for (int start = 0; start < w * h; start++)
        {
            if (!colored[start] || seen[start]) continue;
            int head = 0, tail = 0, count = 0, left = w, top = h, right = 0, bottom = 0;
            queue[tail++] = start;
            seen[start] = true;
            while (head < tail)
            {
                int p = queue[head++], x = p % w, y = p / w;
                count++;
                left = Math.Min(left, x); right = Math.Max(right, x);
                top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                if (x > 0 && colored[p - 1] && !seen[p - 1]) { seen[p - 1] = true; queue[tail++] = p - 1; }
                if (x < w - 1 && colored[p + 1] && !seen[p + 1]) { seen[p + 1] = true; queue[tail++] = p + 1; }
                if (y > 0 && colored[p - w] && !seen[p - w]) { seen[p - w] = true; queue[tail++] = p - w; }
                if (y < h - 1 && colored[p + w] && !seen[p + w]) { seen[p + w] = true; queue[tail++] = p + w; }
            }
            int bw = right - left + 1, bh = bottom - top + 1;
            // The image is at least 100 px a side, not a thin bar, and mostly filled with color.
            if (bw * step < 100 || bh * step < 100 || bw > 4 * bh || bh > 4 * bw || count < .75 * bw * bh) continue;
            if (count > bestCount) { bestCount = count; best = new Rectangle(left, top, bw, bh); }
        }
        if (best.IsEmpty) return best;
        // Back to full pixels, a few pixels inside the edge so no interface border is included.
        return Rectangle.FromLTRB(best.Left * step + 3, best.Top * step + 3, best.Right * step - 3, best.Bottom * step - 3);
    }
}

sealed class TopViewFeed
{
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int id);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Rectangle bounds);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);

    readonly IntPtr window;
    readonly int pid;
    readonly Rectangle area;
    readonly Rectangle windowBounds;
    double lastChange;
    byte[] previous;

    public TopViewFeed(Rectangle crop)
    {
        area = crop;
        window = GetAncestor(WindowFromPoint(new Point(area.Left+area.Width/2, area.Top+area.Height/2)), 2);
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out pid) == 0 ||
            !GetWindowRect(window, out windowBounds)) throw new InvalidOperationException("Select a visible TopView image.");
        using (var process = Process.GetProcessById(pid))
            if (!String.Equals(process.ProcessName, "TopView", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Select the thermal image inside TopView.");
    }

    public Rectangle Area { get { return area; } }
    public Rectangle WindowBounds { get { return windowBounds; } }

    // Why the image cannot be read right now, or null when it can. These states are temporary:
    // the monitor waits and resumes when TopView is visible again where it was selected.
    public string Blocked()
    {
        Rectangle current;
        int currentId;
        string why = null;
        if (GetWindowThreadProcessId(window, out currentId) == 0 || currentId != pid)
            why = "TopView was closed. Open it again in the same place, or stop and select the image again.";
        else if (IsIconic(window)) why = "TopView is minimized.";
        else if (!GetWindowRect(window, out current) || current != windowBounds)
            why = "TopView moved or changed size. Put it back, or stop and select the image again.";
        else
        {
            // Check the owner at a grid of points before reading the screen.
            for (int j=0; j<7 && why == null; j++)
            for (int i=0; i<7 && why == null; i++)
            {
                var p = new Point(area.Left+(area.Width-1)*i/6,area.Top+(area.Height-1)*j/6);
                if (GetAncestor(WindowFromPoint(p),2) != window) why = "Another window covers the TopView image.";
            }
        }
        // The frozen-image timer must not count the time the image was out of sight.
        if (why != null) previous = null;
        return why;
    }

    public Bitmap Read(double seconds)
    {
        string why = Blocked();
        if (why != null) throw new InvalidOperationException(why);

        using (var raw = new Bitmap(area.Width, area.Height, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(raw)) g.CopyFromScreen(area.Location,Point.Empty,area.Size);
            CheckSignal(raw, seconds);
            double scale = Math.Min(1, 256.0 / Math.Max(raw.Width,raw.Height));
            return new Bitmap(raw, Math.Max(1,(int)(raw.Width*scale)), Math.Max(1,(int)(raw.Height*scale)));
        }
    }

    void CheckSignal(Bitmap frame, double seconds)
    {
        byte[] sample = new byte[16*16*3];
        int k=0, colored=0;
        for (int y=0; y<16; y++)
        for (int x=0; x<16; x++)
        {
            Color pixel = frame.GetPixel((2*x+1)*frame.Width/32,(2*y+1)*frame.Height/32);
            if (pixel.GetSaturation()>.35 && pixel.GetBrightness()>.08) colored++;
            sample[k++]=pixel.R;
            sample[k++]=pixel.G;
            sample[k++]=pixel.B;
        }
        if (colored < 130) throw new InvalidOperationException("Check the Rainbow palette and crop.");
        if (previous == null) lastChange=seconds;
        else
        {
            for (int i=0; i<sample.Length; i++)
                if (sample[i]!=previous[i]) { lastChange=seconds; break; }
        }
        previous=sample;
        if (seconds-lastChange>2.5)
            throw new InvalidOperationException("Image appears frozen. Check the camera and reselect.");
    }
}
