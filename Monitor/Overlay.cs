using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Draws the tracking box, floor line and status directly over the TopView image.
// The window ignores the mouse and is excluded from screen capture, so the monitor
// never reads its own drawing back as part of the thermal image.
sealed class Overlay : Form
{
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    const uint ExcludeFromCapture = 0x11;
    const int Layered = 0x80000, Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;
    static readonly Color Key = Color.FromArgb(255, 0, 255);

    Result result = new Result();
    double floor;
    string status = "";
    Color color = Color.White;

    public bool CaptureExcluded { get; private set; }

    public Overlay(Rectangle area)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Bounds = area;
        TopMost = true;
        BackColor = Key;
        TransparencyKey = Key;
        DoubleBuffered = true;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams p = base.CreateParams;
            p.ExStyle |= Layered | Transparent | ToolWindow | NoActivate;
            return p;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Windows 10 version 2004 or later. Without it the overlay would be captured with the image.
        CaptureExcluded = SetWindowDisplayAffinity(Handle, ExcludeFromCapture);
    }

    public void Draw(Result r, double floorFraction, string text, Color textColor)
    {
        result = r;
        floor = floorFraction;
        status = text;
        color = textColor;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        // No anti-aliasing: blended edges would mix with the transparency key and show a pink fringe.
        g.SmoothingMode = SmoothingMode.None;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.SingleBitPerPixelGridFit;
        int w = ClientSize.Width, h = ClientSize.Height;
        using (var line = new Pen(Color.FromArgb(255, 198, 102), 2) { DashStyle = DashStyle.Dash })
        {
            int y = (int)(h * floor);
            g.DrawLine(line, 0, y, w, y);
        }
        if (result.Found)
        {
            RectangleF b = result.Box;
            Color edge = result.Alert ? Color.FromArgb(255, 70, 70) : result.Low ? Color.FromArgb(255, 198, 102) : Color.FromArgb(100, 236, 195);
            using (var pen = new Pen(edge, 3) { LineJoin = LineJoin.Round })
            {
                if (result.Outline != null && result.Outline.Length >= 3)
                {
                    var shape = new PointF[result.Outline.Length];
                    for (int i = 0; i < shape.Length; i++) shape[i] = new PointF(result.Outline[i].X * w, result.Outline[i].Y * h);
                    g.DrawPolygon(pen, shape);
                }
                else g.DrawRectangle(pen, b.X * w, b.Y * h, b.Width * w, b.Height * h);
            }
        }
        if (status.Length == 0) return;
        using (var font = new Font("Segoe UI", Math.Max(12, Math.Min(22, w / 16)), FontStyle.Bold, GraphicsUnit.Pixel))
        {
            SizeF size = g.MeasureString(status, font);
            var back = new RectangleF(6, 6, size.Width + 12, size.Height + 6);
            using (var brush = new SolidBrush(Color.FromArgb(13, 22, 32))) g.FillRectangle(brush, back);
            using (var brush = new SolidBrush(result.Alert ? Color.FromArgb(255, 124, 107) : color))
                g.DrawString(status, font, brush, 12, 9);
        }
    }
}
